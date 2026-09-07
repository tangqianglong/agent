using CodingAgent.Api.Security;

namespace CodingAgent.Api.Configuration;

public enum CommandApprovalOperatorRole : byte
{
    Reader = 1,
    Denier = 2,
    Approver = 3
}

public enum CommandApprovalOperatorCredentialRevocationMode : byte
{
    ConfigurationOnly = 1,
    SqlServer = 2
}

public sealed class AgentCommandApprovalOperatorCredentialOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string CredentialIdSha256 { get; set; } = string.Empty;
    public string ActorSha256 { get; set; } = string.Empty;
    public CommandApprovalOperatorRole Role { get; set; }
    public string ProjectScopeSha256 { get; set; } = string.Empty;
    public DateTimeOffset NotBeforeUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
}

/// <summary>Fail-closed scoped credentials, rate limits, and database policy for the command-approval operator plane.</summary>
public sealed class AgentCommandApprovalOperatorOptions
{
    public const string SectionName = "AgentCommandApprovalOperator";
    public const int MinimumApiKeyUtf8Bytes = 32;
    public const int MaximumApiKeyUtf8Bytes = 4096;
    public const int MaximumDecisionHeaderUtf8Bytes = 1024;
    public const int MinimumCredentialLifetimeSeconds = 900;
    public const int MaximumCredentialLifetimeSeconds = 86_400;
    public const int MinimumCredentialExpiryWarningSeconds = 60;
    public const int MaximumCredentialExpiryWarningSeconds = 3_600;
    public const int MaximumCredentialCount = 100;
    public const short ProjectScopeSchemaVersion = 1;
    public const short AuthorizationContractVersion = 1;

    public bool Enabled { get; set; }
    public string ApiKeyHeaderName { get; set; } = "X-Agent-Command-Approval-Operator-Key";

    // Legacy unscoped settings are retained only so enabled deployments can reject them explicitly.
    public string ApiKey { get; set; } = string.Empty;
    public List<string> ApiKeys { get; set; } = [];
    public List<AgentCommandApprovalOperatorCredentialOptions> Credentials { get; set; } = [];

    public string TicketHeaderName { get; set; } = "X-Agent-Command-Approval-Ticket";
    public CommandApprovalOperatorCredentialRevocationMode CredentialRevocationMode { get; set; } =
        CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly;
    public int PermitLimit { get; set; } = 120;
    public int RateLimitWindowSeconds { get; set; } = 60;
    public int MaximumPageSize { get; set; } = 100;
    public int StartupTimeoutSeconds { get; set; } = 90;
    public int QueryTimeoutSeconds { get; set; } = 5;
    public int DecisionTimeoutSeconds { get; set; } = 15;
    public int CredentialExpiryWarningSeconds { get; set; } = 900;

    public IReadOnlyList<string> GetConfiguredApiKeys() =>
        GetLegacyConfiguredApiKeys()
            .Concat((Credentials ?? []).Select(credential => credential?.ApiKey))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public bool HasLegacyCredentialConfiguration() => GetLegacyConfiguredApiKeys().Count > 0;

    public bool HasStrongApiKeys()
    {
        var keys = GetConfiguredApiKeys();
        return keys.Count > 0 && keys.All(IsValidApiKeyValue);
    }

    public bool HasValidScopedCredentials()
    {
        if (HasLegacyCredentialConfiguration() ||
            Credentials is not { Count: > 0 and <= MaximumCredentialCount })
            return false;

        var apiKeys = new HashSet<string>(StringComparer.Ordinal);
        var credentialIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var credential in Credentials)
        {
            if (credential is null ||
                !credential.ApiKey.Equals(credential.ApiKey.Trim(), StringComparison.Ordinal) ||
                !IsValidApiKeyValue(credential.ApiKey) ||
                !IsCanonicalLowerSha256(credential.CredentialIdSha256) ||
                !IsCanonicalLowerSha256(credential.ActorSha256) ||
                !Enum.IsDefined(credential.Role) ||
                !IsCanonicalLowerSha256(credential.ProjectScopeSha256) ||
                !IsValidCredentialWindow(credential.NotBeforeUtc, credential.ExpiresAtUtc) ||
                !IsValidCredentialRevocation(
                    credential.NotBeforeUtc,
                    credential.ExpiresAtUtc,
                    credential.RevokedAtUtc) ||
                !apiKeys.Add(credential.ApiKey) ||
                !credentialIds.Add(credential.CredentialIdSha256))
            {
                return false;
            }
        }

        return true;
    }

    public bool HasContinuousApproverCoverage(DateTimeOffset now, TimeSpan requiredCoverage)
    {
        if (!HasValidScopedCredentials() || requiredCoverage <= TimeSpan.Zero)
            return false;

        now = now.ToUniversalTime();
        var requiredUntil = now.Add(requiredCoverage);
        foreach (var projectScopeSha256 in Credentials
                     .Select(credential => credential.ProjectScopeSha256)
                     .Distinct(StringComparer.Ordinal))
        {
            DateTimeOffset? coverageEnd = null;
            foreach (var credential in Credentials
                         .Where(credential =>
                             credential.Role == CommandApprovalOperatorRole.Approver &&
                             credential.ProjectScopeSha256.Equals(projectScopeSha256, StringComparison.Ordinal))
                         .OrderBy(credential => credential.NotBeforeUtc)
                         .ThenBy(credential => credential.ExpiresAtUtc))
            {
                var effectiveEndUtc = GetEffectiveCredentialEndUtc(credential);
                if (coverageEnd is null)
                {
                    if (credential.NotBeforeUtc <= now && effectiveEndUtc > now)
                        coverageEnd = effectiveEndUtc;
                    continue;
                }

                if (credential.NotBeforeUtc > coverageEnd.Value)
                    break;
                if (effectiveEndUtc > coverageEnd.Value)
                    coverageEnd = effectiveEndUtc;
            }

            if (coverageEnd is null || coverageEnd.Value < requiredUntil)
                return false;
        }

        return true;
    }

    public bool HasUnambiguousHeaderNames(string agentApiKeyHeaderName) =>
        !ApiKeyHeaderName.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
        !TicketHeaderName.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
        !ApiKeyHeaderName.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase) &&
        !TicketHeaderName.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase) &&
        !ApiKeyHeaderName.Equals(TicketHeaderName, StringComparison.OrdinalIgnoreCase) &&
        !ApiKeyHeaderName.Equals(agentApiKeyHeaderName, StringComparison.OrdinalIgnoreCase) &&
        !TicketHeaderName.Equals(agentApiKeyHeaderName, StringComparison.OrdinalIgnoreCase);

    public bool UsesDistinctCredentials(AgentApiOptions apiOptions) =>
        !GetConfiguredApiKeys().Intersect(apiOptions.GetConfiguredApiKeys(), StringComparer.Ordinal).Any();

    public static bool IsValidApiKeyValue(string value)
    {
        if (value.Length == 0 || value.Contains(',') || value.Any(char.IsControl))
            return false;

        return IdentityTextEncoding.TryGetUtf8ByteCount(value, out var byteCount) &&
            byteCount is >= MinimumApiKeyUtf8Bytes and <= MaximumApiKeyUtf8Bytes;
    }

    public static bool IsCanonicalLowerSha256(string? value) =>
        value is { Length: 64 } && value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool IsValidCredentialWindow(
        DateTimeOffset notBeforeUtc,
        DateTimeOffset expiresAtUtc)
    {
        if (notBeforeUtc == default || expiresAtUtc == default ||
            notBeforeUtc.Offset != TimeSpan.Zero || expiresAtUtc.Offset != TimeSpan.Zero ||
            expiresAtUtc <= notBeforeUtc)
        {
            return false;
        }

        var lifetime = expiresAtUtc - notBeforeUtc;
        return lifetime >= TimeSpan.FromSeconds(MinimumCredentialLifetimeSeconds) &&
               lifetime <= TimeSpan.FromSeconds(MaximumCredentialLifetimeSeconds);
    }

    public static bool IsValidCredentialRevocation(
        DateTimeOffset notBeforeUtc,
        DateTimeOffset expiresAtUtc,
        DateTimeOffset? revokedAtUtc) =>
        revokedAtUtc is null ||
        revokedAtUtc.Value.Offset == TimeSpan.Zero &&
        revokedAtUtc.Value > notBeforeUtc &&
        revokedAtUtc.Value <= expiresAtUtc;

    public static DateTimeOffset GetEffectiveCredentialEndUtc(
        AgentCommandApprovalOperatorCredentialOptions credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return credential.RevokedAtUtc is { } revokedAtUtc && revokedAtUtc < credential.ExpiresAtUtc
            ? revokedAtUtc
            : credential.ExpiresAtUtc;
    }

    public static bool IsValidDecisionHeaderValue(string value) =>
        value.Length > 0 &&
        value.Equals(value.Trim(), StringComparison.Ordinal) &&
        !value.Contains(',') &&
        !value.Any(char.IsControl) &&
        IdentityTextEncoding.TryGetUtf8ByteCount(value, out var byteCount) &&
        byteCount <= MaximumDecisionHeaderUtf8Bytes;

    private IReadOnlyList<string> GetLegacyConfiguredApiKeys() => (ApiKeys ?? [])
        .Append(ApiKey)
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value.Trim())
        .Distinct(StringComparer.Ordinal)
        .ToArray();
}
