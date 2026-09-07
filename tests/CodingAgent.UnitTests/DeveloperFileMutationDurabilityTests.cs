using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed class DeveloperFileMutationDurabilityTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("61111111-1111-1111-1111-111111111111");
    private static readonly DeveloperCommandWorkspaceContext Workspace = new(
        "developer-session/durable-multifile",
        Guid.Parse("62222222-2222-2222-2222-222222222222"),
        Guid.Parse("63333333-3333-3333-3333-333333333333"));
    private static readonly AgentJournalExecutionLease Lease = new(
        JobId,
        OperationIdentity.CreateRunId(JobId, 1),
        OperationIdentity.CreateRunAttemptId(JobId, 1),
        1,
        "developer-file-worker",
        7,
        "developer-file-worker/v1",
        "developer-file-orchestrator/v1",
        20);

    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-developer-file-durability",
        Guid.NewGuid().ToString("N"));
    private readonly string source;

    public DeveloperFileMutationDurabilityTests()
    {
        source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, "src"));
    }

    [Fact]
    public async Task ReplayAfterFirstFileVerified_RehydratesNewWorkspaceAndContinuesRemainingFiles()
    {
        const string originalFirst = "alpha\n";
        const string updatedFirst = "ALPHA\n";
        const string createdSecond = "second\n";
        await File.WriteAllTextAsync(
            Path.Combine(source, "src", "First.cs"),
            originalFirst,
            new UTF8Encoding(false));
        var action = CreateMultiFileAction(originalFirst, updatedFirst, createdSecond);
        var secondActionKey = DurableFileMutationIdentity.CreateActionKey("src/Second.cs");
        var store = new MultiOperationStore { FailPrepareOnceForActionKey = secondActionKey };
        var accessor = new AgentExecutionLeaseAccessor();
        var sut = CreateSut(store, accessor);
        using var leaseScope = accessor.Push(Lease);
        var durableAction = DeveloperDurableOperationContextFactory.CreateFileAction(
            "developer/work-item/step-1",
            3,
            Workspace);

        var firstSession = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => sut.ExecuteAsync(
                firstSession,
                action,
                durableAction,
                CancellationToken.None));

            Assert.Equal(updatedFirst, await File.ReadAllTextAsync(
                Path.Combine(firstSession.WorkingPath, "src", "First.cs")));
            Assert.False(File.Exists(Path.Combine(firstSession.WorkingPath, "src", "Second.cs")));
            Assert.Equal(
                DurableOperationStatus.Verified,
                store.GetStatus(DurableFileMutationIdentity.CreateActionKey("src/First.cs")));
            Assert.Null(store.TryGetStatus(secondActionKey));
        }
        finally
        {
            await sut.CloseAsync(firstSession, CancellationToken.None);
        }

        var replaySession = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        try
        {
            Assert.Equal(originalFirst, await File.ReadAllTextAsync(
                Path.Combine(replaySession.WorkingPath, "src", "First.cs")));
            Assert.False(File.Exists(Path.Combine(replaySession.WorkingPath, "src", "Second.cs")));

            var observation = await sut.ExecuteAsync(
                replaySession,
                action,
                durableAction,
                CancellationToken.None);

            Assert.True(observation.Success);
            Assert.Equal(updatedFirst, await File.ReadAllTextAsync(
                Path.Combine(replaySession.WorkingPath, "src", "First.cs")));
            Assert.Equal(createdSecond, await File.ReadAllTextAsync(
                Path.Combine(replaySession.WorkingPath, "src", "Second.cs")));
            Assert.Equal(DurableOperationStatus.Verified, store.GetStatus(
                DurableFileMutationIdentity.CreateActionKey("src/First.cs")));
            Assert.Equal(DurableOperationStatus.Verified, store.GetStatus(secondActionKey));
            Assert.Equal(2, store.OperationCount);

            var patch = await sut.CreatePatchAsync(replaySession, "recovered edits", CancellationToken.None);
            Assert.Collection(
                patch.Changes.OrderBy(change => change.FilePath, StringComparer.OrdinalIgnoreCase),
                first =>
                {
                    Assert.Equal("src/First.cs", first.FilePath);
                    Assert.Equal(PatchOperation.Update, first.Operation);
                    Assert.Equal(originalFirst, first.OriginalContent);
                    Assert.Equal(updatedFirst, first.NewContent);
                },
                second =>
                {
                    Assert.Equal("src/Second.cs", second.FilePath);
                    Assert.Equal(PatchOperation.Create, second.Operation);
                    Assert.Null(second.OriginalContent);
                    Assert.Equal(createdSecond, second.NewContent);
                });
        }
        finally
        {
            await sut.CloseAsync(replaySession, CancellationToken.None);
        }
    }

    [Fact]
    public async Task VerifiedFileWithNeitherPhysicalState_FailsWholeApplyBeforeLaterFileRuns()
    {
        const string originalFirst = "alpha\n";
        const string updatedFirst = "ALPHA\n";
        const string createdSecond = "second\n";
        await File.WriteAllTextAsync(
            Path.Combine(source, "src", "First.cs"),
            originalFirst,
            new UTF8Encoding(false));
        var action = CreateMultiFileAction(originalFirst, updatedFirst, createdSecond);
        var firstActionKey = DurableFileMutationIdentity.CreateActionKey("src/First.cs");
        var secondActionKey = DurableFileMutationIdentity.CreateActionKey("src/Second.cs");
        var store = new MultiOperationStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var sut = CreateSut(store, accessor);
        using var leaseScope = accessor.Push(Lease);
        var durableAction = DeveloperDurableOperationContextFactory.CreateFileAction(
            "developer/work-item/step-1",
            4,
            Workspace);

        var completedSession = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        try
        {
            _ = await sut.ExecuteAsync(completedSession, action, durableAction, CancellationToken.None);
        }
        finally
        {
            await sut.CloseAsync(completedSession, CancellationToken.None);
        }

        var replaySession = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        try
        {
            var firstTarget = Path.Combine(replaySession.WorkingPath, "src", "First.cs");
            var secondTarget = Path.Combine(replaySession.WorkingPath, "src", "Second.cs");
            store.InterfereOnceWhenRecoveringActionKey = firstActionKey;
            store.RecoveryInterference = () =>
                File.WriteAllText(firstTarget, "unrelated\n", new UTF8Encoding(false));

            var exception = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => sut.ExecuteAsync(
                replaySession,
                action,
                durableAction,
                CancellationToken.None));

            Assert.Contains("matches neither before nor after", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("unrelated\n", await File.ReadAllTextAsync(firstTarget));
            Assert.False(File.Exists(secondTarget));
            Assert.Empty(replaySession.Changes);
            Assert.Equal(2, store.GetPrepareCalls(firstActionKey));
            Assert.Equal(1, store.GetPrepareCalls(secondActionKey));
        }
        finally
        {
            await sut.CloseAsync(replaySession, CancellationToken.None);
        }
    }

    private DeveloperToolExecutor CreateSut(
        IDurableOperationStore store,
        IAgentExecutionLeaseAccessor accessor)
    {
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] });
        return new DeveloperToolExecutor(
            validator,
            new UnusedDotnetTool(),
            new AgentOptions { WorkspaceRoot = Path.Combine(root, "managed-workspaces") },
            store,
            accessor,
            new DurableFileMutationExecutor(store, accessor));
    }

    private DeveloperContext CreateContext()
    {
        var step = new TaskStep
        {
            Id = "step-1",
            Title = "durable multi-file edit",
            Description = "edit two files safely",
            RequiredRole = "Developer",
            AllowedPaths = ["src/**"],
            TargetFiles = ["src/First.cs", "src/Second.cs"],
            AcceptanceCriteria = ["changes are reconstructed"]
        };
        var plan = new TaskPlan { Goal = "recover file changes", Steps = [step] };
        var index = new ProjectIndex { ProjectPath = source };
        return new DeveloperContext(
            step,
            plan,
            index,
            null,
            null,
            CommandWorkspace: Workspace);
    }

    private static ApplyTextEditsAction CreateMultiFileAction(
        string originalFirst,
        string updatedFirst,
        string createdSecond) =>
        new()
        {
            Edits =
            [
                new TextEdit
                {
                    FilePath = "src/First.cs",
                    Operation = PatchOperation.Update,
                    ExpectedFileHash = HashText(originalFirst),
                    OldText = originalFirst,
                    Replacement = updatedFirst,
                    Reason = "update first"
                },
                new TextEdit
                {
                    FilePath = "src/Second.cs",
                    Operation = PatchOperation.Create,
                    Replacement = createdSecond,
                    Reason = "create second"
                }
            ]
        };

    private static string HashText(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private sealed class MultiOperationStore : IDurableOperationStore
    {
        private readonly Dictionary<Guid, Entry> entries = [];
        private readonly Dictionary<string, int> prepareCalls = new(StringComparer.Ordinal);

        public bool IsDurable => true;
        public string? FailPrepareOnceForActionKey { get; set; }
        public string? InterfereOnceWhenRecoveringActionKey { get; set; }
        public Action? RecoveryInterference { get; set; }
        public int OperationCount => entries.Count;

        public DurableOperationStatus GetStatus(string actionKey) =>
            entries.Values.Single(entry => entry.Definition.ActionKey == actionKey).Snapshot.Status;

        public DurableOperationStatus? TryGetStatus(string actionKey) =>
            entries.Values.SingleOrDefault(entry => entry.Definition.ActionKey == actionKey)?.Snapshot.Status;

        public int GetPrepareCalls(string actionKey) =>
            prepareCalls.GetValueOrDefault(actionKey);

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            prepareCalls[definition.ActionKey] = prepareCalls.GetValueOrDefault(definition.ActionKey) + 1;
            if (string.Equals(FailPrepareOnceForActionKey, definition.ActionKey, StringComparison.Ordinal))
            {
                FailPrepareOnceForActionKey = null;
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
                    "Multi-file durable operation definition changed during replay.");
            }

            if (entry.Snapshot.Status == DurableOperationStatus.Verified &&
                string.Equals(
                    InterfereOnceWhenRecoveringActionKey,
                    definition.ActionKey,
                    StringComparison.Ordinal))
            {
                InterfereOnceWhenRecoveringActionKey = null;
                RecoveryInterference?.Invoke();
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
                    $"Cannot observe multi-file operation from {entry.Snapshot.Status}.");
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
                    $"Cannot verify multi-file operation from {entry.Snapshot.Status}.");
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
                    $"Cannot mark multi-file operation from {entry.Snapshot.Status}.");
            }

            return Task.FromResult(entry.Snapshot);
        }

        private Entry Require(Guid operationId) =>
            entries.TryGetValue(operationId, out var entry)
                ? entry
                : throw new DurableOperationIntegrityException("Unknown multi-file operation.");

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

    private sealed class UnusedDotnetTool : IDotnetTool
    {
        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
