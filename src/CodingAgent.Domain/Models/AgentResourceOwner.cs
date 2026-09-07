namespace CodingAgent.Domain.Models;

/// <summary>
/// Stable, non-plaintext owner identity used for every externally addressable Agent resource.
/// Tenant and principal identifiers are canonical lowercase SHA-256 digests supplied by a trusted
/// identity mapping; API keys and mutable display names must never be used as resource owners.
/// </summary>
public sealed record AgentResourceOwner
{
    public const string LocalDevelopmentTenantIdSha256 =
        "3df19bd41e64de989d4c583289288a84d4f39413b2a8cfbca7d56a4e28766acf";
    public const string LocalDevelopmentPrincipalIdSha256 =
        "64ee06b83a0613d55c95bec03dbda852fc7a3f9c6688d4ff4b031eebe4d6e894";

    public AgentResourceOwner(string tenantIdSha256, string principalIdSha256)
    {
        if (!IsCanonicalLowerSha256(tenantIdSha256))
            throw new ArgumentException("Tenant owner identity must be canonical lowercase SHA-256.", nameof(tenantIdSha256));
        if (!IsCanonicalLowerSha256(principalIdSha256))
            throw new ArgumentException("Principal owner identity must be canonical lowercase SHA-256.", nameof(principalIdSha256));

        TenantIdSha256 = tenantIdSha256;
        PrincipalIdSha256 = principalIdSha256;
    }

    public string TenantIdSha256 { get; }
    public string PrincipalIdSha256 { get; }

    public static AgentResourceOwner LocalDevelopment { get; } = new(
        LocalDevelopmentTenantIdSha256,
        LocalDevelopmentPrincipalIdSha256);

    public static bool IsCanonicalLowerSha256(string? value) =>
        value is { Length: 64 } && value.All(character =>
            character is >= '0' and <= '9' or >= 'a' and <= 'f');
}
