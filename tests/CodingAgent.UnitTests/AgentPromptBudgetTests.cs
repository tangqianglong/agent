using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class AgentPromptBudgetTests
{
    [Fact]
    public async Task Planner_QueueFullRejectsBeforeLlmDispatch()
    {
        await using var saturation = await SaturatedPromptMemoryGate.CreateAsync();
        var client = new RecordingJsonClient();
        var sut = new PlannerAgent(
            client,
            new AgentOptions { MaxAgentPromptCharacters = 1 },
            saturation.Gate);

        await AssertQueueFullAsync(() => sut.CreatePlanAsync(
            new PlannerContext("requirement", new ProjectIndex(), []),
            CancellationToken.None));

        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task Developer_QueueFullRejectsBeforeLlmDispatch()
    {
        await using var saturation = await SaturatedPromptMemoryGate.CreateAsync();
        var client = new RecordingJsonClient();
        var sut = new DeveloperAgent(
            client,
            new AgentOptions { MaxAgentPromptCharacters = 1 },
            tools: null,
            conversationMemory: null,
            saturation.Gate);

        await AssertQueueFullAsync(() => sut.CreatePatchAsync(
            CreateDeveloperContext(),
            CancellationToken.None));

        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task PatchJudge_QueueFullRejectsBeforeLlmDispatch()
    {
        await using var saturation = await SaturatedPromptMemoryGate.CreateAsync();
        var client = new RecordingJsonClient();
        var sut = new PatchJudgeAgent(
            client,
            new AgentOptions { MaxAgentPromptCharacters = 1 },
            saturation.Gate);
        var step = CreateStep();
        var candidate = new PatchCandidate
        {
            CandidateId = "candidate-1",
            Patch = new CodePatch { WorkItemId = step.Id }
        };
        var context = new PatchJudgeContext(
            "requirement",
            new TaskPlan { Goal = "goal", Steps = [step] },
            step,
            new ProjectIndex(),
            [candidate],
            null,
            null);

        await AssertQueueFullAsync(() => sut.SelectBestAsync(context, CancellationToken.None));

        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task Reviewer_QueueFullRejectsBeforeFanOutDispatch()
    {
        await using var saturation = await SaturatedPromptMemoryGate.CreateAsync();
        var client = new RecordingJsonClient();
        var sut = new ReviewerAgent(
            client,
            new AgentOptions { MaxAgentPromptCharacters = 1, ReviewerFanOut = 1 },
            saturation.Gate);

        await AssertQueueFullAsync(() => sut.ReviewAsync(
            CreateReviewerContext(),
            CancellationToken.None));

        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task Developer_KeepsTargetFile_WhenOptionalContextDoesNotFit()
    {
        var target = File("src/Target.cs", "TARGET-CONTENT");
        var optional = File("src/Optional.cs", "OPTIONAL-CONTENT");
        var targetBlockLength = $"\n--- FILE {target.RelativePath} SHA256={target.ContentHash} ---\n{target.Content}\n--- END FILE ---\n".Length;
        var client = new RecordingJsonClient();
        var sut = new DeveloperAgent(client, new AgentOptions
        {
            MaxDeveloperContextCharacters = targetBlockLength,
            MaxAgentPromptCharacters = 10_000
        });

        await sut.CreatePatchAsync(CreateDeveloperContext(target, optional), CancellationToken.None);

        Assert.Equal(1, client.CallCount);
        Assert.Contains(target.Content, client.LastUserPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(optional.Content, client.LastUserPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Developer_RejectsTargetFileThatCannotFit_BeforeCallingLlm()
    {
        var target = File("src/Target.cs", new string('x', 200));
        var client = new RecordingJsonClient();
        var sut = new DeveloperAgent(client, new AgentOptions
        {
            MaxDeveloperContextCharacters = 20,
            MaxAgentPromptCharacters = 10_000
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CreatePatchAsync(CreateDeveloperContext(target), CancellationToken.None));

        Assert.Contains("目标文件", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task Reviewer_RejectsOversizedPrompt_BeforeFanOutCalls()
    {
        var client = new RecordingJsonClient();
        var sut = new ReviewerAgent(client, new AgentOptions
        {
            ReviewerFanOut = 4,
            MaxAgentPromptCharacters = 10
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.ReviewAsync(CreateReviewerContext(), CancellationToken.None));

        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task PatchJudge_RejectsOversizedPrompt_BeforeCallingLlm()
    {
        var client = new RecordingJsonClient();
        var sut = new PatchJudgeAgent(client, new AgentOptions { MaxAgentPromptCharacters = 10 });
        var step = CreateStep();
        var plan = new TaskPlan { Goal = "goal", Steps = [step] };
        var candidate = new PatchCandidate
        {
            CandidateId = "candidate-1",
            Patch = new CodePatch { WorkItemId = step.Id }
        };
        var context = new PatchJudgeContext("requirement", plan, step, new ProjectIndex(), [candidate], null, null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.SelectBestAsync(context, CancellationToken.None));

        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task PatchJudge_RejectsAggregateCandidateInputBeforeSerializationAndLlmCall()
    {
        var client = new RecordingJsonClient();
        var options = new AgentOptions
        {
            MaxAgentPromptCharacters = 10_000,
            MaxPatchJudgeInputCharacters = 100
        };
        var sut = new PatchJudgeAgent(client, options);
        var step = CreateStep();
        var plan = new TaskPlan { Goal = "goal", Steps = [step] };
        var candidates = Enumerable.Range(1, 2).Select(index => new PatchCandidate
        {
            CandidateId = $"candidate-{index}",
            Strategy = "bounded",
            Patch = new CodePatch
            {
                WorkItemId = step.Id,
                Changes =
                [
                    new FilePatch
                    {
                        FilePath = $"src/Target{index}.cs",
                        Operation = PatchOperation.Update,
                        NewContent = new string('x', 80)
                    }
                ]
            }
        }).ToArray();
        var context = new PatchJudgeContext("requirement", plan, step, new ProjectIndex(), candidates, null, null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.SelectBestAsync(context, CancellationToken.None));

        Assert.Contains("候选输入", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, client.CallCount);
    }

    private static async Task AssertQueueFullAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<AgentPromptMemoryAdmissionRejectedException>(action);
        Assert.Equal(AgentPromptMemoryAdmissionFailure.QueueFull, error.Failure);
    }

    private static DeveloperContext CreateDeveloperContext(params ProjectFileEntry[] files)
    {
        var step = CreateStep();
        var plan = new TaskPlan { Goal = "goal", Steps = [step] };
        var index = new ProjectIndex { Files = [.. files] };
        return new DeveloperContext(step, plan, index, null, null);
    }

    private static ReviewerContext CreateReviewerContext()
    {
        var step = CreateStep();
        var plan = new TaskPlan { Goal = "goal", Steps = [step] };
        var patch = new CodePatch
        {
            WorkItemId = step.Id,
            Changes = [new FilePatch { FilePath = "src/Target.cs", Operation = PatchOperation.Update }]
        };
        return new ReviewerContext("requirement", plan, step, patch, new ProjectIndex());
    }

    private static TaskStep CreateStep() => new()
    {
        Id = "step-1",
        Title = "Update target",
        Description = "Change target behavior",
        Module = "Core",
        TargetFiles = ["src/Target.cs"],
        AllowedPaths = ["src/**"],
        AcceptanceCriteria = ["Builds"]
    };

    private static ProjectFileEntry File(string path, string content) => new()
    {
        RelativePath = path,
        Extension = ".cs",
        ContentHash = "hash",
        Content = content,
        Size = content.Length
    };

    private sealed class SaturatedPromptMemoryGate : IAsyncDisposable
    {
        private readonly IDisposable _holder;
        private readonly CancellationTokenSource _waiterCancellation;
        private readonly Task<IDisposable> _waiter;

        private SaturatedPromptMemoryGate(
            AgentPromptMemoryGate gate,
            IDisposable holder,
            CancellationTokenSource waiterCancellation,
            Task<IDisposable> waiter)
        {
            Gate = gate;
            _holder = holder;
            _waiterCancellation = waiterCancellation;
            _waiter = waiter;
        }

        public AgentPromptMemoryGate Gate { get; }

        public static async Task<SaturatedPromptMemoryGate> CreateAsync()
        {
            var gate = new AgentPromptMemoryGate(
                capacityCharacters: 1,
                maximumWaiters: 1,
                admissionTimeout: TimeSpan.FromMinutes(1));
            var holder = await gate.AcquireAsync(1, CancellationToken.None);
            var waiterCancellation = new CancellationTokenSource();
            var waiter = gate.AcquireAsync(1, waiterCancellation.Token).AsTask();
            Assert.False(waiter.IsCompleted);
            Assert.Equal(1, gate.WaitingCount);
            return new SaturatedPromptMemoryGate(gate, holder, waiterCancellation, waiter);
        }

        public async ValueTask DisposeAsync()
        {
            _waiterCancellation.Cancel();
            try
            {
                using var unexpectedLease = await _waiter;
            }
            catch (OperationCanceledException)
            {
                // Expected cleanup of the intentionally saturated queue.
            }
            finally
            {
                _holder.Dispose();
                _waiterCancellation.Dispose();
            }
        }
    }

    private sealed class RecordingJsonClient : IAgentJsonClient
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public string LastUserPrompt { get; private set; } = string.Empty;

        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            LastUserPrompt = userPrompt;
            object result = typeof(T) == typeof(CodePatch)
                ? new CodePatch()
                : throw new InvalidOperationException($"Unexpected LLM call for {typeof(T).Name}.");
            return Task.FromResult((T)result);
        }
    }
}
