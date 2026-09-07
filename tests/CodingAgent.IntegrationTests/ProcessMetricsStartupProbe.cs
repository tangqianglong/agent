using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace CodingAgent.IntegrationTests;

internal static class ProcessMetricsStartupProbe
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private static readonly string[] Modes = ["healthy-sequential", "healthy-concurrent", "blocked-sequential", "blocked-concurrent", "throw-first", "throw-last", "cancelled", "deadline", "cleanup-blocked", "cleanup-throws", "disabled", "dispose-throws", "preexisting"];

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || !Modes.Contains(args[1], StringComparer.Ordinal))
        {
            Console.Error.WriteLine("unsupported process metrics startup probe invocation");
            return 64;
        }
        try { await RunAsync(args[1]); return 0; }
        catch (ProbeFailure error) { Write(new { phase = "failure", code = error.Code, pid = Environment.ProcessId }); return 65; }
        catch (Exception error) { Write(new { phase = "failure", code = "unexpected", type = error.GetType().Name, pid = Environment.ProcessId }); return 66; }
    }

    private static async Task RunAsync(string mode)
    {
        using var release = new ManualResetEventSlim();
        using var listener = new MeterListener();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = 0;
        var completed = 0;
        var contextLeaks = 0;
        var cleanupFaults = 0;
        AgentProcessMetrics? metrics = null;
        SafeProcessHandle? processHandle = null;
        var ambient = new AsyncLocal<string?> { Value = "private context" };
        using var activity = new Activity("process metric startup caller").Start();
        var shouldBlock = mode.StartsWith("blocked-", StringComparison.Ordinal) || mode is "cancelled" or "deadline";
        var shouldThrow = mode.StartsWith("throw-", StringComparison.Ordinal) || mode.StartsWith("cleanup-", StringComparison.Ordinal);
        var lastMetric = OperatingSystem.IsWindows() ? AgentProcessMetrics.HandleCountMetricName : AgentProcessMetrics.ThreadCountMetricName;
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name != AgentProcessMetrics.MeterName) return;
            Interlocked.Increment(ref published);
            current.EnableMeasurementEvents(instrument);
            if (metrics is not null) processHandle ??= ProcessResource(metrics)!.SafeHandle;
            if (ambient.Value is not null || Activity.Current is not null || Thread.CurrentThread.IsThreadPoolThread)
                Interlocked.Increment(ref contextLeaks);
            if (mode == "throw-last" && instrument.Name != lastMetric) return;
            if (!entered.TrySetResult()) return;
            if (shouldBlock) release.Wait();
            if (shouldThrow) throw new InvalidOperationException("private publication secret");
        };
        listener.MeasurementsCompleted = (instrument, _) =>
        {
            if (instrument.Meter.Name != AgentProcessMetrics.MeterName) return;
            Interlocked.Increment(ref completed);
            if (mode == "cleanup-blocked") { cleanupEntered.TrySetResult(); release.Wait(); }
            if (mode is "cleanup-throws" or "dispose-throws" && Interlocked.Increment(ref cleanupFaults) == 1)
                throw new InvalidOperationException("private cleanup secret");
        };
        using var preexisting = mode == "preexisting" ? new Meter(AgentProcessMetrics.MeterName) : null;
        _ = preexisting?.CreateObservableGauge("preexisting.control", () => 1);
        listener.Start();
        Require(published == 0, "preexisting-process-metrics");
        Write(new { phase = "cold", published, pid = Environment.ProcessId });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Testing" });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{AgentObservabilityOptions.SectionName}:Enabled"] = mode == "disabled" ? "false" : "true",
            [$"{AgentObservabilityOptions.SectionName}:Otlp:Enabled"] = "false",
            [$"{AgentObservabilityOptions.SectionName}:ServiceInstanceId"] = "process-metrics-startup-probe"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.Configure<HostOptions>(options => options.ServicesStartConcurrently = mode.EndsWith("concurrent", StringComparison.Ordinal) || mode is "throw-last" or "cleanup-blocked");
        builder.Services.AddAgentObservability(builder.Configuration, builder.Environment);
        var workload = new Workload();
        builder.Services.AddSingleton<IHostedService>(workload);
        var app = builder.Build();
        app.MapGet("/health/live", () => Results.Text("healthy"));
        var started = false;
        using var startedRegistration = app.Lifetime.ApplicationStarted.Register(() => Volatile.Write(ref started, true));
        using var cancellation = new CancellationTokenSource();
        AgentDiagnosticsInitialization? operation = null;
        var appDisposed = false;
        try
        {
            try { metrics = app.Services.GetService<AgentProcessMetrics>(); }
            catch (Exception)
            {
                Write(new { phase = "constructor-fault", published, completed, workloadStarts = workload.Starts, pid = Environment.ProcessId });
                throw new ProbeFailure("publication-in-constructor");
            }
            Require(published == 0, "constructor-published-metrics");
            if (mode == "disabled") Require(metrics is null, "disabled-process-service-created");
            else
            {
                Require(metrics is not null, "process-service-missing");
                operation = Initialization(metrics!);
                Require(operation.Attempts == 0 && ProcessResource(metrics!) is null, "constructor-allocated-resources");
            }
            Write(new { phase = "constructed", published, attempts = operation?.Attempts ?? 0, processResource = metrics is not null && ProcessResource(metrics) is not null, pid = Environment.ProcessId });
            var startup = app.StartAsync(cancellation.Token);
            if (shouldBlock || mode == "cleanup-blocked")
            {
                await (mode == "cleanup-blocked" ? cleanupEntered.Task : entered.Task).WaitAsync(Deadline);
                Require(!startup.IsCompleted && workload.Starts == 0 && !started && Addresses(app).Count == 0, "workload-started-before-publication");
                Require(operation!.Retained == 1 && operation.Attempts == 1 && !operation.Completion.IsCompleted, "callback-retention-missing");
                processHandle = ProcessResource(metrics!)!.SafeHandle;
                Require(!processHandle.IsClosed, "process-released-before-callback-return");
                Write(new { phase = "blocked", cleanup = mode == "cleanup-blocked", retained = operation.Retained, attempts = operation.Attempts, workloadStarts = workload.Starts, addresses = Addresses(app).Count, applicationStarted = started, processHandleClosed = processHandle!.IsClosed, pid = Environment.ProcessId });
                var control = await Console.In.ReadLineAsync().WaitAsync(Deadline);
                Require(control == (mode == "cancelled" ? "cancel" : mode is "deadline" or "cleanup-blocked" ? "wait" : "release"), "control-required");
                if (mode == "cancelled") cancellation.Cancel();
                else if (mode is not ("deadline" or "cleanup-blocked")) release.Set();
            }
            if (shouldThrow || mode is "cancelled" or "deadline")
            {
                await RequireFailureAsync(startup, mode);
                Require(workload.Starts == 0 && !started && Addresses(app).Count == 0, "failed-host-started");
                var original = ((IHostedLifecycleService)(object)metrics!).StartingAsync(CancellationToken.None);
                Write(new { phase = "rejected", reason = mode, retained = operation!.Retained, attempts = operation.Attempts, workloadStarts = workload.Starts, addresses = Addresses(app).Count, applicationStarted = started, published, completed, pid = Environment.ProcessId });
                if (shouldBlock || mode == "cleanup-blocked")
                {
                    await app.StopAsync().WaitAsync(Deadline);
                    await app.DisposeAsync().AsTask().WaitAsync(Deadline);
                    appDisposed = true;
                    Require(operation.Retained == 1 && !operation.Completion.IsCompleted && !processHandle!.IsClosed, "dispose-released-active-initializer");
                    Write(new { phase = "deferred-dispose", retained = operation.Retained, processHandleClosed = processHandle!.IsClosed, pid = Environment.ProcessId });
                }
                release.Set();
                Require(!await operation.Completion.WaitAsync(Deadline) && operation.TryJoinWorker(Deadline), "abandoned-initializer-succeeded");
                Require(ProcessResource(metrics!) is null && (processHandle is null || processHandle.IsClosed), "process-resource-leaked");
                Require(ReferenceEquals(original, ((IHostedLifecycleService)(object)metrics!).StartingAsync(CancellationToken.None)), "original-startup-task-replaced");
                await RequireFailureAsync(original, mode);
                Require(completed == published, "partial-meter-not-disposed");
                Write(new { phase = "settled", retained = operation.Retained, attempts = operation.Attempts, published, completed, initialized = false, processResource = ProcessResource(metrics!) is not null, processHandleClosed = processHandle?.IsClosed ?? true, originalFailurePreserved = true, pid = Environment.ProcessId });
            }
            else
            {
                await startup.WaitAsync(Deadline);
                Require(workload.Starts == 1 && started && Addresses(app).Count == 1, "host-not-started");
                if (operation is not null)
                {
                    Require(await operation.Completion.WaitAsync(Deadline) && operation.TryJoinWorker(Deadline), "initializer-not-complete");
                    processHandle = ProcessResource(metrics!)!.SafeHandle;
                    Require(!processHandle.IsClosed && published == (OperatingSystem.IsWindows() ? 4 : 3), "process-metrics-incomplete");
                }
                var address = Addresses(app).Single();
                Require(address.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "non-loopback-address");
                using var client = new HttpClient { Timeout = Deadline };
                using var response = await client.GetAsync(address + "/health/live");
                Require((int)response.StatusCode == 200 && await response.Content.ReadAsStringAsync() == "healthy", "loopback-health-failed");
                Write(new { phase = "started", workloadStarts = workload.Starts, applicationStarted = started, addresses = Addresses(app).Count, httpStatus = (int)response.StatusCode, published, attempts = operation?.Attempts ?? 0, pid = Environment.ProcessId });
            }
            if (mode == "dispose-throws")
            {
                var threw = false;
                try { metrics!.Dispose(); }
                catch (InvalidOperationException error) { threw = error.Message == "private cleanup secret"; }
                Require(threw && processHandle!.IsClosed && ProcessResource(metrics!) is null, "throwing-disposal-leaked-process");
                Write(new { phase = "dispose-fault", processHandleClosed = processHandle!.IsClosed, processResource = ProcessResource(metrics!) is not null, completed, published, pid = Environment.ProcessId });
            }
            Require(contextLeaks == 0, "initialization-context-leak");
        }
        finally
        {
            release.Set();
            if (operation is not null && operation.Attempts != 0)
            {
                await operation.Completion.WaitAsync(Deadline);
                Require(operation.TryJoinWorker(Deadline), "worker-not-joined");
            }
            if (!appDisposed)
            {
                await app.StopAsync().WaitAsync(Deadline);
                await app.DisposeAsync().AsTask().WaitAsync(Deadline);
            }
            Require(processHandle is null || processHandle.IsClosed, "native-handle-not-closed");
            Write(new { phase = "cleanup", retained = operation?.Retained ?? 0, workerJoined = true, hostDisposed = true, published, completed, processHandleClosed = processHandle?.IsClosed ?? true, pid = Environment.ProcessId });
        }
    }

    internal static AgentDiagnosticsInitialization Initialization(AgentProcessMetrics metrics) => (AgentDiagnosticsInitialization)typeof(AgentProcessMetrics).GetField("_initialization", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(metrics)!;
    internal static Process? ProcessResource(AgentProcessMetrics metrics) => (Process?)typeof(AgentProcessMetrics).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(metrics);
    private static async Task RequireFailureAsync(Task startup, string mode)
    {
        try { await startup.WaitAsync(Deadline); }
        catch (OperationCanceledException) when (mode == "cancelled") { return; }
        catch (InvalidOperationException error) when (mode != "cancelled")
        {
            Require(error.InnerException is null, "observer-exception-retained");
            Require(error.Message == (mode is "deadline" or "cleanup-blocked" ? AgentDiagnosticsStartupService.TimeoutMessage : AgentDiagnosticsStartupService.FailureMessage), "unsafe-startup-error");
            return;
        }
        throw new ProbeFailure("startup-was-not-rejected");
    }
    private static ICollection<string> Addresses(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
    private static void Require(bool value, string code) { if (!value) throw new ProbeFailure(code); }
    private static void Write(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
    private sealed class ProbeFailure(string code) : Exception { internal string Code { get; } = code; }
    private sealed class Workload : IHostedService
    {
        private int _starts;
        internal int Starts => Volatile.Read(ref _starts);
        public Task StartAsync(CancellationToken cancellationToken) { Interlocked.Increment(ref _starts); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
