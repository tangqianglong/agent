using System.Data;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

/// <summary>SQL-backed, cross-process workspace checkpoint state fenced by AgentJobs.</summary>
public sealed class SqlServerWorkspaceCheckpointStore(string connectionString) : IWorkspaceCheckpointStore
{
    private const int LeaseOwnerMax = 200;
    private const int PathMax = 2048;
    private const int ProjectPathMax = 1024;
    private const int BranchMax = 512;
    private const int HeadShaMax = 128;
    private const int SourceStatusMax = 4096;
    private const int FailureClassMax = 64;
    private const int ErrorCodeMax = 128;
    private const string ManualRecoveryFailureClass = "workspace-checkpoint";

    private readonly string _connectionString = !string.IsNullOrWhiteSpace(connectionString)
        ? connectionString
        : throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));

    public bool IsDurabilityEnabled => true;

    public Task<WorkspaceCheckpointSnapshot> GetOrCreateAsync(
        AgentJournalExecutionLease lease,
        WorkspaceCheckpointDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        ValidateDefinition(definition);
        EnsureLeaseIdentity(lease, definition);
        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadByRunAttemptAsync(
                connection, transaction, definition.RunAttemptId, cancellationToken);
            if (current is not null)
            {
                EnsureStableDefinition(current.Definition, definition);
                current = await AcquireCoreAsync(connection, transaction, lease, current, cancellationToken);
                return ToSnapshot(current);
            }

            if (await LoadByWorkspaceIdAsync(
                    connection, transaction, definition.WorkspaceId, cancellationToken) is not null)
                throw new WorkspaceCheckpointException(
                    "The proposed workspace identity is already assigned to another run attempt.");

            await InsertAsync(connection, transaction, lease, definition, cancellationToken);
            current = await ReloadAsync(connection, transaction, definition.WorkspaceId, cancellationToken);
            EnsureStableDefinition(current.Definition, definition);
            return ToSnapshot(current);
        }, cancellationToken);
    }

    public Task<WorkspaceCheckpointSnapshot> AcquireAsync(
        AgentJournalExecutionLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("Run attempt ID cannot be empty.", nameof(runAttemptId));
        if (runAttemptId != lease.RunAttemptId)
            throw new WorkspaceCheckpointException(
                "The requested workspace run attempt does not match the execution lease.");

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadByRunAttemptAsync(connection, transaction, runAttemptId, cancellationToken)
                ?? throw new WorkspaceCheckpointException(
                    $"Workspace checkpoint for run attempt {runAttemptId:N} was not found.");
            EnsureLeaseIdentity(lease, current.Definition);
            current = await AcquireCoreAsync(connection, transaction, lease, current, cancellationToken);
            return ToSnapshot(current);
        }, cancellationToken);
    }

    public Task<WorkspaceCheckpointSnapshot?> TryAcquireAsync(
        AgentJournalExecutionLease lease,
        Guid runAttemptId,
        CancellationToken cancellationToken = default)
    {
        ValidateLease(lease);
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("Run attempt ID cannot be empty.", nameof(runAttemptId));
        if (runAttemptId != lease.RunAttemptId)
            throw new WorkspaceCheckpointException(
                "The requested workspace run attempt does not match the execution lease.");

        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadByRunAttemptAsync(connection, transaction, runAttemptId, cancellationToken);
            if (current is null) return null;
            EnsureLeaseIdentity(lease, current.Definition);
            current = await AcquireCoreAsync(connection, transaction, lease, current, cancellationToken);
            return ToSnapshot(current);
        }, cancellationToken);
    }

    public Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeCreationAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, async (
            connection, transaction, current, token) =>
        {
            if (current.Definition.Kind != WorkspaceIsolationKind.GitWorktree)
                throw new WorkspaceCheckpointException(
                    "Only a Git worktree checkpoint can dispatch Git worktree creation.");
            if (current.State == WorkspaceCheckpointState.GitWorktreeCreateDispatched)
                return current;
            if (current.State != WorkspaceCheckpointState.Creating)
                throw InvalidTransition(
                    current.State,
                    WorkspaceCheckpointState.GitWorktreeCreateDispatched);
            if (current.MarkerHash is not null || current.ActivatedAt is not null)
                throw new WorkspaceCheckpointException(
                    "A Creating Git workspace contains unexpected activation evidence.");

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE agent.AgentWorkspaceCheckpoints
                SET State = @CreateDispatched,
                    LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
                WHERE WorkspaceId = @WorkspaceId AND Generation = @Generation
                  AND Kind = @GitWorktree AND State = @Creating
                  AND MarkerHash IS NULL AND ActivatedAt IS NULL
                  AND CleanupStartedAt IS NULL AND CleanedAt IS NULL;
                """;
            AddMutationParameters(command, lease, workspaceId, generation);
            command.Parameters.Add(new SqlParameter("@GitWorktree", SqlDbType.TinyInt)
            {
                Value = (byte)WorkspaceIsolationKind.GitWorktree
            });
            AddState(command, "@Creating", WorkspaceCheckpointState.Creating);
            AddState(
                command,
                "@CreateDispatched",
                WorkspaceCheckpointState.GitWorktreeCreateDispatched);
            await RequireSingleUpdateAsync(command, "dispatch Git worktree creation", token);
            return await ReloadAsync(connection, transaction, workspaceId, token);
        });

    public Task<WorkspaceCheckpointSnapshot> ActivateAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        string markerHash,
        CancellationToken cancellationToken = default)
    {
        ValidateHash(markerHash, nameof(markerHash));
        return MutateAsync(lease, workspaceId, generation, cancellationToken, async (
            connection, transaction, current, token) =>
        {
            if (current.State == WorkspaceCheckpointState.Active)
            {
                if (!string.Equals(current.MarkerHash, markerHash, StringComparison.Ordinal))
                    throw new WorkspaceCheckpointException(
                        "The active workspace marker hash is frozen and cannot be changed.");
                return current;
            }
            if (current.State is not (WorkspaceCheckpointState.Creating or
                WorkspaceCheckpointState.GitWorktreeCreateDispatched))
                throw InvalidTransition(current.State, WorkspaceCheckpointState.Active);
            if (current.MarkerHash is not null)
                throw new WorkspaceCheckpointException(
                    "A Creating workspace checkpoint unexpectedly contains a marker hash.");

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE agent.AgentWorkspaceCheckpoints
                SET State = @Active, MarkerHash = @MarkerHash, ActivatedAt = @Now,
                    LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
                WHERE WorkspaceId = @WorkspaceId AND Generation = @Generation
                  AND State IN (@Creating, @CreateDispatched) AND MarkerHash IS NULL;
                """;
            AddMutationParameters(command, lease, workspaceId, generation);
            AddState(command, "@Creating", WorkspaceCheckpointState.Creating);
            AddState(
                command,
                "@CreateDispatched",
                WorkspaceCheckpointState.GitWorktreeCreateDispatched);
            AddState(command, "@Active", WorkspaceCheckpointState.Active);
            command.Parameters.Add(new SqlParameter("@MarkerHash", SqlDbType.Char, 64) { Value = markerHash });
            await RequireSingleUpdateAsync(command, "activate the workspace checkpoint", token);
            return await ReloadAsync(connection, transaction, workspaceId, token);
        });
    }

    public Task<WorkspaceCheckpointSnapshot> BeginCleanupAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        WorkspaceCleanupIntent intent,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, async (
            connection, transaction, current, token) =>
        {
            ValidateCleanupIntent(current.Definition.Kind, intent);
            if (current.State is WorkspaceCheckpointState.CleanupPending or
                WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
                WorkspaceCheckpointState.GitWorktreeRemoved or
                WorkspaceCheckpointState.GitBranchDeletionDispatched or
                WorkspaceCheckpointState.Cleaned)
            {
                if (current.CleanupIntent != intent)
                    throw new WorkspaceCheckpointException(
                        "The workspace cleanup intent is frozen and cannot be changed.");
                return current;
            }
            if (current.State != WorkspaceCheckpointState.Active)
                throw InvalidTransition(current.State, WorkspaceCheckpointState.CleanupPending);
            if (current.MarkerHash is null)
                throw new WorkspaceCheckpointException(
                    "An Active workspace checkpoint must have a frozen marker hash before cleanup.");

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE agent.AgentWorkspaceCheckpoints
                SET State = @CleanupPending, CleanupMode = @CleanupMode,
                    CleanupBranchHeadObjectId = @CleanupBranchHeadObjectId, CleanupStartedAt = @Now,
                    LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
                WHERE WorkspaceId = @WorkspaceId AND Generation = @Generation
                  AND State = @Active AND MarkerHash IS NOT NULL
                  AND CleanupMode IS NULL AND CleanupBranchHeadObjectId IS NULL
                  AND CleanupStartedAt IS NULL;
                """;
            AddMutationParameters(command, lease, workspaceId, generation);
            AddState(command, "@Active", WorkspaceCheckpointState.Active);
            AddState(command, "@CleanupPending", WorkspaceCheckpointState.CleanupPending);
            command.Parameters.Add(new SqlParameter("@CleanupMode", SqlDbType.TinyInt)
            {
                Value = (byte)intent.Mode
            });
            AddNullable(
                command,
                "@CleanupBranchHeadObjectId",
                SqlDbType.NVarChar,
                HeadShaMax,
                intent.GitBranchHeadObjectId);
            await RequireSingleUpdateAsync(command, "begin workspace cleanup", token);
            return await ReloadAsync(connection, transaction, workspaceId, token);
        });

    public Task<WorkspaceCheckpointSnapshot> DispatchGitWorktreeRemovalAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, async (
            connection, transaction, current, token) =>
        {
            EnsureGitCleanupCheckpoint(current);
            if (current.State == WorkspaceCheckpointState.GitWorktreeRemovalDispatched)
                return current;
            if (current.State != WorkspaceCheckpointState.CleanupPending)
                throw InvalidTransition(
                    current.State,
                    WorkspaceCheckpointState.GitWorktreeRemovalDispatched);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE agent.AgentWorkspaceCheckpoints
                SET State = @RemovalDispatched,
                    LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
                WHERE WorkspaceId = @WorkspaceId AND Generation = @Generation
                  AND Kind = @GitWorktree AND State = @CleanupPending
                  AND MarkerHash IS NOT NULL AND CleanupMode IS NOT NULL
                  AND CleanupBranchHeadObjectId IS NOT NULL AND CleanupStartedAt IS NOT NULL;
                """;
            AddMutationParameters(command, lease, workspaceId, generation);
            command.Parameters.Add(new SqlParameter("@GitWorktree", SqlDbType.TinyInt)
            {
                Value = (byte)WorkspaceIsolationKind.GitWorktree
            });
            AddState(command, "@CleanupPending", WorkspaceCheckpointState.CleanupPending);
            AddState(
                command,
                "@RemovalDispatched",
                WorkspaceCheckpointState.GitWorktreeRemovalDispatched);
            await RequireSingleUpdateAsync(command, "dispatch Git worktree removal", token);
            return await ReloadAsync(connection, transaction, workspaceId, token);
        });

    public Task<WorkspaceCheckpointSnapshot> ConfirmGitWorktreeRemovedAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, async (
            connection, transaction, current, token) =>
        {
            EnsureGitCleanupCheckpoint(current);
            if (current.State == WorkspaceCheckpointState.GitWorktreeRemoved)
                return current;
            if (current.State is not (WorkspaceCheckpointState.CleanupPending or
                WorkspaceCheckpointState.GitWorktreeRemovalDispatched))
            {
                throw InvalidTransition(
                    current.State,
                    WorkspaceCheckpointState.GitWorktreeRemoved);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE agent.AgentWorkspaceCheckpoints
                SET State = @WorktreeRemoved,
                    LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
                WHERE WorkspaceId = @WorkspaceId AND Generation = @Generation
                  AND Kind = @GitWorktree AND State IN (@CleanupPending, @RemovalDispatched)
                  AND MarkerHash IS NOT NULL AND CleanupMode IS NOT NULL
                  AND CleanupBranchHeadObjectId IS NOT NULL AND CleanupStartedAt IS NOT NULL;
                """;
            AddMutationParameters(command, lease, workspaceId, generation);
            command.Parameters.Add(new SqlParameter("@GitWorktree", SqlDbType.TinyInt)
            {
                Value = (byte)WorkspaceIsolationKind.GitWorktree
            });
            AddState(command, "@CleanupPending", WorkspaceCheckpointState.CleanupPending);
            AddState(
                command,
                "@RemovalDispatched",
                WorkspaceCheckpointState.GitWorktreeRemovalDispatched);
            AddState(command, "@WorktreeRemoved", WorkspaceCheckpointState.GitWorktreeRemoved);
            await RequireSingleUpdateAsync(command, "confirm Git worktree removal", token);
            return await ReloadAsync(connection, transaction, workspaceId, token);
        });

    public Task<WorkspaceCheckpointSnapshot> DispatchGitBranchDeletionAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, async (
            connection, transaction, current, token) =>
        {
            EnsureGitCleanupCheckpoint(current);
            if (current.CleanupIntent?.Mode != WorkspaceCleanupMode.Delete)
                throw new WorkspaceCheckpointException(
                    "Git branch deletion requires a frozen delete cleanup intent.");
            if (current.State == WorkspaceCheckpointState.GitBranchDeletionDispatched)
                return current;
            if (current.State != WorkspaceCheckpointState.GitWorktreeRemoved)
                throw InvalidTransition(
                    current.State,
                    WorkspaceCheckpointState.GitBranchDeletionDispatched);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE agent.AgentWorkspaceCheckpoints
                SET State = @BranchDeletionDispatched,
                    LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
                WHERE WorkspaceId = @WorkspaceId AND Generation = @Generation
                  AND Kind = @GitWorktree AND State = @WorktreeRemoved
                  AND MarkerHash IS NOT NULL AND CleanupMode = @DeleteMode
                  AND CleanupBranchHeadObjectId IS NOT NULL AND CleanupStartedAt IS NOT NULL;
                """;
            AddMutationParameters(command, lease, workspaceId, generation);
            command.Parameters.Add(new SqlParameter("@GitWorktree", SqlDbType.TinyInt)
            {
                Value = (byte)WorkspaceIsolationKind.GitWorktree
            });
            command.Parameters.Add(new SqlParameter("@DeleteMode", SqlDbType.TinyInt)
            {
                Value = (byte)WorkspaceCleanupMode.Delete
            });
            AddState(command, "@WorktreeRemoved", WorkspaceCheckpointState.GitWorktreeRemoved);
            AddState(
                command,
                "@BranchDeletionDispatched",
                WorkspaceCheckpointState.GitBranchDeletionDispatched);
            await RequireSingleUpdateAsync(command, "dispatch Git branch deletion", token);
            return await ReloadAsync(connection, transaction, workspaceId, token);
        });

    public Task<WorkspaceCheckpointSnapshot> CompleteCleanupAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken = default) =>
        MutateAsync(lease, workspaceId, generation, cancellationToken, async (
            connection, transaction, current, token) =>
        {
            if (current.State == WorkspaceCheckpointState.Cleaned) return current;
            if (current.MarkerHash is null || current.CleanupStartedAt is null || current.CleanupIntent is null)
                throw new WorkspaceCheckpointException(
                    "A cleanup checkpoint is missing marker, intent, or lifecycle evidence.");

            var expectedState = current.Definition.Kind switch
            {
                WorkspaceIsolationKind.RestrictedCopy => WorkspaceCheckpointState.CleanupPending,
                WorkspaceIsolationKind.GitWorktree when
                    current.CleanupIntent.Mode == WorkspaceCleanupMode.PreserveGitBranch =>
                    WorkspaceCheckpointState.GitWorktreeRemoved,
                WorkspaceIsolationKind.GitWorktree when
                    current.CleanupIntent.Mode == WorkspaceCleanupMode.Delete =>
                    WorkspaceCheckpointState.GitBranchDeletionDispatched,
                _ => throw new WorkspaceCheckpointException(
                    "The workspace cleanup intent is not supported for completion.")
            };
            if (current.State != expectedState)
                throw InvalidTransition(current.State, WorkspaceCheckpointState.Cleaned);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE agent.AgentWorkspaceCheckpoints
                SET State = @Cleaned, CleanedAt = @Now,
                    LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
                WHERE WorkspaceId = @WorkspaceId AND Generation = @Generation
                  AND State = @ExpectedState AND MarkerHash IS NOT NULL
                  AND CleanupMode IS NOT NULL AND CleanupStartedAt IS NOT NULL;
                """;
            AddMutationParameters(command, lease, workspaceId, generation);
            AddState(command, "@ExpectedState", expectedState);
            AddState(command, "@Cleaned", WorkspaceCheckpointState.Cleaned);
            await RequireSingleUpdateAsync(command, "complete workspace cleanup", token);
            return await ReloadAsync(connection, transaction, workspaceId, token);
        });

    public Task<WorkspaceCheckpointSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        string reasonCode,
        CancellationToken cancellationToken = default)
    {
        reasonCode = ValidateCode(reasonCode, ErrorCodeMax, nameof(reasonCode));
        return MutateAsync(lease, workspaceId, generation, cancellationToken, async (
            connection, transaction, current, token) =>
        {
            if (current.State == WorkspaceCheckpointState.ManualRecovery)
            {
                if (!string.Equals(current.FailureClass, ManualRecoveryFailureClass, StringComparison.Ordinal) ||
                    !string.Equals(current.ErrorCode, reasonCode, StringComparison.Ordinal))
                    throw new WorkspaceCheckpointException(
                        "The workspace manual-recovery reason is frozen and cannot be changed.");
                return current;
            }
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
                UPDATE agent.AgentWorkspaceCheckpoints
                SET State = @ManualRecovery, FailureClass = @FailureClass, ErrorCode = @ErrorCode,
                    ManualRecoveryAt = @Now, LastLeaseOwner = @LeaseOwner,
                    LastFencingToken = @FencingToken, UpdatedAt = @Now
                WHERE WorkspaceId = @WorkspaceId AND Generation = @Generation
                  AND State IN
                  (
                      @Creating, @Active, @CleanupPending, @Cleaned, @CreateDispatched,
                      @RemovalDispatched, @WorktreeRemoved, @BranchDeletionDispatched
                  );
                """;
            AddMutationParameters(command, lease, workspaceId, generation);
            AddState(command, "@Creating", WorkspaceCheckpointState.Creating);
            AddState(command, "@Active", WorkspaceCheckpointState.Active);
            AddState(command, "@CleanupPending", WorkspaceCheckpointState.CleanupPending);
            AddState(command, "@Cleaned", WorkspaceCheckpointState.Cleaned);
            AddState(
                command,
                "@CreateDispatched",
                WorkspaceCheckpointState.GitWorktreeCreateDispatched);
            AddState(
                command,
                "@RemovalDispatched",
                WorkspaceCheckpointState.GitWorktreeRemovalDispatched);
            AddState(command, "@WorktreeRemoved", WorkspaceCheckpointState.GitWorktreeRemoved);
            AddState(
                command,
                "@BranchDeletionDispatched",
                WorkspaceCheckpointState.GitBranchDeletionDispatched);
            AddState(command, "@ManualRecovery", WorkspaceCheckpointState.ManualRecovery);
            command.Parameters.Add(new SqlParameter("@FailureClass", SqlDbType.NVarChar, FailureClassMax)
            {
                Value = ManualRecoveryFailureClass
            });
            command.Parameters.Add(new SqlParameter("@ErrorCode", SqlDbType.NVarChar, ErrorCodeMax)
            {
                Value = reasonCode
            });
            await RequireSingleUpdateAsync(command, "mark the workspace for manual recovery", token);
            return await ReloadAsync(connection, transaction, workspaceId, token);
        });
    }

    private Task<WorkspaceCheckpointSnapshot> MutateAsync(
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation,
        CancellationToken cancellationToken,
        Func<SqlConnection, SqlTransaction, PersistedCheckpoint, CancellationToken, Task<PersistedCheckpoint>> mutation)
    {
        ValidateLease(lease);
        ValidateWorkspaceIdentity(workspaceId, generation);
        return ExecuteSerializableAsync(async (connection, transaction) =>
        {
            await ValidateLeaseAndAttemptAsync(connection, transaction, lease, cancellationToken);
            var current = await LoadByWorkspaceIdAsync(connection, transaction, workspaceId, cancellationToken)
                ?? throw new WorkspaceCheckpointException(
                    $"Workspace checkpoint {workspaceId:N} was not found.");
            if (current.Definition.Generation != generation)
                throw new WorkspaceCheckpointException(
                    "The workspace generation does not match the durable checkpoint.");
            EnsureLeaseIdentity(lease, current.Definition);
            current = await AcquireCoreAsync(connection, transaction, lease, current, cancellationToken);
            return ToSnapshot(await mutation(connection, transaction, current, cancellationToken));
        }, cancellationToken);
    }

    private static async Task ValidateLeaseAndAttemptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            SELECT 1
            FROM agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobs))
            INNER JOIN agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))
                ON r.JobId = j.JobId
            WHERE j.JobId = @JobId AND j.LeaseOwner = @LeaseOwner
              AND j.FencingToken = @FencingToken AND j.LeaseExpiresAt > @Now
              AND r.RunAttemptId = @RunAttemptId AND r.RunId = @RunId
              AND r.AttemptNo = @AttemptNo AND r.Status = @Running;
            """;
        AddLeaseParameters(command, lease);
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt)
        {
            Value = (byte)RunAttemptStatus.Running
        });
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw LeaseRejected(lease);
    }

    private static async Task InsertAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        WorkspaceCheckpointDefinition definition,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            INSERT agent.AgentWorkspaceCheckpoints
            (
                WorkspaceId, RunAttemptId, JobId, RunId, AttemptNo, Generation,
                CanonicalRoot, CanonicalSourcePath, SourceIdentity, Kind, ProjectRelativePath,
                RepositoryRoot, RepositoryIdentity, WorktreeRoot, TemporaryBranch, BaseHeadSha,
                SourceBranch, SourceStatus, State, MarkerHash, CleanupMode, CleanupBranchHeadObjectId,
                FailureClass, ErrorCode, LastLeaseOwner, LastFencingToken, CreatedAt, UpdatedAt,
                ActivatedAt, CleanupStartedAt, CleanedAt, ManualRecoveryAt
            )
            VALUES
            (
                @WorkspaceId, @RunAttemptId, @JobId, @RunId, @AttemptNo, @Generation,
                @CanonicalRoot, @CanonicalSourcePath, @SourceIdentity, @Kind, @ProjectRelativePath,
                @RepositoryRoot, @RepositoryIdentity, @WorktreeRoot, @TemporaryBranch, @BaseHeadSha,
                @SourceBranch, @SourceStatus, @Creating, NULL, NULL, NULL, NULL, NULL,
                @LeaseOwner, @FencingToken, @Now, @Now, NULL, NULL, NULL, NULL
            );
            """;
        AddDefinitionParameters(command, definition);
        AddLeaseParameters(command, lease);
        AddState(command, "@Creating", WorkspaceCheckpointState.Creating);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new WorkspaceCheckpointException("The workspace checkpoint could not be created.");
    }

    private static Task<PersistedCheckpoint?> LoadByRunAttemptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid runAttemptId,
        CancellationToken cancellationToken) =>
        LoadAsync(
            connection,
            transaction,
            " FROM agent.AgentWorkspaceCheckpoints WITH (UPDLOCK, HOLDLOCK, INDEX(UQ_AgentWorkspaceCheckpoints_RunAttempt)) WHERE RunAttemptId = @Identity",
            runAttemptId,
            cancellationToken);

    private static Task<PersistedCheckpoint?> LoadByWorkspaceIdAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid workspaceId,
        CancellationToken cancellationToken) =>
        LoadAsync(
            connection,
            transaction,
            " FROM agent.AgentWorkspaceCheckpoints WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentWorkspaceCheckpoints)) WHERE WorkspaceId = @Identity",
            workspaceId,
            cancellationToken);

    private static async Task<PersistedCheckpoint?> LoadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string predicate,
        Guid identity,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = CheckpointSelect + predicate + ";";
        command.Parameters.Add(new SqlParameter("@Identity", SqlDbType.UniqueIdentifier) { Value = identity });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var checkpoint = ReadCheckpoint(reader);
        if (await reader.ReadAsync(cancellationToken))
            throw new WorkspaceCheckpointException(
                "Multiple workspace checkpoints were found for one durable identity.");
        return checkpoint;
    }

    private static async Task<PersistedCheckpoint> AcquireCoreAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AgentJournalExecutionLease lease,
        PersistedCheckpoint current,
        CancellationToken cancellationToken)
    {
        var owner = NormalizeLeaseOwner(lease.LeaseOwner);
        if (lease.FencingToken < current.LastFencingToken)
            throw new WorkspaceCheckpointConcurrencyException(
                "The workspace checkpoint rejected a stale fencing token.");
        if (lease.FencingToken == current.LastFencingToken)
        {
            if (!string.Equals(owner, current.LastLeaseOwner, StringComparison.Ordinal))
                throw new WorkspaceCheckpointConcurrencyException(
                    "The workspace checkpoint fencing token is owned by another worker.");
            return current;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            UPDATE agent.AgentWorkspaceCheckpoints
            SET LastLeaseOwner = @LeaseOwner, LastFencingToken = @FencingToken, UpdatedAt = @Now
            WHERE WorkspaceId = @WorkspaceId AND LastFencingToken = @PreviousFencingToken;
            """;
        command.Parameters.Add(new SqlParameter("@WorkspaceId", SqlDbType.UniqueIdentifier)
        {
            Value = current.Definition.WorkspaceId
        });
        command.Parameters.Add(new SqlParameter("@PreviousFencingToken", SqlDbType.BigInt)
        {
            Value = current.LastFencingToken
        });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = owner
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = lease.FencingToken
        });
        await RequireSingleUpdateAsync(command, "acquire the workspace checkpoint fence", cancellationToken);
        return await ReloadAsync(connection, transaction, current.Definition.WorkspaceId, cancellationToken);
    }

    private static async Task<PersistedCheckpoint> ReloadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid workspaceId,
        CancellationToken cancellationToken) =>
        await LoadByWorkspaceIdAsync(connection, transaction, workspaceId, cancellationToken)
        ?? throw new WorkspaceCheckpointException(
            "The workspace checkpoint disappeared during a state transition.");

    private Task<T> ExecuteSerializableAsync<T>(
        Func<SqlConnection, SqlTransaction, Task<T>> action,
        CancellationToken cancellationToken) =>
        SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(
            SqlServerDeadlockRetryComponent.WorkspaceCheckpointStore,
            async retryCancellationToken =>
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync(retryCancellationToken);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                    IsolationLevel.Serializable, retryCancellationToken);
                try
                {
                    var result = await action(connection, transaction);
                    await transaction.CommitAsync(retryCancellationToken);
                    return result;
                }
                catch (SqlException exception) when (exception.Number is 2601 or 2627)
                {
                    await TryRollbackAsync(transaction);
                    throw new WorkspaceCheckpointException(
                        "SQL Server rejected a duplicate workspace checkpoint identity.", exception);
                }
                catch
                {
                    await TryRollbackAsync(transaction);
                    throw;
                }
            },
            cancellationToken);

    private static async Task TryRollbackAsync(SqlTransaction transaction)
    {
        try
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // SQL Server may already have rolled the transaction back.
        }
        catch (SqlException)
        {
            // Preserve the original persistence exception.
        }
    }

    private static async Task RequireSingleUpdateAsync(
        SqlCommand command,
        string action,
        CancellationToken cancellationToken)
    {
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new WorkspaceCheckpointConcurrencyException(
                $"Could not {action} because the checkpoint changed concurrently.");
    }

    private static PersistedCheckpoint ReadCheckpoint(SqlDataReader reader)
    {
        WorkspaceCheckpointDefinition definition;
        WorkspaceCheckpointState state;
        try
        {
            definition = new WorkspaceCheckpointDefinition
            {
                WorkspaceId = reader.GetGuid(0),
                RunAttemptId = reader.GetGuid(1),
                JobId = reader.GetGuid(2),
                RunId = reader.GetGuid(3),
                AttemptNo = reader.GetInt32(4),
                Generation = reader.GetGuid(5),
                CanonicalRoot = reader.GetString(6),
                CanonicalSourcePath = reader.GetString(7),
                SourceIdentity = reader.GetString(8),
                Kind = (WorkspaceIsolationKind)reader.GetByte(9),
                ProjectRelativePath = reader.GetString(10),
                RepositoryRoot = GetNullableString(reader, 11),
                RepositoryIdentity = GetNullableString(reader, 12),
                WorktreeRoot = GetNullableString(reader, 13),
                TemporaryBranch = GetNullableString(reader, 14),
                BaseHeadSha = GetNullableString(reader, 15),
                SourceBranch = GetNullableString(reader, 16),
                SourceStatus = GetNullableString(reader, 17)
            };
            state = (WorkspaceCheckpointState)reader.GetByte(18);
            ValidateDefinition(definition);
            if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidCastException)
        {
            throw new WorkspaceCheckpointException(
                "The persisted workspace checkpoint definition is invalid.", exception);
        }

        WorkspaceCleanupIntent? cleanupIntent = null;
        if (!reader.IsDBNull(20))
        {
            cleanupIntent = new WorkspaceCleanupIntent
            {
                Mode = (WorkspaceCleanupMode)reader.GetByte(20),
                GitBranchHeadObjectId = GetNullableString(reader, 21)
            };
        }
        else if (!reader.IsDBNull(21))
        {
            throw new WorkspaceCheckpointException(
                "The persisted workspace cleanup branch object ID has no cleanup mode.");
        }

        var checkpoint = new PersistedCheckpoint(
            definition,
            state,
            GetNullableString(reader, 19),
            cleanupIntent,
            GetNullableString(reader, 22),
            GetNullableString(reader, 23),
            reader.GetString(24),
            reader.GetInt64(25),
            reader.GetDateTimeOffset(26),
            reader.GetDateTimeOffset(27),
            GetNullableDateTimeOffset(reader, 28),
            GetNullableDateTimeOffset(reader, 29),
            GetNullableDateTimeOffset(reader, 30),
            GetNullableDateTimeOffset(reader, 31));
        ValidatePersisted(checkpoint);
        return checkpoint;
    }

    private static void EnsureGitCleanupCheckpoint(PersistedCheckpoint checkpoint)
    {
        if (checkpoint.Definition.Kind != WorkspaceIsolationKind.GitWorktree)
            throw new WorkspaceCheckpointException(
                "Git cleanup dispatch states require a Git worktree checkpoint.");
        if (checkpoint.MarkerHash is null || checkpoint.ActivatedAt is null ||
            checkpoint.CleanupIntent is null || checkpoint.CleanupStartedAt is null)
        {
            throw new WorkspaceCheckpointException(
                "Git cleanup dispatch requires frozen marker, activation, and cleanup intent evidence.");
        }
    }

    private static void ValidatePersisted(PersistedCheckpoint checkpoint)
    {
        try
        {
            ValidateRequired(checkpoint.LastLeaseOwner, LeaseOwnerMax, nameof(checkpoint.LastLeaseOwner));
            if (checkpoint.LastFencingToken <= 0)
                throw new ArgumentOutOfRangeException(nameof(checkpoint.LastFencingToken));
            if (checkpoint.MarkerHash is not null)
                ValidateHash(checkpoint.MarkerHash, nameof(checkpoint.MarkerHash));
            if (checkpoint.CleanupIntent is not null)
                ValidateCleanupIntent(checkpoint.Definition.Kind, checkpoint.CleanupIntent);
            if ((checkpoint.CleanupStartedAt is null) != (checkpoint.CleanupIntent is null))
                throw new ArgumentException("Workspace cleanup intent and lifecycle evidence are inconsistent.");
            if (!Enum.IsDefined(checkpoint.State))
                throw new ArgumentException("Workspace checkpoint state is invalid.");
            if (checkpoint.State is WorkspaceCheckpointState.Active or
                WorkspaceCheckpointState.CleanupPending or WorkspaceCheckpointState.Cleaned or
                WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
                WorkspaceCheckpointState.GitWorktreeRemoved or
                WorkspaceCheckpointState.GitBranchDeletionDispatched)
            {
                if (checkpoint.MarkerHash is null || checkpoint.ActivatedAt is null)
                    throw new ArgumentException("Active workspace lifecycle evidence is incomplete.");
            }
            if (checkpoint.State is WorkspaceCheckpointState.Creating or
                WorkspaceCheckpointState.GitWorktreeCreateDispatched)
            {
                if (checkpoint.MarkerHash is not null || checkpoint.ActivatedAt is not null ||
                    checkpoint.CleanupStartedAt is not null || checkpoint.CleanedAt is not null)
                {
                    throw new ArgumentException("Creating workspace lifecycle evidence is inconsistent.");
                }
            }
            if ((checkpoint.State is WorkspaceCheckpointState.GitWorktreeCreateDispatched or
                    WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
                    WorkspaceCheckpointState.GitWorktreeRemoved or
                    WorkspaceCheckpointState.GitBranchDeletionDispatched) &&
                checkpoint.Definition.Kind != WorkspaceIsolationKind.GitWorktree)
            {
                throw new ArgumentException("Git dispatch state requires a Git worktree checkpoint.");
            }
            if ((checkpoint.State is WorkspaceCheckpointState.CleanupPending or
                    WorkspaceCheckpointState.Cleaned or
                    WorkspaceCheckpointState.GitWorktreeRemovalDispatched or
                    WorkspaceCheckpointState.GitWorktreeRemoved or
                    WorkspaceCheckpointState.GitBranchDeletionDispatched) &&
                checkpoint.CleanupStartedAt is null)
            {
                throw new ArgumentException("Cleanup lifecycle evidence is incomplete.");
            }
            if (checkpoint.State == WorkspaceCheckpointState.GitBranchDeletionDispatched &&
                checkpoint.CleanupIntent?.Mode != WorkspaceCleanupMode.Delete)
            {
                throw new ArgumentException("Branch-deletion dispatch requires delete cleanup mode.");
            }
            if (checkpoint.State == WorkspaceCheckpointState.Cleaned && checkpoint.CleanedAt is null)
                throw new ArgumentException("Cleaned workspace lifecycle evidence is incomplete.");
            if (checkpoint.State == WorkspaceCheckpointState.ManualRecovery)
            {
                if (!string.Equals(checkpoint.FailureClass, ManualRecoveryFailureClass, StringComparison.Ordinal) ||
                    checkpoint.ErrorCode is null || checkpoint.ManualRecoveryAt is null)
                    throw new ArgumentException("Manual-recovery evidence is incomplete.");
                ValidateCode(checkpoint.ErrorCode, ErrorCodeMax, nameof(checkpoint.ErrorCode));
            }
            else if (checkpoint.FailureClass is not null || checkpoint.ErrorCode is not null ||
                     checkpoint.ManualRecoveryAt is not null)
                throw new ArgumentException("Non-recovery workspace contains manual-recovery evidence.");
            if (checkpoint.UpdatedAt < checkpoint.CreatedAt)
                throw new ArgumentException("Workspace checkpoint timestamps are inconsistent.");
        }
        catch (Exception exception) when (exception is ArgumentException or WorkspaceCheckpointException)
        {
            throw new WorkspaceCheckpointException(
                "The persisted workspace checkpoint state is invalid.", exception);
        }
    }

    private static WorkspaceCheckpointSnapshot ToSnapshot(PersistedCheckpoint checkpoint) => new()
    {
        Definition = checkpoint.Definition,
        State = checkpoint.State,
        LastLeaseOwner = checkpoint.LastLeaseOwner,
        LastFencingToken = checkpoint.LastFencingToken,
        MarkerHash = checkpoint.MarkerHash,
        CleanupIntent = checkpoint.CleanupIntent,
        ManualRecoveryReason = checkpoint.ErrorCode,
        CreatedAt = checkpoint.CreatedAt,
        UpdatedAt = checkpoint.UpdatedAt
    };

    private static void EnsureStableDefinition(
        WorkspaceCheckpointDefinition existing,
        WorkspaceCheckpointDefinition proposed)
    {
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (existing.JobId != proposed.JobId || existing.RunId != proposed.RunId ||
            existing.RunAttemptId != proposed.RunAttemptId || existing.AttemptNo != proposed.AttemptNo ||
            existing.Kind != proposed.Kind ||
            !string.Equals(existing.CanonicalRoot, proposed.CanonicalRoot, pathComparison) ||
            !string.Equals(existing.CanonicalSourcePath, proposed.CanonicalSourcePath, pathComparison) ||
            !string.Equals(existing.SourceIdentity, proposed.SourceIdentity, StringComparison.Ordinal) ||
            !string.Equals(existing.ProjectRelativePath, proposed.ProjectRelativePath, pathComparison) ||
            !string.Equals(existing.RepositoryRoot, proposed.RepositoryRoot, pathComparison) ||
            !string.Equals(existing.RepositoryIdentity, proposed.RepositoryIdentity, StringComparison.Ordinal) ||
            !string.Equals(existing.WorktreeRoot, proposed.WorktreeRoot, pathComparison) ||
            !string.Equals(existing.TemporaryBranch, proposed.TemporaryBranch, StringComparison.Ordinal) ||
            !string.Equals(existing.BaseHeadSha, proposed.BaseHeadSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(existing.SourceBranch, proposed.SourceBranch, StringComparison.Ordinal) ||
            !string.Equals(existing.SourceStatus, proposed.SourceStatus, StringComparison.Ordinal))
            throw new WorkspaceCheckpointException(
                "The proposed workspace definition conflicts with the durable checkpoint.");
    }

    private static void EnsureLeaseIdentity(
        AgentJournalExecutionLease lease,
        WorkspaceCheckpointDefinition definition)
    {
        if (lease.JobId != definition.JobId || lease.RunId != definition.RunId ||
            lease.RunAttemptId != definition.RunAttemptId || lease.AttemptNo != definition.AttemptNo)
            throw new WorkspaceCheckpointException(
                "The execution lease identity does not match the workspace checkpoint.");
    }

    private static void ValidateLease(AgentJournalExecutionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.JobId == Guid.Empty || lease.RunId == Guid.Empty || lease.RunAttemptId == Guid.Empty)
            throw new ArgumentException("A workspace checkpoint lease contains an empty identity.", nameof(lease));
        if (lease.AttemptNo <= 0 || lease.FencingToken <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(lease), "A workspace checkpoint lease contains an invalid attempt or fence.");
        NormalizeLeaseOwner(lease.LeaseOwner);
    }

    private static void ValidateDefinition(WorkspaceCheckpointDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.JobId == Guid.Empty || definition.RunId == Guid.Empty ||
            definition.RunAttemptId == Guid.Empty || definition.WorkspaceId == Guid.Empty ||
            definition.Generation == Guid.Empty)
            throw new ArgumentException("Workspace checkpoint identities cannot be empty.", nameof(definition));
        if (definition.AttemptNo <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(definition), "Workspace checkpoint attempt number must be positive.");
        if (!Enum.IsDefined(definition.Kind))
            throw new ArgumentOutOfRangeException(nameof(definition.Kind));

        ValidateRequired(definition.CanonicalRoot, PathMax, nameof(definition.CanonicalRoot));
        ValidateRequired(definition.CanonicalSourcePath, PathMax, nameof(definition.CanonicalSourcePath));
        ValidateHash(definition.SourceIdentity, nameof(definition.SourceIdentity));
        ValidateRequired(definition.ProjectRelativePath, ProjectPathMax, nameof(definition.ProjectRelativePath));
        ValidateOptional(definition.SourceBranch, BranchMax, nameof(definition.SourceBranch));
        ValidateOptional(definition.SourceStatus, SourceStatusMax, nameof(definition.SourceStatus));

        if (definition.Kind == WorkspaceIsolationKind.GitWorktree)
        {
            ValidateRequired(definition.RepositoryRoot, PathMax, nameof(definition.RepositoryRoot));
            ValidateHash(definition.RepositoryIdentity, nameof(definition.RepositoryIdentity));
            ValidateRequired(definition.WorktreeRoot, PathMax, nameof(definition.WorktreeRoot));
            ValidateRequired(definition.TemporaryBranch, BranchMax, nameof(definition.TemporaryBranch));
            ValidateRequired(definition.BaseHeadSha, HeadShaMax, nameof(definition.BaseHeadSha));
        }
        else if (definition.RepositoryRoot is not null || definition.RepositoryIdentity is not null ||
                 definition.WorktreeRoot is not null || definition.TemporaryBranch is not null ||
                 definition.BaseHeadSha is not null)
            throw new ArgumentException(
                "Restricted-copy checkpoints cannot contain Git worktree metadata.", nameof(definition));
    }

    private static void ValidateWorkspaceIdentity(Guid workspaceId, Guid generation)
    {
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace ID cannot be empty.", nameof(workspaceId));
        if (generation == Guid.Empty)
            throw new ArgumentException("Workspace generation cannot be empty.", nameof(generation));
    }

    private static string NormalizeLeaseOwner(string owner)
    {
        ValidateRequired(owner, LeaseOwnerMax, nameof(owner));
        var normalized = owner.Trim();
        if (!string.Equals(owner, normalized, StringComparison.Ordinal))
            throw new ArgumentException("Lease owner cannot contain surrounding whitespace.", nameof(owner));
        return normalized;
    }

    private static string ValidateCode(string value, int maximumLength, string parameterName)
    {
        ValidateRequired(value, maximumLength, parameterName);
        var normalized = value.Trim();
        if (!string.Equals(value, normalized, StringComparison.Ordinal) ||
            value.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            throw new ArgumentException(
                "A workspace checkpoint reason code must be a compact non-whitespace token.", parameterName);
        return normalized;
    }

    private static void ValidateRequired(string? value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A workspace checkpoint value cannot be empty.", parameterName);
        ValidateLengthAndNull(value, maximumLength, parameterName);
    }

    private static void ValidateOptional(string? value, int maximumLength, string parameterName)
    {
        if (value is not null) ValidateLengthAndNull(value, maximumLength, parameterName);
    }

    private static void ValidateLengthAndNull(string value, int maximumLength, string parameterName)
    {
        if (value.Length > maximumLength)
            throw new ArgumentOutOfRangeException(
                parameterName, value.Length,
                $"A workspace checkpoint value cannot exceed {maximumLength} UTF-16 code units.");
        if (value.Contains('\0'))
            throw new ArgumentException("A workspace checkpoint value cannot contain NUL.", parameterName);
    }

    private static void ValidateHash(string? value, string parameterName)
    {
        if (value is null || value.Length != 64 || value.Any(character =>
                !((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'))))
            throw new ArgumentException(
                "A workspace checkpoint SHA-256 value must contain 64 lower-case hexadecimal characters.",
                parameterName);
    }

    private static void ValidateCleanupIntent(
        WorkspaceIsolationKind kind,
        WorkspaceCleanupIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (!Enum.IsDefined(intent.Mode))
            throw new ArgumentOutOfRangeException(nameof(intent), "Workspace cleanup mode is invalid.");
        if (kind == WorkspaceIsolationKind.RestrictedCopy)
        {
            if (intent.Mode != WorkspaceCleanupMode.Delete || intent.GitBranchHeadObjectId is not null)
                throw new WorkspaceCheckpointException(
                    "Restricted-copy cleanup must delete without a Git branch object ID.");
            return;
        }
        if (kind != WorkspaceIsolationKind.GitWorktree)
            throw new WorkspaceCheckpointException("Workspace isolation kind is not supported for cleanup.");
        if (intent.GitBranchHeadObjectId is null ||
            (intent.GitBranchHeadObjectId.Length != 40 && intent.GitBranchHeadObjectId.Length != 64) ||
            intent.GitBranchHeadObjectId.Any(character =>
                !((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'))))
            throw new WorkspaceCheckpointException(
                "Git cleanup requires a lower-case full 40- or 64-character object ID.");
    }

    private static void AddLeaseParameters(SqlCommand command, AgentJournalExecutionLease lease)
    {
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier) { Value = lease.RunId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = lease.RunAttemptId
        });
        command.Parameters.Add(new SqlParameter("@AttemptNo", SqlDbType.Int) { Value = lease.AttemptNo });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = NormalizeLeaseOwner(lease.LeaseOwner)
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = lease.FencingToken
        });
    }

    private static void AddDefinitionParameters(SqlCommand command, WorkspaceCheckpointDefinition definition)
    {
        command.Parameters.Add(new SqlParameter("@WorkspaceId", SqlDbType.UniqueIdentifier)
        {
            Value = definition.WorkspaceId
        });
        command.Parameters.Add(new SqlParameter("@Generation", SqlDbType.UniqueIdentifier)
        {
            Value = definition.Generation
        });
        command.Parameters.Add(new SqlParameter("@CanonicalRoot", SqlDbType.NVarChar, PathMax)
        {
            Value = definition.CanonicalRoot
        });
        command.Parameters.Add(new SqlParameter("@CanonicalSourcePath", SqlDbType.NVarChar, PathMax)
        {
            Value = definition.CanonicalSourcePath
        });
        command.Parameters.Add(new SqlParameter("@SourceIdentity", SqlDbType.Char, 64)
        {
            Value = definition.SourceIdentity
        });
        command.Parameters.Add(new SqlParameter("@Kind", SqlDbType.TinyInt) { Value = (byte)definition.Kind });
        command.Parameters.Add(new SqlParameter("@ProjectRelativePath", SqlDbType.NVarChar, ProjectPathMax)
        {
            Value = definition.ProjectRelativePath
        });
        AddNullable(command, "@RepositoryRoot", SqlDbType.NVarChar, PathMax, definition.RepositoryRoot);
        AddNullable(command, "@RepositoryIdentity", SqlDbType.Char, 64, definition.RepositoryIdentity);
        AddNullable(command, "@WorktreeRoot", SqlDbType.NVarChar, PathMax, definition.WorktreeRoot);
        AddNullable(command, "@TemporaryBranch", SqlDbType.NVarChar, BranchMax, definition.TemporaryBranch);
        AddNullable(command, "@BaseHeadSha", SqlDbType.NVarChar, HeadShaMax, definition.BaseHeadSha);
        AddNullable(command, "@SourceBranch", SqlDbType.NVarChar, BranchMax, definition.SourceBranch);
        AddNullable(command, "@SourceStatus", SqlDbType.NVarChar, SourceStatusMax, definition.SourceStatus);
    }

    private static void AddMutationParameters(
        SqlCommand command,
        AgentJournalExecutionLease lease,
        Guid workspaceId,
        Guid generation)
    {
        command.Parameters.Add(new SqlParameter("@WorkspaceId", SqlDbType.UniqueIdentifier) { Value = workspaceId });
        command.Parameters.Add(new SqlParameter("@Generation", SqlDbType.UniqueIdentifier) { Value = generation });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, LeaseOwnerMax)
        {
            Value = NormalizeLeaseOwner(lease.LeaseOwner)
        });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
        {
            Value = lease.FencingToken
        });
    }

    private static void AddNullable(
        SqlCommand command,
        string name,
        SqlDbType type,
        int size,
        string? value) =>
        command.Parameters.Add(new SqlParameter(name, type, size) { Value = value ?? (object)DBNull.Value });

    private static void AddState(SqlCommand command, string name, WorkspaceCheckpointState state) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.TinyInt) { Value = (byte)state });

    private static string? GetNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? GetNullableDateTimeOffset(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDateTimeOffset(ordinal);

    private static WorkspaceCheckpointConcurrencyException LeaseRejected(AgentJournalExecutionLease lease) =>
        new(
            $"The workspace checkpoint lease for job {lease.JobId}, run attempt {lease.RunAttemptId}, " +
            $"owner '{lease.LeaseOwner}', and fencing token {lease.FencingToken} is not current, unexpired, " +
            "or attached to a Running run attempt.");

    private static WorkspaceCheckpointException InvalidTransition(
        WorkspaceCheckpointState current,
        WorkspaceCheckpointState target) =>
        new($"Workspace checkpoint cannot transition from {current} to {target}.");

    private const string CheckpointSelect = """
        SELECT WorkspaceId, RunAttemptId, JobId, RunId, AttemptNo, Generation,
               CanonicalRoot, CanonicalSourcePath, SourceIdentity, Kind, ProjectRelativePath,
               RepositoryRoot, RepositoryIdentity, WorktreeRoot, TemporaryBranch, BaseHeadSha,
               SourceBranch, SourceStatus, State, MarkerHash, CleanupMode, CleanupBranchHeadObjectId,
               FailureClass, ErrorCode, LastLeaseOwner, LastFencingToken, CreatedAt, UpdatedAt,
               ActivatedAt, CleanupStartedAt, CleanedAt, ManualRecoveryAt
        """;

    private sealed record PersistedCheckpoint(
        WorkspaceCheckpointDefinition Definition,
        WorkspaceCheckpointState State,
        string? MarkerHash,
        WorkspaceCleanupIntent? CleanupIntent,
        string? FailureClass,
        string? ErrorCode,
        string LastLeaseOwner,
        long LastFencingToken,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? ActivatedAt,
        DateTimeOffset? CleanupStartedAt,
        DateTimeOffset? CleanedAt,
        DateTimeOffset? ManualRecoveryAt);
}

