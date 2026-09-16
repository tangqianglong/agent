using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    public static IEnumerable<object[]> ArtifactOwnershipProducerBoundaries()
    {
        foreach (var session in new[] { false, true })
        foreach (var boundary in new[] { "patch.candidate.created", "patch.judge.started", "judge", "patch.selected",
            "patch.created", "review.started", "reviewer", "review-memory", "review.completed",
            "patch.applied.to.workspace", "validation.started" })
            yield return [session, boundary];
    }

    [Theory]
    [MemberData(nameof(ArtifactOwnershipProducerBoundaries))]
    public async Task ArtifactOwnership_DeveloperRetainedPatchCannotChangeExecution(bool session, string boundary)
    {
        var retained = new List<CodePatch>();
        var originals = new List<string>();
        var reviewed = new List<string>();
        var fired = false;
        void Mutate(string actual)
        {
            if (actual != boundary || fired) return;
            fired = true;
            foreach (var patch in retained) ArtifactOwnershipPoisonPatch(patch);
        }
        var agents = new ArtifactOwnershipAgents
        {
            Develop = context =>
            {
                var patch = ArtifactOwnershipPatch(context);
                retained.Add(patch);
                originals.Add(JsonSerializer.Serialize(patch));
                return Task.FromResult(patch);
            },
            Judge = context => { Mutate("judge"); return ArtifactOwnershipDecision(context); },
            Review = context =>
            {
                Mutate("reviewer");
                reviewed.Add(JsonSerializer.Serialize(context.Patch));
                return ArtifactOwnershipReview(true);
            }
        };
        var memory = new PlanOwnershipMemory(entry => { if (entry.Type == ConversationEntryType.Review) Mutate("review-memory"); });
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()),
            developer: session ? new ArtifactOwnershipSession(agents) : agents, patchJudge: agents,
            developerCandidateCount: 2, conversationMemory: memory);

        var result = await sut.RunAsync(RunPolicyRequest(), new RunPolicyReporter(p => Mutate(p.EventType)), CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(originals[0], Assert.Single(reviewed));
        Assert.Equal(originals[0], JsonSerializer.Serialize(Assert.Single(result.Changes)));
        var candidates = Assert.Single(result.PatchSelections).Candidates;
        Assert.Equal(2, candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            Assert.NotSame(retained[i], candidates[i].Patch);
            Assert.Equal(originals[i], JsonSerializer.Serialize(candidates[i].Patch));
        }
        await ArtifactOwnershipAssertSourceAsync(706);
    }

    public static IEnumerable<object[]> ArtifactOwnershipPatchMutations()
    {
        foreach (var role in new[] { "judge", "reviewer" })
        foreach (var field in new[] { "work-item", "author", "summary", "base", "commands", "changes",
            "path", "operation", "old-hash", "old-content", "new-content", "diff", "reason", "null-changes", "null-file" })
            yield return [role, field];
    }

    [Theory]
    [MemberData(nameof(ArtifactOwnershipPatchMutations))]
    public async Task ArtifactOwnership_SynchronousReadOnlyPatchMutationFailsClosed(string role, string field)
    {
        var fired = false;
        void Mutate(string actual, CodePatch patch)
        {
            if (actual != role) return;
            fired = true;
            ArtifactOwnershipMutateField(patch, field);
        }
        var agents = new ArtifactOwnershipAgents
        {
            Judge = context => { Mutate("judge", context.Candidates[0].Patch); return ArtifactOwnershipDecision(context); },
            Review = context => { Mutate("reviewer", context.Patch); return ArtifactOwnershipReview(true); }
        };
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: role == "judge" ? 2 : 1);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Empty(result.Changes);
        Assert.False(File.Exists(Path.Combine(_project, "Type0.cs")));
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("strategy")]
    [InlineData("valid")]
    [InlineData("score")]
    [InlineData("errors")]
    [InlineData("null-errors")]
    [InlineData("patch")]
    [InlineData("null-patch")]
    [InlineData("swap")]
    [InlineData("null-candidate")]
    public async Task ArtifactOwnership_JudgeCannotRewriteCandidateEnvelope(string field)
    {
        var agents = new ArtifactOwnershipAgents
        {
            Judge = context =>
            {
                var decision = ArtifactOwnershipDecision(context);
                var candidate = context.Candidates[0];
                switch (field)
                {
                    case "id": candidate.CandidateId = "injected-id"; break;
                    case "strategy": candidate.Strategy = "injected-strategy"; break;
                    case "valid": candidate.IsValid = false; break;
                    case "score": candidate.DeterministicScore = double.NaN; break;
                    case "errors": candidate.ValidationErrors.Add("injected-error"); break;
                    case "null-errors": candidate.ValidationErrors = null!; break;
                    case "patch": candidate.Patch = new CodePatch(); break;
                    case "null-patch": candidate.Patch = null!; break;
                    case "swap":
                        var list = Assert.IsAssignableFrom<IList<PatchCandidate>>(context.Candidates);
                        (list[0], list[1]) = (list[1], list[0]);
                        break;
                    case "null-candidate": Assert.IsAssignableFrom<IList<PatchCandidate>>(context.Candidates)[0] = null!; break;
                }
                return decision;
            }
        };
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Empty(result.Changes);
        Assert.False(File.Exists(Path.Combine(_project, "Type0.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArtifactOwnership_JudgeMutationCannotHideBehindOrdinaryFallback(bool mutate)
    {
        var agents = new ArtifactOwnershipAgents
        {
            Judge = context =>
            {
                if (mutate) context.Candidates[0].Patch.Changes[0].NewContent = "public class Type0 { public int Value => 999; }";
                throw new IOException("Judge unavailable");
            }
        };
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(mutate ? AgentRunStatus.Failed : AgentRunStatus.Succeeded, result.Status);
        if (mutate)
        {
            Assert.Empty(result.Changes);
            Assert.False(File.Exists(Path.Combine(_project, "Type0.cs")));
        }
        else
        {
            Assert.True(Assert.Single(result.PatchSelections).UsedFallback);
            await ArtifactOwnershipAssertSourceAsync(706);
        }
    }

    [Theory]
    [InlineData("judge", "review.completed")]
    [InlineData("judge", "validation.started")]
    [InlineData("reviewer", "review.completed")]
    [InlineData("reviewer", "validation.started")]
    public async Task ArtifactOwnership_RetainedAgentViewsCannotChangeCanonicalPatch(string role, string boundary)
    {
        CodePatch? retained = null;
        IReadOnlyList<PatchCandidate>? candidates = null;
        string? expected = null;
        var fired = false;
        var agents = new ArtifactOwnershipAgents
        {
            Judge = context =>
            {
                if (role == "judge") { candidates = context.Candidates; retained = context.Candidates[0].Patch; }
                return ArtifactOwnershipDecision(context);
            },
            Review = context =>
            {
                if (role == "reviewer") retained = context.Patch;
                expected = JsonSerializer.Serialize(context.Patch);
                return ArtifactOwnershipReview(true);
            }
        };
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType != boundary) return;
            fired = true;
            ArtifactOwnershipPoisonPatch(retained!);
            if (candidates is not null) { candidates[0].CandidateId = "forged"; candidates[0].ValidationErrors.Add("forged"); }
        });
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(expected, JsonSerializer.Serialize(Assert.Single(result.Changes)));
        Assert.NotSame(retained, result.Changes[0]);
        Assert.All(Assert.Single(result.PatchSelections).Candidates, candidate =>
        {
            Assert.StartsWith("p0-a1-c", candidate.CandidateId);
            Assert.Empty(candidate.ValidationErrors);
            Assert.Equal(expected, JsonSerializer.Serialize(candidate.Patch));
        });
        await ArtifactOwnershipAssertSourceAsync(706);
    }

    [Theory]
    [InlineData(true, "memory", false)]
    [InlineData(false, "memory", false)]
    [InlineData(true, "progress", false)]
    [InlineData(false, "progress", false)]
    [InlineData(true, "memory", true)]
    [InlineData(false, "memory", true)]
    [InlineData(true, "progress", true)]
    [InlineData(false, "progress", true)]
    public async Task ArtifactOwnership_ReturnedReviewDecisionAndIssuesAreOwned(bool approved, string boundary, bool issuesOnly)
    {
        var supplied = ArtifactOwnershipReview(approved);
        var expected = JsonSerializer.Serialize(supplied);
        var fired = false;
        string? remembered = null;
        void Mutate(string actual)
        {
            if (actual != boundary || fired) return;
            fired = true;
            if (issuesOnly) ArtifactOwnershipPoisonIssue(supplied.Issues[0]);
            else ArtifactOwnershipPoisonReview(supplied);
        }
        var agents = new ArtifactOwnershipAgents { Review = _ => supplied };
        var memory = new PlanOwnershipMemory(entry =>
        {
            if (entry.Type != ConversationEntryType.Review) return;
            remembered = entry.Content;
            Mutate("memory");
        });
        var reporter = new RunPolicyReporter(p => { if (p.EventType == "review.completed") Mutate("progress"); });
        var sut = CreateOrchestrator(agents, 1, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents, conversationMemory: memory);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(approved ? AgentRunStatus.Succeeded : AgentRunStatus.MaxIterationsExceeded, result.Status);
        Assert.Equal(expected, remembered);
        Assert.Equal(expected, JsonSerializer.Serialize(Assert.Single(result.Reviews)));
        Assert.NotSame(supplied, result.Reviews[0]);
        Assert.NotSame(supplied.Issues, result.Reviews[0].Issues);
        if (approved) await ArtifactOwnershipAssertSourceAsync(706);
        else { Assert.Empty(result.Changes); Assert.False(File.Exists(Path.Combine(_project, "Type0.cs"))); }
    }

    [Theory]
    [InlineData("developer", false)]
    [InlineData("developer", true)]
    [InlineData("session", false)]
    [InlineData("session", true)]
    [InlineData("judge", false)]
    [InlineData("judge", true)]
    public async Task ArtifactOwnership_PreviousReviewViewsAreIndependent(string role, bool delayed)
    {
        var first = ArtifactOwnershipReview(false);
        var expected = JsonSerializer.Serialize(first);
        var views = new List<ReviewResult>();
        var observed = new List<string>();
        var fired = false;
        var reviewCalls = 0;
        ReviewResult? retained = null;
        void Observe(string actual, ReviewResult? previous)
        {
            if (previous is null) return;
            views.Add(previous);
            observed.Add(JsonSerializer.Serialize(previous));
            if (actual != role || retained is not null) return;
            retained = previous;
            if (!delayed) { fired = true; ArtifactOwnershipPoisonReview(previous); }
        }
        var agents = new ArtifactOwnershipAgents
        {
            Develop = context => { Observe(role == "session" ? "session" : "developer", context.PreviousReview); return Task.FromResult(ArtifactOwnershipPatch(context)); },
            Judge = context => { Observe("judge", context.PreviousReview); return ArtifactOwnershipDecision(context); },
            Review = _ => ++reviewCalls == 1 ? first : ArtifactOwnershipReview(true)
        };
        var reporter = new RunPolicyReporter(p =>
        {
            if (!delayed || retained is null || p.EventType != "patch.selected") return;
            fired = true;
            ArtifactOwnershipPoisonReview(retained);
        });
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()),
            developer: role == "session" ? new ArtifactOwnershipSession(agents) : agents, patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(3, observed.Count);
        Assert.All(observed, json => Assert.Equal(expected, json));
        Assert.Equal(3, views.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.All(views, view => Assert.NotSame(view, result.Reviews[0]));
        Assert.Equal(expected, JsonSerializer.Serialize(result.Reviews[0]));
        await ArtifactOwnershipAssertSourceAsync(707);
    }

    [Fact]
    public async Task ArtifactOwnership_ConcurrentCandidatesDoNotSharePreviousReview()
    {
        var first = ArtifactOwnershipReview(false);
        var expected = JsonSerializer.Serialize(first);
        var rendezvous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mutated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var views = new List<ReviewResult>();
        var calls = 0;
        var reviewCalls = 0;
        var agents = new ArtifactOwnershipAgents
        {
            Develop = async context =>
            {
                if (context.PreviousReview is not null)
                {
                    lock (views) views.Add(context.PreviousReview);
                    if (Interlocked.Increment(ref calls) == 2) rendezvous.SetResult();
                    await rendezvous.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (context.CandidateId!.EndsWith("c1", StringComparison.Ordinal))
                    {
                        ArtifactOwnershipPoisonReview(context.PreviousReview);
                        mutated.SetResult();
                    }
                    else
                    {
                        await mutated.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        Assert.Equal(expected, JsonSerializer.Serialize(context.PreviousReview));
                    }
                }
                return ArtifactOwnershipPatch(context);
            },
            Review = _ => Interlocked.Increment(ref reviewCalls) == 1 ? first : ArtifactOwnershipReview(true)
        };
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(2, views.Count);
        Assert.NotSame(views[0], views[1]);
        Assert.Equal(2, result.PatchSelections[1].Candidates.Count(c => c.IsValid));
        Assert.Equal(expected, JsonSerializer.Serialize(result.Reviews[0]));
        await ArtifactOwnershipAssertSourceAsync(707);
    }

    [Theory]
    [InlineData("patch.selected")]
    [InlineData("review.completed")]
    [InlineData("validation.started")]
    public async Task ArtifactOwnership_JudgeScoresAreDetachedAfterFiltering(string boundary)
    {
        PatchJudgeDecision? supplied = null;
        string? expected = null;
        var fired = false;
        var agents = new ArtifactOwnershipAgents
        {
            Judge = context =>
            {
                supplied = ArtifactOwnershipDecision(context);
                var score = ArtifactOwnershipScore(context.Candidates[0].CandidateId);
                expected = JsonSerializer.Serialize(score);
                supplied.Scores = [score, ArtifactOwnershipScore("unknown"), ArtifactOwnershipScore(score.CandidateId)];
                return supplied;
            }
        };
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType != boundary) return;
            fired = true;
            var score = supplied!.Scores[0];
            score.CandidateId = "injected"; score.Correctness = -1; score.Minimality = -2;
            score.Maintainability = -3; score.Security = -4; score.Testability = -5;
            score.Risk = -6; score.TotalScore = -7; score.Reasoning = "injected";
            score.Concerns[0] = "injected"; score.Concerns.Add("injected");
            supplied.SelectedCandidateId = "injected"; supplied.Summary = "injected"; supplied.Scores.Clear();
        });
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        var selection = Assert.Single(result.PatchSelections);
        Assert.Equal("Stable selection", selection.Summary);
        Assert.Equal("p0-a1-c1", selection.SelectedCandidateId);
        Assert.False(selection.UsedFallback);
        Assert.Equal(expected, JsonSerializer.Serialize(Assert.Single(selection.Scores)));
        await ArtifactOwnershipAssertSourceAsync(706);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArtifactOwnership_MalformedJudgeScoresStillFailClosed(bool nullList)
    {
        var agents = new ArtifactOwnershipAgents
        {
            Judge = context =>
            {
                var decision = ArtifactOwnershipDecision(context);
                decision.Scores = nullList ? null! : [null!];
                return decision;
            }
        };
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Empty(result.Changes);
        Assert.False(File.Exists(Path.Combine(_project, "Type0.cs")));
    }

    [Theory]
    [InlineData("judge", false)]
    [InlineData("judge", true)]
    [InlineData("reviewer", false)]
    [InlineData("reviewer", true)]
    public async Task ArtifactOwnership_TamperCheckDoesNotMaskCancellationOrDurableIntegrity(string role, bool durable)
    {
        var sentinel = new DurableOperationIntegrityException("Artifact ownership sentinel");
        using var cancellation = new CancellationTokenSource();
        void MutateAndThrow(CodePatch patch)
        {
            patch.Changes = null!;
            if (durable) throw sentinel;
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }
        var agents = new ArtifactOwnershipAgents
        {
            Judge = context => { if (role == "judge") MutateAndThrow(context.Candidates[0].Patch); return ArtifactOwnershipDecision(context); },
            Review = context => { if (role == "reviewer") MutateAndThrow(context.Patch); return ArtifactOwnershipReview(true); }
        };
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        if (durable)
            Assert.Same(sentinel, await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => sut.RunAsync(RunPolicyRequest(), cancellation.Token)));
        else
            Assert.Equal(AgentRunStatus.Cancelled, (await sut.RunAsync(RunPolicyRequest(), cancellation.Token)).Status);
        Assert.False(File.Exists(Path.Combine(_project, "Type0.cs")));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("developer")]
    [InlineData("reviewer")]
    public async Task ArtifactOwnership_NullOptionalMetadataPreservesExistingRoleAdmission(string nullRole)
    {
        string? expectedPatch = null;
        var suppliedReview = new ReviewResult { Approved = true, Issues = null!, ReviewerRole = nullRole == "reviewer" ? null! : "Stable reviewer", Summary = null! };
        var agents = new ArtifactOwnershipAgents
        {
            Develop = context =>
            {
                var patch = ArtifactOwnershipPatch(context);
                patch.Summary = null!; if (nullRole == "developer") patch.AuthorRole = null!; patch.SuggestedCommands = null!;
                patch.Changes[0].UnifiedDiff = null!; patch.Changes[0].Reason = null!;
                expectedPatch = JsonSerializer.Serialize(patch);
                return Task.FromResult(patch);
            },
            Judge = context =>
            {
                Assert.Equal(expectedPatch, JsonSerializer.Serialize(context.Candidates[0].Patch));
                var decision = ArtifactOwnershipDecision(context);
                var score = ArtifactOwnershipScore(context.Candidates[0].CandidateId);
                score.Concerns = null!; score.Reasoning = null!;
                decision.Scores = [score];
                return decision;
            },
            Review = context => { Assert.Equal(expectedPatch, JsonSerializer.Serialize(context.Patch)); return suppliedReview; }
        };
        var sut = CreateOrchestrator(agents, 1, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        if (nullRole != "none")
        {
            Assert.Equal(AgentRunStatus.Failed, result.Status);
            Assert.False(File.Exists(Path.Combine(_project, "Type0.cs")));
            return;
        }
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(expectedPatch, JsonSerializer.Serialize(Assert.Single(result.Changes)));
        Assert.Equal(JsonSerializer.Serialize(suppliedReview), JsonSerializer.Serialize(Assert.Single(result.Reviews)));
        Assert.Null(Assert.Single(Assert.Single(result.PatchSelections).Scores).Concerns);
        await ArtifactOwnershipAssertSourceAsync(706);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("characters")]
    [InlineData("files")]
    public async Task ArtifactOwnership_RejectedProducerPayloadIsNotRetainedOrLaundered(string reason)
    {
        CodePatch? rejected = null;
        var fired = false;
        var agents = new ArtifactOwnershipAgents
        {
            Develop = context =>
            {
                var patch = ArtifactOwnershipPatch(context);
                if (context.CandidateId!.EndsWith("c2", StringComparison.Ordinal))
                {
                    rejected = patch;
                    switch (reason)
                    {
                        case "path": patch.Changes[0].FilePath = "Escape.cs"; break;
                        case "characters": patch.Changes[0].NewContent = new string('x', 2048); break;
                        case "files": patch.Changes.Add(new FilePatch { FilePath = "Escape.cs", NewContent = "class Escape {}" }); break;
                    }
                }
                return Task.FromResult(patch);
            }
        };
        var reporter = new RunPolicyReporter(p =>
        {
            if (p.EventType != "patch.candidate.rejected") return;
            fired = true;
            rejected!.Changes = [new FilePatch { FilePath = "Type0.cs", NewContent = "public class Type0 {}" }];
            rejected.Summary = "Laundered after rejection";
        });
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(PlanOwnershipPlan()), developer: agents,
            patchJudge: agents, developerCandidateCount: 2,
            configureOptions: options => { options.MaxPatchCharacters = 1024; options.MaxPatchFiles = 1; });

        var result = await sut.RunAsync(RunPolicyRequest(), reporter, CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        var invalid = Assert.Single(Assert.Single(result.PatchSelections).Candidates, c => !c.IsValid);
        Assert.NotEmpty(invalid.ValidationErrors);
        Assert.NotSame(rejected, invalid.Patch);
        Assert.Equal(JsonSerializer.Serialize(new CodePatch()), JsonSerializer.Serialize(invalid.Patch));
        Assert.False(File.Exists(Path.Combine(_project, "Escape.cs")));
        await ArtifactOwnershipAssertSourceAsync(706);
    }

    private async Task ArtifactOwnershipAssertSourceAsync(int value)
    {
        Assert.Equal($"public class Type0 {{ public int Value => {value}; }}", await File.ReadAllTextAsync(Path.Combine(_project, "Type0.cs")));
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    private static CodePatch ArtifactOwnershipPatch(DeveloperContext context)
    {
        var patch = PlanOwnershipPatch(context);
        patch.Summary = "Stable patch";
        patch.BaseCommitSha = "0123456789abcdef0123456789abcdef01234567";
        patch.SuggestedCommands = ["dotnet test"];
        patch.Changes[0].UnifiedDiff = "Stable diff";
        patch.Changes[0].NewContent = context.CandidateId?.Contains("-a2-", StringComparison.Ordinal) == true
            ? "public class Type0 { public int Value => 707; }" : "public class Type0 { public int Value => 706; }";
        return patch;
    }

    private static void ArtifactOwnershipMutateField(CodePatch patch, string field)
    {
        switch (field)
        {
            case "work-item": patch.WorkItemId = "forged"; break;
            case "author": patch.AuthorRole = "forged"; break;
            case "summary": patch.Summary = "forged"; break;
            case "base": patch.BaseCommitSha = "forged"; break;
            case "commands": patch.SuggestedCommands.Add("forged"); break;
            case "changes": patch.Changes = []; break;
            case "path": patch.Changes[0].FilePath = "Escape.cs"; break;
            case "operation": patch.Changes[0].Operation = PatchOperation.Delete; break;
            case "old-hash": patch.Changes[0].OriginalContentHash = "forged"; break;
            case "old-content": patch.Changes[0].OriginalContent = "forged"; break;
            case "new-content": patch.Changes[0].NewContent = "public class Type0 { public int Value => 999; }"; break;
            case "diff": patch.Changes[0].UnifiedDiff = "forged"; break;
            case "reason": patch.Changes[0].Reason = "forged"; break;
            case "null-changes": patch.Changes = null!; break;
            case "null-file": patch.Changes[0] = null!; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    private static void ArtifactOwnershipPoisonPatch(CodePatch patch)
    {
        patch.WorkItemId = "forged"; patch.AuthorRole = "forged"; patch.Summary = "forged"; patch.BaseCommitSha = "forged";
        patch.SuggestedCommands[0] = "forged"; patch.SuggestedCommands.Add("forged");
        var file = patch.Changes[0];
        file.FilePath = "Escape.cs"; file.Operation = PatchOperation.Delete; file.OriginalContentHash = "forged";
        file.OriginalContent = "forged"; file.NewContent = "forged"; file.UnifiedDiff = "forged"; file.Reason = "forged";
        patch.Changes.Add(new FilePatch { FilePath = "Other.cs" });
    }

    private static ReviewResult ArtifactOwnershipReview(bool approved) => new()
    {
        Approved = approved, ReviewerRole = "Stable reviewer", Summary = "Stable review",
        Issues = [new ReviewIssue { FilePath = "Type0.cs", Line = 7, Severity = ReviewSeverity.Low,
            Category = ReviewCategory.Testing, Problem = "Stable issue", Suggestion = "Stable suggestion" }]
    };

    private static void ArtifactOwnershipPoisonIssue(ReviewIssue issue)
    {
        issue.FilePath = "Escape.cs"; issue.Line = 999; issue.Severity = ReviewSeverity.Critical;
        issue.Category = ReviewCategory.Security; issue.Problem = "forged"; issue.Suggestion = "forged";
    }

    private static void ArtifactOwnershipPoisonReview(ReviewResult review)
    {
        review.Approved = !review.Approved; review.ReviewerRole = "forged"; review.Summary = "forged";
        ArtifactOwnershipPoisonIssue(review.Issues[0]);
        review.Issues.Add(new ReviewIssue { Problem = "forged" });
    }

    private static PatchCandidateScore ArtifactOwnershipScore(string id) => new()
    {
        CandidateId = id, Correctness = 91, Minimality = 82, Maintainability = 73, Security = 94,
        Testability = 85, Risk = 6, TotalScore = 87, Reasoning = "Stable reasoning", Concerns = ["Stable concern"]
    };

    private static PatchJudgeDecision ArtifactOwnershipDecision(PatchJudgeContext context) => new()
    {
        SelectedCandidateId = context.Candidates[0].CandidateId, Summary = "Stable selection"
    };

    private sealed class ArtifactOwnershipAgents : IDeveloperAgent, IReviewerAgent, IPatchJudgeAgent
    {
        public Func<DeveloperContext, Task<CodePatch>> Develop { get; init; } = context => Task.FromResult(ArtifactOwnershipPatch(context));
        public Func<ReviewerContext, ReviewResult> Review { get; init; } = _ => ArtifactOwnershipReview(true);
        public Func<PatchJudgeContext, PatchJudgeDecision> Judge { get; init; } = ArtifactOwnershipDecision;
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token) => Develop(context);
        public Task<ReviewResult> ReviewAsync(ReviewerContext context, CancellationToken token) => Task.FromResult(Review(context));
        public Task<PatchJudgeDecision> SelectBestAsync(PatchJudgeContext context, CancellationToken token) => Task.FromResult(Judge(context));
    }

    private sealed class ArtifactOwnershipSession(ArtifactOwnershipAgents agents) : IDeveloperAgent, IDeveloperSessionRunner
    {
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token) => throw new InvalidOperationException("Session path required");
        public Task<CodePatch> RunSessionAsync(DeveloperContext context, Guid runId, IAgentRunProgressReporter reporter, CancellationToken token) => agents.Develop(context);
    }
}
