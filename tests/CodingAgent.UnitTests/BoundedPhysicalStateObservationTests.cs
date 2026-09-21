using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[CollectionDefinition("PhysicalObservation456", DisableParallelization = true)]
public sealed class PhysicalObservation456Collection;

[Collection("PhysicalObservation456")]
public sealed class BoundedPhysicalStateObservationTests(ITestOutputHelper output) : IDisposable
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


    private readonly string root = Path.Combine(Path.GetTempPath(), "coding-agent-observation-456", Guid.NewGuid().ToString("N"));
    private bool testCompleted;
    private const long AllocationCeiling = 1024 * 1024;
    private static readonly string[] Encodings = ["utf8", "utf8bom", "utf16le", "utf16be", "utf32le", "utf32be"];

    public static IEnumerable<object[]> EquivalentStates()
    {
        foreach (var api in new[] { "durable-before", "durable-after", "patch-apply", "patch-rollback" })
            foreach (var encoding in Encodings)
                foreach (var value in new[] { "", "abc", "界\uFEFF😀\r\ne\u0301" })
                    yield return new object[] { api, encoding, value };
    }

    [Theory, MemberData(nameof(EquivalentStates))]
    public async Task SupportedEncodingBeforeOrAfterIdentityIsNotRejected(string api, string encoding, string value)
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var observed = Encode(encoding, value);
        await File.WriteAllBytesAsync(target, observed);
        if (api.StartsWith("durable", StringComparison.Ordinal))
        {
            var before = api == "durable-before" ? value : "different-before";
            var after = api == "durable-after" ? value : "different-after";
            var sut = new DurableFileMutationExecutor(DisabledDurableOperationStore.Instance, new AgentExecutionLeaseAccessor());
            var result = await sut.ExecuteAsync(CreateComparisonAwareRequest(target, DurableFileMutationKind.Update,
                Bytes(before), Bytes(after), DurableFileContentComparison.BomAwareText, DurableFileContentComparison.BomAwareText), CancellationToken.None);
            Assert.Equal(api == "durable-after", result.ReconciledExistingState);
            Assert.Equal(api == "durable-after" ? observed : Bytes(after), await File.ReadAllBytesAsync(target));
        }
        else
        {
            var recorder = new NoWriteExecutor();
            var phase = api == "patch-apply" ? SourceIntegrationMutationPhase.Apply : SourceIntegrationMutationPhase.Rollback;
            var before = api == "patch-apply" ? value : "different-before";
            var after = api == "patch-rollback" ? value : "different-after";
            await Patch(recorder).ApplyPatchSetAsync(PatchRequest(before, after, phase), new ActiveLease(), CancellationToken.None);
            Assert.Equal(1, recorder.Calls);
            Assert.Equal(observed, await File.ReadAllBytesAsync(target));
        }
        testCompleted = true;
    }

    [Theory]
    [InlineData("local")]
    [InlineData("prepared")]
    [InlineData("dispatched")]
    [InlineData("verified")]
    [InlineData("patch-apply")]
    [InlineData("patch-rollback")]
    public async Task OversizedDriftIsRejectedWithoutWholeFileAllocationOrMutation(string mode)
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        var drift = new byte[2 * 1024 * 1024];
        Array.Fill(drift, (byte)'x');
        // Warm up the same public consumer using an oversized but tiny drift file.
        await File.WriteAllBytesAsync(target, new byte[64]);
        for (var i = 0; i < 3; i++) await Reject(mode, target);
        await File.WriteAllBytesAsync(target, drift);
        var beforeHash = HashFile(target);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        await Reject(mode, target);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var afterHash = HashFile(target);
        output.WriteLine($"OBS456_ALLOCATION mode={mode} length={drift.Length} allocated={allocated} ceiling={AllocationCeiling}");
        output.WriteLine("OBS456_FILE " + System.Text.Json.JsonSerializer.Serialize(new { root, path = target, beforeHash, afterHash, length = new FileInfo(target).Length }));
        Assert.Equal(beforeHash, afterHash);
        Assert.Equal(drift.Length, new FileInfo(target).Length);
        Assert.Empty(Directory.GetFiles(root, "*.agent-tmp"));
        Assert.True(allocated <= AllocationCeiling, $"Observed drift allocated {allocated} above {AllocationCeiling} bytes.");
        testCompleted = true;
    }

    private async Task Reject(string mode, string target)
    {
        if (mode.StartsWith("patch", StringComparison.Ordinal))
        {
            var recorder = new NoWriteExecutor();
            var phase = mode == "patch-apply" ? SourceIntegrationMutationPhase.Apply : SourceIntegrationMutationPhase.Rollback;
            var error = await Assert.ThrowsAsync<PatchSetStateConflictException>(() => Patch(recorder).ApplyPatchSetAsync(
                PatchRequest("b", "a", phase), new ActiveLease(), CancellationToken.None));
            Assert.Equal(0, recorder.Calls);
            Assert.DoesNotContain(root, error.Message, StringComparison.OrdinalIgnoreCase);
            return;
        }
        var store = new InMemoryOperationStore(mode == "dispatched" ? DurableOperationStatus.Dispatched : DurableOperationStatus.Prepared);
        var sut = new DurableFileMutationExecutor(mode == "local" ? DisabledDurableOperationStore.Instance : store, AccessorWithLease());
        var request = CreateRequest(target, DurableFileMutationKind.Update, Bytes("b"), Bytes("a"));
        if (mode == "verified")
        {
            // Prepare a genuine Verified receipt on a separate owned path; operation identity excludes physical path.
            var seedPath = Path.Combine(root, "verified-seed.txt");
            await File.WriteAllBytesAsync(seedPath, Bytes("b"));
            await sut.ExecuteAsync(request with { TargetPath = seedPath }, CancellationToken.None);
            var authorizations = store.DispatchAuthorizations;
            await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => sut.ExecuteAsync(request, CancellationToken.None));
            Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
            Assert.Equal(authorizations, store.DispatchAuthorizations);
        }
        else if (mode == "local")
        {
            var error = await Record.ExceptionAsync(() => sut.ExecuteAsync(request, CancellationToken.None));
            Assert.NotNull(error);
            Assert.Equal("FileMutationStateConflictException", error.GetType().Name);
        }
        else
        {
            await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => sut.ExecuteAsync(request, CancellationToken.None));
            Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
            Assert.Null(store.Snapshot.ReceiptJson);
            Assert.Equal(mode == "prepared" ? 1 : 0, store.DispatchAuthorizations);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(8)]
    public async Task DriftAtEachPhysicalRecheckPreservesConflictOrPostwriteIntegrity(int atCall)
    {
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "Value.txt");
        await File.WriteAllBytesAsync(target, Bytes("b"));
        var drift = new byte[1024 * 1024]; Array.Fill(drift, (byte)'x');
        var lease = new ChangeOnEnsureLease(atCall, () => File.WriteAllBytes(target, drift));
        var sut = new DurableFileMutationExecutor(DisabledDurableOperationStore.Instance, new AgentExecutionLeaseAccessor());
        var request = CreateRequest(target, DurableFileMutationKind.Update, Bytes("b"), Bytes("a")) with { MutationLease = lease };
        var error = await Record.ExceptionAsync(() => sut.ExecuteAsync(request, CancellationToken.None));
        Assert.NotNull(error);
        if (atCall == 8) Assert.IsType<DurableOperationIntegrityException>(error);
        else Assert.Equal("FileMutationStateConflictException", error.GetType().Name);
        Assert.True(lease.Changed);
        Assert.Equal(drift, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.GetFiles(root, "*.agent-tmp"));
        testCompleted = true;
    }

    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(0, true, 4)]
    [InlineData(1, false, 1)]
    [InlineData(1, true, 8)]
    [InlineData(2147483647L, false, 2147483647L)]
    [InlineData(2147483647L, true, 8589934592L)]
    public void ReadLimitUsesOverflowSafeConservativeEncodingExpansion(long length, bool text, long expected)
    {
        var method = ReaderType().GetMethod("MaximumBytes", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Equal(expected, Assert.IsType<long>(method.Invoke(null, [length, text])));
        testCompleted = true;
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(17, false)]
    [InlineData(17, true)]
    [InlineData(65536, false)]
    [InlineData(65536, true)]
    public async Task GrowingOrNonseekableStreamNeverReadsBeyondLimitPlusProbe(int limit, bool seekable)
    {
        foreach (var actual in new[] { 0, limit, limit + 1, limit + 70000 }.Distinct())
        {
            using var source = new TrackingStream(actual, seekable, reportedLength: 0);
            var result = await ReadStream(source, limit, CancellationToken.None);
            Assert.True(source.ReadBytes <= (long)limit + 1);
            if (actual > limit) Assert.Null(result);
            else { Assert.NotNull(result); Assert.Equal(actual, result.Length); Assert.All(result, b => Assert.Equal((byte)'x', b)); }
            Assert.False(source.Disposed);
        }
        testCompleted = true;
    }

    [Fact]
    public async Task OversizedMetadataSkipsReadsAndCancellationDoesNotReturnAPrefix()
    {
        using var oversized = new TrackingStream(10, true, long.MaxValue);
        Assert.Null(await ReadStream(oversized, 17, CancellationToken.None));
        Assert.Equal(0, oversized.ReadCalls);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        using var never = new TrackingStream(10, false, 0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadStream(never, 17, canceled.Token));
        Assert.Equal(0, never.ReadCalls);
        using var during = new CancellationTokenSource();
        using var source = new TrackingStream(100, false, 0, () => during.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadStream(source, 100, during.Token));
        Assert.Equal(1, source.ReadCalls);
        testCompleted = true;
    }

    private static Type ReaderType()
    {
        var type = typeof(DurableFileMutationExecutor).Assembly.GetType("CodingAgent.Infrastructure.Projects.BoundedFileObservation");
        Assert.NotNull(type);
        return type;
    }
    private static async Task<byte[]?> ReadStream(Stream source, long limit, CancellationToken token)
    {
        var method = ReaderType().GetMethod("ReadStreamAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return await Assert.IsAssignableFrom<Task<byte[]?>>(method.Invoke(null, [source, limit, token]));
    }
    private PatchApplier Patch(IDurableFileMutationExecutor recorder) => new(
        new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] }), recorder);
    private PatchSetMutationRequest PatchRequest(string before, string after, SourceIntegrationMutationPhase phase)
    {
        var context = SourceIntegrationDurableOperationContextFactory.Create(WorkspaceId, WorkspaceGeneration, new string('e', 64), phase);
        var patch = new CodePatch
        {
            WorkItemId = "observation456",
            Changes = [new FilePatch {
            FilePath = "Value.txt", Operation = PatchOperation.Update, OriginalContent = before,
            OriginalContentHash = TextContentHasher.Compute(before), NewContent = after }]
        };
        return new PatchSetMutationRequest(context, root, [patch], ["**"], phase);
    }
    private static byte[] Encode(string id, string value)
    {
        Encoding encoding = id switch
        {
            "utf8" => new UTF8Encoding(false, true),
            "utf8bom" => new UTF8Encoding(true, true),
            "utf16le" => new UnicodeEncoding(false, true, true),
            "utf16be" => new UnicodeEncoding(true, true, true),
            "utf32le" => new UTF32Encoding(false, true, true),
            "utf32be" => new UTF32Encoding(true, true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(id))
        };
        return encoding.GetPreamble().Concat(encoding.GetBytes(value)).ToArray();
    }
    private static string HashFile(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
    public void Dispose()
    {
        if (testCompleted && Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class NoWriteExecutor : IDurableFileMutationExecutor
    {
        public int Calls { get; private set; }
        public Task<DurableFileMutationResult> ExecuteAsync(DurableFileMutationRequest request, CancellationToken token)
        { Calls++; return Task.FromResult(new DurableFileMutationResult(null, DurableFileMutationIdentity.ComputeRelativePathSha256(request.RelativePath), null, null, true)); }
    }
    private sealed class ActiveLease : IProjectLockLease
    {
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class ChangeOnEnsureLease(int atCall, Action change) : IProjectLockLease
    {
        private int calls;
        public bool Changed { get; private set; }
        public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken token)
        { token.ThrowIfCancellationRequested(); if (++calls == atCall) { change(); Changed = true; } return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class TrackingStream(int actualLength, bool seekable, long reportedLength, Action? afterRead = null) : Stream
    {
        public int ReadBytes { get; private set; }
        public int ReadCalls { get; private set; }
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => seekable;
        public override bool CanWrite => false;
        public override long Length => reportedLength;
        public override long Position { get => ReadBytes; set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            ReadCalls++;
            var count = Math.Min(7, Math.Min(buffer.Length, actualLength - ReadBytes));
            buffer.Span[..count].Fill((byte)'x'); ReadBytes += count; afterRead?.Invoke();
            return ValueTask.FromResult(count); // Deliberately ignores cancellation; the reader must check it.
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
