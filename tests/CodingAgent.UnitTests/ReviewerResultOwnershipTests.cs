using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed class ReviewerResultOwnershipTests
{
    private static readonly string[] Roles = ["CorrectnessArchitect", "SecurityReviewer", "PerformanceReviewer", "TestReliabilityReviewer"];
    private static readonly string[] IssueFields = ["FilePath", "Line", "Severity", "Category", "Problem", "Suggestion"];
    private const int PromptLimit = 20_000;

    public static IEnumerable<object[]> RetainedMutations()
    {
        string[] mutations = ["Approved", "Summary", "ReviewerRole", "ClearIssues", "ReplaceIssues", "ReplaceIssue", "AddIssue", .. IssueFields];
        foreach (var fanOut in new[] { 2, 4 })
        foreach (var deferred in new[] { false, true })
        foreach (var mutation in mutations) yield return [fanOut, deferred, mutation];
    }

    [Theory]
    [MemberData(nameof(RetainedMutations))]
    public async Task CompletedSpecialistCannotBeRewrittenByLaterCallback(int fanOut, bool deferred, string mutation)
    {
        var first = FirstReview(mutation);
        var expected = ExpectedPanel(fanOut, FirstReview(mutation));
        var pending = new TaskCompletionSource<ReviewResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new Client((call, _) =>
        {
            if (call == 0) return Task.FromResult(first);
            if (call == 1)
            {
                if (deferred) return pending.Task;
                MutateReview(first, mutation);
            }
            return Task.FromResult(Accepted(call));
        });
        var gate = new Gate();
        var context = Context();
        var running = new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(context, CancellationToken.None);
        Assert.Equal(fanOut, client.Calls.Count);
        if (deferred)
        {
            // The first synchronous completion has been consumed; another expert is still live.
            Assert.False(running.IsCompleted);
            Assert.Equal(0, gate.Disposals);
            MutateReview(first, mutation);
            pending.SetResult(Accepted(1));
        }
        var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Json(expected), Json(result));
        VerifyInvocation(client, gate, context, fanOut, CancellationToken.None);
    }

    public static IEnumerable<object[]> IssueDirections()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var producerToResult in new[] { false, true })
        foreach (var field in IssueFields) yield return [fanOut, producerToResult, field];
    }

    [Theory]
    [MemberData(nameof(IssueDirections))]
    public async Task ReturnedIssueAndProducerIssueHaveIndependentOwnership(int fanOut, bool producerToResult, string field)
    {
        var producer = FirstReview("Severity");
        var issue = Assert.Single(producer.Issues);
        var client = new Client((call, _) => Task.FromResult(call == 0 ? producer : Accepted(call)));
        var result = await new ReviewerAgent(client, Options(fanOut)).ReviewAsync(Context(), CancellationToken.None);
        var untouched = producerToResult ? result : producer;
        var expected = Json(untouched);
        MutateIssue(producerToResult ? issue : Assert.Single(result.Issues), field);
        Assert.Equal(expected, Json(untouched));
    }

    [Theory]
    [InlineData(1, false)] [InlineData(1, true)]
    [InlineData(2, false)] [InlineData(2, true)]
    [InlineData(3, false)] [InlineData(3, true)]
    [InlineData(4, false)] [InlineData(4, true)]
    public async Task ConsumingReviewDoesNotWriteBackRoleOrNormalizeProducer(int fanOut, bool nullIssues)
    {
        var producer = Accepted(0);
        if (nullIssues) producer.Issues = null!;
        var before = Json(producer);
        var client = new Client((_, _) => Task.FromResult(producer));
        var result = await new ReviewerAgent(client, Options(fanOut)).ReviewAsync(Context(), CancellationToken.None);
        Assert.Equal(before, Json(producer));
        Assert.True(result.Approved);
        Assert.Empty(result.Issues);
        Assert.Equal(string.Join(" | ", Roles.Take(fanOut).Select(role => $"[{role}] accepted-0")), result.Summary);
    }

    [Theory]
    [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task ReusedResultObjectIsCapturedAtEachSpecialistCompletion(int fanOut)
    {
        var producer = new ReviewResult { ReviewerRole = "model-role" };
        var issue = new ReviewIssue();
        producer.Issues.Add(issue);
        var client = new Client((call, _) =>
        {
            producer.Approved = call != 0;
            producer.Summary = $"expert-{call}";
            issue.FilePath = $"src/{call}.cs";
            issue.Line = call;
            issue.Severity = call == 0 ? ReviewSeverity.High : ReviewSeverity.Low;
            issue.Category = ReviewCategory.Security;
            issue.Problem = $"problem-{call}";
            issue.Suggestion = $"fix-{call}";
            return Task.FromResult(producer);
        });
        var result = await new ReviewerAgent(client, Options(fanOut)).ReviewAsync(Context(), CancellationToken.None);
        Assert.False(result.Approved);
        Assert.Equal(fanOut, result.Issues.Count);
        Assert.Equal(string.Join(" | ", Roles.Take(fanOut).Select((role, i) => $"[{role}] expert-{i}")), result.Summary);
        for (var i = 0; i < fanOut; i++)
        {
            var captured = Assert.Single(result.Issues, x => x.FilePath == $"src/{i}.cs");
            Assert.Equal(i, captured.Line);
            Assert.Equal(i == 0 ? ReviewSeverity.High : ReviewSeverity.Low, captured.Severity);
            Assert.Equal($"problem-{i}", captured.Problem);
            Assert.Equal($"fix-{i}", captured.Suggestion);
        }
        Assert.Equal("model-role", producer.ReviewerRole);
    }

    public static IEnumerable<object[]> SeverityCases()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var severity in Enum.GetValues<ReviewSeverity>()) yield return [fanOut, severity];
    }

    [Theory]
    [MemberData(nameof(SeverityCases))]
    public async Task StableInputRetainsSeverityApprovalRule(int fanOut, ReviewSeverity severity)
    {
        var first = FirstReview("Severity");
        first.Issues[0].Severity = severity;
        var client = new Client((call, _) => Task.FromResult(call == 0 ? first : Accepted(call)));
        var gate = new Gate();
        var context = Context();
        var result = await new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(context, CancellationToken.None);
        Assert.Equal(severity < ReviewSeverity.Medium, result.Approved);
        Assert.Equal(severity, Assert.Single(result.Issues).Severity);
        VerifyInvocation(client, gate, context, fanOut, CancellationToken.None);
    }

    public static IEnumerable<object[]> RejectionCases()
    {
        for (var fanOut = 1; fanOut <= 4; fanOut++)
        for (var rejected = 0; rejected < fanOut; rejected++) yield return [fanOut, rejected];
    }

    [Theory]
    [MemberData(nameof(RejectionCases))]
    public async Task NegativeVerdictWithoutIssuesStillRejects(int fanOut, int rejected)
    {
        var client = new Client((call, _) =>
        {
            var review = Accepted(call);
            review.Approved = call != rejected;
            return Task.FromResult(review);
        });
        var result = await new ReviewerAgent(client, Options(fanOut)).ReviewAsync(Context(), CancellationToken.None);
        Assert.False(result.Approved);
        Assert.Empty(result.Issues);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task StableInputRetainsDeduplicationHighestSeverityAndOrdering(int fanOut)
    {
        var client = new Client((call, _) => Task.FromResult(new ReviewResult
        {
            Approved = true,
            Summary = $"  accepted-{call}  ",
            Issues =
            [
                new() { FilePath = "src\\File.cs", Line = 10, Severity = ReviewSeverity.Low, Category = ReviewCategory.Security, Problem = " same issue ", Suggestion = "low" },
                new() { FilePath = "src/file.cs", Line = 10, Severity = ReviewSeverity.High, Category = ReviewCategory.Security, Problem = "SAME ISSUE", Suggestion = $"high-{call}" },
                new() { FilePath = "src/z.cs", Line = 2, Severity = ReviewSeverity.Medium, Category = ReviewCategory.Testing, Problem = "last" },
                new() { FilePath = "src/a.cs", Line = 1, Severity = ReviewSeverity.Medium, Category = ReviewCategory.Testing, Problem = "middle" }
            ]
        }));
        var result = await new ReviewerAgent(client, Options(fanOut)).ReviewAsync(Context(), CancellationToken.None);
        Assert.False(result.Approved);
        Assert.Equal(new[] { "src/file.cs", "src/a.cs", "src/z.cs" }, result.Issues.Select(x => x.FilePath));
        Assert.Equal("high-0", result.Issues[0].Suggestion);
        Assert.Equal(string.Join(" | ", Roles.Take(fanOut).Select((role, i) => $"[{role}] accepted-{i}")), result.Summary);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task AllSpecialistsStartBeforeSettlementAndMergeInSpecialistOrder(int fanOut)
    {
        var completions = Enumerable.Range(0, fanOut).Select(_ => new TaskCompletionSource<ReviewResult>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var client = new Client((call, _) => completions[call].Task);
        var gate = new Gate();
        var context = Context();
        var running = new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(context, CancellationToken.None);
        Assert.Equal(fanOut, client.Calls.Count);
        Assert.False(running.IsCompleted);
        Assert.Equal(0, gate.Disposals);
        for (var i = fanOut - 1; i >= 0; i--) completions[i].SetResult(Accepted(i));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Approved);
        Assert.Equal(string.Join(" | ", Roles.Take(fanOut).Select((role, i) => $"[{role}] accepted-{i}")), result.Summary);
        VerifyInvocation(client, gate, context, fanOut, CancellationToken.None);
    }

    [Theory]
    [InlineData(2, 0, false)] [InlineData(2, 1, false)]
    [InlineData(2, 0, true)] [InlineData(2, 1, true)]
    [InlineData(4, 0, false)] [InlineData(4, 3, false)]
    [InlineData(4, 0, true)] [InlineData(4, 3, true)]
    public async Task FailureOrCancellationWaitsForEverySpecialistAndReleasesReservation(int fanOut, int failed, bool cancelled)
    {
        using var cancellation = new CancellationTokenSource();
        var completions = Enumerable.Range(0, fanOut).Select(_ => new TaskCompletionSource<ReviewResult>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var client = new Client((call, _) => completions[call].Task);
        var gate = new Gate();
        var context = Context();
        var sentinel = new InvalidOperationException("specialist failed");
        var running = new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(context, cancellation.Token);
        Assert.Equal(fanOut, client.Calls.Count);
        if (cancelled) { cancellation.Cancel(); completions[failed].SetCanceled(cancellation.Token); }
        else completions[failed].SetException(sentinel);
        Assert.False(running.IsCompleted);
        Assert.Equal(0, gate.Disposals);
        for (var i = 0; i < fanOut; i++) if (i != failed) completions[i].SetResult(Accepted(i));
        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
        else Assert.Same(sentinel, await Assert.ThrowsAsync<InvalidOperationException>(() => running.WaitAsync(TimeSpan.FromSeconds(5))));
        VerifyInvocation(client, gate, context, fanOut, cancellation.Token);
    }

    [Theory]
    [InlineData(1, false)] [InlineData(1, true)] [InlineData(4, false)] [InlineData(4, true)]
    public async Task AdmissionFailureDoesNotDispatchOrDisposeUnownedReservation(int fanOut, bool cancelled)
    {
        using var cancellation = new CancellationTokenSource();
        if (cancelled) cancellation.Cancel();
        var failure = new InvalidOperationException("admission failed");
        var gate = new Gate { Failure = cancelled ? null : failure, Cancel = cancelled };
        var client = new Client((call, _) => Task.FromResult(Accepted(call)));
        var running = new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(Context(), cancellation.Token);
        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        else Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => running));
        Assert.Empty(client.Calls);
        Assert.Equal(1, gate.Acquires);
        Assert.Equal(PromptLimit * fanOut, gate.Weight);
        Assert.Equal(0, gate.Disposals);
    }

    public static IEnumerable<object[]> MalformedResults()
    {
        foreach (var fanOut in new[] { 1, 4 })
        foreach (var field in new[] { "review", "issue", "FilePath", "Problem", "Summary" }) yield return [fanOut, field];
    }

    [Theory]
    [MemberData(nameof(MalformedResults))]
    public async Task MalformedCollaboratorResultDoesNotBecomeApproval(int fanOut, string field)
    {
        var review = FirstReview("Severity");
        switch (field)
        {
            case "review": review = null!; break;
            case "issue": review.Issues[0] = null!; break;
            case "FilePath": review.Issues[0].FilePath = null!; break;
            case "Problem": review.Issues[0].Problem = null!; break;
            case "Summary": review.Summary = null!; break;
        }
        var client = new Client((call, _) => Task.FromResult(call == 0 ? review : Accepted(call)));
        var gate = new Gate();
        await Assert.ThrowsAsync<NullReferenceException>(() => new ReviewerAgent(client, Options(fanOut), gate).ReviewAsync(Context(), CancellationToken.None));
        Assert.Equal(fanOut, client.Calls.Count);
        Assert.Equal(1, gate.Disposals);
    }

    [Theory]
    [InlineData(1)] [InlineData(4)]
    public async Task ReturnedIssuesAreNotSharedAcrossInvocations(int fanOut)
    {
        var producer = FirstReview("Severity");
        var client = new Client((_, _) => Task.FromResult(producer));
        var sut = new ReviewerAgent(client, Options(fanOut));
        var first = await sut.ReviewAsync(Context(), CancellationToken.None);
        var second = await sut.ReviewAsync(Context(), CancellationToken.None);
        var expected = Json(second);
        Assert.Single(first.Issues).Problem = "caller-edited";
        Assert.Equal(expected, Json(second));
    }

    private static ReviewResult FirstReview(string mutation) => new()
    {
        Approved = mutation != "Approved",
        ReviewerRole = "model-role",
        Summary = " original ",
        Issues = mutation == "Approved" ? [] : [OriginalIssue()]
    };
    private static ReviewIssue OriginalIssue() => new()
    {
        FilePath = "src/original.cs", Line = 17, Severity = ReviewSeverity.High,
        Category = ReviewCategory.Security, Problem = " original problem ", Suggestion = "original suggestion"
    };
    private static ReviewResult Accepted(int call) => new() { Approved = true, ReviewerRole = "model-role", Summary = $"accepted-{call}" };
    private static ReviewResult ExpectedPanel(int fanOut, ReviewResult first) => new()
    {
        Approved = first.Approved && first.Issues.All(issue => issue.Severity < ReviewSeverity.Medium),
        ReviewerRole = fanOut == 1 ? Roles[0] : "ParallelReviewPanel",
        Summary = string.Join(" | ", Roles.Take(fanOut).Select((role, i) => $"[{role}] {(i == 0 ? first.Summary.Trim() : $"accepted-{i}")}")),
        Issues = first.Issues
    };
    private static void MutateReview(ReviewResult review, string mutation)
    {
        switch (mutation)
        {
            case "Approved": review.Approved = true; break;
            case "Summary": review.Summary = "forged summary"; break;
            case "ReviewerRole": review.ReviewerRole = "forged-role"; break;
            case "ClearIssues": review.Issues.Clear(); break;
            case "ReplaceIssues": review.Issues = []; break;
            case "ReplaceIssue": review.Issues[0] = new ReviewIssue { Severity = ReviewSeverity.Info }; break;
            case "AddIssue": review.Issues.Add(new ReviewIssue { Severity = ReviewSeverity.Critical, Problem = "injected" }); break;
            default: MutateIssue(review.Issues[0], mutation); break;
        }
    }
    private static void MutateIssue(ReviewIssue issue, string field)
    {
        switch (field)
        {
            case "FilePath": issue.FilePath = "outside/forged.cs"; break;
            case "Line": issue.Line = 999; break;
            case "Severity": issue.Severity = ReviewSeverity.Info; break;
            case "Category": issue.Category = ReviewCategory.Style; break;
            case "Problem": issue.Problem = "forged problem"; break;
            case "Suggestion": issue.Suggestion = "forged suggestion"; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }
    private static string Json(ReviewResult review) => JsonSerializer.Serialize(review);
    private static AgentOptions Options(int fanOut) => new() { ReviewerFanOut = fanOut, MaxAgentPromptCharacters = PromptLimit };
    private static ReviewerContext Context()
    {
        var step = new TaskStep { Id = "step", Title = "title", Description = "description", AllowedPaths = ["src/**"], TargetFiles = ["src/original.cs"], AcceptanceCriteria = ["preserve review"] };
        var plan = new TaskPlan { Goal = "goal", Steps = [step] };
        var patch = new CodePatch { WorkItemId = step.Id, Summary = "patch", Changes = [new FilePatch { FilePath = "src/original.cs", Operation = PatchOperation.Update }] };
        return new ReviewerContext("requirement", plan, step, patch, new ProjectIndex());
    }
    private static void VerifyInvocation(Client client, Gate gate, ReviewerContext context, int fanOut, CancellationToken token)
    {
        Assert.Equal(fanOut, client.Calls.Count);
        Assert.Single(client.Calls.Select(call => call.Prompt).Distinct(StringComparer.Ordinal));
        var identity = LlmOperationContextFactory.ReviewerPatchIdentity(context.WorkItem.Id, context.Patch);
        for (var i = 0; i < fanOut; i++)
        {
            Assert.Equal(LlmOperationContextFactory.Reviewer(context.WorkItem.Id, identity, Roles[i]), client.Calls[i].Operation);
            Assert.Equal(AgentModelPurpose.Reviewing, client.Calls[i].Purpose);
            Assert.Equal(token, client.Calls[i].Token);
        }
        Assert.Equal(1, gate.Acquires);
        Assert.Equal(PromptLimit * fanOut, gate.Weight);
        Assert.Equal(token, gate.Token);
        Assert.Equal(1, gate.Disposals);
    }
    private sealed class Client(Func<int, CancellationToken, Task<ReviewResult>> respond) : IAgentJsonClient
    {
        public List<(LlmOperationContext Operation, AgentModelPurpose Purpose, string Prompt, CancellationToken Token)> Calls { get; } = [];
        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken token) => throw new NotSupportedException();
        public Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose, string systemPrompt, string userPrompt, CancellationToken token)
        {
            Assert.Equal(typeof(ReviewResult), typeof(T));
            var call = Calls.Count;
            Calls.Add((operation, purpose, userPrompt, token));
            return (Task<T>)(object)respond(call, token);
        }
    }
    private sealed class Gate : IAgentPromptMemoryGate
    {
        public int Acquires, Disposals, Weight;
        public CancellationToken Token;
        public Exception? Failure;
        public bool Cancel;
        public ValueTask<IDisposable> AcquireAsync(int weight, CancellationToken token)
        {
            Acquires++; Weight = weight; Token = token;
            if (Cancel) return ValueTask.FromCanceled<IDisposable>(token);
            if (Failure is not null) return ValueTask.FromException<IDisposable>(Failure);
            return ValueTask.FromResult<IDisposable>(new Reservation(this));
        }
        private sealed class Reservation(Gate owner) : IDisposable { public void Dispose() => owner.Disposals++; }
    }
}
