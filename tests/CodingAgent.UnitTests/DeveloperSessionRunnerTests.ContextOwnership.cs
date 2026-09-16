using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private const string EntryContextSentinel = "retained-context-must-not-be-consumed";
    private static readonly Guid EntryContextRun = Guid.Parse("8769739c-fd66-4b4a-91cc-214fcb88c785");
    private static readonly string[] EntryContextBoundaries =
        ["open", "load", "gate", "prepare", "model", "release", "execute", "complete", "progress"];
    private static IEnumerable<(bool Durable, string Boundary)> EntryContextTargets() =>
        from durable in new[] { false, true } from boundary in EntryContextBoundaries
        where durable || boundary is not ("load" or "prepare" or "complete")
        select (durable, boundary);

    public static IEnumerable<object[]> EntryContextScopeCases() =>
        from target in EntryContextTargets() from shape in new[] { "add", "replace", "entry", "clear", "restrict", "equal" }
        select new object[] { target.Durable, target.Boundary, shape };

    [Theory]
    [MemberData(nameof(EntryContextScopeCases))]
    public async Task ContextOwnership_RetainedScopeCannotExpandOrRevokeAdmission(bool durable, string boundary, string shape)
    {
        var widening = shape is "add" or "replace" or "entry";
        var path = widening ? "outside/Denied.cs" : "src/Allowed.cs";
        var scenario = EntryContextScenario.Create(durable, boundary,
            [new SearchTextAction { Query = "probe" }, EntryContextEdit(path), new AbortAction { Message = "stop" }]);
        scenario.Callback = () =>
        {
            var view = scenario.Tools.Session!.Context;
            Assert.Same(scenario.Context, view); // Public tool view stays compatible, not the runner's private authority.
            switch (shape)
            {
                case "add": view.WorkItem.AllowedPaths.Add("outside/**"); break;
                case "replace": view.WorkItem.AllowedPaths = ["outside/**"]; break;
                case "entry": view.WorkItem.AllowedPaths[0] = "outside/**"; break;
                case "clear": view.WorkItem.AllowedPaths.Clear(); break;
                case "restrict": view.WorkItem.AllowedPaths = ["elsewhere/**"]; break;
                case "equal": view.WorkItem.AllowedPaths = view.WorkItem.AllowedPaths.ToList(); break;
            }
            return Task.CompletedTask;
        };
        await scenario.RunToAbortAsync();
        Assert.Equal(widening ? 0 : 1, scenario.Tools.Inner.Actions.OfType<ApplyTextEditsAction>().Count());
        Assert.Equal(!widening, scenario.Tools.Session!.Changes.ContainsKey(path));
        Assert.All(scenario.Client.Prompts, prompt => Assert.Contains("Allowed write paths：src/**", prompt, StringComparison.Ordinal));
        AssertEntryContextBoundaryReached(scenario);
    }

    private static readonly string[] EntryContextFields =
    [
        "id", "role", "title", "description", "goal", "target", "acceptance",
        "history-id", "history-conversation", "history-run", "history-sequence", "history-type",
        "history-role", "history-recipient", "history-content", "history-time", "history-replace", "history-clear"
    ];
    public static IEnumerable<object[]> EntryContextMetadataCases() =>
        from target in EntryContextTargets() from field in EntryContextFields
        select new object[] { target.Durable, target.Boundary, field };

    [Theory]
    [MemberData(nameof(EntryContextMetadataCases))]
    public async Task ContextOwnership_PromptsOperationsAndProgressUseEntryValues(bool durable, string boundary, string field)
    {
        var control = EntryContextScenario.Create(durable, boundary);
        await control.RunToAbortAsync();
        var scenario = EntryContextScenario.Create(durable, boundary);
        scenario.Callback = () => { MutateEntryContext(scenario.Context, field); return Task.CompletedTask; };
        await scenario.RunToAbortAsync();
        Assert.Equal(control.Client.Prompts, scenario.Client.Prompts);
        Assert.Equal(control.Client.Operations, scenario.Client.Operations);
        Assert.All(scenario.Reporter.Events, item =>
        {
            Assert.Equal("step", item.WorkItemId);
            Assert.Equal("Developer", item.Role);
        });
        Assert.All(scenario.Client.Prompts, prompt => Assert.DoesNotContain("private-reviewer-content", prompt, StringComparison.Ordinal));
        AssertEntryContextBoundaryReached(scenario);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("gate")]
    [InlineData("model")]
    [InlineData("release")]
    [InlineData("execute")]
    [InlineData("progress")]
    public async Task ContextOwnership_DynamicConversationKeepsOriginalRoleAndMessageIdentity(string boundary)
    {
        var actions = new DeveloperAction[]
        {
            new SearchTextAction { Query = "probe" }, new SendTeamMessageAction { Content = "hello" },
            new ReadTeamMessagesAction { Limit = 10 }, new AbortAction { Message = "stop" }
        };
        var control = EntryContextScenario.Create(false, boundary, actions);
        control.Memory = new EntryContextMemory();
        await control.RunToAbortAsync();
        var scenario = EntryContextScenario.Create(false, boundary, actions);
        scenario.Memory = new EntryContextMemory();
        scenario.Callback = () =>
        {
            scenario.Context.WorkItem.Id = EntryContextSentinel;
            scenario.Context.WorkItem.RequiredRole = "Reviewer";
            return Task.CompletedTask;
        };
        await scenario.RunToAbortAsync();
        var expected = Assert.Single(control.Memory.Added);
        var actual = Assert.Single(scenario.Memory.Added);
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Role, actual.Role);
        Assert.Equal("Developer", actual.Role);
        Assert.Equal(EntryContextRun, actual.RunId);
        Assert.All(scenario.Client.Prompts, prompt => Assert.DoesNotContain("private-reviewer-content", prompt, StringComparison.Ordinal));
        Assert.Equal(control.Client.Operations, scenario.Client.Operations);
        AssertEntryContextBoundaryReached(scenario);
    }

    [Theory]
    [InlineData("open", false)]
    [InlineData("load", false)]
    [InlineData("open", true)]
    [InlineData("load", true)]
    public async Task ContextOwnership_RecoveryValidatesAgainstEntryScopeNotCallbackEdits(string boundary, bool widening)
    {
        var source = widening ? "outside/Denied.cs" : "src/Allowed.cs";
        var tools = new EntryContextTools(true);
        var seedContext = EntryContextValue(true);
        if (widening) seedContext.WorkItem.AllowedPaths = ["outside/**"];
        var seedFailure = new IOException("stop after durable acceptance");
        tools.OnBoundary = target => target == "complete" ? Task.FromException(seedFailure) : Task.CompletedTask;
        var seed = new DeveloperAgent(new EntryContextClient([EntryContextEdit(source)]), new AgentOptions(), tools);
        Assert.Same(seedFailure, await Record.ExceptionAsync(() => seed.RunSessionAsync(seedContext, EntryContextRun,
            NullAgentRunProgressReporter.Instance, CancellationToken.None)));
        var accepted = JsonSerializer.Serialize(tools.Inner.GetCompletionForTest(1));
        tools.Inner.Actions.Clear();
        tools.CloseCalls = 0;
        var context = EntryContextValue(true);
        var callbacks = 0;
        tools.OnBoundary = target =>
        {
            if (target == boundary && callbacks++ == 0)
                context.WorkItem.AllowedPaths = widening ? ["outside/**"] : [];
            return Task.CompletedTask;
        };
        var client = new EntryContextClient([new AbortAction { Message = "stop" }]);
        var run = new DeveloperAgent(client, new AgentOptions(), tools).RunSessionAsync(context, EntryContextRun,
            NullAgentRunProgressReporter.Instance, CancellationToken.None);
        if (widening)
        {
            await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => run);
            Assert.Empty(tools.Inner.Actions);
            Assert.Empty(client.Prompts);
            Assert.Empty(tools.Inner.AbortReasons);
        }
        else
        {
            Assert.Contains("stop", (await Assert.ThrowsAsync<InvalidOperationException>(() => run)).Message, StringComparison.Ordinal);
            Assert.Single(tools.Inner.Actions.OfType<ApplyTextEditsAction>());
            Assert.Single(client.Prompts);
            Assert.Equal(new[] { "agent-abort" }, tools.Inner.AbortReasons);
        }
        Assert.Equal(accepted, JsonSerializer.Serialize(tools.Inner.GetCompletionForTest(1)));
        Assert.Equal(1, tools.CloseCalls);
    }

    public static IEnumerable<object[]> EntryContextLegacyCases() =>
        from fallback in new[] { false, true }
        from field in EntryContextFields.Concat(new[] { "module", "review", "review-issue", "file-content", "file-hash", "files-clear", "semantic-summary" })
        select new object[] { fallback, field };

    [Theory]
    [MemberData(nameof(EntryContextLegacyCases))]
    public async Task ContextOwnership_LegacyReservationCannotRewritePromptInputs(bool fallback, string field)
    {
        async Task<EntryContextClient> InvokeAsync(bool mutate)
        {
            var context = EntryContextValue(false);
            var client = new EntryContextClient([]);
            var gate = new EntryContextGate(() =>
            {
                if (mutate) MutateEntryContext(context, field);
                return Task.CompletedTask;
            }, () => { });
            var agent = new DeveloperAgent(client, new AgentOptions(), null, null, gate);
            var patch = fallback
                ? await agent.RunSessionAsync(context, EntryContextRun, NullAgentRunProgressReporter.Instance, CancellationToken.None)
                : await agent.CreatePatchAsync(context, CancellationToken.None);
            Assert.Equal("legacy-result", patch.Summary);
            Assert.Equal(1, gate.Acquires);
            Assert.Equal(1, gate.Disposals);
            return client;
        }
        var expected = await InvokeAsync(false);
        var actual = await InvokeAsync(true);
        Assert.Equal(expected.Prompts, actual.Prompts);
        Assert.Equal(expected.Operations, actual.Operations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextOwnership_RecapturesNewValuesForEachInvocation(bool legacy)
    {
        var context = EntryContextValue(false);
        var client = new EntryContextClient([new AbortAction { Message = "stop" }, new AbortAction { Message = "stop" }]);
        var tools = legacy ? null : new EntryContextTools(false);
        var agent = new DeveloperAgent(client, new AgentOptions(), tools);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt == 1) context.WorkItem.Title = "updated-before-next-invocation";
            if (legacy) await agent.CreatePatchAsync(context, CancellationToken.None);
            else await Assert.ThrowsAsync<InvalidOperationException>(() => agent.RunSessionAsync(context, EntryContextRun,
                NullAgentRunProgressReporter.Instance, CancellationToken.None));
        }
        Assert.DoesNotContain("updated-before-next-invocation", client.Prompts[0], StringComparison.Ordinal);
        Assert.Contains("updated-before-next-invocation", client.Prompts[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("open", false)]
    [InlineData("gate", false)]
    [InlineData("model", false)]
    [InlineData("complete", false)]
    [InlineData("open", true)]
    [InlineData("gate", true)]
    [InlineData("model", true)]
    [InlineData("complete", true)]
    public async Task ContextOwnership_AwaitedBoundaryRetainsAdmittedValues(string boundary, bool mutate)
    {
        var scenario = EntryContextScenario.Create(true, boundary);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Callback = () => { entered.SetResult(); return release.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var run = scenario.RunToAbortAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(run.IsCompleted);
            if (mutate) MutateEntryContext(scenario.Context, "title");
        }
        finally { release.TrySetResult(); }
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(scenario.Client.Prompts, prompt => Assert.DoesNotContain(EntryContextSentinel, prompt, StringComparison.Ordinal));
        AssertEntryContextBoundaryReached(scenario);
    }

    [Theory]
    [InlineData("open", false)]
    [InlineData("gate", false)]
    [InlineData("model", false)]
    [InlineData("complete", false)]
    [InlineData("gate", true)]
    [InlineData("model", true)]
    [InlineData("complete", true)]
    public async Task ContextOwnership_ThrownPrimaryAndCleanupOrderingStayUnchanged(string boundary, bool cleanup)
    {
        var scenario = EntryContextScenario.Create(true, boundary);
        var primary = new IOException("original callback failure");
        var close = new IOException("original cleanup failure");
        if (cleanup) scenario.Tools.Inner.CloseException = close;
        scenario.Callback = () => { MutateEntryContext(scenario.Context, "title"); throw primary; };
        var error = await Record.ExceptionAsync(scenario.RunAsync);
        if (cleanup)
        {
            var aggregate = Assert.IsType<AggregateException>(error);
            Assert.Equal(2, aggregate.InnerExceptions.Count);
            Assert.Same(primary, aggregate.InnerExceptions[0]);
            Assert.Same(close, aggregate.InnerExceptions[1]);
        }
        else Assert.Same(primary, error);
        Assert.Equal(boundary == "open" ? 0 : 1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    private static void AssertEntryContextBoundaryReached(EntryContextScenario scenario)
    {
        Assert.Equal(1, scenario.CallbackCalls);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Equal(scenario.Client.Prompts.Count, scenario.Gate.Acquires);
        Assert.Equal(scenario.Gate.Acquires, scenario.Gate.Disposals);
        Assert.Same(scenario.Context, scenario.Tools.Session!.Context);
    }

    private static ApplyTextEditsAction EntryContextEdit(string path) => new()
    { Edits = [new TextEdit { FilePath = path, Operation = PatchOperation.Create, Replacement = "public class Entry {}" }] };

    private static DeveloperContext EntryContextValue(bool durable)
    {
        var context = durable ? CreateDurableContext(EntryContextRun) : CreateContext() with { ConversationId = EntryContextRun };
        context.WorkItem.Module = "source-module";
        context.ProjectIndex.Files = [new ProjectFileEntry
        {
            RelativePath = "src/Calculator.cs", Extension = ".cs", ContentHash = "fixed-content-hash",
            Content = "public class Calculator {}", Size = 26, LastWriteTime = DateTimeOffset.UnixEpoch
        }];
        context.ProjectIndex.SemanticSummary = "original-semantic-summary";
        return context with
        {
            PreviousReview = new ReviewResult { Summary = "original-review", Issues = [new ReviewIssue { Problem = "original-problem", Suggestion = "original-suggestion" }] },
            SharedHistory = EntryContextHistory()
        };
    }

    private static List<ConversationEntry> EntryContextHistory() =>
    [
        new() { Id = EntryContextRun, ConversationId = EntryContextRun, RunId = EntryContextRun, Sequence = 1,
            Type = ConversationEntryType.AgentMessage, Role = "Planner", RecipientRole = "Developer", Content = "visible-before", Timestamp = DateTimeOffset.UnixEpoch },
        new() { Id = Guid.Parse("c3129152-b425-4f49-a307-ad0b76b3c5c2"), ConversationId = EntryContextRun, RunId = EntryContextRun, Sequence = 2,
            Type = ConversationEntryType.AgentMessage, Role = "Planner", RecipientRole = "Reviewer", Content = "private-reviewer-content", Timestamp = DateTimeOffset.UnixEpoch }
    ];

    private static void MutateEntryContext(DeveloperContext context, string field)
    {
        var step = context.WorkItem;
        var history = (List<ConversationEntry>)context.SharedHistory!;
        var entry = history[0];
        switch (field)
        {
            case "id": step.Id = EntryContextSentinel; break;
            case "role": step.RequiredRole = "Reviewer"; break;
            case "title": step.Title = EntryContextSentinel; break;
            case "description": step.Description = EntryContextSentinel; break;
            case "goal": context.Plan.Goal = EntryContextSentinel; break;
            case "target": step.TargetFiles[0] = EntryContextSentinel; break;
            case "acceptance": step.AcceptanceCriteria = [EntryContextSentinel]; break;
            case "module": step.Module = EntryContextSentinel; break;
            case "review": context.PreviousReview!.Summary = EntryContextSentinel; break;
            case "review-issue": context.PreviousReview!.Issues[0].Suggestion = EntryContextSentinel; break;
            case "file-content": context.ProjectIndex.Files[0].Content = EntryContextSentinel; break;
            case "file-hash": context.ProjectIndex.Files[0].ContentHash = EntryContextSentinel; break;
            case "files-clear": context.ProjectIndex.Files.Clear(); break;
            case "semantic-summary": context.ProjectIndex.SemanticSummary = EntryContextSentinel; break;
            case "history-id": entry.Id = Guid.Empty; break;
            case "history-conversation": entry.ConversationId = Guid.Empty; break;
            case "history-run": entry.RunId = Guid.Empty; break;
            case "history-sequence": entry.Sequence = 9000; break;
            case "history-type": entry.Type = default; break;
            case "history-role": entry.Role = EntryContextSentinel; break;
            case "history-recipient": entry.RecipientRole = "Reviewer"; break;
            case "history-content": entry.Content = EntryContextSentinel; break;
            case "history-time": entry.Timestamp = DateTimeOffset.UnixEpoch.AddDays(1); break;
            case "history-replace": history[0] = new ConversationEntry { Content = EntryContextSentinel, Role = "Developer" }; break;
            case "history-clear": history.Clear(); break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    private sealed class EntryContextScenario
    {
        public required DeveloperContext Context { get; init; }
        public required EntryContextTools Tools { get; init; }
        public required EntryContextClient Client { get; init; }
        public required EntryContextGate Gate { get; init; }
        public required AdmissionProgressReporter Reporter { get; init; }
        public required string Boundary { get; init; }
        public Func<Task>? Callback { get; set; }
        public EntryContextMemory? Memory { get; set; }
        public int CallbackCalls { get; private set; }
        private Task InvokeAsync(string boundary)
        {
            if (boundary != Boundary || CallbackCalls != 0) return Task.CompletedTask;
            CallbackCalls++;
            return Callback?.Invoke() ?? Task.CompletedTask;
        }
        public Task<CodePatch> RunAsync() => new DeveloperAgent(Client, new AgentOptions(), Tools, Memory, Gate)
            .RunSessionAsync(Context, EntryContextRun, Reporter, CancellationToken.None);
        public async Task RunToAbortAsync()
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(RunAsync);
            Assert.Contains("stop", error.Message, StringComparison.Ordinal);
            Assert.Equal(new[] { "agent-abort" }, Tools.Inner.AbortReasons);
        }
        public static EntryContextScenario Create(bool durable, string boundary, DeveloperAction[]? actions = null)
        {
            EntryContextScenario? scenario = null;
            var tools = new EntryContextTools(durable) { OnBoundary = value => scenario!.InvokeAsync(value) };
            var client = new EntryContextClient(actions ?? [new SearchTextAction { Query = "first" }, new SearchTextAction { Query = "second" }, new AbortAction { Message = "stop" }])
            { OnCall = () => scenario!.InvokeAsync("model") };
            var gate = new EntryContextGate(() => scenario!.InvokeAsync("gate"), () => scenario!.InvokeAsync("release").GetAwaiter().GetResult());
            scenario = new EntryContextScenario
            {
                Context = EntryContextValue(durable), Tools = tools, Client = client, Gate = gate,
                Reporter = new AdmissionProgressReporter(_ => scenario!.InvokeAsync("progress")), Boundary = boundary
            };
            return scenario;
        }
    }

    private sealed class EntryContextClient(IEnumerable<DeveloperAction> actions) : IAgentJsonClient
    {
        private readonly Queue<DeveloperAction> queue = new(actions);
        public Func<Task>? OnCall { get; init; }
        public List<string> Prompts { get; } = [];
        public List<LlmOperationContext> Operations { get; } = [];
        public Task<T> CompleteAsync<T>(string system, string user, CancellationToken token) => throw new NotSupportedException();
        public async Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose, string system, string user, CancellationToken token)
        {
            Prompts.Add(user); Operations.Add(operation);
            if (OnCall is not null) await OnCall();
            object result = typeof(T) == typeof(CodePatch) ? new CodePatch { Summary = "legacy-result" } : queue.Dequeue();
            return (T)result;
        }
    }

    private sealed class EntryContextGate(Func<Task> acquire, Action release) : IAgentPromptMemoryGate
    {
        public int Acquires { get; private set; }
        public int Disposals { get; private set; }
        public async ValueTask<IDisposable> AcquireAsync(int maximumPromptCharacters, CancellationToken token)
        {
            Acquires++; await acquire(); token.ThrowIfCancellationRequested();
            return new EntryContextLease(() => { Disposals++; release(); });
        }
        private sealed class EntryContextLease(Action release) : IDisposable { public void Dispose() => release(); }
    }

    private sealed class EntryContextTools(bool durable) : IDeveloperToolExecutor
    {
        public RecordingTools Inner { get; } = new() { DurableStepsEnabled = durable };
        public DeveloperToolSession? Session { get; private set; }
        public Func<string, Task>? OnBoundary { get; set; }
        public int CloseCalls { get; set; }
        private Task InvokeAsync(string boundary) => OnBoundary?.Invoke(boundary) ?? Task.CompletedTask;
        public async Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken token)
        { Session = await Inner.OpenAsync(context, token); await InvokeAsync("open"); return Session; }
        public async Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession session, CancellationToken token)
        { var value = await Inner.LoadStepsAsync(session, token); await InvokeAsync("load"); return value; }
        public async Task<DeveloperSessionStepSnapshot> PrepareStepAsync(DeveloperToolSession session, DeveloperSessionStepDefinition definition, CancellationToken token)
        { var value = await Inner.PrepareStepAsync(session, definition, token); await InvokeAsync("prepare"); return value; }
        public async Task<DeveloperSessionStepSnapshot> CompleteStepAsync(DeveloperToolSession session, DeveloperSessionStepCompletion completion, CancellationToken token)
        { var value = await Inner.CompleteStepAsync(session, completion, token); await InvokeAsync("complete"); return value; }
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken token) => ExecuteAsync(session, action, null, token);
        public async Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? operation, CancellationToken token)
        { var value = await Inner.ExecuteAsync(session, action, operation, token); await InvokeAsync("execute"); return value; }
        public Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken token) => Inner.CreatePatchAsync(session, summary, token);
        public Task MarkAbortedAsync(DeveloperToolSession session, string reason, CancellationToken token) => Inner.MarkAbortedAsync(session, reason, token);
        public Task CloseAsync(DeveloperToolSession session, CancellationToken token)
        { Assert.False(token.CanBeCanceled); CloseCalls++; return Inner.CloseAsync(session, token); }
    }

    private sealed class EntryContextMemory : IConversationMemory
    {
        public List<ConversationEntry> Added { get; } = [];
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token)
        { Added.Add(entry); return Task.FromResult(entry); }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, CancellationToken token) => Task.FromResult<IReadOnlyList<ConversationEntry>>(EntryContextHistory());
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, long after, int limit, CancellationToken token) => GetAsync(owner, id, token);
    }
}
