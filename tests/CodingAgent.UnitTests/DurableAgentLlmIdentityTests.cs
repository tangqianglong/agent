using System.Collections.Concurrent;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class DurableAgentLlmIdentityTests
{
    [Fact]
    public async Task Planner_UsesStableStrictReplayContext()
    {
        var client = new StrictContextClient(CreateResponse);
        var sut = new PlannerAgent(client, new AgentOptions());
        var context = new PlannerContext("Update target", new ProjectIndex { Summary = "one project" }, []);

        await sut.CreatePlanAsync(context, CancellationToken.None);
        await sut.CreatePlanAsync(context, CancellationToken.None);

        var operations = client.Operations.ToArray();
        Assert.Equal(2, operations.Length);
        Assert.Equal(operations[0], operations[1]);
        Assert.Equal(LlmOperationContext.PlannerCreatePlan, operations[0]);
        AssertBoundedIdentity(operations[0]);
        Assert.Equal(0, client.LegacyCalls);
    }

    [Fact]
    public async Task DeveloperPatch_UsesStableBoundedContext_AndSeparatesCandidateRepairAndStep()
    {
        var client = new StrictContextClient(CreateResponse);
        var sut = new DeveloperAgent(client, new AgentOptions());

        await sut.CreatePatchAsync(CreateDeveloperContext(), CancellationToken.None);
        await sut.CreatePatchAsync(CreateDeveloperContext(), CancellationToken.None);
        await sut.CreatePatchAsync(CreateDeveloperContext(candidateId: "step-1-a1-c2"), CancellationToken.None);
        await sut.CreatePatchAsync(CreateDeveloperContext(
            candidateId: "step-1-a2-c1",
            previousReview: new ReviewResult { Approved = false }), CancellationToken.None);
        await sut.CreatePatchAsync(CreateDeveloperContext(
            candidateId: "step-1-a2-c1",
            validationFeedback: "build failed"), CancellationToken.None);
        await sut.CreatePatchAsync(CreateDeveloperContext(
            workItemId: "step-2",
            candidateId: "step-2-a1-c1"), CancellationToken.None);

        var operations = client.Operations.ToArray();
        Assert.Equal(6, operations.Length);
        Assert.Equal(operations[0], operations[1]);
        Assert.NotEqual(LogicalKey(operations[0]), LogicalKey(operations[2]));
        Assert.NotEqual(LogicalKey(operations[0]), LogicalKey(operations[3]));
        Assert.NotEqual(LogicalKey(operations[3]), LogicalKey(operations[4]));
        Assert.NotEqual(LogicalKey(operations[0]), LogicalKey(operations[5]));
        Assert.Equal("patch/final", operations[0].ActionKey);
        Assert.Contains("/candidate/", operations[0].NodeKey, StringComparison.Ordinal);
        Assert.Contains("/review-repair/", operations[3].NodeKey, StringComparison.Ordinal);
        Assert.Contains("/validation-repair/", operations[4].NodeKey, StringComparison.Ordinal);
        Assert.DoesNotContain("step-1", operations[0].NodeKey, StringComparison.Ordinal);
        Assert.DoesNotContain("step-1-a1-c1", operations[0].NodeKey, StringComparison.Ordinal);
        Assert.All(operations, AssertBoundedIdentity);
        Assert.Equal(0, client.LegacyCalls);
    }

    [Fact]
    public async Task DeveloperSession_UsesOneStableNonCollidingContextPerSemanticRound()
    {
        var firstClient = new StrictDeveloperActionClient(CreateSessionActions());
        var first = new DeveloperAgent(
            firstClient,
            new AgentOptions { MaxDeveloperToolRounds = 5, MaxDeveloperLlmCalls = 5 },
            new SessionTools());
        var context = CreateDeveloperContext(candidateId: "step-1-a3-c2", validationFeedback: "tests failed");

        await first.RunSessionAsync(context, Guid.NewGuid(), new NullProgressReporter(), CancellationToken.None);

        var secondClient = new StrictDeveloperActionClient(CreateSessionActions());
        var second = new DeveloperAgent(
            secondClient,
            new AgentOptions { MaxDeveloperToolRounds = 5, MaxDeveloperLlmCalls = 5 },
            new SessionTools());
        await second.RunSessionAsync(context, Guid.NewGuid(), new NullProgressReporter(), CancellationToken.None);

        var firstOperations = firstClient.Operations.ToArray();
        var secondOperations = secondClient.Operations.ToArray();
        Assert.Equal(5, firstOperations.Length);
        Assert.Equal(firstOperations, secondOperations);
        Assert.Equal(5, firstOperations.Select(LogicalKey).Distinct().Count());
        Assert.Equal(
            ["session/action/0001", "session/action/0002", "session/action/0003", "session/action/0004", "session/action/0005"],
            firstOperations.Select(operation => operation.ActionKey));
        Assert.All(firstOperations, operation =>
        {
            Assert.Contains("/validation-repair/", operation.NodeKey, StringComparison.Ordinal);
            Assert.Equal("developer-action", operation.ResponseContractId);
            AssertBoundedIdentity(operation);
        });
        Assert.Equal(0, firstClient.LegacyCalls);
        Assert.Equal(0, secondClient.LegacyCalls);
    }

    [Fact]
    public async Task PatchJudge_UsesWorkItemAndOrderIndependentCandidateSetIdentity()
    {
        var client = new StrictContextClient(CreateResponse);
        var sut = new PatchJudgeAgent(client, new AgentOptions());
        var first = CreateJudgeContext("step-1", "candidate-b", "candidate-a");
        var reordered = CreateJudgeContext("step-1", "candidate-a", "candidate-b");
        var changedSet = CreateJudgeContext("step-1", "candidate-a", "candidate-c");
        var changedStep = CreateJudgeContext("step-2", "candidate-a", "candidate-b");

        await sut.SelectBestAsync(first, CancellationToken.None);
        await sut.SelectBestAsync(reordered, CancellationToken.None);
        await sut.SelectBestAsync(changedSet, CancellationToken.None);
        await sut.SelectBestAsync(changedStep, CancellationToken.None);

        var operations = client.Operations.ToArray();
        Assert.Equal(4, operations.Length);
        Assert.Equal(operations[0], operations[1]);
        Assert.NotEqual(operations[0].ActionKey, operations[2].ActionKey);
        Assert.NotEqual(operations[0].NodeKey, operations[3].NodeKey);
        Assert.DoesNotContain("candidate-a", operations[0].ActionKey, StringComparison.Ordinal);
        Assert.All(operations, AssertBoundedIdentity);
        Assert.Equal(0, client.LegacyCalls);
    }

    [Fact]
    public async Task Reviewer_UsesPatchIdentityAndDistinctStableSpecialistActions()
    {
        var client = new StrictContextClient(CreateResponse);
        var sut = new ReviewerAgent(client, new AgentOptions { ReviewerFanOut = 4 });
        var original = CreateReviewerContext("step-1", "return 1;");

        await sut.ReviewAsync(original, CancellationToken.None);
        var firstOperations = client.Operations.ToArray();

        await sut.ReviewAsync(CreateReviewerContext("step-1", "return 1;"), CancellationToken.None);
        var repeatedOperations = client.Operations.ToArray().Skip(4).Take(4).ToArray();

        await sut.ReviewAsync(CreateReviewerContext("step-1", "return 2;"), CancellationToken.None);
        var changedPatchOperations = client.Operations.ToArray().Skip(8).Take(4).ToArray();

        Assert.Equal(4, firstOperations.Length);
        Assert.Equal(
            firstOperations.Select(LogicalKey).OrderBy(key => key.NodeKey).ThenBy(key => key.ActionKey),
            repeatedOperations.Select(LogicalKey).OrderBy(key => key.NodeKey).ThenBy(key => key.ActionKey));
        Assert.Single(firstOperations.Select(operation => operation.NodeKey).Distinct(StringComparer.Ordinal));
        Assert.Equal(4, firstOperations.Select(operation => operation.ActionKey).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(
            changedPatchOperations[0].NodeKey,
            firstOperations.Select(operation => operation.NodeKey),
            StringComparer.Ordinal);
        Assert.All(firstOperations.Concat(changedPatchOperations), AssertBoundedIdentity);
        Assert.Equal(0, client.LegacyCalls);
    }

    [Fact]
    public async Task Agents_FailClosedForInvalidOrOversizedBusinessIdentities()
    {
        var developerClient = new StrictContextClient(CreateResponse);
        var developer = new DeveloperAgent(developerClient, new AgentOptions());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => developer.CreatePatchAsync(
            CreateDeveloperContext(candidateId: new string('x', 513)),
            CancellationToken.None));
        Assert.Empty(developerClient.Operations);
        Assert.Equal(0, developerClient.LegacyCalls);

        var judgeClient = new StrictContextClient(CreateResponse);
        var judge = new PatchJudgeAgent(judgeClient, new AgentOptions());
        await Assert.ThrowsAsync<ArgumentException>(() => judge.SelectBestAsync(
            CreateJudgeContext("step-1", "candidate-a", "candidate\nsecret"),
            CancellationToken.None));
        Assert.Empty(judgeClient.Operations);
        Assert.Equal(0, judgeClient.LegacyCalls);

        var reviewerClient = new StrictContextClient(CreateResponse);
        var reviewer = new ReviewerAgent(reviewerClient, new AgentOptions { ReviewerFanOut = 1 });
        var mismatched = CreateReviewerContext("step-1", "return 1;");
        mismatched.Patch.WorkItemId = "step-2";
        await Assert.ThrowsAsync<ArgumentException>(() => reviewer.ReviewAsync(mismatched, CancellationToken.None));
        Assert.Empty(reviewerClient.Operations);
        Assert.Equal(0, reviewerClient.LegacyCalls);
    }

    private static (string NodeKey, string ActionKey) LogicalKey(LlmOperationContext operation) =>
        (operation.NodeKey, operation.ActionKey);

    private static void AssertBoundedIdentity(LlmOperationContext operation)
    {
        Assert.InRange(operation.NodeKey.Length, 1, 400);
        Assert.InRange(operation.ActionKey.Length, 1, 400);
        Assert.DoesNotContain('\n', operation.NodeKey);
        Assert.DoesNotContain('\n', operation.ActionKey);
    }

    private static object CreateResponse(Type responseType)
    {
        if (responseType == typeof(TaskPlan))
            return new TaskPlan { Goal = "goal" };
        if (responseType == typeof(CodePatch))
            return new CodePatch { WorkItemId = "step-1" };
        if (responseType == typeof(PatchJudgeDecision))
            return new PatchJudgeDecision { SelectedCandidateId = "candidate-a" };
        if (responseType == typeof(ReviewResult))
            return new ReviewResult { Approved = true, Summary = "ok" };
        throw new InvalidOperationException($"Unexpected response type {responseType.Name}.");
    }

    private static DeveloperContext CreateDeveloperContext(
        string workItemId = "step-1",
        string? candidateId = "step-1-a1-c1",
        ReviewResult? previousReview = null,
        string? validationFeedback = null)
    {
        var step = CreateStep(workItemId);
        return new DeveloperContext(
            step,
            new TaskPlan { Goal = "goal", Steps = [step] },
            new ProjectIndex(),
            previousReview,
            validationFeedback,
            candidateId,
            "minimal");
    }

    private static PatchJudgeContext CreateJudgeContext(string workItemId, params string[] candidateIds)
    {
        var step = CreateStep(workItemId);
        var candidates = candidateIds.Select(candidateId => new PatchCandidate
        {
            CandidateId = candidateId,
            Strategy = "minimal",
            Patch = new CodePatch { WorkItemId = workItemId }
        }).ToArray();
        return new PatchJudgeContext(
            "requirement",
            new TaskPlan { Goal = "goal", Steps = [step] },
            step,
            new ProjectIndex(),
            candidates,
            null,
            null);
    }

    private static ReviewerContext CreateReviewerContext(string workItemId, string newContent)
    {
        var step = CreateStep(workItemId);
        var patch = new CodePatch
        {
            WorkItemId = workItemId,
            AuthorRole = "Developer",
            Changes =
            [
                new FilePatch
                {
                    FilePath = "src/Target.cs",
                    Operation = PatchOperation.Update,
                    OriginalContentHash = new string('a', 64),
                    NewContent = newContent
                }
            ]
        };
        return new ReviewerContext(
            "requirement",
            new TaskPlan { Goal = "goal", Steps = [step] },
            step,
            patch,
            new ProjectIndex());
    }

    private static TaskStep CreateStep(string id) => new()
    {
        Id = id,
        Title = "Update target",
        Description = "Change target behavior",
        RequiredRole = "Developer",
        TargetFiles = ["src/Target.cs"],
        AllowedPaths = ["src/**"],
        AcceptanceCriteria = ["Builds"]
    };

    private static DeveloperAction[] CreateSessionActions() =>
    [
        new ApplyTextEditsAction
        {
            Edits =
            [
                new TextEdit
                {
                    FilePath = "src/New.cs",
                    Operation = PatchOperation.Create,
                    Replacement = "internal sealed class NewType { }"
                }
            ]
        },
        new BuildAction(),
        new TestAction(),
        new GetDiffAction(),
        new FinishAction { Summary = "done" }
    ];

    private sealed class StrictContextClient(Func<Type, object> responseFactory) : IAgentJsonClient
    {
        private int _legacyCalls;
        public int LegacyCalls => Volatile.Read(ref _legacyCalls);
        public ConcurrentQueue<LlmOperationContext> Operations { get; } = [];

        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _legacyCalls);
            throw new InvalidOperationException("Legacy LLM overload must not be used by production agents.");
        }

        public Task<T> CompleteAsync<T>(
            LlmOperationContext operation,
            AgentModelPurpose purpose,
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken)
        {
            Operations.Enqueue(operation);
            return Task.FromResult((T)responseFactory(typeof(T)));
        }
    }

    private sealed class StrictDeveloperActionClient(IEnumerable<DeveloperAction> actions) : IAgentJsonClient
    {
        private readonly Queue<DeveloperAction> _actions = new(actions);
        private int _legacyCalls;
        public int LegacyCalls => Volatile.Read(ref _legacyCalls);
        public ConcurrentQueue<LlmOperationContext> Operations { get; } = [];

        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _legacyCalls);
            throw new InvalidOperationException("Legacy LLM overload must not be used by production agents.");
        }

        public Task<T> CompleteAsync<T>(
            LlmOperationContext operation,
            AgentModelPurpose purpose,
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken)
        {
            Assert.Equal(typeof(DeveloperAction), typeof(T));
            Operations.Enqueue(operation);
            return Task.FromResult((T)(object)_actions.Dequeue());
        }
    }

    private sealed class SessionTools : IDeveloperToolExecutor
    {
        public Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new DeveloperToolSession { Context = context });

        public Task<DeveloperObservation> ExecuteAsync(
            DeveloperToolSession session,
            DeveloperAction action,
            CancellationToken cancellationToken)
        {
            var edits = action is ApplyTextEditsAction apply
                ? apply.Edits.Select(edit => new TextEditResult
                {
                    FilePath = edit.FilePath,
                    Operation = edit.Operation
                }).ToList()
                : [];
            return Task.FromResult(new DeveloperObservation
            {
                ActionType = action.GetType().Name.Replace("Action", string.Empty, StringComparison.Ordinal),
                Success = true,
                ProducedNewInformation = true,
                Summary = "ok",
                Edits = edits,
                Command = action is BuildAction or TestAction
                    ? new CommandResult
                    {
                        Status = CommandExecutionStatus.Succeeded,
                        FileName = "dotnet",
                        Arguments = action is BuildAction ? "build" : "test",
                        ExitCode = 0
                    }
                    : null
            });
        }

        public Task<CodePatch> CreatePatchAsync(
            DeveloperToolSession session,
            string summary,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CodePatch
            {
                WorkItemId = session.Context.WorkItem.Id,
                Summary = summary,
                Changes = [new FilePatch { FilePath = "src/New.cs", Operation = PatchOperation.Create }]
            });

        public Task CloseAsync(DeveloperToolSession session, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NullProgressReporter : IAgentRunProgressReporter
    {
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
