using System.Diagnostics;
using System.Diagnostics.Tracing;
using CodingAgent.Application.Observability;
using Microsoft.Extensions.Options;

namespace CodingAgent.Api.Observability;

/// <summary>
/// Bridges a bounded set of OpenTelemetry SDK/exporter EventSource failures into payload-free
/// application logs and metrics. Raw EventSource payloads are never forwarded.
/// </summary>
internal sealed class AgentOpenTelemetrySelfDiagnostics : EventListener, IHostedService
{
    internal const string SdkEventSourceName = "OpenTelemetry-Sdk";
    internal const string OtlpExporterEventSourceName = "OpenTelemetry-Exporter-OpenTelemetryProtocol";

    private static readonly IReadOnlyDictionary<DiagnosticKey, DiagnosticDescriptor> KnownEvents =
        CreateKnownEvents();

    // EventListener can invoke OnEventSourceCreated from its base constructor. These fields therefore
    // remain nullable until the derived constructor body has completed.
    private SelfDiagnosticDispatcher? _metrics;
    private SelfDiagnosticDispatcher? _logs;
    private TimeProvider? _timeProvider;
    private TimeSpan _logInterval;
    private object? _gate;
    private Dictionary<DiagnosticKey, WindowState>? _windows;

    public AgentOpenTelemetrySelfDiagnostics(
        ILogger<AgentOpenTelemetrySelfDiagnostics> logger,
        IOptions<Configuration.AgentObservabilityOptions> options,
        TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
        _logInterval = TimeSpan.FromSeconds(options.Value.SelfDiagnosticsLogIntervalSeconds);
        _gate = new object();
        _windows = new Dictionary<DiagnosticKey, WindowState>();
        _metrics = new SelfDiagnosticDispatcher(AgentSelfDiagnosticDispatchDiagnostics.Plane.Metrics, RecordMetrics);
        _logs = new SelfDiagnosticDispatcher(AgentSelfDiagnosticDispatchDiagnostics.Plane.Logs, record => LogDiagnostic(logger, record));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        FlushSuppressedSummaries();
        return Task.CompletedTask;
    }

    internal int Retained => (_metrics?.Retained ?? 0) + (_logs?.Retained ?? 0);
    internal Task DispatchCompletion => Task.WhenAll(_metrics?.Completion ?? Task.CompletedTask, _logs?.Completion ?? Task.CompletedTask);

    public override void Dispose()
    {
        _metrics?.Close();
        _logs?.Close();
        base.Dispose();
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (string.Equals(eventSource.Name, SdkEventSourceName, StringComparison.Ordinal) ||
            string.Equals(eventSource.Name, OtlpExporterEventSourceName, StringComparison.Ordinal))
        {
            EnableEvents(eventSource, EventLevel.Warning, EventKeywords.All);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData) =>
        ProcessEvent(eventData.EventSource.Name, eventData.EventId, eventData.Level, eventData.Payload);

    internal void ProcessEvent(
        string sourceName,
        int eventId,
        EventLevel level,
        IReadOnlyList<object?>? payload = null)
    {
        var logs = _logs;
        var timeProvider = _timeProvider;
        var gate = _gate;
        var windows = _windows;
        var key = new DiagnosticKey(sourceName, eventId);
        var metrics = _metrics;
        if (metrics is null || logs is null || timeProvider is null || gate is null || windows is null ||
            !KnownEvents.TryGetValue(key, out var descriptor))
        {
            return;
        }

        if (SelfDiagnosticDispatcher.CurrentDelivery is { } deliveryPlane)
        {
            AgentSelfDiagnosticDispatchDiagnostics.RejectRecursion(deliveryPlane);
            return;
        }

        var severity = level is EventLevel.Critical or EventLevel.Error ? "error" : "warning";
        var droppedCount = eventId == 32 && descriptor.SourceTag == "sdk" &&
            TryReadPositiveInt64(payload, index: 2, out var count) ? count : 0;
        var record = new SelfDiagnosticRecord(descriptor.SourceTag, eventId, descriptor.Kind, severity, descriptor.IsError, droppedCount);
        metrics.TryWrite(record);

        long occurrenceCount;
        long suppressedCount;
        var now = timeProvider.GetTimestamp();
        lock (gate)
        {
            if (!windows.TryGetValue(key, out var state))
            {
                windows.Add(key, new WindowState(now));
                occurrenceCount = 1;
                suppressedCount = 0;
            }
            else
            {
                var elapsed = now < state.LastLogTimestamp
                    ? _logInterval
                    : timeProvider.GetElapsedTime(state.LastLogTimestamp, now);
                if (elapsed < _logInterval)
                {
                    state.SuppressedSinceLastLog++;
                    return;
                }

                suppressedCount = state.SuppressedSinceLastLog;
                occurrenceCount = suppressedCount + 1;
                state.LastLogTimestamp = now;
                state.SuppressedSinceLastLog = 0;
            }
        }

        logs.TryWrite(record with { Occurrences = occurrenceCount, Suppressed = suppressedCount });
    }

    private void FlushSuppressedSummaries()
    {
        var logs = _logs;
        var gate = _gate;
        var windows = _windows;
        if (logs is null || gate is null || windows is null)
            return;

        List<(DiagnosticKey Key, DiagnosticDescriptor Descriptor, long Count)> summaries = [];
        lock (gate)
        {
            foreach (var pair in windows)
            {
                if (pair.Value.SuppressedSinceLastLog <= 0 ||
                    !KnownEvents.TryGetValue(pair.Key, out var descriptor))
                {
                    continue;
                }

                summaries.Add((pair.Key, descriptor, pair.Value.SuppressedSinceLastLog));
                pair.Value.SuppressedSinceLastLog = 0;
            }
        }

        foreach (var summary in summaries)
        {
            var severity = summary.Descriptor.IsError ? "error" : "warning";
            logs.TryWrite(new SelfDiagnosticRecord(summary.Descriptor.SourceTag, summary.Key.EventId,
                summary.Descriptor.Kind, severity, summary.Descriptor.IsError,
                Occurrences: summary.Count, Suppressed: summary.Count));
        }
    }

    private static void RecordMetrics(SelfDiagnosticRecord record)
    {
        var tags = new TagList
        {
            { "source", record.Source },
            { "event_id", record.EventId },
            { "kind", record.Kind },
            { "severity", record.Severity }
        };
        AgentDiagnostics.OpenTelemetrySelfDiagnosticEvents.Add(1, tags);
        if (record.DroppedItems > 0)
            AgentDiagnostics.OpenTelemetryDroppedItems.Add(record.DroppedItems, tags);
    }

    private static bool TryReadPositiveInt64(
        IReadOnlyList<object?>? payload,
        int index,
        out long value)
    {
        value = 0;
        if (payload is null || index < 0 || index >= payload.Count)
            return false;

        value = payload[index] switch
        {
            long longValue => longValue,
            int intValue => intValue,
            uint uintValue => uintValue,
            ulong ulongValue when ulongValue <= long.MaxValue => (long)ulongValue,
            _ => 0
        };
        return value > 0;
    }

    private static void LogDiagnostic(ILogger<AgentOpenTelemetrySelfDiagnostics> logger, SelfDiagnosticRecord record)
    {
        if (record.IsError)
        {
            logger.LogError(
                "OpenTelemetry self-diagnostic failure. source={Source} event_id={EventId} kind={Kind} " +
                "severity={Severity} occurrence_count={OccurrenceCount} suppressed_count={SuppressedCount}",
                record.Source, record.EventId, record.Kind, record.Severity, record.Occurrences, record.Suppressed);
        }
        else
        {
            logger.LogWarning(
                "OpenTelemetry self-diagnostic failure. source={Source} event_id={EventId} kind={Kind} " +
                "severity={Severity} occurrence_count={OccurrenceCount} suppressed_count={SuppressedCount}",
                record.Source, record.EventId, record.Kind, record.Severity, record.Occurrences, record.Suppressed);
        }
    }

    private static IReadOnlyDictionary<DiagnosticKey, DiagnosticDescriptor> CreateKnownEvents()
    {
        var events = new Dictionary<DiagnosticKey, DiagnosticDescriptor>();

        Add(SdkEventSourceName, "sdk", true, events,
            (4, "span_processor_exception"),
            (28, "tracer_provider_exception"),
            (34, "metric_reader_exception"),
            (35, "meter_provider_exception"));
        Add(SdkEventSourceName, "sdk", false, events,
            (16, "observable_callback_exception"),
            (32, "batch_queue_full_drop"),
            (36, "measurement_dropped"));

        Add(OtlpExporterEventSourceName, "otlp_exporter", true, events,
            (2, "collector_unreachable"),
            (4, "export_method_exception"),
            (12, "submit_exception"),
            (13, "retry_exception"),
            (14, "payload_too_large"),
            (15, "allocation_failure"),
            (17, "http_failure"),
            (20, "response_deserialization_failure"),
            (23, "export_failure"),
            (27, "mtls_material_load_failure"));
        Add(OtlpExporterEventSourceName, "otlp_exporter", false, events,
            (11, "invalid_configuration"),
            (16, "transient_http_failure"),
            (18, "unexpected_cancellation"),
            (19, "timeout"),
            (22, "grpc_status_warning"),
            (24, "retry_delay_parse_failure"),
            (25, "tag_array_truncation"));

        return events;
    }

    private static void Add(
        string sourceName,
        string sourceTag,
        bool isError,
        IDictionary<DiagnosticKey, DiagnosticDescriptor> events,
        params (int EventId, string Kind)[] descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            events.Add(
                new DiagnosticKey(sourceName, descriptor.EventId),
                new DiagnosticDescriptor(sourceTag, descriptor.Kind, isError));
        }
    }

    private readonly record struct DiagnosticKey(string SourceName, int EventId);

    private sealed record DiagnosticDescriptor(string SourceTag, string Kind, bool IsError);

    private sealed class WindowState(long lastLogTimestamp)
    {
        public long LastLogTimestamp { get; set; } = lastLogTimestamp;

        public long SuppressedSinceLastLog { get; set; }
    }
}
