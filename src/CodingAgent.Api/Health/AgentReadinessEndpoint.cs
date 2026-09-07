using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

internal static class AgentReadinessEndpoint
{
    public static IEndpointConventionBuilder MapAgentReadiness(
        this IEndpointRouteBuilder endpoints,
        string pattern)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        return endpoints.MapGet(pattern, WriteAsync);
    }

    private static async Task WriteAsync(
        HttpContext context,
        AgentReadinessCoordinator coordinator)
    {
        var report = await coordinator.CheckAsync(context.RequestAborted);
        context.Response.StatusCode = report.Status == HealthStatus.Healthy
            ? StatusCodes.Status200OK
            : StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.CacheControl = "no-store, no-cache, no-transform";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.Expires = "Thu, 01 Jan 1970 00:00:00 GMT";
        await HealthResponseWriter.WriteAsync(context, report);
    }
}
