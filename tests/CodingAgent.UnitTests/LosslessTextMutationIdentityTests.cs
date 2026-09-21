using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class LosslessTextMutationIdentityTests(ITestOutputHelper output) : IDisposable
{
    private const string Message = "Text content is not valid Unicode for its encoding.";
    private static readonly byte[][] InvalidBytes =
    [
        [0xff], [0xc3, 0x28], [0xc0, 0xaf], [0xe2, 0x82], [0xed, 0xa0, 0x80], [0xf4, 0x90, 0x80, 0x80],
        [0xef, 0xbb, 0xbf, 0x80], [0xff, 0xfe, 0x00], [0xfe, 0xff, 0x00],
        [0xff, 0xfe, 0x00, 0xd8], [0xfe, 0xff, 0xd8, 0x00], [0xff, 0xfe, 0x00, 0xdc],
        [0xff, 0xfe, 0, 0, 0x41, 0, 0], [0, 0, 0xfe, 0xff, 0, 0, 0],
        [0xff, 0xfe, 0, 0, 0, 0, 0x11, 0], [0, 0, 0xfe, 0xff, 0, 0x11, 0, 0],
        [0xff, 0xfe, 0, 0, 0, 0xd8, 0, 0], [0, 0, 0xfe, 0xff, 0, 0, 0xd8, 0]
    ];
    private static readonly string[] Texts = ["", "alpha\r\nβ😀\0Z", "\ufffd", "\ufeffinner", "A\rB\nC", "e\u0301 vs é"];
    private readonly List<string> fixtureRoots = [];
    private bool testCompleted;
    private static readonly string[] Golden = ["E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", "4331D7D16EFFB10310E46B700B6167CAAEB9D48455F4914DC1D568241833FC69", "83D544CCC223C057D2BF80D3F2A32982C32C3C0DB8E2674820DA5064783FB097", "2AD7DAF660F3E0CB3DA98D15C0A1E58FCA46F3B53B1AB4A0E382A2CFEC21D70F", "C7C3403B0B74FDB411EBB6F00033165386A7CE605689E0DFF7F35FF7708D532B", "832CACA12D18B70335221A2F851239BCAF2705D20438FBD146ADFFDF6099865D"];
    public static IEnumerable<object[]> InvalidCases() => Enumerable.Range(0, InvalidBytes.Length).Select(id => new object[] { id });
    public static IEnumerable<object[]> AdmissionCases() => from id in Enumerable.Range(0, InvalidBytes.Length) from mode in Enumerable.Range(0, 4) select new object[] { id, mode };
    public static IEnumerable<object[]> DriftCases() => from id in Enumerable.Range(0, InvalidBytes.Length) from delete in new[] { false, true } select new object[] { id, delete };
    public static IEnumerable<object[]> FrozenCases() => from id in Enumerable.Range(0, InvalidBytes.Length) from after in new[] { false, true } from durable in new[] { false, true } select new object[] { id, after, durable };
    public static IEnumerable<object[]> ExactCases() => from id in Enumerable.Range(0, InvalidBytes.Length) from operation in new[] { DurableFileMutationKind.Create, DurableFileMutationKind.Update, DurableFileMutationKind.Delete } select new object[] { id, operation };
    public static IEnumerable<object[]> ValidCases() => from id in Enumerable.Range(0, Texts.Length) from codec in Enumerable.Range(0, 6) select new object[] { id, codec };

    [Theory, MemberData(nameof(InvalidCases))]
    public void MalformedBytes_DoNotReceiveReplacementTextIdentity(int id)
    {
        var error = Assert.Throws<InvalidDataException>(() => TextContentHasher.Compute(InvalidBytes[id]));
        AssertSafe(error);
        testCompleted = true;
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public void MalformedUtf16String_DoesNotReceiveReplacementIdentity(int id)
    {
        var text = id switch { 0 => "\ud800", 1 => "\udc00", _ => "x\ud800y" };
        AssertSafe(Assert.Throws<InvalidDataException>(() => TextContentHasher.Compute(text)));
        testCompleted = true;
    }

    [Theory, MemberData(nameof(AdmissionCases))]
    public async Task ActualTextAdmission_RejectsMalformedBytesWithoutDisclosure(int id, int mode)
    {
        var (root, target) = Fixture(InvalidBytes[id]);
        var options = new AgentOptions();
        var tool = new FileTool(new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] }), new ProjectIndexer(options), options);
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            if (mode == 0) _ = await SafeFileAccess.ReadAllTextAsync(root, target, 1024, CancellationToken.None);
            else if (mode == 1) _ = await tool.ReadFileAsync(root, "Value.md", CancellationToken.None);
            else if (mode == 2) _ = await tool.ComputeFileHashAsync(root, "Value.md", CancellationToken.None);
            else _ = await new ProjectIndexer(options).BuildIndexAsync(root, CancellationToken.None);
        });
        AssertSafe(error);
        Assert.Equal(InvalidBytes[id], await File.ReadAllBytesAsync(target));
        testCompleted = true;
    }

    [Theory, MemberData(nameof(DriftCases))]
    public async Task ActualMutation_RejectsLossyBeforeIdentityAndPreservesBytes(int id, bool delete)
    {
        var (root, target) = Fixture(InvalidBytes[id]);
        var before = Encoding.UTF8.GetBytes(LegacyDecode(InvalidBytes[id]));
        byte[]? after = delete ? null : Encoding.UTF8.GetBytes("after-change");
        var request = Request(target, delete ? DurableFileMutationKind.Delete : DurableFileMutationKind.Update,
            before, after, DurableFileContentComparison.BomAwareText, DurableFileContentComparison.ExactBytes);
        var error = await Record.ExceptionAsync(() => Executor().ExecuteAsync(request, CancellationToken.None));
        var remaining = File.Exists(target) ? await File.ReadAllBytesAsync(target) : null;
        output.WriteLine(JsonSerializer.Serialize(new { kind = "observed-drift", id, delete, target, before = Convert.ToBase64String(InvalidBytes[id]), remaining = remaining is null ? null : Convert.ToBase64String(remaining), exceptionType = error?.GetType().Name }));
        Assert.NotNull(error);
        Assert.Equal(typeof(DurableFileMutationExecutor).GetNestedType("FileMutationStateConflictException", System.Reflection.BindingFlags.NonPublic), error.GetType());
        Assert.Equal(InvalidBytes[id], remaining);
        Assert.Single(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, MemberData(nameof(FrozenCases))]
    public async Task MalformedFrozenText_IsRejectedBeforePhysicalOrJournalMutation(int id, bool after, bool durable)
    {
        var before = after ? Encoding.UTF8.GetBytes("before") : InvalidBytes[id];
        var desired = after ? InvalidBytes[id] : Encoding.UTF8.GetBytes("after");
        var (root, target) = Fixture(before);
        var store = new JournalSpy();
        var request = Request(target, DurableFileMutationKind.Update, before, desired,
            after ? DurableFileContentComparison.ExactBytes : DurableFileContentComparison.BomAwareText,
            after ? DurableFileContentComparison.BomAwareText : DurableFileContentComparison.ExactBytes);
        var accessor = new AgentExecutionLeaseAccessor();
        var job = Guid.Parse("51111111-1111-1111-1111-111111111111");
        using var lease = accessor.Push(new AgentJournalExecutionLease(job, OperationIdentity.CreateRunId(job, 1), OperationIdentity.CreateRunAttemptId(job, 1), 1, "text-test-worker", 9, "text-worker/v1", "text-orchestrator/v1", 20));
        var sut = new DurableFileMutationExecutor(durable ? store : DisabledDurableOperationStore.Instance, accessor);
        var error = await Record.ExceptionAsync(() => sut.ExecuteAsync(request, CancellationToken.None));
        var remaining = await File.ReadAllBytesAsync(target);
        output.WriteLine(JsonSerializer.Serialize(new { kind = "frozen-input", id, after, durable, target, before = Convert.ToBase64String(before), remaining = Convert.ToBase64String(remaining), journalCalls = store.Calls, exceptionType = error?.GetType().Name }));
        AssertSafe(Assert.IsType<InvalidDataException>(error));
        Assert.Equal(0, store.Calls);
        Assert.Equal(before, remaining);
        Assert.Single(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, MemberData(nameof(ExactCases))]
    public async Task ExactByteMutation_RemainsBinarySafe(int id, DurableFileMutationKind operation)
    {
        var (root, target) = Fixture(operation == DurableFileMutationKind.Create ? null : InvalidBytes[id]);
        byte[]? before = operation == DurableFileMutationKind.Create ? null : InvalidBytes[id];
        byte[]? after = operation == DurableFileMutationKind.Delete ? null : [.. InvalidBytes[id], 0xff];
        var request = Request(target, operation, before, after, DurableFileContentComparison.ExactBytes, DurableFileContentComparison.ExactBytes);
        var sut = Executor();
        var result = await sut.ExecuteAsync(request, CancellationToken.None);
        Assert.False(result.ReconciledExistingState);
        Assert.Equal(after, File.Exists(target) ? await File.ReadAllBytesAsync(target) : null);
        var replay = await sut.ExecuteAsync(request, CancellationToken.None);
        Assert.True(replay.ReconciledExistingState);
        Assert.Equal(after, File.Exists(target) ? await File.ReadAllBytesAsync(target) : null);
        testCompleted = true;
    }

    [Theory, MemberData(nameof(ValidCases))]
    public async Task ValidBomText_PreservesGoldenIdentityReadAndConditionalMutation(int id, int codec)
    {
        var text = Texts[id]; var bytes = Encode(text, codec);
        // A leading UTF8 U+FEFF without a separate preamble is itself the BOM; strip exactly one.
        var expectedText = id == 3 && codec == 0 ? "inner" : text;
        var expectedHash = id == 3 && codec == 0 ? "33BF6FBD7CD8379785A21E233D8E09F824E7BAB459168A96312C1C882C1D7E1F" : Golden[id];
        Assert.Equal(Golden[id], TextContentHasher.Compute(text));
        Assert.Equal(expectedHash, TextContentHasher.Compute(bytes));
        var (root, target) = Fixture(bytes);
        var read = await SafeFileAccess.ReadAllTextAsync(root, target, 1024, CancellationToken.None);
        Assert.NotNull(read); Assert.Equal(expectedText, read.Content); Assert.Equal(bytes.Length, read.Length);
        var result = await Executor().ExecuteAsync(Request(target, DurableFileMutationKind.Update, Encode(expectedText, 1), Encoding.UTF8.GetBytes("changed"), DurableFileContentComparison.BomAwareText, DurableFileContentComparison.ExactBytes), CancellationToken.None);
        Assert.False(result.ReconciledExistingState); Assert.Equal("changed", await File.ReadAllTextAsync(target));
        output.WriteLine($"Valid text vector: id={id}; codec={codec}; hash={expectedHash}");
        testCompleted = true;
    }

    [Fact]
    public async Task PreCancelledRead_RemainsCancelled()
    {
        var (root, target) = Fixture(InvalidBytes[0]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SafeFileAccess.ReadAllTextAsync(root, target, 1024, new CancellationToken(true)));
        Assert.Equal(InvalidBytes[0], await File.ReadAllBytesAsync(target));
        testCompleted = true;
    }

    public void Dispose()
    {
        if (!testCompleted) return;
        foreach (var root in fixtureRoots)
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void AssertSafe(InvalidDataException error) { Assert.Equal(Message, error.Message); Assert.Null(error.InnerException); }
    private static string LegacyDecode(byte[] bytes) { using var stream = new MemoryStream(bytes); using var reader = new StreamReader(stream, Encoding.UTF8, true); return reader.ReadToEnd(); }
    private static byte[] Encode(string text, int codec)
    {
        Encoding encoding = codec switch { 0 => new UTF8Encoding(false, true), 1 => new UTF8Encoding(true, true), 2 => new UnicodeEncoding(false, true, true), 3 => new UnicodeEncoding(true, true, true), 4 => new UTF32Encoding(false, true, true), _ => new UTF32Encoding(true, true, true) };
        return [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
    }
    private (string Root, string Target) Fixture(byte[]? bytes)
    {
        var root = Path.Combine(Path.GetTempPath(), "coding-agent-lossless-text-445", Guid.NewGuid().ToString("N"));
        fixtureRoots.Add(root);
        Directory.CreateDirectory(root); var target = Path.Combine(root, "Value.md"); if (bytes is not null) File.WriteAllBytes(target, bytes);
        return (root, target);
    }
    private static DurableFileMutationExecutor Executor() => new(DisabledDurableOperationStore.Instance, new AgentExecutionLeaseAccessor());
    private static DurableFileMutationRequest Request(string target, DurableFileMutationKind operation, byte[]? before, byte[]? after, DurableFileContentComparison beforeComparison, DurableFileContentComparison afterComparison)
    {
        var context = SourceIntegrationDurableOperationContextFactory.Create(Guid.Parse("52222222-2222-2222-2222-222222222222"), Guid.Parse("53333333-3333-3333-3333-333333333333"), new string('e', 64), SourceIntegrationMutationPhase.Apply).ForAction(DurableFileMutationIdentity.CreateActionKey("Value.md"));
        return new(context, target, "Value.md", operation, before, after, "source-integration-patch-set/v1", DurableFileMutationContractVersions.ComparisonAwareOperationSchemaVersion, DurableFileMutationContractVersions.ComparisonAwareReceiptSchemaVersion, beforeComparison, afterComparison, DurableFileMutationNodeContracts.SourceIntegrationNodeType, DurableFileMutationNodeContracts.SourceIntegrationNodeHandlerVersion, DurableFileMutationNodeContracts.SourceIntegrationNodeSchemaVersion);
    }
    private sealed class JournalSpy : IDurableOperationStore
    {
        public int Calls { get; private set; }
        public bool IsDurable => true;
        private Exception Reached() { Calls++; return new InvalidOperationException("Journal mutation was reached."); }
        public Task<DurableOperationSnapshot> GetOrPrepareAsync(AgentJournalExecutionLease lease, DurableOperationDefinition definition, CancellationToken cancellationToken = default) => throw Reached();
        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(AgentJournalExecutionLease lease, Guid operationId, string externalIdentity, CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default) => throw Reached();
        public Task<DurableOperationSnapshot> ObserveAsync(AgentJournalExecutionLease lease, Guid operationId, string observationType, string receiptJson, string receiptHash, short receiptSchemaVersion, CancellationToken cancellationToken = default) => throw Reached();
        public Task<DurableOperationSnapshot> VerifyAsync(AgentJournalExecutionLease lease, Guid operationId, string verificationHash, CancellationToken cancellationToken = default) => throw Reached();
        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid operationId, string failureClass, string errorCode, CancellationToken cancellationToken = default) => throw Reached();
    }
}
