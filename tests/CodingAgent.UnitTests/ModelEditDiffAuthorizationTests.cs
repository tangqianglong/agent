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

public sealed class ModelEditDiffAuthorizationTests(ITestOutputHelper output) : IDisposable
{
    private const string Relative = "src/Value.md";
    private const string First = "src/First.md";
    private const string Canary = "owned-fake-value-447-not-a-real-credential";
    private const string Denial = "File content is sensitive and cannot be sent to the model.";
    private readonly string root = Path.Combine(Path.GetTempPath(), "coding-agent-edit-447", Guid.NewGuid().ToString("N"));
    private bool testCompleted;
    private static readonly string[] Markers = ["api_key", "apikey", "api-key", "password", "clientsecret", "client_secret", "privatekey", "access_token", "refresh_token", "-----BEGIN PRIVATE KEY-----", "-----BEGIN ENCRYPTED PRIVATE KEY-----", "-----BEGIN RSA PRIVATE KEY-----", "-----BEGIN DSA PRIVATE KEY-----", "-----BEGIN EC PRIVATE KEY-----", "-----BEGIN OPENSSH PRIVATE KEY-----", "-----BEGIN PGP PRIVATE KEY BLOCK-----"];
    private static string Sensitive(int marker) => "before\n" + Canary + "\n" + string.Join("\n", Enumerable.Repeat(new string('x', 80), 10)) + "\n" + Markers[marker].ToUpperInvariant() + "=synthetic";
    public static IEnumerable<object[]> Originals() => from marker in Enumerable.Range(0, Markers.Length) from delete in new[] { false, true } from wrongHash in new[] { false, true } select new object[] { marker, delete, wrongHash };
    public static IEnumerable<object[]> Proposals() => from marker in Enumerable.Range(0, Markers.Length) from create in new[] { false, true } select new object[] { marker, create };
    public static IEnumerable<object[]> Paths() => from path in new[] { "src/.env", "src/.aws/credentials", "src/private.pem", "src/nuget.config", "src/.git/token.md", "src/client-credentials.json" } from mode in Enumerable.Range(0, 3) select new object[] { path, mode };
    public static IEnumerable<object[]> Cached() => from field in Enumerable.Range(0, 5) from mode in Enumerable.Range(0, 3) select new object[] { field, mode };

    [Theory, MemberData(nameof(Originals))]
    public async Task EditAndDelete_CannotReadSensitiveSnapshotThroughDiffOrHashError(int marker, bool delete, bool wrongHash)
    {
        var text = Sensitive(marker);
        var f = await OpenAsync(text, indexMode: marker % 2);
        var edit = Edit(Relative, text, delete ? PatchOperation.Delete : PatchOperation.Update);
        if (wrongHash) edit.ExpectedFileHash = new string('0', 64);
        var r = await CaptureAsync(f, () => ExecuteAsync(f, edit));
        Denied(r, f);
        Assert.Equal(Denial, r.Error!.Message);
        testCompleted = true;
    }

    [Theory, MemberData(nameof(Proposals))]
    public async Task ProspectiveSensitiveContent_IsRejectedBeforeMutation(int marker, bool create)
    {
        var f = await OpenAsync(create ? null : "before");
        var edit = Edit(Relative, "before", create ? PatchOperation.Create : PatchOperation.Update);
        edit.Replacement = Sensitive(marker);
        var r = await CaptureAsync(f, () => ExecuteAsync(f, edit));
        Denied(r, f);
        Assert.Equal(Denial, r.Error!.Message);
        testCompleted = true;
    }

    [Theory, MemberData(nameof(Paths))]
    public async Task WriteAllowlist_CannotOverrideSensitiveOrIgnoredPathDeny(string relative, int mode)
    {
        var f = await OpenAsync(mode == 0 ? null : "before\n" + Canary, relative: relative);
        var edit = Edit(relative, "before\n" + Canary, (PatchOperation)mode);
        var r = await CaptureAsync(f, () => ExecuteAsync(f, edit));
        Denied(r, f);
        testCompleted = true;
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task IndexedSensitiveDeny_SurvivesBenignCurrentSnapshot(bool create, bool delete)
    {
        var f = await OpenAsync(create ? null : "before", indexMode: 2);
        var r = await CaptureAsync(f, () => ExecuteAsync(f, Edit(Relative, "before", create ? PatchOperation.Create : delete ? PatchOperation.Delete : PatchOperation.Update)));
        Denied(r, f);
        testCompleted = true;
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task WholeBatch_PreflightsLateSensitiveSnapshotOrProposalBeforeAnySideEffect(bool proposal, bool sensitiveFirst)
    {
        var f = await OpenAsync(proposal ? "before" : Sensitive(0), first: "before");
        var safe = Edit(First, "before", PatchOperation.Update);
        var denied = Edit(Relative, proposal ? "before" : Sensitive(0), PatchOperation.Update);
        if (proposal) denied.Replacement = Sensitive(1);
        var edits = sensitiveFirst ? new[] { denied, safe } : new[] { safe, denied };
        var r = await CaptureAsync(f, () => ExecuteAsync(f, edits));
        Denied(r, f);
        testCompleted = true;
    }

    public static IEnumerable<object[]> DeferredDenials() => from mode in Enumerable.Range(0, 7) from denial in Enumerable.Range(0, 3) select new object[] { mode, denial };

    [Theory, MemberData(nameof(DeferredDenials))]
    public async Task OrdinaryValidationFailure_CannotMaskLaterAuthorizationOrUnicodeDenial(int mode, int denial)
    {
        var f = await OpenAsync(
            denial == 0 ? Sensitive(0) : "before",
            first: mode == 2 ? null : "before",
            rawContent: denial == 2 ? [0xff] : null);
        var last = Edit(Relative, denial == 0 ? Sensitive(0) : "before", PatchOperation.Update);
        if (denial == 1) last.Replacement = Sensitive(1);
        var r = await CaptureAsync(f, () => ExecuteAsync(f, [.. InvalidEdits(First, mode), last]));
        if (denial == 2) { Assert.IsType<InvalidDataException>(r.Error); Unchanged(r, f); }
        else Denied(r, f);
        testCompleted = true;
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6)]
    public async Task OrdinaryLateValidationFailure_PreservesPriorMutationAndRefreshesSnapshot(int mode)
    {
        var f = await OpenAsync("before", first: mode == 2 ? null : "before");
        var snapshot = f.Session.ExpectedWorkspaceSnapshotSha256;
        var r = await CaptureAsync(f, () => ExecuteAsync(f, [Edit(Relative, "before", PatchOperation.Update), .. InvalidEdits(First, mode)]));
        Assert.NotNull(r.Error); Assert.Null(r.Value);
        if (mode == 1) Assert.IsType<IOException>(r.Error);
        else if (mode == 2) Assert.IsType<FileNotFoundException>(r.Error);
        else Assert.IsType<InvalidOperationException>(r.Error);
        Assert.Equal(1, f.Mutations.Calls);
        Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine(f.Session.WorkingPath, Relative)));
        Assert.NotEqual(snapshot, f.Session.ExpectedWorkspaceSnapshotSha256);
        Assert.Equal(await new WorkspaceFingerprintProvider().ComputeAsync(f.Session.WorkingPath, CancellationToken.None), f.Session.ExpectedWorkspaceSnapshotSha256);
        var change = Assert.Single(f.Session.Changes).Value;
        Assert.Equal(Relative, change.FilePath); Assert.Equal("before", change.OriginalContent); Assert.Equal("after", change.NewContent);
        var diff = await f.Executor.ExecuteAsync(f.Session, new GetDiffAction(), CancellationToken.None);
        Assert.Equal(change.UnifiedDiff, diff.Content);
        testCompleted = true;
    }

    private static TextEdit[] InvalidEdits(string path, int mode)
    {
        var edit = Edit(path, "before", mode == 1 ? PatchOperation.Create : PatchOperation.Update);
        if (mode == 0) edit.ExpectedFileHash = new string('0', 64);
        if (mode == 3) edit.OldText = "not in the original";
        if (mode == 4) return [edit, Edit(path, "before", PatchOperation.Delete)];
        if (mode == 5) return [edit, Edit(path, "before", PatchOperation.Update)];
        if (mode == 6) edit.Replacement = null;
        return [edit];
    }

    [Theory, MemberData(nameof(Cached))]
    public async Task CachedPatch_EgressRechecksSourceContentDiffAndResourceDenies(int field, int mode)
    {
        var f = await OpenAsync("before", indexMode: field == 4 ? 2 : 0);
        var relative = field == 3 ? "src/private.pem" : Relative;
        var change = new FilePatch
        {
            FilePath = relative,
            Operation = PatchOperation.Update,
            OriginalContent = field == 0 ? Sensitive(0) : "before",
            NewContent = field == 1 ? Sensitive(1) : "after",
            UnifiedDiff = field == 2 ? Sensitive(2) : "-before\n+after",
            OriginalContentHash = Hash("before"),
            Reason = "synthetic fixture"
        };
        // Exercise real public egress with a pre-existing cache; this is not a durable replay proof.
        f.Session.Changes.Add(relative, change);
        f.Session.LastDiff = change.UnifiedDiff;
        var r = await CaptureAsync(f, async () => mode == 2
            ? JsonSerializer.Serialize(await f.Executor.CreatePatchAsync(f.Session, "complete", CancellationToken.None))
            : JsonSerializer.Serialize(await f.Executor.ExecuteAsync(f.Session, mode == 0 ? new GetDiffAction() : new FinishAction(), CancellationToken.None)));
        Denied(r, f);
        testCompleted = true;
    }

    [Fact]
    public async Task ExistingSensitivePatch_BlocksUnrelatedBatchBeforeMutation()
    {
        var f = await OpenAsync("before", first: "before");
        f.Session.Changes.Add(Relative, new FilePatch { FilePath = Relative, OriginalContent = Sensitive(0), NewContent = "after", UnifiedDiff = "-before\n+after" });
        var r = await CaptureAsync(f, () => ExecuteAsync(f, Edit(First, "before", PatchOperation.Update)));
        Denied(r, f);
        testCompleted = true;
    }

    [Theory, InlineData(0, false), InlineData(0, true), InlineData(1, false), InlineData(1, true), InlineData(2, false), InlineData(2, true), InlineData(3, false), InlineData(3, true), InlineData(4, false), InlineData(4, true), InlineData(5, false), InlineData(5, true)]
    public async Task BenignUnicodeUpdateAndDelete_PreserveExactMutationAndPatchContract(int codec, bool delete)
    {
        var encoding = Codec(codec);
        var f = await OpenAsync("before\n世界 🌍", encoding: encoding);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(f.Session.WorkingPath, Relative));
        var r = await CaptureAsync(f, () => ExecuteAsync(f, Edit(Relative, "before\n世界 🌍", delete ? PatchOperation.Delete : PatchOperation.Update)));
        Assert.Null(r.Error); Assert.NotNull(r.Value); Assert.Equal(1, f.Mutations.Calls);
        Assert.Equal(bytes, f.Mutations.Last!.BeforeContent);
        Assert.Equal(DurableFileContentComparison.ExactBytes, f.Mutations.Last.BeforeComparison);
        Assert.Equal(DurableFileContentComparison.ExactBytes, f.Mutations.Last.AfterComparison);
        Assert.Equal(DeveloperToolSessionContractProtocol.FileMutationHandlerVersion, f.Mutations.Last.HandlerVersion);
        var target = Path.Combine(f.Session.WorkingPath, Relative);
        if (delete) Assert.False(File.Exists(target));
        else Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes("after\n世界 🌍")).ToArray(), await File.ReadAllBytesAsync(target));
        var diff = await f.Executor.ExecuteAsync(f.Session, new GetDiffAction(), CancellationToken.None);
        var finish = await f.Executor.ExecuteAsync(f.Session, new FinishAction(), CancellationToken.None);
        var patch = await f.Executor.CreatePatchAsync(f.Session, "complete", CancellationToken.None);
        Assert.Equal(diff.Content, finish.Content);
        var file = Assert.Single(patch.Changes);
        Assert.Equal("before\n世界 🌍", file.OriginalContent);
        Assert.Equal(delete ? null : "after\n世界 🌍", file.NewContent);
        Assert.Equal(Hash("before\n世界 🌍"), file.OriginalContentHash);
        Assert.Equal(diff.Content, file.UnifiedDiff);
        Assert.Equal(delete ? PatchOperation.Delete : PatchOperation.Update, file.Operation);
        testCompleted = true;
    }

    [Fact]
    public async Task BenignCreateAndRepeatedEdit_RetainOriginalBaselineAndExactDiff()
    {
        var f = await OpenAsync(null);
        var first = await CaptureAsync(f, () => ExecuteAsync(f, Edit(Relative, "before", PatchOperation.Create)));
        Assert.Null(first.Error);
        var second = await CaptureAsync(f, () => ExecuteAsync(f, Edit(Relative, "after", PatchOperation.Update, old: "after", replacement: "final")));
        Assert.Null(second.Error); Assert.Equal(2, f.Mutations.Calls);
        var patch = await f.Executor.CreatePatchAsync(f.Session, "complete", CancellationToken.None);
        var file = Assert.Single(patch.Changes);
        Assert.Equal(PatchOperation.Create, file.Operation); Assert.Null(file.OriginalContent); Assert.Null(file.OriginalContentHash); Assert.Equal("final", file.NewContent);
        var finish = await f.Executor.ExecuteAsync(f.Session, new FinishAction(), CancellationToken.None);
        Assert.Equal(file.UnifiedDiff, finish.Content);
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task MalformedUnicode_RemainsFailClosed(bool replacement)
    {
        var f = await OpenAsync("before", rawContent: replacement ? null : [0xff]);
        var edit = Edit(Relative, "before", PatchOperation.Update);
        if (replacement) edit.Replacement = "\ud800";
        var r = await CaptureAsync(f, () => ExecuteAsync(f, edit));
        Assert.IsType<InvalidDataException>(r.Error); Assert.Equal("Text content is not valid Unicode for its encoding.", r.Error.Message);
        Unchanged(r, f);
        testCompleted = true;
    }

    [Fact]
    public async Task PreCancelledEdit_DoesNotDispatchOrChangeAnyState()
    {
        var f = await OpenAsync("before");
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var r = await CaptureAsync(f, async () => JsonSerializer.Serialize(await f.Executor.ExecuteAsync(f.Session, new ApplyTextEditsAction { Edits = [Edit(Relative, "before", PatchOperation.Update)] }, cts.Token)));
        Assert.IsAssignableFrom<OperationCanceledException>(r.Error); Unchanged(r, f);
        testCompleted = true;
    }

    private sealed record Fixture(string Source, DeveloperToolExecutor Executor, DeveloperToolSession Session, RecordingMutations Mutations);
    private async Task<Fixture> OpenAsync(
        string? content,
        int indexMode = 0,
        string relative = Relative,
        string? first = null,
        Encoding? encoding = null,
        byte[]? rawContent = null)
    {
        var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(root, "sessions"), MaxDeveloperObservationCharacters = 128, MaxIndexFileBytes = 4096 };
        if (indexMode != 0) await WriteAsync(source, relative, indexMode == 2 ? Sensitive(0) : "before", Encoding.UTF8);
        var index = await new ProjectIndexer(options).BuildIndexAsync(source, CancellationToken.None);
        if (rawContent is not null) await WriteBytesAsync(source, relative, rawContent);
        else if (content is not null) await WriteAsync(source, relative, content, encoding ?? new UTF8Encoding(false));
        else if (indexMode != 0)
        {
            // Retain the owned index seed outside source rather than deleting it.
            File.Move(Path.Combine(source, relative), Path.Combine(root, "retained-index-seed"));
        }
        if (first is not null) await WriteAsync(source, First, first, new UTF8Encoding(false));
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] });
        var mutations = new RecordingMutations();
        var executor = new DeveloperToolExecutor(validator, new NoCommands(), options, durableFileMutationExecutor: mutations);
        var step = new TaskStep { Id = "step-447", Title = "edit", Description = "owned synthetic test", RequiredRole = "Developer", AllowedPaths = ["src/**"], TargetFiles = [relative, First] };
        var context = new DeveloperContext(step, new TaskPlan { Goal = "edit safely", Steps = [step] }, index, null, null);
        return new Fixture(source, executor, await executor.OpenAsync(context, CancellationToken.None), mutations);
    }

    private static async Task WriteAsync(string folder, string relative, string content, Encoding encoding) =>
        await WriteBytesAsync(folder, relative, [.. encoding.GetPreamble(), .. encoding.GetBytes(content)]);

    private static async Task WriteBytesAsync(string folder, string relative, byte[] content)
    {
        var path = Path.Combine(folder, relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content);
    }
    private static Encoding Codec(int id) => id switch { 0 => new UTF8Encoding(false, true), 1 => new UTF8Encoding(true, true), 2 => new UnicodeEncoding(false, true, true), 3 => new UnicodeEncoding(true, true, true), 4 => new UTF32Encoding(false, true, true), _ => new UTF32Encoding(true, true, true) };
    private static TextEdit Edit(string path, string text, PatchOperation operation, string old = "before", string replacement = "after") => new() { FilePath = path, Operation = operation, ExpectedFileHash = Hash(text), OldText = old, Replacement = replacement, Reason = "owned fixture" };
    private static async Task<string> ExecuteAsync(Fixture f, params TextEdit[] edits) => JsonSerializer.Serialize(await f.Executor.ExecuteAsync(f.Session, new ApplyTextEditsAction { Edits = [.. edits] }, CancellationToken.None));
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string State(Fixture f) => JsonSerializer.Serialize(new { f.Session.LastDiff, f.Session.Changes, f.Session.ExpectedWorkspaceSnapshotSha256 });
    private sealed record Result(string? Value, Exception? Error, string Before, string After, string StateBefore, string StateAfter);
    private async Task<Result> CaptureAsync(Fixture f, Func<Task<string>> action)
    {
        var paths = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Concat(new[] { Path.Combine(f.Session.WorkingPath, Relative), Path.Combine(f.Session.WorkingPath, First), Path.Combine(f.Session.WorkingPath, f.Session.Context.WorkItem.TargetFiles[0]) }).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        string Snapshot() => JsonSerializer.Serialize(paths.Select(path => new { path, exists = File.Exists(path), sha256 = File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null }));
        var before = Snapshot(); var stateBefore = State(f);
        string? value = null; Exception? error = null;
        try { value = await action(); } catch (Exception exception) { error = exception; }
        var after = Snapshot(); var stateAfter = State(f);
        output.WriteLine("EDIT447 " + JsonSerializer.Serialize(new { root, before = JsonSerializer.Deserialize<JsonElement>(before), after = JsonSerializer.Deserialize<JsonElement>(after), stateBeforeSha256 = Hash(stateBefore), stateAfterSha256 = Hash(stateAfter), mutationCalls = f.Mutations.Calls, returned = value is not null, canaryReturned = value?.Contains(Canary, StringComparison.Ordinal) == true, errorType = error?.GetType().FullName, errorMessage = error?.Message, errorContainsCanary = error?.ToString().Contains(Canary, StringComparison.Ordinal) == true }));
        return new Result(value, error, before, after, stateBefore, stateAfter);
    }
    private static void Unchanged(Result r, Fixture f) { Assert.Null(r.Value); Assert.Equal(r.Before, r.After); Assert.Equal(r.StateBefore, r.StateAfter); Assert.Equal(0, f.Mutations.Calls); }
    private static void Denied(Result r, Fixture f)
    {
        var error = Assert.IsType<UnauthorizedAccessException>(r.Error); Assert.Null(error.InnerException); Assert.Empty(error.Data); Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal); Unchanged(r, f);
    }
    private sealed class RecordingMutations : IDurableFileMutationExecutor
    {
        private readonly DurableFileMutationExecutor inner = new(DisabledDurableOperationStore.Instance, new AgentExecutionLeaseAccessor());
        public int Calls { get; private set; }
        public DurableFileMutationRequest? Last { get; private set; }
        public Task<DurableFileMutationResult> ExecuteAsync(DurableFileMutationRequest request, CancellationToken token) { Calls++; Last = request; return inner.ExecuteAsync(request, token); }
    }
    private sealed class NoCommands : IDotnetTool
    {
        public Task<CommandResult> RestoreAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
        public Task<CommandResult> BuildAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
        public Task<CommandResult> TestAsync(string path, CancellationToken token) => throw new InvalidOperationException("No commands in this fixture.");
    }
    public void Dispose()
    {
        if (testCompleted && Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

}
