using System.ComponentModel.DataAnnotations;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.Contracts;

public sealed class RunAgentRequest : IValidatableObject
{
    /// <summary>可选共享会话 ID；多个任务使用同一 ID 时可互相读取 Agent 消息。</summary>
    public Guid? ConversationId { get; set; }

    [Required, MinLength(3), MaxLength(10_000)]
    public string Task { get; set; } = string.Empty;

    [Required]
    public string ProjectPath { get; set; } = string.Empty;

    /// <summary>
    /// Opaque stable source identity supplied by the control plane. Production Workers require it.
    /// Include tenant and storage/repository identity; do not use a Worker-local mount path.
    /// </summary>
    [MaxLength(SourceMutationIdentity.MaxLength)]
    [ValidSourceMutationIdentity]
    public string? SourceIdentity { get; set; }

    public bool CommitChanges { get; set; }

    [Range(1, 16)]
    public int? MaxParallelism { get; set; }

    [Range(1, 16)]
    public int? DeveloperCandidateCount { get; set; }

    public bool RequireHumanApproval { get; set; }

    public ApprovalIntegrationMode ApprovalMode { get; set; } = ApprovalIntegrationMode.CommitOnly;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var options = validationContext.GetService(typeof(SourceMutationLockOptions))
            as SourceMutationLockOptions;
        if (options?.IdentityMode == SourceMutationLockIdentityMode.Explicit &&
            string.IsNullOrWhiteSpace(SourceIdentity))
        {
            yield return new ValidationResult(
                "sourceIdentity is required when SourceMutationLock:IdentityMode=Explicit.",
                [nameof(SourceIdentity)]);
        }
    }

    public AgentRunRequest ToDomain() => new()
    {
        ConversationId = ConversationId,
        Task = Task,
        ProjectPath = ProjectPath,
        SourceIdentity = SourceIdentity,
        CommitChanges = CommitChanges,
        MaxParallelism = MaxParallelism,
        DeveloperCandidateCount = DeveloperCandidateCount,
        RequireHumanApproval = RequireHumanApproval,
        ApprovalMode = ApprovalMode
    };
}



