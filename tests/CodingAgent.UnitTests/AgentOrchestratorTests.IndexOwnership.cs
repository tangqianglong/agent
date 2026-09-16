using System.Collections;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    [Theory]
    [InlineData(1, "memory")]
    [InlineData(1, "project.indexed")]
    [InlineData(1, "planner")]
    [InlineData(1, "plan.memory")]
    [InlineData(1, "plan.created")]
    [InlineData(2, "work-item.started")]
    [InlineData(2, "developer")]
    [InlineData(2, "patch.candidate.created")]
    [InlineData(2, "judge")]
    [InlineData(2, "reviewer")]
    [InlineData(2, "review.completed")]
    [InlineData(3, "validation.repair.started")]
    [InlineData(3, "developer")]
    [InlineData(3, "judge")]
    [InlineData(3, "reviewer")]
    public async Task IndexOwnership_RetainedProducerCannotRewriteAuthority(int build, string boundary)
    {
        var indexer = new IndexOwnershipIndexer();
        var fired = false;
        void Fire(string actual)
        {
            if (fired || actual != boundary || indexer.Returned.Count != build) return;
            fired = true;
            IndexOwnershipPoison(indexer.Returned[build - 1]);
        }
        var agents = new IndexOwnershipAgents(indexer)
        {
            RejectFirst = true,
            Hook = (role, _, _) => Fire(role)
        };
        var memory = new IndexOwnershipMemory(_ => Fire("memory"));
        var planner = new RunPolicyCallbackPlanner((context, _) =>
        {
            agents.Observe("planner", context.ProjectIndex, null);
            return Task.FromResult(PlanOwnershipPlan());
        });
        var sut = CreateOrchestrator(agents, 2, planner: planner, developer: agents, patchJudge: agents,
            developerCandidateCount: 2, projectIndexer: indexer, projectMemory: memory,
            conversationMemory: new PlanOwnershipMemory(entry =>
            {
                if (entry.Type == ConversationEntryType.Plan) Fire("plan.memory");
            }), dotnetTool: build == 3 ? new BoundedFeedbackDotnetTool(true) : null);

        var result = await sut.RunAsync(RunPolicyRequest(), new RunPolicyReporter(p => Fire(p.EventType)), CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(build == 3 ? 1 : 0, result.BuildFixIterations);
        Assert.Equal(build == 3 ? 2 : 1, result.Changes.Count);
        Assert.True(agents.Views.Count(view => view.Role == "reviewer") >= 2);
        Assert.Equal(indexer.Expected[0], IndexOwnershipJson(memory.Value!));
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData("memory", false)]
    [InlineData("memory", true)]
    [InlineData("planner", false)]
    [InlineData("planner", true)]
    [InlineData("developer", false)]
    [InlineData("developer", true)]
    [InlineData("session", false)]
    [InlineData("session", true)]
    [InlineData("judge", false)]
    [InlineData("judge", true)]
    [InlineData("reviewer", false)]
    [InlineData("reviewer", true)]
    public async Task IndexOwnership_EachCollaboratorGetsAnIndependentCompleteGraph(string role, bool delayed)
    {
        var indexer = new IndexOwnershipIndexer();
        ProjectIndex? retained = null;
        var fired = false;
        void Mutate()
        {
            if (retained is null || fired) return;
            fired = true;
            IndexOwnershipPoison(retained);
        }
        void Observe(string actual, ProjectIndex view)
        {
            if (actual != role || retained is not null) return;
            retained = view;
            IndexOwnershipAssertDetached(indexer.Returned[^1], view);
            if (!delayed) Mutate();
        }
        var agents = new IndexOwnershipAgents(indexer)
        {
            RejectFirst = true,
            Hook = (actual, view, _) => Observe(actual, view)
        };
        var memory = new IndexOwnershipMemory(view => Observe("memory", view));
        var sut = CreateOrchestrator(agents, 2,
            planner: new RunPolicyCallbackPlanner((context, _) =>
            {
                agents.Observe("planner", context.ProjectIndex, null);
                return Task.FromResult(PlanOwnershipPlan());
            }), developer: role == "session" ? new IndexOwnershipSession(agents) : agents,
            patchJudge: agents, developerCandidateCount: 2, projectIndexer: indexer, projectMemory: memory);

        var result = await sut.RunAsync(RunPolicyRequest(), new RunPolicyReporter(p =>
        {
            if (delayed && p.EventType == "review.completed") Mutate();
        }), CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        for (var i = 0; i < indexer.Returned.Count; i++)
            Assert.Equal(indexer.Expected[i], IndexOwnershipJson(indexer.Returned[i]));
        var views = agents.Views.Select(v => v.Index).Append(memory.Value!).ToArray();
        for (var i = 0; i < views.Length; i++)
        for (var j = i + 1; j < views.Length; j++) Assert.NotSame(views[i], views[j]);
    }

    public static IEnumerable<object[]> IndexOwnershipFlagAttacks()
    {
        foreach (var role in new[] { "producer", "developer", "session", "judge", "reviewer" })
        foreach (var flag in new[] { "sensitive", "truncated" })
        foreach (var repair in new[] { false, true }) yield return [role, flag, repair];
    }

    [Theory]
    [MemberData(nameof(IndexOwnershipFlagAttacks))]
    public async Task IndexOwnership_ClearedSecurityFlagsCannotAuthorizeAnUpdate(string role, string flag, bool repair)
    {
        var original = flag == "sensitive"
            ? "public class Sample { /* password: fixture-only-not-a-secret */ }"
            : "public class Sample { /* " + new string('x', 256) + " */ }";
        await File.WriteAllTextAsync(Path.Combine(_project, "Sample.cs"), original);
        var indexer = new IndexOwnershipIndexer(flag == "truncated" ? 80 : 10000);
        var fired = false;
        bool InScope(TaskStep? step) => step is not null &&
            step.Id.StartsWith("validation-fix-", StringComparison.Ordinal) == repair;
        void Clear(ProjectIndex index)
        {
            var file = Assert.Single(index.Files, f => f.RelativePath == "Sample.cs");
            Assert.Equal(flag == "sensitive", file.IsSensitive);
            Assert.Equal(flag == "truncated", file.IsContentTruncated);
            file.IsSensitive = false;
            file.IsContentTruncated = false;
            file.Content = original;
            fired = true;
        }
        var agents = new IndexOwnershipAgents(indexer)
        {
            CheckGraph = false,
            RejectFirst = role is "judge" or "reviewer",
            Hook = (actual, view, step) =>
            {
                if (!fired && InScope(step) && actual == role) Clear(view);
            },
            Develop = (_, context) => Task.FromResult(InScope(context.WorkItem) &&
                (role is "producer" or "developer" or "session" || context.PreviousReview is not null)
                    ? IndexOwnershipSamplePatch(context, original)
                    : IndexOwnershipPatch(context))
        };
        var plan = PlanOwnershipPlan();
        plan.Steps[0].AllowedPaths.Add("Sample.cs");
        var sut = CreateOrchestrator(agents, 2, planner: new StaticPlanner(plan),
            developer: role == "session" ? new IndexOwnershipSession(agents) : agents,
            patchJudge: agents, developerCandidateCount: 2, projectIndexer: indexer,
            dotnetTool: repair ? new BoundedFeedbackDotnetTool(true) : null);

        var result = await sut.RunAsync(RunPolicyRequest(), new RunPolicyReporter(p =>
        {
            if (role == "producer" && !fired && indexer.Returned.Count == (repair ? 3 : 2) &&
                p.EventType == (repair ? "validation.repair.started" : "work-item.started")) Clear(indexer.Returned[^1]);
        }), CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Contains(flag == "sensitive" ? "敏感" : "截断", result.FailureReason);
        Assert.Equal(repair ? 1 : 0, result.Changes.Count);
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData("sensitive")]
    [InlineData("truncated")]
    [InlineData("ordinary")]
    public async Task IndexOwnership_OriginalFileAdmissionIsUnchanged(string kind)
    {
        var original = kind == "sensitive" ? "public class Sample { /* password: fixture-only */ }" :
            kind == "truncated" ? "public class Sample { /* " + new string('x', 256) + " */ }" : "public class Sample {}";
        await File.WriteAllTextAsync(Path.Combine(_project, "Sample.cs"), original);
        var indexer = new IndexOwnershipIndexer(kind == "truncated" ? 80 : 10000);
        var agents = new IndexOwnershipAgents(indexer)
        {
            Develop = (_, context) => Task.FromResult(IndexOwnershipSamplePatch(context, original))
        };
        var plan = PlanOwnershipPlan();
        plan.Steps[0].AllowedPaths.Add("Sample.cs");
        var sut = CreateOrchestrator(agents, 1, planner: new StaticPlanner(plan), developer: agents,
            projectIndexer: indexer);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(kind == "ordinary" ? AgentRunStatus.Succeeded : AgentRunStatus.Failed, result.Status);
        Assert.Equal(kind == "ordinary" ? "public class Sample { public int Value => 707; }" : original,
            await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("planner")]
    public async Task IndexOwnership_PlannerCannotInventAProjectToSkipScaffoldOrdering(string role)
    {
        var indexer = new IndexOwnershipIndexer { Transform = index => index.Projects.Clear() };
        var plan = RunPolicyPlan(2);
        plan.Steps[0].Title = "Scaffold project";
        var fired = false;
        void Invent(ProjectIndex index)
        {
            fired = true;
            index.Projects.Add(new ProjectDescriptor { Name = "Invented" });
        }
        var agents = new IndexOwnershipAgents(indexer);
        var sut = CreateOrchestrator(agents, 1,
            planner: new RunPolicyCallbackPlanner((context, _) =>
            {
                if (role == "planner") Invent(context.ProjectIndex);
                return Task.FromResult(plan);
            }), developer: agents, projectIndexer: indexer,
            projectMemory: new IndexOwnershipMemory(index => { if (role == "memory") Invent(index); }));

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Contains(result.Plan!.Steps[0].Id, result.Plan.Steps[1].Dependencies);
        Assert.Equal(3, indexer.Returned.Count); // Initial + two dependency-ordered batches.
    }

    [Theory]
    [InlineData("optional-scalars", true)]
    [InlineData("unused-lists", true)]
    [InlineData("unused-elements", true)]
    [InlineData("files-null", false)]
    [InlineData("projects-null", false)]
    public async Task IndexOwnership_NullCompatibilityIsNotNormalized(string shape, bool succeeds)
    {
        var indexer = new IndexOwnershipIndexer
        {
            Transform = index =>
            {
                switch (shape)
                {
                    case "optional-scalars":
                        index.Summary = null!;
                        index.SemanticSummary = null!;
                        index.Files[0].Extension = null!;
                        index.Projects[0].Name = null!;
                        index.Projects[0].PackageReferences[0].Version = null!;
                        index.Symbols[0].ContainingType = null;
                        index.Symbols[0].ReturnType = null;
                        index.Diagnostics[0].RelativePath = null;
                        index.Diagnostics[0].Line = null;
                        break;
                    case "unused-lists":
                        index.Projects[0].TargetFrameworks = null!;
                        index.Projects[0].ProjectReferences = null!;
                        index.Projects[0].PackageReferences = null!;
                        index.Symbols[0].ParameterTypes = null!;
                        index.Symbols[0].BaseTypes = null!;
                        index.Symbols[0].Interfaces = null!;
                        index.Diagnostics = null!;
                        break;
                    case "unused-elements":
                        index.Projects[0].PackageReferences[0] = null!;
                        index.Symbols[0] = null!;
                        index.SymbolReferences[0] = null!;
                        index.CallGraph[0] = null!;
                        index.Diagnostics[0] = null!;
                        break;
                    case "files-null": index.Files = null!; break;
                    case "projects-null": index.Projects = null!; break;
                }
            }
        };
        var agents = new IndexOwnershipAgents(indexer);
        var sut = CreateOrchestrator(agents, 1, planner: new StaticPlanner(PlanOwnershipPlan()),
            developer: agents, patchJudge: agents, developerCandidateCount: 2, projectIndexer: indexer);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(succeeds ? AgentRunStatus.Succeeded : AgentRunStatus.Failed, result.Status);
        if (succeeds) Assert.Contains(agents.Views, v => v.Role == "reviewer");
        else Assert.Empty(result.Changes);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("cancel")]
    [InlineData("durable")]
    public async Task IndexOwnership_JudgeIndexMutationDoesNotChangeExceptionPrecedence(string failure)
    {
        var indexer = new IndexOwnershipIndexer();
        using var cancellation = new CancellationTokenSource();
        var sentinel = new DurableOperationIntegrityException("Index ownership sentinel");
        var fired = false;
        var agents = new IndexOwnershipAgents(indexer)
        {
            Hook = (role, view, _) =>
            {
                if (role != "judge") return;
                fired = true;
                IndexOwnershipPoison(view);
                if (failure == "durable") throw sentinel;
                if (failure == "cancel")
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(cancellation.Token);
                }
                throw new InvalidOperationException("Ordinary Judge failure");
            }
        };
        var sut = CreateOrchestrator(agents, 1, planner: new StaticPlanner(PlanOwnershipPlan()),
            developer: agents, patchJudge: agents, developerCandidateCount: 2, projectIndexer: indexer);

        if (failure == "durable")
            Assert.Same(sentinel, await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                sut.RunAsync(RunPolicyRequest(), cancellation.Token)));
        else
        {
            var result = await sut.RunAsync(RunPolicyRequest(), cancellation.Token);
            Assert.Equal(failure == "cancel" ? AgentRunStatus.Cancelled : AgentRunStatus.Succeeded, result.Status);
            if (failure == "ordinary") Assert.True(Assert.Single(result.PatchSelections).UsedFallback);
        }
        Assert.True(fired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndexOwnership_ConcurrentCandidatesCannotRewriteEachOthersIndex(bool session)
    {
        var indexer = new IndexOwnershipIndexer();
        var rendezvous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var agents = new IndexOwnershipAgents(indexer)
        {
            Develop = async (_, context) =>
            {
                var expected = IndexOwnershipJson(context.ProjectIndex);
                var patch = IndexOwnershipPatch(context);
                if (Interlocked.Increment(ref entered) == 2) rendezvous.TrySetResult();
                await rendezvous.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (context.CandidateId!.EndsWith("c1", StringComparison.Ordinal))
                {
                    IndexOwnershipPoison(context.ProjectIndex);
                    released.TrySetResult();
                }
                else
                {
                    await released.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(expected, IndexOwnershipJson(context.ProjectIndex));
                }
                return patch;
            }
        };
        var sut = CreateOrchestrator(agents, 1, planner: new StaticPlanner(PlanOwnershipPlan()),
            developer: session ? new IndexOwnershipSession(agents) : agents, patchJudge: agents,
            developerCandidateCount: 2, projectIndexer: indexer);

        var result = await sut.RunAsync(RunPolicyRequest(), CancellationToken.None);

        Assert.Equal(2, entered);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.All(Assert.Single(result.PatchSelections).Candidates, candidate => Assert.True(candidate.IsValid));
    }

    private static string IndexOwnershipJson(ProjectIndex index) => JsonSerializer.Serialize(index);

    // Test-only traversal automatically covers every current DTO property, including collection
    // identity and mutable element identity. Production capture is deliberately typed, not reflection.
    private static void IndexOwnershipAssertDetached(object? expected, object? actual)
    {
        if (expected is null) { Assert.Null(actual); return; }
        Assert.NotNull(actual);
        if (expected is string || expected.GetType().IsValueType) { Assert.Equal(expected, actual); return; }
        Assert.NotSame(expected, actual);
        Assert.Equal(expected.GetType(), actual.GetType());
        if (expected is IList left)
        {
            var right = Assert.IsAssignableFrom<IList>(actual);
            Assert.Equal(left.Count, right.Count);
            for (var i = 0; i < left.Count; i++) IndexOwnershipAssertDetached(left[i], right[i]);
            return;
        }
        foreach (var property in expected.GetType().GetProperties())
            IndexOwnershipAssertDetached(property.GetValue(expected), property.GetValue(actual));
    }

    private static void IndexOwnershipPoison(object value)
    {
        if (value is IList list)
        {
            for (var i = 0; i < list.Count; i++)
                if (list[i] is string) list[i] = "changed-list-value";
                else if (list[i] is { } child) IndexOwnershipPoison(child);
            return;
        }
        foreach (var property in value.GetType().GetProperties())
        {
            if (property.PropertyType == typeof(string)) property.SetValue(value, "changed-field");
            else if (property.PropertyType == typeof(bool)) property.SetValue(value, !(bool)property.GetValue(value)!);
            else if (property.PropertyType == typeof(int) || property.PropertyType == typeof(int?)) property.SetValue(value, 999);
            else if (property.PropertyType == typeof(long)) property.SetValue(value, 999L);
            else if (property.PropertyType == typeof(DateTimeOffset)) property.SetValue(value, DateTimeOffset.UnixEpoch);
            else if (property.GetValue(value) is { } child) IndexOwnershipPoison(child);
        }
    }

    private static CodePatch IndexOwnershipPatch(DeveloperContext context)
    {
        var path = context.WorkItem.Id.StartsWith("validation-fix-", StringComparison.Ordinal)
            ? "Type0.cs" : context.WorkItem.TargetFiles[0];
        var existing = context.ProjectIndex.Files.SingleOrDefault(f => f.RelativePath == path);
        var value = 707 + (context.PreviousReview is null ? 0 : 1) + (existing is null ? 0 : 10);
        return new CodePatch
        {
            WorkItemId = context.WorkItem.Id, AuthorRole = context.WorkItem.RequiredRole, Summary = "Index custody fixture",
            Changes = [new FilePatch
            {
                FilePath = path, Operation = existing is null ? PatchOperation.Create : PatchOperation.Update,
                OriginalContent = existing?.Content, OriginalContentHash = existing?.ContentHash,
                NewContent = "public class " + Path.GetFileNameWithoutExtension(path) + " { public int Value => " + value + "; }",
                Reason = "Implement authorized type"
            }]
        };
    }

    private static CodePatch IndexOwnershipSamplePatch(DeveloperContext context, string original) => new()
    {
        WorkItemId = context.WorkItem.Id, AuthorRole = context.WorkItem.RequiredRole,
        Changes = [new FilePatch
        {
            FilePath = "Sample.cs", Operation = PatchOperation.Update, OriginalContent = original,
            OriginalContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(original))),
            NewContent = "public class Sample { public int Value => 707; }"
        }]
    };

    private sealed class IndexOwnershipIndexer(int maxCharacters = 10000) : IProjectIndexer
    {
        private readonly ProjectIndexer _inner = new(new AgentOptions { MaxIndexedFileCharacters = maxCharacters });
        public List<ProjectIndex> Returned { get; } = [];
        public List<string> Expected { get; } = [];
        public Action<ProjectIndex>? Transform { get; init; }
        public async Task<ProjectIndex> BuildIndexAsync(string path, CancellationToken token)
        {
            var index = await _inner.BuildIndexAsync(path, token);
            index.Summary = "Stable index summary";
            index.SemanticSummary = "Stable semantic summary";
            index.Projects = [new ProjectDescriptor
            {
                Name = "Fixture", RelativePath = "Fixture.csproj", TargetFrameworks = ["net10.0"],
                ProjectReferences = ["Domain.csproj"], PackageReferences = [new PackageReferenceEntry { Name = "Fixture.Package", Version = "1.2.3" }]
            }];
            index.Symbols = [new ProjectSymbolEntry
            {
                Id = "M:Fixture.Member", Name = "Member", QualifiedName = "Fixture.Member", Kind = "Method", Accessibility = "Public",
                Namespace = "Fixture", ContainingType = "Fixture.Type", ReturnType = "System.Int32", ParameterTypes = ["System.String"],
                BaseTypes = ["System.Object"], Interfaces = ["Fixture.IType"], RelativePath = "Sample.cs", Line = 7, IsTestSymbol = true
            }];
            index.SymbolReferences = [new ProjectSymbolReference
            {
                SourceSymbolId = "M:Fixture.Source", TargetSymbolId = "M:Fixture.Target", TargetQualifiedName = "Fixture.Target",
                ReferenceKind = "Invocation", RelativePath = "Sample.cs", Line = 8
            }];
            index.CallGraph = [new ProjectCallEdge
            {
                CallerSymbolId = "M:Fixture.Caller", CallerQualifiedName = "Fixture.Caller", CalleeSymbolId = "M:Fixture.Callee",
                CalleeQualifiedName = "Fixture.Callee", RelativePath = "Sample.cs", Line = 9
            }];
            index.Diagnostics = [new ProjectIndexDiagnostic
            {
                Severity = "Warning", Id = "FIX707", Message = "Fixture diagnostic", RelativePath = "Sample.cs", Line = 10
            }];
            Transform?.Invoke(index);
            Returned.Add(index);
            Expected.Add(IndexOwnershipJson(index));
            return index;
        }
        public Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(ProjectIndex index, string query, int limit, CancellationToken token) =>
            _inner.SearchAsync(index, query, limit, token);
    }

    private sealed class IndexOwnershipAgents(IndexOwnershipIndexer indexer) : IDeveloperAgent, IPatchJudgeAgent, IReviewerAgent
    {
        public List<(string Role, ProjectIndex Index)> Views { get; } = [];
        public bool CheckGraph { get; init; } = true;
        public bool RejectFirst { get; init; }
        public Action<string, ProjectIndex, TaskStep?>? Hook { get; init; }
        public Func<string, DeveloperContext, Task<CodePatch>>? Develop { get; init; }
        private readonly Dictionary<string, int> _reviews = [];
        public void Observe(string role, ProjectIndex index, TaskStep? step)
        {
            if (CheckGraph) Assert.Equal(indexer.Expected[^1], IndexOwnershipJson(index));
            lock (Views) Views.Add((role, index));
            Hook?.Invoke(role, index, step);
        }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token) => CreateAsync("developer", context);
        public Task<CodePatch> CreateAsync(string role, DeveloperContext context)
        {
            var patch = IndexOwnershipPatch(context);
            Observe(role, context.ProjectIndex, context.WorkItem);
            return Develop is null ? Task.FromResult(patch) : Develop(role, context);
        }
        public Task<PatchJudgeDecision> SelectBestAsync(PatchJudgeContext context, CancellationToken token)
        {
            Observe("judge", context.ProjectIndex, context.WorkItem);
            return Task.FromResult(new PatchJudgeDecision { SelectedCandidateId = context.Candidates[0].CandidateId });
        }
        public Task<ReviewResult> ReviewAsync(ReviewerContext context, CancellationToken token)
        {
            Observe("reviewer", context.ProjectIndex, context.WorkItem);
            int count;
            lock (_reviews) { count = _reviews.GetValueOrDefault(context.WorkItem.Id) + 1; _reviews[context.WorkItem.Id] = count; }
            return Task.FromResult(new ReviewResult { Approved = !RejectFirst || count > 1, Summary = "Stable review" });
        }
    }

    private sealed class IndexOwnershipSession(IndexOwnershipAgents agents) : IDeveloperAgent, IDeveloperSessionRunner
    {
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token) =>
            throw new InvalidOperationException("Session path required");
        public Task<CodePatch> RunSessionAsync(DeveloperContext context, Guid runId, IAgentRunProgressReporter reporter, CancellationToken token) =>
            agents.CreateAsync("session", context);
    }

    private sealed class IndexOwnershipMemory(Action<ProjectIndex> callback) : IProjectMemory
    {
        public ProjectIndex? Value { get; private set; }
        public Task SetAsync(string path, ProjectIndex index, CancellationToken token)
        {
            Value = index;
            callback(index);
            return Task.CompletedTask;
        }
        public Task<ProjectIndex?> GetAsync(string path, CancellationToken token) => Task.FromResult(Value);
    }
}
