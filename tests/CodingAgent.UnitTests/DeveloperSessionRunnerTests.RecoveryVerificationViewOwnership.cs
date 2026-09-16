using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private static readonly string[] RecoveryViewPhases = ["cursor", "reconstructed"];
    public static IEnumerable<object[]> RecoveryViewChangeCases() =>
        from phase in RecoveryViewPhases from mutation in VerificationViewFields.Concat(VerificationViewShapes)
        select new object[] { phase, mutation };

    [Theory]
    [MemberData(nameof(RecoveryViewChangeCases))]
    public async Task RecoveryViewOwnership_GetDiffCannotRewriteRetainedChanges(string phase, string mutation)
    {
        var scenario = await RecoveryViewScenario.CreateAsync(phase, "GetDiff");
        scenario.Tools.PrefillChanges = phase == "cursor";
        scenario.Callback = () => MutateVerificationChanges(scenario.Tools.Session!, mutation);
        AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
        AssertRecoveryViewStopped(scenario);
    }

    [Fact]
    public async Task RecoveryViewOwnership_CursorEmptyMapCannotGainUnverifiedChanges()
    {
        var scenario = await RecoveryViewScenario.CreateAsync("cursor", "GetDiff");
        scenario.Callback = () =>
        {
            Assert.Empty(scenario.Tools.Session!.Changes);
            scenario.Tools.Session.Changes.Add("src/Injected.cs", new FilePatch { FilePath = "src/Injected.cs", NewContent = VerificationViewSentinel });
        };
        AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
        AssertRecoveryViewStopped(scenario);
    }

    public static IEnumerable<object[]> RecoveryViewSnapshotCases() =>
        from phase in RecoveryViewPhases from action in VerificationViewActions
        from mutation in new[] { "different", "null", "empty", "case" } select new object[] { phase, action, mutation };

    [Theory]
    [MemberData(nameof(RecoveryViewSnapshotCases))]
    public async Task RecoveryViewOwnership_RejectsChangedSnapshotAtExactVerifierBoundary(string phase, string action, string mutation)
    {
        var scenario = await RecoveryViewScenario.CreateAsync(phase, action);
        scenario.Callback = () => scenario.Tools.Session!.ExpectedWorkspaceSnapshotSha256 = mutation switch
        {
            "different" => new string('b', 64), "null" => null, "empty" => string.Empty,
            "case" => scenario.Tools.Session.ExpectedWorkspaceSnapshotSha256!.ToUpperInvariant(),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
        AssertRecoveryViewStopped(scenario);
    }

    public static IEnumerable<object[]> RecoveryViewBoundaryCases() =>
        from phase in RecoveryViewPhases from action in VerificationViewActions select new object[] { phase, action };

    [Theory]
    [MemberData(nameof(RecoveryViewBoundaryCases))]
    public async Task RecoveryViewOwnership_EquivalentViewsResumeAcceptedV6FinishWithoutLlm(string phase, string action)
    {
        var scenario = await RecoveryViewScenario.CreateAsync(phase, action);
        scenario.Tools.PrefillChanges = true;
        scenario.Callback = () =>
        {
            var session = scenario.Tools.Session!;
            session.ExpectedWorkspaceSnapshotSha256 = new string(session.ExpectedWorkspaceSnapshotSha256!.ToCharArray());
            ReplaceVerificationChanges(session);
        };
        AssertRecoveryViewSuccess(scenario, await scenario.RunAsync());
        Assert.Equal(1, scenario.CallbackCalls);
    }

    public static IEnumerable<object[]> RecoveryViewStickyCases() =>
        from phase in RecoveryViewPhases from action in VerificationViewActions from restore in new[] { false, true }
        select new object[] { phase, action, restore };

    [Theory]
    [MemberData(nameof(RecoveryViewStickyCases))]
    public async Task RecoveryViewOwnership_RealOwnedSnapshotCategoryAndStickyLossRemain(string phase, string action, bool restore)
    {
        var scenario = await RecoveryViewScenario.CreateAsync(phase, action);
        scenario.Tools.BindSnapshot = true;
        scenario.Callback = () =>
        {
            var session = scenario.Tools.Session!;
            var original = session.ExpectedWorkspaceSnapshotSha256;
            session.ExpectedWorkspaceSnapshotSha256 = new string('b', 64);
            if (restore)
            {
                Assert.Throws<DeveloperToolWorkspaceSnapshotIntegrityException>(() => session.VerificationWorkspaceSnapshotSha256);
                session.ExpectedWorkspaceSnapshotSha256 = original;
            }
        };
        var error = await Assert.ThrowsAsync<DeveloperToolWorkspaceSnapshotIntegrityException>(scenario.RunAsync);
        Assert.Equal("Developer tool session workspace-snapshot integrity was lost; verification is fail-closed.", error.Message);
        AssertRecoveryViewStopped(scenario);
    }

    public static IEnumerable<object[]> RecoveryViewCancellationCases() =>
        from phase in RecoveryViewPhases from action in VerificationViewActions from drift in new[] { false, true }
        select new object[] { phase, action, drift };

    [Theory]
    [MemberData(nameof(RecoveryViewCancellationCases))]
    public async Task RecoveryViewOwnership_SilentVerifierCancellationStopsImmediatelyBeforeDrift(string phase, string action, bool drift)
    {
        using var cancellation = new CancellationTokenSource();
        var scenario = await RecoveryViewScenario.CreateAsync(phase, action);
        scenario.Token = cancellation.Token;
        scenario.Callback = () =>
        {
            if (drift) scenario.Tools.Session!.ExpectedWorkspaceSnapshotSha256 = new string('b', 64);
            cancellation.Cancel();
        };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(scenario.RunAsync);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertRecoveryViewStopped(scenario);
    }

    public static IEnumerable<object[]> RecoveryViewFailureCases() =>
        from phase in RecoveryViewPhases from action in VerificationViewActions
        from failure in new[] { "io", "invalid", "durable", "cancel" } select new object[] { phase, action, failure };

    [Theory]
    [MemberData(nameof(RecoveryViewFailureCases))]
    public async Task RecoveryViewOwnership_ThrownVerifierPrimaryRetainsIdentity(string phase, string action, string failure)
    {
        var scenario = await RecoveryViewScenario.CreateAsync(phase, action);
        var primary = ObservationFailure(failure);
        scenario.Callback = () => { scenario.Tools.Session!.ExpectedWorkspaceSnapshotSha256 = new string('b', 64); throw primary; };
        Assert.Same(primary, await Record.ExceptionAsync(scenario.RunAsync));
        AssertRecoveryViewStopped(scenario);
    }

    [Theory]
    [InlineData("cursor", false)]
    [InlineData("cursor", true)]
    [InlineData("reconstructed", false)]
    [InlineData("reconstructed", true)]
    public async Task RecoveryViewOwnership_OrderedPrimaryAndCleanupAggregation(string phase, bool thrown)
    {
        var scenario = await RecoveryViewScenario.CreateAsync(phase, "GetDiff");
        scenario.Tools.PrefillChanges = true;
        var primary = new IOException("verification failed");
        var cleanup = new IOException("cleanup failed");
        scenario.Tools.Inner.CloseException = cleanup;
        scenario.Callback = () => { MutateVerificationChanges(scenario.Tools.Session!, "Reason"); if (thrown) throw primary; };
        var error = await Assert.ThrowsAsync<AggregateException>(scenario.RunAsync);
        Assert.Equal(2, error.InnerExceptions.Count);
        if (thrown) Assert.Same(primary, error.InnerExceptions[0]);
        else AssertVerificationViewDrift(Assert.IsType<DeveloperSessionStepIntegrityException>(error.InnerExceptions[0]));
        Assert.Same(cleanup, error.InnerExceptions[1]);
        AssertRecoveryViewStopped(scenario);
    }

    [Theory]
    [InlineData("cursor", true)]
    [InlineData("cursor", false)]
    [InlineData("reconstructed", true)]
    [InlineData("reconstructed", false)]
    public async Task RecoveryViewOwnership_InFlightSynchronousVerifierRendezvous(string phase, bool mutate)
    {
        var scenario = await RecoveryViewScenario.CreateAsync(phase, "GetDiff");
        scenario.Tools.PrefillChanges = true;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        scenario.Callback = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(10))); };
        var run = Task.Run(scenario.RunAsync);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(run.IsCompleted);
            if (mutate) MutateVerificationChanges(scenario.Tools.Session!, "Reason");
        }
        finally { release.Set(); }
        if (mutate)
        {
            AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(
                () => run.WaitAsync(TimeSpan.FromSeconds(10))));
            AssertRecoveryViewStopped(scenario);
        }
        else AssertRecoveryViewSuccess(scenario, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task RecoveryViewOwnership_SequentialReplayMayLegitimatelyAdvanceWorkspaceSnapshot()
    {
        var scenario = await RecoveryViewScenario.CreateAsync("reconstructed", "GetDiff", twoGenerations: true);
        AssertRecoveryViewSuccess(scenario, await scenario.RunAsync());
        Assert.Equal(new string('b', 64), scenario.Tools.Session!.ExpectedWorkspaceSnapshotSha256);
        Assert.Equal(2, scenario.Tools.ReplayCalls);
        Assert.Equal(12, scenario.VerifyCalls);
    }

    private static void AssertRecoveryViewStopped(RecoveryViewScenario scenario)
    {
        Assert.Equal(1, scenario.CallbackCalls);
        Assert.Equal(scenario.TargetVerify, scenario.VerifyCalls);
        Assert.Equal(scenario.Phase == "cursor" ? 0 : 1, scenario.Tools.ReplayCalls);
        Assert.Equal(0, scenario.Tools.CreateCalls);
        Assert.Empty(scenario.Reporter.Events);
        AssertRecoveryViewJournalUnchanged(scenario);
    }

    private static void AssertRecoveryViewSuccess(RecoveryViewScenario scenario, CodePatch patch)
    {
        Assert.Equal("recovered verification views", patch.Summary);
        Assert.Equal(2, patch.Changes.Count);
        Assert.All(patch.Changes, change => Assert.DoesNotContain(VerificationViewSentinel, JsonSerializer.Serialize(change), StringComparison.Ordinal));
        Assert.Equal(scenario.TwoGenerations ? 12 : 6, scenario.VerifyCalls);
        Assert.Equal(scenario.TwoGenerations ? 2 : 1, scenario.Tools.ReplayCalls);
        Assert.Equal(1, scenario.Tools.CreateCalls);
        Assert.Single(scenario.Reporter.Events, x => x.EventType == "developer.finish.resume");
        AssertRecoveryViewJournalUnchanged(scenario);
    }

    private static void AssertRecoveryViewJournalUnchanged(RecoveryViewScenario scenario)
    {
        Assert.Equal(0, scenario.Client.Calls);
        Assert.Equal(0, scenario.Tools.PrepareCalls);
        Assert.Equal(0, scenario.Tools.CompleteCalls);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
        Assert.Equal(scenario.AcceptedCompletions, Enumerable.Range(1, scenario.AcceptedCompletions.Length)
            .Select(round => JsonSerializer.Serialize(scenario.Tools.Inner.GetCompletionForTest(round))).ToArray());
    }

    private sealed class RecoveryViewScenario
    {
        public required RecoveryViewTools Tools { get; init; }
        public required ObservationAuthenticator Authenticator { get; init; }
        public required DeveloperContext Context { get; init; }
        public QueueJsonClient Client { get; } = new([]);
        public AdmissionProgressReporter Reporter { get; } = new(_ => Task.CompletedTask);
        public required string Phase { get; init; }
        public required int TargetVerify { get; init; }
        public required int SeedVerifications { get; init; }
        public required string[] AcceptedCompletions { get; init; }
        public bool TwoGenerations { get; init; }
        public Action? Callback { get; set; }
        public int CallbackCalls { get; private set; }
        public int VerifyCalls => Authenticator.VerifyCalls - SeedVerifications;
        public CancellationToken Token { get; set; }
        public Task<CodePatch> RunAsync() => new DeveloperAgent(Client, AuthenticatedFinishOptions(), Tools,
            conversationMemory: null, promptMemoryGate: null, Authenticator).RunSessionAsync(
                Context, Guid.NewGuid(), Reporter, Token);
        public static async Task<RecoveryViewScenario> CreateAsync(string phase, string action, bool twoGenerations = false)
        {
            var tools = new RecoveryViewTools();
            var auth = new ObservationAuthenticator();
            ConfigureAuthenticatedReceipts(tools.Inner, auth);
            var first = new TextEdit { FilePath = "src/First.cs", Operation = PatchOperation.Create, Replacement = "public class First {}", Reason = "first reason" };
            var second = new TextEdit { FilePath = "src/Second.cs", Operation = PatchOperation.Create, Replacement = "public class Second {}", Reason = "second reason" };
            DeveloperAction[] actions = twoGenerations
                ? [new ApplyTextEditsAction { Edits = [first] }, new BuildAction(), new TestAction(), new GetDiffAction(),
                   new ApplyTextEditsAction { Edits = [second] }, new BuildAction(), new TestAction(), new GetDiffAction(), new FinishAction { Summary = "recovered verification views" }]
                : [new ApplyTextEditsAction { Edits = [first, second] }, new BuildAction(), new TestAction(), new GetDiffAction(), new FinishAction { Summary = "recovered verification views" }];
            if (twoGenerations) tools.Inner.WorkspaceSnapshotFactory = (_, value) => value is ApplyTextEditsAction edit
                ? new string(edit.Edits[0].FilePath == "src/First.cs" ? 'a' : 'b', 64) : null;
            var seedFailure = new IOException("patch provider unavailable after accepted Finish");
            tools.CreateFailure = seedFailure;
            var context = CreateDurableContext();
            var client = new QueueJsonClient(actions);
            var seed = new DeveloperAgent(client, AuthenticatedFinishOptions(), tools, null, null, auth);
            Assert.Same(seedFailure, await Record.ExceptionAsync(() => seed.RunSessionAsync(
                context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None)));
            Assert.Equal(actions.Length, client.Calls);
            tools.BaselineChanges = tools.Session!.Changes.Select(pair => KeyValuePair.Create(pair.Key, (FilePatch)CloneObservationValue(pair.Value)!)).ToArray();
            tools.CreateFailure = null;
            tools.ReplayCalls = tools.CreateCalls = tools.CloseCalls = tools.PrepareCalls = tools.CompleteCalls = 0;
            tools.Inner.Actions.Clear();
            var scenario = new RecoveryViewScenario
            {
                Tools = tools, Authenticator = auth, Context = context, Phase = phase, TwoGenerations = twoGenerations,
                SeedVerifications = auth.VerifyCalls,
                TargetVerify = (phase == "cursor" ? 0 : 3) + (action switch { "Build" => 1, "Test" => 2, "GetDiff" => 3, _ => throw new ArgumentOutOfRangeException(nameof(action)) }),
                AcceptedCompletions = Enumerable.Range(1, actions.Length).Select(round => JsonSerializer.Serialize(tools.Inner.GetCompletionForTest(round))).ToArray()
            };
            auth.OnVerify = () =>
            {
                if (scenario.VerifyCalls != scenario.TargetVerify || scenario.CallbackCalls != 0 || scenario.Callback is null) return;
                scenario.CallbackCalls++;
                scenario.Callback();
            };
            return scenario;
        }
    }

    private sealed class RecoveryViewTools : IDeveloperToolExecutor
    {
        public RecordingTools Inner { get; } = new() { DurableStepsEnabled = true };
        public DeveloperToolSession? Session { get; private set; }
        public KeyValuePair<string, FilePatch>[] BaselineChanges { get; set; } = [];
        public bool PrefillChanges { get; set; }
        public bool BindSnapshot { get; set; }
        public Exception? CreateFailure { get; set; }
        public int ReplayCalls { get; set; }
        public int PrepareCalls { get; set; }
        public int CompleteCalls { get; set; }
        public int CreateCalls { get; set; }
        public int CloseCalls { get; set; }
        public async Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken token)
        {
            Session = await Inner.OpenAsync(context, token);
            // Alternative executors may expose retained views on takeover; not a real canonical store.
            if (PrefillChanges) foreach (var pair in BaselineChanges) Session.Changes.Add(pair.Key, (FilePatch)CloneObservationValue(pair.Value)!);
            if (BindSnapshot) Session.WorkspaceSnapshotState.ObserveView(Session.ExpectedWorkspaceSnapshotSha256);
            return Session;
        }
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession session, CancellationToken token) => Inner.LoadStepsAsync(session, token);
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(DeveloperToolSession session, DeveloperSessionStepDefinition definition, CancellationToken token)
        { PrepareCalls++; return Inner.PrepareStepAsync(session, definition, token); }
        public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(DeveloperToolSession session, DeveloperSessionStepCompletion completion, CancellationToken token)
        { CompleteCalls++; return Inner.CompleteStepAsync(session, completion, token); }
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken token) => ExecuteAsync(session, action, null, token);
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? operation, CancellationToken token)
        { ReplayCalls++; return Inner.ExecuteAsync(session, action, operation, token); }
        public Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken token)
        {
            CreateCalls++;
            if (CreateFailure is not null) throw CreateFailure;
            return Inner.CreatePatchAsync(session, summary, token);
        }
        public Task MarkAbortedAsync(DeveloperToolSession session, string reason, CancellationToken token) => Inner.MarkAbortedAsync(session, reason, token);
        public Task CloseAsync(DeveloperToolSession session, CancellationToken token)
        { CloseCalls++; return Inner.CloseAsync(session, token); }
    }
}
