using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class DurableFileMutationExecutorTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("51111111-1111-1111-1111-111111111111");
    private static readonly Guid WorkspaceId = Guid.Parse("52222222-2222-2222-2222-222222222222");
    private static readonly Guid WorkspaceGeneration = Guid.Parse("53333333-3333-3333-3333-333333333333");
    private static readonly AgentJournalExecutionLease Lease = new(
        JobId,
        OperationIdentity.CreateRunId(JobId, 1),
        OperationIdentity.CreateRunAttemptId(JobId, 1),
        1,
        "file-test-worker",
        9,
        "file-test-worker/v1",
        "file-test-orchestrator/v1",
        20);

    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-durable-files",
        Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(DurableFileMutationKind.Create)]
    [InlineData(DurableFileMutationKind.Update)]
    [InlineData(DurableFileMutationKind.Delete)]
    public async Task NonDurableStore_AppliesConditionalMutation(DurableFileMutationKind mutation)
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "src", "Value.txt");
        var before = mutation == DurableFileMutationKind.Create ? null : Bytes("before\r\n");
        var after = mutation == DurableFileMutationKind.Delete ? null : Bytes("after\r\n");
        if (before is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllBytesAsync(target, before);
        }

        var request = CreateRequest(target, mutation, before, after);
        var sut = new DurableFileMutationExecutor(
            DisabledDurableOperationStore.Instance,
            new AgentExecutionLeaseAccessor());

        var result = await sut.ExecuteAsync(request, CancellationToken.None);

        Assert.Null(result.OperationId);
        Assert.False(result.ReconciledExistingState);
        if (after is null) Assert.False(File.Exists(target));
        else Assert.Equal(after, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task FirstDurableExecution_CheckpointsFileReceiptWithoutPlaintextPathOrSource()
    {
        Directory.CreateDirectory(root);
        var relative = "src/SecretAgentFile.cs";
        var target = Path.Combine(root, "src", "SecretAgentFile.cs");
        var secret = Bytes("TOP_SECRET_SOURCE_CONTENT");
        var store = new InMemoryOperationStore();
        var accessor = AccessorWithLease();
        var sut = new DurableFileMutationExecutor(store, accessor);

        var result = await sut.ExecuteAsync(
            CreateRequest(target, DurableFileMutationKind.Create, null, secret, relative),
            CancellationToken.None);

        Assert.NotNull(result.OperationId);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.Equal("file.result", store.ObservationType);
        Assert.Equal(secret, await File.ReadAllBytesAsync(target));
        Assert.DoesNotContain(relative, store.Snapshot.ReceiptJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretAgentFile", store.Snapshot.ReceiptJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TOP_SECRET_SOURCE_CONTENT", store.Snapshot.ReceiptJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(root, store.Snapshot.ReceiptJson!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("file/create", store.Definition!.ActionType);
        Assert.Equal(DurableReplayClass.VerifyThenRetry, store.Definition.ReplayClass);
    }

    [Fact]
    public async Task DispatchedWithAfterState_CheckpointsReceiptWithoutRepeatingMutation()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var before = Bytes("before");
        var after = Bytes("after");
        await File.WriteAllBytesAsync(target, after);
        var store = new InMemoryOperationStore(DurableOperationStatus.Dispatched);
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());

        var result = await sut.ExecuteAsync(
            CreateRequest(target, DurableFileMutationKind.Update, before, after),
            CancellationToken.None);

        Assert.True(result.ReconciledExistingState);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.Equal(after, await File.ReadAllBytesAsync(target));
        Assert.Equal(0, store.DispatchAuthorizations);
    }

    [Fact]
    public async Task DispatchedWithBeforeState_SafelyReplaysAndVerifies()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var before = Bytes("before");
        var after = Bytes("after");
        await File.WriteAllBytesAsync(target, before);
        var store = new InMemoryOperationStore(DurableOperationStatus.Dispatched);
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());

        var result = await sut.ExecuteAsync(
            CreateRequest(target, DurableFileMutationKind.Update, before, after),
            CancellationToken.None);

        Assert.False(result.ReconciledExistingState);
        Assert.Equal(after, await File.ReadAllBytesAsync(target));
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task DispatchedWithNeitherState_EntersManualRecovery()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        await File.WriteAllBytesAsync(target, Bytes("third-party"));
        var store = new InMemoryOperationStore(DurableOperationStatus.Dispatched);
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => sut.ExecuteAsync(
            CreateRequest(target, DurableFileMutationKind.Update, Bytes("before"), Bytes("after")),
            CancellationToken.None));

        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
        Assert.Equal("current_state_matches_neither_before_nor_after", store.Snapshot.ErrorCode);
        Assert.Equal("third-party", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task VerifiedOperation_RematerializesAfterStateIntoNewPhysicalWorkspace()
    {
        Directory.CreateDirectory(root);
        var before = Bytes("before");
        var after = Bytes("after");
        var firstTarget = Path.Combine(root, "copy-a", "Value.txt");
        var secondTarget = Path.Combine(root, "copy-b", "Value.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(firstTarget)!);
        Directory.CreateDirectory(Path.GetDirectoryName(secondTarget)!);
        await File.WriteAllBytesAsync(firstTarget, before);
        await File.WriteAllBytesAsync(secondTarget, before);
        var store = new InMemoryOperationStore();
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());
        var firstRequest = CreateRequest(
            firstTarget,
            DurableFileMutationKind.Update,
            before,
            after,
            "src/Value.txt");

        await sut.ExecuteAsync(firstRequest, CancellationToken.None);
        var result = await sut.ExecuteAsync(
            firstRequest with { TargetPath = secondTarget },
            CancellationToken.None);

        Assert.False(result.ReconciledExistingState);
        Assert.Equal(after, await File.ReadAllBytesAsync(secondTarget));
        Assert.Equal(1, store.DispatchAuthorizations);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task VerifiedOperation_WithNeitherState_FailsClosed()
    {
        Directory.CreateDirectory(root);
        var before = Bytes("before");
        var after = Bytes("after");
        var firstTarget = Path.Combine(root, "copy-a", "Value.txt");
        var secondTarget = Path.Combine(root, "copy-b", "Value.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(firstTarget)!);
        Directory.CreateDirectory(Path.GetDirectoryName(secondTarget)!);
        await File.WriteAllBytesAsync(firstTarget, before);
        await File.WriteAllBytesAsync(secondTarget, Bytes("unexpected"));
        var store = new InMemoryOperationStore();
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());
        var request = CreateRequest(
            firstTarget,
            DurableFileMutationKind.Update,
            before,
            after,
            "src/Value.txt");
        await sut.ExecuteAsync(request, CancellationToken.None);

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => sut.ExecuteAsync(
            request with { TargetPath = secondTarget },
            CancellationToken.None));

        Assert.Equal("unexpected", await File.ReadAllTextAsync(secondTarget));
    }

    [Fact]
    public async Task ObservedOperation_ReconcilesThenVerifiesWithoutNewDispatch()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var before = Bytes("before");
        var after = Bytes("after");
        await File.WriteAllBytesAsync(target, before);
        var store = new InMemoryOperationStore { FailVerificationOnce = true };
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());
        var request = CreateRequest(target, DurableFileMutationKind.Update, before, after);

        await Assert.ThrowsAsync<IOException>(() => sut.ExecuteAsync(request, CancellationToken.None));
        Assert.Equal(DurableOperationStatus.Observed, store.Snapshot!.Status);
        await File.WriteAllBytesAsync(target, before);

        var result = await sut.ExecuteAsync(request, CancellationToken.None);

        Assert.False(result.ReconciledExistingState);
        Assert.Equal(after, await File.ReadAllBytesAsync(target));
        Assert.Equal(1, store.DispatchAuthorizations);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ReceiptHashDrift_FailsClosedBeforePhysicalReconciliation()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var before = Bytes("before");
        var after = Bytes("after");
        await File.WriteAllBytesAsync(target, before);
        var store = new InMemoryOperationStore();
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());
        var request = CreateRequest(target, DurableFileMutationKind.Update, before, after);
        await sut.ExecuteAsync(request, CancellationToken.None);
        store.CorruptReceiptJson();
        await File.WriteAllBytesAsync(target, before);

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            sut.ExecuteAsync(request, CancellationToken.None));

        Assert.Equal(before, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task DurableStoreWithoutLease_FailsClosedBeforeMutation()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var sut = new DurableFileMutationExecutor(
            new InMemoryOperationStore(),
            new AgentExecutionLeaseAccessor());

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() => sut.ExecuteAsync(
            CreateRequest(target, DurableFileMutationKind.Create, null, Bytes("after")),
            CancellationToken.None));

        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task RelativePathActionKeyDrift_IsRejectedBeforeMutation()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var request = CreateRequest(target, DurableFileMutationKind.Create, null, Bytes("after"));
        request = request with { Context = request.Context.ForAction("mutate/" + new string('0', 64)) };
        var sut = new DurableFileMutationExecutor(
            DisabledDurableOperationStore.Instance,
            new AgentExecutionLeaseAccessor());

        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            sut.ExecuteAsync(request, CancellationToken.None));

        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task CheckpointFailure_AfterPhysicalMutation_ThrowsUnknownDispatchAndMarksManualRecovery()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var before = Bytes("before");
        var after = Bytes("after");
        await File.WriteAllBytesAsync(target, before);
        var store = new InMemoryOperationStore { FailObservation = true };
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => sut.ExecuteAsync(
            CreateRequest(target, DurableFileMutationKind.Update, before, after),
            CancellationToken.None));

        Assert.Equal(after, await File.ReadAllBytesAsync(target));
        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
        Assert.Equal("file_result_checkpoint_failed", store.Snapshot.ErrorCode);
    }

    [Fact]
    public async Task ComparisonAwareApply_AcceptsUtf8BomBefore_AndWritesCanonicalUtf8WithoutBom()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var semanticBefore = Bytes("before");
        var actualBomBefore = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes("before");
        var after = Bytes("after");
        await File.WriteAllBytesAsync(target, actualBomBefore);
        var store = new InMemoryOperationStore();
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());

        var result = await sut.ExecuteAsync(
            CreateComparisonAwareRequest(
                target,
                DurableFileMutationKind.Update,
                semanticBefore,
                after,
                DurableFileContentComparison.BomAwareText,
                DurableFileContentComparison.ExactBytes),
            CancellationToken.None);

        Assert.False(result.ReconciledExistingState);
        Assert.Equal(after, await File.ReadAllBytesAsync(target));
        Assert.Equal(DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion,
            store.Snapshot!.ReceiptSchemaVersion);
        Assert.Contains("\"beforeComparison\":1", store.Snapshot.ReceiptJson!, StringComparison.Ordinal);
        Assert.Contains("\"afterComparison\":0", store.Snapshot.ReceiptJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ComparisonAwareVerifiedOperation_RematerializesIntoBomBackedPhysicalWorkspace()
    {
        Directory.CreateDirectory(root);
        var before = Bytes("before");
        var after = Bytes("after");
        var firstTarget = Path.Combine(root, "copy-a", "Value.txt");
        var secondTarget = Path.Combine(root, "copy-b", "Value.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(firstTarget)!);
        Directory.CreateDirectory(Path.GetDirectoryName(secondTarget)!);
        await File.WriteAllBytesAsync(firstTarget, before);
        await File.WriteAllBytesAsync(
            secondTarget,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes("before"));
        var store = new InMemoryOperationStore();
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());
        var request = CreateComparisonAwareRequest(
            firstTarget,
            DurableFileMutationKind.Update,
            before,
            after,
            DurableFileContentComparison.BomAwareText,
            DurableFileContentComparison.ExactBytes);

        await sut.ExecuteAsync(request, CancellationToken.None);
        var replay = await sut.ExecuteAsync(request with { TargetPath = secondTarget }, CancellationToken.None);

        Assert.False(replay.ReconciledExistingState);
        Assert.Equal(after, await File.ReadAllBytesAsync(secondTarget));
        Assert.Equal(1, store.DispatchAuthorizations);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ComparisonAwareDispatched_WithNeitherSemanticBeforeNorExactAfter_EntersManualRecovery()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        await File.WriteAllTextAsync(target, "third-party", new UTF8Encoding(false));
        var store = new InMemoryOperationStore(DurableOperationStatus.Dispatched);
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => sut.ExecuteAsync(
            CreateComparisonAwareRequest(
                target,
                DurableFileMutationKind.Update,
                Bytes("before"),
                Bytes("after"),
                DurableFileContentComparison.BomAwareText,
                DurableFileContentComparison.ExactBytes),
            CancellationToken.None));

        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
        Assert.Equal("current_state_matches_neither_before_nor_after", store.Snapshot.ErrorCode);
        Assert.Equal("third-party", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task ComparisonAwareReceipt_ContainsOnlyDigestsAndLogicalMetadata()
    {
        Directory.CreateDirectory(root);
        const string relative = "src/HighlySensitiveName.cs";
        var target = Path.Combine(root, "src", "HighlySensitiveName.cs");
        var before = Bytes("TOP_SECRET_BEFORE");
        var after = Bytes("TOP_SECRET_AFTER");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllBytesAsync(target, before);
        var store = new InMemoryOperationStore();
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());

        await sut.ExecuteAsync(
            CreateComparisonAwareRequest(
                target,
                DurableFileMutationKind.Update,
                before,
                after,
                DurableFileContentComparison.BomAwareText,
                DurableFileContentComparison.ExactBytes,
                relative),
            CancellationToken.None);

        var receipt = store.Snapshot!.ReceiptJson!;
        Assert.DoesNotContain(relative, receipt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HighlySensitiveName", receipt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TOP_SECRET_BEFORE", receipt, StringComparison.Ordinal);
        Assert.DoesNotContain("TOP_SECRET_AFTER", receipt, StringComparison.Ordinal);
        Assert.DoesNotContain(root, receipt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(DurableFileMutationIdentity.ComputeRelativePathSha256(relative), receipt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ComparisonAwareNodeContractDrift_IsRejectedBeforePhysicalReplay()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var before = Bytes("before");
        var after = Bytes("after");
        await File.WriteAllBytesAsync(target, before);
        var store = new InMemoryOperationStore();
        var sut = new DurableFileMutationExecutor(store, AccessorWithLease());
        var request = CreateComparisonAwareRequest(
            target,
            DurableFileMutationKind.Update,
            before,
            after,
            DurableFileContentComparison.BomAwareText,
            DurableFileContentComparison.ExactBytes);
        await sut.ExecuteAsync(request, CancellationToken.None);
        await File.WriteAllBytesAsync(target, before);

        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() => sut.ExecuteAsync(
            request with { NodeHandlerVersion = "source-integration-file-node/v2" },
            CancellationToken.None));

        Assert.Equal(before, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task MutationLeaseLostBeforeAtomicReplace_DoesNotOverwriteTarget()
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var before = Bytes("before");
        var after = Bytes("after");
        await File.WriteAllBytesAsync(target, before);
        await using var lease = new FailOnEnsureLease(failOnCall: 6);
        var sut = new DurableFileMutationExecutor(
            DisabledDurableOperationStore.Instance,
            new AgentExecutionLeaseAccessor());
        var request = CreateComparisonAwareRequest(
            target,
            DurableFileMutationKind.Update,
            before,
            after,
            DurableFileContentComparison.BomAwareText,
            DurableFileContentComparison.ExactBytes) with
        {
            MutationLease = lease
        };

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() =>
            sut.ExecuteAsync(request, CancellationToken.None));

        Assert.Equal(before, await File.ReadAllBytesAsync(target));
        Assert.Single(Directory.GetFiles(root, ".Value.txt.*.agent-tmp", SearchOption.TopDirectoryOnly));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);

    private static AgentExecutionLeaseAccessor AccessorWithLease()
    {
        var accessor = new AgentExecutionLeaseAccessor();
        _ = accessor.Push(Lease);
        return accessor;
    }

    private static DurableFileMutationRequest CreateComparisonAwareRequest(
        string target,
        DurableFileMutationKind mutation,
        byte[]? before,
        byte[]? after,
        DurableFileContentComparison beforeComparison,
        DurableFileContentComparison afterComparison,
        string relative = "src/Value.txt")
    {
        var rootContext = SourceIntegrationDurableOperationContextFactory.Create(
            WorkspaceId,
            WorkspaceGeneration,
            new string('e', 64),
            SourceIntegrationMutationPhase.Apply);
        var context = rootContext.ForAction(DurableFileMutationIdentity.CreateActionKey(relative));
        return new DurableFileMutationRequest(
            context,
            target,
            relative,
            mutation,
            before,
            after,
            "source-integration-patch-set/v1",
            DurableFileMutationContractVersions.ComparisonAwareOperationSchemaVersion,
            DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion,
            beforeComparison,
            afterComparison,
            DurableFileMutationNodeContracts.SourceIntegrationNodeType,
            DurableFileMutationNodeContracts.SourceIntegrationNodeHandlerVersion,
            DurableFileMutationNodeContracts.SourceIntegrationNodeSchemaVersion);
    }

    private static DurableFileMutationRequest CreateRequest(
        string target,
        DurableFileMutationKind mutation,
        byte[]? before,
        byte[]? after,
        string relative = "src/Value.txt")
    {
        var workspace = new DeveloperCommandWorkspaceContext(
            "developer-session/file-tests",
            WorkspaceId,
            WorkspaceGeneration);
        var rootContext = DeveloperDurableOperationContextFactory.CreateFileAction(
            "developer/test-node",
            1,
            workspace);
        var context = rootContext.ForAction(DurableFileMutationIdentity.CreateActionKey(relative));
        return new DurableFileMutationRequest(
            context,
            target,
            relative,
            mutation,
            before,
            after,
            "unit-test-file-handler/v1");
    }

    private sealed class FailOnEnsureLease(int failOnCall) : IProjectLockLease
    {
        private readonly CancellationTokenSource lost = new();
        private int ensureCalls;

        public CancellationToken LeaseLostToken => lost.Token;

        public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref ensureCalls) >= failOnCall)
            {
                lost.Cancel();
                throw new ProjectLockLeaseLostException("Injected source mutation lease loss.");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lost.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InMemoryOperationStore(
        DurableOperationStatus initialStatus = DurableOperationStatus.Prepared) : IDurableOperationStore
    {
        public bool IsDurable => true;
        public DurableOperationDefinition? Definition { get; private set; }
        public DurableOperationSnapshot? Snapshot { get; private set; }
        public string? ObservationType { get; private set; }
        public int DispatchAuthorizations { get; private set; }
        public bool FailObservation { get; init; }
        public bool FailVerificationOnce { get; set; }

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Definition is null)
            {
                Definition = definition;
                var dispatched = initialStatus != DurableOperationStatus.Prepared;
                Snapshot = CreateSnapshot(
                    lease,
                    definition,
                    initialStatus,
                    dispatched ? 1 : 0,
                    dispatched ? $"file://{definition.OperationId:N}" : null);
            }
            else if (Definition != definition)
            {
                throw new DurableOperationDeterminismException(
                    "Test operation definition changed after preparation.");
            }

            return Task.FromResult(Snapshot!);
        }

        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string externalIdentity,
            CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(operationId);
            DispatchAuthorizations++;
            if (Snapshot!.Status == DurableOperationStatus.Prepared)
            {
                Snapshot = Snapshot with
                {
                    Status = DurableOperationStatus.Dispatched,
                    DispatchCount = 1,
                    ExternalIdentity = externalIdentity
                };
                return Task.FromResult(new DurableDispatchAuthorization(Snapshot, true, true));
            }

            return Task.FromResult(new DurableDispatchAuthorization(
                Snapshot,
                false,
                Snapshot.Status == DurableOperationStatus.Dispatched));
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
            Require(operationId);
            if (FailObservation) throw new IOException("simulated observation failure");
            ObservationType = observationType;
            if (Snapshot!.Status == DurableOperationStatus.Dispatched)
            {
                Snapshot = Snapshot with
                {
                    Status = DurableOperationStatus.Observed,
                    ReceiptJson = receiptJson,
                    ReceiptHash = receiptHash,
                    ReceiptSchemaVersion = receiptSchemaVersion
                };
                return Task.FromResult(Snapshot);
            }

            if (Snapshot.Status is DurableOperationStatus.Observed or DurableOperationStatus.Verified &&
                string.Equals(Snapshot.ReceiptJson, receiptJson, StringComparison.Ordinal) &&
                string.Equals(Snapshot.ReceiptHash, receiptHash, StringComparison.OrdinalIgnoreCase) &&
                Snapshot.ReceiptSchemaVersion == receiptSchemaVersion)
            {
                return Task.FromResult(Snapshot);
            }

            throw new DurableOperationIntegrityException(
                $"Cannot observe test operation from {Snapshot.Status}.");
        }

        public Task<DurableOperationSnapshot> VerifyAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string verificationHash,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(operationId);
            if (FailVerificationOnce)
            {
                FailVerificationOnce = false;
                throw new IOException("simulated verification failure");
            }
            if (Snapshot!.Status == DurableOperationStatus.Observed)
            {
                if (!string.Equals(Snapshot.ReceiptHash, verificationHash, StringComparison.OrdinalIgnoreCase))
                    throw new DurableOperationIntegrityException("Verification hash mismatch.");
                Snapshot = Snapshot with { Status = DurableOperationStatus.Verified };
            }
            else if (Snapshot.Status != DurableOperationStatus.Verified)
            {
                throw new DurableOperationIntegrityException(
                    $"Cannot verify test operation from {Snapshot.Status}.");
            }

            return Task.FromResult(Snapshot);
        }

        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(operationId);
            if (Snapshot!.Status == DurableOperationStatus.ManualRecovery)
                return Task.FromResult(Snapshot);
            if (Snapshot.Status != DurableOperationStatus.Dispatched)
                throw new DurableOperationIntegrityException(
                    $"Cannot mark test operation from {Snapshot.Status}.");
            Snapshot = Snapshot with
            {
                Status = DurableOperationStatus.ManualRecovery,
                FailureClass = failureClass,
                ErrorCode = errorCode,
                RetryDisposition = "manual_recovery"
            };
            return Task.FromResult(Snapshot);
        }

        public void CorruptReceiptJson()
        {
            Snapshot = Snapshot! with { ReceiptJson = Snapshot!.ReceiptJson + " " };
        }

        private void Require(Guid operationId)
        {
            if (Snapshot is null || Snapshot.OperationId != operationId)
                throw new DurableOperationIntegrityException("Unknown test operation.");
        }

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
    }
}
