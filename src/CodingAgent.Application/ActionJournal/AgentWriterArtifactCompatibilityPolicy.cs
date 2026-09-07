using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.Application.ActionJournal;

public enum AgentWriterArtifactPhase
{
    RunAttempt,
    Prepare,
    Dispatch,
    Observation
}

public enum AgentWriterArtifactCompatibilityPolicyFailureCode
{
    PolicyTooLarge,
    InvalidPinnedDigest,
    DigestMismatch,
    InvalidJson,
    DuplicateJsonProperty,
    InvalidPolicy
}

public sealed class AgentWriterArtifactCompatibilityPolicyException(
    AgentWriterArtifactCompatibilityPolicyFailureCode failureCode)
    : Exception($"Writer artifact compatibility policy validation failed: {failureCode}.")
{
    public AgentWriterArtifactCompatibilityPolicyFailureCode FailureCode { get; } = failureCode;
}

/// <summary>
/// Immutable, content-addressed allowlist for reviewed physical writer-artifact handoffs.
/// Exact artifact identity remains compatible without a policy. Every cross-artifact grant is
/// directional, phase-scoped, target-bound, and time-bounded.
/// </summary>
public sealed class AgentWriterArtifactCompatibilityPolicy
{
    public const string CurrentSchemaVersion =
        "coding-agent-writer-artifact-compatibility-policy/v1";
    public const int MaximumPolicyBytes = 1024 * 1024;
    public const int MaximumGrants = 256;
    public const int MaximumLimitations = 64;
    public static readonly TimeSpan MaximumPolicyLifetime = TimeSpan.FromDays(31);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly HashSet<GrantKey> _grants;
    private readonly AgentWriterArtifactIdentity? _reviewedTarget;
    private readonly DateTimeOffset? _validFromUtc;
    private readonly DateTimeOffset? _validUntilUtc;

    private AgentWriterArtifactCompatibilityPolicy(
        Guid? policyId,
        long? policySequence,
        AgentWriterArtifactIdentity? reviewedTarget,
        DateTimeOffset? validFromUtc,
        DateTimeOffset? validUntilUtc,
        HashSet<GrantKey> grants)
    {
        PolicyId = policyId;
        PolicySequence = policySequence;
        _reviewedTarget = reviewedTarget;
        _validFromUtc = validFromUtc;
        _validUntilUtc = validUntilUtc;
        _grants = grants;
    }

    public static AgentWriterArtifactCompatibilityPolicy ExactMatchOnly { get; } =
        new(null, null, null, null, null, []);

    public Guid? PolicyId { get; }
    public long? PolicySequence { get; }
    public bool UsesReviewedAllowlist => PolicyId is not null;

    public CompatibilityDecision Evaluate(CompatibilityEvaluationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!AgentWriterArtifactIdentityProtocol.IsValid(context.Source))
            return Decision(CompatibilityDecisionCode.InvalidSourceIdentity);
        if (!AgentWriterArtifactIdentityProtocol.IsValid(context.Target))
            return Decision(CompatibilityDecisionCode.InvalidTargetIdentity);
        if (!Enum.IsDefined(context.Phase))
            return Decision(CompatibilityDecisionCode.InvalidPhase);
        if (context.EvaluatedAtUtc.Offset != TimeSpan.Zero)
            return Decision(CompatibilityDecisionCode.EvaluationTimeNotUtc);

        var source = context.Source!;
        var target = context.Target!;
        if (source == target)
            return Decision(CompatibilityDecisionCode.ExactIdentity, includePolicyId: false);
        if (PolicyId is null ||
            _reviewedTarget is null ||
            _validFromUtc is not DateTimeOffset validFromUtc ||
            _validUntilUtc is not DateTimeOffset validUntilUtc)
        {
            return Decision(CompatibilityDecisionCode.ReviewedPolicyRequired);
        }
        if (target != _reviewedTarget)
            return Decision(CompatibilityDecisionCode.PolicyTargetMismatch);
        if (context.EvaluatedAtUtc < validFromUtc)
            return Decision(CompatibilityDecisionCode.PolicyNotYetValid);
        if (context.EvaluatedAtUtc > validUntilUtc)
            return Decision(CompatibilityDecisionCode.PolicyExpired);
        if (!_grants.Contains(new GrantKey(source, target, context.Phase)))
            return Decision(CompatibilityDecisionCode.GrantNotFound);

        return Decision(CompatibilityDecisionCode.ReviewedGrant);
    }

    internal static void VerifyContentAddress(
        ReadOnlySpan<byte> policyBytes,
        string expectedPolicySha256)
    {
        if (policyBytes.Length is <= 0 or > MaximumPolicyBytes)
            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.PolicyTooLarge);
        if (!AgentWriterArtifactIdentityProtocol.IsCanonicalSha256(expectedPolicySha256))
            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPinnedDigest);

        var expectedDigest = Convert.FromHexString(expectedPolicySha256);
        var actualDigest = SHA256.HashData(policyBytes);
        if (!CryptographicOperations.FixedTimeEquals(expectedDigest, actualDigest))
            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.DigestMismatch);
    }

    internal static AgentWriterArtifactCompatibilityPolicy LoadVerified(
        ReadOnlySpan<byte> policyBytes,
        AgentWriterArtifactIdentity currentTarget,
        DateTimeOffset nowUtc)
    {
        if (policyBytes.Length is <= 0 or > MaximumPolicyBytes)
            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.PolicyTooLarge);
        if (!AgentWriterArtifactIdentityProtocol.IsValid(currentTarget) || nowUtc.Offset != TimeSpan.Zero)
            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPolicy);

        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(
                policyBytes.ToArray(),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 16
                });
        }
        catch (JsonException)
        {
            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidJson);
        }

        using (json)
        {
            EnsureNoDuplicateProperties(json.RootElement);
        }

        PolicyDocument document;
        try
        {
            document = JsonSerializer.Deserialize<PolicyDocument>(policyBytes, SerializerOptions)
                ?? throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPolicy);
        }
        catch (AgentWriterArtifactCompatibilityPolicyException)
        {
            throw;
        }
        catch (JsonException)
        {
            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidJson);
        }

        return Compile(document, currentTarget, nowUtc);
    }

    private static AgentWriterArtifactCompatibilityPolicy Compile(
        PolicyDocument document,
        AgentWriterArtifactIdentity currentTarget,
        DateTimeOffset nowUtc)
    {
        if (!string.Equals(document.SchemaVersion, CurrentSchemaVersion, StringComparison.Ordinal) ||
            document.PolicyId == Guid.Empty ||
            document.PolicySequence <= 0 ||
            document.ValidFromUtc.Offset != TimeSpan.Zero ||
            document.ValidUntilUtc.Offset != TimeSpan.Zero ||
            document.ValidFromUtc >= document.ValidUntilUtc ||
            document.ValidUntilUtc - document.ValidFromUtc > MaximumPolicyLifetime ||
            nowUtc < document.ValidFromUtc ||
            nowUtc > document.ValidUntilUtc ||
            document.Grants is not { Count: > 0 and <= MaximumGrants } ||
            document.Limitations is null ||
            document.Limitations.Count > MaximumLimitations ||
            document.Limitations.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 512))
        {
            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPolicy);
        }

        var grants = new HashSet<GrantKey>();
        foreach (var grant in document.Grants)
        {
            if (grant is null || grant.Source is null || grant.Target is null ||
                grant.Phases is not { Count: > 0 and <= 4 })
            {
                throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPolicy);
            }

            var source = new AgentWriterArtifactIdentity(grant.Source.SchemaVersion, grant.Source.Sha256);
            var target = new AgentWriterArtifactIdentity(grant.Target.SchemaVersion, grant.Target.Sha256);
            if (!AgentWriterArtifactIdentityProtocol.IsValid(source) ||
                !AgentWriterArtifactIdentityProtocol.IsValid(target) ||
                source == target ||
                target != currentTarget)
            {
                throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPolicy);
            }

            var phases = new HashSet<AgentWriterArtifactPhase>();
            foreach (var value in grant.Phases)
            {
                if (!TryParsePhase(value, out var phase) || !phases.Add(phase))
                    throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPolicy);
                if (!grants.Add(new GrantKey(source, target, phase)))
                    throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.InvalidPolicy);
            }
        }

        return new AgentWriterArtifactCompatibilityPolicy(
            document.PolicyId,
            document.PolicySequence,
            currentTarget,
            document.ValidFromUtc,
            document.ValidUntilUtc,
            grants);
    }


    private CompatibilityDecision Decision(
        CompatibilityDecisionCode code,
        bool includePolicyId = true) =>
        new(code, includePolicyId ? PolicyId : null);

    private static bool TryParsePhase(string? value, out AgentWriterArtifactPhase phase)
    {
        phase = value switch
        {
            "run-attempt" => AgentWriterArtifactPhase.RunAttempt,
            "prepare" => AgentWriterArtifactPhase.Prepare,
            "dispatch" => AgentWriterArtifactPhase.Dispatch,
            "observation" => AgentWriterArtifactPhase.Observation,
            _ => default
        };
        return value is "run-attempt" or "prepare" or "dispatch" or "observation";
    }

    private static void EnsureNoDuplicateProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                {
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in element.EnumerateObject())
                    {
                        if (!names.Add(property.Name))
                            throw Failure(AgentWriterArtifactCompatibilityPolicyFailureCode.DuplicateJsonProperty);
                        EnsureNoDuplicateProperties(property.Value);
                    }
                    break;
                }
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) EnsureNoDuplicateProperties(item);
                break;
        }
    }

    private static AgentWriterArtifactCompatibilityPolicyException Failure(
        AgentWriterArtifactCompatibilityPolicyFailureCode code) => new(code);

    private sealed record GrantKey(
        AgentWriterArtifactIdentity Source,
        AgentWriterArtifactIdentity Target,
        AgentWriterArtifactPhase Phase);

    private sealed class PolicyDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public Guid PolicyId { get; init; }
        public long PolicySequence { get; init; }
        public DateTimeOffset ValidFromUtc { get; init; }
        public DateTimeOffset ValidUntilUtc { get; init; }
        public IReadOnlyList<GrantDocument>? Grants { get; init; }
        public IReadOnlyList<string>? Limitations { get; init; }
    }

    private sealed class GrantDocument
    {
        public IdentityDocument? Source { get; init; }
        public IdentityDocument? Target { get; init; }
        public IReadOnlyList<string>? Phases { get; init; }
    }

    private sealed class IdentityDocument
    {
        public short SchemaVersion { get; init; }
        public string Sha256 { get; init; } = string.Empty;
    }
}
