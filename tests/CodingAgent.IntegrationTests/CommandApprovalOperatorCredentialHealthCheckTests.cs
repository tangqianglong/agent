using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class CommandApprovalOperatorCredentialHealthCheckTests
{
    private const string CurrentKey =
        "current-command-approval-operator-key-material-at-least-32-bytes";
    private const string NextKey =
        "next-command-approval-operator-key-material-at-least-32-bytes";
    private const string ActorSha256 =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ProjectScopeSha256 =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset Now =
        new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task HealthCheck_DrainsBeforeExpiryAndFailsClosedAfterExpiry()
    {
        var timeProvider = new MutableTimeProvider(Now);
        var resolver = new CommandApprovalOperatorCredentialResolver(
            CreateOptions(
                CreateCredential(CurrentKey, Now.AddHours(-1), Now.AddMinutes(20))),
            timeProvider);
        var healthCheck = new CommandApprovalOperatorCredentialHealthCheck(resolver);

        var healthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        timeProvider.UtcNow = Now.AddMinutes(10);
        var degraded = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        timeProvider.UtcNow = Now.AddMinutes(21);
        var unhealthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal(HealthStatus.Degraded, degraded.Status);
        Assert.Equal(HealthStatus.Unhealthy, unhealthy.Status);
        Assert.Equal(0, unhealthy.Data["activeCredentialCount"]);
        Assert.Equal(0, unhealthy.Data["revokedCredentialCount"]);
        Assert.Equal(0, unhealthy.Data["scheduledRevocationCount"]);
    }

    [Fact]
    public async Task HealthCheck_DrainsAtScheduledRevocationAndReportsRevocationCounts()
    {
        var timeProvider = new MutableTimeProvider(Now);
        var resolver = new CommandApprovalOperatorCredentialResolver(
            CreateOptions(
                CreateCredential(
                    CurrentKey,
                    Now.AddHours(-1),
                    Now.AddHours(1),
                    revokedAtUtc: Now.AddMinutes(20))),
            timeProvider);
        var healthCheck = new CommandApprovalOperatorCredentialHealthCheck(resolver);

        var healthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        timeProvider.UtcNow = Now.AddMinutes(10);
        var degraded = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        timeProvider.UtcNow = Now.AddMinutes(20);
        var unhealthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal(1, healthy.Data["scheduledRevocationCount"]);
        Assert.Equal(0, healthy.Data["revokedCredentialCount"]);
        Assert.Equal(HealthStatus.Degraded, degraded.Status);
        Assert.Equal(1, degraded.Data["scheduledRevocationCount"]);
        Assert.Equal(HealthStatus.Unhealthy, unhealthy.Status);
        Assert.Equal(0, unhealthy.Data["scheduledRevocationCount"]);
        Assert.Equal(1, unhealthy.Data["revokedCredentialCount"]);
        Assert.Equal(0, unhealthy.Data["activeCredentialCount"]);
    }

    [Fact]
    public async Task HealthCheck_UsesContinuousOverlappingRotationCoverage()
    {
        var timeProvider = new MutableTimeProvider(Now);
        var resolver = new CommandApprovalOperatorCredentialResolver(
            CreateOptions(
                CreateCredential(CurrentKey, Now.AddHours(-1), Now.AddMinutes(20)),
                CreateCredential(NextKey, Now.AddMinutes(10), Now.AddHours(23))),
            timeProvider);
        var healthCheck = new CommandApprovalOperatorCredentialHealthCheck(resolver);

        timeProvider.UtcNow = Now.AddMinutes(21);
        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(1, result.Data["activeCredentialCount"]);
        Assert.True((double)result.Data["minimumApproverCoverageSeconds"] > 60_000);
    }

    private static AgentCommandApprovalOperatorOptions CreateOptions(
        params AgentCommandApprovalOperatorCredentialOptions[] credentials) => new()
        {
            Enabled = true,
            CredentialExpiryWarningSeconds = 900,
            Credentials = [.. credentials]
        };

    private static AgentCommandApprovalOperatorCredentialOptions CreateCredential(
        string apiKey,
        DateTimeOffset notBeforeUtc,
        DateTimeOffset expiresAtUtc,
        DateTimeOffset? revokedAtUtc = null) => new()
        {
            ApiKey = apiKey,
            CredentialIdSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(apiKey))).ToLowerInvariant(),
            ActorSha256 = ActorSha256,
            Role = CommandApprovalOperatorRole.Approver,
            ProjectScopeSha256 = ProjectScopeSha256,
            NotBeforeUtc = notBeforeUtc,
            ExpiresAtUtc = expiresAtUtc,
            RevokedAtUtc = revokedAtUtc
        };

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
