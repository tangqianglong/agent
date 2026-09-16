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
    private static readonly (string Mode, string Boundary)[] CompletionViewTargets =
    [
        ("fresh", "complete"), ("fresh", "record-progress"), ("fresh", "finish-progress"),
        ("fresh", "create"), ("fresh", "close"), ("recovered", "finish-progress"),
        ("recovered", "create"), ("recovered", "close")
    ];
    public static IEnumerable<object[]> CompletionViewBoundaryCases() =>
        CompletionViewTargets.Select(x => new object[] { x.Mode, x.Boundary });
    public static IEnumerable<object[]> CompletionViewChangeCases() =>
        from target in CompletionViewTargets from mutation in VerificationViewFields.Concat(VerificationViewShapes)
        select new object[] { target.Mode, target.Boundary, mutation };

    [Theory]
    [MemberData(nameof(CompletionViewChangeCases))]
    public async Task CompletionViewOwnership_RejectsEveryRetainedChangeBeforeContinuation(string mode, string boundary, string mutation)
    {
        var scenario = await CompletionViewScenario.CreateAsync(mode, boundary);
        scenario.Callback = () => { MutateVerificationChanges(scenario.Tools.Session!, mutation); return Task.CompletedTask; };
        AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
        AssertCompletionViewStopped(scenario);
    }

    public static IEnumerable<object[]> CompletionViewSnapshotCases() =>
        from target in CompletionViewTargets from mutation in new[] { "different", "null", "empty", "case" }
        select new object[] { target.Mode, target.Boundary, mutation };

    [Theory]
    [MemberData(nameof(CompletionViewSnapshotCases))]
    public async Task CompletionViewOwnership_RejectsSnapshotDriftAtTerminalBoundary(string mode, string boundary, string mutation)
    {
        var scenario = await CompletionViewScenario.CreateAsync(mode, boundary);
        scenario.Callback = () =>
        {
            var session = scenario.Tools.Session!;
            session.ExpectedWorkspaceSnapshotSha256 = mutation switch
            {
                "different" => new string('b', 64), "null" => null, "empty" => string.Empty,
                "case" => session.ExpectedWorkspaceSnapshotSha256!.ToUpperInvariant(),
                _ => throw new ArgumentOutOfRangeException(nameof(mutation))
            };
            return Task.CompletedTask;
        };
        AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
        AssertCompletionViewStopped(scenario);
    }

    [Theory]
    [MemberData(nameof(CompletionViewBoundaryCases))]
    public async Task CompletionViewOwnership_EqualValuesAndReorderedMapStillFinishV6(string mode, string boundary)
    {
        var scenario = await CompletionViewScenario.CreateAsync(mode, boundary);
        scenario.Callback = () =>
        {
            var session = scenario.Tools.Session!;
            session.ExpectedWorkspaceSnapshotSha256 = new string(session.ExpectedWorkspaceSnapshotSha256!.ToCharArray());
            ReplaceVerificationChanges(session);
            return Task.CompletedTask;
        };
        AssertCompletionViewSuccess(scenario, await scenario.RunAsync());
    }

    public static IEnumerable<object[]> CompletionViewStickyCases() =>
        from target in CompletionViewTargets from restore in new[] { false, true }
        select new object[] { target.Mode, target.Boundary, restore };

    [Theory]
    [MemberData(nameof(CompletionViewStickyCases))]
    public async Task CompletionViewOwnership_PreservesOwnedSnapshotCategoryAndObservedStickyLoss(string mode, string boundary, bool restore)
    {
        var scenario = await CompletionViewScenario.CreateAsync(mode, boundary);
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
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAsync<DeveloperToolWorkspaceSnapshotIntegrityException>(scenario.RunAsync);
        Assert.Equal("Developer tool session workspace-snapshot integrity was lost; verification is fail-closed.", error.Message);
        AssertCompletionViewStopped(scenario);
    }

    public static IEnumerable<object[]> CompletionViewCancellationCases() =>
        from target in CompletionViewTargets from drift in new[] { false, true }
        select new object[] { target.Mode, target.Boundary, drift };

    [Theory]
    [MemberData(nameof(CompletionViewCancellationCases))]
    public async Task CompletionViewOwnership_CancellationWinsWithoutExtraCompletionEffects(string mode, string boundary, bool drift)
    {
        using var cancellation = new CancellationTokenSource();
        var scenario = await CompletionViewScenario.CreateAsync(mode, boundary);
        scenario.Token = cancellation.Token;
        scenario.Callback = () =>
        {
            if (drift) MutateVerificationChanges(scenario.Tools.Session!, "Reason");
            cancellation.Cancel();
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(scenario.RunAsync);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertCompletionViewStopped(scenario);
    }

    public static IEnumerable<object[]> CompletionViewFailureCases() =>
        from target in CompletionViewTargets from failure in new[] { "io", "invalid", "durable", "cancel" }
        select new object[] { target.Mode, target.Boundary, failure };

    [Theory]
    [MemberData(nameof(CompletionViewFailureCases))]
    public async Task CompletionViewOwnership_DirectlyThrownCallbackRetainsPrimaryIdentity(string mode, string boundary, string failure)
    {
        var scenario = await CompletionViewScenario.CreateAsync(mode, boundary);
        var primary = ObservationFailure(failure);
        scenario.Callback = () => { MutateVerificationChanges(scenario.Tools.Session!, "Reason"); throw primary; };
        Assert.Same(primary, await Record.ExceptionAsync(scenario.RunAsync));
        AssertCompletionViewStopped(scenario);
    }

    public static IEnumerable<object[]> CompletionViewCleanupCases() =>
        from target in CompletionViewTargets.Where(x => x.Boundary != "close") from thrown in new[] { false, true }
        select new object[] { target.Mode, target.Boundary, thrown };

    [Theory]
    [MemberData(nameof(CompletionViewCleanupCases))]
    public async Task CompletionViewOwnership_PrimaryAndCleanupRemainOrdered(string mode, string boundary, bool thrown)
    {
        var scenario = await CompletionViewScenario.CreateAsync(mode, boundary);
        var primary = new IOException("completion callback failed");
        var cleanup = new IOException("completion cleanup failed");
        scenario.Tools.Inner.CloseException = cleanup;
        scenario.Callback = () =>
        {
            MutateVerificationChanges(scenario.Tools.Session!, "Reason");
            if (thrown) throw primary;
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAsync<AggregateException>(scenario.RunAsync);
        Assert.Equal(2, error.InnerExceptions.Count);
        if (thrown) Assert.Same(primary, error.InnerExceptions[0]);
        else AssertVerificationViewDrift(Assert.IsType<DeveloperSessionStepIntegrityException>(error.InnerExceptions[0]));
        Assert.Same(cleanup, error.InnerExceptions[1]);
        AssertCompletionViewStopped(scenario);
    }

    public static IEnumerable<object[]> CompletionViewRendezvousCases() =>
        from target in CompletionViewTargets from mutate in new[] { false, true }
        select new object[] { target.Mode, target.Boundary, mutate };

    [Theory]
    [MemberData(nameof(CompletionViewRendezvousCases))]
    public async Task CompletionViewOwnership_AwaitedCallbacksCannotRewriteCompletionViews(string mode, string boundary, bool mutate)
    {
        var scenario = await CompletionViewScenario.CreateAsync(mode, boundary);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Callback = () => { entered.SetResult(); return release.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var run = scenario.RunAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(run.IsCompleted);
            if (mutate) MutateVerificationChanges(scenario.Tools.Session!, "Reason");
        }
        finally { release.TrySetResult(); }
        if (mutate)
        {
            AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(
                () => run.WaitAsync(TimeSpan.FromSeconds(10))));
            AssertCompletionViewStopped(scenario);
        }
        else AssertCompletionViewSuccess(scenario, await run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    public static IEnumerable<object[]> CompletionViewLocalCases() =>
        from boundary in new[] { "record-progress", "finish-progress", "create", "close" }
        from mutate in new[] { false, true } select new object[] { boundary, mutate };

    [Theory]
    [MemberData(nameof(CompletionViewLocalCases))]
    public async Task CompletionViewOwnership_UnboundLocalCompletionAlsoOwnsItsView(string boundary, bool mutate)
    {
        var scenario = await CompletionViewScenario.CreateAsync("local", boundary);
        scenario.Callback = () =>
        {
            Assert.Null(scenario.Tools.Session!.DurableIdentitySha256);
            Assert.Null(scenario.Tools.Session.ExpectedWorkspaceSnapshotSha256);
            if (mutate) MutateVerificationChanges(scenario.Tools.Session, "Reason");
            return Task.CompletedTask;
        };
        if (mutate)
        {
            AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
            AssertCompletionViewStopped(scenario);
        }
        else AssertCompletionViewSuccess(scenario, await scenario.RunAsync());
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("recovered")]
    public async Task CompletionViewOwnership_ExistingReturnedPatchDriftKeepsPriorityDuringClose(string mode)
    {
        var scenario = await CompletionViewScenario.CreateAsync(mode, "close");
        scenario.Tools.AliasPatch = true;
        scenario.Callback = () => { MutateVerificationChanges(scenario.Tools.Session!, "Reason"); return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(scenario.RunAsync);
        Assert.Equal(FreshPatchDriftMessage, error.Message);
        AssertCompletionViewStopped(scenario);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("record-progress")]
    [InlineData("finish-progress")]
    [InlineData("create")]
    [InlineData("close")]
    public async Task CompletionViewOwnership_ExistingAcceptedActionDriftKeepsPriority(string boundary)
    {
        var scenario = await CompletionViewScenario.CreateAsync("fresh", boundary);
        scenario.Callback = () =>
        {
            scenario.Finish.Summary = VerificationViewSentinel;
            MutateVerificationChanges(scenario.Tools.Session!, "Reason");
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync);
        Assert.Equal(AdmissionIntegrityMessage, error.Message);
        AssertCompletionViewStopped(scenario);
    }

    private static void AssertCompletionViewStopped(CompletionViewScenario scenario)
    {
        Assert.Equal(scenario.Boundary is "create" or "close" ? 1 : 0, scenario.Tools.CreateCalls);
        AssertCompletionViewCalls(scenario, stopped: true);
    }

    private static void AssertCompletionViewSuccess(CompletionViewScenario scenario, CodePatch patch)
    {
        Assert.Equal("completion view ownership", patch.Summary);
        Assert.Equal(2, patch.Changes.Count);
        Assert.All(patch.Changes, change =>
        {
            Assert.DoesNotContain(VerificationViewSentinel, JsonSerializer.Serialize(change), StringComparison.Ordinal);
            Assert.NotSame(scenario.Tools.Session!.Changes[change.FilePath], change);
        });
        Assert.Equal(1, scenario.Tools.CreateCalls);
        AssertCompletionViewCalls(scenario, stopped: false);
    }

    private static void AssertCompletionViewCalls(CompletionViewScenario scenario, bool stopped)
    {
        Assert.Equal(1, scenario.CallbackCalls);
        var recovered = scenario.Mode == "recovered";
        var local = scenario.Mode == "local";
        Assert.Equal(recovered ? 0 : 5, scenario.Client.Calls);
        Assert.Equal(recovered ? 1 : 4, scenario.Tools.ExecuteCalls);
        Assert.Equal(recovered || local ? 0 : 5, scenario.Tools.PrepareCalls);
        Assert.Equal(recovered || local ? 0 : 5, scenario.Tools.CompleteCalls);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Equal(local ? 0 : recovered ? 6 : 3, scenario.Authenticator.VerifyCalls - scenario.SeedVerifications);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
        if (!local)
            Assert.Equal(scenario.Tools.AcceptedCompletions, Enumerable.Range(1, 5)
                .Select(round => JsonSerializer.Serialize(scenario.Tools.Inner.GetCompletionForTest(round))).ToArray());
        if (recovered)
            Assert.Equal("developer.finish.resume", Assert.Single(scenario.Reporter.Events).EventType);
        else
        {
            var recordReported = !stopped || scenario.Boundary != "complete";
            var finishReported = !stopped || scenario.Boundary is "finish-progress" or "create" or "close";
            Assert.Equal(4 + (recordReported ? 1 : 0) + (finishReported ? 1 : 0), scenario.Reporter.Events.Count);
            Assert.Equal(recordReported ? 1 : 0, scenario.Reporter.Events.Count(x => x.EventType == "developer.tool.finish"));
            Assert.Equal(finishReported ? 1 : 0, scenario.Reporter.Events.Count(x => x.EventType == "developer.finish"));
        }
    }

    private sealed class CompletionViewScenario
    {
        public required string Mode { get; init; }
        public required string Boundary { get; init; }
        public required DeveloperContext Context { get; init; }
        public required CompletionViewTools Tools { get; init; }
        public required ObservationAuthenticator Authenticator { get; init; }
        public required QueueJsonClient Client { get; init; }
        public required FinishAction Finish { get; init; }
        public required AdmissionProgressReporter Reporter { get; init; }
        public int SeedVerifications { get; init; }
        public Func<Task>? Callback { get; set; }
        public int CallbackCalls { get; private set; }
        public CancellationToken Token { get; set; }
        public Task<CodePatch> RunAsync() => new DeveloperAgent(Client,
            Mode == "local" ? new AgentOptions() : AuthenticatedFinishOptions(), Tools, null, null, Authenticator)
            .RunSessionAsync(Context, Guid.NewGuid(), Reporter, Token);
        private async Task InvokeAsync(string boundary)
        {
            if (boundary != Boundary || CallbackCalls != 0 || Callback is null) return;
            CallbackCalls++;
            await Callback();
        }
        public static async Task<CompletionViewScenario> CreateAsync(string mode, string boundary)
        {
            var tools = new CompletionViewTools(mode != "local");
            var auth = new ObservationAuthenticator();
            ConfigureAuthenticatedReceipts(tools.Inner, auth);
            var context = mode == "local" ? CreateContext() : CreateDurableContext();
            var finish = new FinishAction { Summary = "completion view ownership" };
            DeveloperAction[] actions =
            [
                new ApplyTextEditsAction { Edits =
                [
                    new TextEdit { FilePath = "src/First.cs", Operation = PatchOperation.Create, Replacement = "public class First {}", Reason = "first reason" },
                    new TextEdit { FilePath = "src/Second.cs", Operation = PatchOperation.Create, Replacement = "public class Second {}", Reason = "second reason" }
                ] },
                new BuildAction(), new TestAction(), new GetDiffAction(), finish
            ];
            if (mode == "recovered")
            {
                var seedFailure = new IOException("patch provider unavailable after accepted Finish");
                tools.CreateFailure = seedFailure;
                var seedClient = new QueueJsonClient(actions);
                var seed = new DeveloperAgent(seedClient, AuthenticatedFinishOptions(), tools, null, null, auth);
                Assert.Same(seedFailure, await Record.ExceptionAsync(() => seed.RunSessionAsync(
                    context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None)));
                Assert.Equal(5, seedClient.Calls);
                Assert.Equal(5, tools.AcceptedCompletions.Length);
                tools.CreateFailure = null;
                tools.PrepareCalls = tools.CompleteCalls = tools.ExecuteCalls = tools.CreateCalls = tools.CloseCalls = 0;
                tools.Inner.Actions.Clear();
            }
            CompletionViewScenario? scenario = null;
            var reporter = new AdmissionProgressReporter(progress => scenario!.InvokeAsync(progress.EventType switch
            {
                "developer.tool.finish" => "record-progress",
                "developer.finish" or "developer.finish.resume" => "finish-progress",
                _ => "other-progress"
            }));
            scenario = new CompletionViewScenario
            {
                Mode = mode, Boundary = boundary, Context = context, Tools = tools, Authenticator = auth,
                Client = new QueueJsonClient(mode == "recovered" ? [] : actions), Finish = finish,
                Reporter = reporter, SeedVerifications = auth.VerifyCalls
            };
            tools.OnBoundary = scenario.InvokeAsync;
            return scenario;
        }
    }

    private sealed class CompletionViewTools(bool durable) : IDeveloperToolExecutor
    {
        public RecordingTools Inner { get; } = new() { DurableStepsEnabled = durable };
        public DeveloperToolSession? Session { get; private set; }
        public bool BindSnapshot { get; set; }
        public bool AliasPatch { get; set; }
        public Exception? CreateFailure { get; set; }
        public Func<string, Task>? OnBoundary { get; set; }
        public string[] AcceptedCompletions { get; private set; } = [];
        public int PrepareCalls { get; set; }
        public int CompleteCalls { get; set; }
        public int ExecuteCalls { get; set; }
        public int CreateCalls { get; set; }
        public int CloseCalls { get; set; }
        public async Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken token)
        {
            Session = await Inner.OpenAsync(context, token);
            if (BindSnapshot) Session.WorkspaceSnapshotState.ObserveView(Session.ExpectedWorkspaceSnapshotSha256);
            return Session;
        }
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession session, CancellationToken token) => Inner.LoadStepsAsync(session, token);
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(DeveloperToolSession session, DeveloperSessionStepDefinition definition, CancellationToken token)
        { PrepareCalls++; return Inner.PrepareStepAsync(session, definition, token); }
        public async Task<DeveloperSessionStepSnapshot> CompleteStepAsync(DeveloperToolSession session, DeveloperSessionStepCompletion completion, CancellationToken token)
        {
            CompleteCalls++;
            var result = await Inner.CompleteStepAsync(session, completion, token);
            if (completion.RoundNo == 5)
            {
                AcceptedCompletions = Enumerable.Range(1, 5).Select(round => JsonSerializer.Serialize(Inner.GetCompletionForTest(round))).ToArray();
                if (OnBoundary is not null) await OnBoundary("complete");
            }
            return result;
        }
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken token) => ExecuteAsync(session, action, null, token);
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? operation, CancellationToken token)
        { ExecuteCalls++; return Inner.ExecuteAsync(session, action, operation, token); }
        public async Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken token)
        {
            CreateCalls++;
            if (CreateFailure is not null) throw CreateFailure;
            // Normally detach before the callback, so view drift is independent of already-guarded result aliasing.
            var patch = await Inner.CreatePatchAsync(session, summary, token);
            if (!AliasPatch) patch = OrchestrationArtifactSnapshot.CapturePatch(patch);
            if (OnBoundary is not null) await OnBoundary("create");
            return patch;
        }
        public Task MarkAbortedAsync(DeveloperToolSession session, string reason, CancellationToken token) => Inner.MarkAbortedAsync(session, reason, token);
        public async Task CloseAsync(DeveloperToolSession session, CancellationToken token)
        {
            Assert.False(token.CanBeCanceled);
            CloseCalls++;
            await Inner.CloseAsync(session, token);
            if (OnBoundary is not null) await OnBoundary("close");
        }
    }
}
