using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private const string FreshPatchDriftMessage = "Developer runner completion patch changed during physical cleanup.";
    private const string FreshPatchNullMessage = "Developer tool executor returned a null completion patch.";
    private static readonly string[] FreshPatchModes = ["local", "durable", "finish-replay"];

    public static IEnumerable<object[]> FreshPatchMutationCases() =>
        from mode in FreshPatchModes
        from mutation in RecoveredPatchOwnershipFixture.Mutations
        select new object[] { mode, mutation };

    public static IEnumerable<object[]> FreshPatchFailureCases() =>
        from mode in FreshPatchModes
        from boundary in new[] { "create", "close" }
        from failure in new[] { "io", "invalid", "durable", "cancel" }
        select new object[] { mode, boundary, failure };

    [Theory]
    [MemberData(nameof(FreshPatchMutationCases))]
    public async Task FreshPatchOwnership_CleanupCannotRewriteAnyReturnedField(string mode, string mutation)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        scenario.Tools.OnClose = () =>
        {
            RecoveredPatchOwnershipFixture.Mutate(scenario.Tools.Patch, mutation);
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() => scenario.RunAsync());
        Assert.Equal(FreshPatchDriftMessage, error.Message);
        Assert.DoesNotContain(RecoveredPatchOwnershipFixture.Sentinel, error.ToString());
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("durable")]
    [InlineData("finish-replay")]
    public async Task FreshPatchOwnership_ReturnIsDetachedInBothDirectionsAfterCleanup(string mode)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        var source = scenario.Tools.Patch;
        var expected = DeveloperSessionCompletionArtifactProtocol.Create(source);
        var actual = await scenario.RunAsync();
        RecoveredPatchOwnershipFixture.AssertDetached(expected, source, actual);
        foreach (var field in RecoveredPatchOwnershipFixture.Mutations)
        {
            RecoveredPatchOwnershipFixture.Mutate(source, field);
            Assert.Equal(expected, DeveloperSessionCompletionArtifactProtocol.Create(actual));
            RecoveredPatchOwnershipFixture.Restore(source, DeveloperSessionCompletionArtifactProtocol.Deserialize(expected));
            RecoveredPatchOwnershipFixture.Mutate(actual, field);
            Assert.Equal(expected, DeveloperSessionCompletionArtifactProtocol.Create(source));
            RecoveredPatchOwnershipFixture.Restore(actual, DeveloperSessionCompletionArtifactProtocol.Deserialize(expected));
        }
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("durable")]
    [InlineData("finish-replay")]
    public async Task FreshPatchOwnership_EqualGraphReplacementDuringCleanupIsAllowedButNotAliased(string mode)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        var source = scenario.Tools.Patch;
        var expected = DeveloperSessionCompletionArtifactProtocol.Create(source);
        scenario.Tools.OnClose = () =>
        {
            RecoveredPatchOwnershipFixture.Restore(source, DeveloperSessionCompletionArtifactProtocol.Deserialize(expected));
            return Task.CompletedTask;
        };
        var actual = await scenario.RunAsync();
        RecoveredPatchOwnershipFixture.AssertDetached(expected, source, actual);
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local", false)]
    [InlineData("durable", false)]
    [InlineData("finish-replay", false)]
    [InlineData("local", true)]
    [InlineData("durable", true)]
    [InlineData("finish-replay", true)]
    public async Task FreshPatchOwnership_CleanupAwaitChecksMutationAndStillDetachesUnchangedControl(string mode, bool mutate)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        var expected = DeveloperSessionCompletionArtifactProtocol.Create(scenario.Tools.Patch);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Tools.OnClose = () =>
        {
            entered.SetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        var run = scenario.RunAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(run.IsCompleted);
            if (mutate) scenario.Tools.Patch.Changes[0].NewContent = RecoveredPatchOwnershipFixture.Sentinel;
        }
        finally { release.TrySetResult(); }
        if (mutate)
        {
            var error = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(FreshPatchDriftMessage, error.Message);
        }
        else RecoveredPatchOwnershipFixture.AssertDetached(expected, scenario.Tools.Patch, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local", false)]
    [InlineData("durable", false)]
    [InlineData("finish-replay", false)]
    [InlineData("local", true)]
    [InlineData("durable", true)]
    [InlineData("finish-replay", true)]
    public async Task FreshPatchOwnership_ExactUtf16IsPreservedAndJsonCollisionCannotHideDrift(string mode, bool mutate)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        var source = scenario.Tools.Patch;
        source.Summary = "exact\r\n e\u0301 \uD800";
        source.Changes[0].NewContent = "unpaired\uDC00\r\n";
        var expected = OrchestrationArtifactSnapshot.CapturePatch(source);
        var before = JsonSerializer.Serialize(source);
        if (mutate) scenario.Tools.OnClose = () =>
        {
            source.Summary = "exact\r\n e\u0301 \uD801";
            Assert.Equal(before, JsonSerializer.Serialize(source));
            return Task.CompletedTask;
        };
        if (mutate)
        {
            var error = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() => scenario.RunAsync());
            Assert.Equal(FreshPatchDriftMessage, error.Message);
        }
        else
        {
            var actual = await scenario.RunAsync();
            Assert.True(OrchestrationArtifactSnapshot.SamePatch(expected, actual));
            Assert.NotSame(source, actual);
            Assert.NotSame(source.Changes[0], actual.Changes[0]);
        }
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local", "create")]
    [InlineData("durable", "create")]
    [InlineData("finish-replay", "create")]
    [InlineData("local", "close")]
    [InlineData("durable", "close")]
    [InlineData("finish-replay", "close")]
    public async Task FreshPatchOwnership_SilentCancellationWinsOverResultDriftOrNull(string mode, string boundary)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        using var cancellation = new CancellationTokenSource();
        Task Cancel()
        {
            scenario.Tools.Patch.Changes = null!;
            scenario.Tools.ReturnNull = true;
            cancellation.Cancel();
            return Task.CompletedTask;
        }
        if (boundary == "create") scenario.Tools.OnCreate = Cancel;
        else scenario.Tools.OnClose = Cancel;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scenario.RunAsync(cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [MemberData(nameof(FreshPatchFailureCases))]
    public async Task FreshPatchOwnership_ThrowingCallbacksKeepPrimaryIdentity(string mode, string boundary, string failure)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        var primary = FreshPatchFailure(failure);
        Task Fail()
        {
            scenario.Tools.Patch.Changes.Clear();
            throw primary;
        }
        if (boundary == "create") scenario.Tools.OnCreate = Fail;
        else scenario.Tools.OnClose = Fail;
        Assert.Same(primary, await Record.ExceptionAsync(() => scenario.RunAsync()));
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("durable")]
    [InlineData("finish-replay")]
    public async Task FreshPatchOwnership_NullResultFailsClosedAndCleanupCannotRepairIt(string mode)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        scenario.Tools.ReturnNull = true;
        scenario.Tools.OnClose = () => { scenario.Tools.ReturnNull = false; return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() => scenario.RunAsync());
        Assert.Equal(FreshPatchNullMessage, error.Message);
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("durable")]
    [InlineData("finish-replay")]
    public async Task FreshPatchOwnership_NullResultAndCleanupFailureRemainOrdered(string mode)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        var cleanup = new IOException("cleanup failed");
        scenario.Tools.ReturnNull = true;
        scenario.Tools.OnClose = () => throw cleanup;
        var error = await Assert.ThrowsAsync<AggregateException>(() => scenario.RunAsync());
        Assert.Collection(error.InnerExceptions,
            e => Assert.Equal(FreshPatchNullMessage, Assert.IsType<DeveloperSessionCompletionArtifactIntegrityException>(e).Message),
            e => Assert.Same(cleanup, e));
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("durable")]
    [InlineData("finish-replay")]
    public async Task FreshPatchOwnership_CreateFailureAndCleanupDriftDoNotMaskAggregateOrdering(string mode)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        var primary = new DeveloperSessionCompletionArtifactIntegrityException("existing producer failure");
        var cleanup = new IOException("existing cleanup failure");
        scenario.Tools.OnCreate = () => throw primary;
        scenario.Tools.OnClose = () => { scenario.Tools.Patch.Changes.Clear(); throw cleanup; };
        var error = await Assert.ThrowsAsync<AggregateException>(() => scenario.RunAsync());
        Assert.Collection(error.InnerExceptions, e => Assert.Same(primary, e), e => Assert.Same(cleanup, e));
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("durable")]
    public async Task FreshPatchOwnership_FinishActionIntegrityStillPrecedesCleanupResultDrift(string mode)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        scenario.Tools.OnClose = () =>
        {
            scenario.Finish.Summary = "changed finish";
            scenario.Tools.Patch.Changes.Clear();
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => scenario.RunAsync());
        Assert.Equal("Developer runner action changed after model admission.", error.Message);
        AssertFreshPatchCalls(scenario);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("durable")]
    [InlineData("finish-replay")]
    public async Task FreshPatchOwnership_CaptureDoesNotNormalizeOrRepairExistingProducerFields(string mode)
    {
        var scenario = await PrepareFreshPatchScenarioAsync(mode);
        var source = scenario.Tools.Patch;
        // Fresh non-null patches retain their existing validation boundaries. This custody layer
        // must not invent authority, normalize strings, or turn malformed metadata into valid data.
        source.AuthorRole = "";
        source.Summary = "  exact\r\n e\u0301  ";
        source.Changes[0].UnifiedDiff = null!;
        var expected = OrchestrationArtifactSnapshot.CapturePatch(source);
        var actual = await scenario.RunAsync();
        Assert.True(OrchestrationArtifactSnapshot.SamePatch(expected, actual));
        Assert.NotSame(source, actual);
        Assert.Throws<DeveloperSessionCompletionArtifactIntegrityException>(() => DeveloperSessionCompletionArtifactProtocol.Create(actual));
        AssertFreshPatchCalls(scenario);
    }

    private static Exception FreshPatchFailure(string kind) => kind switch
    {
        "io" => new IOException("producer IO failure"),
        "invalid" => new InvalidOperationException("producer failure is not a tool correction"),
        "durable" => new DeveloperSessionStepIntegrityException("producer integrity failure"),
        "cancel" => new OperationCanceledException("producer cancellation"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static async Task<FreshPatchScenario> PrepareFreshPatchScenarioAsync(string mode)
    {
        var tools = new FreshPatchOwnershipTools(mode != "local");
        var context = mode == "local" ? CreateContext() : CreateDurableContext();
        var finish = new FinishAction { Summary = "fresh exact\r\n完成 e\u0301" };
        var sequence = new DeveloperAction[]
        {
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "created\n" }] },
            new BuildAction(), new TestAction(), new GetDiffAction(), finish
        };
        string? completedPayload = null;
        if (mode == "finish-replay")
        {
            var seedFailure = new IOException("patch producer unavailable after accepted Finish");
            tools.OnCreate = () => throw seedFailure;
            var seedClient = new QueueJsonClient(sequence);
            var seed = new DeveloperAgent(seedClient, new AgentOptions(), tools);
            Assert.Same(seedFailure, await Record.ExceptionAsync(() => seed.RunSessionAsync(
                context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None)));
            Assert.Equal(5, seedClient.Calls);
            completedPayload = JsonSerializer.Serialize(tools.Inner.GetCompletionForTest(5));
            tools.OnCreate = null;
            tools.RestoreWorkspace = true;
            tools.CreateCalls = 0;
            tools.CloseCalls = 0;
            tools.PrepareCalls = 0;
            tools.CompleteCalls = 0;
        }
        return new FreshPatchScenario(mode, context, tools,
            new QueueJsonClient(mode == "finish-replay" ? [] : sequence), finish, completedPayload);
    }

    private static void AssertFreshPatchCalls(FreshPatchScenario scenario)
    {
        Assert.Equal(scenario.Mode == "finish-replay" ? 0 : 5, scenario.Client.Calls);
        Assert.Equal(1, scenario.Tools.CreateCalls);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
        if (scenario.Mode == "finish-replay")
        {
            Assert.Equal(0, scenario.Tools.PrepareCalls);
            Assert.Equal(0, scenario.Tools.CompleteCalls);
            Assert.Equal(scenario.CompletedPayload, JsonSerializer.Serialize(scenario.Tools.Inner.GetCompletionForTest(5)));
        }
        else if (scenario.Mode == "durable")
        {
            var completion = scenario.Tools.Inner.GetCompletionForTest(5);
            Assert.Equal(scenario.Tools.AcceptedFinishPayload, completion.ActionPayload);
            Assert.Equal(DeveloperSessionStepPayloadLimits.ComputeSha256(completion.ActionPayload), completion.ActionHash);
            Assert.Equal(5, scenario.Tools.PrepareCalls);
            Assert.Equal(5, scenario.Tools.CompleteCalls);
        }
    }

    private sealed record FreshPatchScenario(string Mode, DeveloperContext Context, FreshPatchOwnershipTools Tools,
        QueueJsonClient Client, FinishAction Finish, string? CompletedPayload)
    {
        internal Task<CodePatch> RunAsync(CancellationToken token = default) =>
            new DeveloperAgent(Client, new AgentOptions(), Tools).RunSessionAsync(
                Context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, token);
    }

    private sealed class FreshPatchOwnershipTools(bool durable) : IDeveloperToolExecutor
    {
        internal RecordingTools Inner { get; } = new() { DurableStepsEnabled = durable };
        internal CodePatch Patch { get; } = RecoveredPatchOwnershipFixture.Create("step");
        internal Func<Task>? OnCreate { get; set; }
        internal Func<Task>? OnClose { get; set; }
        internal bool ReturnNull { get; set; }
        internal bool RestoreWorkspace { get; set; }
        private DeveloperToolSession? previousSession;
        internal int CreateCalls { get; set; }
        internal int CloseCalls { get; set; }
        internal int PrepareCalls { get; set; }
        internal int CompleteCalls { get; set; }
        internal string? AcceptedFinishPayload { get; private set; }
        public async Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken token)
        {
            var session = await Inner.OpenAsync(context, token);
            // A takeover retains the already edited physical workspace, unlike RecordingTools'
            // default empty fake session. Rehydrate the exact seed changes without editing receipts.
            if (RestoreWorkspace)
                foreach (var change in previousSession!.Changes.Values)
                    session.Changes.Add(change.FilePath, OrchestrationArtifactSnapshot.CaptureFile(change));
            previousSession = session;
            return session;
        }
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession session, CancellationToken token) => Inner.LoadStepsAsync(session, token);
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(DeveloperToolSession session, DeveloperSessionStepDefinition definition, CancellationToken token)
        { PrepareCalls++; return Inner.PrepareStepAsync(session, definition, token); }
        public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(DeveloperToolSession session, DeveloperSessionStepCompletion completion, CancellationToken token)
        {
            CompleteCalls++;
            if (completion.RoundNo == 5) AcceptedFinishPayload = completion.ActionPayload;
            return Inner.CompleteStepAsync(session, completion, token);
        }
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken token) => Inner.ExecuteAsync(session, action, token);
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? operation, CancellationToken token) => Inner.ExecuteAsync(session, action, operation, token);
        public async Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken token)
        {
            CreateCalls++;
            if (OnCreate is not null) await OnCreate();
            return ReturnNull ? null! : Patch;
        }
        public Task MarkAbortedAsync(DeveloperToolSession session, string reason, CancellationToken token) => Inner.MarkAbortedAsync(session, reason, token);
        public async Task CloseAsync(DeveloperToolSession session, CancellationToken token)
        {
            Assert.False(token.CanBeCanceled);
            CloseCalls++;
            await Inner.CloseAsync(session, token);
            if (OnClose is not null) await OnClose();
        }
    }
}
