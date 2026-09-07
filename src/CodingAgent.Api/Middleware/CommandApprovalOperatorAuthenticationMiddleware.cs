using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.Api.Middleware;

/// <summary>Applies the isolated operator authentication boundary only to /api/operator routes.</summary>
public sealed class CommandApprovalOperatorAuthenticationMiddleware(
    RequestDelegate next,
    CommandApprovalOperatorCredentialResolver credentials)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api/operator"))
        {
            await next(context);
            return;
        }

        if (!credentials.Enabled)
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Command-approval operator API is unavailable",
                "The isolated operator authentication boundary is not enabled.");
            return;
        }

        try
        {
            if ((await credentials.ResolveAsync(context, context.RequestAborted)).IsAuthenticated)
            {
                await next(context);
                return;
            }
        }
        catch (CommandApprovalOperatorCredentialRevocationUnavailableException)
        {
            context.Response.Headers.RetryAfter = "1";
            await WriteProblemAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Command-approval operator is unavailable",
                "Central operator credential revocation could not be verified.");
            return;
        }

        context.Response.Headers.WWWAuthenticate = "AgentOperatorKey";
        await WriteProblemAsync(
            context,
            StatusCodes.Status401Unauthorized,
            "Command-approval operator authentication required",
            $"Provide exactly one valid {credentials.ApiKeyHeaderName} header.");
    }

    private static async Task WriteProblemAsync(
        HttpContext context,
        int status,
        string title,
        string detail)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Title = title,
            Detail = detail,
            Status = status,
            Extensions = { ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context) }
        },
            options: null,
            contentType: "application/problem+json",
            cancellationToken: context.RequestAborted);
    }
}
