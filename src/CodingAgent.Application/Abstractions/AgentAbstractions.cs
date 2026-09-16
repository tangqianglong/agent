using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Abstractions;

public sealed record PlannerContext(string Requirement, ProjectIndex ProjectIndex, IReadOnlyList<ConversationEntry> History, Guid? ConversationId = null);
public sealed record DeveloperContext(
    TaskStep WorkItem,
    TaskPlan Plan,
    ProjectIndex ProjectIndex,
    ReviewResult? PreviousReview,
    string? ValidationFeedback,
    string? CandidateId = null,
    string? CandidateStrategy = null,
    Guid? ConversationId = null,
    IReadOnlyList<ConversationEntry>? SharedHistory = null,
    DeveloperCommandWorkspaceContext? CommandWorkspace = null,
    AgentResourceOwner? Owner = null);

/// <summary>
/// Stable logical incarnation of one reconstructed Developer candidate workspace. Physical session
/// paths are intentionally excluded because a takeover may rebuild the same candidate on another
/// worker or mount point.
/// </summary>
public sealed record DeveloperCommandWorkspaceContext
{
    public DeveloperCommandWorkspaceContext(
        string workingDirectoryIdentity,
        Guid workspaceId,
        Guid workspaceGeneration,
        Guid? parentWorkspaceId = null,
        Guid? parentWorkspaceGeneration = null,
        string? nodeKeyHash = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectoryIdentity);
        if (workingDirectoryIdentity.Contains('\n') || workingDirectoryIdentity.Contains('\r') ||
            workingDirectoryIdentity.Contains('\0'))
            throw new ArgumentException(
                "Developer command working-directory identity cannot contain control separators.",
                nameof(workingDirectoryIdentity));
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Developer command WorkspaceId cannot be empty.", nameof(workspaceId));
        if (workspaceGeneration == Guid.Empty)
            throw new ArgumentException(
                "Developer command WorkspaceGeneration cannot be empty.",
                nameof(workspaceGeneration));
        if (parentWorkspaceId.HasValue != parentWorkspaceGeneration.HasValue ||
            parentWorkspaceId.HasValue != (nodeKeyHash is not null))
            throw new ArgumentException(
                "Parent workspace identity and Developer node-key hash must either all be present or all be absent.");
        if (parentWorkspaceId is Guid parentId && parentId == Guid.Empty)
            throw new ArgumentException("Parent WorkspaceId cannot be empty.", nameof(parentWorkspaceId));
        if (parentWorkspaceGeneration is Guid parentGeneration && parentGeneration == Guid.Empty)
            throw new ArgumentException(
                "Parent WorkspaceGeneration cannot be empty.",
                nameof(parentWorkspaceGeneration));
        if (nodeKeyHash is not null &&
            (nodeKeyHash.Length != 64 || nodeKeyHash.Any(character => !char.IsAsciiHexDigit(character)) ||
             !string.Equals(nodeKeyHash, nodeKeyHash.ToLowerInvariant(), StringComparison.Ordinal)))
            throw new ArgumentException(
                "Developer node-key hash must be a lowercase SHA-256 value.",
                nameof(nodeKeyHash));

        WorkingDirectoryIdentity = workingDirectoryIdentity;
        WorkspaceId = workspaceId;
        WorkspaceGeneration = workspaceGeneration;
        ParentWorkspaceId = parentWorkspaceId;
        ParentWorkspaceGeneration = parentWorkspaceGeneration;
        NodeKeyHash = nodeKeyHash;
    }

    public string WorkingDirectoryIdentity { get; }
    public Guid WorkspaceId { get; }
    public Guid WorkspaceGeneration { get; }
    public Guid? ParentWorkspaceId { get; }
    public Guid? ParentWorkspaceGeneration { get; }
    public string? NodeKeyHash { get; }
    public bool HasParentWorkspaceIncarnation => ParentWorkspaceId.HasValue;
}
public sealed record ReviewerContext(string Requirement, TaskPlan Plan, TaskStep WorkItem, CodePatch Patch, ProjectIndex ProjectIndex, IReadOnlyList<ConversationEntry>? SharedHistory = null);
public sealed record PatchJudgeContext(
    string Requirement,
    TaskPlan Plan,
    TaskStep WorkItem,
    ProjectIndex ProjectIndex,
    IReadOnlyList<PatchCandidate> Candidates,
    ReviewResult? PreviousReview,
    string? ValidationFeedback,
    IReadOnlyList<ConversationEntry>? SharedHistory = null);

public sealed record AgentExecutionBudgetSnapshot(Guid RunId, int MaxLlmCalls, int ConsumedLlmCalls);

/// <summary>
/// Durable identity selected by the job host before orchestration starts. The orchestrator must use
/// RunId for every run-scoped artifact and result instead of generating a replacement identity.
/// </summary>
public sealed record AgentRunExecutionContext
{
    public AgentRunExecutionContext(Guid runId, Guid runAttemptId, int attemptNo)
    {
        if (runId == Guid.Empty) throw new ArgumentException("Run ID cannot be empty.", nameof(runId));
        if (runAttemptId == Guid.Empty) throw new ArgumentException("Run attempt ID cannot be empty.", nameof(runAttemptId));
        if (attemptNo <= 0) throw new ArgumentOutOfRangeException(nameof(attemptNo), "Attempt number must be positive.");
        RunId = runId;
        RunAttemptId = runAttemptId;
        AttemptNo = attemptNo;
    }

    public Guid RunId { get; }
    public Guid RunAttemptId { get; }
    public int AttemptNo { get; }

    /// <summary>
    /// Stable tenant/principal owner selected from the authenticated API credential. Durable job
    /// execution and conversation persistence must use this value for every resource access.
    /// </summary>
    public AgentResourceOwner Owner { get; init; } = AgentResourceOwner.LocalDevelopment;

    /// <summary>
    /// Server-authoritative absolute deadline frozen when the durable run attempt is first prepared.
    /// A takeover must reuse this value and must never recompute it from the current worker options.
    /// </summary>
    public DateTimeOffset? DeadlineAtUtc { get; init; }

    /// <summary>
    /// Remaining duration calculated from the SQL authority's DeadlineAt/ServerNow snapshot when the
    /// durable attempt is attached. The orchestrator converts this value to a process-local monotonic
    /// timer instead of granting the current worker a fresh configured duration.
    /// </summary>
    public TimeSpan? RemainingRunDuration { get; init; }

    /// <summary>
    /// Original configured duration frozen for diagnostics only. Authorization is controlled by the
    /// absolute deadline and SQL predicates, not by recalculating a new relative timeout from this value.
    /// </summary>
    public int? MaxRunDurationSeconds { get; init; }

    /// <summary>
    /// When true, caller cancellation is intentionally withheld from replayable orchestration work
    /// and is delivered only when the durable source-integration state machine is reached. This lets
    /// takeover replay reconstruct the exact patch set before cancellation is safely settled against
    /// the persisted source journal.
    /// </summary>
    public bool DeferCancellationUntilSourceIntegration { get; init; }

    /// <summary>
    /// When true, the durable job host owns workspace cleanup and must persist a frozen run-attempt
    /// finalization target before starting physical cleanup. This closes the crash window between
    /// workspace deletion and the RunAttempt terminal transition.
    /// </summary>
    public bool DeferWorkspaceCleanupToHost { get; init; }

    /// <summary>
    /// Cancellation signal paired with <see cref="DeferCancellationUntilSourceIntegration"/>.
    /// The orchestrator must not observe it before source integration.
    /// </summary>
    public CancellationToken SourceIntegrationCancellationToken { get; init; }
}

public sealed class AgentBudgetExceededException(Guid runId, int maxLlmCalls)
    : Exception($"Agent 运行 {runId} 已达到 LLM 调用硬上限 {maxLlmCalls}。")
{
    public Guid RunId { get; } = runId;
    public int MaxLlmCalls { get; } = maxLlmCalls;
}

public interface IAgentExecutionBudget
{
    IDisposable BeginRun(Guid runId, int maxLlmCalls);
    void ConsumeLlmCall();
    AgentExecutionBudgetSnapshot? GetCurrent();
}

public interface IPlannerAgent { Task<TaskPlan> CreatePlanAsync(PlannerContext context, CancellationToken cancellationToken); }
public interface IDeveloperAgent { Task<CodePatch> CreatePatchAsync(DeveloperContext context, CancellationToken cancellationToken); }

/// <summary>可选的生产级多轮开发会话；旧 IDeveloperAgent 实现继续兼容单次 CodePatch。</summary>
public interface IDeveloperSessionRunner
{
    Task<CodePatch> RunSessionAsync(
        DeveloperContext context,
        Guid runId,
        IAgentRunProgressReporter progressReporter,
        CancellationToken cancellationToken);
}

public interface IDeveloperToolExecutor
{
    Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken cancellationToken);
    Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken cancellationToken);

    Task<DeveloperObservation> ExecuteAsync(
        DeveloperToolSession session,
        DeveloperAction action,
        DurableOperationContext? commandOperation,
        CancellationToken cancellationToken) =>
        ExecuteAsync(session, action, cancellationToken);

    Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(
        DeveloperToolSession session,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<DeveloperSessionStepSnapshot>>([]);

    Task<DeveloperSessionStepSnapshot> PrepareStepAsync(
        DeveloperToolSession session,
        DeveloperSessionStepDefinition definition,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Durable Developer session step journaling is unavailable.");

    Task<DeveloperSessionStepSnapshot> CompleteStepAsync(
        DeveloperToolSession session,
        DeveloperSessionStepCompletion completion,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Durable Developer session step journaling is unavailable.");

    Task MarkAbortedAsync(
        DeveloperToolSession session,
        string reasonCode,
        CancellationToken cancellationToken) => Task.CompletedTask;

    Task CloseAsync(DeveloperToolSession session, CancellationToken cancellationToken);
}

public sealed class DeveloperToolSession
{
    private DeveloperContext context = null!;
    private DeveloperToolExecutionAuthority executionAuthority = null!;

    public DeveloperToolSession() { }

    internal DeveloperToolSession(DeveloperContext context, DeveloperToolExecutionAuthority executionAuthority)
    {
        this.context = context;
        this.executionAuthority = executionAuthority;
    }

    internal DeveloperToolExecutionAuthority ExecutionAuthority => executionAuthority;

    public Guid Id { get; init; } = Guid.NewGuid();
    public string SourcePath { get; init; } = string.Empty;
    public string WorkingPath { get; init; } = string.Empty;
    // Retain the compatible public view, but never use its mutable graph as tool authority.
    public DeveloperContext Context
    {
        get => context;
        init
        {
            executionAuthority = DeveloperToolExecutionAuthority.Capture(value);
            context = value;
        }
    }
    public bool DurableCheckpointManaged { get; init; }
    public bool DurableStepJournalManaged { get; init; }
    public DurableToolSessionContract? ToolSessionContract { get; init; } =
        DeveloperToolSessionContractProtocol.Current;
    public Guid? DurableSessionId { get; init; }
    public Guid? DurableSessionGeneration { get; init; }
    public string? DurableIdentitySha256 { get; init; }
    public bool OwnsPhysicalWorkspace { get; init; } = true;
    private CodePatch? recoveredPatch;
    private DeveloperToolRecoveredPatchState? recoveredPatchState;
    // Preserve the public view without returning it as the accepted completed artifact.
    public CodePatch? RecoveredPatch
    {
        get => recoveredPatch;
        init
        {
            recoveredPatchState = value is null ? null : new DeveloperToolRecoveredPatchState(value);
            recoveredPatch = value;
        }
    }
    internal bool HasRecoveredPatch => recoveredPatchState is not null;
    internal CodePatch? CaptureRecoveredPatchForReturn() =>
        recoveredPatchState?.CaptureForReturn(recoveredPatch, executionAuthority);
    internal void EnsureRecoveredPatchUnchanged() =>
        recoveredPatchState?.EnsureUnchanged(recoveredPatch, executionAuthority);
    internal DeveloperToolChangeState ChangeState { get; } = new();
    // A stable, detached view; only the real executor may author accepted change history.
    public Dictionary<string, FilePatch> Changes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ReadFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string LastDiff { get; set; } = string.Empty;
    private string? expectedWorkspaceSnapshotSha256;
    internal DeveloperToolWorkspaceSnapshotState WorkspaceSnapshotState { get; } = new();
    public string? ExpectedWorkspaceSnapshotSha256
    {
        get => expectedWorkspaceSnapshotSha256;
        set
        {
            WorkspaceSnapshotState.SeedInitial(value);
            expectedWorkspaceSnapshotSha256 = value;
        }
    }
    internal string? VerificationWorkspaceSnapshotSha256 =>
        WorkspaceSnapshotState.CaptureForVerification(expectedWorkspaceSnapshotSha256);

    internal void AdvanceWorkspaceSnapshot(string snapshot)
    {
        WorkspaceSnapshotState.Advance(expectedWorkspaceSnapshotSha256, snapshot);
        expectedWorkspaceSnapshotSha256 = snapshot;
    }
}

public interface IPatchJudgeAgent { Task<PatchJudgeDecision> SelectBestAsync(PatchJudgeContext context, CancellationToken cancellationToken); }
public interface IReviewerAgent { Task<ReviewResult> ReviewAsync(ReviewerContext context, CancellationToken cancellationToken); }

public interface IAgentOrchestrator
{
    Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken);
    Task<AgentRunResult> RunAsync(AgentRunRequest request, IAgentRunProgressReporter progressReporter, CancellationToken cancellationToken);

    Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        AgentRunExecutionContext executionContext,
        IAgentRunProgressReporter progressReporter,
        CancellationToken cancellationToken);
}


