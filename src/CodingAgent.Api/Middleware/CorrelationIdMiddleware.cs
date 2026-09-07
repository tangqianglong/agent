using CodingAgent.Application.Observability;

namespace CodingAgent.Api.Middleware;

/// <summary>
/// Resolves one canonical, client-visible correlation ID without replacing the server-owned request trace identity.
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Correlation-ID";

    private const int MaximumAcceptedHeaderLength = 36;
    private const string AcceptedOutcome = "accepted";
    private const string GeneratedMissingOutcome = "generated_missing";
    private const string GeneratedInvalidOutcome = "generated_invalid";
    private const string GeneratedMultipleOutcome = "generated_multiple";
    private static readonly object CorrelationIdItemKey = new();

    public async Task InvokeAsync(HttpContext context, ILogger<CorrelationIdMiddleware> logger)
    {
        var resolution = Resolve(context.Request.Headers);
        context.Items[CorrelationIdItemKey] = resolution.CorrelationId;
        context.Response.Headers[HeaderName] = resolution.CorrelationId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = resolution.CorrelationId;
            return Task.CompletedTask;
        });

        _ = AgentDiagnostics.TryRecordHttpCorrelationIdResolution(resolution.Outcome);
        using var scope = TryBeginScope(logger, resolution.CorrelationId);
        await next(context);
    }

    /// <summary>
    /// Gets the canonical client-visible correlation ID after this middleware has run. The server trace identifier
    /// is returned only for isolated callers that execute outside the configured HTTP pipeline.
    /// </summary>
    public static string GetCorrelationId(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(CorrelationIdItemKey, out var stored) && stored is string correlationId
            ? correlationId
            : context.TraceIdentifier;
    }

    private static CorrelationIdResolution Resolve(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue(HeaderName, out var supplied))
            return Generate(GeneratedMissingOutcome);

        if (supplied.Count != 1)
            return Generate(supplied.Count > 1 ? GeneratedMultipleOutcome : GeneratedInvalidOutcome);

        var value = supplied[0];
        if (value is null || value.Length > MaximumAcceptedHeaderLength || !TryNormalize(value, out var correlationId))
            return Generate(GeneratedInvalidOutcome);

        return new CorrelationIdResolution(correlationId, AcceptedOutcome);
    }

    private static bool TryNormalize(string value, out string correlationId)
    {
        var matchesSupportedLength = value.Length is 32 or 36;
        Guid guid = default;
        var parsed = matchesSupportedLength &&
                     (Guid.TryParseExact(value, "N", out guid) || Guid.TryParseExact(value, "D", out guid));
        if (!parsed || guid == Guid.Empty)
        {
            correlationId = string.Empty;
            return false;
        }

        correlationId = guid.ToString("N");
        return true;
    }

    private static CorrelationIdResolution Generate(string outcome) =>
        new(Guid.NewGuid().ToString("N"), outcome);

    private static IDisposable? TryBeginScope(ILogger<CorrelationIdMiddleware> logger, string correlationId)
    {
        try
        {
            var scope = logger.BeginScope(new Dictionary<string, object>
            {
                ["CorrelationId"] = correlationId
            });
            return scope is null ? null : new NonThrowingScope(scope);
        }
        catch
        {
            // Observability providers must not change request processing semantics.
            return null;
        }
    }

    private readonly record struct CorrelationIdResolution(string CorrelationId, string Outcome);

    private sealed class NonThrowingScope(IDisposable inner) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                inner.Dispose();
            }
            catch
            {
                // Observability providers must not replace the request outcome during scope teardown.
            }
        }
    }
}

