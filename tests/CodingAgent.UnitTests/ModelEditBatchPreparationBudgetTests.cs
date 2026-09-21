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

public sealed class ModelEditBatchPreparationBudgetTests(ITestOutputHelper output) : IDisposable
{
    private const string OptionName = "MaxDeveloperEditPreparationBytes";
    private const string PathA = "src/F00.md";
    private const string LimitMessage = "Developer edit batch exceeds the configured preparation payload limit.";
    private readonly string root = Path.Combine(Path.GetTempPath(), "coding-agent-edit-449", Guid.NewGuid().ToString("N"));
    private bool testCompleted;
    private static string FilePath(int n) => $"src/F{n:00}.md";
    private static void Limit(Fixture f, long bytes) => typeof(AgentOptions).GetProperty(OptionName)?.SetValue(f.Options, checked((int)bytes));
    private static long Metadata(ApplyTextEditsAction action) => 2L * ((action.Reason?.Length ?? 0) + action.Edits.Sum(e =>
        (long)(e.FilePath?.Length ?? 0) + (e.ExpectedFileHash?.Length ?? 0) + (e.OldText?.Length ?? 0) +
        (e.Replacement?.Length ?? 0) + (e.Reason?.Length ?? 0)));
    private static long Payload(Encoding encoding, string? before, string? after) =>
        (before is null ? 0 : Bytes(encoding, before).Length + 2L * before.Length + 128) +
        (after is null ? 0 : Bytes(before is null ? Codec(0) : encoding, after).Length);
    private static Task<DeveloperObservation> Execute(Fixture f, ApplyTextEditsAction action) => f.Executor.ExecuteAsync(f.Session, action, CancellationToken.None);
    public static IEnumerable<object[]> Boundaries() => from codec in Enumerable.Range(0, 6) from operation in Enumerable.Range(0, 3) from below in new[] { false, true } select new object[] { codec, operation, below };

    [Theory, MemberData(nameof(Boundaries))]
    public async Task ExactLogicalPayloadBoundary_PreservesBytesAndBom(int codec, int operation, bool below)
    {
        string? before = operation == 0 ? null : "a 世界 🌍\n";
        string? after = operation == 2 ? null : "b 世界 🌍\n";
        var encoding = Codec(codec); var f = await OpenAsync(before, encoding: encoding);
        var action = new ApplyTextEditsAction { Reason = "budget", Edits = [Edit(PathA, before, after)] };
        Limit(f, Metadata(action) + Payload(encoding, before, after) - (below ? 1 : 0));
        if (below) { await RejectedAsync(f, async () => _ = await Execute(f, action)); testCompleted = true; return; }
        await Execute(f, action);
        Assert.Equal(1, f.Mutations.Calls);
        Assert.Equal(before is null ? null : Bytes(encoding, before), f.Mutations.Last!.BeforeContent);
        Assert.Equal(after is null ? null : Bytes(before is null ? Codec(0) : encoding, after), f.Mutations.Last.AfterContent);
        Assert.Equal(DurableFileContentComparison.ExactBytes, f.Mutations.Last.BeforeComparison);
        Assert.Equal(DeveloperToolSessionContractProtocol.FileMutationHandlerVersion, f.Mutations.Last.HandlerVersion);
        await ReceiptAsync(f, "exact-logical-payload");
        testCompleted = true;
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5)]
    public async Task AggregateNoOpFiles_ConsumeBudgetEvenWithEmptyFinalPatch(int codec)
    {
        const string text = "nothing changes 世界 🌍";
        var e = Codec(codec); var f = await OpenAsync(text, count: 3, encoding: e);
        f.Options.MaxPatchFiles = 1;
        var action = new ApplyTextEditsAction { Edits = Enumerable.Range(0, 3).Select(i => Edit(FilePath(i), text, text)).ToList() };
        Limit(f, Metadata(action) + 3 * Payload(e, text, text) - 1);
        await RejectedAsync(f, async () => _ = await Execute(f, action));
        testCompleted = true;
    }

    [Theory, InlineData(0, false), InlineData(0, true), InlineData(1, false), InlineData(1, true)]
    public async Task DeferredConflicts_StillChargeSourcesAndPreserveOrderBelowBudget(int conflictIndex, bool below)
    {
        const string text = "original"; var f = await OpenAsync(text, count: 3);
        var action = new ApplyTextEditsAction { Edits = Enumerable.Range(0, 3).Select(i => Edit(FilePath(i), text, "updated")).ToList() };
        action.Edits[conflictIndex].ExpectedFileHash = new string('0', 64);
        var budget = Metadata(action) + 3 * Payload(Codec(0), text, null) + 2 * Bytes(Codec(0), "updated").Length;
        Limit(f, budget - (below ? 1 : 0));
        if (below) { await RejectedAsync(f, async () => _ = await Execute(f, action)); testCompleted = true; return; }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => _ = await Execute(f, action));
        Assert.Contains("Expected=", error.Message, StringComparison.Ordinal);
        Assert.Equal(conflictIndex, f.Mutations.Calls);
        Assert.Equal(await new WorkspaceFingerprintProvider().ComputeAsync(f.Session.WorkingPath, CancellationToken.None), f.Session.ExpectedWorkspaceSnapshotSha256);
        await ReceiptAsync(f, "deferred-order-under-budget");
        testCompleted = true;
    }

    [Theory, InlineData(50), InlineData(51)]
    public async Task ExecutorCountBoundary_MatchesExistingModelLimit(int count)
    {
        var f = await OpenAsync("x", count: count); f.Options.MaxPatchFiles = 1;
        var action = new ApplyTextEditsAction { Edits = Enumerable.Range(0, count).Select(i => Edit(FilePath(i), "x", "x")).ToList() };
        if (count > 50) { await RejectedAsync(f, async () => _ = await Execute(f, action)); testCompleted = true; return; }
        await Execute(f, action); Assert.Equal(count, f.Mutations.Calls); Assert.Empty(f.Session.Changes);
        await ReceiptAsync(f, "fifty-no-op-files");
        testCompleted = true;
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5)]
    public async Task EveryActionStringIsChargedBeforePreparation(int field)
    {
        var f = await OpenAsync("a"); var edit = Edit(PathA, "a", "b");
        var action = new ApplyTextEditsAction { Edits = [edit] }; var value = new string('q', 1024);
        switch (field)
        {
            case 0: action.Reason = value; break;
            case 1: edit.Reason = value; break;
            case 2: edit.ExpectedFileHash = value; break;
            case 3: edit.OldText = value; break;
            case 4: edit.Replacement = value; break;
            case 5: edit.FilePath = "src/" + value + ".md"; break;
        }
        Limit(f, Metadata(action) - 1);
        await RejectedAsync(f, async () => _ = await Execute(f, action));
        testCompleted = true;
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public async Task SourceReservationRejectsBeforeRetainingNextStage(int stage)
    {
        const string text = "source"; var f = await OpenAsync(text);
        var action = new ApplyTextEditsAction { Edits = [Edit(PathA, text, "update")] };
        var budget = Metadata(action) + (stage switch { 0 => text.Length - 1, 1 => text.Length + 2 * text.Length - 1, _ => text.Length + 2 * text.Length + 127 });
        Limit(f, budget);
        await RejectedAsync(f, async () => _ = await Execute(f, action));
        testCompleted = true;
    }

    [Theory, InlineData(-1), InlineData(0), InlineData(64_000_001), InlineData(int.MaxValue)]
    public void InvalidConfiguredBudgetFailsClosed(int value)
    {
        var property = typeof(AgentOptions).GetProperty(OptionName); Assert.NotNull(property);
        var options = new AgentOptions(); property.SetValue(options, value);
        var error = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);
        Assert.Contains(OptionName, error.Message, StringComparison.Ordinal);
        testCompleted = true;
    }

    [Theory, InlineData(1), InlineData(16_000_000), InlineData(64_000_000)]
    public void ValidConfiguredBudgetHasDocumentedRange(int value)
    {
        var property = typeof(AgentOptions).GetProperty(OptionName); Assert.NotNull(property);
        var options = new AgentOptions(); Assert.Equal(16_000_000, property.GetValue(options));
        property.SetValue(options, value); options.ValidateProductionRanges();
        testCompleted = true;
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task DirectInvalidBudgetCannotDisableLimit(bool oversized)
    {
        var f = await OpenAsync("a"); Limit(f, oversized ? int.MaxValue : 0);
        await RejectedAsync(f, () => ApplyAsync(f, Edit(PathA, "a", "b")));
        testCompleted = true;
    }
    private sealed record Fixture(DeveloperToolExecutor Executor, DeveloperToolSession Session, RecordingMutations Mutations, AgentOptions Options);
    private async Task<Fixture> OpenAsync(string? a, int count = 1, Encoding? encoding = null)
    {
        var source = Path.Combine(root, "source"); Directory.CreateDirectory(Path.Combine(source, "src"));
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(root, "sessions"), MaxIndexFileBytes = 4096 };
        if (a is not null)
            for (var i = 0; i < count; i++) await File.WriteAllBytesAsync(Path.Combine(source, FilePath(i)), Bytes(encoding ?? Codec(0), a));
        var index = await new ProjectIndexer(options).BuildIndexAsync(source, CancellationToken.None);
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [root] });
        var mutations = new RecordingMutations();
        var executor = new DeveloperToolExecutor(validator, new NoCommands(), options, durableFileMutationExecutor: mutations);
        var step = new TaskStep { Id = "step-449", Title = "edit", Description = "owned bounded fixture", RequiredRole = "Developer", AllowedPaths = ["src/**"], TargetFiles = Enumerable.Range(0, count).Select(FilePath).ToList() };
        var context = new DeveloperContext(step, new TaskPlan { Goal = "bound batch preparation", Steps = [step] }, index, null, null);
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
        output.WriteLine("EDIT449 " + JsonSerializer.Serialize(new { root, before = JsonSerializer.Deserialize<JsonElement>(before), after = JsonSerializer.Deserialize<JsonElement>(after), stateBeforeSha256 = Hash(state), stateAfterSha256 = Hash(afterState), mutationCallsBefore = calls, mutationCallsAfter = f.Mutations.Calls, errorType = error?.GetType().FullName, errorMessage = error?.Message }));
        Assert.IsType<InvalidDataException>(error); Assert.Equal(LimitMessage, error.Message);
        Assert.Null(error.InnerException); Assert.Empty(error.Data);
        Assert.Equal(before, after); Assert.Equal(state, afterState); Assert.Equal(calls, f.Mutations.Calls);
    }
    private Task ReceiptAsync(Fixture f, string scenario)
    {
        output.WriteLine("EDIT449 " + JsonSerializer.Serialize(new { root, scenario, after = JsonSerializer.Deserialize<JsonElement>(Files()), stateAfterSha256 = Hash(State(f)), mutationCallsAfter = f.Mutations.Calls }));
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
