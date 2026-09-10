using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Connections;

namespace CodingAgent.Api.Security;

internal enum AgentListenerPlane
{
    Public,
    Management,
    Operator
}

internal enum AgentOperatorListenerRejectionReason
{
    ConnectionLimit,
    ServerName,
    ClientCertificate
}

/// <summary>
/// Process-local, endpoint-scoped connection admission. Each listener owns an independent
/// counter so saturation on an untrusted plane cannot consume another plane's budget.
/// </summary>
internal sealed class AgentListenerConnectionAdmission : IDisposable
{
    public const string MeterName = "CodingAgent.ListenerConnections";
    public const string AdmissionMetricName = "coding_agent.listener_connections.admission";
    public const string ActiveMetricName = "coding_agent.listener_connections.active";
    public const string OperatorSecurityRejectionMetricName =
        "coding_agent.operator_listener.security_rejection";
    public const string OperatorConnectionLimitReason = "connection_limit";
    public const string OperatorServerNameReason = "server_name";
    public const string OperatorClientCertificateReason = "client_certificate";

    private const string MeterVersion = "1.0.0";
    private readonly Meter _meter = new(MeterName, MeterVersion);
    // Fixed-cardinality cumulative totals: connection paths never invoke metric observers.
    private readonly long[] _admissionCounts = new long[6];
    private readonly long[] _securityRejections = new long[3];
    private long _publicActive;
    private long _managementActive;
    private long _operatorActive;
    private int _disposed;

    public AgentListenerConnectionAdmission()
    {
        _meter.CreateObservableCounter<long>(
            AdmissionMetricName,
            ObserveAdmissions,
            unit: "{connection}",
            description: "Listener connection admissions by fixed plane and outcome.");
        _meter.CreateObservableCounter<long>(
            OperatorSecurityRejectionMetricName,
            ObserveSecurityRejections,
            unit: "{connection}",
            description: "Operator listener security rejections by fixed reason.");
        _meter.CreateObservableGauge<long>(
            ActiveMetricName,
            ObserveActive,
            unit: "{connection}",
            description: "Connections currently admitted by the endpoint-scoped listener budget.");
    }

    public bool TryAcquire(AgentListenerPlane plane, long limit, out Lease? lease)
    {
        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(limit));

        ref var active = ref GetCounter(plane);
        while (true)
        {
            var current = Volatile.Read(ref active);
            if (current >= limit)
            {
                TryRecordAdmission(plane, "rejected");
                if (plane is AgentListenerPlane.Operator)
                {
                    RecordOperatorSecurityRejection(
                        AgentOperatorListenerRejectionReason.ConnectionLimit);
                }

                lease = null;
                return false;
            }

            if (Interlocked.CompareExchange(ref active, current + 1, current) != current)
                continue;

            TryRecordAdmission(plane, "accepted");
            lease = new Lease(this, plane);
            return true;
        }
    }

    // Instance identity keeps in-process observers scoped without adding metric tags.
    internal Meter TelemetryMeter => _meter;

    internal long GetActive(AgentListenerPlane plane) => Volatile.Read(ref GetCounter(plane));

    internal void RecordOperatorSecurityRejection(AgentOperatorListenerRejectionReason reason)
    {
        // Telemetry observers are non-authoritative and must never change rejection semantics.
        var index = reason switch
        {
            AgentOperatorListenerRejectionReason.ConnectionLimit => 0,
            AgentOperatorListenerRejectionReason.ServerName => 1,
            AgentOperatorListenerRejectionReason.ClientCertificate => 2,
            _ => -1
        };
        if (index < 0 || Volatile.Read(ref _disposed) != 0)
            return;
        IncrementSaturating(ref _securityRejections[index]);
    }

    private IEnumerable<Measurement<long>> ObserveAdmissions()
    {
        for (var index = 0; index < 6; index++)
        {
            var plane = GetPlaneName((AgentListenerPlane)(index / 2));
            var outcome = index % 2 == 0 ? "accepted" : "rejected";
            yield return new Measurement<long>(Interlocked.Read(ref _admissionCounts[index]),
                new KeyValuePair<string, object?>("plane", plane),
                new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    private IEnumerable<Measurement<long>> ObserveSecurityRejections()
    {
        for (var index = 0; index < 3; index++)
        {
            var reason = (AgentOperatorListenerRejectionReason)index;
            yield return new Measurement<long>(Interlocked.Read(ref _securityRejections[index]),
                new KeyValuePair<string, object?>("reason", GetOperatorRejectionReason(reason)));
        }
    }

    private IEnumerable<Measurement<long>> ObserveActive()
    {
        yield return new Measurement<long>(
            Volatile.Read(ref _publicActive),
            new KeyValuePair<string, object?>("plane", "public"));
        yield return new Measurement<long>(
            Volatile.Read(ref _managementActive),
            new KeyValuePair<string, object?>("plane", "management"));
        yield return new Measurement<long>(
            Volatile.Read(ref _operatorActive),
            new KeyValuePair<string, object?>("plane", "operator"));
    }

    private void Release(AgentListenerPlane plane)
    {
        ref var active = ref GetCounter(plane);
        var remaining = Interlocked.Decrement(ref active);
        if (remaining < 0)
        {
            Interlocked.Exchange(ref active, 0);
            throw new InvalidOperationException("Listener connection admission lease was released more than once.");
        }
    }

    private void TryRecordAdmission(AgentListenerPlane plane, string outcome)
    {
        // Telemetry observers are non-authoritative and must never change admission semantics.
        var planeIndex = plane switch
        {
            AgentListenerPlane.Public => 0,
            AgentListenerPlane.Management => 1,
            AgentListenerPlane.Operator => 2,
            _ => -1
        };
        var outcomeIndex = outcome switch { "accepted" => 0, "rejected" => 1, _ => -1 };
        if (planeIndex < 0 || outcomeIndex < 0 || Volatile.Read(ref _disposed) != 0)
            return;
        IncrementSaturating(ref _admissionCounts[planeIndex * 2 + outcomeIndex]);
    }

    private static void IncrementSaturating(ref long counter)
    {
        // No callback, logger, task or queue on connection admission/security paths.
        // Collection never resets totals; failed/slow readers cannot lose increments.
        var observed = Interlocked.Read(ref counter);
        while (observed < long.MaxValue)
        {
            var previous = Interlocked.CompareExchange(ref counter, observed + 1, observed);
            if (previous == observed)
                return;
            observed = previous;
        }
    }

    private ref long GetCounter(AgentListenerPlane plane)
    {
        switch (plane)
        {
            case AgentListenerPlane.Public:
                return ref _publicActive;
            case AgentListenerPlane.Management:
                return ref _managementActive;
            case AgentListenerPlane.Operator:
                return ref _operatorActive;
            default:
                throw new ArgumentOutOfRangeException(nameof(plane));
        }
    }

    private static string GetPlaneName(AgentListenerPlane plane) => plane switch
    {
        AgentListenerPlane.Public => "public",
        AgentListenerPlane.Management => "management",
        AgentListenerPlane.Operator => "operator",
        _ => throw new ArgumentOutOfRangeException(nameof(plane))
    };

    private static string GetOperatorRejectionReason(AgentOperatorListenerRejectionReason reason) =>
        reason switch
        {
            AgentOperatorListenerRejectionReason.ConnectionLimit => OperatorConnectionLimitReason,
            AgentOperatorListenerRejectionReason.ServerName => OperatorServerNameReason,
            AgentOperatorListenerRejectionReason.ClientCertificate => OperatorClientCertificateReason,
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _meter.Dispose();
    }

    internal sealed class Lease : IDisposable
    {
        private AgentListenerConnectionAdmission? _owner;
        private readonly AgentListenerPlane _plane;

        internal Lease(AgentListenerConnectionAdmission owner, AgentListenerPlane plane)
        {
            _owner = owner;
            _plane = plane;
        }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_plane);
    }
}

internal sealed class AgentListenerConnectionLimitMiddleware(
    ConnectionDelegate next,
    AgentListenerConnectionAdmission admission,
    AgentListenerPlane plane,
    long limit)
{
    public async Task OnConnectionAsync(ConnectionContext connection)
    {
        if (!admission.TryAcquire(plane, limit, out var lease))
        {
            await connection.DisposeAsync();
            return;
        }

        using (lease)
            await next(connection);
    }
}
