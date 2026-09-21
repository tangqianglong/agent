using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerSourceIntegrationJournalTests(SqlServerAgentJobStoreDatabase database)
{
    private static readonly string[] MutableColumns =
    [
        "State",
        "Revision",
        "LastLeaseOwner",
        "LastFencingToken",
        "LastWorkerVersion",
        "LastOrchestratorVersion",
        "LastMaxLlmDispatches",
        "LastExpectedState",
        "LastTargetState",
        "LastTransitionLeaseOwner",
        "LastTransitionFencingToken",
        "LastTransitionWorkerVersion",
        "LastTransitionOrchestratorVersion",
        "LastTransitionMaxLlmDispatches",
        "LastObservedTreeHash",
        "LastValidationHash",
        "LastCommitSha",
        "LastReasonCode",
        "PatchAppliedTreeHash",
        "ValidationHash",
        "CommitSha",
        "RollbackTreeHash",
        "CompletionTreeHash",
        "ManualRecoveryReason",
        "ManualRecoveryObservedTreeHash",
        "UpdatedAt"
    ];

    private static readonly string[] ImmutableColumns =
    [
        "RunAttemptId",
        "SourceId",
        "JobId",
        "RunId",
        "AttemptNo",
        "SourceGeneration",
        "PreTreeHash",
        "PostTreeHash",
        "PatchSetHash",
        "CommitRequested",
        "BaseCommitSha",
        "TargetReferenceName",
        "CreatedAt"
    ];

    [Fact]
    public void GetOrCreate_ExistingCheckpointUsesAcquireCoreForFenceTakeover()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Journal",
            "SqlServerSourceIntegrationJournal.cs"));
        var method = Slice(source, "public Task<SourceIntegrationSnapshot> GetOrCreateAsync(",
            "public Task<SourceIntegrationSnapshot> AcquireAsync(");

        Assert.Contains("EnsureStableDefinition(current.Definition, definition);", method, StringComparison.Ordinal);
        Assert.Contains("AcquireCoreAsync(", method, StringComparison.Ordinal);
        Assert.DoesNotContain("EnsureGetOrCreateLease", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RevisionAdvance_IsComputedBeforeEitherSqlMutation()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Journal",
            "SqlServerSourceIntegrationJournal.cs"));
        var acquire = Slice(
            source,
            "private static async Task<PersistedSourceIntegration> AcquireCoreAsync(",
            "private static async Task UpdateTransitionAsync(");
        var transition = Slice(
            source,
            "private static async Task UpdateTransitionAsync(",
            "private static long AdvancePersistedRevision(");

        foreach (var mutation in new[] { acquire, transition })
        {
            var advance = mutation.IndexOf(
                "var nextRevision = AdvancePersistedRevision(current.Revision);",
                StringComparison.Ordinal);
            var command = mutation.IndexOf("connection.CreateCommand()", StringComparison.Ordinal);
            Assert.True(advance >= 0, "The persisted revision must be advanced explicitly.");
            Assert.True(command > advance, "Revision exhaustion must fail before creating a SQL mutation command.");
            Assert.Contains("Revision = @NextRevision", mutation, StringComparison.Ordinal);
            Assert.Contains(
                "new SqlParameter(\"@NextRevision\", SqlDbType.BigInt)",
                mutation,
                StringComparison.Ordinal);
            Assert.DoesNotContain("Revision = Revision + 1", mutation, StringComparison.Ordinal);
        }

        var helper = Slice(
            source,
            "private static long AdvancePersistedRevision(",
            "private Task<T> ExecuteSerializableAsync<T>(");
        Assert.Contains("revision == long.MaxValue", helper, StringComparison.Ordinal);
        Assert.Contains(
            "throw new SourceIntegrationRevisionExhaustedException();",
            helper,
            StringComparison.Ordinal);
        Assert.DoesNotContain("throw new SourceIntegrationJournalException", helper, StringComparison.Ordinal);
        Assert.Equal(
            "The persisted source integration revision capacity is exhausted.",
            SourceIntegrationRevisionExhaustedException.PublicMessage);
        Assert.Equal(
            "source_integration_revision_exhausted",
            SourceIntegrationRevisionExhaustedException.FailureCode);
        Assert.Contains("return checked(revision + 1);", helper, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecuteSerializable_UsesDeadlockRetryOnlyAroundFreshSerializableDatabaseUnit()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Journal",
            "SqlServerSourceIntegrationJournal.cs"));
        var method = Slice(source, "private Task<T> ExecuteSerializableAsync<T>(",
            "private static async Task TryRollbackAsync");

        Assert.Contains("SqlServerDeadlockRetryPolicy.Shared.ExecuteAsync(", method, StringComparison.Ordinal);
        Assert.Contains("SqlServerDeadlockRetryComponent.SourceIntegrationJournal", method, StringComparison.Ordinal);
        Assert.Contains("new SqlConnection(_connectionString)", method, StringComparison.Ordinal);
        Assert.Contains("connection.OpenAsync(retryCancellationToken)", method, StringComparison.Ordinal);
        Assert.Contains("IsolationLevel.Serializable", method, StringComparison.Ordinal);
        Assert.Contains("await action(connection, transaction)", method, StringComparison.Ordinal);
        Assert.Contains("transaction.CommitAsync(retryCancellationToken)", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Git", method, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Patch", method, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Validation", method, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProductionSqlRegistration_EnablesRuntimePermissionValidation()
    {
        var program = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "Program.cs"));
        var registration = Slice(
            program,
            "builder.Services.AddSingleton<IActionJournalRepository>",
            "builder.Services.AddSingleton<SqlServerLlmOperationStore>");

        Assert.Contains("new SqlServerActionJournalRepository(", registration, StringComparison.Ordinal);
        Assert.Contains("validateRuntimePermissions: true", registration, StringComparison.Ordinal);
    }

    [Fact]
    public void Schema_GrantsSourceIntegrationUpdateOnlyOnMutableColumns()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalized = Regex.Replace(script, @"\s+", " ");
        Assert.Contains(
            "GRANT SELECT, INSERT ON OBJECT::agent.AgentSourceIntegrations TO coding_agent_runtime",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentSourceIntegrations",
            normalized,
            StringComparison.OrdinalIgnoreCase);

        var sourceGrantStart = script.IndexOf(
            "GRANT SELECT, INSERT ON OBJECT::agent.AgentSourceIntegrations TO coding_agent_runtime;",
            StringComparison.OrdinalIgnoreCase);
        Assert.True(sourceGrantStart >= 0, "Source integration runtime grant was not found.");
        var sourceGrantEndMarker = "ON OBJECT::agent.AgentSourceIntegrations TO coding_agent_runtime;";
        var sourceGrantEnd = script.IndexOf(
            sourceGrantEndMarker,
            sourceGrantStart +
                "GRANT SELECT, INSERT ON OBJECT::agent.AgentSourceIntegrations TO coding_agent_runtime;".Length,
            StringComparison.OrdinalIgnoreCase);
        Assert.True(sourceGrantEnd >= 0, "Source integration column UPDATE grant was not found.");
        var updateGrant = script[sourceGrantStart..sourceGrantEnd];
        foreach (var column in MutableColumns)
            Assert.Matches($@"(?m)^\s*{Regex.Escape(column)},?\s*$", updateGrant);
        foreach (var column in ImmutableColumns)
            Assert.DoesNotMatch($@"(?m)^\s*{Regex.Escape(column)},?\s*$", updateGrant);
    }

    [Fact]
    public void Schema_UpgradesAtomicPublicationProtocolIdempotently()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalized = Regex.Replace(script, @"\s+", " ");

        Assert.Contains(
            "TargetReferenceName nvarchar(1024) COLLATE Latin1_General_100_BIN2 NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "COL_LENGTH(N'agent.AgentSourceIntegrations', N'TargetReferenceName') IS NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "LastExpectedState = 11 AND LastTargetState = 12",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "LastExpectedState = 12 AND LastTargetState = 6",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "State NOT IN (11, 12) OR TargetReferenceName IS NOT NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Journal_PersistsAndReadsImmutableTargetReference()
    {
        var source = File.ReadAllText(RepositoryTestPaths.GetRepositoryFile(
            "src",
            "CodingAgent.Api",
            "Journal",
            "SqlServerSourceIntegrationJournal.cs"));

        Assert.Contains("@TargetReferenceName", source, StringComparison.Ordinal);
        Assert.Contains("SqlDbType.NVarChar", source, StringComparison.Ordinal);
        Assert.Contains("CommitRequested, BaseCommitSha, TargetReferenceName", source, StringComparison.Ordinal);
        Assert.Contains("GetNullableString(reader, 38)", source, StringComparison.Ordinal);
        Assert.Contains("@TargetState IN (@RefUpdatePending, @Committed)", source, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task AtomicCommitPath_PersistsCandidateAndSupportsExactRetry()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var foundation = await CreateFoundationAsync(connectionString);
        var journal = new SqlServerSourceIntegrationJournal(connectionString);
        var definition = CreateDefinition(foundation.Lease, commitRequested: true, "refs/heads/main");
        var snapshot = await journal.GetOrCreateAsync(foundation.Lease, definition);

        foreach (var target in new[]
                 {
                     SourceIntegrationState.PatchApplying,
                     SourceIntegrationState.PatchApplied,
                     SourceIntegrationState.Validating,
                     SourceIntegrationState.Validated,
                     SourceIntegrationState.CommitObjectCreating
                 })
        {
            snapshot = await journal.TransitionAsync(
                foundation.Lease,
                CreateTransition(definition, foundation.Lease, snapshot.State, target));
        }

        var pendingTransition = CreateTransition(
            definition,
            foundation.Lease,
            SourceIntegrationState.CommitObjectCreating,
            SourceIntegrationState.RefUpdatePending);
        var pending = await journal.TransitionAsync(foundation.Lease, pendingTransition);
        var exactRetry = await journal.TransitionAsync(foundation.Lease, pendingTransition);

        Assert.Equal(SourceIntegrationState.RefUpdatePending, pending.State);
        Assert.Equal(new string('c', 40), pending.CommitSha);
        Assert.Equal(pending, exactRetry);
        Assert.Equal("refs/heads/main", pending.Definition.TargetReferenceName);

        var committed = await journal.TransitionAsync(
            foundation.Lease,
            CreateTransition(
                definition,
                foundation.Lease,
                SourceIntegrationState.RefUpdatePending,
                SourceIntegrationState.Committed));

        Assert.Equal(SourceIntegrationState.Committed, committed.State);
        Assert.Equal(new string('c', 40), committed.CommitSha);
        Assert.Equal(8, committed.Revision);
    }

    [Fact]
    public void Schema_AllowsTerminalEvidenceInvalidationWhilePreservingTerminalReceipts()
    {
        var schema = Regex.Replace(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()), @"\s+", " ");

        Assert.Contains(
            "LastExpectedState IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12) AND LastTargetState = 9",
            schema,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "State = 9 AND LastExpectedState IN (6, 12)",
            schema,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "State = 9 AND LastExpectedState = 8",
            schema,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "State = 9 AND LastExpectedState = 10",
            schema,
            StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task TerminalEvidenceInvalidation_EscalatesToManualRecoveryAndPreservesReceipts()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var foundation = await CreateFoundationAsync(connectionString);
        var journal = new SqlServerSourceIntegrationJournal(connectionString);

        foreach (var terminalState in new[]
                 {
                     SourceIntegrationState.Committed,
                     SourceIntegrationState.Completed,
                     SourceIntegrationState.RolledBack
                 })
        {
            var commitRequested = terminalState == SourceIntegrationState.Committed;
            var definition = CreateDefinition(
                foundation.Lease,
                commitRequested,
                commitRequested ? "refs/heads/main" : null);
            var snapshot = await journal.GetOrCreateAsync(foundation.Lease, definition);
            var path = terminalState switch
            {
                SourceIntegrationState.Committed => new[]
                {
                    SourceIntegrationState.PatchApplying,
                    SourceIntegrationState.PatchApplied,
                    SourceIntegrationState.Validating,
                    SourceIntegrationState.Validated,
                    SourceIntegrationState.CommitObjectCreating,
                    SourceIntegrationState.RefUpdatePending,
                    SourceIntegrationState.Committed
                },
                SourceIntegrationState.Completed =>
                [
                    SourceIntegrationState.PatchApplying,
                    SourceIntegrationState.PatchApplied,
                    SourceIntegrationState.Validating,
                    SourceIntegrationState.Validated,
                    SourceIntegrationState.Completed
                ],
                SourceIntegrationState.RolledBack =>
                [
                    SourceIntegrationState.PatchApplying,
                    SourceIntegrationState.PatchApplied,
                    SourceIntegrationState.RollingBack,
                    SourceIntegrationState.RolledBack
                ],
                _ => throw new ArgumentOutOfRangeException(nameof(terminalState))
            };
            foreach (var target in path)
            {
                snapshot = await journal.TransitionAsync(
                    foundation.Lease,
                    CreateTransition(definition, foundation.Lease, snapshot.State, target));
            }

            var terminalReceipt = snapshot;
            var manual = CreateTransition(
                definition,
                foundation.Lease,
                terminalState,
                SourceIntegrationState.ManualRecovery) with
            {
                ObservedTreeHash = Hash("terminal-drift:" + terminalState),
                ReasonCode = "terminal-evidence-drift"
            };
            var quarantined = await journal.MarkManualRecoveryAsync(foundation.Lease, manual);
            var exactRetry = await journal.MarkManualRecoveryAsync(foundation.Lease, manual);

            Assert.Equal(quarantined, exactRetry);
            Assert.Equal(SourceIntegrationState.ManualRecovery, quarantined.State);
            Assert.Equal("terminal-evidence-drift", quarantined.ManualRecoveryReason);
            Assert.Equal(manual.ObservedTreeHash, quarantined.ManualRecoveryObservedTreeHash);
            Assert.Equal(terminalReceipt.PatchAppliedTreeHash, quarantined.PatchAppliedTreeHash);
            Assert.Equal(terminalReceipt.ValidationHash, quarantined.ValidationHash);
            Assert.Equal(terminalReceipt.CommitSha, quarantined.CommitSha);
            Assert.Equal(terminalReceipt.RollbackTreeHash, quarantined.RollbackTreeHash);
            Assert.Equal(terminalReceipt.CompletionTreeHash, quarantined.CompletionTreeHash);
            Assert.Equal(terminalReceipt.Revision + 1, quarantined.Revision);
            await Assert.ThrowsAsync<SourceIntegrationTransitionException>(() =>
                journal.TransitionAsync(
                    foundation.Lease,
                    CreateTransition(
                        definition,
                        foundation.Lease,
                        SourceIntegrationState.ManualRecovery,
                        SourceIntegrationState.RollingBack)));
        }
    }

    [SqlServerConfiguredFact]
    public async Task LegacyDefinition_AcceptsTargetProposalWithoutSwitchingPublicationProtocol()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var foundation = await CreateFoundationAsync(connectionString);
        var journal = new SqlServerSourceIntegrationJournal(connectionString);
        var legacyDefinition = CreateDefinition(foundation.Lease, commitRequested: true);
        var created = await journal.GetOrCreateAsync(foundation.Lease, legacyDefinition);
        var upgradedProposal = legacyDefinition with { TargetReferenceName = "refs/heads/main" };

        var replayed = await journal.GetOrCreateAsync(foundation.Lease, upgradedProposal);

        Assert.Null(created.Definition.TargetReferenceName);
        Assert.Null(replayed.Definition.TargetReferenceName);
        Assert.Equal(created, replayed);
    }

    [SqlServerConfiguredFact]
    public async Task AtomicDefinition_TargetReferenceDriftIsRejected()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var foundation = await CreateFoundationAsync(connectionString);
        var journal = new SqlServerSourceIntegrationJournal(connectionString);
        var definition = CreateDefinition(foundation.Lease, commitRequested: true, "refs/heads/main");
        await journal.GetOrCreateAsync(foundation.Lease, definition);

        await Assert.ThrowsAsync<SourceIntegrationDeterminismException>(() =>
            journal.GetOrCreateAsync(
                foundation.Lease,
                definition with { TargetReferenceName = "refs/heads/release" }));
    }

    [SqlServerConfiguredFact]
    public async Task Schema_RejectsNonCommitTargetAndPendingStateWithoutCandidate()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var foundation = await CreateFoundationAsync(connectionString);
        var journal = new SqlServerSourceIntegrationJournal(connectionString);

        var nonCommit = CreateDefinition(foundation.Lease);
        await journal.GetOrCreateAsync(foundation.Lease, nonCommit);
        await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentSourceIntegrations
            SET TargetReferenceName = N'refs/heads/main'
            WHERE RunAttemptId = @RunAttemptId AND SourceId = @SourceId;
            """,
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = nonCommit.RunAttemptId },
            new SqlParameter("@SourceId", SqlDbType.UniqueIdentifier) { Value = nonCommit.SourceId }));

        var atomic = CreateDefinition(foundation.Lease, commitRequested: true, "refs/heads/main");
        var snapshot = await journal.GetOrCreateAsync(foundation.Lease, atomic);
        foreach (var target in new[]
                 {
                     SourceIntegrationState.PatchApplying,
                     SourceIntegrationState.PatchApplied,
                     SourceIntegrationState.Validating,
                     SourceIntegrationState.Validated,
                     SourceIntegrationState.CommitObjectCreating
                 })
        {
            snapshot = await journal.TransitionAsync(
                foundation.Lease,
                CreateTransition(atomic, foundation.Lease, snapshot.State, target));
        }

        await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentSourceIntegrations
            SET State = 12,
                Revision = Revision + 1,
                LastExpectedState = 11,
                LastTargetState = 12,
                LastObservedTreeHash = NULL,
                LastValidationHash = NULL,
                LastCommitSha = NULL,
                LastReasonCode = NULL,
                UpdatedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = @RunAttemptId AND SourceId = @SourceId;
            """,
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = atomic.RunAttemptId },
            new SqlParameter("@SourceId", SqlDbType.UniqueIdentifier) { Value = atomic.SourceId }));
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_HigherFenceTakesOverAndOldFenceIsRejected()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var foundation = await CreateFoundationAsync(connectionString);
        var journal = new SqlServerSourceIntegrationJournal(connectionString);
        var definition = CreateDefinition(foundation.Lease);

        var created = await journal.GetOrCreateAsync(foundation.Lease, definition);
        var takeoverLease = foundation.Lease with
        {
            LeaseOwner = "source-worker-2",
            FencingToken = foundation.Lease.FencingToken + 1
        };
        await SetJobLeaseAsync(connectionString, takeoverLease);

        var acquired = await journal.GetOrCreateAsync(takeoverLease, definition);
        var exactRetry = await journal.GetOrCreateAsync(takeoverLease, definition);

        Assert.Equal(takeoverLease, acquired.LastLease);
        Assert.Equal(created.Revision + 1, acquired.Revision);
        Assert.Equal(acquired, exactRetry);
        await Assert.ThrowsAsync<SourceIntegrationConcurrencyException>(() =>
            journal.GetOrCreateAsync(foundation.Lease, definition));
    }


    [SqlServerConfiguredFact]
    public async Task RevisionBoundary_AllowsLastFenceTakeoverAndRejectsExhaustionWithoutMutation()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var foundation = await CreateFoundationAsync(connectionString);
        var journal = new SqlServerSourceIntegrationJournal(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        await journal.GetOrCreateAsync(foundation.Lease, definition);
        await SetSourceRevisionAsync(connectionString, definition, long.MaxValue - 1);

        var lastLease = foundation.Lease with
        {
            LeaseOwner = "source-worker-last-revision",
            FencingToken = foundation.Lease.FencingToken + 1
        };
        await SetJobLeaseAsync(connectionString, lastLease);

        var acquired = await journal.GetOrCreateAsync(lastLease, definition);
        var exactRetry = await journal.GetOrCreateAsync(lastLease, definition);

        Assert.Equal(long.MaxValue, acquired.Revision);
        Assert.Equal(lastLease, acquired.LastLease);
        Assert.Equal(acquired, exactRetry);

        var exhaustedLease = lastLease with
        {
            LeaseOwner = "source-worker-exhausted-revision",
            FencingToken = lastLease.FencingToken + 1
        };
        await SetJobLeaseAsync(connectionString, exhaustedLease);
        var before = await ReadMutableRowAsync(connectionString, definition);

        var exception = await Assert.ThrowsAsync<SourceIntegrationRevisionExhaustedException>(() =>
            journal.GetOrCreateAsync(exhaustedLease, definition));

        Assert.Equal(
            "The persisted source integration revision capacity is exhausted.",
            exception.Message);
        Assert.Null(exception.InnerException);
        var after = await ReadMutableRowAsync(connectionString, definition);
        AssertMutableRowsEqual(before, after);
    }

    [SqlServerConfiguredFact]
    public async Task TransitionRevisionExhaustion_RejectsBeforeSourceMutation()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var foundation = await CreateFoundationAsync(connectionString);
        var journal = new SqlServerSourceIntegrationJournal(connectionString);
        var definition = CreateDefinition(foundation.Lease);
        await journal.GetOrCreateAsync(foundation.Lease, definition);
        var completedTransition = CreateTransition(
            definition,
            foundation.Lease,
            SourceIntegrationState.Prepared,
            SourceIntegrationState.PatchApplying);
        await journal.TransitionAsync(foundation.Lease, completedTransition);
        await SetSourceRevisionAsync(connectionString, definition, long.MaxValue);

        var exactRetry = await journal.TransitionAsync(foundation.Lease, completedTransition);
        Assert.Equal(long.MaxValue, exactRetry.Revision);
        Assert.Equal(completedTransition, exactRetry.LastTransition);
        var before = await ReadMutableRowAsync(connectionString, definition);

        var exception = await Assert.ThrowsAsync<SourceIntegrationRevisionExhaustedException>(() =>
            journal.TransitionAsync(
                foundation.Lease,
                CreateTransition(
                    definition,
                    foundation.Lease,
                    SourceIntegrationState.PatchApplying,
                    SourceIntegrationState.PatchApplied)));

        Assert.Equal(
            "The persisted source integration revision capacity is exhausted.",
            exception.Message);
        Assert.Null(exception.InnerException);
        var after = await ReadMutableRowAsync(connectionString, definition);
        AssertMutableRowsEqual(before, after);
    }

    private static async Task<Foundation> CreateFoundationAsync(string connectionString)
    {
        const int maxLlmDispatches = 4;
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        var actionLease = new ActionJournalLease(
            jobId,
            "source-worker-1",
            1,
            "worker/v1",
            "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, actionLease);
        await repository.PrepareRunAttemptAsync(
            actionLease,
            new RunAttemptDefinition(
                runAttemptId,
                1,
                runId,
                Hash("run-input:" + runId),
                actionLease.OrchestratorVersion,
                actionLease.WorkerVersion,
                WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
                WriterArtifactSha256: TestWriterArtifactIdentity.Sha256));
        await ExecuteAsync(
            connectionString,
            "UPDATE agent.AgentRunAttempts SET MaxLlmDispatches = @MaxLlmDispatches WHERE RunAttemptId = @RunAttemptId;",
            new SqlParameter("@MaxLlmDispatches", SqlDbType.Int) { Value = maxLlmDispatches },
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });

        return new Foundation(new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            1,
            actionLease.LeaseOwner,
            actionLease.FencingToken,
            actionLease.WorkerVersion,
            actionLease.OrchestratorVersion,
            maxLlmDispatches));
    }

    private static SourceIntegrationDefinition CreateDefinition(
        AgentJournalExecutionLease lease,
        bool commitRequested = false,
        string? targetReferenceName = null) =>
        new()
        {
            JobId = lease.JobId,
            RunId = lease.RunId,
            RunAttemptId = lease.RunAttemptId,
            AttemptNo = lease.AttemptNo,
            SourceId = Guid.NewGuid(),
            SourceGeneration = Guid.NewGuid(),
            PreTreeHash = Hash("pre:" + lease.RunAttemptId + ":" + targetReferenceName),
            PostTreeHash = Hash("post:" + lease.RunAttemptId + ":" + targetReferenceName),
            PatchSetHash = Hash("patch:" + lease.RunAttemptId + ":" + targetReferenceName),
            CommitRequested = commitRequested,
            BaseCommitSha = commitRequested ? new string('b', 40) : null,
            TargetReferenceName = targetReferenceName
        };

    private static SourceIntegrationTransition CreateTransition(
        SourceIntegrationDefinition definition,
        AgentJournalExecutionLease lease,
        SourceIntegrationState expected,
        SourceIntegrationState target) =>
        new()
        {
            Definition = definition,
            Lease = lease,
            ExpectedState = expected,
            TargetState = target,
            ObservedTreeHash = target switch
            {
                SourceIntegrationState.PatchApplied or
                SourceIntegrationState.Validated or
                SourceIntegrationState.Committed or
                SourceIntegrationState.Completed => definition.PostTreeHash,
                SourceIntegrationState.RolledBack => definition.PreTreeHash,
                _ => null
            },
            ValidationHash = target == SourceIntegrationState.Validated ? Hash("validation") : null,
            CommitSha = target is SourceIntegrationState.RefUpdatePending or SourceIntegrationState.Committed
                ? new string('c', 40)
                : null
        };

    private static Task InsertLeasedJobAsync(string connectionString, ActionJournalLease lease) =>
        SqlServerOwnedJobSeed.InsertLeasedJobAsync(
            connectionString,
            lease,
            AgentResourceOwner.LocalDevelopment,
            commandTimeoutSeconds: 120);

    private static Task SetJobLeaseAsync(string connectionString, AgentJournalExecutionLease lease) =>
        ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentJobs
            SET LeaseOwner = @LeaseOwner,
                LeaseExpiresAt = DATEADD(minute, 5, SYSUTCDATETIME()),
                FencingToken = @FencingToken,
                UpdatedAt = SYSUTCDATETIME()
            WHERE JobId = @JobId;
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = lease.LeaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });

    private static async Task ExecuteAsync(
        string connectionString,
        string commandText,
        params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 120;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static Task SetSourceRevisionAsync(
        string connectionString,
        SourceIntegrationDefinition definition,
        long revision) =>
        ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentSourceIntegrations
            SET Revision = @Revision
            WHERE RunAttemptId = @RunAttemptId AND SourceId = @SourceId;
            """,
            new SqlParameter("@Revision", SqlDbType.BigInt) { Value = revision },
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = definition.RunAttemptId },
            new SqlParameter("@SourceId", SqlDbType.UniqueIdentifier) { Value = definition.SourceId });

    private static async Task<object[]> ReadMutableRowAsync(
        string connectionString,
        SourceIntegrationDefinition definition)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {string.Join(", ", MutableColumns.Select(column => $"[{column}]"))}
            FROM agent.AgentSourceIntegrations
            WHERE RunAttemptId = @RunAttemptId AND SourceId = @SourceId;
            """;
        command.CommandTimeout = 120;
        command.Parameters.Add(
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = definition.RunAttemptId });
        command.Parameters.Add(
            new SqlParameter("@SourceId", SqlDbType.UniqueIdentifier) { Value = definition.SourceId });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "The source integration row was not found.");
        var values = new object[reader.FieldCount];
        reader.GetValues(values);
        Assert.False(await reader.ReadAsync(), "Multiple source integration rows were found.");
        return values;
    }

    private static void AssertMutableRowsEqual(object[] expected, object[] actual)
    {
        Assert.Equal(MutableColumns.Length, expected.Length);
        Assert.Equal(expected.Length, actual.Length);
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.True(
                Equals(expected[index], actual[index]),
                $"Mutable column {MutableColumns[index]} changed after revision exhaustion.");
        }
    }

    private static string Slice(string value, string startMarker, string endMarker)
    {
        var start = value.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Start marker was not found: {startMarker}");
        var end = value.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end >= 0, $"End marker was not found: {endMarker}");
        return value[start..end];
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record Foundation(AgentJournalExecutionLease Lease);
}

