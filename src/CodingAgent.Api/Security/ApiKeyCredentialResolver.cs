using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.Net.Http.Headers;

namespace CodingAgent.Api.Security;

internal enum ApiKeyCredentialResolutionStatus
{
    Missing,
    Invalid,
    Authenticated
}

internal sealed record AgentApiPrincipal(
    string CredentialIdSha256,
    AgentResourceOwner Owner,
    AgentApiScope Scopes,
    string AuthenticatedPartitionKey)
{
    public bool HasAllScopes(AgentApiScope required) => (Scopes & required) == required;

    public ClaimsPrincipal CreateClaimsPrincipal()
    {
        var claims = new List<Claim>
        {
            new("coding_agent_credential_id_sha256", CredentialIdSha256),
            new("coding_agent_tenant_id_sha256", Owner.TenantIdSha256),
            new("coding_agent_principal_id_sha256", Owner.PrincipalIdSha256)
        };
        foreach (var scope in AgentApiOptions.AllScopes.Where(HasAllScopes))
            claims.Add(new Claim("scope", scope.ToString()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "AgentApiKey"));
    }

    public static AgentApiPrincipal LocalDevelopment { get; } = new(
        AgentResourceOwner.LocalDevelopmentPrincipalIdSha256,
        AgentResourceOwner.LocalDevelopment,
        AgentApiScope.JobsSubmit |
        AgentApiScope.JobsRead |
        AgentApiScope.JobsControl |
        AgentApiScope.ConversationsRead |
        AgentApiScope.ConversationsWrite,
        "authenticated:local-development");
}

internal readonly record struct ApiKeyCredentialResolution(
    ApiKeyCredentialResolutionStatus Status,
    AgentApiPrincipal? Principal)
{
    public bool IsAuthenticated => Status == ApiKeyCredentialResolutionStatus.Authenticated;
    public string? AuthenticatedPartitionKey => Principal?.AuthenticatedPartitionKey;
}

/// <summary>
/// Freezes API credentials at startup, performs one fail-closed parse per request, and exposes only
/// stable non-plaintext credential, tenant, principal, scope, and rate-limit identities.
/// </summary>
public sealed class ApiKeyCredentialResolver
{
    private const string BearerPrefix = "Bearer ";
    private readonly object _requestCacheKey = new();
    private readonly bool _requireApiKey;
    private readonly string _apiKeyHeaderName;
    private readonly ConfiguredCredential[] _configuredCredentials;

    public ApiKeyCredentialResolver(AgentApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _requireApiKey = options.RequireApiKey;
        _apiKeyHeaderName = options.ApiKeyHeaderName ?? string.Empty;
        if (_requireApiKey &&
            (string.IsNullOrWhiteSpace(_apiKeyHeaderName) ||
             _apiKeyHeaderName.Equals(HeaderNames.Authorization, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "AgentApi:ApiKeyHeaderName must be a non-Authorization HTTP header name.");
        }

        if (!_requireApiKey)
        {
            _configuredCredentials = [];
            return;
        }

        var credentials = new List<ConfiguredCredential>();
        foreach (var credential in options.Credentials ?? [])
            credentials.Add(CreateConfiguredCredential(credential));
        foreach (var legacyKey in options.GetLegacyConfiguredApiKeys())
            credentials.Add(CreateLegacyConfiguredCredential(legacyKey));
        _configuredCredentials = credentials.ToArray();
    }

    internal bool RequireApiKey => _requireApiKey;
    internal string ApiKeyHeaderName => _apiKeyHeaderName;

    internal ApiKeyCredentialResolution Resolve(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Items.TryGetValue(_requestCacheKey, out var cached) &&
            cached is ApiKeyCredentialResolution resolution)
        {
            return resolution;
        }

        resolution = ResolveCore(context.Request);
        context.Items[_requestCacheKey] = resolution;
        return resolution;
    }

    internal AgentApiPrincipal GetAuthenticatedPrincipal(HttpContext context)
    {
        if (!_requireApiKey)
            return AgentApiPrincipal.LocalDevelopment;

        return Resolve(context).Principal ?? throw new InvalidOperationException(
            "The Agent API principal was requested before successful authentication.");
    }

    internal string GetRateLimitPartitionKey(HttpContext context)
    {
        if (!_requireApiKey)
            return AgentApiPrincipal.LocalDevelopment.AuthenticatedPartitionKey;

        var resolution = Resolve(context);
        if (resolution.IsAuthenticated)
            return resolution.AuthenticatedPartitionKey!;

        var address = NormalizeRemoteAddress(context.Connection.RemoteIpAddress);
        return $"unauthenticated:{address}";
    }

    private ApiKeyCredentialResolution ResolveCore(HttpRequest request)
    {
        if (!_requireApiKey)
            return Missing();

        var hasApiKeyHeader = request.Headers.TryGetValue(_apiKeyHeaderName, out var apiKeyValues);
        var hasAuthorization = request.Headers.TryGetValue(HeaderNames.Authorization, out var authorizationValues);

        if (hasApiKeyHeader && hasAuthorization)
            return Invalid();
        if (!hasApiKeyHeader && !hasAuthorization)
            return Missing();

        string? candidate;
        if (hasApiKeyHeader)
        {
            if (apiKeyValues.Count != 1)
                return Invalid();

            candidate = apiKeyValues[0];
        }
        else
        {
            if (authorizationValues.Count != 1)
                return Invalid();

            var authorization = authorizationValues[0];
            if (authorization is null ||
                !authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Invalid();
            }

            candidate = authorization[BearerPrefix.Length..];
        }

        if (candidate is null ||
            !candidate.Equals(candidate.Trim(), StringComparison.Ordinal) ||
            !AgentApiOptions.IsValidApiKeyValue(candidate))
        {
            return Invalid();
        }

        var candidateHash = Hash(candidate);
        ConfiguredCredential? acceptedCredential = null;
        foreach (var configuredCredential in _configuredCredentials)
        {
            if (CryptographicOperations.FixedTimeEquals(
                    candidateHash,
                    configuredCredential.ComparisonHash))
            {
                acceptedCredential ??= configuredCredential;
            }
        }

        CryptographicOperations.ZeroMemory(candidateHash);
        return acceptedCredential is { } accepted
            ? new ApiKeyCredentialResolution(
                ApiKeyCredentialResolutionStatus.Authenticated,
                accepted.Principal)
            : Invalid();
    }

    private static ConfiguredCredential CreateConfiguredCredential(AgentApiCredentialOptions credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (!AgentApiOptions.IsValidApiKeyValue(credential.ApiKey) ||
            !AgentResourceOwner.IsCanonicalLowerSha256(credential.CredentialIdSha256) ||
            !AgentResourceOwner.IsCanonicalLowerSha256(credential.TenantIdSha256) ||
            !AgentResourceOwner.IsCanonicalLowerSha256(credential.PrincipalIdSha256) ||
            credential.Scopes is not { Count: > 0 } ||
            credential.Scopes.Any(scope => !AgentApiOptions.IsDefinedScope(scope)))
        {
            throw new InvalidOperationException("Every scoped Agent API credential must pass startup validation.");
        }

        var comparisonHash = Hash(credential.ApiKey);
        var owner = new AgentResourceOwner(credential.TenantIdSha256, credential.PrincipalIdSha256);
        var scopes = credential.Scopes.Aggregate(AgentApiScope.None, (current, scope) => current | scope);
        var partition = CreatePrincipalPartition(owner);
        return new ConfiguredCredential(
            comparisonHash,
            new AgentApiPrincipal(credential.CredentialIdSha256, owner, scopes, partition));
    }

    private static ConfiguredCredential CreateLegacyConfiguredCredential(string value)
    {
        if (!AgentApiOptions.IsValidApiKeyValue(value))
        {
            throw new InvalidOperationException(
                $"Every configured Agent API key must be between {AgentApiOptions.MinimumApiKeyUtf8Bytes} " +
                $"and {AgentApiOptions.MaximumApiKeyUtf8Bytes} UTF-8 bytes and be a single header value.");
        }

        var comparisonHash = Hash(value);
        var credentialId = Convert.ToHexString(comparisonHash).ToLowerInvariant();
        var owner = new AgentResourceOwner(
            Sha256Hex("legacy-agent-api-tenant/v1\n" + credentialId),
            Sha256Hex("legacy-agent-api-principal/v1\n" + credentialId));
        var principal = new AgentApiPrincipal(
            credentialId,
            owner,
            AgentApiPrincipal.LocalDevelopment.Scopes,
            CreatePrincipalPartition(owner));
        return new ConfiguredCredential(comparisonHash, principal);
    }

    private static string CreatePrincipalPartition(AgentResourceOwner owner) =>
        "authenticated:principal:" + Sha256Hex(
            "agent-api-rate-limit-principal/v1\n" +
            owner.TenantIdSha256 + "\n" +
            owner.PrincipalIdSha256);

    private static byte[] Hash(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            return SHA256.HashData(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string Sha256Hex(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string NormalizeRemoteAddress(IPAddress? address)
    {
        if (address is null)
            return "unknown";

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return address.ToString();
    }

    private static ApiKeyCredentialResolution Missing() =>
        new(ApiKeyCredentialResolutionStatus.Missing, null);

    private static ApiKeyCredentialResolution Invalid() =>
        new(ApiKeyCredentialResolutionStatus.Invalid, null);

    private sealed record ConfiguredCredential(byte[] ComparisonHash, AgentApiPrincipal Principal);
}
