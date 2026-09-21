using System.Reflection;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private const string VerificationViewMessage = "Developer runner verification view changed during recording.";
    private const string VerificationViewSentinel = "UNTRUSTED-verification-view-secret";
    private static readonly string[] VerificationViewBoundaries = ["authentication", "journal", "progress"];
    private static readonly string[] VerificationViewActions = ["Build", "Test", "GetDiff"];
    private static readonly string[] VerificationViewFields = ["FilePath", "Operation", "OriginalContentHash", "OriginalContent", "NewContent", "UnifiedDiff", "Reason"];
    private static readonly string[] VerificationViewShapes = ["remove", "add", "clear", "null-value", "replace", "key-case", "key-substitute", "swap-values"];

    [Fact]
    public void VerificationViewOwnership_FieldInventoryCoversEveryWritableFileProperty() =>
        Assert.Equal(VerificationViewFields.OrderBy(x => x, StringComparer.Ordinal), typeof(FilePatch).GetProperties()
            .Where(x => x.CanWrite).Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal));

    public static IEnumerable<object[]> VerificationViewChangeCases() =>
        from boundary in VerificationViewBoundaries
        from mutation in VerificationViewFields.Concat(VerificationViewShapes)
        select new object[] { boundary, mutation };

    [Theory]
    [MemberData(nameof(VerificationViewChangeCases))]
    public async Task VerificationViewOwnership_GetDiffRejectsChangedGraphBeforeContinuation(string boundary, string mutation)
    {
        var scenario = VerificationViewScenario.Create(boundary, "GetDiff");
        scenario.Callback = () => { MutateVerificationChanges(scenario.Tools.Session!, mutation); return Task.CompletedTask; };
        AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
        AssertVerificationViewStopped(scenario);
    }

    public static IEnumerable<object[]> VerificationViewSnapshotCases() =>
        from boundary in VerificationViewBoundaries
        from action in VerificationViewActions
        from value in new[] { "different", "null", "empty", "case" }
        select new object[] { boundary, action, value };

    [Theory]
    [MemberData(nameof(VerificationViewSnapshotCases))]
    public async Task VerificationViewOwnership_CommandsAndDiffRejectChangedSnapshot(string boundary, string action, string value)
    {
        var scenario = VerificationViewScenario.Create(boundary, action);
        scenario.Callback = () =>
        {
            scenario.Tools.Session!.ExpectedWorkspaceSnapshotSha256 = value switch
            {
                "different" => new string('b', 64),
                "null" => null,
                "empty" => string.Empty,
                "case" => scenario.Tools.Session.ExpectedWorkspaceSnapshotSha256!.ToUpperInvariant(),
                _ => throw new ArgumentOutOfRangeException(nameof(value))
            };
            return Task.CompletedTask;
        };
        AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
        AssertVerificationViewStopped(scenario);
    }

    public static IEnumerable<object[]> VerificationViewBoundaryCases() =>
        from boundary in VerificationViewBoundaries from action in VerificationViewActions select new object[] { boundary, action };

    [Theory]
    [MemberData(nameof(VerificationViewBoundaryCases))]
    public async Task VerificationViewOwnership_EqualReplacementAndMapReorderingStillFinishV6(string boundary, string action)
    {
        var scenario = VerificationViewScenario.Create(boundary, action);
        scenario.Callback = () =>
        {
            var session = scenario.Tools.Session!;
            session.ExpectedWorkspaceSnapshotSha256 = new string(session.ExpectedWorkspaceSnapshotSha256!.ToCharArray());
            ReplaceVerificationChanges(session);
            return Task.CompletedTask;
        };
        var patch = await scenario.RunAsync();
        Assert.Equal("owned verification views", patch.Summary);
        Assert.Equal(2, patch.Changes.Count);
        Assert.All(patch.Changes, change => Assert.DoesNotContain(VerificationViewSentinel, JsonSerializer.Serialize(change), StringComparison.Ordinal));
        Assert.Equal(1, scenario.CallbackCalls);
        Assert.Equal(3, scenario.Authenticator.VerifyCalls);
        Assert.Equal(1, scenario.Tools.CreateCalls);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    [Theory]
    [MemberData(nameof(VerificationViewBoundaryCases))]
    public async Task VerificationViewOwnership_PreservesExecutorOwnedSnapshotException(string boundary, string action)
    {
        var scenario = VerificationViewScenario.Create(boundary, action);
        scenario.Tools.BindSnapshot = true;
        scenario.Callback = () => { scenario.Tools.Session!.ExpectedWorkspaceSnapshotSha256 = new string('b', 64); return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<DeveloperToolWorkspaceSnapshotIntegrityException>(scenario.RunAsync);
        Assert.Equal("Developer tool session workspace-snapshot integrity was lost; verification is fail-closed.", error.Message);
        AssertVerificationViewStopped(scenario);
    }

    [Theory]
    [MemberData(nameof(VerificationViewBoundaryCases))]
    public async Task VerificationViewOwnership_DoesNotUnlatchObservedExecutorSnapshotLoss(string boundary, string action)
    {
        var scenario = VerificationViewScenario.Create(boundary, action);
        scenario.Tools.BindSnapshot = true;
        scenario.Callback = () =>
        {
            var session = scenario.Tools.Session!;
            var original = session.ExpectedWorkspaceSnapshotSha256;
            session.ExpectedWorkspaceSnapshotSha256 = new string('b', 64);
            Assert.Throws<DeveloperToolWorkspaceSnapshotIntegrityException>(() => session.VerificationWorkspaceSnapshotSha256);
            session.ExpectedWorkspaceSnapshotSha256 = original;
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<DeveloperToolWorkspaceSnapshotIntegrityException>(scenario.RunAsync);
        AssertVerificationViewStopped(scenario);
    }

    [Theory]
    [InlineData("journal", true)]
    [InlineData("progress", true)]
    [InlineData("journal", false)]
    [InlineData("progress", false)]
    public async Task VerificationViewOwnership_AwaitedRendezvousGuardsRetainedMap(string boundary, bool mutate)
    {
        var scenario = VerificationViewScenario.Create(boundary, "GetDiff");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Callback = async () => { entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var run = scenario.RunAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(run.IsCompleted);
            if (mutate) MutateVerificationChanges(scenario.Tools.Session!, "Reason");
        }
        finally { release.TrySetResult(); }
        if (mutate) AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(
            () => run.WaitAsync(TimeSpan.FromSeconds(10))));
        else Assert.Equal("owned verification views", (await run.WaitAsync(TimeSpan.FromSeconds(10))).Summary);
    }

    [Theory]
    [InlineData("authentication")]
    [InlineData("journal")]
    [InlineData("progress")]
    public async Task VerificationViewOwnership_ExactUtf16RejectsJsonHashCollision(string boundary)
    {
        const string admittedKey = "\ud800";
        const string changedKey = "\ud801";
        var scenario = VerificationViewScenario.Create(boundary, "GetDiff");
        scenario.Tools.BeforeReturn = (session, action, _) =>
        {
            if (action is not ApplyTextEditsAction) return;
            var file = session.Changes["src/First.cs"];
            session.Changes.Remove("src/First.cs");
            session.Changes.Add(admittedKey, file);
        };
        scenario.Callback = () =>
        {
            var file = scenario.Tools.Session!.Changes[admittedKey];
            var original = JsonSerializer.Serialize(admittedKey);
            scenario.Tools.Session.Changes.Remove(admittedKey);
            scenario.Tools.Session.Changes.Add(changedKey, file);
            Assert.Equal(original, JsonSerializer.Serialize(changedKey));
            return Task.CompletedTask;
        };
        AssertVerificationViewDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
        AssertVerificationViewStopped(scenario);
    }

    public static IEnumerable<object[]> VerificationViewFailureCases() =>
        from boundary in VerificationViewBoundaries
        from failure in new[] { "io", "invalid", "durable", "cancel" }
        select new object[] { boundary, failure };

    [Theory]
    [MemberData(nameof(VerificationViewFailureCases))]
    public async Task VerificationViewOwnership_ThrownCallbackRetainsPrimaryIdentity(string boundary, string failure)
    {
        var scenario = VerificationViewScenario.Create(boundary, "GetDiff");
        var primary = ObservationFailure(failure);
        scenario.Callback = () => { MutateVerificationChanges(scenario.Tools.Session!, "Reason"); throw primary; };
        Assert.Same(primary, await Record.ExceptionAsync(scenario.RunAsync));
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    public static IEnumerable<object[]> VerificationViewPriorityCases() =>
        from boundary in VerificationViewBoundaries
        from priority in new[] { "cancel", "action", "observation" }
        select new object[] { boundary, priority };

    [Theory]
    [MemberData(nameof(VerificationViewPriorityCases))]
    public async Task VerificationViewOwnership_InheritedCancellationActionObservationPriority(string boundary, string priority)
    {
        using var cancellation = new CancellationTokenSource();
        var scenario = VerificationViewScenario.Create(boundary, "GetDiff");
        scenario.Token = cancellation.Token;
        scenario.Callback = () =>
        {
            MutateVerificationChanges(scenario.Tools.Session!, "Reason");
            scenario.Tools.Last!.Summary = ObservationSentinel;
            if (priority is "action" or "cancel") scenario.Actions[scenario.TargetRound - 1].Reason = VerificationViewSentinel;
            if (priority == "cancel") cancellation.Cancel();
            return Task.CompletedTask;
        };
        if (priority == "cancel")
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(scenario.RunAsync);
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        else
        {
            var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync);
            Assert.Equal(priority == "action" ? AdmissionIntegrityMessage : ObservationDriftMessage, error.Message);
        }
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    public static IEnumerable<object[]> VerificationViewCleanupCases() =>
        from boundary in VerificationViewBoundaries from thrown in new[] { false, true } select new object[] { boundary, thrown };

    [Theory]
    [MemberData(nameof(VerificationViewCleanupCases))]
    public async Task VerificationViewOwnership_CleanupDoesNotReplacePrimary(string boundary, bool thrown)
    {
        var scenario = VerificationViewScenario.Create(boundary, "GetDiff");
        var primary = new IOException("callback failed");
        var cleanup = new IOException("cleanup failed");
        scenario.Tools.Inner.CloseException = cleanup;
        scenario.Callback = () => { MutateVerificationChanges(scenario.Tools.Session!, "Reason"); if (thrown) throw primary; return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<AggregateException>(scenario.RunAsync);
        Assert.Equal(2, error.InnerExceptions.Count);
        if (thrown) Assert.Same(primary, error.InnerExceptions[0]);
        else AssertVerificationViewDrift(Assert.IsType<DeveloperSessionStepIntegrityException>(error.InnerExceptions[0]));
        Assert.Same(cleanup, error.InnerExceptions[1]);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    [Theory]
    [InlineData("journal", "null-file")]
    [InlineData("progress", "null-file")]
    [InlineData("journal", "null-snapshot")]
    [InlineData("progress", "null-snapshot")]
    [InlineData("journal", "null-string")]
    [InlineData("progress", "null-string")]
    public async Task VerificationViewOwnership_InitialMalformedViewsAreNotSemanticallyRepaired(string boundary, string shape)
    {
        var scenario = VerificationViewScenario.Create(boundary, "GetDiff");
        scenario.Actions[^1] = new AbortAction { Message = "malformed view remains unaccepted" };
        // Omit the receipt before runner capture: malformed values are not valid V6 evidence.
        scenario.Tools.BeforeReturn = (session, action, observation) =>
        {
            if (action is not GetDiffAction) return;
            observation.PatchVerification = null;
            if (shape == "null-file") session.Changes["src/First.cs"] = null!;
            if (shape == "null-snapshot") session.ExpectedWorkspaceSnapshotSha256 = null;
            if (shape == "null-string") session.Changes["src/First.cs"].UnifiedDiff = null!;
        };
        scenario.Callback = () => { ReplaceVerificationChanges(scenario.Tools.Session!); return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(scenario.RunAsync);
        Assert.Contains("malformed view remains unaccepted", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, scenario.CallbackCalls);
        Assert.Equal(0, scenario.Tools.CreateCalls);
        Assert.Equal(new[] { "agent-abort" }, scenario.Tools.Inner.AbortReasons);
        if (shape == "null-file") Assert.Null(scenario.Tools.Session!.Changes["src/First.cs"]);
        if (shape == "null-snapshot") Assert.Null(scenario.Tools.Session!.ExpectedWorkspaceSnapshotSha256);
        if (shape == "null-string") Assert.Null(scenario.Tools.Session!.Changes["src/First.cs"].UnifiedDiff);
    }

    [Theory]
    [InlineData("Build")]
    [InlineData("Test")]
    public async Task VerificationViewOwnership_CommandOnlyCaptureDoesNotClaimChangeMapAuthority(string action)
    {
        var scenario = VerificationViewScenario.Create("progress", action);
        scenario.Actions[scenario.TargetRound] = new AbortAction { Message = "command view scope" };
        scenario.Callback = () => { MutateVerificationChanges(scenario.Tools.Session!, "Reason"); return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(scenario.RunAsync);
        Assert.Contains("command view scope", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, scenario.CallbackCalls);
        Assert.Equal(new[] { "agent-abort" }, scenario.Tools.Inner.AbortReasons);
    }

    private static void AssertVerificationViewDrift(DeveloperSessionStepIntegrityException error)
    {
        Assert.Equal(VerificationViewMessage, error.Message);
        Assert.DoesNotContain(VerificationViewSentinel, error.ToString(), StringComparison.Ordinal);
    }

    private static void AssertVerificationViewStopped(VerificationViewScenario scenario)
    {
        Assert.Equal(1, scenario.CallbackCalls);
        Assert.Equal(scenario.TargetRound, scenario.Client.Calls);
        Assert.Equal(scenario.TargetRound, scenario.Tools.Inner.Actions.Count);
        Assert.Equal(scenario.TargetRound - (scenario.Boundary == "authentication" ? 1 : 0), scenario.Tools.CompleteCalls);
        Assert.Equal(scenario.TargetRound - (scenario.Boundary == "progress" ? 0 : 1), scenario.Reporter.Events.Count);
        Assert.Equal(0, scenario.Tools.CreateCalls);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    private static void ReplaceVerificationChanges(DeveloperToolSession session)
    {
        var entries = session.Changes.Reverse().Select(pair => KeyValuePair.Create(pair.Key, (FilePatch)CloneObservationValue(pair.Value)!)).ToArray();
        session.Changes.Clear();
        foreach (var entry in entries) session.Changes.Add(entry.Key, entry.Value);
    }

    private static void MutateVerificationChanges(DeveloperToolSession session, string mutation)
    {
        const string key = "src/First.cs";
        var original = session.Changes[key];
        switch (mutation)
        {
            case "remove": session.Changes.Remove(key); return;
            case "add": session.Changes.Add("src/Third.cs", (FilePatch)CloneObservationValue(original)!); return;
            case "clear": session.Changes.Clear(); return;
            case "null-value": session.Changes[key] = null!; return;
            case "replace": session.Changes[key] = new FilePatch { FilePath = key, NewContent = VerificationViewSentinel }; return;
            case "key-case": session.Changes.Remove(key); session.Changes.Add(key.ToUpperInvariant(), original); return;
            case "key-substitute": session.Changes.Remove(key); session.Changes.Add("src/Alias.cs", original); return;
            case "swap-values": (session.Changes[key], session.Changes["src/Second.cs"]) = (session.Changes["src/Second.cs"], original); return;
        }
        var property = typeof(FilePatch).GetProperty(mutation, BindingFlags.Public | BindingFlags.Instance)!;
        property.SetValue(original, property.PropertyType.IsEnum ? (object)(PatchOperation)777 : VerificationViewSentinel);
    }

    private sealed class VerificationViewScenario
    {
        public required DeveloperAction[] Actions { get; init; }
        private QueueJsonClient? client;
        public QueueJsonClient Client => client ??= new QueueJsonClient(Actions);
        public required VerificationViewTools Tools { get; init; }
        public required AdmissionProgressReporter Reporter { get; set; }
        public required ObservationAuthenticator Authenticator { get; init; }
        public required string Boundary { get; init; }
        public required int TargetRound { get; init; }
        public Func<Task>? Callback { get; set; }
        public int CallbackCalls { get; private set; }
        public CancellationToken Token { get; set; }
        private Task InvokeAsync()
        {
            if (Tools.Inner.Actions.Count != TargetRound || CallbackCalls != 0) return Task.CompletedTask;
            CallbackCalls++;
            return Callback?.Invoke() ?? Task.CompletedTask;
        }
        public Task<CodePatch> RunAsync() => new DeveloperAgent(Client, AuthenticatedFinishOptions(), Tools,
            conversationMemory: null, promptMemoryGate: null, Authenticator).RunSessionAsync(
                CreateDurableContext(), Guid.NewGuid(), Reporter, Token);
        public static VerificationViewScenario Create(string boundary, string action)
        {
            DeveloperAction[] actions = [new ApplyTextEditsAction { Edits = [
                new TextEdit { FilePath = "src/First.cs", Operation = PatchOperation.Create, Replacement = "public class First {}", Reason = "first reason" },
                new TextEdit { FilePath = "src/Second.cs", Operation = PatchOperation.Create, Replacement = "public class Second {}", Reason = "second reason" }] },
                new BuildAction(), new TestAction(), new GetDiffAction(), new FinishAction { Summary = "owned verification views" }];
            var tools = new VerificationViewTools();
            var auth = new ObservationAuthenticator();
            ConfigureAuthenticatedReceipts(tools.Inner, auth);
            var scenario = new VerificationViewScenario
            {
                Actions = actions,
                Tools = tools,
                Boundary = boundary,
                TargetRound = action switch { "Build" => 2, "Test" => 3, "GetDiff" => 4, _ => throw new ArgumentOutOfRangeException(nameof(action)) },
                Authenticator = auth,
                Reporter = null!
            };
            scenario.Reporter = new AdmissionProgressReporter(_ => boundary == "progress" ? scenario.InvokeAsync() : Task.CompletedTask);
            tools.AfterComplete = () => boundary == "journal" ? scenario.InvokeAsync() : Task.CompletedTask;
            auth.OnVerify = () => { if (boundary == "authentication") scenario.InvokeAsync().GetAwaiter().GetResult(); };
            return scenario;
        }
    }

    private sealed class VerificationViewTools : IDeveloperToolExecutor
    {
        public RecordingTools Inner { get; } = new() { DurableStepsEnabled = true };
        public DeveloperToolSession? Session { get; private set; }
        public DeveloperObservation? Last { get; private set; }
        public bool BindSnapshot { get; set; }
        public Action<DeveloperToolSession, DeveloperAction, DeveloperObservation>? BeforeReturn { get; set; }
        public Func<Task>? AfterComplete { get; set; }
        public int CompleteCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public async Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken token)
        {
            Session = await Inner.OpenAsync(context, token);
            // Exercise the existing real-owned sticky state, not a real executor or live SQL.
            if (BindSnapshot) Session.WorkspaceSnapshotState.ObserveView(Session.ExpectedWorkspaceSnapshotSha256);
            return Session;
        }
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession session, CancellationToken token) => Inner.LoadStepsAsync(session, token);
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(DeveloperToolSession session, DeveloperSessionStepDefinition definition, CancellationToken token) => Inner.PrepareStepAsync(session, definition, token);
        public async Task<DeveloperSessionStepSnapshot> CompleteStepAsync(DeveloperToolSession session, DeveloperSessionStepCompletion completion, CancellationToken token)
        {
            CompleteCalls++;
            var result = await Inner.CompleteStepAsync(session, completion, token);
            if (AfterComplete is not null) await AfterComplete();
            return result;
        }
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken token) => ExecuteAsync(session, action, null, token);
        public async Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? operation, CancellationToken token)
        {
            Last = await Inner.ExecuteAsync(session, action, operation, token);
            BeforeReturn?.Invoke(session, action, Last);
            return Last;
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
