using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.Api.Middleware;

/// <summary>
/// Enforces application, management, and operator path/listener boundaries before rate limiting or
/// credential resolution. Host headers are intentionally not part of the decision.
/// </summary>
public sealed class AgentOperatorListenerIsolationMiddleware
{
    private readonly RequestDelegate _next;
    private readonly AgentManagementListenerOptions _managementOptions;
    private readonly AgentOperatorListenerOptions _operatorOptions;

    // Compatibility constructor for focused hosts that exercise only the operator listener.
    public AgentOperatorListenerIsolationMiddleware(
        RequestDelegate next,
        AgentOperatorListenerOptions operatorOptions)
        : this(next, new AgentManagementListenerOptions(), operatorOptions)
    {
    }

    public AgentOperatorListenerIsolationMiddleware(
        RequestDelegate next,
        AgentManagementListenerOptions managementOptions,
        AgentOperatorListenerOptions operatorOptions)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _managementOptions = managementOptions ?? throw new ArgumentNullException(nameof(managementOptions));
        _operatorOptions = operatorOptions ?? throw new ArgumentNullException(nameof(operatorOptions));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_managementOptions.Enabled && !_operatorOptions.Enabled)
        {
            await _next(context);
            return;
        }

        var localPort = context.Connection.LocalPort;
        var isHealthPath = context.Request.Path.StartsWithSegments("/health");
        var isOperatorPath = context.Request.Path.StartsWithSegments("/api/operator");
        var allowed = IsAllowed(localPort, isHealthPath, isOperatorPath);
        if (!allowed)
        {
            await WriteNotFoundAsync(context);
            return;
        }

        await _next(context);
    }

    private bool IsAllowed(int localPort, bool isHealthPath, bool isOperatorPath)
    {
        if (_managementOptions.Enabled)
        {
            if (localPort == _managementOptions.Port)
                return isHealthPath;
            if (localPort == _managementOptions.PublicPort)
                return !isHealthPath && !isOperatorPath;
            if (_operatorOptions.Enabled && localPort == _operatorOptions.Port)
                return isOperatorPath;
            return false;
        }

        var isPublicListener = localPort == _operatorOptions.PublicPort;
        var isOperatorListener = localPort == _operatorOptions.Port;
        return (isPublicListener || isOperatorListener) &&
               (!isOperatorPath || isOperatorListener) &&
               (isOperatorPath || isPublicListener);
    }

    private static async Task WriteNotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(
            new ProblemDetails
            {
                Title = "API endpoint not found",
                Status = StatusCodes.Status404NotFound,
                Extensions =
                {
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context)
                }
            },
            options: null,
            contentType: "application/problem+json",
            cancellationToken: context.RequestAborted);
    }
}
