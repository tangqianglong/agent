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

[CollectionDefinition("Ordinary patch preparation", DisableParallelization = true)]
public sealed class OrdinaryPatchPreparationCollection { }

[Collection("Ordinary patch preparation")]
public sealed class OrdinaryPatchPreparationBudgetTests(ITestOutputHelper output) : IDisposable
{
    private const string OptionName = "MaxPatchPreparationBytes";
    private const string LimitMessage = "Patch application exceeds the configured preparation payload limit.";
    private readonly string root = CreateRoot();
    private bool testCompleted;
    private static string CreateRoot() { var path = Path.Combine(Path.GetTempPath(), "coding-agent-patch-budget-458", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private string PathFor(string name) => Path.Combine(root, name);
    private static Encoding Codec(int value) => value switch { 0 => new UTF8Encoding(false), 1 => new UTF8Encoding(true), 2 => new UnicodeEncoding(false, true), 3 => new UnicodeEncoding(true, true), 4 => new UTF32Encoding(false, true), _ => new UTF32Encoding(true, true) };
    private static byte[] Bytes(Encoding codec, string text) => [.. codec.GetPreamble(), .. codec.GetBytes(text)];
    private static long Metadata(FilePatch change) => 2L * ((change.FilePath?.Length ?? 0) + (long)(change.OriginalContentHash?.Length ?? 0) + (change.OriginalContent?.Length ?? 0) + (change.NewContent?.Length ?? 0) + (change.UnifiedDiff?.Length ?? 0) + (change.Reason?.Length ?? 0));
    private static long Payload(FilePatch change, byte[]? before) => Metadata(change) + (before?.LongLength ?? 0) + (change.Operation == PatchOperation.Delete || change.NewContent is null ? 0 : Encoding.UTF8.GetByteCount(change.NewContent));
    private static FilePatch Change(PatchOperation operation, string name, byte[]? before, string? after) => new() { Operation = operation, FilePath = name, OriginalContentHash = before is null ? null : TextContentHasher.Compute(before), NewContent = after };
    private static void Limit(AgentOptions options, long value) => typeof(AgentOptions).GetProperty(OptionName)?.SetValue(options, checked((int)value));
    private IProjectPathValidator Validator() => new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] });
    private PatchApplier Sut(AgentOptions options)
    {
        var constructor = typeof(PatchApplier).GetConstructor([typeof(IProjectPathValidator), typeof(IDurableFileMutationExecutor), typeof(AgentOptions)]);
        return constructor is null ? new PatchApplier(Validator()) : (PatchApplier)constructor.Invoke([Validator(), null, options]);
    }
    private Task<PatchRollbackToken> Apply(PatchApplier sut, params FilePatch[] changes) => sut.ApplyAsync(root, new CodePatch { Changes = [.. changes] }, ["**"], CancellationToken.None);
    private static async Task Rejected(Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(action);
        Assert.Equal(LimitMessage, error.Message);
    }
    public static IEnumerable<object[]> Boundaries() => from codec in Enumerable.Range(0, 6) from operation in Enumerable.Range(0, 3) from below in new[] { false, true } select new object[] { codec, operation, below };

    [Theory, MemberData(nameof(Boundaries))]
    public async Task ExactCumulativeBoundary_AccountsForSourceEncodingAndProposedUtf8(int codec, int operation, bool below)
    {
        var op = (PatchOperation)operation;
        // Enum values are referenced by name below, not assumed by the payload contract.
        op = operation switch { 0 => PatchOperation.Create, 1 => PatchOperation.Update, _ => PatchOperation.Delete };
        var before = op == PatchOperation.Create ? null : Bytes(Codec(codec), "before 世界 🌍\n");
        if (before is not null) File.WriteAllBytes(PathFor("A.cs"), before);
        var change = Change(op, "A.cs", before, op == PatchOperation.Delete ? null : "after 世界 🌍\n");
        var options = new AgentOptions(); Limit(options, Payload(change, before) - (below ? 1 : 0)); var sut = Sut(options);
        if (below)
        {
            await Rejected(async () => _ = await Apply(sut, change));
            Assert.Equal(before is not null, File.Exists(PathFor("A.cs")));
            if (before is not null) Assert.Equal(before, File.ReadAllBytes(PathFor("A.cs")));
        }
        else
        {
            var token = await Apply(sut, change);
            Assert.Equal(op != PatchOperation.Delete, File.Exists(PathFor("A.cs")));
            if (op != PatchOperation.Delete) Assert.Equal(Encoding.UTF8.GetBytes(change.NewContent!), File.ReadAllBytes(PathFor("A.cs")));
            await sut.RollbackAsync(token, CancellationToken.None);
            Assert.Equal(before is not null, File.Exists(PathFor("A.cs")));
            if (before is not null) Assert.Equal(before, File.ReadAllBytes(PathFor("A.cs")));
        }
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task MultipleFiles_ChargeAggregateAndCompensateCommittedPrefix(bool below)
    {
        var before = Encoding.UTF8.GetBytes("before"); File.WriteAllBytes(PathFor("A.cs"), before); File.WriteAllBytes(PathFor("B.cs"), before);
        var a = Change(PatchOperation.Update, "A.cs", before, "after"); var b = Change(PatchOperation.Update, "B.cs", before, "after");
        var options = new AgentOptions(); Limit(options, Payload(a, before) + Payload(b, before) - (below ? 1 : 0)); var sut = Sut(options);
        if (below) await Rejected(async () => _ = await Apply(sut, a, b));
        else { var token = await Apply(sut, a, b); await sut.RollbackAsync(token, CancellationToken.None); }
        Assert.Equal(before, File.ReadAllBytes(PathFor("A.cs"))); Assert.Equal(before, File.ReadAllBytes(PathFor("B.cs"))); Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task RepeatedNoOpPath_StillChargesEveryObservedAndEncodedByte(bool below)
    {
        var before = Encoding.UTF8.GetBytes("same 世界"); File.WriteAllBytes(PathFor("A.cs"), before);
        var a = Change(PatchOperation.Update, "A.cs", before, "same 世界"); var b = Change(PatchOperation.Update, "A.cs", before, "same 世界");
        var options = new AgentOptions(); Limit(options, Payload(a, before) + Payload(b, before) - (below ? 1 : 0)); var sut = Sut(options);
        if (below) await Rejected(async () => _ = await Apply(sut, a, b));
        else { var token = await Apply(sut, a, b); Assert.Single(token.Snapshots); await sut.RollbackAsync(token, CancellationToken.None); }
        Assert.Equal(before, File.ReadAllBytes(PathFor("A.cs")));
        testCompleted = true;
    }

    [Theory, InlineData("OriginalContent"), InlineData("UnifiedDiff"), InlineData("Reason")]
    public async Task InputChangeMetadata_CannotBypassLogicalLimit(string property)
    {
        var change = Change(PatchOperation.Create, "A.cs", null, "after"); typeof(FilePatch).GetProperty(property)!.SetValue(change, new string('m', 4096));
        var options = new AgentOptions(); Limit(options, 1024);
        await Rejected(async () => _ = await Apply(Sut(options), change)); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, InlineData(0), InlineData(-1), InlineData(64_000_001), InlineData(int.MaxValue)]
    public void InvalidConfiguredBudget_IsRejectedByProductionValidation(int value)
    {
        var property = typeof(AgentOptions).GetProperty(OptionName); Assert.NotNull(property); var options = new AgentOptions(); property.SetValue(options, value);
        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges); Assert.Contains(OptionName, error.Message, StringComparison.Ordinal);
        testCompleted = true;
    }

    [Theory, InlineData(1), InlineData(16_000_000), InlineData(64_000_000)]
    public void ValidConfiguredBudget_HasDocumentedDefaultAndRange(int value)
    {
        var property = typeof(AgentOptions).GetProperty(OptionName); Assert.NotNull(property); var options = new AgentOptions(); Assert.Equal(16_000_000, property.GetValue(options)); property.SetValue(options, value); options.ValidateProductionRanges();
        testCompleted = true;
    }

    [Theory, InlineData(0), InlineData(-1), InlineData(64_000_001), InlineData(int.MaxValue)]
    public async Task DirectInvalidBudget_DoesNotDisableAdmission(int value)
    {
        var options = new AgentOptions(); Limit(options, value); await Rejected(async () => _ = await Apply(Sut(options), Change(PatchOperation.Create, "A.cs", null, "after"))); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Fact]
    public async Task DefaultDirectConstructor_HasFiniteBudget()
    {
        var sut = new PatchApplier(Validator());
        await Rejected(async () => _ = await Apply(sut, Change(PatchOperation.Create, "A.cs", null, new string('a', 8_000_001)))); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, InlineData(0), InlineData(-1), InlineData(100_001)]
    public async Task InvalidFileCountLimit_FailsClosed(int value)
    {
        var options = new AgentOptions { MaxPatchFiles = value }; await Rejected(async () => _ = await Apply(Sut(options), Change(PatchOperation.Create, "A.cs", null, "after"))); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Fact]
    public async Task ActualWriter_EnforcesOperationCountBeforeAnyMutation()
    {
        var options = new AgentOptions { MaxPatchFiles = 1 };
        await Rejected(async () => _ = await Apply(Sut(options), Change(PatchOperation.Create, "A.cs", null, "a"), Change(PatchOperation.Create, "B.cs", null, "b"))); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task InputChanges_AreFrozenBeforeFirstLeaseAwait(bool replaceList)
    {
        var options = new AgentOptions(); var change = Change(PatchOperation.Create, "A.cs", null, "after"); var patch = new CodePatch { Changes = [change] }; var sut = Sut(options);
        await using var lease = new CallbackLease(call => { if (call != 1) return; if (replaceList) patch.Changes.Add(Change(PatchOperation.Create, "B.cs", null, "other")); else { change.FilePath = "B.cs"; change.NewContent = "other"; } });
        var token = await sut.ApplyAsync(root, patch, ["**"], lease, CancellationToken.None);
        Assert.Equal("after", File.ReadAllText(PathFor("A.cs"))); Assert.False(File.Exists(PathFor("B.cs"))); Assert.Single(token.Snapshots);
        testCompleted = true;
    }

    [Fact]
    public async Task CapturedBudget_IsNotChangedByOptionMutationAfterAwait()
    {
        var change = Change(PatchOperation.Create, "A.cs", null, "after"); var options = new AgentOptions(); Limit(options, Payload(change, null)); var sut = Sut(options);
        await using var lease = new CallbackLease(call => { if (call == 1) Limit(options, 1); });
        var token = await sut.ApplyAsync(root, new CodePatch { Changes = [change] }, ["**"], lease, CancellationToken.None);
        Assert.Equal("after", File.ReadAllText(PathFor("A.cs"))); Assert.Single(token.Snapshots);
        testCompleted = true;
    }

    [Theory, InlineData(PatchOperation.Update), InlineData(PatchOperation.Delete)]
    public async Task OversizedBeforeState_IsRejectedWithoutFullReadOrMutation(PatchOperation operation)
    {
        var options = new AgentOptions(); Limit(options, 1024); var sut = Sut(options);
        // Warm the actual ordinary path and compensation before measuring cumulative managed allocation.
        var warm = await Apply(sut, Change(PatchOperation.Create, "Warm.cs", null, "warm")); await sut.RollbackAsync(warm, CancellationToken.None);
        var before = new byte[2 * 1024 * 1024]; File.WriteAllBytes(PathFor("A.cs"), before); var change = Change(operation, "A.cs", before, operation == PatchOperation.Delete ? null : "after");
        var allocatedBefore = GC.GetTotalAllocatedBytes(true); Exception? error = null;
        try { _ = await Apply(sut, change); } catch (Exception exception) { error = exception; }
        var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
        output.WriteLine("BUDGET458-ALLOCATION " + JsonSerializer.Serialize(new { operation = operation.ToString(), allocated, ceiling = 1_048_576, sourceLength = before.Length }));
        Assert.IsType<InvalidOperationException>(error); Assert.Equal(LimitMessage, error!.Message); Assert.InRange(allocated, 0, 1_048_576);
        Assert.Equal(before, File.ReadAllBytes(PathFor("A.cs"))); Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        testCompleted = true;
    }

    [Fact]
    public async Task RejectedCreate_DoesNotReadExistingOversizedFile()
    {
        var options = new AgentOptions(); Limit(options, 1024); var sut = Sut(options); var before = new byte[2 * 1024 * 1024]; File.WriteAllBytes(PathFor("A.cs"), before);
        var allocatedBefore = GC.GetTotalAllocatedBytes(true);
        await Assert.ThrowsAsync<IOException>(async () => _ = await Apply(sut, Change(PatchOperation.Create, "A.cs", null, "after")));
        var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
        output.WriteLine("BUDGET458-ALLOCATION " + JsonSerializer.Serialize(new { operation = "rejected-create", allocated, ceiling = 1_048_576, sourceLength = before.Length }));
        Assert.InRange(allocated, 0, 1_048_576); Assert.Equal(before, File.ReadAllBytes(PathFor("A.cs")));
        testCompleted = true;
    }

    [Fact]
    public async Task ProductionRegistrationDescriptor_UsesBoundBudgetInOrdinaryWriter()
    {
        var config = new ConfigurationBuilder().AddValidAgentSecurityDefaults().AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:" + OptionName] = "1" }).Build();
        var registered = new ServiceCollection(); registered.AddCodingAgent(config, runsWorker: false);
        var descriptor = Assert.Single(registered, d => d.ServiceType == typeof(IPatchApplier));
        var boundOptions = Assert.IsType<AgentOptions>(Assert.Single(registered, d => d.ServiceType == typeof(AgentOptions)).ImplementationInstance);
        var selected = new ServiceCollection(); selected.AddSingleton(boundOptions); selected.AddSingleton(Validator()); selected.AddSingleton<IDurableFileMutationExecutor>(new NoDispatch()); ((IServiceCollection)selected).Add(descriptor);
        using var provider = selected.BuildServiceProvider(); var sut = provider.GetRequiredService<IPatchApplier>();
        await Rejected(async () => _ = await sut.ApplyAsync(root, new CodePatch { Changes = [Change(PatchOperation.Create, "A.cs", null, "after")] }, ["**"], CancellationToken.None)); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    [Fact]
    public async Task PreCanceledCall_PreservesFiles()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sut(new AgentOptions()).ApplyAsync(root, new CodePatch { Changes = [Change(PatchOperation.Create, "A.cs", null, "after")] }, ["**"], cancellation.Token)); Assert.Empty(Directory.GetFiles(root));
        testCompleted = true;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                output.WriteLine("BUDGET458 " + JsonSerializer.Serialize(new { root, files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().Select(path => new { path, length = new FileInfo(path).Length, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }).ToArray() }));
            }
        }
        finally
        {
            if (testCompleted && Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
    private sealed class CallbackLease(Action<int> callback) : IProjectLockLease
    {
        private int calls; public CancellationToken LeaseLostToken => CancellationToken.None;
        public ValueTask EnsureActiveAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); callback(++calls); return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class NoDispatch : IDurableFileMutationExecutor
    {
        public Task<DurableFileMutationResult> ExecuteAsync(DurableFileMutationRequest request, CancellationToken token) => throw new InvalidOperationException("Ordinary ApplyAsync must not dispatch a durable patch-set operation.");
    }
}
