using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

public sealed class DeveloperSessionCleanupHealthCheck(
    IDeveloperSessionWorkspaceCleanup cleanup,
    DeveloperSessionCleanupOptions options,
    TimeProvider timeProvider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await cleanup.InspectAsync(cancellationToken);
            var active = checked(status.PendingRecords + status.ProcessingRecords);
            var oldestAge = status.OldestPendingCreatedAt is { } oldest
                ? timeProvider.GetUtcNow() - oldest
                : TimeSpan.Zero;
            var data = new Dictionary<string, object>
            {
                ["pendingRecords"] = status.PendingRecords,
                ["processingRecords"] = status.ProcessingRecords,
                ["exhaustedRecords"] = status.ExhaustedRecords,
                ["corruptRecords"] = status.CorruptRecords,
                ["legacyActiveRecords"] = status.LegacyActiveRecords,
                ["integrityProtectedActiveRecords"] = status.IntegrityProtectedActiveRecords,
                ["oldestPendingAgeSeconds"] = Math.Max(0, oldestAge.TotalSeconds),
                ["inspectionTruncated"] = status.InspectionTruncated
            };

            if (status.CorruptRecords > 0 || status.ExhaustedRecords > 0)
                return HealthCheckResult.Unhealthy(
                    "Developer-session cleanup has corrupt or exhausted custody records.",
                    data: data);

            if (status.InspectionTruncated)
                return HealthCheckResult.Unhealthy(
                    "Developer-session cleanup custody inspection exceeded its bounded scan limit.",
                    data: data);

            if (oldestAge >= TimeSpan.FromHours(options.MaxOrphanAgeHours))
                return HealthCheckResult.Unhealthy(
                    "Developer-session cleanup has an orphan older than the configured limit.",
                    data: data);

            if (active > options.HealthMaxPendingRecords)
                return HealthCheckResult.Degraded(
                    "Developer-session cleanup backlog exceeds the configured readiness threshold.",
                    data: data);

            return HealthCheckResult.Healthy("Developer-session cleanup custody is within limits.", data);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy(
                "Developer-session cleanup custody could not be inspected.",
                exception);
        }
    }
}
