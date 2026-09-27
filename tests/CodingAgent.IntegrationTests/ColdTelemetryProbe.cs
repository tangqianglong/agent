using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using CodingAgent.Application.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using Plane = CodingAgent.Application.Observability.AgentSelfDiagnosticDispatchDiagnostics.Plane;

namespace CodingAgent.IntegrationTests;

// Test-only executable entry point, not an application command or production startup hook.
internal static class ColdTelemetryProbe
{
    private const int EventCount = 128;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == SqlServerDurableOperationProcessProbe.Switch)
            return await SqlServerDurableOperationProcessProbe.RunAsync(args);

        if (args.Length > 0 && args[0] == "--worker-startup-process-probe")
            return await WorkerStartupProcessProbe.RunAsync(args);

        if (args.Length > 0 && args[0] == "--sql-terminal-abort-telemetry-probe")
            return await SqlServerTerminalAbortTelemetryTests.RunColdProbeAsync(args);

        if (args.Length > 0 && args[0] == "--operator-revocation-disposal-probe")
            return await OperatorRevocationDisposalTests.RunProbeAsync(args);

        if (args.Length > 0 && args[0] == "--operator-revocation-telemetry-probe")
            return await OperatorRevocationTelemetryProbe.RunAsync(args);

        if (args.Length > 0 && args[0] == "--otlp-client-identity-probe")
            return await OtlpClientIdentityProbe.RunAsync(args);

        if (args.Length > 0 && args[0] == "--self-diagnostics-startup-probe")
            return await SelfDiagnosticsStartupProbe.Main(args);

        if (args.Length > 0 && args[0] == "--process-metrics-startup-probe")
            return await ProcessMetricsStartupProbe.Main(args);

        if (args.Length > 0 && args[0] == "--diagnostics-startup-probe")
            return await DiagnosticsStartupProbe.Main(args);

        if (args.Length != 2 || args[0] != "--cold-telemetry-probe" ||
            args[1] is not ("blocked-publication" or "throwing-publication" or "prewarmed-control"))
        {
            Console.Error.WriteLine("unsupported cold telemetry probe invocation");
            return 64;
        }

        try
        {
            await RunAsync(args[1]);
            return 0;
        }
        catch (ProbeFailure error)
        {
            Write(new { phase = "failure", code = error.Code, pid = Environment.ProcessId });
            return 65;
        }
        catch (Exception error)
        {
            // Never disclose exception messages, payloads, configuration or inherited environment.
            Write(new { phase = "failure", code = "unexpected", type = error.GetType().Name, pid = Environment.ProcessId });
            return 66;
        }
    }

    private static async Task RunAsync(string scenario)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var listener = new MeterListener();
        var published = 0;
        var armed = 0;
        long eventMeasurements = 0;
        long droppedItemMeasurements = 0;
        listener.InstrumentPublished = (instrument, owner) =>
        {
            // Constants only: touching a static field here would invalidate the cold-process proof.
            if (instrument.Meter.Name != AgentDiagnostics.SourceName) return;
            Interlocked.Increment(ref published);
            if (Volatile.Read(ref armed) == 0) return;
            if (!entered.IsSet)
            {
                entered.Set();
                if (scenario == "throwing-publication") throw new InvalidOperationException("probe fault");
                release.Wait();
            }
            if (instrument.Name is AgentDiagnostics.OpenTelemetrySelfDiagnosticEventMetricName or
                AgentDiagnostics.OpenTelemetryDroppedItemMetricName)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == AgentDiagnostics.OpenTelemetrySelfDiagnosticEventMetricName)
                Interlocked.Add(ref eventMeasurements, value);
            if (instrument.Name == AgentDiagnostics.OpenTelemetryDroppedItemMetricName)
                Interlocked.Add(ref droppedItemMeasurements, value);
        });

        if (scenario == "prewarmed-control") TouchAgentDiagnostics();
        listener.Start(); // Existing instruments would be replayed synchronously by Start.
        Require(published == 0, "prewarmed-instruments");
        Require(AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics) == default, "prewarmed-metrics-state");
        Require(AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Logs) == default, "prewarmed-logs-state");
        Volatile.Write(ref armed, 1);
        Write(new { phase = "cold", scenario, pid = Environment.ProcessId, coldPublications = published });
        var logger = new ProbeLogger();
        var diagnostics = new AgentOpenTelemetrySelfDiagnostics(logger,
            Options.Create(new AgentObservabilityOptions { SelfDiagnosticsLogIntervalSeconds = 3600 }), TimeProvider.System);
        try
        {
            EmitSdkDrop(); // Actual SDK singleton event 32, not a synthetic same-named EventSource.
            Require(entered.Wait(Deadline), "publication-never-entered");
            WaitUntil(() => Volatile.Read(ref logger.Calls) == 1, "independent-log-not-delivered");
            if (scenario == "throwing-publication")
            {
                await VerifyPoisonedAsync(diagnostics, logger, () => Volatile.Read(ref published));
                return;
            }

            for (var index = 1; index < EventCount; index++) EmitSdkDrop();
            var full = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics);
            Require(full.Retained == 64 && full.Active == 1 && full.Dropped == 64, "cold-capacity-accounting");
            Require(full.Faulted == 0 && full.Delivered == 0, "premature-settlement");
            await diagnostics.StopAsync(CancellationToken.None).WaitAsync(Deadline);
            WaitUntil(() => AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Logs).Retained == 0 &&
                Volatile.Read(ref logger.Calls) == 2, "summary-not-delivered");
            diagnostics.Dispose();
            var closed = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics);
            Require(closed.Retained == 1 && closed.Active == 1 && closed.Dropped == 127, "cold-close-accounting");
            Require(!diagnostics.DispatchCompletion.IsCompleted, "active-callback-reclaimed");
            EmitSdkDrop();
            Require(AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics) == closed, "event-after-dispose");
            Write(new
            {
                phase = "blocked",
                pid = Environment.ProcessId,
                sdkEvents = EventCount,
                retainedAtCapacity = full.Retained,
                retainedAfterClose = closed.Retained,
                activeAfterClose = closed.Active,
                discardedOrRejected = closed.Dropped,
                independentLogs = Volatile.Read(ref logger.Calls),
                completionPending = true
            });
            var control = await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Require(control == "release", "release-required");
            release.Set();
            await diagnostics.DispatchCompletion.WaitAsync(Deadline);
            var settled = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics);
            Require(settled.Retained == 0 && settled.Active == 0 && settled.Delivered == 1 &&
                settled.Faulted == 0 && settled.Dropped == 127, "recovery-accounting");
            Require(eventMeasurements == 1 && droppedItemMeasurements == 7, "recovery-measurements");
            Write(new
            {
                phase = "settled",
                pid = Environment.ProcessId,
                retained = settled.Retained,
                active = settled.Active,
                delivered = settled.Delivered,
                faulted = settled.Faulted,
                discardedOrRejected = settled.Dropped,
                eventMeasurements,
                droppedItemMeasurements,
                requiresProcessReplacement = false
            });
        }
        finally
        {
            // Release first even after failed assertions/EOF/timeouts, then join the real consumer.
            release.Set();
            diagnostics.Dispose();
            await diagnostics.DispatchCompletion.WaitAsync(Deadline);
            var metrics = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics);
            var logs = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Logs);
            Require(metrics.Retained == 0 && metrics.Active == 0 && logs.Retained == 0 && logs.Active == 0,
                "cleanup-still-retained");
            Write(new { phase = "cleanup", pid = Environment.ProcessId, retained = 0, active = 0, consumerJoined = true });
        }
    }

    private static async Task VerifyPoisonedAsync(AgentOpenTelemetrySelfDiagnostics diagnostics,
        ProbeLogger logger, Func<int> published)
    {
        WaitUntil(() => AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics).Retained == 0, "first-fault-not-settled");
        Require(AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics).Faulted == 1, "first-fault-not-counted");
        for (var index = 0; index < 2; index++)
        {
            EmitSdkDrop();
            WaitUntil(() => AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics).Retained == 0, "subsequent-fault-not-settled");
        }
        Require(IsAgentDiagnosticsPoisoned(), "poison-not-observed");
        Require(published() == 1, "unexpected-initializer-retry");
        await diagnostics.StopAsync(CancellationToken.None).WaitAsync(Deadline);
        WaitUntil(() => Volatile.Read(ref logger.Calls) == 2, "poison-summary-not-delivered");
        diagnostics.Dispose();
        await diagnostics.DispatchCompletion.WaitAsync(Deadline);
        var state = AgentSelfDiagnosticDispatchDiagnostics.Read(Plane.Metrics);
        Require(state.Retained == 0 && state.Active == 0 && state.Faulted == 3 &&
            state.Delivered == 0 && state.Dropped == 0, "poison-accounting");
        Write(new
        {
            phase = "poisoned",
            pid = Environment.ProcessId,
            retained = state.Retained,
            active = state.Active,
            faulted = state.Faulted,
            delivered = state.Delivered,
            publicationAttempts = published(),
            independentLogs = Volatile.Read(ref logger.Calls),
            requiresProcessReplacement = true
        });
    }

    // Keep static-field access out of the arming method, including its JIT initialization boundary.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TouchAgentDiagnostics() => GC.KeepAlive(AgentDiagnostics.Meter);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAgentDiagnosticsPoisoned()
    {
        try { TouchAgentDiagnostics(); return false; }
        catch (TypeInitializationException) { return true; }
    }

    private static void EmitSdkDrop()
    {
        var type = typeof(Sdk).Assembly.GetType("OpenTelemetry.Internal.OpenTelemetrySdkEventSource", throwOnError: true)!;
        var instance = type.GetField("Log", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null);
        type.GetMethod("ExistsDroppedExportProcessorItems", BindingFlags.Public | BindingFlags.Instance)!
            .Invoke(instance, ["processor-secret", "exporter-secret", 7L]);
    }

    private static void WaitUntil(Func<bool> condition, string code) => Require(SpinWait.SpinUntil(condition, Deadline), code);
    private static void Require(bool condition, string code) { if (!condition) throw new ProbeFailure(code); }
    private static void Write(object value) { Console.WriteLine(JsonSerializer.Serialize(value)); Console.Out.Flush(); }
    private sealed class ProbeFailure(string code) : Exception { internal string Code => code; }

    private sealed class ProbeLogger : ILogger<AgentOpenTelemetrySelfDiagnostics>
    {
        internal int Calls;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            Require(!text.Contains("secret", StringComparison.Ordinal) && exception is null, "payload-disclosed");
            Interlocked.Increment(ref Calls);
        }
    }
}
