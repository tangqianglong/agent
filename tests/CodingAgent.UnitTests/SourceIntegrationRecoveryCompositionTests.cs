using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class SourceIntegrationRecoveryCompositionTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("71111111-1111-1111-1111-111111111111");
    private static readonly Guid SourceId = Guid.Parse("72222222-2222-2222-2222-222222222222");
    private static readonly Guid SourceGeneration = Guid.Parse("73333333-3333-3333-3333-333333333333");
    private static readonly AgentJournalExecutionLease FirstLease = CreateLease("source-worker-a", 10);
    private static readonly AgentJournalExecutionLease TakeoverLease = CreateLease("source-worker-b", 11);

    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-source-integration-recovery",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task PartialApplyAfterFirstVerifiedFile_NewCoordinatorAndPhysicalPathResumeRealComponents()
    {
        var firstProject = Path.Combine(root, "apply-a");
        var takeoverProject = Path.Combine(root, "apply-b");
        var patches = CreatePatches();
        await MaterializeAsync(firstProject, FirstBefore, SecondBefore);
        await MaterializeAsync(takeoverProject, FirstBefore, SecondBefore);

        var services = CreateServices();
        var fingerprint = services.Fingerprint.Create(patches);
        var firstAction = DurableFileMutationIdentity.CreateActionKey("src/First.cs");
        var secondAction = DurableFileMutationIdentity.CreateActionKey("src/Second.cs");
        var applyNode = $"source-integration/apply/{fingerprint.PatchSetHash}";
        var store = new MultiOperationStore
        {
            FailPrepareOnce = definition =>
                definition.NodeKey == applyNode && definition.ActionKey == secondAction
        };
        var journal = new LocalSourceIntegrationJournal();

        var firstAccessor = new AgentExecutionLeaseAccessor();
        using (firstAccessor.Push(FirstLease))
        {
            var firstCoordinator = CreateCoordinator(
                journal,
                services.Fingerprint,
                new PatchApplier(
                    services.PathValidator,
                    new DurableFileMutationExecutor(store, firstAccessor)));

            await Assert.ThrowsAsync<IOException>(() => firstCoordinator.ExecuteAsync(
                CreateExecution(FirstLease, firstProject, patches),
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None));
        }

        Assert.Equal(FirstAfter, await ReadAsync(firstProject, "src/First.cs"));
        Assert.Equal(SecondBefore, await ReadAsync(firstProject, "src/Second.cs"));
        Assert.Equal(DurableOperationStatus.Verified, store.GetStatus(applyNode, firstAction));
        Assert.Null(store.TryGetStatus(applyNode, secondAction));
        Assert.Equal(SourceIntegrationState.PatchApplying, (await ReadSnapshotAsync(
            journal,
            FirstLease,
            services.Fingerprint,
            patches)).State);

        var takeoverAccessor = new AgentExecutionLeaseAccessor();
        SourceIntegrationExecutionResult result;
        using (takeoverAccessor.Push(TakeoverLease))
        {
            var takeoverCoordinator = CreateCoordinator(
                journal,
                services.Fingerprint,
                new PatchApplier(
                    services.PathValidator,
                    new DurableFileMutationExecutor(store, takeoverAccessor)));

            result = await takeoverCoordinator.ExecuteAsync(
                CreateExecution(TakeoverLease, takeoverProject, patches),
                _ => Task.FromResult(SuccessfulValidation()),
                CancellationToken.None);
        }

        Assert.Equal(SourceIntegrationState.Completed, result.TerminalState);
        Assert.Equal(FirstAfter, await ReadAsync(takeoverProject, "src/First.cs"));
        Assert.Equal(SecondAfter, await ReadAsync(takeoverProject, "src/Second.cs"));
        Assert.Equal(DurableOperationStatus.Verified, store.GetStatus(applyNode, firstAction));
        Assert.Equal(DurableOperationStatus.Verified, store.GetStatus(applyNode, secondAction));
        Assert.Equal(1, store.GetDispatchCount(applyNode, firstAction));
        Assert.Equal(1, store.GetDispatchCount(applyNode, secondAction));
    }

    [Fact]
    public async Task PartialRollbackAfterFirstVerifiedFile_NewCoordinatorAndPhysicalPathResumeRealComponents()
    {
        var firstProject = Path.Combine(root, "rollback-a");
        var takeoverProject = Path.Combine(root, "rollback-b");
        var patches = CreatePatches();
        await MaterializeAsync(firstProject, FirstBefore, SecondBefore);
        await MaterializeAsync(takeoverProject, FirstAfter, SecondAfter);

        var services = CreateServices();
        var fingerprint = services.Fingerprint.Create(patches);
        var firstAction = DurableFileMutationIdentity.CreateActionKey("src/First.cs");
        var secondAction = DurableFileMutationIdentity.CreateActionKey("src/Second.cs");
        var rollbackNode = $"source-integration/rollback/{fingerprint.PatchSetHash}";
        var store = new MultiOperationStore
        {
            FailPrepareOnce = definition =>
                definition.NodeKey == rollbackNode && definition.ActionKey == secondAction
        };
        var journal = new LocalSourceIntegrationJournal();

        var firstAccessor = new AgentExecutionLeaseAccessor();
        using (firstAccessor.Push(FirstLease))
        {
            var firstCoordinator = CreateCoordinator(
                journal,
                services.Fingerprint,
                new PatchApplier(
                    services.PathValidator,
                    new DurableFileMutationExecutor(store, firstAccessor)));

            await Assert.ThrowsAsync<IOException>(() => firstCoordinator.ExecuteAsync(
                CreateExecution(FirstLease, firstProject, patches),
                _ => Task.FromResult(FailedValidation()),
                CancellationToken.None));
        }

        Assert.Equal(FirstBefore, await ReadAsync(firstProject, "src/First.cs"));
        Assert.Equal(SecondAfter, await ReadAsync(firstProject, "src/Second.cs"));
        Assert.Equal(DurableOperationStatus.Verified, store.GetStatus(rollbackNode, firstAction));
        Assert.Null(store.TryGetStatus(rollbackNode, secondAction));
        Assert.Equal(SourceIntegrationState.RollingBack, (await ReadSnapshotAsync(
            journal,
            FirstLease,
            services.Fingerprint,
            patches)).State);

        var takeoverAccessor = new AgentExecutionLeaseAccessor();
        using (takeoverAccessor.Push(TakeoverLease))
        {
            var takeoverCoordinator = CreateCoordinator(
                journal,
                services.Fingerprint,
                new PatchApplier(
                    services.PathValidator,
                    new DurableFileMutationExecutor(store, takeoverAccessor)));

            await Assert.ThrowsAsync<InvalidOperationException>(() => takeoverCoordinator.ExecuteAsync(
                CreateExecution(TakeoverLease, takeoverProject, patches),
                _ => throw new InvalidOperationException("Validation must not replay during rollback takeover."),
                CancellationToken.None));
        }

        Assert.Equal(FirstBefore, await ReadAsync(takeoverProject, "src/First.cs"));
        Assert.Equal(SecondBefore, await ReadAsync(takeoverProject, "src/Second.cs"));
        Assert.Equal(DurableOperationStatus.Verified, store.GetStatus(rollbackNode, firstAction));
        Assert.Equal(DurableOperationStatus.Verified, store.GetStatus(rollbackNode, secondAction));
        Assert.Equal(1, store.GetDispatchCount(rollbackNode, firstAction));
        Assert.Equal(1, store.GetDispatchCount(rollbackNode, secondAction));
        Assert.Equal(SourceIntegrationState.RolledBack, (await ReadSnapshotAsync(
            journal,
            TakeoverLease,
            services.Fingerprint,
            patches)).State);
    }

    private const string FirstBefore = "first-before\n";
    private const string FirstAfter = "first-after\n";
    private const string SecondBefore = "second-before\n";
    private const string SecondAfter = "second-after\n";

    private (ProjectPathValidator PathValidator, SourceIntegrationFingerprintProvider Fingerprint) CreateServices()
    {
        Directory.CreateDirectory(root);
        var pathValidator = new ProjectPathValidator(new AgentSecurityOptions
        {
            AllowedWorkspaceRoots = [root]
        });
        return (
            pathValidator,
            new SourceIntegrationFingerprintProvider(pathValidator, new AgentOptions()));
    }

    private static SourceIntegrationCoordinator CreateCoordinator(
        ISourceIntegrationJournal journal,
        ISourceIntegrationFingerprintProvider fingerprint,
        IPatchApplier patchApplier) =>
        new(
            journal,
            fingerprint,
            patchApplier,
            new NonCommittingGitTool(),
            NullLogger<SourceIntegrationCoordinator>.Instance);

    private static SourceIntegrationExecution CreateExecution(
        AgentJournalExecutionLease lease,
        string projectPath,
        IReadOnlyList<CodePatch> patches) =>
        new()
        {
            Lease = lease,
            SourceMutationLease = new AlwaysActiveLease(),
            SourceId = SourceId,
            SourceGeneration = SourceGeneration,
            ProjectPath = projectPath,
            Patches = patches,
            CommitRequested = false,
            CommitMessage = "integration recovery composition test"
        };

    private static IReadOnlyList<CodePatch> CreatePatches() =>
    [
        new CodePatch
        {
            WorkItemId = "work-1",
            AuthorRole = "developer",
            Summary = "Update two files",
            Changes =
            [
                Update("src/First.cs", FirstBefore, FirstAfter),
                Update("src/Second.cs", SecondBefore, SecondAfter)
            ]
        }
    ];

    private static FilePatch Update(string path, string before, string after) =>
        new()
        {
            FilePath = path,
            Operation = PatchOperation.Update,
            OriginalContent = before,
            OriginalContentHash = HashText(before),
            NewContent = after,
            Reason = "recovery composition test"
        };

    private static async Task MaterializeAsync(string projectPath, string first, string second)
    {
        var source = Path.Combine(projectPath, "src");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "First.cs"), first, new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(source, "Second.cs"), second, new UTF8Encoding(false));
    }

    private static Task<string> ReadAsync(string projectPath, string relativePath) =>
        File.ReadAllTextAsync(Path.Combine(projectPath, relativePath));

    private static string HashText(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static AgentJournalExecutionLease CreateLease(string owner, long fencingToken) =>
        new(
            JobId,
            OperationIdentity.CreateRunId(JobId, 1),
            OperationIdentity.CreateRunAttemptId(JobId, 1),
            1,
            owner,
            fencingToken,
            "source-worker/v1",
            "source-orchestrator/v1",
            20);

    private static async Task<SourceIntegrationSnapshot> ReadSnapshotAsync(
        ISourceIntegrationJournal journal,
        AgentJournalExecutionLease lease,
        ISourceIntegrationFingerprintProvider fingerprintProvider,
        IReadOnlyList<CodePatch> patches)
    {
        var fingerprint = fingerprintProvider.Create(patches);
        return await journal.GetOrCreateAsync(
            lease,
            new SourceIntegrationDefinition
            {
                JobId = lease.JobId,
                RunId = lease.RunId,
                RunAttemptId = lease.RunAttemptId,
                AttemptNo = lease.AttemptNo,
                SourceId = SourceId,
                SourceGeneration = SourceGeneration,
                PreTreeHash = fingerprint.PreTreeHash,
                PostTreeHash = fingerprint.PostTreeHash,
                PatchSetHash = fingerprint.PatchSetHash,
                CommitRequested = false
            },
            CancellationToken.None);
    }

    private static ValidationSummary SuccessfulValidation() =>
        new()
        {
            Restore = SuccessfulCommand("restore"),
            Build = SuccessfulCommand("build"),
            Test = SuccessfulCommand("test")
        };

    private static ValidationSummary FailedValidation() =>
        new()
        {
            Restore = SuccessfulCommand("restore"),
            Build = new CommandResult
            {
                Status = CommandExecutionStatus.Failed,
                FileName = "dotnet",
                Arguments = "build",
                ExitCode = 1,
                StandardError = "build failed"
            },
            Test = SuccessfulCommand("test")
        };

    private static CommandResult SuccessfulCommand(string arguments) =>
        new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = arguments,
            ExitCode = 0
        };

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private sealed class AlwaysActiveLease : IProjectLockLease
    {
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NonCommittingGitTool : IGitTool
    {
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);

        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class MultiOperationStore : IDurableOperationStore
    {
        private readonly Dictionary<Guid, Entry> entries = [];

        public bool IsDurable => true;
        public Func<DurableOperationDefinition, bool>? FailPrepareOnce { get; set; }

        public DurableOperationStatus GetStatus(string nodeKey, string actionKey) =>
            Require(nodeKey, actionKey).Snapshot.Status;

        public DurableOperationStatus? TryGetStatus(string nodeKey, string actionKey) =>
            entries.Values.SingleOrDefault(entry =>
                entry.Definition.NodeKey == nodeKey &&
                entry.Definition.ActionKey == actionKey)?.Snapshot.Status;

        public int GetDispatchCount(string nodeKey, string actionKey) =>
            Require(nodeKey, actionKey).Snapshot.DispatchCount;

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailPrepareOnce?.Invoke(definition) == true)
            {
                FailPrepareOnce = null;
                throw new IOException("simulated process exit before the next file operation was prepared");
            }

            if (!entries.TryGetValue(definition.OperationId, out var entry))
            {
                entry = new Entry(
                    definition,
                    CreateSnapshot(lease, definition, DurableOperationStatus.Prepared, 0, null));
                entries.Add(definition.OperationId, entry);
            }
            else if (entry.Definition != definition)
            {
                throw new DurableOperationDeterminismException(
                    "Source integration child operation definition changed during replay.");
            }

            return Task.FromResult(entry.Snapshot);
        }

        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string externalIdentity,
            CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = Require(operationId);
            if (entry.Snapshot.Status == DurableOperationStatus.Prepared)
            {
                entry.Snapshot = entry.Snapshot with
                {
                    Status = DurableOperationStatus.Dispatched,
                    DispatchCount = 1,
                    ExternalIdentity = externalIdentity
                };
                return Task.FromResult(new DurableDispatchAuthorization(entry.Snapshot, true, true));
            }

            return Task.FromResult(new DurableDispatchAuthorization(
                entry.Snapshot,
                false,
                entry.Snapshot.Status == DurableOperationStatus.Dispatched));
        }

        public Task<DurableOperationSnapshot> ObserveAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string observationType,
            string receiptJson,
            string receiptHash,
            short receiptSchemaVersion,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = Require(operationId);
            if (!string.Equals(observationType, "file.result", StringComparison.Ordinal))
                throw new DurableOperationDeterminismException("Expected file.result observation.");

            if (entry.Snapshot.Status == DurableOperationStatus.Dispatched)
            {
                entry.Snapshot = entry.Snapshot with
                {
                    Status = DurableOperationStatus.Observed,
                    ReceiptJson = receiptJson,
                    ReceiptHash = receiptHash,
                    ReceiptSchemaVersion = receiptSchemaVersion
                };
            }
            else if (entry.Snapshot.Status is not (DurableOperationStatus.Observed or DurableOperationStatus.Verified) ||
                     !string.Equals(entry.Snapshot.ReceiptJson, receiptJson, StringComparison.Ordinal) ||
                     !string.Equals(entry.Snapshot.ReceiptHash, receiptHash, StringComparison.OrdinalIgnoreCase) ||
                     entry.Snapshot.ReceiptSchemaVersion != receiptSchemaVersion)
            {
                throw new DurableOperationIntegrityException(
                    $"Cannot observe source integration child operation from {entry.Snapshot.Status}.");
            }

            return Task.FromResult(entry.Snapshot);
        }

        public Task<DurableOperationSnapshot> VerifyAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string verificationHash,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = Require(operationId);
            if (entry.Snapshot.Status == DurableOperationStatus.Observed)
            {
                if (!string.Equals(entry.Snapshot.ReceiptHash, verificationHash, StringComparison.OrdinalIgnoreCase))
                    throw new DurableOperationIntegrityException("Verification hash mismatch.");
                entry.Snapshot = entry.Snapshot with { Status = DurableOperationStatus.Verified };
            }
            else if (entry.Snapshot.Status != DurableOperationStatus.Verified)
            {
                throw new DurableOperationIntegrityException(
                    $"Cannot verify source integration child operation from {entry.Snapshot.Status}.");
            }

            return Task.FromResult(entry.Snapshot);
        }

        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = Require(operationId);
            if (entry.Snapshot.Status == DurableOperationStatus.Dispatched)
            {
                entry.Snapshot = entry.Snapshot with
                {
                    Status = DurableOperationStatus.ManualRecovery,
                    FailureClass = failureClass,
                    ErrorCode = errorCode,
                    RetryDisposition = "manual_recovery"
                };
            }
            else if (entry.Snapshot.Status != DurableOperationStatus.ManualRecovery)
            {
                throw new DurableOperationIntegrityException(
                    $"Cannot quarantine source integration child operation from {entry.Snapshot.Status}.");
            }

            return Task.FromResult(entry.Snapshot);
        }

        private Entry Require(Guid operationId) =>
            entries.TryGetValue(operationId, out var entry)
                ? entry
                : throw new DurableOperationIntegrityException("Unknown source integration child operation.");

        private Entry Require(string nodeKey, string actionKey) =>
            entries.Values.Single(entry =>
                entry.Definition.NodeKey == nodeKey &&
                entry.Definition.ActionKey == actionKey);

        private static DurableOperationSnapshot CreateSnapshot(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition definition,
            DurableOperationStatus status,
            int dispatchCount,
            string? externalIdentity) =>
            new(
                definition.OperationId,
                lease.RunAttemptId,
                definition.NodeExecutionId,
                definition.NodeKey,
                definition.ActionKey,
                definition.InputHash,
                status,
                definition.ReplayClass,
                dispatchCount,
                externalIdentity,
                null,
                null,
                null,
                null,
                null,
                null);

        private sealed record Entry(
            DurableOperationDefinition Definition,
            DurableOperationSnapshot InitialSnapshot)
        {
            public DurableOperationSnapshot Snapshot { get; set; } = InitialSnapshot;
        }
    }
}

