using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    private const string ObservationDriftMessage = "Developer runner observation changed during recording.";
    private const string ObservationNullMessage = "Developer tool executor returned a null observation.";
    private const string ObservationSentinel = "UNTRUSTED-observation-secret";
    private static readonly string[] ObservationBoundaries = ["journal", "progress", "local-progress"];
    private static readonly string[] ObservationShapeMutations =
    ["Files.null", "Files.empty", "Files.order", "Files.item", "Files.null-item",
     "Edits.null", "Edits.empty", "Edits.order", "Edits.null-item",
     "Command.null", "CommandVerification.null", "PatchVerification.null"];

    public static IEnumerable<object[]> ObservationMutationCases() =>
        from boundary in ObservationBoundaries
        from field in ObservationFields().Concat(ObservationShapeMutations)
        select new object[] { boundary, field };

    private static IEnumerable<string> ObservationFields()
    {
        foreach (var pair in new (string Prefix, Type Type)[]
        {
            ("", typeof(DeveloperObservation)), ("Edits.0.", typeof(TextEditResult)),
            ("Command.", typeof(CommandResult)),
            ("CommandVerification.", typeof(DeveloperCommandVerificationReceipt)),
            ("PatchVerification.", typeof(DeveloperPatchVerificationReceipt))
        })
            foreach (var property in pair.Type.GetProperties().Where(p => p.CanWrite &&
                (p.PropertyType == typeof(string) || p.PropertyType.IsValueType)).OrderBy(p => p.Name, StringComparer.Ordinal))
                yield return pair.Prefix + property.Name;
    }

    public static IEnumerable<object[]> ObservationAuthenticationCases()
    {
        foreach (var shape in new[] { "Build", "Test", "GetDiff" })
        {
            var prefix = shape == "GetDiff" ? "PatchVerification." : "CommandVerification.";
            foreach (var field in ObservationFields().Where(x => !x.Contains('.') || x.StartsWith(prefix, StringComparison.Ordinal) ||
                (shape != "GetDiff" && x.StartsWith("Command.", StringComparison.Ordinal))).Concat(
                    shape == "GetDiff" ? new[] { "PatchVerification.null" } : new[] { "Command.null", "CommandVerification.null" }))
                yield return [shape, field];
        }
    }

    [Theory]
    [MemberData(nameof(ObservationMutationCases))]
    public async Task ObservationOwnership_RejectsEveryFieldAndShapeAfterCallbacks(string boundary, string field)
    {
        var scenario = ObservationScenario.Create(boundary);
        scenario.Callback = () => { MutateObservation(scenario.Tools.Last!, field); return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync);
        AssertObservationDrift(error);
        AssertObservationStopped(scenario, completed: boundary == "local-progress" ? 0 : 1,
            progress: boundary == "journal" ? 0 : 1);
        if (boundary != "local-progress") AssertObservationPayload(scenario.Tools, 1);
    }

    [Theory]
    [MemberData(nameof(ObservationAuthenticationCases))]
    public async Task ObservationOwnership_AuthenticatorCannotChangeVerificationInputs(string shape, string field)
    {
        var scenario = ObservationScenario.Create("authentication", shape);
        scenario.Callback = () => { MutateObservation(scenario.Tools.Last!, field); return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync);
        AssertObservationDrift(error);
        AssertObservationStopped(scenario, scenario.TargetRound - 1, scenario.TargetRound - 1);
        Assert.Null(scenario.Tools.Inner.GetStepForTest(scenario.TargetRound).Completion);
        Assert.Equal(scenario.TargetRound - 1, scenario.Authenticator.VerifyCalls);
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("progress")]
    [InlineData("local-progress")]
    [InlineData("authentication", "Build")]
    [InlineData("authentication", "Test")]
    [InlineData("authentication", "GetDiff")]
    public async Task ObservationOwnership_EqualContentReplacementPreservesSuccessfulFinish(string boundary, string shape = "ReadFile")
    {
        var scenario = ObservationScenario.Create(boundary, shape);
        scenario.Callback = () => { ReplaceObservationGraph(scenario.Tools.Last!); return Task.CompletedTask; };
        var patch = await scenario.RunAsync();
        Assert.Equal("owned observations", patch.Summary);
        Assert.Equal(1, scenario.CallbackCalls);
        Assert.Equal(1, scenario.Tools.CreateCalls);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
        if (boundary != "local-progress") AssertObservationPayload(scenario.Tools, scenario.TargetRound);
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("progress")]
    [InlineData("local-progress")]
    public async Task ObservationOwnership_PreservesNullShapedNonReceiptDataWithoutRepair(string boundary)
    {
        var scenario = ObservationScenario.Create(boundary);
        scenario.Tools.BeforeReturn = observation =>
        {
            observation.Content = null!;
            observation.Files = null!;
            observation.Edits = [null!];
            observation.Command!.Arguments = null!;
            observation.CommandVerification!.BindingSha256 = null!;
            observation.PatchVerification!.PatchSetSha256 = null!;
        };
        scenario.Callback = () => { ReplaceObservationGraph(scenario.Tools.Last!); return Task.CompletedTask; };
        Assert.Equal("owned observations", (await scenario.RunAsync()).Summary);
        Assert.Null(scenario.Tools.Returned[1].Content);
        Assert.Null(scenario.Tools.Returned[1].Files);
        Assert.Null(scenario.Tools.Returned[1].Edits[0]);
        if (boundary != "local-progress") AssertObservationPayload(scenario.Tools, 1);
    }

    [Theory]
    [InlineData("journal", "Content")]
    [InlineData("progress", "Edits.0.UnifiedDiff")]
    [InlineData("local-progress", "Command.StandardError")]
    public async Task ObservationOwnership_UsesExactUtf16RatherThanJsonIdentity(string boundary, string field)
    {
        var scenario = ObservationScenario.Create(boundary);
        scenario.Tools.BeforeReturn = observation => SetObservationProperty(observation, field, "\ud800");
        scenario.Callback = () =>
        {
            var before = JsonSerializer.Serialize(scenario.Tools.Last);
            SetObservationProperty(scenario.Tools.Last!, field, "\ud801");
            Assert.Equal(before, JsonSerializer.Serialize(scenario.Tools.Last));
            return Task.CompletedTask;
        };
        AssertObservationDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync));
    }

    [Theory]
    [InlineData("journal", true)]
    [InlineData("progress", true)]
    [InlineData("local-progress", true)]
    [InlineData("journal", false)]
    [InlineData("progress", false)]
    [InlineData("local-progress", false)]
    public async Task ObservationOwnership_RealAwaitedCallbackBoundary(string boundary, bool mutate)
    {
        var scenario = ObservationScenario.Create(boundary);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Callback = async () => { entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var run = scenario.RunAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(run.IsCompleted);
            if (mutate) scenario.Tools.Last!.Summary = ObservationSentinel;
        }
        finally { release.TrySetResult(); }
        if (mutate) AssertObservationDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(
            () => run.WaitAsync(TimeSpan.FromSeconds(10))));
        else Assert.Equal("owned observations", (await run.WaitAsync(TimeSpan.FromSeconds(10))).Summary);
    }

    public static IEnumerable<object[]> ObservationFailureCases() =>
        from boundary in new[] { "journal", "progress", "authentication" }
        from failure in new[] { "io", "invalid", "durable", "cancel" }
        select new object[] { boundary, failure };

    [Theory]
    [MemberData(nameof(ObservationFailureCases))]
    public async Task ObservationOwnership_ThrownCallbackPrimaryIdentityWins(string boundary, string failure)
    {
        var scenario = ObservationScenario.Create(boundary, boundary == "authentication" ? "Build" : "ReadFile");
        var primary = ObservationFailure(failure);
        scenario.Callback = () => { scenario.Tools.Last!.Summary = ObservationSentinel; throw primary; };
        Assert.Same(primary, await Record.ExceptionAsync(scenario.RunAsync));
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("progress")]
    [InlineData("local-progress")]
    [InlineData("authentication", "Build")]
    [InlineData("authentication", "Test")]
    [InlineData("authentication", "GetDiff")]
    public async Task ObservationOwnership_SilentCancellationWinsOverDrift(string boundary, string shape = "ReadFile")
    {
        using var cancellation = new CancellationTokenSource();
        var scenario = ObservationScenario.Create(boundary, shape);
        scenario.Token = cancellation.Token;
        scenario.Callback = () => { scenario.Tools.Last!.Summary = ObservationSentinel; cancellation.Cancel(); return Task.CompletedTask; };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(scenario.RunAsync);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("progress")]
    [InlineData("authentication")]
    public async Task ObservationOwnership_ExistingActionIntegrityHasPrecedence(string boundary)
    {
        var scenario = ObservationScenario.Create(boundary, boundary == "authentication" ? "Build" : "ReadFile");
        scenario.Callback = () =>
        {
            scenario.Actions[scenario.TargetRound - 1].Reason = ObservationSentinel;
            scenario.Tools.Last!.Summary = ObservationSentinel;
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync);
        Assert.Equal(AdmissionIntegrityMessage, error.Message);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    [Theory]
    [InlineData("journal", false)]
    [InlineData("progress", false)]
    [InlineData("authentication", false)]
    [InlineData("journal", true)]
    [InlineData("progress", true)]
    [InlineData("authentication", true)]
    public async Task ObservationOwnership_PreservesPrimaryCleanupAggregation(string boundary, bool throwPrimary)
    {
        var scenario = ObservationScenario.Create(boundary, boundary == "authentication" ? "Build" : "ReadFile");
        var primary = new IOException("primary callback");
        var cleanup = new IOException("physical cleanup");
        scenario.Tools.Inner.CloseException = cleanup;
        scenario.Callback = () =>
        {
            scenario.Tools.Last!.Summary = ObservationSentinel;
            if (throwPrimary) throw primary;
            return Task.CompletedTask;
        };
        var error = await Assert.ThrowsAsync<AggregateException>(scenario.RunAsync);
        Assert.Equal(2, error.InnerExceptions.Count);
        if (throwPrimary) Assert.Same(primary, error.InnerExceptions[0]);
        else AssertObservationDrift(Assert.IsType<DeveloperSessionStepIntegrityException>(error.InnerExceptions[0]));
        Assert.Same(cleanup, error.InnerExceptions[1]);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    [Theory]
    [InlineData("journal", false)]
    [InlineData("local-progress", false)]
    [InlineData("journal", true)]
    [InlineData("local-progress", true)]
    public async Task ObservationOwnership_NullRootFailsClosedWithoutRepair(string boundary, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var scenario = ObservationScenario.Create(boundary);
        scenario.Token = cancellation.Token;
        scenario.Tools.ReturnNull = true;
        scenario.Tools.BeforeReturn = _ => { if (cancel) cancellation.Cancel(); };
        if (cancel)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(scenario.RunAsync);
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        else Assert.Equal(ObservationNullMessage,
            (await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(scenario.RunAsync)).Message);
        AssertObservationStopped(scenario, 0, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObservationOwnership_CycleReporterCannotRewriteObservation(bool durable)
    {
        var tools = new ObservationOwnershipTools { Durable = durable };
        var actions = Enumerable.Range(0, 4).SelectMany(_ => new DeveloperAction[]
            { new ReadFileAction { FilePath = "src/Calculator.cs" }, new ListFilesAction() });
        var client = new QueueJsonClient(actions);
        var reporter = new AdmissionProgressReporter(value =>
        {
            if (value.EventType == "developer.action-cycle-detected") tools.Last!.Summary = ObservationSentinel;
            return Task.CompletedTask;
        });
        var sut = new DeveloperAgent(client, new AgentOptions { MaxDeveloperActionCyclePeriod = 2, DeveloperActionCycleRequiredRepeats = 2 }, tools);
        AssertObservationDrift(await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            sut.RunSessionAsync(durable ? CreateDurableContext() : CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None)));
        Assert.Equal(4, client.Calls);
        Assert.Contains(reporter.Events, x => x.EventType == "developer.action-cycle-detected");
        Assert.Empty(tools.Inner.AbortReasons);
        Assert.Equal(1, tools.CloseCalls);
    }

    private static void AssertObservationDrift(DeveloperSessionStepIntegrityException error)
    {
        Assert.Equal(ObservationDriftMessage, error.Message);
        Assert.DoesNotContain(ObservationSentinel, error.ToString(), StringComparison.Ordinal);
    }

    private static void AssertObservationStopped(ObservationScenario scenario, int completed, int progress)
    {
        Assert.Equal(scenario.TargetRound, scenario.Client.Calls);
        Assert.Equal(scenario.TargetRound, scenario.Tools.Inner.Actions.Count);
        Assert.Equal(completed, scenario.Tools.CompleteCalls);
        Assert.Equal(progress, scenario.Reporter.Events.Count);
        Assert.Equal(0, scenario.Tools.CreateCalls);
        Assert.Equal(1, scenario.Tools.CloseCalls);
        Assert.Empty(scenario.Tools.Inner.AbortReasons);
    }

    private static void AssertObservationPayload(ObservationOwnershipTools tools, int round)
    {
        var completion = tools.Inner.GetCompletionForTest(round);
        Assert.Equal(tools.Payloads[round], completion.ObservationPayload);
        Assert.Equal(DeveloperSessionStepPayloadLimits.ComputeSha256(completion.ObservationPayload), completion.ObservationHash);
        Assert.DoesNotContain(ObservationSentinel, completion.ObservationPayload, StringComparison.Ordinal);
    }

    private static Exception ObservationFailure(string kind) => kind switch
    {
        "io" => new IOException("callback failure"),
        "invalid" => new InvalidOperationException("callback failure"),
        "durable" => new DeveloperSessionStepException("callback failure"),
        "cancel" => new OperationCanceledException("callback failure"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    // Reflection is a test-only, independent inventory of every writable scalar in the sealed graph.
    private static (object Owner, PropertyInfo Property) ObservationProperty(DeveloperObservation observation, string path)
    {
        var parts = path.Split('.');
        object owner = observation;
        foreach (var part in parts[..^1])
            owner = owner is IList list ? list[int.Parse(part)]! : owner.GetType().GetProperty(part)!.GetValue(owner)!;
        return (owner, owner.GetType().GetProperty(parts[^1])!);
    }

    private static void SetObservationProperty(DeveloperObservation observation, string path, object value)
    {
        var (owner, property) = ObservationProperty(observation, path);
        property.SetValue(owner, value);
    }

    private static void MutateObservation(DeveloperObservation observation, string path)
    {
        switch (path)
        {
            case "Files.null": observation.Files = null!; return;
            case "Files.empty": observation.Files = []; return;
            case "Files.order": observation.Files.Reverse(); return;
            case "Files.item": observation.Files[0] = ObservationSentinel; return;
            case "Files.null-item": observation.Files[0] = null!; return;
            case "Edits.null": observation.Edits = null!; return;
            case "Edits.empty": observation.Edits = []; return;
            case "Edits.order": observation.Edits.Reverse(); return;
            case "Edits.null-item": observation.Edits[0] = null!; return;
            case "Command.null": observation.Command = null; return;
            case "CommandVerification.null": observation.CommandVerification = null; return;
            case "PatchVerification.null": observation.PatchVerification = null; return;
        }
        var (owner, property) = ObservationProperty(observation, path);
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        var old = property.GetValue(owner);
        object value = type == typeof(string) ? ObservationSentinel : type == typeof(bool) ? !(bool)old! :
            type == typeof(TimeSpan) ? (TimeSpan)old! + TimeSpan.FromTicks(1) : type.IsEnum ? Enum.ToObject(type, 777) :
            Convert.ChangeType(Convert.ToInt64(old) + 1, type);
        property.SetValue(owner, value);
    }

    private static object? CloneObservationValue(object? source)
    {
        if (source is null || source is string || source.GetType().IsValueType) return source;
        if (source is IList list)
        {
            var copy = (IList)Activator.CreateInstance(source.GetType())!;
            foreach (var value in list) copy.Add(CloneObservationValue(value));
            return copy;
        }
        var result = Activator.CreateInstance(source.GetType())!;
        foreach (var property in source.GetType().GetProperties().Where(p => p.CanWrite))
            property.SetValue(result, CloneObservationValue(property.GetValue(source)));
        return result;
    }

    private static void ReplaceObservationGraph(DeveloperObservation source)
    {
        var copy = (DeveloperObservation)CloneObservationValue(source)!;
        foreach (var property in typeof(DeveloperObservation).GetProperties()) property.SetValue(source, property.GetValue(copy));
    }

    private static void EnrichObservation(DeveloperObservation observation)
    {
        observation.Content = "exact  原文\r\n\ud800";
        observation.Files = ["src/a.cs", "src/b.cs"];
        observation.Edits = [new() { FilePath = "src/a.cs", OriginalHash = "old", NewHash = "new", UnifiedDiff = "a" }, new() { FilePath = "src/b.cs", UnifiedDiff = "b" }];
        observation.Command = new() { Status = CommandExecutionStatus.Succeeded, FileName = "dotnet", Arguments = "build", ExitCode = 0, Duration = TimeSpan.FromTicks(17), StandardOutput = "out", StandardError = "err", TotalTests = 4, PassedTests = 2, FailedTests = 1, SkippedTests = 1 };
        observation.CommandVerification = new() { SchemaVersion = 1, BindingSha256 = "binding", WorkspaceSnapshotContractId = "snapshot", WorkspaceSnapshotSha256 = "hash", AuthenticationContractId = "auth", AuthenticationAlgorithm = "alg", AuthenticationKeyId = "key", AuthenticationTrustBundleSequence = 7, AuthenticationSignatureBase64 = "sig" };
        observation.PatchVerification = new() { SchemaVersion = 1, ChangeCount = 2, PatchSetSha256 = "patch", BindingSha256 = "binding", WorkspaceSnapshotContractId = "snapshot", WorkspaceSnapshotSha256 = "hash", AuthenticationContractId = "auth", AuthenticationAlgorithm = "alg", AuthenticationKeyId = "key", AuthenticationTrustBundleSequence = 7, AuthenticationSignatureBase64 = "sig" };
    }

    private sealed class ObservationScenario
    {
        public required DeveloperAction[] Actions { get; init; }
        public required QueueJsonClient Client { get; init; }
        public required ObservationOwnershipTools Tools { get; init; }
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
        public Task<CodePatch> RunAsync() => new DeveloperAgent(Client,
            Boundary == "authentication" ? AuthenticatedFinishOptions() : new AgentOptions(), Tools,
            conversationMemory: null, promptMemoryGate: null, Authenticator).RunSessionAsync(
                Tools.Durable ? CreateDurableContext() : CreateContext(), Guid.NewGuid(), Reporter, Token);
        public static ObservationScenario Create(string boundary, string shape = "ReadFile")
        {
            DeveloperAction[] verification = [new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
                new BuildAction(), new TestAction(), new GetDiffAction(), new FinishAction { Summary = "owned observations" }];
            var actions = boundary == "authentication" ? verification : new DeveloperAction[] { new ReadFileAction { FilePath = "src/Calculator.cs" } }.Concat(verification).ToArray();
            var tools = new ObservationOwnershipTools { Durable = boundary != "local-progress", EnrichRead = boundary != "authentication" };
            var auth = new ObservationAuthenticator();
            if (boundary == "authentication") ConfigureAuthenticatedReceipts(tools.Inner, auth);
            var scenario = new ObservationScenario
            {
                Actions = actions, Client = new QueueJsonClient(actions), Tools = tools, Boundary = boundary,
                TargetRound = boundary == "authentication" ? shape switch { "Build" => 2, "Test" => 3, "GetDiff" => 4, _ => throw new ArgumentException(nameof(shape)) } : 1,
                Authenticator = auth, Reporter = null!
            };
            scenario.Reporter = new AdmissionProgressReporter(_ => boundary is "progress" or "local-progress" ? scenario.InvokeAsync() : Task.CompletedTask);
            tools.AfterComplete = _ => boundary == "journal" ? scenario.InvokeAsync() : Task.CompletedTask;
            auth.OnVerify = () => { if (boundary == "authentication") scenario.InvokeAsync().GetAwaiter().GetResult(); };
            return scenario;
        }
    }

    // Synthetic, in-memory signer/verifier: binds exact subjects but is NOT cryptographic acceptance.
    private sealed class ObservationAuthenticator : IDeveloperReceiptAuthenticator
    {
        public Action? OnVerify { get; set; }
        public int VerifyCalls { get; private set; }
        public bool CanSign => true;
        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() => new(DeveloperReceiptAuthenticationRuntimeCondition.Ready);
        public DeveloperReceiptAuthentication Sign(string domain, ReadOnlySpan<byte> subject) => new(
            "test-observation-auth/v1", "test-sha512", "test-key", 1, Signature(domain, subject));
        public bool Verify(string domain, DeveloperReceiptAuthentication authentication, ReadOnlySpan<byte> subject)
        {
            VerifyCalls++;
            var matches = authentication == Sign(domain, subject);
            OnVerify?.Invoke();
            return matches;
        }
        private static string Signature(string domain, ReadOnlySpan<byte> subject) =>
            Convert.ToBase64String(SHA512.HashData(Encoding.UTF8.GetBytes(domain + "\n" + Convert.ToBase64String(subject))));
    }

    private sealed class ObservationOwnershipTools : IDeveloperToolExecutor
    {
        public RecordingTools Inner { get; } = new();
        public bool Durable { get => Inner.DurableStepsEnabled; init => Inner.DurableStepsEnabled = value; }
        public bool EnrichRead { get; init; }
        public bool ReturnNull { get; set; }
        public Action<DeveloperObservation>? BeforeReturn { get; set; }
        public Func<int, Task>? AfterComplete { get; set; }
        public DeveloperObservation? Last { get; private set; }
        public Dictionary<int, DeveloperObservation> Returned { get; } = [];
        public Dictionary<int, string> Payloads { get; } = [];
        public int CompleteCalls { get; private set; }
        public int CreateCalls { get; private set; }
        public int CloseCalls { get; private set; }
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
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken token) => ExecuteAsync(session, action, null, token);
        public async Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, DurableOperationContext? operation, CancellationToken token)
        {
            var result = await Inner.ExecuteAsync(session, action, operation, token);
            if (EnrichRead && action is ReadFileAction)
            {
                EnrichObservation(result);
                BeforeReturn?.Invoke(result);
            }
            Last = result;
            Returned.Add(Inner.Actions.Count, result);
            Payloads.Add(Inner.Actions.Count, JsonSerializer.Serialize(result));
            return ReturnNull ? null! : result;
        }
        public Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken token)
        { CreateCalls++; return Inner.CreatePatchAsync(session, summary, token); }
        public Task MarkAbortedAsync(DeveloperToolSession session, string reason, CancellationToken token) => Inner.MarkAbortedAsync(session, reason, token);
        public Task CloseAsync(DeveloperToolSession session, CancellationToken token)
        { CloseCalls++; return Inner.CloseAsync(session, token); }
    }
}
