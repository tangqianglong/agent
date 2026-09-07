using System.Net;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

public sealed class CommandApprovalOperatorSecurityTests
{
    private const string OperatorKey = "operator-command-approval-key-material-at-least-32-bytes";
    private const string NextOperatorKey = "next-operator-command-approval-key-material-at-least-32-bytes";
    private const string AgentApiKey = "ordinary-agent-api-key-material-at-least-32-bytes";
    private const string OperatorHeader = "X-Agent-Command-Approval-Operator-Key";
    private const string ProjectScope =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string OperatorActorSha256 =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string NextOperatorActorSha256 =
        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly DateTimeOffset CredentialNow =
        new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly IPAddress RemoteAddress = IPAddress.Parse("203.0.113.44");

    [Fact]
    public void Options_RejectHeaderCollisionsAndSharedAgentCredentials()
    {
        var collisions = new[]
        {
            new AgentCommandApprovalOperatorOptions { ApiKeyHeaderName = "authorization" },
            new AgentCommandApprovalOperatorOptions { TicketHeaderName = "Authorization" },
            new AgentCommandApprovalOperatorOptions { ApiKeyHeaderName = "idempotency-key" },
            new AgentCommandApprovalOperatorOptions { TicketHeaderName = "Idempotency-Key" },
            new AgentCommandApprovalOperatorOptions
            {
                ApiKeyHeaderName = "X-Same-Header",
                TicketHeaderName = "x-same-header"
            },
            new AgentCommandApprovalOperatorOptions { ApiKeyHeaderName = "x-agent-api-key" },
            new AgentCommandApprovalOperatorOptions { TicketHeaderName = "X-Agent-Api-Key" }
        };

        Assert.All(collisions, options =>
            Assert.False(options.HasUnambiguousHeaderNames("X-Agent-Api-Key")));
        Assert.True(new AgentCommandApprovalOperatorOptions()
            .HasUnambiguousHeaderNames("X-Agent-Api-Key"));

        var agentOptions = new AgentApiOptions
        {
            RequireApiKey = true,
            ApiKey = AgentApiKey
        };
        Assert.False(new AgentCommandApprovalOperatorOptions { ApiKey = AgentApiKey }
            .UsesDistinctCredentials(agentOptions));
        Assert.True(new AgentCommandApprovalOperatorOptions { ApiKey = OperatorKey }
            .UsesDistinctCredentials(agentOptions));
    }

    [Fact]
    public void Options_RequireStrongCanonicalApiKeys()
    {
        Assert.True(new AgentCommandApprovalOperatorOptions
        {
            ApiKey = OperatorKey,
            ApiKeys = [NextOperatorKey]
        }.HasStrongApiKeys());

        Assert.False(new AgentCommandApprovalOperatorOptions().HasStrongApiKeys());
        Assert.False(new AgentCommandApprovalOperatorOptions { ApiKey = "too-short" }.HasStrongApiKeys());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            ApiKey = $"{OperatorKey},{NextOperatorKey}"
        }.HasStrongApiKeys());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            ApiKey = $"{OperatorKey[..16]}\n{OperatorKey[16..]}"
        }.HasStrongApiKeys());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            ApiKey = new string('x', AgentCommandApprovalOperatorOptions.MaximumApiKeyUtf8Bytes + 1)
        }.HasStrongApiKeys());
        Assert.True(AgentCommandApprovalOperatorOptions.IsValidApiKeyValue(new string('x', 32)));
        Assert.False(AgentCommandApprovalOperatorOptions.IsValidApiKeyValue(new string('界', 10)));
        Assert.True(AgentCommandApprovalOperatorOptions.IsValidApiKeyValue(new string('界', 11)));
    }

    [Fact]
    public void Options_RequireUniqueStrongRoleBoundCanonicalScopedCredentials()
    {
        Assert.True(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey)]
        }.HasValidScopedCredentials());

        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            ApiKey = OperatorKey,
            Credentials = [CreateCredential(NextOperatorKey)]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey), CreateCredential(OperatorKey)]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(OperatorKey),
                CreateCredential(
                    NextOperatorKey,
                    credentialIdSha256: ComputeSha256(OperatorKey))
            ]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey, credentialIdSha256: string.Empty)]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey, credentialIdSha256: new string('A', 64))]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey, (CommandApprovalOperatorRole)0)]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey, projectScopeSha256: ProjectScope.ToUpperInvariant())]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey, projectScopeSha256: "not-a-sha256")]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey, actorSha256: "not-a-sha256")]
        }.HasValidScopedCredentials());
        Assert.True(new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(OperatorKey),
                CreateCredential(
                    NextOperatorKey,
                    role: CommandApprovalOperatorRole.Denier,
                    projectScopeSha256: new string('c', 64),
                    actorSha256: OperatorActorSha256)
            ]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    notBeforeUtc: CredentialNow,
                    expiresAtUtc: CredentialNow.AddMinutes(5))
            ]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    notBeforeUtc: CredentialNow,
                    expiresAtUtc: CredentialNow.AddDays(2))
            ]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    notBeforeUtc: CredentialNow.ToOffset(TimeSpan.FromHours(8)),
                    expiresAtUtc: CredentialNow.AddHours(1).ToOffset(TimeSpan.FromHours(8)))
            ]
        }.HasValidScopedCredentials());
    }

    [Fact]
    public void Options_RequireCanonicalRevocationInsideCredentialWindow()
    {
        Assert.True(new AgentCommandApprovalOperatorOptions
        {
            Credentials = [CreateCredential(OperatorKey, revokedAtUtc: CredentialNow.AddHours(1))]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    revokedAtUtc: CredentialNow.AddHours(1).ToOffset(TimeSpan.FromHours(8)))
            ]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    notBeforeUtc: CredentialNow,
                    revokedAtUtc: CredentialNow)
            ]
        }.HasValidScopedCredentials());
        Assert.False(new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    expiresAtUtc: CredentialNow.AddHours(2),
                    revokedAtUtc: CredentialNow.AddHours(3))
            ]
        }.HasValidScopedCredentials());
    }

    [Fact]
    public void Options_RequireContinuousApproverCoverageForEveryConfiguredScope()
    {
        var nextScope = new string('c', 64);
        var valid = new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(OperatorKey),
                CreateCredential(
                    NextOperatorKey,
                    projectScopeSha256: nextScope,
                    actorSha256: NextOperatorActorSha256)
            ]
        };
        var gap = new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(OperatorKey),
                CreateCredential(
                    NextOperatorKey,
                    projectScopeSha256: nextScope,
                    actorSha256: NextOperatorActorSha256,
                    notBeforeUtc: CredentialNow.AddMinutes(20),
                    expiresAtUtc: CredentialNow.AddHours(20))
            ]
        };
        var readerOnly = new AgentCommandApprovalOperatorOptions
        {
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    role: CommandApprovalOperatorRole.Reader)
            ]
        };

        Assert.True(valid.HasContinuousApproverCoverage(CredentialNow, TimeSpan.FromMinutes(15)));
        Assert.False(gap.HasContinuousApproverCoverage(CredentialNow, TimeSpan.FromMinutes(15)));
        Assert.False(readerOnly.HasContinuousApproverCoverage(CredentialNow, TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void AuthorizationDigest_BindsActorRoleAndProjectScope()
    {
        var actor = new string('a', 64);
        var otherActor = new string('b', 64);
        var otherScope = new string('c', 64);
        var baseline = CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
            actor,
            CommandApprovalOperatorRole.Approver,
            ProjectScope);

        var digests = new HashSet<string>(StringComparer.Ordinal)
        {
            baseline,
            CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
                otherActor,
                CommandApprovalOperatorRole.Approver,
                ProjectScope),
            CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
                actor,
                CommandApprovalOperatorRole.Denier,
                ProjectScope),
            CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
                actor,
                CommandApprovalOperatorRole.Approver,
                otherScope)
        };

        Assert.Equal(4, digests.Count);
        Assert.True(AgentCommandApprovalOperatorOptions.IsCanonicalLowerSha256(baseline));
    }

    [Fact]
    public void Resolver_FreezesStartupOptionsAndFirstRequestResolution()
    {
        var credential = CreateCredential(OperatorKey);
        var options = new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            ApiKeyHeaderName = "X-Startup-Operator-Key",
            Credentials = [credential]
        };
        var resolver = new CommandApprovalOperatorCredentialResolver(
            options,
            new MutableTimeProvider(CredentialNow));
        options.Enabled = false;
        options.ApiKeyHeaderName = "X-Mutated-Operator-Key";
        credential.ApiKey = NextOperatorKey;
        credential.Role = CommandApprovalOperatorRole.Reader;
        credential.ProjectScopeSha256 = new string('f', 64);
        options.Credentials.Clear();
        var context = CreateContext();
        context.Request.Headers["X-Startup-Operator-Key"] = OperatorKey;

        var first = resolver.Resolve(context);
        context.Request.Headers.Remove("X-Startup-Operator-Key");
        context.Request.Headers["X-Mutated-Operator-Key"] = NextOperatorKey;
        var cached = resolver.Resolve(context);
        var mutatedOnly = CreateContext();
        mutatedOnly.Request.Headers["X-Mutated-Operator-Key"] = NextOperatorKey;

        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, first.Status);
        Assert.Equal(CommandApprovalOperatorRole.Approver, first.Role);
        Assert.Equal(ProjectScope, first.ProjectScopeSha256);
        Assert.Equal(first, cached);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Missing, resolver.Resolve(mutatedOnly).Status);
        Assert.True(resolver.Enabled);
        Assert.Equal("X-Startup-Operator-Key", resolver.ApiKeyHeaderName);
    }

    [Fact]
    public void Resolver_RejectsMultipleValuesAndMixedCredentialSources()
    {
        var resolver = CreateResolver();
        var duplicateHeader = CreateContext();
        duplicateHeader.Request.Headers[OperatorHeader] =
            new StringValues([OperatorKey, OperatorKey]);
        var duplicateAuthorization = CreateContext();
        duplicateAuthorization.Request.Headers.Authorization =
            new StringValues([$"Bearer {OperatorKey}", $"Bearer {OperatorKey}"]);
        var mixed = CreateContext();
        mixed.Request.Headers[OperatorHeader] = OperatorKey;
        mixed.Request.Headers.Authorization = $"Bearer {OperatorKey}";

        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(duplicateHeader).Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(duplicateAuthorization).Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(mixed).Status);
        Assert.Equal(
            "operator:unauthenticated:203.0.113.44",
            resolver.GetRateLimitPartitionKey(duplicateHeader));
        Assert.Equal(
            resolver.GetRateLimitPartitionKey(duplicateHeader),
            resolver.GetRateLimitPartitionKey(mixed));
    }

    [Fact]
    public void Resolver_RejectsValidOperatorKeyFromAmbientAuthorizationHeader()
    {
        var resolver = CreateResolver();
        var context = CreateContext();
        context.Request.Headers.Authorization = $"Bearer {OperatorKey}";

        var resolution = resolver.Resolve(context);

        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolution.Status);
        Assert.Equal("operator:unauthenticated:203.0.113.44", resolver.GetRateLimitPartitionKey(context));
    }

    [Fact]
    public void Resolver_DoesNotAcceptOrdinaryAgentCredentialsForOperatorAuthentication()
    {
        var resolver = CreateResolver();
        var ordinaryHeader = CreateContext();
        ordinaryHeader.Request.Headers["X-Agent-Api-Key"] = AgentApiKey;
        var agentKeyInOperatorHeader = CreateContext();
        agentKeyInOperatorHeader.Request.Headers[OperatorHeader] = AgentApiKey;
        var agentKeyAsBearer = CreateContext();
        agentKeyAsBearer.Request.Headers.Authorization = $"Bearer {AgentApiKey}";

        Assert.Equal(ApiKeyCredentialResolutionStatus.Missing, resolver.Resolve(ordinaryHeader).Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(agentKeyInOperatorHeader).Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(agentKeyAsBearer).Status);
    }

    [Fact]
    public void Resolver_UsesStableConfiguredActorAndNonPlaintextAuthorizationPartition()
    {
        var resolver = CreateResolver();
        var context = CreateContext();
        context.Request.Headers[OperatorHeader] = OperatorKey;
        var repeated = CreateContext();
        repeated.Request.Headers[OperatorHeader] = OperatorKey;

        var resolution = resolver.Resolve(context);
        var partition = resolver.GetRateLimitPartitionKey(context);

        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, resolution.Status);
        Assert.Equal(ComputeSha256(OperatorKey), resolution.CredentialIdSha256);
        Assert.Equal(OperatorActorSha256, resolution.ActorSha256);
        Assert.Equal(CommandApprovalOperatorRole.Approver, resolution.Role);
        Assert.Equal(ProjectScope, resolution.ProjectScopeSha256);
        Assert.Equal(
            CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
                OperatorActorSha256,
                CommandApprovalOperatorRole.Approver,
                ProjectScope),
            resolution.AuthorizationSha256);
        Assert.True(resolution.CanRead);
        Assert.True(resolution.CanGrant);
        Assert.True(resolution.CanDeny);
        Assert.StartsWith(
            "operator:authenticated:authorization-sha256:",
            partition,
            StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorKey, partition, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentApiKey, partition, StringComparison.Ordinal);
        Assert.Equal(partition, resolver.GetRateLimitPartitionKey(repeated));
    }

    [Fact]
    public void Resolver_OverlappingRotationKeysPreserveActorAuthorizationAndQuotaPartition()
    {
        var options = new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    expiresAtUtc: CredentialNow.AddHours(2)),
                CreateCredential(
                    NextOperatorKey,
                    notBeforeUtc: CredentialNow.AddHours(1),
                    expiresAtUtc: CredentialNow.AddHours(23))
            ]
        };
        var timeProvider = new MutableTimeProvider(CredentialNow.AddHours(1.5));
        var resolver = new CommandApprovalOperatorCredentialResolver(options, timeProvider);
        var current = CreateContext();
        current.Request.Headers[OperatorHeader] = OperatorKey;
        var next = CreateContext();
        next.Request.Headers[OperatorHeader] = NextOperatorKey;

        var currentResolution = resolver.Resolve(current);
        var nextResolution = resolver.Resolve(next);

        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, currentResolution.Status);
        Assert.NotEqual(currentResolution.CredentialIdSha256, nextResolution.CredentialIdSha256);
        Assert.Equal(currentResolution.ActorSha256, nextResolution.ActorSha256);
        Assert.Equal(currentResolution.AuthorizationSha256, nextResolution.AuthorizationSha256);
        Assert.Equal(
            resolver.GetRateLimitPartitionKey(current),
            resolver.GetRateLimitPartitionKey(next));
    }

    [Fact]
    public void Resolver_RejectsCredentialsOutsideTheirWindowAndRechecksCachedExpiry()
    {
        var expiredKey = "expired-operator-command-approval-key-material-at-least-32-bytes";
        var futureKey = "future-operator-command-approval-key-material-at-least-32-bytes";
        var options = new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    expiresAtUtc: CredentialNow.AddMinutes(20)),
                CreateCredential(
                    NextOperatorKey,
                    notBeforeUtc: CredentialNow.AddMinutes(10),
                    expiresAtUtc: CredentialNow.AddHours(23)),
                CreateCredential(
                    expiredKey,
                    notBeforeUtc: CredentialNow.AddHours(-2),
                    expiresAtUtc: CredentialNow.AddHours(-1)),
                CreateCredential(
                    futureKey,
                    notBeforeUtc: CredentialNow.AddHours(2),
                    expiresAtUtc: CredentialNow.AddHours(22))
            ]
        };
        var timeProvider = new MutableTimeProvider(CredentialNow);
        var resolver = new CommandApprovalOperatorCredentialResolver(options, timeProvider);
        var active = CreateContext();
        active.Request.Headers[OperatorHeader] = OperatorKey;
        var expired = CreateContext();
        expired.Request.Headers[OperatorHeader] = expiredKey;
        var future = CreateContext();
        future.Request.Headers[OperatorHeader] = futureKey;

        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, resolver.Resolve(active).Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(expired).Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(future).Status);

        timeProvider.UtcNow = CredentialNow.AddMinutes(21);

        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, resolver.Resolve(active).Status);
        var rotated = CreateContext();
        rotated.Request.Headers[OperatorHeader] = NextOperatorKey;
        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, resolver.Resolve(rotated).Status);
    }

    [Fact]
    public void Resolver_RejectsAtScheduledRevocationAndRechecksCachedResolution()
    {
        var options = new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            Credentials =
            [
                CreateCredential(
                    OperatorKey,
                    revokedAtUtc: CredentialNow.AddMinutes(20)),
                CreateCredential(
                    NextOperatorKey,
                    notBeforeUtc: CredentialNow.AddMinutes(10),
                    expiresAtUtc: CredentialNow.AddHours(23))
            ]
        };
        var timeProvider = new MutableTimeProvider(CredentialNow);
        var resolver = new CommandApprovalOperatorCredentialResolver(options, timeProvider);
        var context = CreateContext();
        context.Request.Headers[OperatorHeader] = OperatorKey;

        var authenticated = resolver.Resolve(context);
        timeProvider.UtcNow = CredentialNow.AddMinutes(20);
        var revoked = resolver.Resolve(context);

        Assert.Equal(ApiKeyCredentialResolutionStatus.Authenticated, authenticated.Status);
        Assert.Equal(ApiKeyCredentialResolutionStatus.Invalid, revoked.Status);
        Assert.Equal("operator:unauthenticated:203.0.113.44", resolver.GetRateLimitPartitionKey(context));
    }

    [Fact]
    public async Task OperatorMiddleware_DisabledOperatorRouteReturnsServiceUnavailable()
    {
        var nextCalled = false;
        var middleware = new CommandApprovalOperatorAuthenticationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new CommandApprovalOperatorCredentialResolver(
                new AgentCommandApprovalOperatorOptions { Enabled = false }));
        var context = CreateContext("/api/operator/command-approvals");

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
    }

    [Fact]
    public async Task OperatorMiddleware_MissingAndInvalidCredentialsReturnUnauthorized()
    {
        var resolver = CreateResolver();
        foreach (var context in new[]
                 {
                     CreateContext("/api/operator/command-approvals"),
                     CreateInvalidOperatorContext()
                 })
        {
            var nextCalled = false;
            var middleware = new CommandApprovalOperatorAuthenticationMiddleware(
                _ =>
                {
                    nextCalled = true;
                    return Task.CompletedTask;
                },
                resolver);

            await middleware.InvokeAsync(context);

            Assert.False(nextCalled);
            Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
            Assert.Equal("AgentOperatorKey", context.Response.Headers.WWWAuthenticate);
            Assert.Equal("application/problem+json", context.Response.ContentType);
        }
    }

    [Fact]
    public async Task OperatorMiddleware_NonOperatorRoutePassesThrough()
    {
        var nextCalled = false;
        var middleware = new CommandApprovalOperatorAuthenticationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new CommandApprovalOperatorCredentialResolver(
                new AgentCommandApprovalOperatorOptions { Enabled = false }));
        var context = CreateContext("/api/jobs");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Fact]
    public async Task AgentApiMiddleware_OperatorRoutePassesThroughWithoutAgentCredential()
    {
        var nextCalled = false;
        var middleware = new ApiKeyAuthenticationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new ApiKeyCredentialResolver(new AgentApiOptions
            {
                RequireApiKey = true,
                ApiKey = AgentApiKey
            }),
            new TestHostEnvironment(Environments.Production));
        var context = CreateContext("/api/operator/command-approvals");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    private static CommandApprovalOperatorCredentialResolver CreateResolver(
        TimeProvider? timeProvider = null) => new(
        new AgentCommandApprovalOperatorOptions
        {
            Enabled = true,
            Credentials =
            [
                CreateCredential(OperatorKey),
                CreateCredential(NextOperatorKey, actorSha256: NextOperatorActorSha256)
            ]
        },
        timeProvider ?? new MutableTimeProvider(CredentialNow));

    private static AgentCommandApprovalOperatorCredentialOptions CreateCredential(
        string apiKey,
        CommandApprovalOperatorRole role = CommandApprovalOperatorRole.Approver,
        string projectScopeSha256 = ProjectScope,
        string actorSha256 = OperatorActorSha256,
        DateTimeOffset? notBeforeUtc = null,
        DateTimeOffset? expiresAtUtc = null,
        DateTimeOffset? revokedAtUtc = null,
        string? credentialIdSha256 = null) => new()
        {
            ApiKey = apiKey,
            CredentialIdSha256 = credentialIdSha256 ?? ComputeSha256(apiKey),
            ActorSha256 = actorSha256,
            Role = role,
            ProjectScopeSha256 = projectScopeSha256,
            NotBeforeUtc = notBeforeUtc ?? CredentialNow.AddHours(-1),
            ExpiresAtUtc = expiresAtUtc ?? CredentialNow.AddHours(23),
            RevokedAtUtc = revokedAtUtc
        };

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static DefaultHttpContext CreateInvalidOperatorContext()
    {
        var context = CreateContext("/api/operator/command-approvals");
        context.Request.Headers[OperatorHeader] = AgentApiKey;
        return context;
    }

    private static DefaultHttpContext CreateContext(string path = "/")
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = RemoteAddress;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = nameof(CommandApprovalOperatorSecurityTests);
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
