using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Orchestration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Memory;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;
using CodingAgent.Infrastructure.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    private static readonly string[] ReviewCancellationStages =
        ["patch.created", "review.started", "review.history", "review.return", "review.memory", "review.completed"];

    public static IEnumerable<object[]> ReviewCancellationBoundaryCases()
    {
        foreach (var mode in new[] { "normal", "repair" })
        foreach (var approved in new[] { false, true })
        foreach (var boundary in ReviewCancellationStages)
            yield return [mode, approved, boundary];
    }

    [Theory]
    [MemberData(nameof(ReviewCancellationBoundaryCases))]
    public async Task ReviewCancellation_FencesReviewDispatchReturnAdoptionAndRetry(string mode, bool approved, string boundary)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateReviewCancellationHarness(mode, cancellation, boundary);
        h.Payload = approved ? "approved" : "rejected";
        var result = await CreateReviewCancellationOrchestrator(h).RunAsync(ReviewCancellationRequest(), h, cancellation.Token);
        var stop = Array.IndexOf(ReviewCancellationStages, boundary);
        var adopted = stop >= 4 ? 1 : 0;

        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(ReviewCancellationStages.Take(stop + 1).Append("run.cancelled"), h.Trace);
        Assert.Equal(stop >= 3 ? 1 : 0, h.TargetReviewCalls);
        Assert.Equal(1, h.TargetDeveloperCalls);
        Assert.Equal(h.InitialReviews + adopted, result.ReviewIterations);
        Assert.Equal(h.InitialReviews + adopted, result.Reviews.Count);
        Assert.Equal(adopted, h.TargetReviewEntries.Count);
        if (adopted == 1)
        {
            var owned = result.Reviews.Last();
            Assert.NotSame(h.ProducedReviews.Single().Review, owned);
            Assert.Equal(approved, owned.Approved);
            Assert.Equal(JsonSerializer.Serialize(owned), h.TargetReviewEntries.Single().Content);
        }
        Assert.DoesNotContain(h.Entries, entry => entry.Type == ConversationEntryType.Error);
        await AssertReviewCancellationNoLaterEffectsAsync(h, result, preserve: true);
    }

    public static IEnumerable<object[]> ReviewCancellationPayloadCases()
    {
        foreach (var mode in new[] { "normal", "repair" })
        foreach (var payload in new[] { "null", "tamper", "throw", "tamper-throw" })
        foreach (var cancel in new[] { false, true })
            yield return [mode, payload, cancel];
    }

    [Theory]
    [MemberData(nameof(ReviewCancellationPayloadCases))]
    public async Task ReviewCancellation_LateReviewCannotBecomeFailureOrBeAdopted(string mode, string payload, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateReviewCancellationHarness(mode, cancellation, cancel ? "review.return" : null);
        h.Payload = payload;
        var result = await CreateReviewCancellationOrchestrator(h).RunAsync(ReviewCancellationRequest(), h, cancellation.Token);

        Assert.Equal(cancel ? AgentRunStatus.Cancelled : AgentRunStatus.Failed, result.Status);
        Assert.Equal(ReviewCancellationStages.Take(4).Concat(cancel ? new[] { "run.cancelled" } : ["error.memory", "run.failed"]), h.Trace);
        Assert.Equal(h.InitialReviews, result.ReviewIterations);
        Assert.Equal(h.InitialReviews, result.Reviews.Count);
        Assert.Empty(h.TargetReviewEntries);
        Assert.Equal(cancel ? 0 : 1, h.Entries.Count(entry => entry.Type == ConversationEntryType.Error));
        Assert.Equal(1, h.TargetReviewCalls);
        Assert.Equal(1, h.TargetDeveloperCalls);
        await AssertReviewCancellationNoLaterEffectsAsync(h, result, preserve: cancel);
    }

    public static IEnumerable<object[]> ReviewCancellationCriticalCases()
    {
        foreach (var mode in new[] { "normal", "repair" })
        foreach (var kind in new[] { "durable-integrity", "deadline", "artifact-integrity" })
        foreach (var cancel in new[] { false, true })
            yield return [mode, kind, cancel];
    }

    [Theory]
    [MemberData(nameof(ReviewCancellationCriticalCases))]
    public async Task ReviewCancellation_CriticalExceptionPrecedenceIsUnchanged(string mode, string kind, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateReviewCancellationHarness(mode, cancellation, cancel ? "review.return" : null);
        var sentinel = kind switch
        {
            "durable-integrity" => (Exception)new DurableOperationIntegrityException("Review integrity sentinel"),
            "deadline" => new DurableOperationDeadlineExceededException("Review deadline sentinel"),
            _ => new OrchestrationArtifactIntegrityException("Review artifact sentinel")
        };
        h.CriticalException = sentinel;
        var run = CreateReviewCancellationOrchestrator(h).RunAsync(ReviewCancellationRequest(), h, cancellation.Token);
        AgentRunResult? result = null;
        if (kind == "durable-integrity") Assert.Same(sentinel, await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => run));
        else
        {
            result = await run;
            Assert.Equal(kind == "deadline" ? AgentRunStatus.TimedOut : AgentRunStatus.Failed, result.Status);
            Assert.Contains(sentinel.Message, result.FailureReason, StringComparison.Ordinal);
            Assert.Equal(h.InitialReviews, result.ReviewIterations);
            Assert.Equal(h.InitialReviews, result.Reviews.Count);
        }
        Assert.DoesNotContain("run.cancelled", h.Trace);
        Assert.DoesNotContain("review.memory", h.Trace);
        Assert.DoesNotContain("review.completed", h.Trace);
        await AssertReviewCancellationNoLaterEffectsAsync(h, result, preserve: kind == "durable-integrity");
    }

    [Theory]
    [InlineData("normal", false)]
    [InlineData("normal", true)]
    [InlineData("repair", false)]
    [InlineData("repair", true)]
    [InlineData("parallel", false)]
    [InlineData("parallel", true)]
    public async Task ReviewCancellation_UncancelledApprovalRejectionRetryAndRepairComplete(string mode, bool rejectFirst)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateReviewCancellationHarness(mode, cancellation, null);
        h.RejectFirst = rejectFirst;
        h.SynchronizeParallelReviews = mode == "parallel";
        var result = await CreateReviewCancellationOrchestrator(h).RunAsync(ReviewCancellationRequest(), h, cancellation.Token);

        Assert.False(cancellation.IsCancellationRequested);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(rejectFirst ? 2 : 1, h.TargetReviewCalls);
        Assert.Equal(h.TargetReviewCalls, h.TargetDeveloperCalls);
        Assert.Equal(h.TargetReviewCalls, h.TargetReviewEntries.Count);
        Assert.Equal(h.InitialReviews + h.TargetReviewCalls + (mode == "parallel" ? 1 : 0), result.ReviewIterations);
        Assert.Equal(result.ReviewIterations, result.Reviews.Count);
        Assert.Equal(h.TargetReviewCalls, result.Reviews.Count(review =>
            review.ReviewerRole.StartsWith("Target-", StringComparison.Ordinal)));
        Assert.Equal(mode == "parallel", h.ParallelReviewsWereConcurrent);
        Assert.Equal(mode == "normal" ? 1 : 2, result.Changes.Count);
        Assert.Equal(mode == "repair" ? 1 : 0, result.BuildFixIterations);
        Assert.NotEmpty(h.Commands.Calls);
        Assert.Contains("sealed", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")), StringComparison.Ordinal);
        if (mode == "parallel") Assert.Contains("sealed", await File.ReadAllTextAsync(Path.Combine(_project, "Peer.cs")), StringComparison.Ordinal);
        Assert.True(h.Locks.Lease?.DisposeCalled);
        Assert.Equal(1, h.CleanupCalls);
        Assert.False(h.CleanupTokenCanBeCanceled);
        AssertReviewCancellationProducerOwnership(h);
    }

    public static IEnumerable<object[]> ReviewCancellationAsyncCases()
    {
        foreach (var mode in new[] { "normal", "repair", "parallel" })
        foreach (var payload in new[] { "approved", "rejected", "null", "tamper", "throw", "tamper-throw" })
            yield return [mode, payload];
    }

    [Theory]
    [MemberData(nameof(ReviewCancellationAsyncCases))]
    public async Task ReviewCancellation_ActualLateReviewerIsDrainedWithoutAdoption(string mode, string payload)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateReviewCancellationHarness(mode, cancellation, null);
        h.Payload = payload;
        h.DelayReview = true;
        var run = CreateReviewCancellationOrchestrator(h).RunAsync(ReviewCancellationRequest(), h, cancellation.Token);
        var incompleteBefore = false;
        var incompleteAfter = false;
        var prefixCount = 0;
        try
        {
            await h.ReviewEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (mode == "parallel") await h.PeerCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            incompleteBefore = !run.IsCompleted;
            prefixCount = h.Trace.Count;
            cancellation.Cancel();
            incompleteAfter = !run.IsCompleted;
        }
        finally { h.Release.TrySetResult(); }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(incompleteBefore);
        Assert.True(incompleteAfter);
        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(new[] { "review.return", "run.cancelled" }, h.Trace.Skip(prefixCount));
        var alreadyAdopted = h.InitialReviews + (mode == "parallel" ? 1 : 0);
        Assert.Equal(alreadyAdopted, result.ReviewIterations);
        Assert.Equal(alreadyAdopted, result.Reviews.Count);
        Assert.Empty(h.TargetReviewEntries);
        Assert.Equal(1, h.TargetReviewCalls);
        Assert.Equal(1, h.TargetDeveloperCalls);
        Assert.Equal(mode == "parallel" ? 1 : 0, h.PeerReviewCalls);
        Assert.DoesNotContain(h.Entries, entry => entry.Type == ConversationEntryType.Error);
        await AssertReviewCancellationNoLaterEffectsAsync(h, result, preserve: true);
    }

    public static IEnumerable<object[]> ReviewCancellationBatchCases()
    {
        foreach (var mode in new[] { "normal", "parallel" })
        {
            yield return [mode, "development.batch.started", false, true];
            yield return [mode, "batch.index.return", false, true];
            yield return [mode, "batch.index.return", true, true];
            yield return [mode, "batch.index.return", true, false];
        }
    }

    [Theory]
    [MemberData(nameof(ReviewCancellationBatchCases))]
    public async Task ReviewCancellation_BatchAdmissionDoesNotConsumeOrDispatchAfterCancellation(string mode, string boundary, bool invalidIndex, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateReviewCancellationHarness(mode, cancellation, cancel ? boundary : null);
        h.BatchProbe = true;
        h.InvalidBatchIndex = invalidIndex;
        var result = await CreateReviewCancellationOrchestrator(h).RunAsync(ReviewCancellationRequest(), h, cancellation.Token);

        Assert.Equal(cancel ? AgentRunStatus.Cancelled : AgentRunStatus.Failed, result.Status);
        var prefix = boundary == "development.batch.started" ? new[] { boundary } : ["development.batch.started", "batch.index.return"];
        Assert.Equal(prefix.Concat(cancel ? new[] { "run.cancelled" } : ["error.memory", "run.failed"]), h.Trace);
        Assert.Equal(boundary == "development.batch.started" ? 1 : 2, h.IndexCalls);
        Assert.Equal(0, h.TargetDeveloperCalls);
        Assert.Equal(0, h.TargetReviewCalls);
        Assert.Empty(result.PatchSelections);
        Assert.Empty(result.Reviews);
        Assert.Equal(0, result.ReviewIterations);
        Assert.All(result.Plan!.Steps, step => Assert.Equal(WorkItemStatus.Pending, step.Status));
        await AssertReviewCancellationNoLaterEffectsAsync(h, result, preserve: cancel);
    }

    private AgentRunRequest ReviewCancellationRequest() => new() { Task = "Make sample types sealed", ProjectPath = _project };

    private ReviewCancellationHarness CreateReviewCancellationHarness(string mode, CancellationTokenSource cancellation, string? boundary)
    {
        if (mode == "parallel") File.WriteAllText(Path.Combine(_project, "Peer.cs"), "public class Peer {}");
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "workspaces"), MaxReviewIterations = 2,
            MaxBuildFixIterations = 1, MaxParallelism = 3, DeveloperCandidateCount = 1, MaxDeveloperCandidateCount = 4 };
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root], AllowedExecutables = ["dotnet", "git"] });
        return new ReviewCancellationHarness(mode, cancellation, boundary, _project, options, validator);
    }

    private static AgentOrchestrator CreateReviewCancellationOrchestrator(ReviewCancellationHarness h)
    {
        var git = new FakeGitTool();
        var fingerprint = new SourceIntegrationFingerprintProvider(h.Validator, h.Options);
        var integration = new SourceIntegrationCoordinator(new LocalSourceIntegrationJournal(), fingerprint, h, git,
            NullLogger<SourceIntegrationCoordinator>.Instance);
        return new AgentOrchestrator(h, h, new FakePatchJudge(), h, h, new InMemoryProjectMemory(), h, h.Validator,
            h, h.Locks, h, h.Commands, git, integration, fingerprint, new AgentExecutionLeaseAccessor(),
            new AgentExecutionBudget(), h.Options, NullLogger<AgentOrchestrator>.Instance);
    }

    private async Task AssertReviewCancellationNoLaterEffectsAsync(ReviewCancellationHarness h, AgentRunResult? result, bool preserve)
    {
        Assert.Equal(h.ApplyCountAtTarget, h.WorkspaceApplyCalls);
        Assert.Equal(0, h.SourceApplyCalls);
        Assert.Equal(h.CommandsAtTarget, h.Commands.Calls.Count);
        if (result is not null) Assert.Equal(h.InitialReviews, result.Changes.Count);
        Assert.DoesNotContain(h.Trace, stage => stage is "patch.applied.to.workspace" or "validation.started" or "run.completed");
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        if (h.Mode == "parallel") Assert.Equal("public class Peer {}", await File.ReadAllTextAsync(Path.Combine(_project, "Peer.cs")));
        Assert.Equal(h.WorkspaceAtTarget, h.WorkspaceAtCleanup);
        Assert.True(h.Locks.Lease?.DisposeCalled);
        Assert.Equal(1, h.CleanupCalls);
        Assert.False(h.CleanupTokenCanBeCanceled);
        Assert.Equal(preserve, h.PreservedAtCleanup);
        AssertReviewCancellationProducerOwnership(h);
    }

    private static void AssertReviewCancellationProducerOwnership(ReviewCancellationHarness h)
    {
        foreach (var produced in h.ProducedReviews) Assert.Equal(produced.Json, JsonSerializer.Serialize(produced.Review));
        foreach (var produced in h.ProducedPatches) Assert.Equal(produced.Json, JsonSerializer.Serialize(produced.Patch));
    }

    // Collaborators deliberately ignore cancellation. The patch wrapper records entry and calls
    // the real isolated-workspace applier with None: absence of effects must come from dispatch fencing.
    private sealed class ReviewCancellationHarness : IPlannerAgent, IDeveloperAgent, IReviewerAgent, IProjectIndexer,
        IConversationMemory, IWorkspaceManager, IPatchApplier, IAgentRunProgressReporter
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly string? _boundary;
        private readonly string _source;
        private readonly WorkspaceManager _workspaceManager;
        private readonly ProjectIndexer _indexer;
        private readonly PatchApplier _patchApplier;
        private readonly object _sync = new();
        private bool _started;
        private bool _reviewHistoryPending;
        private int _developerCalls;
        private int _parallelReviewArrivals;
        private readonly TaskCompletionSource _parallelReviewsReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReviewCancellationHarness(string mode, CancellationTokenSource cancellation, string? boundary,
            string source, AgentOptions options, ProjectPathValidator validator)
        {
            Mode = mode; _cancellation = cancellation; _boundary = boundary; _source = source; Options = options; Validator = validator;
            _workspaceManager = new WorkspaceManager(options); _indexer = new ProjectIndexer(options); _patchApplier = new PatchApplier(validator);
            Commands = new ReviewCancellationCommands(mode == "repair");
        }
        public string Mode { get; }
        public string TargetId => Mode == "repair" ? "validation-fix-1" : "sample-change";
        public int InitialReviews => Mode == "repair" ? 1 : 0;
        public AgentOptions Options { get; }
        public ProjectPathValidator Validator { get; }
        public TrackingProjectLockProvider Locks { get; } = new();
        public ReviewCancellationCommands Commands { get; }
        public WorkspaceHandle? Workspace { get; private set; }
        public string Payload { get; set; } = "approved";
        public bool RejectFirst { get; set; }
        public bool DelayReview { get; set; }
        public bool SynchronizeParallelReviews { get; set; }
        public bool ParallelReviewsWereConcurrent { get; private set; }
        public bool BatchProbe { get; set; }
        public bool InvalidBatchIndex { get; set; }
        public Exception? CriticalException { get; set; }
        public TaskCompletionSource ReviewEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PeerCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Trace { get; } = [];
        public List<ConversationEntry> Entries { get; } = [];
        public List<ConversationEntry> TargetReviewEntries { get; } = [];
        public List<(ReviewResult Review, string Json)> ProducedReviews { get; } = [];
        public List<(CodePatch Patch, string Json)> ProducedPatches { get; } = [];
        public int TargetReviewCalls { get; private set; }
        public int TargetDeveloperCalls { get; private set; }
        public int PeerReviewCalls { get; private set; }
        public int IndexCalls { get; private set; }
        public int WorkspaceApplyCalls { get; private set; }
        public int SourceApplyCalls { get; private set; }
        public int ApplyCountAtTarget { get; private set; }
        public int CommandsAtTarget { get; private set; }
        public string[] WorkspaceAtTarget { get; private set; } = [];
        public string[] WorkspaceAtCleanup { get; private set; } = [];
        public int CleanupCalls { get; private set; }
        public bool PreservedAtCleanup { get; private set; }
        public bool CleanupTokenCanBeCanceled { get; private set; }
        private void Arrive(string stage)
        {
            lock (_sync) Trace.Add(stage);
            if (stage == _boundary) _cancellation.Cancel();
        }
        private string[] WorkspaceSnapshot() => (Mode == "parallel" ? new[] { "Sample.cs", "Peer.cs" } : ["Sample.cs"])
            .Select(path => path + "\n" + File.ReadAllText(Path.Combine(Workspace!.RootPath, path))).ToArray();
        private void Start()
        {
            if (_started) return;
            _started = true; ApplyCountAtTarget = WorkspaceApplyCalls; CommandsAtTarget = Commands.Calls.Count;
            WorkspaceAtTarget = WorkspaceSnapshot();
        }
        public async Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken token)
        {
            var plan = await new FakePlanner().CreatePlanAsync(context, CancellationToken.None);
            if (Mode == "parallel") plan.Steps.Add(new TaskStep { Id = "peer-change", Title = "Update Peer", Description = "Make Peer sealed",
                Module = "Peer", RequiredRole = "BackendDeveloper", AllowedPaths = ["Peer.cs"], TargetFiles = ["Peer.cs"], AcceptanceCriteria = ["Peer is sealed"] });
            return plan;
        }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token)
        {
            var n = Interlocked.Increment(ref _developerCalls);
            if (context.WorkItem.Id == TargetId) TargetDeveloperCalls++;
            var name = context.WorkItem.Id == "peer-change" ? "Peer" : "Sample";
            var file = context.ProjectIndex.Files.Single(f => f.RelativePath == name + ".cs");
            var patch = new CodePatch { WorkItemId = context.WorkItem.Id, AuthorRole = context.WorkItem.RequiredRole, Summary = "Seal type",
                Changes = [new FilePatch { FilePath = file.RelativePath, Operation = PatchOperation.Update, OriginalContentHash = file.ContentHash,
                    OriginalContent = file.Content, NewContent = $"public sealed class {name} {{ public int Value => {n}; }}", Reason = "Prevent inheritance" }] };
            lock (_sync) ProducedPatches.Add((patch, JsonSerializer.Serialize(patch)));
            return Task.FromResult(patch);
        }
        public async Task<ReviewResult> ReviewAsync(ReviewerContext context, CancellationToken token)
        {
            if (SynchronizeParallelReviews)
            {
                if (Interlocked.Increment(ref _parallelReviewArrivals) == 2)
                {
                    ParallelReviewsWereConcurrent = true;
                    _parallelReviewsReleased.TrySetResult();
                }
                await _parallelReviewsReleased.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            if (context.WorkItem.Id != TargetId)
            {
                if (context.WorkItem.Id == "peer-change") PeerReviewCalls++;
                return new ReviewResult { Approved = true, ReviewerRole = "OtherReviewer", Summary = "Approved" };
            }
            TargetReviewCalls++;
            if (DelayReview) { ReviewEntered.TrySetResult(); await Release.Task; }
            if (Payload.StartsWith("tamper", StringComparison.Ordinal)) context.Patch.Changes[0].NewContent = "forged";
            var supplied = Payload == "null" ? null : new ReviewResult
            {
                Approved = Payload != "rejected" && !(RejectFirst && TargetReviewCalls == 1), ReviewerRole = $"Target-{TargetReviewCalls}",
                Summary = "Review result", Issues = [new ReviewIssue { FilePath = "Sample.cs", Problem = "Check compatibility", Suggestion = "Keep the contract" }]
            };
            if (supplied is not null) lock (_sync) ProducedReviews.Add((supplied, JsonSerializer.Serialize(supplied)));
            Arrive("review.return");
            if (CriticalException is not null) throw CriticalException;
            if (Payload is "throw" or "tamper-throw") throw new InvalidOperationException("Ordinary reviewer failure");
            return supplied!;
        }
        public async Task<ProjectIndex> BuildIndexAsync(string path, CancellationToken token)
        {
            IndexCalls++;
            var index = await _indexer.BuildIndexAsync(path, CancellationToken.None);
            if (BatchProbe && IndexCalls == 2) { Arrive("batch.index.return"); if (InvalidBatchIndex) return null!; }
            return index;
        }
        public Task<IReadOnlyList<ProjectSearchResult>> SearchAsync(ProjectIndex index, string query, int limit, CancellationToken token) =>
            _indexer.SearchAsync(index, query, limit, CancellationToken.None);
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token)
        {
            lock (_sync) Entries.Add(entry);
            if (entry.Type == ConversationEntryType.Review && entry.Role.StartsWith("Target-", StringComparison.Ordinal))
            { lock (_sync) TargetReviewEntries.Add(entry); Arrive("review.memory"); }
            if (_started && entry.Type == ConversationEntryType.Error) Arrive("error.memory");
            return Task.FromResult(entry);
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, CancellationToken token)
        {
            if (_reviewHistoryPending) { _reviewHistoryPending = false; Arrive("review.history"); }
            lock (_sync) return Task.FromResult<IReadOnlyList<ConversationEntry>>(Entries.ToArray());
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, long after, int limit, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected cursor history read");
        public async Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(Guid runId, string path, CancellationToken token)
        { Workspace = await _workspaceManager.CreateIsolatedWorkspaceAsync(runId, path, token); return Workspace; }
        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken token)
        {
            CleanupCalls++; PreservedAtCleanup = workspace.Preserve; CleanupTokenCanBeCanceled = token.CanBeCanceled;
            WorkspaceAtCleanup = WorkspaceSnapshot(); return _workspaceManager.DeleteWorkspaceAsync(workspace, token);
        }
        public Task<PatchRollbackToken> ApplyAsync(string path, CodePatch patch, IReadOnlyCollection<string> allowed, CancellationToken token) =>
            throw new InvalidOperationException("Mutation-lease overload required");
        public Task<PatchRollbackToken> ApplyAsync(string path, CodePatch patch, IReadOnlyCollection<string> allowed, IProjectLockLease lease, CancellationToken token)
        {
            if (Path.GetFullPath(path).Equals(Path.GetFullPath(_source), StringComparison.OrdinalIgnoreCase)) SourceApplyCalls++;
            else WorkspaceApplyCalls++;
            return _patchApplier.ApplyAsync(path, patch, allowed, lease, CancellationToken.None);
        }
        public Task RollbackAsync(PatchRollbackToken token, CancellationToken cancellationToken) => _patchApplier.RollbackAsync(token, cancellationToken);
        public Task RollbackAsync(PatchRollbackToken token, IProjectLockLease lease, CancellationToken cancellationToken) =>
            _patchApplier.RollbackAsync(token, lease, cancellationToken);
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken token)
        {
            var target = progress.WorkItemId == TargetId;
            if (BatchProbe && progress.EventType == "development.batch.started") Start();
            if (target && progress.EventType == "patch.created") Start();
            if (target && progress.EventType == "review.started") _reviewHistoryPending = true;
            if (_started && (target || progress.WorkItemId is null)) Arrive(progress.EventType);
            if (progress.WorkItemId == "peer-change" && progress.EventType == "review.completed") PeerCompleted.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ReviewCancellationCommands(bool failFirstBuild) : IDotnetTool
    {
        private int _builds;
        public List<string> Calls { get; } = [];
        public Task<CommandResult> RestoreAsync(string path, CancellationToken token) => Complete("restore", false);
        public Task<CommandResult> BuildAsync(string path, CancellationToken token) => Complete("build", failFirstBuild && ++_builds == 1);
        public Task<CommandResult> TestAsync(string path, CancellationToken token) => Complete("test", false);
        public Task<IReadOnlyDictionary<string, CommandResult>> RunConfiguredQualityGatesAsync(string path, CancellationToken token)
        { Calls.Add("quality"); return Task.FromResult<IReadOnlyDictionary<string, CommandResult>>(new Dictionary<string, CommandResult>()); }
        private Task<CommandResult> Complete(string command, bool failed)
        {
            Calls.Add(command);
            return Task.FromResult(new CommandResult { Status = failed ? CommandExecutionStatus.Failed : CommandExecutionStatus.Succeeded,
                FileName = "dotnet", Arguments = command, ExitCode = failed ? 1 : 0, TotalTests = command == "test" ? 1 : null,
                PassedTests = command == "test" ? 1 : null, StandardOutput = failed ? "Sample.cs(1,1): error CS1002: repair required" : "Passed" });
        }
    }
}
