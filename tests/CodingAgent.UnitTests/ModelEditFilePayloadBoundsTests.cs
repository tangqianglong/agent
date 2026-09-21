using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class ModelEditFilePayloadBoundsTests(ITestOutputHelper output) : IDisposable
{
    private const string PathA = "src/A.md";
    private const string PathB = "src/B.md";
    private const string LimitMessage = "Developer edit or patch exceeds the configured payload limit.";
    private readonly string root = Path.Combine(Path.GetTempPath(), "coding-agent-edit-448", Guid.NewGuid().ToString("N"));
    private bool testCompleted;
    public static IEnumerable<object[]> EncodingsAndOperations() => from codec in Enumerable.Range(0, 6) from delete in new[] { false, true } select new object[] { codec, delete };
    public static IEnumerable<object[]> Boundaries() => from codec in Enumerable.Range(0, 6) from delete in new[] { false, true } from below in new[] { false, true } select new object[] { codec, delete, below };
    public static IEnumerable<object[]> CacheFields() => from field in Enumerable.Range(0, 5) from mode in Enumerable.Range(0, 4) select new object[] { field, mode };

    [Theory, MemberData(nameof(EncodingsAndOperations))]
    public async Task OversizedSource_BlocksWholeBatchBeforeHashDisclosureOrMutation(int codec, bool delete)
    {
        var source = new string('x', 257);
        var f = await OpenAsync(source, "a", Codec(codec));
        f.Options.MaxFilePatchCharacters = 256;
        var last = Edit(PathA, source, delete ? null : "b"); last.ExpectedFileHash = new string('0', 64);
        await RejectedAsync(f, () => ApplyAsync(f, Edit(PathB, "a", "b"), last));
        testCompleted = true;
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task OversizedProposal_BlocksWholeBatchBeforeEncodingOrMutation(bool create, bool lines)
    {
        var f = await OpenAsync(create ? null : "a", "a");
        f.Options.MaxFilePatchCharacters = 256;
        var replacement = lines ? string.Concat(Enumerable.Repeat("x\n", 60)) : new string('b', 257);
        await RejectedAsync(f, () => ApplyAsync(f, Edit(PathB, "a", "b"), Edit(PathA, create ? null : "a", replacement)));
        testCompleted = true;
    }

    [Theory, MemberData(nameof(Boundaries))]
    public async Task ExactFilePayloadBoundary_PreservesBytesBomAndDiff(int codec, bool delete, bool below)
    {
        const string before = "before\n世界 🌍";
        var after = delete ? null : "after\n世界 🌍";
        var encoding = Codec(codec);
        var f = await OpenAsync(before, encoding: encoding);
        var diff = DeveloperToolExecutor.UnifiedDiff(PathA, before, after);
        var limit = before.Length + (after?.Length ?? 0) + diff.Length;
        f.Options.MaxFilePatchCharacters = limit - (below ? 1 : 0);
        if (below) { await RejectedAsync(f, () => ApplyAsync(f, Edit(PathA, before, after))); testCompleted = true; return; }
        await ApplyAsync(f, Edit(PathA, before, after));
        Assert.Equal(1, f.Mutations.Calls);
        Assert.Equal(Bytes(encoding, before), f.Mutations.Last!.BeforeContent);
        Assert.Equal(after is null ? null : Bytes(encoding, after), f.Mutations.Last.AfterContent);
        Assert.Equal(DurableFileContentComparison.ExactBytes, f.Mutations.Last.BeforeComparison);
        Assert.Equal(DurableFileContentComparison.ExactBytes, f.Mutations.Last.AfterComparison);
        Assert.Equal(DeveloperToolSessionContractProtocol.FileMutationHandlerVersion, f.Mutations.Last.HandlerVersion);
        var patch = await f.Executor.CreatePatchAsync(f.Session, "complete", CancellationToken.None);
        var change = Assert.Single(patch.Changes);
        Assert.Equal(diff, change.UnifiedDiff); Assert.Equal(before, change.OriginalContent); Assert.Equal(after, change.NewContent);
        Assert.Equal(limit, (change.OriginalContent?.Length ?? 0) + (change.NewContent?.Length ?? 0) + change.UnifiedDiff.Length);
        if (after is null) Assert.False(File.Exists(Target(f, PathA)));
        else Assert.Equal(Bytes(encoding, after), await File.ReadAllBytesAsync(Target(f, PathA)));
        await ReceiptAsync(f, "exact-boundary");
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task CreatePayloadBoundary_AcceptsExactAndRejectsOneLess(bool below)
    {
        var f = await OpenAsync(null);
        var diff = DeveloperToolExecutor.UnifiedDiff(PathA, null, "hello");
        f.Options.MaxFilePatchCharacters = 5 + diff.Length - (below ? 1 : 0);
        if (below) { await RejectedAsync(f, () => ApplyAsync(f, Edit(PathA, null, "hello"))); testCompleted = true; return; }
        await ApplyAsync(f, Edit(PathA, null, "hello"));
        Assert.Equal("hello", await File.ReadAllTextAsync(Target(f, PathA)));
        await ReceiptAsync(f, "create-boundary");
        testCompleted = true;
    }

    [Theory, MemberData(nameof(CacheFields))]
    public async Task CachedPayloadBounds_ApplyToEveryEgressAndUnrelatedMutation(int field, int mode)
    {
        var f = await OpenAsync("a", "a");
        f.Options.MaxFilePatchCharacters = 256; f.Options.MaxPatchCharacters = 300; f.Options.MaxPatchFiles = 1;
        f.Session.Changes[PathA] = new FilePatch
        {
            FilePath = PathA,
            OriginalContent = field == 0 ? new string('x', 257) : "a",
            NewContent = field == 1 ? new string('x', 257) : "b",
            UnifiedDiff = field == 2 ? new string('x', 257) : new string('x', 160)
        };
        if (field >= 3)
        {
            f.Options.MaxPatchFiles = field == 3 ? 1 : 2;
            f.Session.Changes[PathB] = new FilePatch { FilePath = PathB, OriginalContent = "a", NewContent = "b", UnifiedDiff = new string('x', 160) };
        }
        f.Session.LastDiff = "unvalidated stale cache";
        await RejectedAsync(f, async () =>
        {
            if (mode == 0) _ = await f.Executor.ExecuteAsync(f.Session, new GetDiffAction(), CancellationToken.None);
            else if (mode == 1) _ = await f.Executor.ExecuteAsync(f.Session, new FinishAction(), CancellationToken.None);
            else if (mode == 2) _ = await f.Executor.CreatePatchAsync(f.Session, "complete", CancellationToken.None);
            else await ApplyAsync(f, Edit(PathB, "a", "b"));
        });
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task ProjectedBatchLimits_RejectBeforeAnyMutation(bool count)
    {
        var f = await OpenAsync("a", "a");
        var size = 2 + DeveloperToolExecutor.UnifiedDiff(PathA, "a", "b").Length;
        f.Options.MaxFilePatchCharacters = size;
        f.Options.MaxPatchCharacters = size * 2 - (count ? 0 : 1);
        f.Options.MaxPatchFiles = count ? 1 : 2;
        await RejectedAsync(f, () => ApplyAsync(f, Edit(PathB, "a", "b"), Edit(PathA, "a", "b")));
        testCompleted = true;
    }

    [Fact]
    public async Task ProjectedBatch_ExactTotalAccepted()
    {
        var f = await OpenAsync("a", "a");
        var size = 2 + DeveloperToolExecutor.UnifiedDiff(PathA, "a", "b").Length;
        f.Options.MaxFilePatchCharacters = size; f.Options.MaxPatchCharacters = size * 2; f.Options.MaxPatchFiles = 2;
        await ApplyAsync(f, Edit(PathA, "a", "b"), Edit(PathB, "a", "b"));
        Assert.Equal(2, f.Mutations.Calls); Assert.Equal(2, f.Session.Changes.Count);
        await ReceiptAsync(f, "exact-total");
        testCompleted = true;
    }

    [Fact]
    public async Task RemovingCachedCreate_AllowsReplacementWithoutUnionCountRejection()
    {
        var f = await OpenAsync(null);
        f.Options.MaxPatchFiles = 1;
        await ApplyAsync(f, Edit(PathA, null, "a"));
        await ApplyAsync(f, Edit(PathA, "a", null), Edit(PathB, null, "b"));
        Assert.Equal(PathB, Assert.Single(f.Session.Changes).Key); Assert.Equal(3, f.Mutations.Calls);
        Assert.False(File.Exists(Target(f, PathA))); Assert.Equal("b", await File.ReadAllTextAsync(Target(f, PathB)));
        await ReceiptAsync(f, "remove-and-replace");
        testCompleted = true;
    }

    [Fact]
    public async Task RepeatedEdit_UsesCachedOriginalRatherThanCurrentSmallFileForLimit()
    {
        var original = new string('a', 80);
        var f = await OpenAsync(original);
        var size = original.Length + 1 + DeveloperToolExecutor.UnifiedDiff(PathA, original, "b").Length;
        f.Options.MaxFilePatchCharacters = size;
        await ApplyAsync(f, Edit(PathA, original, "b"));
        await RejectedAsync(f, () => ApplyAsync(f, Edit(PathA, "b", new string('c', 40))));
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task PostMutationOversize_IsRejectedWithoutPublishingUnboundedContent(bool rawByteOverflow)
    {
        var f = await OpenAsync("a"); f.Options.MaxFilePatchCharacters = 256;
        f.Mutations.After = request => File.WriteAllTextAsync(request.TargetPath, new string('x', rawByteOverflow ? 1100 : 257));
        var error = await Record.ExceptionAsync(() => ApplyAsync(f, Edit(PathA, "a", "b")));
        Assert.IsType<InvalidDataException>(error); Assert.Equal(LimitMessage, error.Message);
        Assert.Equal(1, f.Mutations.Calls); Assert.Empty(f.Session.Changes);
        Assert.Equal(rawByteOverflow ? 1100 : 257, (await File.ReadAllTextAsync(Target(f, PathA))).Length);
        // The real mutation already happened: do not mislabel this as rollback or a zero-write denial.
        await ReceiptAsync(f, "post-mutation-rejection");
        testCompleted = true;
    }

    [Fact]
    public async Task OrdinaryLaterConflict_StillCommitsEarlierEditAndRefreshesSnapshot()
    {
        var f = await OpenAsync("a", "a");
        var before = f.Session.ExpectedWorkspaceSnapshotSha256;
        var bad = Edit(PathA, "a", "c"); bad.ExpectedFileHash = new string('0', 64);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync(f, Edit(PathB, "a", "b"), bad));
        Assert.Equal(1, f.Mutations.Calls); Assert.Equal("b", await File.ReadAllTextAsync(Target(f, PathB)));
        Assert.NotEqual(before, f.Session.ExpectedWorkspaceSnapshotSha256);
        Assert.Equal(await new WorkspaceFingerprintProvider().ComputeAsync(f.Session.WorkingPath, CancellationToken.None), f.Session.ExpectedWorkspaceSnapshotSha256);
        await ReceiptAsync(f, "ordinary-partial-conflict");
        testCompleted = true;
    }

    private sealed record Fixture(DeveloperToolExecutor Executor, DeveloperToolSession Session, RecordingMutations Mutations, AgentOptions Options);
    private async Task<Fixture> OpenAsync(string? a, string? b = null, Encoding? encoding = null)
    {
        var source = Path.Combine(root, "source"); Directory.CreateDirectory(Path.Combine(source, "src"));
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(root, "sessions"), MaxIndexFileBytes = 4096 };
        if (a is not null) await File.WriteAllBytesAsync(Path.Combine(source, PathA), Bytes(encoding ?? Codec(0), a));
        if (b is not null) await File.WriteAllTextAsync(Path.Combine(source, PathB), b, Codec(0));
        var index = await new ProjectIndexer(options).BuildIndexAsync(source, CancellationToken.None);
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] });
        var mutations = new RecordingMutations();
        var executor = new DeveloperToolExecutor(validator, new NoCommands(), options, durableFileMutationExecutor: mutations);
        var step = new TaskStep { Id = "step-448", Title = "edit", Description = "owned bounded fixture", RequiredRole = "Developer", AllowedPaths = ["src/**"], TargetFiles = [PathA, PathB] };
        var context = new DeveloperContext(step, new TaskPlan { Goal = "bound file edits", Steps = [step] }, index, null, null);
        return new Fixture(executor, await executor.OpenAsync(context, CancellationToken.None), mutations, options);
    }
    private static string Target(Fixture f, string relative) => Path.Combine(f.Session.WorkingPath, relative);
    private static byte[] Bytes(Encoding e, string s) => [.. e.GetPreamble(), .. e.GetBytes(s)];
    private static Encoding Codec(int id) => id switch { 0 => new UTF8Encoding(false, true), 1 => new UTF8Encoding(true, true), 2 => new UnicodeEncoding(false, true, true), 3 => new UnicodeEncoding(true, true, true), 4 => new UTF32Encoding(false, true, true), _ => new UTF32Encoding(true, true, true) };
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static TextEdit Edit(string path, string? before, string? after) => new() { FilePath = path, Operation = before is null ? PatchOperation.Create : after is null ? PatchOperation.Delete : PatchOperation.Update, ExpectedFileHash = before is null ? null : Hash(before), OldText = before, Replacement = after, Reason = "owned fixture" };
    private static async Task ApplyAsync(Fixture f, params TextEdit[] edits) => _ = await f.Executor.ExecuteAsync(f.Session, new ApplyTextEditsAction { Edits = [.. edits] }, CancellationToken.None);
    private string Files() => JsonSerializer.Serialize(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).Select(p => new { path = p, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))) }));
    private static string State(Fixture f) => JsonSerializer.Serialize(new { f.Session.Changes, f.Session.LastDiff, f.Session.ExpectedWorkspaceSnapshotSha256, f.Session.ReadFiles });
    private async Task RejectedAsync(Fixture f, Func<Task> action)
    {
        var before = Files(); var state = State(f); var calls = f.Mutations.Calls;
        var error = await Record.ExceptionAsync(action);
        var after = Files(); var afterState = State(f);
        output.WriteLine("EDIT448 " + JsonSerializer.Serialize(new { root, before = JsonSerializer.Deserialize<JsonElement>(before), after = JsonSerializer.Deserialize<JsonElement>(after), stateBeforeSha256 = Hash(state), stateAfterSha256 = Hash(afterState), mutationCallsBefore = calls, mutationCallsAfter = f.Mutations.Calls, errorType = error?.GetType().FullName, errorMessage = error?.Message }));
        Assert.IsType<InvalidDataException>(error); Assert.Equal(LimitMessage, error.Message);
        Assert.Null(error.InnerException); Assert.Empty(error.Data);
        Assert.Equal(before, after); Assert.Equal(state, afterState); Assert.Equal(calls, f.Mutations.Calls);
    }
    private Task ReceiptAsync(Fixture f, string scenario)
    {
        output.WriteLine("EDIT448 " + JsonSerializer.Serialize(new { root, scenario, after = JsonSerializer.Deserialize<JsonElement>(Files()), stateAfterSha256 = Hash(State(f)), mutationCallsAfter = f.Mutations.Calls }));
        return Task.CompletedTask;
    }
    private sealed class RecordingMutations : IDurableFileMutationExecutor
    {
        private readonly DurableFileMutationExecutor inner = new(DisabledDurableOperationStore.Instance, new AgentExecutionLeaseAccessor());
        public int Calls { get; private set; }
        public DurableFileMutationRequest? Last { get; private set; }
        public Func<DurableFileMutationRequest, Task>? After { get; set; }
        public async Task<DurableFileMutationResult> ExecuteAsync(DurableFileMutationRequest request, CancellationToken token)
        {
            Calls++; Last = request; var result = await inner.ExecuteAsync(request, token);
            if (After is not null) await After(request);
            return result;
        }
    }
    private sealed class NoCommands : IDotnetTool
    {
        public Task<CommandResult> RestoreAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in owned fixture.");
        public Task<CommandResult> BuildAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in owned fixture.");
        public Task<CommandResult> TestAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in owned fixture.");
    }
    public void Dispose()
    {
        if (testCompleted && Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

}
