using System.Diagnostics.Metrics;

namespace CodingAgent.Api.Observability;

/// <summary>Low-cardinality process metrics for the dedicated operator TLS transport boundary.</summary>
internal sealed class AgentOperatorTlsRotationMetrics : IDisposable
{
    public const string MeterName = "CodingAgent.OperatorTls";
    public const string ReloadMetricName = "coding_agent.operator_tls.reload";
    public const string AcceptingNewConnectionsMetricName =
        "coding_agent.operator_tls.accepting_new_connections";
    public const string SecondsUntilExpiryMetricName =
        "coding_agent.operator_tls.seconds_until_expiry";
    public const string ConsecutiveReloadFailuresMetricName =
        "coding_agent.operator_tls.consecutive_reload_failures";
    public const string ActiveMaterialLeasesMetricName =
        "coding_agent.operator_tls.active_material_leases";

    public const string LogActiveMetricName = "coding_agent.operator_tls.log.active";
    public const string LogDroppedMetricName = "coding_agent.operator_tls.log.dropped";
    public const string LogFaultedMetricName = "coding_agent.operator_tls.log.faulted";
    private readonly AgentOperatorTlsLogDispatcher _logs;
    internal AgentOperatorTlsLogDispatcher DiagnosticLogs => _logs;

    private const string MeterVersion = "1.0.0";
    private readonly Meter _meter = new(MeterName, MeterVersion);
    private static readonly string[] ReloadOutcomes =
        ["disabled", "initialized", "rotated", "unchanged", "retained_last_known_good", "failed_closed"];
    private readonly long[] _reloads = new long[6];
    private long _acceptingNewConnections;
    private long _secondsUntilExpiry;
    private long _consecutiveReloadFailures;
    private long _activeMaterialLeases;
    private int _disposed;

    public AgentOperatorTlsRotationMetrics() : this(new AgentOperatorTlsLogDispatcher())
    {
    }

    internal AgentOperatorTlsRotationMetrics(AgentOperatorTlsLogDispatcher logs)
    {
        _logs = logs;
        _logs.RegisterMetrics(_meter);
        _meter.CreateObservableCounter<long>(
            ReloadMetricName,
            ObserveReloads,
            unit: "{reload}",
            description: "Process-local cumulative operator TLS reload attempts by fixed outcome; collection-only callbacks.");
        _meter.CreateObservableGauge(
            AcceptingNewConnectionsMetricName,
            () => Volatile.Read(ref _acceptingNewConnections),
            unit: "{state}",
            description: "One when the operator listener accepts new TLS connections; otherwise zero.");
        _meter.CreateObservableGauge(
            SecondsUntilExpiryMetricName,
            () => Volatile.Read(ref _secondsUntilExpiry),
            unit: "s",
            description: "Whole seconds until the earliest active operator TLS certificate expiry.");
        _meter.CreateObservableGauge(
            ConsecutiveReloadFailuresMetricName,
            () => Volatile.Read(ref _consecutiveReloadFailures),
            unit: "{failure}",
            description: "Consecutive operator TLS material reload failures.");
        _meter.CreateObservableGauge(
            ActiveMaterialLeasesMetricName,
            () => Volatile.Read(ref _activeMaterialLeases),
            unit: "{lease}",
            description: "Connections currently retaining an operator TLS material generation.");
    }

    public void TryLog(Action log) => _logs.TryLog(log);

    public void CloseLogs() => _logs.Close();

    public void RecordReload(string outcome)
    {
        var index = outcome switch
        {
            "disabled" => 0,
            "initialized" => 1,
            "rotated" => 2,
            "unchanged" => 3,
            "retained_last_known_good" => 4,
            "failed_closed" => 5,
            _ => -1
        };
        if (index < 0 || Volatile.Read(ref _disposed) != 0)
            return;

        // No listener, logger, task or queue on the TLS reload path. Saturate rather
        // than wrap a monotonic sum; accounting remains independent of collection.
        ref var counter = ref _reloads[index];
        var observed = Interlocked.Read(ref counter);
        while (observed < long.MaxValue)
        {
            var previous = Interlocked.CompareExchange(ref counter, observed + 1, observed);
            if (previous == observed)
                return;
            observed = previous;
        }
    }

    private IEnumerable<Measurement<long>> ObserveReloads()
    {
        for (var index = 0; index < ReloadOutcomes.Length; index++)
        {
            var outcome = ReloadOutcomes[index];
            yield return new Measurement<long>(Interlocked.Read(ref _reloads[index]),
                new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    public void Update(
        bool acceptingNewConnections,
        long secondsUntilExpiry,
        int consecutiveReloadFailures,
        int activeMaterialLeases)
    {
        Volatile.Write(ref _acceptingNewConnections, acceptingNewConnections ? 1 : 0);
        Volatile.Write(ref _secondsUntilExpiry, Math.Max(0, secondsUntilExpiry));
        Volatile.Write(ref _consecutiveReloadFailures, Math.Max(0, consecutiveReloadFailures));
        Volatile.Write(ref _activeMaterialLeases, Math.Max(0, activeMaterialLeases));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _logs.Close();
            _meter.Dispose();
        }
    }
}
