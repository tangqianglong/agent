using CodingAgent.Api.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

/// <summary>Drains the API before scoped Approver coverage expires or central revocation becomes unverifiable.</summary>
public sealed class CommandApprovalOperatorCredentialHealthCheck(
    CommandApprovalOperatorCredentialResolver resolver) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        CommandApprovalOperatorCredentialCoverage coverage;
        try
        {
            coverage = await resolver.GetCredentialCoverageAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (CommandApprovalOperatorCredentialRevocationUnavailableException)
        {
            return HealthCheckResult.Unhealthy(
                "Central command-approval operator credential revocation could not be verified.",
                data: new Dictionary<string, object>
                {
                    ["centralRevocationEnabled"] = true,
                    ["centralRevocationAvailable"] = false
                });
        }

        if (!coverage.Enabled)
        {
            return HealthCheckResult.Healthy(
                "Command-approval operator credentials are disabled.",
                new Dictionary<string, object>
                {
                    ["centralRevocationEnabled"] = coverage.CentralRevocationEnabled,
                    ["centralRevocationAvailable"] = true
                });
        }

        var data = new Dictionary<string, object>
        {
            ["projectScopeCount"] = coverage.ProjectScopeCount,
            ["activeCredentialCount"] = coverage.ActiveCredentialCount,
            ["revokedCredentialCount"] = coverage.RevokedCredentialCount,
            ["scheduledRevocationCount"] = coverage.ScheduledRevocationCount,
            ["centrallyRevokedCredentialCount"] = coverage.CentrallyRevokedCredentialCount,
            ["centralRevocationEnabled"] = coverage.CentralRevocationEnabled,
            ["centralRevocationAvailable"] = true,
            ["minimumApproverCoverageSeconds"] = Math.Max(0, coverage.MinimumApproverCoverage.TotalSeconds),
            ["requiredCoverageSeconds"] = coverage.RequiredCoverage.TotalSeconds
        };
        if (coverage.CentralRevocationHighWatermark is { } highWatermark)
            data["centralRevocationHighWatermark"] = highWatermark;
        if (coverage.CentralRevocationObservedAtUtc is { } observedAtUtc)
            data["centralRevocationObservedAtUtc"] = observedAtUtc;

        if (coverage.ActiveCredentialCount == 0 || coverage.MinimumApproverCoverage <= TimeSpan.Zero)
        {
            return HealthCheckResult.Unhealthy(
                "No active command-approval Approver credential coverage remains.",
                data: data);
        }

        if (!coverage.HasRequiredCoverage)
        {
            return HealthCheckResult.Degraded(
                "Command-approval Approver credential coverage is inside the configured rotation warning horizon.",
                data: data);
        }

        return HealthCheckResult.Healthy(
            "Command-approval Approver credential coverage is within the rotation window.",
            data);
    }
}
