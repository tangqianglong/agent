using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private const string DispatchSentinel = "dispatch-secret-never-in-integrity-error";
    private const string DispatchIntegrityMessage = "Developer runner action changed during tool dispatch.";
    private static readonly string[] DispatchEditFields =
    [
        "reason", "list", "count", "order", "null-list", "null-edit", "path", "operation",
        "hash", "old", "replacement", "start-line", "start-column", "end-line", "end-column", "edit-reason"
    ];

    public static IEnumerable<object[]> DispatchMutationCases()
    {
        var fields = new Dictionary<string, string[]>
        {
            ["search"] = ["reason", "query", "glob", "limit"],
            ["list"] = ["reason", "glob"], ["read"] = ["reason", "path"],
            ["range"] = ["reason", "path", "start", "end"],
            ["symbol"] = ["reason", "query", "limit"],
            ["references"] = ["reason", "symbol", "limit"],
            ["inspect"] = ["reason", "project"], ["edit"] = DispatchEditFields,
            ["diff"] = ["reason"], ["build"] = ["reason"], ["test"] = ["reason", "project"]
        };
        foreach (var shape in fields)
            foreach (var field in shape.Value)
                foreach (var target in new[] { "tool", "model", "both" })
                    yield return [shape.Key, field, target];
    }

    [Theory]
    [MemberData(nameof(DispatchMutationCases))]
    public async Task ToolDispatchOwnership_RejectsEveryFieldBeforeRecording(string shape, string field, string target)
    {
        var source = DispatchAction(shape);
        var tools = new DispatchOwnershipTools();
        tools.Callback = value =>
        {
            DispatchMutateTargets(source, value, field, target);
            return Task.CompletedTask;
        };
        var client = new QueueJsonClient([source, new AbortAction { Message = "stop" }]);
        var reporter = new RecordingProgressReporter();
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None));

        Assert.Equal(DispatchIntegrityMessage, error.Message);
        Assert.DoesNotContain(DispatchSentinel, error.ToString(), StringComparison.Ordinal);
        Assert.Single(tools.Dispatched);
        Assert.Equal(1, client.Calls);
        Assert.Empty(reporter.Events);
        Assert.Empty(tools.Inner.AbortReasons);
        Assert.Equal(1, tools.CloseCalls);
        Assert.Equal(0, tools.CreateCalls);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("model")]
    [InlineData("both")]
    public async Task ToolDispatchOwnership_DurableDriftLeavesPreparedRoundUncompleted(string target)
    {
        var source = DispatchAction("edit");
        var tools = new DispatchOwnershipTools { Durable = true };
        tools.Callback = value => { DispatchMutateTargets(source, value, "path", target); return Task.CompletedTask; };
        var client = new QueueJsonClient([source, new AbortAction { Message = "stop" }]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Null(tools.Inner.GetStepForTest(1).Completion);
        Assert.Equal(0, tools.CompleteCalls);
        Assert.Equal(1, client.Calls);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("list")]
    [InlineData("read")]
    [InlineData("range")]
    [InlineData("symbol")]
    [InlineData("references")]
    [InlineData("inspect")]
    [InlineData("edit")]
    [InlineData("diff")]
    [InlineData("build")]
    [InlineData("test")]
    public async Task ToolDispatchOwnership_DetachesAllDispatchedShapesWithoutChangingWireValues(string shape)
    {
        var source = DispatchAction(shape);
        var payload = DeveloperActionPayloadSerializer.Serialize(source);
        var tools = new DispatchOwnershipTools();
        tools.Callback = value =>
        {
            Assert.NotSame(source, value);
            Assert.Equal(payload, DeveloperActionPayloadSerializer.Serialize(value));
            Assert.Equal(source.Reason, value.Reason);
            if (source is ApplyTextEditsAction original)
            {
                var copy = Assert.IsType<ApplyTextEditsAction>(value);
                Assert.NotSame(original.Edits, copy.Edits);
                for (var i = 0; i < original.Edits.Count; i++)
                {
                    Assert.NotSame(original.Edits[i], copy.Edits[i]);
                    Assert.Same(original.Edits[i].Replacement, copy.Edits[i].Replacement);
                }
            }
            return Task.CompletedTask;
        };
        var client = new QueueJsonClient([source, new AbortAction { Message = "stop" }]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Contains("stop", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, client.Calls);
        Assert.Single(tools.Dispatched);
        Assert.Equal(payload, DeveloperActionPayloadSerializer.Serialize(source));
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("model")]
    [InlineData("both")]
    public async Task ToolDispatchOwnership_AllowsEqualGraphReplacementAndPreservesAcceptedPayload(string target)
    {
        var source = Assert.IsType<ApplyTextEditsAction>(DispatchAction("edit"));
        var payload = DeveloperActionPayloadSerializer.Serialize(source);
        var tools = new DispatchOwnershipTools { Durable = true };
        tools.Callback = value =>
        {
            if (target is "model" or "both") source.Edits = source.Edits.Select(DispatchCopyEdit).ToList();
            if (target is "tool" or "both")
            {
                var copy = Assert.IsType<ApplyTextEditsAction>(value);
                copy.Edits = copy.Edits.Select(DispatchCopyEdit).ToList();
            }
            return Task.CompletedTask;
        };
        var sut = new DeveloperAgent(new QueueJsonClient([source, new AbortAction { Message = "stop" }]), new AgentOptions(), tools);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Contains("stop", error.Message, StringComparison.Ordinal);
        Assert.Equal(payload, tools.Inner.GetCompletionForTest(1).ActionPayload);
        Assert.Equal(DeveloperSessionStepPayloadLimits.ComputeSha256(payload), tools.Inner.GetCompletionForTest(1).ActionHash);
        Assert.Equal(2, tools.CompleteCalls);
    }

    [Fact]
    public async Task ToolDispatchOwnership_DistinguishesUnpairedSurrogatesDespiteSameJsonEncoding()
    {
        var source = DispatchAction("search");
        source.Reason = "\ud800";
        var payload = DeveloperActionPayloadSerializer.Serialize(source);
        var tools = new DispatchOwnershipTools
        {
            Callback = value =>
            {
                Assert.Equal("\ud800", value.Reason);
                value.Reason = "\ud801";
                Assert.Equal(payload, DeveloperActionPayloadSerializer.Serialize(value));
                return Task.CompletedTask;
            }
        };
        var sut = new DeveloperAgent(new QueueJsonClient([source, new AbortAction { Message = "stop" }]), new AgentOptions(), tools);
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
    }

    [Theory]
    [InlineData("io", false)]
    [InlineData("io", true)]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("invalid", false)]
    [InlineData("invalid", true)]
    public async Task ToolDispatchOwnership_OnlyUnchangedRecoverableErrorsBecomeCorrections(string kind, bool mutate)
    {
        var source = DispatchAction("edit");
        var tools = new DispatchOwnershipTools { Durable = true };
        tools.Callback = value =>
        {
            if (mutate) value.Reason = DispatchSentinel;
            throw DispatchException(kind);
        };
        var client = new QueueJsonClient([source, new AbortAction { Message = "stop" }]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        var error = await Record.ExceptionAsync(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        if (mutate)
        {
            Assert.IsType<DeveloperSessionStepIntegrityException>(error);
            Assert.Equal(DispatchIntegrityMessage, error.Message);
            Assert.Null(tools.Inner.GetStepForTest(1).Completion);
            Assert.Equal(1, client.Calls);
        }
        else
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Contains("stop", error.Message, StringComparison.Ordinal);
            var observation = JsonSerializer.Deserialize<DeveloperObservation>(tools.Inner.GetCompletionForTest(1).ObservationPayload)!;
            Assert.False(observation.Success);
            Assert.Contains("callback-primary", observation.Content, StringComparison.Ordinal);
            if (kind == "missing") Assert.Contains("CREATE_REQUIRED_FOR_MISSING_FILE", observation.Content, StringComparison.Ordinal);
            Assert.Equal(2, client.Calls);
        }
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("durable")]
    [InlineData("integrity")]
    [InlineData("unexpected")]
    public async Task ToolDispatchOwnership_PreservesNonrecoverablePrimaryExceptionIdentity(string kind)
    {
        var primary = DispatchException(kind);
        var tools = new DispatchOwnershipTools
        {
            Callback = value => { value.Reason = DispatchSentinel; throw primary; }
        };
        var sut = new DeveloperAgent(new QueueJsonClient([DispatchAction("edit")]), new AgentOptions(), tools);
        var error = await Record.ExceptionAsync(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Same(primary, error);
        Assert.Equal(1, tools.CloseCalls);
        Assert.Empty(tools.Inner.AbortReasons);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolDispatchOwnership_SilentCancellationPrecedesDriftAndRecoverableCorrection(bool recoverable)
    {
        using var cts = new CancellationTokenSource();
        var tools = new DispatchOwnershipTools { Durable = true };
        tools.Callback = value =>
        {
            value.Reason = DispatchSentinel;
            cts.Cancel();
            if (recoverable) throw new IOException("callback-primary");
            return Task.CompletedTask;
        };
        var sut = new DeveloperAgent(new QueueJsonClient([DispatchAction("edit"), new AbortAction { Message = "stop" }]), new AgentOptions(), tools);
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Null(tools.Inner.GetStepForTest(1).Completion);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("model")]
    public async Task ToolDispatchOwnership_RejectsMutationAcrossRealAwaitBeforeJournalCompletion(string target)
    {
        var source = DispatchAction("edit");
        var entered = new TaskCompletionSource<DeveloperAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tools = new DispatchOwnershipTools { Durable = true };
        tools.Callback = async value => { entered.SetResult(value); await resume.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var sut = new DeveloperAgent(new QueueJsonClient([source, new AbortAction { Message = "stop" }]), new AgentOptions(), tools);
        var run = sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);
        try
        {
            var value = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(run.IsCompleted);
            Assert.Equal(0, tools.CompleteCalls);
            DispatchMutateTargets(source, value, "replacement", target);
        }
        finally { resume.TrySetResult(); }
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(tools.Inner.GetStepForTest(1).Completion);
        Assert.Equal(1, tools.CloseCalls);
    }

    public static IEnumerable<object[]> DispatchReplayCases() => DispatchEditFields.Select(field => new object[] { field });

    [Theory]
    [MemberData(nameof(DispatchReplayCases))]
    public async Task ToolDispatchOwnership_ReplayedEditDriftCannotBorrowAnUnchangedObservation(string field)
    {
        var tools = new DispatchOwnershipTools { Durable = true };
        var interruption = new InvalidDataException("model-interruption");
        var initial = new DeveloperAgent(new ScriptedJsonClient([DispatchAction("edit"), interruption]), new AgentOptions(), tools);
        var context = CreateDurableContext();
        Assert.Same(interruption, await Record.ExceptionAsync(() =>
            initial.RunSessionAsync(context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None)));
        var accepted = tools.Inner.GetCompletionForTest(1);
        tools.Callback = value => { DispatchMutate(value, field); return Task.CompletedTask; };
        var client = new QueueJsonClient([new AbortAction { Message = "stop" }]);
        var replay = new DeveloperAgent(client, new AgentOptions(), tools);
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            replay.RunSessionAsync(context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Equal(DispatchIntegrityMessage, error.Message);
        Assert.Equal(0, client.Calls);
        Assert.Same(accepted, tools.Inner.GetCompletionForTest(1));
        Assert.Equal(1, tools.CompleteCalls);
        Assert.Equal(2, tools.CloseCalls);
        Assert.Equal(2, tools.Dispatched.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task ToolDispatchOwnership_EditCountRejectionStillPrecedesCloningAndTraversal(int count)
    {
        var source = new ApplyTextEditsAction { Edits = Enumerable.Repeat<TextEdit>(null!, count).ToList() };
        var tools = new DispatchOwnershipTools { Durable = true };
        var sut = new DeveloperAgent(new QueueJsonClient([source, new AbortAction { Message = "stop" }]), new AgentOptions(), tools);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Contains("stop", error.Message, StringComparison.Ordinal);
        Assert.Empty(tools.Dispatched);
        var completion = tools.Inner.GetCompletionForTest(1);
        Assert.False(completion.ActionCounted);
        Assert.Contains("1..50", JsonSerializer.Deserialize<DeveloperObservation>(completion.ObservationPayload)!.Content, StringComparison.Ordinal);
    }

    private static DeveloperAction DispatchAction(string shape)
    {
        DeveloperAction action = shape switch
        {
            "search" => new SearchTextAction { Query = "needle", PathGlob = "src/**", Limit = 7 },
            "list" => new ListFilesAction { PathGlob = "src/**" },
            "read" => new ReadFileAction { FilePath = "src/Calculator.cs" },
            "range" => new ReadFileRangeAction { FilePath = "src/Calculator.cs", StartLine = 2, EndLine = 4 },
            "symbol" => new FindSymbolAction { Query = "Calculator", Limit = 8 },
            "references" => new FindReferencesAction { SymbolId = "Calculator", Limit = 9 },
            "inspect" => new InspectProjectAction { ProjectPath = "src/App.csproj" },
            "edit" => new ApplyTextEditsAction
            {
                Edits = [
                    new TextEdit { FilePath = "src/Calculator.cs", Operation = PatchOperation.Update, ExpectedFileHash = "HASH", OldText = "old\r\n", Replacement = "新\r\n\ud83d\ude80", StartLine = 2, StartColumn = 3, EndLine = 4, EndColumn = 5, Reason = "edit-a" },
                    new TextEdit { FilePath = "src/Other.cs", Operation = PatchOperation.Create, Replacement = "new\n", Reason = "edit-b" }
                ]
            },
            "diff" => new GetDiffAction(), "build" => new BuildAction(),
            "test" => new TestAction { ProjectPath = "src/App.csproj" },
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        action.Reason = "原样\r\n\ud83d\ude80";
        return action;
    }

    private static void DispatchMutateTargets(DeveloperAction source, DeveloperAction value, string field, string target)
    {
        if (target is "model" or "both") DispatchMutate(source, field);
        if (target == "tool" || target == "both" && !ReferenceEquals(source, value)) DispatchMutate(value, field);
    }

    private static void DispatchMutate(DeveloperAction action, string field)
    {
        if (field == "reason") { action.Reason = DispatchSentinel; return; }
        switch (action)
        {
            case SearchTextAction x:
                if (field == "query") x.Query = DispatchSentinel; else if (field == "glob") x.PathGlob = "other/**"; else x.Limit++; break;
            case ListFilesAction x: x.PathGlob = "other/**"; break;
            case ReadFileAction x: x.FilePath = "src/Other.cs"; break;
            case ReadFileRangeAction x:
                if (field == "path") x.FilePath = "src/Other.cs"; else if (field == "start") x.StartLine++; else x.EndLine++; break;
            case FindSymbolAction x: if (field == "query") x.Query = DispatchSentinel; else x.Limit++; break;
            case FindReferencesAction x: if (field == "symbol") x.SymbolId = DispatchSentinel; else x.Limit++; break;
            case InspectProjectAction x: x.ProjectPath = "src/Other.csproj"; break;
            case TestAction x: x.ProjectPath = "src/Other.csproj"; break;
            case ApplyTextEditsAction x:
                switch (field)
                {
                    case "list": x.Edits = [DispatchCopyEdit(x.Edits[1]), DispatchCopyEdit(x.Edits[0])]; break;
                    case "count": x.Edits.Clear(); break;
                    case "order": x.Edits.Reverse(); break;
                    case "null-list": x.Edits = null!; break;
                    case "null-edit": x.Edits[0] = null!; break;
                    case "path": x.Edits[0].FilePath = "src/Changed.cs"; break;
                    case "operation": x.Edits[0].Operation = PatchOperation.Delete; break;
                    case "hash": x.Edits[0].ExpectedFileHash = DispatchSentinel; break;
                    case "old": x.Edits[0].OldText = DispatchSentinel; break;
                    case "replacement": x.Edits[0].Replacement = DispatchSentinel; break;
                    case "start-line": x.Edits[0].StartLine++; break;
                    case "start-column": x.Edits[0].StartColumn++; break;
                    case "end-line": x.Edits[0].EndLine++; break;
                    case "end-column": x.Edits[0].EndColumn++; break;
                    case "edit-reason": x.Edits[0].Reason = DispatchSentinel; break;
                    default: throw new ArgumentOutOfRangeException(nameof(field));
                }
                break;
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    private static TextEdit DispatchCopyEdit(TextEdit x) => new()
    {
        FilePath = x.FilePath, Operation = x.Operation, ExpectedFileHash = x.ExpectedFileHash,
        OldText = x.OldText, Replacement = x.Replacement, StartLine = x.StartLine, StartColumn = x.StartColumn,
        EndLine = x.EndLine, EndColumn = x.EndColumn, Reason = x.Reason
    };

    private static Exception DispatchException(string kind) => kind switch
    {
        "io" => new IOException("callback-primary"), "missing" => new FileNotFoundException("callback-primary"),
        "invalid" => new InvalidOperationException("callback-primary"), "cancel" => new OperationCanceledException("callback-primary"),
        "durable" => new DurableOperationException("callback-primary"),
        "integrity" => new DeveloperSessionStepIntegrityException("callback-primary"),
        "unexpected" => new NotSupportedException("callback-primary"), _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private sealed class DispatchOwnershipTools : IDeveloperToolExecutor
    {
        public RecordingTools Inner { get; } = new();
        public bool Durable { set => Inner.DurableStepsEnabled = value; }
        public Func<DeveloperAction, Task>? Callback { get; set; }
        public List<DeveloperAction> Dispatched { get; } = [];
        public int CompleteCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken token) => Inner.OpenAsync(context, token);
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession session, CancellationToken token) => Inner.LoadStepsAsync(session, token);
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(DeveloperToolSession session, DeveloperSessionStepDefinition definition, CancellationToken token) => Inner.PrepareStepAsync(session, definition, token);
        public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(DeveloperToolSession session, DeveloperSessionStepCompletion completion, CancellationToken token)
        {
            CompleteCalls++;
            return Inner.CompleteStepAsync(session, completion, token);
        }
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken token) =>
            ExecuteAsync(session, action, null, token);
        public async Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? operation, CancellationToken token)
        {
            Dispatched.Add(action);
            var result = await Inner.ExecuteAsync(session, action, operation, token);
            if (Callback is not null) await Callback(action);
            return result;
        }
        public Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken token)
        {
            CreateCalls++;
            return Inner.CreatePatchAsync(session, summary, token);
        }
        public Task MarkAbortedAsync(DeveloperToolSession session, string reason, CancellationToken token) => Inner.MarkAbortedAsync(session, reason, token);
        public Task CloseAsync(DeveloperToolSession session, CancellationToken token)
        {
            CloseCalls++;
            return Inner.CloseAsync(session, token);
        }
    }
}
