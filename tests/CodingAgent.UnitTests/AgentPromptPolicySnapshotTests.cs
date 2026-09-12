using System.Collections.Concurrent;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class AgentPromptPolicySnapshotTests
{
    private const int Capacity = 200_000;
    private static readonly string[] Roles = ["Planner", "Developer", "Reviewer", "PatchJudge"];

    public static IEnumerable<object[]> PromptChanges()
    {
        foreach (var role in Roles)
        {
            yield return [role, "prompt", false];
            foreach (var field in new[] { "entries", "message", "section" })
                foreach (var grow in new[] { false, true })
                    yield return [role, field, grow];
        }
    }

    [Theory]
    [MemberData(nameof(PromptChanges))]
    public async Task QueuedMutation_CannotChangeAdmittedPrompt(string role, string field, bool grow)
    {
        var options = Options();
        if (field == "section") options.MaxConversationPromptCharacters = 500;
        var expected = new RecordingClient();
        await InvokeAsync(role, options, expected, null, CancellationToken.None);
        Assert.NotEmpty(expected.Prompts);
        var gate = new AgentPromptMemoryGate(Capacity, 4, TimeSpan.FromMinutes(1));
        using var holder = await gate.AcquireAsync(Capacity, CancellationToken.None);
        var client = new RecordingClient();
        var invoke = CreateInvocation(role, options, client, gate);
        var pending = invoke(CancellationToken.None);
        Assert.Equal(1, gate.WaitingCount);
        Assert.Empty(client.Prompts);
        switch (field)
        {
            case "prompt": options.MaxAgentPromptCharacters = 1; break;
            case "entries": options.MaxConversationEntriesInPrompt = grow ? 8 : 1; break;
            case "message": options.MaxConversationMessageCharacters = grow ? 1000 : 1; break;
            case "section": options.MaxConversationPromptCharacters = grow ? 20_000 : 1; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
        holder.Dispose();
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expected.Prompts.ToArray(), client.Prompts.ToArray());
        Assert.Equal(0, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);

        // A later invocation observes the new settings: this is not a constructor-wide freeze.
        client.Prompts.Clear();
        if (field == "prompt")
            await Assert.ThrowsAsync<InvalidOperationException>(() => invoke(CancellationToken.None));
        else
        {
            await invoke(CancellationToken.None);
            Assert.NotEqual(expected.Prompts.First(), client.Prompts.First());
        }
        Assert.Equal(0, gate.ReservedCharacters);
    }

    [Theory]
    [InlineData("Planner")]
    [InlineData("Developer")]
    [InlineData("Reviewer")]
    [InlineData("PatchJudge")]
    public async Task PromptGrowthWhileQueued_CannotExceedOriginalReservation(string role)
    {
        var options = Options();
        options.MaxAgentPromptCharacters = 256;
        var gate = new AgentPromptMemoryGate(Capacity, 4, TimeSpan.FromMinutes(1));
        using var holder = await gate.AcquireAsync(Capacity, CancellationToken.None);
        var client = new RecordingClient();
        var pending = InvokeAsync(role, options, client, gate, CancellationToken.None, large: true);
        Assert.Equal(1, gate.WaitingCount);
        options.MaxAgentPromptCharacters = 40_000;
        holder.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(client.Prompts);
        Assert.Equal(0, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    [Theory]
    [InlineData("Developer")]
    [InlineData("PatchJudge")]
    public async Task RoleInputLimitGrowthWhileQueued_RemainsFailClosed(string role)
    {
        var options = Options();
        options.MaxDeveloperContextCharacters = 1;
        options.MaxPatchJudgeInputCharacters = 1;
        var gate = new AgentPromptMemoryGate(Capacity, 4, TimeSpan.FromMinutes(1));
        using var holder = await gate.AcquireAsync(Capacity, CancellationToken.None);
        var client = new RecordingClient();
        var pending = InvokeAsync(role, options, client, gate, CancellationToken.None);
        Assert.Equal(1, gate.WaitingCount);
        options.MaxDeveloperContextCharacters = 20_000;
        options.MaxPatchJudgeInputCharacters = 20_000;
        holder.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(client.Prompts);
        Assert.Equal(0, gate.ReservedCharacters);
    }

    [Theory]
    [InlineData("Planner", false)]
    [InlineData("Planner", true)]
    [InlineData("Reviewer", false)]
    [InlineData("Reviewer", true)]
    [InlineData("Developer", false)]
    [InlineData("PatchJudge", false)]
    public async Task RoleSpecificLimitMutation_CannotChangeAdmittedCall(string role, bool grow)
    {
        var options = Options();
        var expected = new RecordingClient();
        await InvokeAsync(role, options, expected, null, CancellationToken.None);
        var gate = new AgentPromptMemoryGate(Capacity, 4, TimeSpan.FromMinutes(1));
        using var holder = await gate.AcquireAsync(Capacity, CancellationToken.None);
        var client = new RecordingClient();
        var pending = InvokeAsync(role, options, client, gate, CancellationToken.None);
        Assert.Equal(1, gate.WaitingCount);
        switch (role)
        {
            case "Planner": options.MaxPlannerFileEntries = grow ? 4 : 0; break;
            case "Reviewer": options.ReviewerFanOut = grow ? 4 : 1; break;
            case "Developer": options.MaxDeveloperContextCharacters = 1; break;
            case "PatchJudge": options.MaxPatchJudgeInputCharacters = 1; break;
        }
        holder.Dispose();
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expected.Prompts.ToArray(), client.Prompts.ToArray());
        Assert.Equal(0, gate.ReservedCharacters);
    }

    [Theory]
    [InlineData("Planner")]
    [InlineData("Developer")]
    [InlineData("Reviewer")]
    [InlineData("PatchJudge")]
    public async Task CancelledWait_ReleasesQueueWithoutMaterialization(string role)
    {
        var options = Options();
        var gate = new AgentPromptMemoryGate(Capacity, 4, TimeSpan.FromMinutes(1));
        using var holder = await gate.AcquireAsync(Capacity, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var client = new RecordingClient();
        var pending = InvokeAsync(role, options, client, gate, cancellation.Token);
        Assert.Equal(1, gate.WaitingCount);
        options.MaxAgentPromptCharacters = int.MaxValue;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(client.Prompts);
        Assert.Equal(Capacity, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
        holder.Dispose();
        Assert.Equal(0, gate.ReservedCharacters);
    }

    [Theory]
    [InlineData("Planner", false)]
    [InlineData("Developer", false)]
    [InlineData("Reviewer", false)]
    [InlineData("PatchJudge", false)]
    [InlineData("Planner", true)]
    [InlineData("Developer", true)]
    [InlineData("Reviewer", true)]
    [InlineData("PatchJudge", true)]
    public async Task Reservation_CoversEntireLlmLifetimeAndReleasesOnFailure(string role, bool fail)
    {
        var options = Options();
        var weight = options.MaxAgentPromptCharacters * (role == "Reviewer" ? options.ReviewerFanOut : 1);
        var gate = new AgentPromptMemoryGate(Capacity, 4, TimeSpan.FromMinutes(1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingClient(async () =>
        {
            Assert.Equal(weight, gate.ReservedCharacters);
            await release.Task;
            if (fail) throw new TestClientException();
        });
        var pending = InvokeAsync(role, options, client, gate, CancellationToken.None);
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.Equal(role == "Reviewer" ? 2 : 1, client.Prompts.Count);
            Assert.Equal(weight, gate.ReservedCharacters);
            Assert.All(client.Prompts, prompt => Assert.InRange(prompt.Length, 1, options.MaxAgentPromptCharacters));
            options.MaxAgentPromptCharacters = 1;
        }
        finally { release.TrySetResult(); }
        if (fail) await Assert.ThrowsAsync<TestClientException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        else await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    private static AgentOptions Options() => new()
    {
        MaxAgentPromptCharacters = 40_000,
        MaxConversationEntriesInPrompt = 2,
        MaxConversationMessageCharacters = 64,
        MaxConversationPromptCharacters = 20_000,
        MaxPlannerFileEntries = 2,
        MaxDeveloperContextCharacters = 20_000,
        MaxPatchJudgeInputCharacters = 20_000,
        ReviewerFanOut = 2
    };

    private static Task InvokeAsync(string role, AgentOptions options, RecordingClient client,
        IAgentPromptMemoryGate? gate, CancellationToken cancellationToken, bool large = false) =>
        CreateInvocation(role, options, client, gate, large)(cancellationToken);

    private static Func<CancellationToken, Task> CreateInvocation(string role, AgentOptions options,
        RecordingClient client, IAgentPromptMemoryGate? gate, bool large = false)
    {
        var text = large ? new string('X', 2048) : "bounded requirement";
        var step = new TaskStep
        {
            Id = "step", Title = "title", Description = text, AllowedPaths = ["src/**"],
            TargetFiles = ["src/Target.cs"], AcceptanceCriteria = ["build"]
        };
        var plan = new TaskPlan { Goal = text, Steps = [step] };
        var index = new ProjectIndex
        {
            Summary = "index",
            Files = Enumerable.Range(0, 4).Select(number => new ProjectFileEntry
            {
                RelativePath = number == 0 ? "src/Target.cs" : $"src/Other{number}.cs",
                Extension = ".cs", ContentHash = "hash", Content = "class Target {}", Size = 15
            }).ToList()
        };
        var history = Enumerable.Range(1, 8).Select(number => new ConversationEntry
        {
            Sequence = number, Role = "Developer", Content = $"message-{number}-" + new string('H', 800),
            Timestamp = DateTimeOffset.UnixEpoch
        }).ToArray();
        var patch = new CodePatch
        {
            WorkItemId = step.Id, Summary = "patch",
            Changes = [new FilePatch { FilePath = "src/Target.cs", Operation = PatchOperation.Update, NewContent = "class Target {}" }]
        };
        switch (role)
        {
            case "Planner":
                var planner = new PlannerAgent(client, options, gate);
                return token => planner.CreatePlanAsync(new PlannerContext(text, index, history), token);
            case "Developer":
                var developer = new DeveloperAgent(client, options, tools: null, conversationMemory: null, promptMemoryGate: gate);
                return token => developer.CreatePatchAsync(new DeveloperContext(step, plan, index, null, null, SharedHistory: history), token);
            case "Reviewer":
                var reviewer = new ReviewerAgent(client, options, gate);
                return token => reviewer.ReviewAsync(new ReviewerContext(text, plan, step, patch, index, history), token);
            case "PatchJudge":
                var judge = new PatchJudgeAgent(client, options, gate);
                return token => judge.SelectBestAsync(new PatchJudgeContext(text, plan, step, index,
                    [new PatchCandidate { CandidateId = "candidate", Patch = patch }], null, null, history), token);
            default: throw new ArgumentOutOfRangeException(nameof(role));
        }
    }

    private sealed class TestClientException : Exception;

    private sealed class RecordingClient(Func<Task>? onCall = null) : IAgentJsonClient
    {
        public ConcurrentQueue<string> Prompts { get; } = new();

        public async Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Prompts.Enqueue(userPrompt);
            if (onCall is not null) await onCall();
            object result = typeof(T) == typeof(TaskPlan) ? new TaskPlan()
                : typeof(T) == typeof(CodePatch) ? new CodePatch()
                : typeof(T) == typeof(ReviewResult) ? new ReviewResult { Approved = true }
                : typeof(T) == typeof(PatchJudgeDecision) ? new PatchJudgeDecision()
                : throw new InvalidOperationException(typeof(T).Name);
            return (T)result;
        }
    }
}
