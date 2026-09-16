using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class ReviewerDispatchIdentityTests
{
    private const int PromptLimit = 20_000;
    private static readonly string[] Roles = ["CorrectnessArchitect", "SecurityReviewer", "PerformanceReviewer", "TestReliabilityReviewer"];
    private static readonly string[] Mutations = ["other", "null", "empty", "blank", "overlong", "control"];

    public static IEnumerable<object[]> DispatchMutations()
    {
        foreach (var fanOut in new[] { 2, 3, 4 })
        foreach (var mutateAt in new[] { 0, fanOut - 2 }.Distinct())
        foreach (var mutation in Mutations) yield return [fanOut, mutateAt, mutation];
    }

    [Theory]
    [MemberData(nameof(DispatchMutations))]
    public async Task ClientCallbackCannotChangeLaterSpecialistsIdentity(int fanOut, int mutateAt, string mutation)
    {
        var context = Context();
        var expected = Expected(context, fanOut);
        var client = new Client((call, _) =>
        {
            if (call == mutateAt) Mutate(context, mutation);
            return Task.FromResult(Accepted(call));
        });
        var gate = new Gate();
        var result = await new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(context, CancellationToken.None);
        Assert.True(result.Approved);
        VerifyCalls(client, expected, CancellationToken.None, "step");
        Assert.Equal(MutatedId(mutation), context.WorkItem.Id);
        VerifyGate(gate, fanOut, CancellationToken.None);
    }

    public static IEnumerable<object[]> PendingMutations()
    {
        foreach (var fanOut in new[] { 2, 4 })
        foreach (var mutateAt in new[] { 0, fanOut - 2 }.Distinct())
        foreach (var mutation in Mutations) yield return [fanOut, mutateAt, mutation];
    }

    [Theory]
    [MemberData(nameof(PendingMutations))]
    public async Task PendingExpertsKeepRealMemoryReservationDespiteRetainedInputMutation(int fanOut, int mutateAt, string mutation)
    {
        var context = Context();
        var expected = Expected(context, fanOut);
        var completions = Pending(fanOut);
        var client = new Client((call, _) =>
        {
            if (call == mutateAt) Mutate(context, mutation);
            return completions[call].Task;
        });
        var capacity = PromptLimit * fanOut;
        var gate = new AgentPromptMemoryGate(capacity, 2, TimeSpan.FromMinutes(1));
        var running = new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(context, CancellationToken.None);
        // All model tasks remain unresolved. No delay or racing continuation is needed.
        var returnedBeforeSettlement = running.IsCompleted;
        var reservedBeforeSettlement = gate.ReservedCharacters;
        var competing = gate.AcquireAsync(capacity, CancellationToken.None).AsTask();
        var competitorEnteredEarly = competing.IsCompleted;
        try
        {
            Assert.False(returnedBeforeSettlement);
            Assert.Equal(capacity, reservedBeforeSettlement);
            Assert.False(competitorEnteredEarly);
            Assert.Equal(1, gate.WaitingCount);
            VerifyCalls(client, expected, CancellationToken.None, "step");
            for (var i = fanOut - 1; i > 0; i--) completions[i].SetResult(Accepted(i));
            Assert.False(running.IsCompleted);
            Assert.False(competing.IsCompleted);
            completions[0].SetResult(Accepted(0));
            Assert.True((await running.WaitAsync(TimeSpan.FromSeconds(5))).Approved);
        }
        finally
        {
            // The pristine failure path must not leave model or admission tasks behind.
            for (var i = 0; i < fanOut; i++) completions[i].TrySetResult(Accepted(i));
            await Observe(running);
            using var competitor = await competing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    public static IEnumerable<object[]> ClientFailures()
    {
        foreach (var fanOut in new[] { 2, 4 })
        foreach (var failed in new[] { 0, fanOut - 1 })
        foreach (var kind in new[] { "throw", "fault", "cancel" }) yield return [fanOut, failed, kind];
    }

    [Theory]
    [MemberData(nameof(ClientFailures))]
    public async Task InputMutationDoesNotMaskClientFailureOrAbandonPendingSiblings(int fanOut, int failed, string kind)
    {
        using var cancellation = new CancellationTokenSource();
        var context = Context();
        var expected = Expected(context, fanOut);
        var completions = Pending(fanOut);
        var failure = new InvalidOperationException("specialist failure sentinel");
        var client = new Client((call, _) =>
        {
            if (call == 0) Mutate(context, "empty");
            if (call != failed) return completions[call].Task;
            if (kind == "throw") throw failure;
            if (kind == "fault") return Task.FromException<ReviewResult>(failure);
            cancellation.Cancel();
            return Task.FromCanceled<ReviewResult>(cancellation.Token);
        });
        var gate = new Gate();
        var running = new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(context, cancellation.Token);
        try
        {
            Assert.False(running.IsCompleted);
            Assert.Equal(0, gate.Disposals);
            VerifyCalls(client, expected, cancellation.Token, "step");
            for (var i = fanOut - 1; i >= 0; i--) completions[i].TrySetResult(Accepted(i));
            if (kind == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
            else Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => running.WaitAsync(TimeSpan.FromSeconds(5))));
            VerifyGate(gate, fanOut, cancellation.Token);
        }
        finally
        {
            for (var i = 0; i < fanOut; i++) completions[i].TrySetResult(Accepted(i));
            await Observe(running);
        }
    }

    public static IEnumerable<object[]> InvalidInputs()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var kind in new[] { "empty", "blank", "overlong", "control", "patch-mismatch", "patch-null-id" }) yield return [fanOut, kind];
    }

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public async Task InvalidIdentityBeforeDispatchStillRejectsWithoutAnyModelCall(int fanOut, string kind)
    {
        var context = Context();
        if (kind == "patch-mismatch") context.Patch.WorkItemId = "unrelated";
        else if (kind == "patch-null-id") context.Patch.WorkItemId = null!;
        else { Mutate(context, kind); context.Patch.WorkItemId = context.WorkItem.Id; }
        var client = new Client((call, _) => Task.FromResult(Accepted(call)));
        var gate = new Gate();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(context, CancellationToken.None));
        Assert.Empty(client.Calls);
        VerifyGate(gate, fanOut, CancellationToken.None);
    }

    [Theory]
    [InlineData(-9)] [InlineData(0)] [InlineData(1)] [InlineData(2)]
    [InlineData(3)] [InlineData(4)] [InlineData(8)] [InlineData(int.MaxValue)]
    public async Task NormalPanelRetainsCanonicalIdentitiesFanOutAndResultOrder(int configuredFanOut)
    {
        var fanOut = Math.Clamp(configuredFanOut, 1, Roles.Length);
        var context = Context();
        context.WorkItem.Id = "  StEp  ";
        context.Patch.WorkItemId = "STEP";
        var expected = Expected(context, fanOut);
        var completions = Pending(fanOut);
        var client = new Client((call, _) => completions[call].Task);
        var gate = new Gate();
        using var cancellation = new CancellationTokenSource();
        var running = new ReviewerAgent(client, Options(configuredFanOut), gate).ReviewAsync(context, cancellation.Token);
        try
        {
            Assert.False(running.IsCompleted);
            Assert.Equal(0, gate.Disposals);
            VerifyCalls(client, expected, cancellation.Token, "  StEp  ");
            for (var i = fanOut - 1; i >= 0; i--) completions[i].SetResult(Accepted(i));
            var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(result.Approved);
            Assert.Equal(string.Join(" | ", Roles.Take(fanOut).Select((role, i) => $"[{role}] accepted-{i}")), result.Summary);
            VerifyGate(gate, fanOut, cancellation.Token);
        }
        finally
        {
            for (var i = 0; i < fanOut; i++) completions[i].TrySetResult(Accepted(i));
            await Observe(running);
        }
    }

    public static IEnumerable<object[]> FinalMutations()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var mutation in Mutations) yield return [fanOut, mutation];
    }

    [Theory]
    [MemberData(nameof(FinalMutations))]
    public async Task MutationAfterLastDispatchDoesNotRetroactivelyInvalidateCapturedPanel(int fanOut, string mutation)
    {
        var context = Context();
        var expected = Expected(context, fanOut);
        var client = new Client((call, _) =>
        {
            if (call == fanOut - 1) Mutate(context, mutation);
            return Task.FromResult(Accepted(call));
        });
        Assert.True((await new ReviewerAgent(client, Options(fanOut)).ReviewAsync(context, CancellationToken.None)).Approved);
        VerifyCalls(client, expected, CancellationToken.None, "step");
        Assert.Equal(MutatedId(mutation), context.WorkItem.Id);
    }

    [Theory]
    [InlineData(1)] [InlineData(4)]
    public async Task IdentityIsCapturedAfterAdmissionAndAgainForEachInvocation(int fanOut)
    {
        var context = Context();
        var gate = new AgentPromptMemoryGate(PromptLimit * fanOut, 2, TimeSpan.FromMinutes(1));
        using var holder = await gate.AcquireAsync(PromptLimit * fanOut, CancellationToken.None);
        var client = new Client((call, _) => Task.FromResult(Accepted(call)));
        var sut = new ReviewerAgent(client, Options(fanOut), gate);
        var running = sut.ReviewAsync(context, CancellationToken.None);
        Assert.False(running.IsCompleted);
        Assert.Empty(client.Calls);
        Assert.Equal(1, gate.WaitingCount);
        context.WorkItem.Id = "admitted-step";
        context.Patch.WorkItemId = "admitted-step";
        var firstExpected = Expected(context, fanOut);
        holder.Dispose();
        Assert.True((await running.WaitAsync(TimeSpan.FromSeconds(5))).Approved);
        VerifyCalls(client, firstExpected, CancellationToken.None, "admitted-step");
        client.Calls.Clear();
        context.WorkItem.Id = "next-step";
        context.Patch.WorkItemId = "next-step";
        var secondExpected = Expected(context, fanOut);
        Assert.True((await sut.ReviewAsync(context, CancellationToken.None)).Approved);
        VerifyCalls(client, secondExpected, CancellationToken.None, "next-step");
        Assert.NotEqual(firstExpected[0].NodeKey, secondExpected[0].NodeKey);
        Assert.Equal(0, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    private static void Mutate(ReviewerContext context, string mutation) => context.WorkItem.Id = MutatedId(mutation)!;
    private static string? MutatedId(string mutation) => mutation switch
    {
        "other" => "unrelated-item",
        "null" => null,
        "empty" => "",
        "blank" => " \t ",
        "overlong" => new string('x', 257),
        "control" => "ste\0p",
        _ => throw new ArgumentOutOfRangeException(nameof(mutation))
    };
    private static AgentOptions Options(int fanOut) => new() { ReviewerFanOut = fanOut, MaxAgentPromptCharacters = PromptLimit };
    private static ReviewResult Accepted(int call) => new() { Approved = true, Summary = $"accepted-{call}" };
    private static ReviewerContext Context()
    {
        var step = new TaskStep { Id = "step", Title = "title", Description = "description", AllowedPaths = ["src/**"], AcceptanceCriteria = ["stable dispatch"] };
        var patch = new CodePatch { WorkItemId = step.Id, Summary = "patch", Changes = [new FilePatch { FilePath = "src/item.cs", Operation = PatchOperation.Update }] };
        return new ReviewerContext("requirement", new TaskPlan { Goal = "goal", Steps = [step] }, step, patch, new ProjectIndex());
    }
    private static LlmOperationContext[] Expected(ReviewerContext context, int fanOut)
    {
        var identity = LlmOperationContextFactory.ReviewerPatchIdentity(context.WorkItem.Id, context.Patch);
        return Roles.Take(fanOut).Select(role => LlmOperationContextFactory.Reviewer(context.WorkItem.Id, identity, role)).ToArray();
    }
    private static TaskCompletionSource<ReviewResult>[] Pending(int count) => Enumerable.Range(0, count)
        .Select(_ => new TaskCompletionSource<ReviewResult>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
    private static async Task Observe(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception exception) when (exception is not TimeoutException) { }
    }
    private static void VerifyCalls(Client client, LlmOperationContext[] expected, CancellationToken token, string workItemId)
    {
        Assert.Equal(expected.Length, client.Calls.Count);
        Assert.Single(client.Calls.Select(call => call.Prompt).Distinct(StringComparer.Ordinal));
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], client.Calls[i].Operation);
            Assert.Equal(AgentModelPurpose.Reviewing, client.Calls[i].Purpose);
            Assert.Equal(token, client.Calls[i].Token);
            Assert.Contains("当前工作项：" + workItemId + " - title", client.Calls[i].Prompt);
            Assert.Contains("你的专家角色是 " + Roles[i] + "。", client.Calls[i].SystemPrompt);
        }
    }
    private static void VerifyGate(Gate gate, int fanOut, CancellationToken token)
    {
        Assert.Equal(1, gate.Acquires);
        Assert.Equal(PromptLimit * fanOut, gate.Weight);
        Assert.Equal(token, gate.Token);
        Assert.Equal(1, gate.Disposals);
    }
    private sealed class Client(Func<int, CancellationToken, Task<ReviewResult>> respond) : IAgentJsonClient
    {
        public List<(LlmOperationContext Operation, AgentModelPurpose Purpose, string SystemPrompt, string Prompt, CancellationToken Token)> Calls { get; } = [];
        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken token) => throw new NotSupportedException();
        public Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose, string systemPrompt, string userPrompt, CancellationToken token)
        {
            Assert.Equal(typeof(ReviewResult), typeof(T));
            var call = Calls.Count;
            Calls.Add((operation, purpose, systemPrompt, userPrompt, token));
            return (Task<T>)(object)respond(call, token);
        }
    }
    private sealed class Gate : IAgentPromptMemoryGate
    {
        public int Acquires, Disposals, Weight;
        public CancellationToken Token;
        public ValueTask<IDisposable> AcquireAsync(int weight, CancellationToken token)
        {
            Acquires++; Weight = weight; Token = token;
            return ValueTask.FromResult<IDisposable>(new Reservation(this));
        }
        private sealed class Reservation(Gate owner) : IDisposable { public void Dispose() => owner.Disposals++; }
    }
}
