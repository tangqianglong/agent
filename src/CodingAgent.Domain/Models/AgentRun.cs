using System.Text.Json.Serialization;

namespace CodingAgent.Domain.Models;

public sealed class AgentRunRequest
{
    /// <summary>共享会话标识。多个任务使用同一标识时，可共享 Agent 消息与历史上下文。</summary>
    public Guid? ConversationId { get; set; }

    /// <summary>
    /// Server-authoritative owner propagated by the authenticated job host. This value is never
    /// accepted from or serialized back to API callers.
    /// </summary>
    [JsonIgnore]
    public AgentResourceOwner ResourceOwner { get; set; } = AgentResourceOwner.LocalDevelopment;
    public string Task { get; set; } = string.Empty;
    public string ProjectPath { get; set; } = string.Empty;
    /// <summary>
    /// Stable, tenant-scoped identity for the shared source/repository storage object. This must be
    /// identical on every Worker even when the repository is mounted at different local paths.
    /// </summary>
    public string? SourceIdentity { get; set; }
    public bool CommitChanges { get; set; }
    public int? MaxParallelism { get; set; }
    public int? DeveloperCandidateCount { get; set; }
    public bool RequireHumanApproval { get; set; }
    public ApprovalIntegrationMode ApprovalMode { get; set; } = ApprovalIntegrationMode.CommitOnly;
}

public sealed class AgentRunResult
{
    public Guid RunId { get; set; } = Guid.NewGuid();
    public Guid ConversationId { get; set; }

    [JsonIgnore]
    public AgentResourceOwner ResourceOwner { get; set; } = AgentResourceOwner.LocalDevelopment;
    public string CorrelationId { get; set; } = Guid.NewGuid().ToString("N");
    public AgentRunStatus Status { get; set; } = AgentRunStatus.Pending;
    public TaskPlan? Plan { get; set; }
    public List<CodePatch> Changes { get; set; } = [];
    public List<ReviewResult> Reviews { get; set; } = [];
    public List<PatchSelectionResult> PatchSelections { get; set; } = [];
    public ValidationSummary Validation { get; set; } = new();
    public int ReviewIterations { get; set; }
    public int BuildFixIterations { get; set; }
    public int LlmCalls { get; set; }
    public string? CommitSha { get; set; }
    /// <summary>
    /// True only after the fenced source-integration journal has verified a Completed or Committed
    /// terminal. Job finalization may ignore caller/host cancellation once this immutable fact exists.
    /// </summary>
    public bool DurableSourceIntegrationTerminal { get; set; }
    public ApprovalCheckpoint? Approval { get; set; }
    public string? FailureReason { get; set; }
    public string? FailureCode { get; set; }
    public int? RetryAfterSeconds { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class ValidationSummary
{
    public CommandResult? Restore { get; set; }
    public CommandResult? Build { get; set; }
    public CommandResult? Test { get; set; }
    public Dictionary<string, CommandResult> QualityGates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsSuccessful =>
        Restore?.IsSuccess == true &&
        Build?.IsSuccess == true &&
        Test?.IsSuccess == true &&
        QualityGates?.Values.All(result => result?.IsSuccess == true) == true;
}

public sealed class CommandResult
{
    public CommandExecutionStatus Status { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public int? ExitCode { get; set; }
    public string StandardOutput { get; set; } = string.Empty;
    public string StandardError { get; set; } = string.Empty;
    public TimeSpan Duration { get; set; }
    public int? TotalTests { get; set; }
    public int? PassedTests { get; set; }
    public int? FailedTests { get; set; }
    public int? SkippedTests { get; set; }
    public bool IsSuccess => Status == CommandExecutionStatus.Succeeded;
}

public sealed class ConversationEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ConversationId { get; set; }
    public Guid RunId { get; set; }
    public long Sequence { get; set; }
    public ConversationEntryType Type { get; set; }
    public string Role { get; set; } = string.Empty;
    public string? RecipientRole { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}

