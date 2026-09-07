using System.Diagnostics;

namespace CodingAgent.Api.Observability;

/// <summary>
/// Preserves W3C trace correlation for the platform HTTP stack while refusing arbitrary baggage.
/// </summary>
internal sealed class TraceContextOnlyDistributedContextPropagator : DistributedContextPropagator
{
    private static readonly DistributedContextPropagator W3C = CreateW3CPropagator();
    private static readonly IReadOnlyCollection<string> TraceFields =
        Array.AsReadOnly(new[] { "traceparent", "tracestate" });

    public static TraceContextOnlyDistributedContextPropagator Instance { get; } = new();

    private TraceContextOnlyDistributedContextPropagator()
    {
    }

    public override IReadOnlyCollection<string> Fields => TraceFields;

    public override void Inject(
        Activity? activity,
        object? carrier,
        PropagatorSetterCallback? setter)
    {
        if (setter is null)
            return;

        W3C.Inject(
            activity,
            carrier,
            (state, key, value) =>
            {
                if (key.Equals("traceparent", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("tracestate", StringComparison.OrdinalIgnoreCase))
                {
                    setter(state, key, value);
                }
            });
    }

    public override void ExtractTraceIdAndState(
        object? carrier,
        PropagatorGetterCallback? getter,
        out string? traceParent,
        out string? traceState) =>
        W3C.ExtractTraceIdAndState(carrier, getter, out traceParent, out traceState);

    public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(
        object? carrier,
        PropagatorGetterCallback? getter) =>
        null;
}
