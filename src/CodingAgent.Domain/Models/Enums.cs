namespace CodingAgent.Domain.Models;

/// <summary>Agent 运行的最终状态。</summary>
public enum AgentRunStatus { Pending, Planning, Developing, Reviewing, Validating, Integrating, AwaitingApproval, Succeeded, Failed, TimedOut, Cancelled, MaxIterationsExceeded }
/// <summary>单个任务的生命周期状态。</summary>
public enum WorkItemStatus { Pending, Ready, InProgress, WaitingForReview, ChangesRequested, Approved, Completed, Failed, Blocked, Cancelled }
/// <summary>补丁支持的文件操作。</summary>
public enum PatchOperation { Create, Update, Delete }
/// <summary>审查问题严重级别。</summary>
public enum ReviewSeverity { Info, Low, Medium, High, Critical }
/// <summary>审查问题分类。</summary>
public enum ReviewCategory { Correctness, Security, Performance, Architecture, Maintainability, Testing, Style }
/// <summary>外部命令执行状态。</summary>
public enum CommandExecutionStatus { Succeeded, Failed, TimedOut, Cancelled, Rejected, Skipped }
/// <summary>对话记忆中的事件类型。</summary>
public enum ConversationEntryType { UserRequirement, Plan, Development, Review, Validation, Integration, AgentMessage, Error, System }

