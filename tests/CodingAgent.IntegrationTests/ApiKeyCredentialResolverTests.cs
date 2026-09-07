using System.Net;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

public sealed class ApiKeyCredentialResolverTests
{
    private const string CurrentKey = "current-agent-api-key-material-at-least-32-bytes";
    private const string NextKey = "next-agent-api-key-material-at-least-32-bytes";
    private static readonly IPAddress RemoteAddress = IPAddress.Parse("203.0.113.10");

    [Fact]
    public void Resolve_LegacyCurrentAndNextKeysHaveStableDistinctNonPlaintextOwnerPartitions()
    {
        var resolver = CreateResolver();
        var current = CreateContext();
        current.Request.Headers["X-Agent-Api-Key"] = CurrentKey;
        var next = CreateContext();
        next.Request.Headers.Authorization = $"Bearer {NextKey}";
        var repeated = CreateContext();
        repeated.Request.Headers["X-Agent-Api-Key"] = CurrentKey;

        var currentResolution = resolver.Resolve(current);
        var nextResolution = resolver.Resolve(next);
        var currentPartition = resolver.GetRateLimitPartitionKey(current);
        var nextPartition = resolver.GetRateLimitPartitionKey(next);
        var repeatedPartition = resolver.GetRateLimitPartitionKey(repeated);

        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, currentResolution.Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, nextResolution.Status);
        Assert.StartsWith("authenticated:principal:", currentPartition, StringComparison.Ordinal);
        Assert.DoesNotContain(CurrentKey, currentPartition, StringComparison.Ordinal);
        Assert.DoesNotContain(NextKey, nextPartition, StringComparison.Ordinal);
        Assert.Equal(currentPartition, repeatedPartition);
        Assert.NotEqual(currentPartition, nextPartition);
    }

    [Fact]
    public void Resolve_ScopedRotationCredentialsShareOwnerPartitionAndExposeNoRawApiKeyClaims()
    {
        var resolver = CreateScopedResolver();
        var current = CreateContext();
        current.Request.Headers["X-Agent-Api-Key"] = CurrentKey;
        var next = CreateContext();
        next.Request.Headers.Authorization = $"Bearer {NextKey}";

        var currentResolution = resolver.Resolve(current);
        var nextResolution = resolver.Resolve(next);
        var currentPrincipal = Assert.IsType<AgentApiPrincipal>(currentResolution.Principal);
        var nextPrincipal = Assert.IsType<AgentApiPrincipal>(nextResolution.Principal);
        var claims = nextPrincipal.CreateClaimsPrincipal().Claims.ToArray();

        Assert.NotEqual(currentPrincipal.CredentialIdSha256, nextPrincipal.CredentialIdSha256);
        Assert.Equal(currentPrincipal.Owner, nextPrincipal.Owner);
        Assert.Equal(
            resolver.GetRateLimitPartitionKey(current),
            resolver.GetRateLimitPartitionKey(next));
        Assert.StartsWith(
            "authenticated:principal:",
            resolver.GetRateLimitPartitionKey(current),
            StringComparison.Ordinal);
        Assert.Contains(claims, claim =>
            claim.Type == "coding_agent_tenant_id_sha256" &&
            claim.Value == new string('a', 64));
        Assert.Contains(claims, claim =>
            claim.Type == "coding_agent_principal_id_sha256" &&
            claim.Value == new string('b', 64));
        Assert.DoesNotContain(claims, claim =>
            claim.Value.Contains(CurrentKey, StringComparison.Ordinal) ||
            claim.Value.Contains(NextKey, StringComparison.Ordinal));
    }

    [Fact]
    public void Resolve_DuplicateAndMixedCredentialSourcesFailClosed()
    {
        var resolver = CreateResolver();
        var duplicateApiKey = CreateContext();
        duplicateApiKey.Request.Headers["X-Agent-Api-Key"] =
            new StringValues([CurrentKey, CurrentKey]);
        var duplicateAuthorization = CreateContext();
        duplicateAuthorization.Request.Headers.Authorization =
            new StringValues([$"Bearer {CurrentKey}", $"Bearer {CurrentKey}"]);
        var mixed = CreateContext();
        mixed.Request.Headers["X-Agent-Api-Key"] = CurrentKey;
        mixed.Request.Headers.Authorization = $"Bearer {CurrentKey}";

        var duplicateApiKeyResolution = resolver.Resolve(duplicateApiKey);
        var duplicateAuthorizationResolution = resolver.Resolve(duplicateAuthorization);
        var mixedResolution = resolver.Resolve(mixed);

        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, duplicateApiKeyResolution.Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, duplicateAuthorizationResolution.Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, mixedResolution.Status);
        Assert.Equal(
            "unauthenticated:203.0.113.10",
            resolver.GetRateLimitPartitionKey(duplicateApiKey));
        Assert.Equal(
            resolver.GetRateLimitPartitionKey(duplicateApiKey),
            resolver.GetRateLimitPartitionKey(mixed));
    }

    [Fact]
    public void Resolve_InvalidAndMissingCredentialsShareRemoteFallback()
    {
        var resolver = CreateResolver();
        var missing = CreateContext();
        var invalid = CreateContext();
        invalid.Request.Headers.Authorization =
            "Bearer invalid-agent-api-key-material-at-least-32-bytes";
        var authenticated = CreateContext();
        authenticated.Request.Headers.Authorization = $"Bearer {CurrentKey}";

        Assert.Equal(ApiKeyCredentialResolutionStatus.Missing, resolver.Resolve(missing).Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(invalid).Status);
        Assert.Equal(
            resolver.GetRateLimitPartitionKey(missing),
            resolver.GetRateLimitPartitionKey(invalid));
        Assert.NotEqual(
            resolver.GetRateLimitPartitionKey(missing),
            resolver.GetRateLimitPartitionKey(authenticated));
    }

    [Fact]
    public void Resolve_OptionsAndFirstRequestResolutionAreFrozen()
    {
        var options = new AgentApiOptions
        {
            RequireApiKey = true,
            ApiKeyHeaderName = "X-Startup-Key",
            ApiKey = CurrentKey
        };
        var resolver = new ApiKeyCredentialResolver(options);
        options.RequireApiKey = false;
        options.ApiKeyHeaderName = "X-Mutated-Key";
        options.ApiKey = NextKey;
        var context = CreateContext();
        context.Request.Headers["X-Startup-Key"] = CurrentKey;

        var first = resolver.Resolve(context);
        context.Request.Headers.Remove("X-Startup-Key");
        context.Request.Headers["X-Mutated-Key"] = NextKey;
        var cached = resolver.Resolve(context);
        var mutatedOnly = CreateContext();
        mutatedOnly.Request.Headers["X-Mutated-Key"] = NextKey;

        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, first.Status);
        Assert.Equal(first, cached);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Missing, resolver.Resolve(mutatedOnly).Status);
        Assert.True(resolver.RequireApiKey);
        Assert.Equal("X-Startup-Key", resolver.ApiKeyHeaderName);
    }

    [Fact]
    public void Resolve_OversizedCredentialFailsClosed()
    {
        var resolver = CreateResolver();
        var context = CreateContext();
        context.Request.Headers["X-Agent-Api-Key"] =
            new string('x', AgentApiOptions.MaximumApiKeyUtf8Bytes + 1);

        var resolution = resolver.Resolve(context);

        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolution.Status);
        Assert.Equal("unauthenticated:203.0.113.10", resolver.GetRateLimitPartitionKey(context));
    }

    [Fact]
    public void DisabledAuthenticationDoesNotInterpretStaleCredentialConfiguration()
    {
        var options = new AgentApiOptions
        {
            RequireApiKey = false,
            ApiKeyHeaderName = "Authorization",
            ApiKey = "short,stale"
        };

        var resolver = new ApiKeyCredentialResolver(options);
        var context = CreateContext();
        context.Request.Headers.Authorization = $"Bearer {CurrentKey}";

        Assert.False(resolver.RequireApiKey);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Missing, resolver.Resolve(context).Status);
        Assert.Equal("authenticated:local-development", resolver.GetRateLimitPartitionKey(context));
    }

    [Fact]
    public void ConfigurationContractRejectsOversizedAmbiguousOrAuthorizationCredentials()
    {
        var oversized = new AgentApiOptions
        {
            RequireApiKey = true,
            ApiKey = new string('x', AgentApiOptions.MaximumApiKeyUtf8Bytes + 1)
        };
        var commaSeparated = new AgentApiOptions
        {
            RequireApiKey = true,
            ApiKey = $"{CurrentKey},{NextKey}"
        };
        var authorizationHeader = new AgentApiOptions
        {
            RequireApiKey = true,
            ApiKeyHeaderName = "authorization",
            ApiKey = CurrentKey
        };

        Assert.False(oversized.HasStrongApiKeys());
        Assert.False(commaSeparated.HasStrongApiKeys());
        Assert.False(authorizationHeader.HasUnambiguousApiKeyHeaderName());
        Assert.Throws<InvalidOperationException>(() => new ApiKeyCredentialResolver(authorizationHeader));
    }

    private static ApiKeyCredentialResolver CreateScopedResolver() => new(new AgentApiOptions
    {
        RequireApiKey = true,
        Credentials =
        [
            new AgentApiCredentialOptions
            {
                ApiKey = CurrentKey,
                CredentialIdSha256 = new string('c', 64),
                TenantIdSha256 = new string('a', 64),
                PrincipalIdSha256 = new string('b', 64),
                Scopes = [AgentApiScope.JobsRead]
            },
            new AgentApiCredentialOptions
            {
                ApiKey = NextKey,
                CredentialIdSha256 = new string('d', 64),
                TenantIdSha256 = new string('a', 64),
                PrincipalIdSha256 = new string('b', 64),
                Scopes = [AgentApiScope.JobsRead]
            }
        ]
    });

    private static ApiKeyCredentialResolver CreateResolver() => new(new AgentApiOptions
    {
        RequireApiKey = true,
        ApiKey = CurrentKey,
        ApiKeys = [NextKey]
    });

    private static DefaultHttpContext CreateContext()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = RemoteAddress;
        return context;
    }
}
