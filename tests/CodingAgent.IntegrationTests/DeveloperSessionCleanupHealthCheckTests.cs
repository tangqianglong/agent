using CodingAgent.Api.Health;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class DeveloperSessionCleanupHealthCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 18, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EmptyCustody_IsHealthy()
    {
        var check = CreateCheck(new(0, 0, 0, 0, null));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task BacklogAboveThreshold_IsDegraded()
    {
        var check = CreateCheck(
            new(6, 0, 0, 0, Now.AddMinutes(-5)),
            new DeveloperSessionCleanupOptions { HealthMaxPendingRecords = 5 });

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task ExhaustedOrCorruptCustody_IsUnhealthy(int exhausted, int corrupt)
    {
        var check = CreateCheck(new(0, 0, exhausted, corrupt, null));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task TruncatedInspection_IsUnhealthy()
    {
        var check = CreateCheck(new(2, 0, 0, 0, null, InspectionTruncated: true));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(true, result.Data["inspectionTruncated"]);
    }

    [Fact]
    public async Task CustodyOlderThanMaximumAge_IsUnhealthy()
    {
        var check = CreateCheck(
            new(1, 0, 0, 0, Now.AddHours(-2)),
            new DeveloperSessionCleanupOptions { MaxOrphanAgeHours = 1 });

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    private static DeveloperSessionCleanupHealthCheck CreateCheck(
        DeveloperSessionCleanupStatus status,
        DeveloperSessionCleanupOptions? options = null) =>
        new(
            new CleanupStub(status),
            options ?? new DeveloperSessionCleanupOptions(),
            new FixedTimeProvider(Now));

    private sealed class CleanupStub(DeveloperSessionCleanupStatus status) : IDeveloperSessionWorkspaceCleanup
    {
        public Task CleanupAsync(string workingPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DeveloperSessionCleanupSweepResult> ReapAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DeveloperSessionCleanupStatus> InspectAsync(CancellationToken cancellationToken) =>
            Task.FromResult(status);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
