namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Stable, non-secret reason codes for writer-artifact compatibility decisions. The codes are
/// suitable for logs, admission reports, and future persisted evidence; writer digests are never
/// embedded in a decision.
/// </summary>
public enum CompatibilityDecisionCode
{
    ExactIdentity,
    ReviewedGrant,
    InvalidSourceIdentity,
    InvalidTargetIdentity,
    InvalidPhase,
    EvaluationTimeNotUtc,
    ReviewedPolicyRequired,
    PolicyTargetMismatch,
    PolicyNotYetValid,
    PolicyExpired,
    GrantNotFound
}

/// <summary>
/// Complete input required to evaluate one immutable writer-artifact transition.
/// </summary>
public sealed record CompatibilityEvaluationContext(
    AgentWriterArtifactIdentity? Source,
    AgentWriterArtifactIdentity? Target,
    AgentWriterArtifactPhase Phase,
    DateTimeOffset EvaluatedAtUtc);

/// <summary>
/// Structured compatibility result. Compatibility is derived from the stable code so callers
/// cannot construct contradictory boolean/reason pairs. The optional policy ID is not a digest and
/// identifies only the reviewed policy that participated in the decision.
/// </summary>
public sealed record CompatibilityDecision
{
    internal CompatibilityDecision(CompatibilityDecisionCode code, Guid? policyId)
    {
        Code = code;
        PolicyId = policyId;
    }

    public CompatibilityDecisionCode Code { get; }
    public Guid? PolicyId { get; }
    public bool IsCompatible =>
        Code is CompatibilityDecisionCode.ExactIdentity or CompatibilityDecisionCode.ReviewedGrant;
}
