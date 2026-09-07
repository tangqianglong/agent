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

public sealed class DeveloperCommandDurabilityTests : IDisposable
{
    private static readonly AgentWriterArtifactIdentity ToolArtifactIdentity = new(
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        new string('d', 64));
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-developer-command-durability-tests",
        Guid.NewGuid().ToString("N"));
    private readonly string _source;

    public DeveloperCommandDurabilityTests()
    {
        _source = Path.Combine(_root, "source");
        Directory.CreateDirectory(Path.Combine(_source, "src"));
        File.WriteAllText(
            Path.Combine(_source, "src", "Calculator.cs"),
            "public static class Calculator { public static int Value => 1; }\n",
            new UTF8Encoding(false));
    }

    [Fact]
    public async Task BuildReplay_WithReconstructedPhysicalSession_UsesVerifiedReceiptsWithoutRedispatch()
    {
        var fixture = CreateFixture();
        var command = DeveloperDurableOperationContextFactory.CreateCommandAction(
            fixture.DeveloperNodeKey,
            1,
            fixture.Context.CommandWorkspace!);
        string? firstPhysicalPath = null;
        string? replayPhysicalPath = null;

        using var lease = fixture.LeaseAccessor.Push(fixture.Lease);
        var first = await fixture.Executor.OpenAsync(fixture.Context, CancellationToken.None);
        try
        {
            firstPhysicalPath = first.WorkingPath;
            var result = await fixture.Executor.ExecuteAsync(
                first,
                new BuildAction(),
                command,
                CancellationToken.None);
            Assert.True(result.Success);
        }
        finally
        {
            await fixture.Executor.CloseAsync(first, CancellationToken.None);
        }

        var replay = await fixture.Executor.OpenAsync(fixture.Context, CancellationToken.None);
        try
        {
            replayPhysicalPath = replay.WorkingPath;
            var result = await fixture.Executor.ExecuteAsync(
                replay,
                new BuildAction(),
                command,
                CancellationToken.None);
            Assert.True(result.Success);
        }
        finally
        {
            await fixture.Executor.CloseAsync(replay, CancellationToken.None);
        }

        Assert.NotEqual(firstPhysicalPath, replayPhysicalPath);
        Assert.Equal(["restore", "build"], fixture.Shell.Commands);
        Assert.Equal(2, fixture.Store.OperationCount);
        Assert.All(fixture.Store.Snapshots, snapshot =>
            Assert.Equal(DurableOperationStatus.Verified, snapshot.Status));
        Assert.All(fixture.Store.Definitions, definition =>
            Assert.DoesNotContain(firstPhysicalPath!, definition.InputHash, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Takeover_RehydratesVerifiedFileEditAndReplaysCommandReceiptWithoutRedispatch()
    {
        const string original = "public static class Calculator { public static int Value => 1; }\n";
        const string updated = "public static class Calculator { public static int Value => 2; }\n";
        var fixture = CreateFixture();
        var editAction = new ApplyTextEditsAction
        {
            Edits =
            [
                new TextEdit
                {
                    FilePath = "src/Calculator.cs",
                    Operation = PatchOperation.Update,
                    ExpectedFileHash = HashText(original),
                    OldText = "Value => 1",
                    Replacement = "Value => 2",
                    Reason = "exercise durable takeover replay"
                }
            ]
        };
        var fileOperation = DeveloperDurableOperationContextFactory.CreateFileAction(
            fixture.DeveloperNodeKey,
            1,
            fixture.Context.CommandWorkspace!);
        var commandOperation = DeveloperDurableOperationContextFactory.CreateCommandAction(
            fixture.DeveloperNodeKey,
            2,
            fixture.Context.CommandWorkspace!);
        string firstPhysicalPath;

        using (fixture.LeaseAccessor.Push(fixture.Lease))
        {
            var first = await fixture.Executor.OpenAsync(fixture.Context, CancellationToken.None);
            try
            {
                firstPhysicalPath = first.WorkingPath;
                Assert.True(first.DurableCheckpointManaged);
                var edit = await fixture.Executor.ExecuteAsync(
                    first,
                    editAction,
                    fileOperation,
                    CancellationToken.None);
                var build = await fixture.Executor.ExecuteAsync(
                    first,
                    new BuildAction(),
                    commandOperation,
                    CancellationToken.None);

                Assert.True(edit.Success);
                Assert.True(build.Success);
                Assert.Equal(updated, await File.ReadAllTextAsync(
                    Path.Combine(first.WorkingPath, "src", "Calculator.cs")));
            }
            finally
            {
                await fixture.Executor.CloseAsync(first, CancellationToken.None);
            }
        }

        var takeoverLease = fixture.Lease with
        {
            LeaseOwner = "worker-b",
            FencingToken = fixture.Lease.FencingToken + 1
        };
        CodePatch patch;
        using (fixture.LeaseAccessor.Push(takeoverLease))
        {
            var takeover = await fixture.Executor.OpenAsync(fixture.Context, CancellationToken.None);
            try
            {
                Assert.True(takeover.DurableCheckpointManaged);
                Assert.NotEqual(firstPhysicalPath, takeover.WorkingPath);
                Assert.Equal(original, await File.ReadAllTextAsync(
                    Path.Combine(takeover.WorkingPath, "src", "Calculator.cs")));

                var replayedEdit = await fixture.Executor.ExecuteAsync(
                    takeover,
                    editAction,
                    fileOperation,
                    CancellationToken.None);
                var replayedBuild = await fixture.Executor.ExecuteAsync(
                    takeover,
                    new BuildAction(),
                    commandOperation,
                    CancellationToken.None);
                patch = await fixture.Executor.CreatePatchAsync(
                    takeover,
                    "durable takeover patch",
                    CancellationToken.None);

                Assert.True(replayedEdit.Success);
                Assert.True(replayedBuild.Success);
                Assert.Equal(updated, await File.ReadAllTextAsync(
                    Path.Combine(takeover.WorkingPath, "src", "Calculator.cs")));
            }
            finally
            {
                await fixture.Executor.CloseAsync(takeover, CancellationToken.None);
            }
        }

        Assert.Equal(original, await File.ReadAllTextAsync(
            Path.Combine(_source, "src", "Calculator.cs")));
        Assert.Equal(["restore", "build"], fixture.Shell.Commands);
        Assert.Equal(3, fixture.Store.OperationCount);
        Assert.All(fixture.Store.Snapshots, snapshot =>
            Assert.Equal(DurableOperationStatus.Verified, snapshot.Status));
        var change = Assert.Single(patch.Changes);
        Assert.Equal("src/Calculator.cs", change.FilePath);
        Assert.Equal(PatchOperation.Update, change.Operation);
        Assert.Equal(original, change.OriginalContent);
        Assert.Equal(updated, change.NewContent);
        Assert.Contains("-public static class Calculator", change.UnifiedDiff, StringComparison.Ordinal);
        Assert.Contains("+public static class Calculator", change.UnifiedDiff, StringComparison.Ordinal);
    }
    [Fact]
    public async Task AuthenticatedBuild_SignerRecovers_ReplaysVerifiedCommandWithoutPhysicalRedispatch()
    {
        var authenticator = new RecoverableReceiptAuthenticator();
        var fixture = CreateFixture(
            requireAuthenticatedReceipts: true,
            receiptAuthenticator: authenticator);
        var command = DeveloperDurableOperationContextFactory.CreateCommandAction(
            fixture.DeveloperNodeKey,
            1,
            fixture.Context.CommandWorkspace!);

        using (fixture.LeaseAccessor.Push(fixture.Lease))
        {
            var first = await fixture.Executor.OpenAsync(fixture.Context, CancellationToken.None);
            try
            {
                var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() =>
                    fixture.Executor.ExecuteAsync(
                        first,
                        new BuildAction(),
                        command,
                        CancellationToken.None));

                Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
                Assert.Null(error.InnerException);
                Assert.Equal(["restore", "build"], fixture.Shell.Commands);
                Assert.All(fixture.Store.Snapshots, snapshot =>
                    Assert.Equal(DurableOperationStatus.Verified, snapshot.Status));
            }
            finally
            {
                await fixture.Executor.CloseAsync(first, CancellationToken.None);
            }
        }

        authenticator.SigningAvailable = true;
        var takeoverLease = fixture.Lease with
        {
            LeaseOwner = "worker-b",
            FencingToken = fixture.Lease.FencingToken + 1
        };
        using (fixture.LeaseAccessor.Push(takeoverLease))
        {
            var takeover = await fixture.Executor.OpenAsync(fixture.Context, CancellationToken.None);
            try
            {
                var result = await fixture.Executor.ExecuteAsync(
                    takeover,
                    new BuildAction(),
                    command,
                    CancellationToken.None);

                Assert.True(result.Success);
                Assert.Equal(
                    DeveloperCommandVerificationReceiptProtocol.AuthenticatedSchemaVersion,
                    result.CommandVerification?.SchemaVersion);
            }
            finally
            {
                await fixture.Executor.CloseAsync(takeover, CancellationToken.None);
            }
        }

        Assert.Equal(["restore", "build"], fixture.Shell.Commands);
        Assert.Equal(2, fixture.Store.OperationCount);
        Assert.All(fixture.Store.Snapshots, snapshot =>
            Assert.Equal(DurableOperationStatus.Verified, snapshot.Status));
        Assert.Equal(2, authenticator.SignCalls);
    }

    [Fact]
    public async Task BuildRounds_WithDifferentSourceFingerprints_UseDistinctCommandNodes()
    {
        const string original = "public static class Calculator { public static int Value => 1; }\n";
        var fixture = CreateFixture();
        using var lease = fixture.LeaseAccessor.Push(fixture.Lease);
        var session = await fixture.Executor.OpenAsync(fixture.Context, CancellationToken.None);

        try
        {
            var first = DeveloperDurableOperationContextFactory.CreateCommandAction(
                fixture.DeveloperNodeKey,
                1,
                fixture.Context.CommandWorkspace!);
            var firstResult = await fixture.Executor.ExecuteAsync(
                session,
                new BuildAction(),
                first,
                CancellationToken.None);
            Assert.True(firstResult.Success);

            var mutation = DeveloperDurableOperationContextFactory.CreateFileAction(
                fixture.DeveloperNodeKey,
                2,
                fixture.Context.CommandWorkspace!);
            var mutationResult = await fixture.Executor.ExecuteAsync(
                session,
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = "src/Calculator.cs",
                            Operation = PatchOperation.Update,
                            ExpectedFileHash = HashText(original),
                            OldText = "Value => 1",
                            Replacement = "Value => 2",
                            Reason = "advance the verified source fingerprint"
                        }
                    ]
                },
                mutation,
                CancellationToken.None);
            Assert.True(mutationResult.Success);

            var second = DeveloperDurableOperationContextFactory.CreateCommandAction(
                fixture.DeveloperNodeKey,
                3,
                fixture.Context.CommandWorkspace!);
            var secondResult = await fixture.Executor.ExecuteAsync(
                session,
                new BuildAction(),
                second,
                CancellationToken.None);

            Assert.True(secondResult.Success);
            Assert.NotEqual(first.NodeKey, second.NodeKey);
            Assert.Equal(["restore", "build", "restore", "build"], fixture.Shell.Commands);
            Assert.Equal(5, fixture.Store.OperationCount);
            Assert.Equal(
                2,
                fixture.Store.Definitions
                    .Where(definition => definition.ActionKey is "restore" or "build")
                    .Select(definition => definition.NodeKey)
                    .Distinct(StringComparer.Ordinal)
                    .Count());
        }
        finally
        {
            await fixture.Executor.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Test_WithUnknownPriorDispatch_MovesToManualRecoveryWithoutPhysicalRedispatch()
    {
        var fixture = CreateFixture(seedDispatchedActionKey: "test");
        var command = DeveloperDurableOperationContextFactory.CreateCommandAction(
            fixture.DeveloperNodeKey,
            1,
            fixture.Context.CommandWorkspace!);
        using var lease = fixture.LeaseAccessor.Push(fixture.Lease);
        var session = await fixture.Executor.OpenAsync(fixture.Context, CancellationToken.None);

        try
        {
            await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() =>
                fixture.Executor.ExecuteAsync(
                    session,
                    new TestAction(),
                    command,
                    CancellationToken.None));

            Assert.Empty(fixture.Shell.Commands);
            var snapshot = Assert.Single(fixture.Store.Snapshots);
            Assert.Equal(DurableOperationStatus.ManualRecovery, snapshot.Status);
            Assert.Equal("manual", snapshot.RetryDisposition);
            Assert.Equal(1, fixture.Store.MarkManualRecoveryCount);
        }
        finally
        {
            await fixture.Executor.CloseAsync(session, CancellationToken.None);
        }
    }

    private Fixture CreateFixture(
        string? seedDispatchedActionKey = null,
        bool requireAuthenticatedReceipts = false,
        IDeveloperReceiptAuthenticator? receiptAuthenticator = null)
    {
        const string developerNodeKey = "work-item/hash/developer/candidate/hash";
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("fefc19dc-546f-4476-a120-fd2fe786e946"),
            Guid.Parse("73bb74df-d926-4c81-b566-966db3dd7fd2"),
            developerNodeKey);
        var step = new TaskStep
        {
            Id = "step-1",
            Title = "build candidate",
            Description = "verify candidate",
            RequiredRole = "Developer",
            AllowedPaths = ["src/**"],
            TargetFiles = ["src/Calculator.cs"],
            AcceptanceCriteria = ["builds"]
        };
        var context = new DeveloperContext(
            step,
            new TaskPlan { Goal = "production durability", Steps = [step] },
            new ProjectIndex { ProjectPath = _source },
            null,
            null,
            CandidateId: "candidate-1",
            CommandWorkspace: workspace);
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var store = new MultiOperationStore(seedDispatchedActionKey);
        var shell = new RecordingShellTool();
        var durable = new DurableCommandExecutor(
            store,
            leaseAccessor,
            new AgentExecutionOptions(),
            new AgentOptions(),
            ToolArtifactIdentity);
        var dotnet = new DotnetTool(shell, durable, new WorkspaceFingerprintProvider());
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = requireAuthenticatedReceipts
        };
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        var sessionCheckpointStore = new LocalDeveloperSessionCheckpointStore();
        var executor = new DeveloperToolExecutor(
            validator,
            dotnet,
            options,
            store,
            leaseAccessor,
            sessionCheckpointStore: sessionCheckpointStore,
            receiptAuthenticator: receiptAuthenticator);
        var jobId = Guid.Parse("b81983c8-7b6f-4b95-8e02-c46244be0a33");
        var lease = new AgentJournalExecutionLease(
            jobId,
            OperationIdentity.CreateRunId(jobId, 1),
            OperationIdentity.CreateRunAttemptId(jobId, 1),
            1,
            "worker-a",
            1,
            "worker/v1",
            "orchestrator/v1",
            20);
        return new Fixture(
            developerNodeKey,
            context,
            executor,
            leaseAccessor,
            lease,
            store,
            shell,
            sessionCheckpointStore);
    }

    private static string HashText(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed record Fixture(
        string DeveloperNodeKey,
        DeveloperContext Context,
        DeveloperToolExecutor Executor,
        AgentExecutionLeaseAccessor LeaseAccessor,
        AgentJournalExecutionLease Lease,
        MultiOperationStore Store,
        RecordingShellTool Shell,
        LocalDeveloperSessionCheckpointStore SessionCheckpointStore);

    private sealed class RecoverableReceiptAuthenticator : IDeveloperReceiptAuthenticator
    {
        public bool SigningAvailable { get; set; }
        public int SignCalls { get; private set; }
        public bool CanSign => true;

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            new(DeveloperReceiptAuthenticationRuntimeCondition.Ready, 1, DateTimeOffset.UtcNow.AddDays(30));

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject)
        {
            SignCalls++;
            if (!SigningAvailable)
                throw new InvalidOperationException("private signer detail must not escape");
            return new DeveloperReceiptAuthentication(
                "test-developer-receipt-authentication/v1",
                "test-signature",
                "test-key",
                1,
                Convert.ToBase64String(new byte[64]));
        }

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => true;
    }

    private sealed class RecordingShellTool : IShellTool
    {
        public List<string> Commands { get; } = [];

        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            var action = command.Arguments[0];
            Commands.Add(action);
            return Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = command.FileName,
                Arguments = string.Join(' ', command.Arguments),
                ExitCode = 0,
                StandardOutput = action == "test"
                    ? "Passed! - Failed: 0, Passed: 1, Skipped: 0, Total: 1"
                    : $"{action} succeeded"
            });
        }
    }

    private sealed class MultiOperationStore(string? seedDispatchedActionKey) : IDurableOperationStore
    {
        private readonly object _sync = new();
        private readonly Dictionary<(Guid NodeExecutionId, string ActionKey), Entry> _entries = [];

        public bool IsDurable => true;
        public int MarkManualRecoveryCount { get; private set; }
        public int OperationCount
        {
            get { lock (_sync) return _entries.Count; }
        }
        public IReadOnlyList<DurableOperationSnapshot> Snapshots
        {
            get { lock (_sync) return _entries.Values.Select(entry => entry.Snapshot).ToArray(); }
        }
        public IReadOnlyList<DurableOperationDefinition> Definitions
        {
            get { lock (_sync) return _entries.Values.Select(entry => entry.Definition).ToArray(); }
        }

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                var key = (definition.NodeExecutionId, definition.ActionKey);
                if (_entries.TryGetValue(key, out var existing))
                {
                    if (existing.Definition.OperationId != definition.OperationId ||
                        !string.Equals(existing.Definition.InputHash, definition.InputHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new DurableOperationDeterminismException(
                            "Command operation input changed for an existing logical action.");
                    }
                    return Task.FromResult(existing.Snapshot);
                }

                var status = string.Equals(
                    definition.ActionKey,
                    seedDispatchedActionKey,
                    StringComparison.Ordinal)
                    ? DurableOperationStatus.Dispatched
                    : DurableOperationStatus.Prepared;
                var snapshot = CreateSnapshot(lease, definition, status);
                _entries.Add(key, new Entry(definition, snapshot));
                return Task.FromResult(snapshot);
            }
        }

        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string externalIdentity,
            CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default)
        {
            lock (_sync)
            {
                var entry = Find(operationId);
                if (entry.Snapshot.Status != DurableOperationStatus.Prepared)
                    return Task.FromResult(new DurableDispatchAuthorization(entry.Snapshot, false, false));

                entry.Snapshot = entry.Snapshot with
                {
                    Status = DurableOperationStatus.Dispatched,
                    DispatchCount = 1,
                    ExternalIdentity = externalIdentity
                };
                return Task.FromResult(new DurableDispatchAuthorization(entry.Snapshot, true, true));
            }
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
            lock (_sync)
            {
                var entry = Find(operationId);
                entry.Snapshot = entry.Snapshot with
                {
                    Status = DurableOperationStatus.Observed,
                    ReceiptJson = receiptJson,
                    ReceiptHash = receiptHash,
                    ReceiptSchemaVersion = receiptSchemaVersion
                };
                return Task.FromResult(entry.Snapshot);
            }
        }

        public Task<DurableOperationSnapshot> VerifyAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string verificationHash,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                var entry = Find(operationId);
                entry.Snapshot = entry.Snapshot with { Status = DurableOperationStatus.Verified };
                return Task.FromResult(entry.Snapshot);
            }
        }

        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                var entry = Find(operationId);
                MarkManualRecoveryCount++;
                entry.Snapshot = entry.Snapshot with
                {
                    Status = DurableOperationStatus.ManualRecovery,
                    FailureClass = failureClass,
                    ErrorCode = errorCode,
                    RetryDisposition = "manual"
                };
                return Task.FromResult(entry.Snapshot);
            }
        }

        private Entry Find(Guid operationId) =>
            _entries.Values.Single(entry => entry.Definition.OperationId == operationId);

        private static DurableOperationSnapshot CreateSnapshot(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition definition,
            DurableOperationStatus status) =>
            new(
                definition.OperationId,
                lease.RunAttemptId,
                definition.NodeExecutionId,
                definition.NodeKey,
                definition.ActionKey,
                definition.InputHash,
                status,
                definition.ReplayClass,
                status == DurableOperationStatus.Prepared ? 0 : 1,
                status == DurableOperationStatus.Prepared
                    ? null
                    : $"command://{definition.OperationId:N}",
                null,
                null,
                null,
                null,
                null,
                null);

        private sealed class Entry(
            DurableOperationDefinition definition,
            DurableOperationSnapshot snapshot)
        {
            public DurableOperationDefinition Definition { get; } = definition;
            public DurableOperationSnapshot Snapshot { get; set; } = snapshot;
        }
    }
}
