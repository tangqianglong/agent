using System.Collections.Concurrent;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class ReviewerAgentTests
{
    [Fact]
    public async Task ReviewAsync_FansOutInParallel_AndMergesBlockingIssues()
    {
        var client = new QueueJsonClient(
            Approved("correctness ok"),
            Rejected("security issue", new ReviewIssue
            {
                FilePath = "src/UserService.cs",
                Line = 12,
                Severity = ReviewSeverity.High,
                Category = ReviewCategory.Security,
                Problem = "Untrusted SQL is concatenated.",
                Suggestion = "Use a parameterized command."
            }),
            Approved("performance ok"),
            Approved("tests ok"));
        var sut = new ReviewerAgent(client, new AgentOptions { ReviewerFanOut = 4 });

        var result = await sut.ReviewAsync(CreateContext(), CancellationToken.None);

        Assert.False(result.Approved);
        Assert.Equal("ParallelReviewPanel", result.ReviewerRole);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(ReviewSeverity.High, issue.Severity);
        Assert.Equal(4, client.CallCount);
        Assert.Contains("SecurityReviewer", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewAsync_WithSingleSpecialist_PreservesCompatibility()
    {
        var client = new QueueJsonClient(Approved("all good"));
        var sut = new ReviewerAgent(client, new AgentOptions { ReviewerFanOut = 1 });

        var result = await sut.ReviewAsync(CreateContext(), CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Equal("CorrectnessArchitect", result.ReviewerRole);
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task ReviewAsync_IncludesExistingTargetContentSoUnchangedRequirementsCanBeVerified()
    {
        var client = new QueueJsonClient(Approved("existing ignore file satisfies requirement"));
        var sut = new ReviewerAgent(client, new AgentOptions { ReviewerFanOut = 1 });
        var context = CreateContext();
        context.WorkItem.TargetFiles.Add(".gitignore");
        context.ProjectIndex.Files.Add(new ProjectFileEntry
        {
            RelativePath = ".gitignore",
            ContentHash = "HASH",
            Content = "bin/\nobj/\nTestResults/"
        });

        var result = await sut.ReviewAsync(context, CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Contains("CURRENT TARGET .gitignore", client.UserPrompts.Single(), StringComparison.Ordinal);
        Assert.Contains("TestResults/", client.UserPrompts.Single(), StringComparison.Ordinal);
        Assert.Contains("已存在且未修改", client.SystemPrompts.Single(), StringComparison.Ordinal);
    }

    private static ReviewerContext CreateContext()
    {
        var step = new TaskStep
        {
            Id = "backend",
            Title = "Update user service",
            Description = "Add registration",
            Module = "Users",
            AllowedPaths = ["src/**"],
            TargetFiles = ["src/UserService.cs"],
            AcceptanceCriteria = ["Builds"]
        };
        var plan = new TaskPlan { Goal = "Register users", Steps = [step] };
        var patch = new CodePatch
        {
            WorkItemId = step.Id,
            Changes = [new FilePatch { FilePath = "src/UserService.cs", Operation = PatchOperation.Update }]
        };
        return new ReviewerContext("Add registration", plan, step, patch, new ProjectIndex());
    }

    private static ReviewResult Approved(string summary) => new() { Approved = true, Summary = summary };

    private static ReviewResult Rejected(string summary, ReviewIssue issue) =>
        new() { Approved = false, Summary = summary, Issues = [issue] };

    private sealed class QueueJsonClient(params ReviewResult[] results) : IAgentJsonClient
    {
        private readonly ConcurrentQueue<ReviewResult> _results = new(results);
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public ConcurrentBag<string> SystemPrompts { get; } = [];
        public ConcurrentBag<string> UserPrompts { get; } = [];

        public async Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            SystemPrompts.Add(systemPrompt);
            UserPrompts.Add(userPrompt);
            // 让所有专家调用都有机会同时进入，验证实现没有串行等待每个专家。
            await Task.Delay(10, cancellationToken);
            if (!_results.TryDequeue(out var result)) throw new InvalidOperationException("No queued review result.");
            return (T)(object)result;
        }
    }
}
