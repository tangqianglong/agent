using CodingAgent.Api.Security;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.Configuration;

[Flags]
public enum AgentApiScope : byte
{
    None = 0,
    JobsSubmit = 1 << 0,
    JobsRead = 1 << 1,
    JobsControl = 1 << 2,
    ConversationsRead = 1 << 3,
    ConversationsWrite = 1 << 4
}

public sealed class AgentApiCredentialOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string CredentialIdSha256 { get; set; } = string.Empty;
    public string TenantIdSha256 { get; set; } = string.Empty;
    public string PrincipalIdSha256 { get; set; } = string.Empty;
    public List<AgentApiScope> Scopes { get; set; } = [];
}

/// <summary>Fail-closed API and integration policy for production deployments.</summary>
public sealed class AgentApiOptions
{
    public const string SectionName = "AgentApi";
    public const int MinimumApiKeyUtf8Bytes = 32;
    public const int MaximumApiKeyUtf8Bytes = 4096;
    public const int MaximumCredentialCount = 100;

    public static IReadOnlyList<AgentApiScope> AllScopes { get; } =
    [
        AgentApiScope.JobsSubmit,
        AgentApiScope.JobsRead,
        AgentApiScope.JobsControl,
        AgentApiScope.ConversationsRead,
        AgentApiScope.ConversationsWrite
    ];

    public bool RequireApiKey { get; set; }
    public string ApiKeyHeaderName { get; set; } = "X-Agent-Api-Key";

    // Legacy unscoped settings are retained only for local development compatibility. Production
    // rejects them and requires complete scoped credentials with stable tenant/principal identity.
    public string ApiKey { get; set; } = string.Empty;
    public List<string> ApiKeys { get; set; } = [];
    public List<AgentApiCredentialOptions> Credentials { get; set; } = [];

    public bool EnableSynchronousRuns { get; set; } = true;
    public bool RequireIdempotencyKeyForMutations { get; set; }
    public bool RequireHumanApproval { get; set; }
    public int GlobalPermitLimit { get; set; } = 600;
    public int JobSubmissionPermitLimit { get; set; } = 30;
    public int RateLimitWindowSeconds { get; set; } = 60;

    public IReadOnlyList<string> GetConfiguredApiKeys() => GetLegacyConfiguredApiKeys()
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

    public bool HasValidConfiguredCredentials(bool allowLegacy)
    {
        if (Credentials is { Count: > MaximumCredentialCount })
            return false;
        if (!allowLegacy && HasLegacyCredentialConfiguration())
            return false;
        if (Credentials is { Count: > 0 } && !HasValidScopedCredentials(requireNoLegacy: false))
            return false;
        if (HasLegacyCredentialConfiguration() && !GetLegacyConfiguredApiKeys().All(IsValidApiKeyValue))
            return false;

        var allKeys = GetConfiguredApiKeys();
        return allKeys.Count > 0 && allKeys.Count ==
            GetLegacyConfiguredApiKeys().Count + (Credentials?.Count ?? 0);
    }

    public bool HasValidScopedCredentials(bool requireNoLegacy = true)
    {
        if ((requireNoLegacy && HasLegacyCredentialConfiguration()) ||
            Credentials is not { Count: > 0 and <= MaximumCredentialCount })
        {
            return false;
        }

        var apiKeys = new HashSet<string>(StringComparer.Ordinal);
        var credentialIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var credential in Credentials)
        {
            if (credential is null ||
                !credential.ApiKey.Equals(credential.ApiKey.Trim(), StringComparison.Ordinal) ||
                !IsValidApiKeyValue(credential.ApiKey) ||
                !AgentResourceOwner.IsCanonicalLowerSha256(credential.CredentialIdSha256) ||
                !AgentResourceOwner.IsCanonicalLowerSha256(credential.TenantIdSha256) ||
                !AgentResourceOwner.IsCanonicalLowerSha256(credential.PrincipalIdSha256) ||
                credential.Scopes is not { Count: > 0 } ||
                credential.Scopes.Any(scope => !IsDefinedScope(scope)) ||
                credential.Scopes.Distinct().Count() != credential.Scopes.Count ||
                !apiKeys.Add(credential.ApiKey) ||
                !credentialIds.Add(credential.CredentialIdSha256))
            {
                return false;
            }
        }

        return true;
    }

    public bool HasUnambiguousApiKeyHeaderName() =>
        !string.Equals(ApiKeyHeaderName, "Authorization", StringComparison.OrdinalIgnoreCase);

    public static bool IsValidApiKeyValue(string value)
    {
        if (value.Length == 0 || value.Contains(',') || value.Any(char.IsControl))
            return false;

        return IdentityTextEncoding.TryGetUtf8ByteCount(value, out var byteCount) &&
            byteCount is >= MinimumApiKeyUtf8Bytes and <= MaximumApiKeyUtf8Bytes;
    }

    public static bool IsDefinedScope(AgentApiScope scope) => scope is
        AgentApiScope.JobsSubmit or
        AgentApiScope.JobsRead or
        AgentApiScope.JobsControl or
        AgentApiScope.ConversationsRead or
        AgentApiScope.ConversationsWrite;

    internal IReadOnlyList<string> GetLegacyConfiguredApiKeys() => (ApiKeys ?? [])
        .Append(ApiKey)
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value.Trim())
        .Distinct(StringComparer.Ordinal)
        .ToArray();
}
