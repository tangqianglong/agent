using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

// This class measures process-wide allocation; unrelated parallel tests would pollute it.
[CollectionDefinition("Patch-set input admission", DisableParallelization = true)]
public sealed class PatchSetInputAdmissionCollection { }

[Collection("Patch-set input admission")]
public sealed class PatchSetInputAdmissionTests : IDisposable
{
    private const string ByteOption = "MaxPatchSetPreparationBytes";
    private const string CountOption = "MaxPatchSetChanges";
    private const string LimitMessage = "Patch set exceeds the configured preparation input limit.";
    private readonly string root = Path.Combine(Path.GetTempPath(), "coding-agent-patch-set-admission-459", Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper output;
    private bool testCompleted;
    public PatchSetInputAdmissionTests(ITestOutputHelper output) { this.output = output; Directory.CreateDirectory(root); }
    private string FileFor(string path) => Path.Combine(root, path);
    private IProjectPathValidator Validator() => new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] });
    private static void Set(AgentOptions options, string property, long value) => typeof(AgentOptions).GetProperty(property)?.SetValue(options, checked((int)value));
    private static FilePatch Change(string path, string? before, string? after) => new() { FilePath = path, Operation = before is null ? PatchOperation.Create : after is null ? PatchOperation.Delete : PatchOperation.Update, OriginalContent = before, OriginalContentHash = before is null ? null : TextContentHasher.Compute(before), NewContent = after };
    private static CodePatch Patch(params FilePatch[] changes) => new() { Changes = [.. changes] };
    private static long Cost(FilePatch change) => 2L * ((change.FilePath?.Length ?? 0) + (long)(change.OriginalContentHash?.Length ?? 0) + (change.OriginalContent?.Length ?? 0) + (change.NewContent?.Length ?? 0) + (change.UnifiedDiff?.Length ?? 0) + (change.Reason?.Length ?? 0)) + (change.OriginalContent is null ? 0 : Encoding.UTF8.GetByteCount(change.OriginalContent)) + (change.NewContent is null ? 0 : Encoding.UTF8.GetByteCount(change.NewContent));
    private PatchSetMutationRequest Request(IReadOnlyList<CodePatch> patches, SourceIntegrationMutationPhase phase = SourceIntegrationMutationPhase.Apply) => new(SourceIntegrationDurableOperationContextFactory.Create(Guid.Parse("61111111-1111-1111-1111-111111111111"), Guid.Parse("62222222-2222-2222-2222-222222222222"), new string('e', 64), phase), root, patches, ["**"], phase);
    private Task Apply(AgentOptions options, TrackingExecutor? executor, IReadOnlyList<CodePatch> patches, IProjectLockLease? lease = null, SourceIntegrationMutationPhase phase = SourceIntegrationMutationPhase.Apply) => new PatchApplier(Validator(), executor, options).ApplyPatchSetAsync(Request(patches, phase), lease ?? new TestLease(), CancellationToken.None);
    private static async Task Rejected(Func<Task> call) { var exception = await Assert.ThrowsAsync<InvalidOperationException>(call); Assert.Equal(LimitMessage, exception.Message); }
    public static IEnumerable<object[]> Boundaries() => from text in new[] { "ascii", "é", "世界", "🌍" } from operation in Enumerable.Range(0, 3) from below in new[] { false, true } from rollback in new[] { false, true } select new object[] { text, operation, below, rollback };

    [Theory, MemberData(nameof(Boundaries))]
    public async Task ExactBoundary_ChargesUtf16AndUtf8BeforeDispatch(string text, int operation, bool below, bool rollback)
    {
        var before = operation == 0 ? null : "before " + text;
        var after = operation == 2 ? null : "after " + text;
        if (before is not null) File.WriteAllText(FileFor("A.cs"), before, new UTF8Encoding(false));
        var change = Change("A.cs", before, after); var options = new AgentOptions(); Set(options, ByteOption, Cost(change) - (below ? 1 : 0)); var executor = new TrackingExecutor();
        var phase = rollback ? SourceIntegrationMutationPhase.Rollback : SourceIntegrationMutationPhase.Apply;
        if (below) { await Rejected(() => Apply(options, executor, [Patch(change)], phase: phase)); Assert.Empty(executor.Requests); Assert.Equal(before, File.Exists(FileFor("A.cs")) ? File.ReadAllText(FileFor("A.cs")) : null); }
        else { await Apply(options, executor, [Patch(change)], phase: phase); var dispatched = Assert.Single(executor.Requests); Assert.Equal(before is null ? null : Encoding.UTF8.GetBytes(before), dispatched.BeforeContent); Assert.Equal(after is null ? null : Encoding.UTF8.GetBytes(after), dispatched.AfterContent); Assert.Equal("source-integration-patch-set/v1", dispatched.HandlerVersion); Assert.Equal((short)2, dispatched.OperationSchemaVersion); Assert.Equal((short)2, dispatched.ReceiptSchemaVersion); Assert.Equal(rollback ? DurableFileContentComparison.ExactBytes : DurableFileContentComparison.BomAwareText, dispatched.BeforeComparison); Assert.Equal(rollback ? DurableFileContentComparison.BomAwareText : DurableFileContentComparison.ExactBytes, dispatched.AfterComparison); Assert.Equal(after, File.Exists(FileFor("A.cs")) ? File.ReadAllText(FileFor("A.cs")) : null); }
        testCompleted = true;
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task MultiplePatches_AggregateBudgetRejectsBeforeAnyPrefix(bool durable, bool below)
    {
        File.WriteAllText(FileFor("A.cs"), "before"); File.WriteAllText(FileFor("B.cs"), "before");
        var a = Change("A.cs", "before", "after"); var b = Change("B.cs", "before", "after"); var options = new AgentOptions(); Set(options, ByteOption, Cost(a) + Cost(b) - (below ? 1 : 0)); var executor = new TrackingExecutor();
        if (below) { await Rejected(() => Apply(options, durable ? executor : null, [Patch(a), Patch(b)])); Assert.Empty(executor.Requests); }
        else await Apply(options, durable ? executor : null, [Patch(a), Patch(b)]);
        Assert.Equal(below ? "before" : "after", File.ReadAllText(FileFor("A.cs"))); Assert.Equal(below ? "before" : "after", File.ReadAllText(FileFor("B.cs")));
        testCompleted = true;
    }

    [Theory, InlineData(0, false), InlineData(0, true), InlineData(1, false), InlineData(1, true), InlineData(2, false), InlineData(2, true)]
    public async Task CollapsedPaths_DoNotRefundIntermediateOrNoOpPayload(int mode, bool below)
    {
        var middle = new string('界', 2048);
        FilePatch a, b;
        if (mode == 2) { a = Change("A.cs", null, middle); b = Change("A.cs", middle, null); }
        else { File.WriteAllText(FileFor("A.cs"), "before"); a = Change("A.cs", "before", mode == 0 ? middle : "before"); b = Change("A.cs", a.NewContent, "before"); }
        var options = new AgentOptions(); Set(options, ByteOption, Cost(a) + Cost(b) - (below ? 1 : 0)); var executor = new TrackingExecutor();
        if (below) { await Rejected(() => Apply(options, executor, [Patch(a), Patch(b)])); Assert.Empty(executor.Requests); }
        else { await Apply(options, executor, [Patch(a), Patch(b)]); Assert.Equal(mode == 2 ? 0 : 1, executor.Requests.Count); }
        Assert.Equal(mode != 2, File.Exists(FileFor("A.cs"))); if (mode != 2) Assert.Equal("before", File.ReadAllText(FileFor("A.cs")));
        testCompleted = true;
    }

    [Theory, InlineData("Reason"), InlineData("UnifiedDiff"), InlineData("OriginalContentHash"), InlineData("FilePath")]
    public async Task MetadataBudget_IsRejectedBeforeManifestValidation(string property)
    {
        var change = Change("A.cs", null, "after"); typeof(FilePatch).GetProperty(property)!.SetValue(change, new string('x', 4096));
        var options = new AgentOptions(); Set(options, ByteOption, 128); var executor = new TrackingExecutor();
        await Rejected(() => Apply(options, executor, [Patch(change)])); Assert.Empty(executor.Requests); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task CountBudget_UsesAllChangesNotDistinctPaths(bool durable, bool below)
    {
        File.WriteAllText(FileFor("A.cs"), "same"); var options = new AgentOptions(); Set(options, CountOption, below ? 2 : 3); var executor = new TrackingExecutor();
        CodePatch[] patches = [Patch(Change("A.cs", "same", "same")), Patch(Change("A.cs", "same", "same"), Change("A.cs", "same", "same"))];
        if (below) { await Rejected(() => Apply(options, durable ? executor : null, patches)); Assert.Empty(executor.Requests); }
        else await Apply(options, durable ? executor : null, patches);
        Assert.Equal("same", File.ReadAllText(FileFor("A.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task HugeOuterCount_IsRejectedBeforeIndexerOrPlanAllocation()
    {
        await Rejected(() => Apply(new AgentOptions(), new TrackingExecutor(), new HugePatchList())); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, InlineData(ByteOption, 0), InlineData(ByteOption, -1), InlineData(ByteOption, 64000001), InlineData(ByteOption, int.MaxValue), InlineData(CountOption, 0), InlineData(CountOption, -1), InlineData(CountOption, 100001), InlineData(CountOption, int.MaxValue)]
    public async Task InvalidDirectOptions_FailClosedInBothEntryModes(string property, int value)
    {
        var options = new AgentOptions(); Set(options, property, value); var executor = new TrackingExecutor();
        await Rejected(() => Apply(options, executor, [Patch(Change("A.cs", null, "after"))]));
        await Rejected(() => Apply(options, null, [Patch(Change("B.cs", null, "after"))])); Assert.Empty(executor.Requests); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, InlineData(ByteOption, 0), InlineData(ByteOption, 64000001), InlineData(CountOption, 0), InlineData(CountOption, 100001)]
    public void ProductionValidation_RejectsInvalidRange(string name, int value)
    {
        var property = typeof(AgentOptions).GetProperty(name); Assert.NotNull(property); var options = new AgentOptions(); property.SetValue(options, value); var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges); Assert.Contains(name, error.Message, StringComparison.Ordinal);
        testCompleted = true;
    }

    [Theory, InlineData(ByteOption, 1, 16000000), InlineData(ByteOption, 64000000, 16000000), InlineData(CountOption, 1, 1000), InlineData(CountOption, 100000, 1000)]
    public void ProductionValidation_AcceptsDocumentedRangeAndDefaults(string name, int value, int expectedDefault)
    {
        var property = typeof(AgentOptions).GetProperty(name); Assert.NotNull(property); var options = new AgentOptions(); Assert.Equal(expectedDefault, property.GetValue(options)); property.SetValue(options, value); options.ValidateProductionRanges();
        testCompleted = true;
    }

    [Fact]
    public async Task DefaultDirectConstructor_HasFiniteWholeSetBudget()
    {
        var change = Change("A.cs", null, "after"); change.Reason = new string('x', 8_000_001); var executor = new TrackingExecutor();
        await Rejected(() => new PatchApplier(Validator(), executor).ApplyPatchSetAsync(Request([Patch(change)]), new TestLease(), CancellationToken.None)); Assert.Empty(executor.Requests); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Fact]
    public async Task OversizedNewContent_IsRejectedBeforeUtf8ArrayOrExecutorAllocation()
    {
        var change = Change("A.cs", null, new string('界', 2_097_152)); var options = new AgentOptions(); Set(options, ByteOption, 1024); var executor = new TrackingExecutor();
        var start = GC.GetTotalAllocatedBytes(true); var error = await Record.ExceptionAsync(() => Apply(options, executor, [Patch(change)])); var allocated = GC.GetTotalAllocatedBytes(true) - start;
        output.WriteLine("SET459-ALLOCATION " + JsonSerializer.Serialize(new { allocated, ceiling = 1_048_576, inputCharacters = change.NewContent!.Length }));
        Assert.True(allocated < 1_048_576, $"Rejected manifest preparation allocated {allocated} bytes."); Assert.IsType<InvalidOperationException>(error); Assert.Equal(LimitMessage, error.Message); Assert.Empty(executor.Requests); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task FrozenWholeSet_SurvivesInputAndOptionChangesAtFirstAwait(bool durable)
    {
        var a = Change("A.cs", null, "first"); var b = Change("B.cs", null, "second"); List<CodePatch> patches = [Patch(a), Patch(b)]; var options = new AgentOptions(); Set(options, ByteOption, Cost(a) + Cost(b)); Set(options, CountOption, 2); var executor = new TrackingExecutor();
        var lease = new TestLease(() => { b.NewContent = new string('x', 4096); b.FilePath = "injected.cs"; patches[1].Changes = [Change("injected.cs", null, "injected")]; patches.Add(Patch(Change("extra.cs", null, "extra"))); Set(options, ByteOption, 1); Set(options, CountOption, 1); });
        await Apply(options, durable ? executor : null, patches, lease);
        Assert.Equal("first", File.ReadAllText(FileFor("A.cs"))); Assert.Equal("second", File.ReadAllText(FileFor("B.cs"))); Assert.False(File.Exists(FileFor("injected.cs"))); Assert.False(File.Exists(FileFor("extra.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task ProductionDescriptor_UsesBoundPatchSetOptions()
    {
        var config = new ConfigurationBuilder().AddValidAgentSecurityDefaults().AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:" + ByteOption] = "1", ["Agent:" + CountOption] = "1" }).Build();
        var registered = new ServiceCollection(); registered.AddCodingAgent(config, runsWorker: false); var descriptor = Assert.Single(registered, d => d.ServiceType == typeof(IPatchApplier));
        var boundOptions = Assert.IsType<AgentOptions>(Assert.Single(registered, d => d.ServiceType == typeof(AgentOptions)).ImplementationInstance); var executor = new TrackingExecutor();
        var selected = new ServiceCollection(); selected.AddSingleton(boundOptions); selected.AddSingleton(Validator()); selected.AddSingleton<IDurableFileMutationExecutor>(executor); ((IServiceCollection)selected).Add(descriptor);
        using var provider = selected.BuildServiceProvider(); using var scope = provider.CreateScope(); var sut = scope.ServiceProvider.GetRequiredService<IPatchApplier>();
        await Rejected(() => sut.ApplyPatchSetAsync(Request([Patch(Change("A.cs", null, "after"))]), new TestLease(), CancellationToken.None)); Assert.Empty(executor.Requests); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Fact]
    public async Task PreCanceledCall_DoesNotObserveOrDispatch()
    {
        using var canceled = new CancellationTokenSource(); canceled.Cancel(); var executor = new TrackingExecutor();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PatchApplier(Validator(), executor).ApplyPatchSetAsync(Request([Patch(Change("A.cs", null, "after"))]), new TestLease(), canceled.Token)); Assert.Empty(executor.Requests); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    public void Dispose()
    {
        if (!Directory.Exists(root)) return;
        output.WriteLine("SET459 " + JsonSerializer.Serialize(new { root, files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().Select(path => new { path, length = new FileInfo(path).Length, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }).ToArray() }));
        if (testCompleted) Directory.Delete(root, recursive: true);
    }
    private sealed class TestLease(Action? first = null) : IProjectLockLease
    {
        private int calls; public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); if (++calls == 1) first?.Invoke(); return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class TrackingExecutor : IDurableFileMutationExecutor
    {
        public List<DurableFileMutationRequest> Requests { get; } = [];
        public Task<DurableFileMutationResult> ExecuteAsync(DurableFileMutationRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Requests.Add(request);
            if (request.AfterContent is null) File.Delete(request.TargetPath); else File.WriteAllBytes(request.TargetPath, request.AfterContent);
            return Task.FromResult(new DurableFileMutationResult(null, DurableFileMutationIdentity.ComputeRelativePathSha256(request.RelativePath), null, null, false));
        }
    }
    private sealed class HugePatchList : IReadOnlyList<CodePatch>
    {
        public int Count => int.MaxValue;
        public CodePatch this[int index] => throw new InvalidOperationException("Unbounded patch-set indexer reached.");
        public IEnumerator<CodePatch> GetEnumerator() => throw new InvalidOperationException("Unbounded patch-set enumerator reached.");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
