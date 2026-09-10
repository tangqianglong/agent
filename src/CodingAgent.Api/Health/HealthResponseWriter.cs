using CodingAgent.Api.Middleware;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

public static class HealthResponseWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        var payload = new
        {
            status = report.Status.ToString(),
            durationMilliseconds = report.TotalDuration.TotalMilliseconds,
            correlationId = CorrelationIdMiddleware.GetCorrelationId(context),
            checks = report.Entries.ToDictionary(
                entry => entry.Key,
                entry => new
                {
                    status = entry.Value.Status.ToString(),
                    description = AgentReadinessCoordinator.GetPublicFailureDescription(entry.Key, entry.Value)
                        ?? PublicStatusDescription(entry.Value.Status),
                    durationMilliseconds = entry.Value.Duration.TotalMilliseconds
                })
        };
        return context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions));
    }

    // HealthReport descriptions can contain exception messages, connection strings or check data.
    // Anonymous probes receive only a finite public vocabulary, never arbitrary diagnostics.
    private static string PublicStatusDescription(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "Health check is healthy.",
        HealthStatus.Degraded => "Health check is degraded.",
        HealthStatus.Unhealthy => "Health check is unhealthy.",
        _ => "Health check status is unavailable."
    };

    public static HealthCheckOptions ForTag(string tag) => new()
    {
        Predicate = registration => registration.Tags.Contains(tag),
        ResponseWriter = WriteAsync
    };
}
