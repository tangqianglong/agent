namespace CodingAgent.Domain.Models;

/// <summary>后台自动开发任务的生命周期状态。</summary>
public enum AgentJobStatus
{
    Queued,
    Running,
    AwaitingApproval,
    Succeeded,
    Failed,
    Cancelled,
    ApprovalIntegrating,
    Rejecting
}

/// <summary>任务进入 AwaitingApproval 时等待的审批类别。</summary>
public enum AgentJobWaitKind
{
    SourceIntegration = 1,
    CommandExecution = 2
}

/// <summary>区分源码集成审批与命令执行审批，避免错误路由到不相干的副作用流程。</summary>
public sealed class AgentJobWaitState
{
    public AgentJobWaitKind Kind { get; set; }
}

/// <summary>用于 API、持久化和可视化的后台任务快照。</summary>
public sealed class AgentRunJob
{
    public Guid JobId { get; set; } = Guid.NewGuid();
    public Guid? ParentJobId { get; set; }
    public AgentRunRequest Request { get; set; } = new();
    public AgentJobStatus Status { get; set; } = AgentJobStatus.Queued;
    public AgentRunStatus RunStatus { get; set; } = AgentRunStatus.Pending;
    public AgentJobWaitState? WaitState { get; set; }
    public string CurrentMessage { get; set; } = "任务已进入队列。";
    public AgentRunResult? Result { get; set; }
    public string? FailureReason { get; set; }
    public string? FailureCode { get; set; }
    public int? RetryAfterSeconds { get; set; }
    public bool CancellationRequested { get; set; }
    /// <summary>Number of transient Developer receipt signing failures observed for this run attempt.</summary>
    public int DeveloperReceiptSigningRecoveryCount { get; set; }
    /// <summary>Number of recoverable source-lease losses observed for this run attempt.</summary>
    public int SourceLeaseRecoveryCount { get; set; }
    /// <summary>Authoritative durable queue eligibility time for a released recoverable execution.</summary>
    public DateTimeOffset? NextAttemptAt { get; set; }
    public int Attempt { get; set; } = 1;
    public long LastEventSequence { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    public bool IsTerminal => Status is AgentJobStatus.Succeeded or AgentJobStatus.Failed or AgentJobStatus.Cancelled;
}

/// <summary>Orchestrator 发出的细粒度实时进度；不携带源代码正文，避免事件日志泄漏代码或敏感信息。</summary>
public sealed class AgentRunProgress
{
    public Guid? RunId { get; set; }
    public AgentRunStatus Status { get; set; }
    public string EventType { get; set; } = "log";
    public string Message { get; set; } = string.Empty;
    public string? WorkItemId { get; set; }
    public string? Role { get; set; }
    public string? FailureCode { get; set; }
    public int? RetryAfterSeconds { get; set; }
    public int? Attempt { get; set; }
    public bool? Approved { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>SSE 与审计持久化使用的有序事件信封。</summary>
public sealed class AgentJobEvent
{
    public long Sequence { get; set; }
    public Guid JobId { get; set; }
    public AgentRunProgress Progress { get; set; } = new();
}






