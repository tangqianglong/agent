using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Workspaces;

namespace CodingAgent.UnitTests;

public sealed partial class AgentOrchestratorTests
{
    private static string[] CandidateCancellationStages(int count) => count == 1
        ? ["patch.candidates.started", "candidate.history.1", "developer.return.1", "patch.candidate.created", "patch.selected"]
        : ["patch.candidates.started", "candidate.history.1", "developer.return.1", "patch.candidate.created",
            "candidate.history.2", "developer.return.2", "patch.candidate.created", "patch.judge.started",
            "judge.history", "judge.return", "patch.selected"];

    public static IEnumerable<object[]> CandidateCancellationBoundaryCases()
    {
        foreach (var session in new[] { false, true })
        foreach (var count in new[] { 1, 2 })
        foreach (var boundary in CandidateCancellationStages(count).Distinct())
            yield return [session, count, boundary];
    }

    [Theory]
    [MemberData(nameof(CandidateCancellationBoundaryCases))]
    public async Task CandidateCancellation_StopsAtReturnAndPublicationBoundaries(bool session, int count, string boundary)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateCandidateCancellationHarness(cancellation, boundary, count);
        var sut = CreateCandidateCancellationOrchestrator(h, session);
        var result = await sut.RunAsync(CandidateCancellationRequest(), h, cancellation.Token);

        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        var stages = CandidateCancellationStages(count);
        var stop = Array.IndexOf(stages, boundary);
        Assert.Equal(stages.Take(stop + 1).Append("run.cancelled"), h.Trace);
        Assert.Equal(stages.Take(stop + 1).Count(stage => stage.StartsWith("developer.return.", StringComparison.Ordinal)), h.DeveloperCalls);
        Assert.Equal(session ? 0 : h.DeveloperCalls, h.DirectCalls);
        Assert.Equal(session ? h.DeveloperCalls : 0, h.SessionCalls);
        if (boundary == "patch.selected") Assert.Single(result.PatchSelections);
        else Assert.Empty(result.PatchSelections);
        Assert.DoesNotContain(h.Entries, entry => entry.Type == ConversationEntryType.Error);
        await AssertCandidateCancellationNoDispatchAsync(h, result, true);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task CandidateCancellation_RejectionReporterCannotDispatchAnotherCandidate(bool session, int count)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateCandidateCancellationHarness(cancellation, "patch.candidate.rejected", count);
        h.DeveloperPayload = "invalid-path";
        var result = await CreateCandidateCancellationOrchestrator(h, session)
            .RunAsync(CandidateCancellationRequest(), h, cancellation.Token);

        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(new[] { "patch.candidates.started", "candidate.history.1", "developer.return.1",
            "patch.candidate.rejected", "run.cancelled" }, h.Trace);
        Assert.Equal(1, h.DeveloperCalls);
        Assert.Empty(result.PatchSelections);
        Assert.DoesNotContain(h.Entries, entry => entry.Type == ConversationEntryType.Error);
        await AssertCandidateCancellationNoDispatchAsync(h, result, true);
    }

    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, false)]
    [InlineData(false, 2, false)]
    [InlineData(true, 2, false)]
    [InlineData(false, 2, true)]
    [InlineData(true, 2, true)]
    public async Task CandidateCancellation_ActiveSelectionAndRejectedPeerSemanticsRemain(bool session, int count, bool rejectedPeer)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateCandidateCancellationHarness(cancellation, null, count);
        if (rejectedPeer) h.DeveloperPayload = "invalid-path";
        var result = await CreateCandidateCancellationOrchestrator(h, session)
            .RunAsync(CandidateCancellationRequest(), h, cancellation.Token);

        // Only the actual patch.selected callback cancels; candidate generation/selection is active.
        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(count, h.DeveloperCalls);
        var selection = Assert.Single(result.PatchSelections);
        Assert.Equal(count, selection.Candidates.Count);
        Assert.False(selection.UsedFallback);
        Assert.EndsWith(rejectedPeer ? "-c2" : "-c1", selection.SelectedCandidateId, StringComparison.Ordinal);
        Assert.Equal(rejectedPeer ? 0 : count - 1, h.JudgeCalls);
        var valid = selection.Candidates.Where(candidate => candidate.IsValid).ToArray();
        Assert.Equal(rejectedPeer ? 1 : count, valid.Length);
        foreach (var candidate in valid)
            Assert.Equal("public sealed class Sample {}", Assert.Single(candidate.Patch.Changes).NewContent);
        if (rejectedPeer)
        {
            var rejected = Assert.Single(selection.Candidates, candidate => !candidate.IsValid);
            Assert.NotEmpty(rejected.ValidationErrors);
            Assert.Equal(JsonSerializer.Serialize(new CodePatch()), JsonSerializer.Serialize(rejected.Patch));
        }
        Assert.DoesNotContain(h.Entries, entry => entry.Type == ConversationEntryType.Error);
        await AssertCandidateCancellationNoDispatchAsync(h, result, true);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task CandidateCancellation_UncancelledRunStillCompletes(bool session, int count)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateCandidateCancellationHarness(cancellation, null, count);
        h.FenceSelection = false;
        var result = await CreateCandidateCancellationOrchestrator(h, session)
            .RunAsync(CandidateCancellationRequest(), h, cancellation.Token);

        Assert.False(cancellation.IsCancellationRequested);
        Assert.Equal(AgentRunStatus.Succeeded, result.Status);
        Assert.Equal(count, h.DeveloperCalls);
        Assert.Equal(1, h.ReviewerCalls);
        Assert.Single(result.Changes);
        Assert.Single(result.PatchSelections);
        Assert.NotEmpty(h.Commands.Operations);
        Assert.Equal("public sealed class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.True(h.Locks.Lease?.DisposeCalled);
        Assert.Equal(1, h.CleanupCalls);
        Assert.False(h.CleanupTokenCanBeCanceled);
    }

    public static IEnumerable<object[]> CandidateCancellationDeveloperPayloadCases()
    {
        foreach (var session in new[] { false, true })
        foreach (var payload in new[] { "null-patch", "invalid-path", "throw" })
        foreach (var cancel in new[] { false, true })
            yield return [session, payload, cancel];
    }

    [Theory]
    [MemberData(nameof(CandidateCancellationDeveloperPayloadCases))]
    public async Task CandidateCancellation_LateDeveloperPayloadIsNotRejectedOrAdopted(bool session, string payload, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateCandidateCancellationHarness(cancellation, cancel ? "developer.return.1" : null, 1);
        h.DeveloperPayload = payload;
        var result = await CreateCandidateCancellationOrchestrator(h, session)
            .RunAsync(CandidateCancellationRequest(), h, cancellation.Token);

        Assert.Equal(cancel ? AgentRunStatus.Cancelled : AgentRunStatus.Failed, result.Status);
        var prefix = new[] { "patch.candidates.started", "candidate.history.1", "developer.return.1" };
        Assert.Equal(prefix.Concat(cancel ? new[] { "run.cancelled" } : ["patch.candidate.rejected", "error.memory", "run.failed"]), h.Trace);
        Assert.Empty(result.PatchSelections);
        Assert.Equal(cancel ? 0 : 1, h.Entries.Count(entry => entry.Type == ConversationEntryType.Error));
        await AssertCandidateCancellationNoDispatchAsync(h, result, cancel);
    }

    public static IEnumerable<object[]> CandidateCancellationJudgePayloadCases()
    {
        foreach (var payload in new[] { "null-decision", "unknown-id", "throw", "tamper", "tamper-throw" })
        foreach (var cancel in new[] { false, true })
            yield return [payload, cancel];
    }

    [Theory]
    [MemberData(nameof(CandidateCancellationJudgePayloadCases))]
    public async Task CandidateCancellation_JudgeCancellationCannotBecomeFallbackOrIntegrityFailure(string payload, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateCandidateCancellationHarness(cancellation, cancel ? "judge.return" : null, 2);
        h.JudgePayload = payload;
        var result = await CreateCandidateCancellationOrchestrator(h, false)
            .RunAsync(CandidateCancellationRequest(), h, cancellation.Token);

        var activeIntegrityFailure = !cancel && payload.StartsWith("tamper", StringComparison.Ordinal);
        Assert.Equal(activeIntegrityFailure ? AgentRunStatus.Failed : AgentRunStatus.Cancelled, result.Status);
        var prefix = CandidateCancellationStages(2).Take(10);
        Assert.Equal(prefix.Concat(cancel ? new[] { "run.cancelled" } : activeIntegrityFailure
            ? ["error.memory", "run.failed"] : ["patch.selected", "run.cancelled"]), h.Trace);
        if (cancel || activeIntegrityFailure) Assert.Empty(result.PatchSelections);
        else
        {
            var selection = Assert.Single(result.PatchSelections);
            Assert.True(selection.UsedFallback);
            Assert.EndsWith("-c1", selection.SelectedCandidateId, StringComparison.Ordinal);
            Assert.All(selection.Candidates, candidate => Assert.True(candidate.IsValid));
        }
        Assert.Equal(activeIntegrityFailure ? 1 : 0, h.Entries.Count(entry => entry.Type == ConversationEntryType.Error));
        await AssertCandidateCancellationNoDispatchAsync(h, result, !activeIntegrityFailure);
    }

    public static IEnumerable<object[]> CandidateCancellationCriticalExceptionCases()
    {
        foreach (var role in new[] { "developer", "judge" })
        foreach (var deadline in new[] { false, true })
        foreach (var cancel in new[] { false, true })
            yield return [role, deadline, cancel];
    }

    [Theory]
    [MemberData(nameof(CandidateCancellationCriticalExceptionCases))]
    public async Task CandidateCancellation_CriticalExceptionsKeepExistingPrecedence(string role, bool deadline, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var boundary = role == "developer" ? "developer.return.1" : "judge.return";
        var h = CreateCandidateCancellationHarness(cancellation, cancel ? boundary : null, role == "developer" ? 1 : 2);
        var sentinel = deadline ? (Exception)new DurableOperationDeadlineExceededException("Candidate deadline sentinel")
            : new DurableOperationIntegrityException("Candidate integrity sentinel");
        h.CriticalRole = role; h.CriticalException = sentinel;
        var run = CreateCandidateCancellationOrchestrator(h, false).RunAsync(CandidateCancellationRequest(), h, cancellation.Token);
        AgentRunResult? result = null;
        if (deadline)
        {
            result = await run;
            Assert.Equal(AgentRunStatus.TimedOut, result.Status);
            Assert.Contains("Candidate deadline sentinel", result.FailureReason, StringComparison.Ordinal);
            Assert.Empty(result.PatchSelections);
        }
        else Assert.Same(sentinel, await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => run));
        Assert.DoesNotContain("patch.selected", h.Trace);
        Assert.DoesNotContain("patch.candidate.rejected", h.Trace);
        Assert.DoesNotContain("run.cancelled", h.Trace);
        await AssertCandidateCancellationNoDispatchAsync(h, result, !deadline);
    }

    public static IEnumerable<object[]> CandidateCancellationAsyncCases()
    {
        foreach (var session in new[] { false, true })
        foreach (var payload in new[] { "valid", "null-patch", "invalid-path", "throw" })
            yield return ["developer", session, payload];
        foreach (var payload in new[] { "valid", "null-decision", "throw", "tamper" })
            yield return ["judge", false, payload];
    }

    [Theory]
    [MemberData(nameof(CandidateCancellationAsyncCases))]
    public async Task CandidateCancellation_ActualLateCompletionDrainsWithoutAdopting(string role, bool session, string payload)
    {
        using var cancellation = new CancellationTokenSource();
        var h = CreateCandidateCancellationHarness(cancellation, null, 2);
        h.DelayedRole = role;
        if (role == "developer") h.DeveloperPayload = payload;
        else h.JudgePayload = payload;
        var run = CreateCandidateCancellationOrchestrator(h, session).RunAsync(CandidateCancellationRequest(), h, cancellation.Token);
        var incompleteBefore = false;
        var incompleteAfter = false;
        var prefixCount = 0;
        try
        {
            await h.DelayedEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // A second developer really completes while the first one is still in flight.
            if (role == "developer") await h.CandidateReported.Task.WaitAsync(TimeSpan.FromSeconds(10));
            incompleteBefore = !run.IsCompleted;
            prefixCount = h.Trace.Count;
            cancellation.Cancel();
            incompleteAfter = !run.IsCompleted;
        }
        finally { h.Release.TrySetResult(); }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(incompleteBefore);
        Assert.True(incompleteAfter); // Cancellation does not abandon a still-running collaborator.
        Assert.Equal(AgentRunStatus.Cancelled, result.Status);
        Assert.Equal(new[] { role == "developer" ? "developer.return.1" : "judge.return", "run.cancelled" }, h.Trace.Skip(prefixCount));
        Assert.Equal(2, h.DeveloperCalls);
        Assert.Equal(role == "developer" ? 0 : 1, h.JudgeCalls);
        Assert.Empty(result.PatchSelections);
        Assert.DoesNotContain(h.Entries, entry => entry.Type == ConversationEntryType.Error);
        await AssertCandidateCancellationNoDispatchAsync(h, result, true);
    }

    private AgentRunRequest CandidateCancellationRequest() => new() { Task = "Make Sample sealed", ProjectPath = _project };

    private CandidateCancellationHarness CreateCandidateCancellationHarness(CancellationTokenSource cancellation, string? boundary, int count) =>
        new(cancellation, boundary, count, new WorkspaceManager(new AgentOptions { WorkspaceRoot = Path.Combine(_root, "workspaces") }));

    private CodingAgent.Application.Orchestration.AgentOrchestrator CreateCandidateCancellationOrchestrator(CandidateCancellationHarness h, bool session) =>
        CreateOrchestrator(h, 2, developer: session ? new CandidateCancellationSession(h) : h,
            patchJudge: h, developerCandidateCount: h.CandidateCount, conversationMemory: h,
            workspaceManager: h, dotnetTool: h.Commands, projectLockProvider: h.Locks);

    private async Task AssertCandidateCancellationNoDispatchAsync(CandidateCancellationHarness h, AgentRunResult? result, bool preserve)
    {
        Assert.Equal(0, h.ReviewerCalls);
        Assert.Empty(h.Commands.Operations);
        if (result is not null) { Assert.Empty(result.Changes); Assert.Empty(result.Reviews); }
        Assert.DoesNotContain(h.Trace, stage => stage is "patch.created" or "review.started" or "review.completed"
            or "patch.applied.to.workspace" or "validation.started" or "run.completed");
        Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(_project, "Sample.cs")));
        Assert.True(h.Locks.Lease?.DisposeCalled);
        Assert.Equal(1, h.CleanupCalls);
        Assert.False(h.CleanupTokenCanBeCanceled);
        Assert.Equal(preserve, h.PreservedAtCleanup);
        if (preserve)
        {
            Assert.NotNull(h.Workspace);
            Assert.Equal("public class Sample {}", await File.ReadAllTextAsync(Path.Combine(h.Workspace.RootPath, "Sample.cs")));
        }
        foreach (var produced in h.Produced) Assert.Equal(produced.Json, JsonSerializer.Serialize(produced.Patch));
    }

    // These collaborators deliberately ignore their tokens, including after truly asynchronous
    // completion. The orchestrator owns admission, dispatch and fallback after they return.
    private sealed class CandidateCancellationHarness(CancellationTokenSource cancellation, string? boundary,
        int candidateCount, IWorkspaceManager inner) : IDeveloperAgent, IPatchJudgeAgent, IReviewerAgent,
        IConversationMemory, IWorkspaceManager, IAgentRunProgressReporter
    {
        private readonly object _sync = new();
        private bool _candidatePhase;
        private bool _judgePhase;
        private bool _reviewPhase;
        private int _historyCalls;
        public int CandidateCount { get; } = candidateCount;
        public List<string> Trace { get; } = [];
        public List<ConversationEntry> Entries { get; } = [];
        public List<(CodePatch Patch, string Json)> Produced { get; } = [];
        public string DeveloperPayload { get; set; } = "valid";
        public string JudgePayload { get; set; } = "valid";
        public bool FenceSelection { get; set; } = true;
        public string? DelayedRole { get; set; }
        public string? CriticalRole { get; set; }
        public Exception? CriticalException { get; set; }
        public TaskCompletionSource DelayedEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CandidateReported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TrackingProjectLockProvider Locks { get; } = new();
        public RecordingCommandContextDotnetTool Commands { get; } = new();
        public int DeveloperCalls { get; private set; }
        public int DirectCalls { get; private set; }
        public int SessionCalls { get; private set; }
        public int JudgeCalls { get; private set; }
        public int ReviewerCalls { get; private set; }
        public WorkspaceHandle? Workspace { get; private set; }
        public int CleanupCalls { get; private set; }
        public bool PreservedAtCleanup { get; private set; }
        public bool CleanupTokenCanBeCanceled { get; private set; }
        private void Arrive(string stage)
        {
            lock (_sync) Trace.Add(stage);
            if (stage == boundary || (FenceSelection && stage == "patch.selected")) cancellation.Cancel();
        }
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token) => DevelopAsync(context, false);
        public async Task<CodePatch> DevelopAsync(DeveloperContext context, bool session)
        {
            var first = context.CandidateId!.EndsWith("-c1", StringComparison.Ordinal);
            lock (_sync) { DeveloperCalls++; if (session) SessionCalls++; else DirectCalls++; }
            if (first && DelayedRole == "developer") { DelayedEntered.TrySetResult(); await Release.Task; }
            var payload = first ? DeveloperPayload : "valid";
            var patch = payload == "null-patch" ? null : await new FakeDeveloper().CreatePatchAsync(context, CancellationToken.None);
            if (payload == "invalid-path") patch!.Changes[0].FilePath = "Escape.cs";
            if (patch is not null) lock (_sync) Produced.Add((patch, JsonSerializer.Serialize(patch)));
            Arrive(first ? "developer.return.1" : "developer.return.2");
            if (first && CriticalRole == "developer") throw CriticalException!;
            if (payload == "throw") throw new InvalidOperationException("Ordinary developer failure");
            return patch!;
        }
        public async Task<PatchJudgeDecision> SelectBestAsync(PatchJudgeContext context, CancellationToken token)
        {
            JudgeCalls++;
            if (DelayedRole == "judge") { DelayedEntered.TrySetResult(); await Release.Task; }
            if (JudgePayload.StartsWith("tamper", StringComparison.Ordinal)) context.Candidates[0].Patch.Changes[0].NewContent = "forged";
            Arrive("judge.return");
            if (CriticalRole == "judge") throw CriticalException!;
            if (JudgePayload is "throw" or "tamper-throw") throw new InvalidOperationException("Ordinary judge failure");
            if (JudgePayload == "null-decision") return null!;
            return new PatchJudgeDecision { SelectedCandidateId = JudgePayload == "unknown-id" ? "absent" : context.Candidates[0].CandidateId, Summary = "Stable choice" };
        }
        public Task<ReviewResult> ReviewAsync(ReviewerContext context, CancellationToken token)
        {
            ReviewerCalls++; Arrive("review.call"); return Task.FromResult(new ReviewResult { Approved = true, ReviewerRole = "Reviewer", Summary = "Approved" });
        }
        public Task<ConversationEntry> AddAsync(AgentResourceOwner owner, ConversationEntry entry, CancellationToken token)
        {
            lock (_sync) Entries.Add(entry);
            if (_candidatePhase && entry.Type == ConversationEntryType.Error) Arrive("error.memory");
            return Task.FromResult(entry);
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, CancellationToken token)
        {
            if (_candidatePhase) Arrive(_reviewPhase ? "review.history" : _judgePhase ? "judge.history" : $"candidate.history.{++_historyCalls}");
            lock (_sync) return Task.FromResult<IReadOnlyList<ConversationEntry>>(Entries.ToArray());
        }
        public Task<IReadOnlyList<ConversationEntry>> GetAsync(AgentResourceOwner owner, Guid id, long after, int limit, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected cursor read");
        public async Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(Guid runId, string path, CancellationToken token)
        {
            Workspace = await inner.CreateIsolatedWorkspaceAsync(runId, path, token); return Workspace;
        }
        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken token)
        {
            CleanupCalls++; PreservedAtCleanup = workspace.Preserve; CleanupTokenCanBeCanceled = token.CanBeCanceled;
            return inner.DeleteWorkspaceAsync(workspace, token);
        }
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken token)
        {
            if (progress.EventType == "patch.candidates.started") _candidatePhase = true;
            if (progress.EventType == "patch.judge.started") _judgePhase = true;
            if (progress.EventType == "review.started") _reviewPhase = true;
            if (_candidatePhase) Arrive(progress.EventType);
            if (progress.EventType == "patch.candidate.created") CandidateReported.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CandidateCancellationSession(CandidateCancellationHarness inner) : IDeveloperAgent, IDeveloperSessionRunner
    {
        public Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken token) => throw new InvalidOperationException("Session route required");
        public Task<CodePatch> RunSessionAsync(DeveloperContext context, Guid runId, IAgentRunProgressReporter reporter, CancellationToken token) => inner.DevelopAsync(context, true);
    }
}
