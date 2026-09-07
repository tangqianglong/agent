namespace CodingAgent.Domain.Models;

/// <summary>一个任务及其有序事件的完整持久化快照。</summary>
public sealed record AgentJobSnapshot(AgentRunJob Job, List<AgentJobEvent> Events)
{
    public AgentJobIdempotency? Idempotency { get; init; }

    /// <summary>Durable approve/reject request identity; raw caller keys are never persisted.</summary>
    public AgentJobDecisionIdempotency? DecisionIdempotency { get; init; }

    /// <summary>Server-authoritative tenant/principal owner; never accepted from a request payload.</summary>
    public AgentResourceOwner Owner { get; init; } = AgentResourceOwner.LocalDevelopment;
}

/// <summary>Only SHA-256 digests are persisted; the caller-provided idempotency key is never stored.</summary>
public sealed record AgentJobIdempotency(string KeyHash, string RequestHash);

/// <summary>Only principal-scoped key and canonical decision-request SHA-256 digests are persisted.</summary>
public sealed record AgentJobDecisionIdempotency(string KeyHash, string RequestHash);
