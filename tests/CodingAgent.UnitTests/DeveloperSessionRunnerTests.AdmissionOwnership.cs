using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private const string AdmissionIntegrityMessage = "Developer runner action changed after model admission.";
    private static readonly string[] AdmissionShapes =
        ["search", "list", "read", "range", "symbol", "references", "inspect", "edit", "diff", "build", "test", "messages", "send", "finish", "abort"];

    public static IEnumerable<object[]> AdmissionMutationCases()
    {
        foreach (var item in DispatchMutationCases().Where(x => (string)x[2] == "model"))
            yield return [item[0], item[1]];
        foreach (var field in new[] { "reason", "after", "limit" }) yield return ["messages", field];
        foreach (var field in new[] { "reason", "content", "recipient" }) yield return ["send", field];
        foreach (var field in new[] { "reason", "summary" }) yield return ["finish", field];
        foreach (var field in new[] { "reason", "message" }) yield return ["abort", field];
    }

    public static IEnumerable<object[]> AdmissionShapeCases() => AdmissionShapes.Select(x => new object[] { x });
    public static IEnumerable<object[]> AdmissionCallbackCases() =>
        from shape in AdmissionShapes from boundary in new[] { "journal", "progress" } select new object[] { shape, boundary };

    [Theory]
    [MemberData(nameof(AdmissionMutationCases))]
    public async Task AdmissionOwnership_RejectsReleaseMutationBeforeDispatchOrCompletion(string shape, string field)
    {
        var source = AdmissionAction(shape);
        var round = shape == "finish" ? 5 : 1;
        var gate = new AdmissionMemoryGate(n => { if (n == round) AdmissionMutate(source, field); });
        var tools = new AdmissionOwnershipTools();
        var memory = new AdmissionConversationMemory();
        var reporter = new RecordingProgressReporter();
        var client = new QueueJsonClient(AdmissionSequence(source));
        var sut = new DeveloperAgent(client, new AgentOptions(), tools, memory, gate);
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        Assert.Equal(AdmissionIntegrityMessage, error.Message);
        Assert.DoesNotContain(DispatchSentinel, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(round, client.Calls);
        Assert.Equal(round, gate.Disposals);
        Assert.Equal(round - 1, tools.Inner.Actions.Count);
        Assert.Equal(round - 1, tools.CompleteCalls);
        Assert.Null(tools.Inner.GetStepForTest(round).Completion);
        Assert.Equal(round - 1, reporter.Events.Count);
        Assert.Equal(0, memory.ActionCalls);
        Assert.Equal(0, tools.CreateCalls);
        Assert.Empty(tools.Inner.AbortReasons);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [MemberData(nameof(AdmissionCallbackCases))]
    public async Task AdmissionOwnership_RejectsJournalOrProgressDriftWithoutChangingPersistedPayload(string shape, string boundary)
    {
        var source = AdmissionAction(shape);
        var payload = DeveloperActionPayloadSerializer.Serialize(source);
        var round = shape == "finish" ? 5 : 1;
        var tools = new AdmissionOwnershipTools();
        if (boundary == "journal") tools.AfterComplete = n => { if (n == round) source.Reason = DispatchSentinel; return Task.CompletedTask; };
        var reporter = new AdmissionProgressReporter(value =>
        {
            if (boundary == "progress" && value.Attempt == round) source.Reason = DispatchSentinel;
            return Task.CompletedTask;
        });
        var client = new QueueJsonClient(AdmissionSequence(source));
        var sut = new DeveloperAgent(client, new AgentOptions(), tools, new AdmissionConversationMemory());
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        Assert.Equal(AdmissionIntegrityMessage, error.Message);
        Assert.Equal(round, client.Calls);
        Assert.Equal(round, tools.CompleteCalls);
        var completion = tools.Inner.GetCompletionForTest(round);
        Assert.Equal(payload, completion.ActionPayload);
        Assert.Equal(DeveloperSessionStepPayloadLimits.ComputeSha256(payload), completion.ActionHash);
        Assert.Equal(boundary == "journal" ? round - 1 : round, reporter.Events.Count);
        Assert.Equal(0, tools.CreateCalls);
        Assert.Empty(tools.Inner.AbortReasons);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [MemberData(nameof(AdmissionShapeCases))]
    public async Task AdmissionOwnership_UnchangedActionsPreserveExactPayloadAndOutcome(string shape)
    {
        var source = AdmissionAction(shape);
        source.Reason = "  原样\r\n\ud800  ";
        var payload = DeveloperActionPayloadSerializer.Serialize(source);
        var round = shape == "finish" ? 5 : 1;
        var gate = new AdmissionMemoryGate(n =>
        {
            if (n == round && source is ApplyTextEditsAction edits)
                edits.Edits = edits.Edits.Select(DispatchCopyEdit).ToList();
        });
        var tools = new AdmissionOwnershipTools();
        var client = new QueueJsonClient(AdmissionSequence(source));
        var sut = new DeveloperAgent(client, new AgentOptions(), tools, new AdmissionConversationMemory(), gate);
        if (source is FinishAction finish)
        {
            var patch = await sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);
            Assert.Equal(finish.Summary, patch.Summary);
            Assert.Equal(1, tools.CreateCalls);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
            Assert.Contains("stop", error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(payload, tools.Inner.GetCompletionForTest(round).ActionPayload);
        Assert.Equal(DeveloperSessionStepPayloadLimits.ComputeSha256(payload), tools.Inner.GetCompletionForTest(round).ActionHash);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Fact]
    public async Task AdmissionOwnership_ReleaseDistinguishesUtf16EvenWhenWireBytesAreEqual()
    {
        var source = AdmissionAction("search");
        source.Reason = "\ud800";
        var payload = DeveloperActionPayloadSerializer.Serialize(source);
        var gate = new AdmissionMemoryGate(_ =>
        {
            source.Reason = "\ud801";
            Assert.Equal(payload, DeveloperActionPayloadSerializer.Serialize(source));
        });
        var tools = new AdmissionOwnershipTools();
        var sut = new DeveloperAgent(new QueueJsonClient(AdmissionSequence(source)), new AgentOptions(), tools, null, gate);
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Equal(AdmissionIntegrityMessage, error.Message);
        Assert.Empty(tools.Inner.Actions);
        Assert.Equal(0, tools.CompleteCalls);
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("over-count")]
    [InlineData("path")]
    [InlineData("query")]
    [InlineData("send")]
    public async Task AdmissionOwnership_ReleaseCannotRepairRejectedActionOrRewriteItsEvidence(string kind)
    {
        DeveloperAction source = kind switch
        {
            "zero" => new ApplyTextEditsAction(),
            "over-count" => new ApplyTextEditsAction { Edits = Enumerable.Repeat<TextEdit>(null!, 51).ToList() },
            "path" => new ReadFileAction { FilePath = "../escape.cs" },
            "query" => new SearchTextAction(),
            _ => new SendTeamMessageAction()
        };
        var payload = DeveloperActionPayloadSerializer.Serialize(source);
        var gate = new AdmissionMemoryGate(n =>
        {
            if (n != 1) return;
            switch (source)
            {
                case ApplyTextEditsAction edits: edits.Edits = ((ApplyTextEditsAction)DispatchAction("edit")).Edits; break;
                case ReadFileAction read: read.FilePath = "src/Calculator.cs"; break;
                case SearchTextAction search: search.Query = "now valid"; break;
                case SendTeamMessageAction send: send.Content = "now valid"; break;
            }
        });
        var tools = new AdmissionOwnershipTools();
        var memory = new AdmissionConversationMemory();
        var client = new QueueJsonClient(AdmissionSequence(source));
        var sut = new DeveloperAgent(client, new AgentOptions(), tools, memory, gate);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Empty(tools.Inner.Actions);
        Assert.Equal(0, memory.ActionCalls);
        Assert.Equal(2, client.Calls);
        var completion = tools.Inner.GetCompletionForTest(1);
        Assert.Equal(payload, completion.ActionPayload);
        Assert.False(completion.ActionCounted);
        Assert.False(JsonSerializer.Deserialize<DeveloperObservation>(completion.ObservationPayload)!.Success);
        if (kind is "zero" or "over-count")
            Assert.Contains("1..50", completion.ObservationPayload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdmissionOwnership_ReleaseCannotShrinkAnOversizedPayloadIntoAdmission()
    {
        var source = new SearchTextAction { Query = new string('x', DeveloperSessionStepPayloadLimits.MaximumActionCharacters) };
        var gate = new AdmissionMemoryGate(_ => source.Query = "valid");
        var tools = new AdmissionOwnershipTools();
        var client = new QueueJsonClient(AdmissionSequence(source));
        var sut = new DeveloperAgent(client, new AgentOptions(), tools, null, gate);
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Equal("Developer execution fingerprint action payload is invalid.", error.Message);
        Assert.Equal(1, client.Calls);
        Assert.Equal(1, gate.Disposals);
        Assert.Empty(tools.Inner.Actions);
        Assert.Equal(0, tools.CompleteCalls);
    }

    [Fact]
    public async Task AdmissionOwnership_ReleaseCannotEvadeRepeatedActionLimit()
    {
        var sources = Enumerable.Range(0, 3).Select(_ => new SearchTextAction { Query = "same" }).ToArray();
        var gate = new AdmissionMemoryGate(n => { if (n == 3) sources[2].Query = "different"; });
        var tools = new AdmissionOwnershipTools();
        var client = new QueueJsonClient([.. sources, new AbortAction { Message = "stop" }]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools, null, gate);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Contains("重复", error.Message, StringComparison.Ordinal);
        Assert.Equal(3, client.Calls);
        Assert.Equal(2, tools.Inner.Actions.Count);
        Assert.Equal(2, tools.CompleteCalls);
        Assert.Equal(["repeated-action-limit"], tools.Inner.AbortReasons);
    }

    [Theory]
    [InlineData("finish-progress")]
    [InlineData("create")]
    [InlineData("close")]
    public async Task AdmissionOwnership_FinishCannotReturnAfterLaterCallbackDrift(string boundary)
    {
        var source = new FinishAction { Summary = "accepted summary" };
        var tools = new AdmissionOwnershipTools();
        if (boundary == "create") tools.AfterCreate = () => { source.Summary = DispatchSentinel; return Task.CompletedTask; };
        if (boundary == "close") tools.AfterClose = () => { source.Summary = DispatchSentinel; return Task.CompletedTask; };
        var reporter = new AdmissionProgressReporter(value =>
        {
            if (boundary == "finish-progress" && value.EventType == "developer.finish") source.Summary = DispatchSentinel;
            return Task.CompletedTask;
        });
        var sut = new DeveloperAgent(new QueueJsonClient(AdmissionSequence(source)), new AgentOptions(), tools);
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        Assert.Equal(AdmissionIntegrityMessage, error.Message);
        Assert.Equal(boundary == "finish-progress" ? 0 : 1, tools.CreateCalls);
        Assert.All(tools.Summaries, x => Assert.Equal("accepted summary", x));
        Assert.Equal(1, tools.CloseCalls);
        Assert.Empty(tools.Inner.AbortReasons);
    }

    [Theory]
    [InlineData("messages", "ok")]
    [InlineData("send", "ok")]
    [InlineData("send", "io")]
    [InlineData("send", "missing")]
    [InlineData("send", "invalid")]
    public async Task AdmissionOwnership_ConversationDriftIsNotJournaledOrModelCorrected(string shape, string failure)
    {
        var source = AdmissionAction(shape);
        var tools = new AdmissionOwnershipTools();
        var memory = new AdmissionConversationMemory
        {
            Callback = () =>
            {
                source.Reason = DispatchSentinel;
                if (failure != "ok") throw DispatchException(failure);
                return Task.CompletedTask;
            }
        };
        var client = new QueueJsonClient(AdmissionSequence(source));
        var sut = new DeveloperAgent(client, new AgentOptions(), tools, memory);
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Equal(AdmissionIntegrityMessage, error.Message);
        Assert.Equal(1, memory.ActionCalls);
        Assert.Equal(1, client.Calls);
        Assert.Equal(0, tools.CompleteCalls);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("missing")]
    [InlineData("invalid")]
    public async Task AdmissionOwnership_UnchangedConversationRecoverableErrorsStillAllowCorrection(string failure)
    {
        var tools = new AdmissionOwnershipTools();
        var memory = new AdmissionConversationMemory { Callback = () => throw DispatchException(failure) };
        var client = new QueueJsonClient(AdmissionSequence(AdmissionAction("send")));
        var sut = new DeveloperAgent(client, new AgentOptions(), tools, memory);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Contains("stop", error.Message, StringComparison.Ordinal);
        Assert.Equal(2, client.Calls);
        Assert.Equal(2, tools.CompleteCalls);
        Assert.Contains("callback-primary", client.Prompts[1], StringComparison.Ordinal);
        Assert.False(JsonSerializer.Deserialize<DeveloperObservation>(tools.Inner.GetCompletionForTest(1).ObservationPayload)!.Success);
    }

    public static IEnumerable<object[]> AdmissionPrimaryCases() =>
        from boundary in new[] { "release", "journal", "progress", "conversation", "create", "close" }
        from failure in new[] { "cancel", "durable", "integrity", "unexpected" }
        select new object[] { boundary, failure };

    [Theory]
    [MemberData(nameof(AdmissionPrimaryCases))]
    public async Task AdmissionOwnership_NonrecoverableCallbackPrimaryIsNotReplacedByDrift(string boundary, string failure)
    {
        var source = AdmissionAction(boundary is "create" or "close" ? "finish" : boundary == "conversation" ? "send" : "search");
        var expected = DispatchException(failure);
        Task Fail() { source.Reason = DispatchSentinel; throw expected; }
        var tools = new AdmissionOwnershipTools();
        if (boundary == "journal") tools.AfterComplete = _ => Fail();
        if (boundary == "create") tools.AfterCreate = Fail;
        if (boundary == "close") tools.AfterClose = Fail;
        var reporter = new AdmissionProgressReporter(_ => boundary == "progress" ? Fail() : Task.CompletedTask);
        var gate = new AdmissionMemoryGate(_ => { if (boundary == "release") Fail(); });
        var memory = new AdmissionConversationMemory { Callback = boundary == "conversation" ? Fail : null };
        var sut = new DeveloperAgent(new QueueJsonClient(AdmissionSequence(source)), new AgentOptions(), tools, memory, gate);
        var actual = await Record.ExceptionAsync(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        Assert.Same(expected, actual);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("journal")]
    [InlineData("progress")]
    [InlineData("conversation")]
    [InlineData("create")]
    [InlineData("close")]
    public async Task AdmissionOwnership_SilentCancellationWinsOverDrift(string boundary)
    {
        using var cts = new CancellationTokenSource();
        var source = AdmissionAction(boundary is "create" or "close" ? "finish" : boundary == "conversation" ? "send" : "search");
        Task Cancel() { source.Reason = DispatchSentinel; cts.Cancel(); return Task.CompletedTask; }
        var tools = new AdmissionOwnershipTools();
        if (boundary == "journal") tools.AfterComplete = _ => Cancel();
        if (boundary == "create") tools.AfterCreate = Cancel;
        if (boundary == "close") tools.AfterClose = Cancel;
        var reporter = new AdmissionProgressReporter(_ => boundary == "progress" ? Cancel() : Task.CompletedTask);
        var gate = new AdmissionMemoryGate(_ => { if (boundary == "release") Cancel(); });
        var memory = new AdmissionConversationMemory { Callback = boundary == "conversation" ? Cancel : null };
        var sut = new DeveloperAgent(new QueueJsonClient(AdmissionSequence(source)), new AgentOptions(), tools, memory, gate);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), reporter, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("progress")]
    public async Task AdmissionOwnership_DriftDuringRealAwaitIsDetectedBeforeContinuation(string boundary)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Wait() { entered.TrySetResult(); return release.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        var source = AdmissionAction("search");
        var tools = new AdmissionOwnershipTools();
        if (boundary == "journal") tools.AfterComplete = _ => Wait();
        var reporter = new AdmissionProgressReporter(_ => boundary == "progress" ? Wait() : Task.CompletedTask);
        var client = new QueueJsonClient(AdmissionSequence(source));
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        var run = sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), reporter, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(run.IsCompleted);
            source.Reason = DispatchSentinel;
        }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(AdmissionIntegrityMessage, error.Message);
        Assert.Equal(1, client.Calls);
        Assert.Equal(1, tools.CloseCalls);
    }

    [Theory]
    [InlineData("oversize")]
    [InlineData("malformed-edits")]
    public async Task AdmissionOwnership_LeaseFailureRetainsPriorityOverDeferredAdmissionFailure(string kind)
    {
        DeveloperAction source = kind == "oversize"
            ? new SearchTextAction { Query = new string('x', DeveloperSessionStepPayloadLimits.MaximumActionCharacters) }
            : new ApplyTextEditsAction { Edits = null! };
        var primary = new IOException("release-primary");
        var gate = new AdmissionMemoryGate(_ => throw primary);
        var tools = new AdmissionOwnershipTools();
        var sut = new DeveloperAgent(new QueueJsonClient([source]), new AgentOptions(), tools, null, gate);
        var actual = await Record.ExceptionAsync(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Same(primary, actual);
        Assert.Equal(1, gate.Disposals);
        Assert.Equal(1, tools.CloseCalls);
        Assert.Equal(0, tools.CompleteCalls);
    }

    [Fact]
    public async Task AdmissionOwnership_IntegrityPrimaryAndCleanupFailureRemainOrdered()
    {
        var source = AdmissionAction("search");
        var cleanup = new IOException("cleanup-primary");
        var gate = new AdmissionMemoryGate(_ => source.Reason = DispatchSentinel);
        var tools = new AdmissionOwnershipTools { AfterClose = () => throw cleanup };
        var sut = new DeveloperAgent(new QueueJsonClient(AdmissionSequence(source)), new AgentOptions(), tools, null, gate);
        var aggregate = await Assert.ThrowsAsync<AggregateException>(() =>
            sut.RunSessionAsync(CreateDurableContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        var first = Assert.IsType<DeveloperSessionStepIntegrityException>(aggregate.InnerExceptions[0]);
        Assert.Equal(AdmissionIntegrityMessage, first.Message);
        Assert.Same(cleanup, aggregate.InnerExceptions[1]);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.Equal(1, tools.CloseCalls);
    }

    private static DeveloperAction AdmissionAction(string shape) => shape switch
    {
        "messages" => new ReadTeamMessagesAction { AfterSequence = 2, Limit = 7, Reason = "read reason" },
        "send" => new SendTeamMessageAction { Content = " message ", RecipientRole = " Reviewer ", Reason = "send reason" },
        "finish" => new FinishAction { Summary = "finished", Reason = "finish reason" },
        "abort" => new AbortAction { Message = "stop", Reason = "abort reason" },
        _ => DispatchAction(shape)
    };

    private static DeveloperAction[] AdmissionSequence(DeveloperAction source) => source is FinishAction
        ? [DispatchAction("edit"), new BuildAction(), new TestAction(), new GetDiffAction(), source]
        : source is AbortAction ? [source] : [source, new AbortAction { Message = "stop" }];

    private static void AdmissionMutate(DeveloperAction action, string field)
    {
        if (field == "reason") { action.Reason = DispatchSentinel; return; }
        switch (action)
        {
            case ReadTeamMessagesAction read: if (field == "after") read.AfterSequence++; else read.Limit++; break;
            case SendTeamMessageAction send: if (field == "content") send.Content = DispatchSentinel; else send.RecipientRole = DispatchSentinel; break;
            case FinishAction finish: finish.Summary = DispatchSentinel; break;
            case AbortAction abort: abort.Message = DispatchSentinel; break;
            default: DispatchMutate(action, field); break;
        }
    }

    private sealed class AdmissionMemoryGate(Action<int> callback) : IAgentPromptMemoryGate
    {
        public int Disposals { get; private set; }
        public ValueTask<IDisposable> AcquireAsync(int maximumPromptCharacters, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IDisposable>(new AdmissionLease(() => callback(++Disposals)));
        private sealed class AdmissionLease(Action dispose) : IDisposable { public void Dispose() => dispose(); }
    }

    private sealed class AdmissionProgressReporter(Func<AgentRunProgress, Task> callback) : IAgentRunProgressReporter
    {
        public List<AgentRunProgress> Events { get; } = [];
        public async ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken)
        { Events.Add(progress); await callback(progress); }
    }

    private sealed class AdmissionConversationMemory : IConversationMemory
    {
        public Func<Task>? Callback { get; init; }
        public int ActionCalls { get; private set; }
        public async Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token)
        {
            ActionCalls++;
            if (Callback is not null) await Callback();
            return entry;
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<ConversationEntry>>([]);
        public async Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, long after, int limit, CancellationToken token)
        {
            ActionCalls++;
            if (Callback is not null) await Callback();
            return [];
        }
    }

    private sealed class AdmissionOwnershipTools : IDeveloperToolExecutor
    {
        public RecordingTools Inner { get; } = new() { DurableStepsEnabled = true };
        public Func<int, Task>? AfterComplete { get; set; }
        public Func<Task>? AfterCreate { get; set; }
        public Func<Task>? AfterClose { get; set; }
        public int CompleteCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public List<string> Summaries { get; } = [];
        public Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken token) => Inner.OpenAsync(context, token);
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession session, CancellationToken token) => Inner.LoadStepsAsync(session, token);
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(DeveloperToolSession session, DeveloperSessionStepDefinition definition, CancellationToken token) => Inner.PrepareStepAsync(session, definition, token);
        public async Task<DeveloperSessionStepSnapshot> CompleteStepAsync(DeveloperToolSession session, DeveloperSessionStepCompletion completion, CancellationToken token)
        {
            CompleteCalls++;
            var result = await Inner.CompleteStepAsync(session, completion, token);
            if (AfterComplete is not null) await AfterComplete(completion.RoundNo);
            return result;
        }
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken token) => Inner.ExecuteAsync(session, action, token);
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? operation, CancellationToken token) => Inner.ExecuteAsync(session, action, operation, token);
        public async Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken token)
        {
            CreateCalls++;
            Summaries.Add(summary);
            var result = await Inner.CreatePatchAsync(session, summary, token);
            if (AfterCreate is not null) await AfterCreate();
            return result;
        }
        public Task MarkAbortedAsync(DeveloperToolSession session, string reason, CancellationToken token) => Inner.MarkAbortedAsync(session, reason, token);
        public async Task CloseAsync(DeveloperToolSession session, CancellationToken token)
        {
            CloseCalls++;
            await Inner.CloseAsync(session, token);
            if (AfterClose is not null) await AfterClose();
        }
    }
}
