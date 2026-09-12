using CodingAgent.Api.Health;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class DeveloperReceiptConfigurationAdmissionTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("none")]
    [InlineData("pre-register")]
    [InlineData("replace")]
    [InlineData("before-evaluator")]
    [InlineData("after-evaluator")]
    [InlineData("configuration")]
    public async Task RegisteredReadinessAndAdmission_ShareValidatedExpirationWarning(string mutation)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentSecurity:AllowedExecutables:0"] = "dotnet",
            ["AgentSecurity:AllowedExecutables:1"] = "git",
            ["Agent:RequireFreshDeveloperVerificationBeforeFinish"] = "true",
            ["Agent:RequireAuthenticatedDeveloperVerificationBeforeFinish"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<DeveloperReceiptAuthenticationCapabilityEvaluator>();
        if (mutation == "pre-register") services.AddSingleton(new DeveloperReceiptAuthenticationOptions { ExpirationWarningSeconds = 300 });
        services.AddCodingAgent(configuration);
        if (mutation == "replace") services.Replace(ServiceDescriptor.Singleton(new DeveloperReceiptAuthenticationOptions { ExpirationWarningSeconds = 300 }));
        var clock = new MutableClock();
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        services.Replace(ServiceDescriptor.Singleton<IDeveloperReceiptAuthenticator>(new StatusAuthenticator(Now.AddDays(6))));
        if (mutation == "configuration") configuration["DeveloperReceiptAuthentication:ExpirationWarningSeconds"] = "300";
        using var provider = services.BuildServiceProvider();
        var exposed = provider.GetRequiredService<DeveloperReceiptAuthenticationOptions>();
        if (mutation == "before-evaluator") exposed.ExpirationWarningSeconds = 300;
        var evaluator = provider.GetRequiredService<DeveloperReceiptAuthenticationCapabilityEvaluator>();
        if (mutation == "after-evaluator") exposed.ExpirationWarningSeconds = 300;

        await AssertSharedDecision(evaluator, DeveloperReceiptAuthenticationCapabilityState.Expiring, HealthStatus.Degraded, false);
        clock.UtcNow = Now.AddDays(6);
        await AssertSharedDecision(evaluator, DeveloperReceiptAuthenticationCapabilityState.TrustBundleExpired, HealthStatus.Unhealthy, false);
    }

    [Theory]
    [InlineData(6, 300, false)]
    [InlineData(6, 300, true)]
    [InlineData(8, 2592000, false)]
    [InlineData(8, 2592000, true)]
    public async Task DirectEvaluator_CapturesReceiptPolicyButKeepsRuntimeTimeDynamic(int remainingDays, int changedWarning, bool mutate)
    {
        var options = new DeveloperReceiptAuthenticationOptions();
        var clock = new MutableClock();
        var evaluator = new DeveloperReceiptAuthenticationCapabilityEvaluator(new StatusAuthenticator(Now.AddDays(remainingDays)),
            new AgentOptions { RequireAuthenticatedDeveloperVerificationBeforeFinish = true }, options, clock);
        if (mutate) options.ExpirationWarningSeconds = changedWarning;
        var ready = remainingDays > 7;
        await AssertSharedDecision(evaluator, ready ? DeveloperReceiptAuthenticationCapabilityState.Ready : DeveloperReceiptAuthenticationCapabilityState.Expiring,
            ready ? HealthStatus.Healthy : HealthStatus.Degraded, ready);
        clock.UtcNow = Now.AddDays(remainingDays);
        await AssertSharedDecision(evaluator, DeveloperReceiptAuthenticationCapabilityState.TrustBundleExpired, HealthStatus.Unhealthy, false);
    }

    [Fact]
    public async Task AuthenticationNotRequired_RemainsNotRequired()
    {
        var options = new DeveloperReceiptAuthenticationOptions();
        var evaluator = new DeveloperReceiptAuthenticationCapabilityEvaluator(DisabledDeveloperReceiptAuthenticator.Instance,
            new AgentOptions { RequireAuthenticatedDeveloperVerificationBeforeFinish = false }, options, new MutableClock());
        options.ExpirationWarningSeconds = 300;
        await AssertSharedDecision(evaluator, DeveloperReceiptAuthenticationCapabilityState.NotRequired, HealthStatus.Healthy, true);
    }

    private static async Task AssertSharedDecision(DeveloperReceiptAuthenticationCapabilityEvaluator evaluator,
        DeveloperReceiptAuthenticationCapabilityState state, HealthStatus healthStatus, bool canAccept)
    {
        Assert.Equal(state, evaluator.Evaluate().State);
        var health = await new DeveloperReceiptAuthenticationHealthCheck(evaluator).CheckHealthAsync(new HealthCheckContext());
        var admission = await new DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate(evaluator).CheckAsync();
        Assert.Equal(healthStatus, health.Status);
        Assert.Equal(canAccept, admission.CanAcceptWork);
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class StatusAuthenticator(DateTimeOffset expiry) : IDeveloperReceiptAuthenticator
    {
        public bool CanSign => true;
        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            new(DeveloperReceiptAuthenticationRuntimeCondition.Ready, 1, expiry);
        public DeveloperReceiptAuthentication Sign(string domain, ReadOnlySpan<byte> subject) => throw new NotSupportedException();
        public bool Verify(string domain, DeveloperReceiptAuthentication authentication, ReadOnlySpan<byte> subject) => false;
    }
}
