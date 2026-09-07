using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.Api.Middleware;

/// <summary>Protects all /api routes with a rotatable API key while leaving health probes available.</summary>
public sealed class ApiKeyAuthenticationMiddleware(
    RequestDelegate next,
    ApiKeyCredentialResolver credentials,
    IHostEnvironment environment)
{
    private readonly bool _rejectDisabledProductionAuthentication =
        environment.IsProduction() && !credentials.RequireApiKey;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api") ||
            context.Request.Path.StartsWithSegments("/api/operator"))
        {
            await next(context);
            return;
        }

        if (_rejectDisabledProductionAuthentication)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsJsonAsync(new ProblemDetails
            {
                Title = "API authentication is unavailable",
                Detail = "The production API authentication boundary is not configured.",
                Status = StatusCodes.Status503ServiceUnavailable,
                Extensions = { ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context) }
            },
            options: null,
            contentType: "application/problem+json",
            cancellationToken: context.RequestAborted);
            return;
        }

        if (!credentials.RequireApiKey)
        {
            context.User = AgentApiPrincipal.LocalDevelopment.CreateClaimsPrincipal();
            await next(context);
            return;
        }

        var resolution = credentials.Resolve(context);
        if (resolution.Principal is { } principal)
        {
            context.User = principal.CreateClaimsPrincipal();
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/problem+json";
        context.Response.Headers.WWWAuthenticate = "Bearer";
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Title = "API authentication required",
            Detail = $"Provide exactly one valid bearer token or {credentials.ApiKeyHeaderName} header.",
            Status = StatusCodes.Status401Unauthorized,
            Extensions = { ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context) }
        },
            options: null,
            contentType: "application/problem+json",
            cancellationToken: context.RequestAborted);
    }
}
