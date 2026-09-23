using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using CodingAgent.Application.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

internal static class DiagnosticsStartupProbe
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private static readonly string[] Modes = ["healthy-sequential", "healthy-concurrent", "blocked-sequential", "blocked-concurrent", "poison-first", "poison-last", "cancelled", "deadline", "disabled-poison", "prewarmed"];

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || !Modes.Contains(args[1], StringComparer.Ordinal))
        {
            Console.Error.WriteLine("unsupported diagnostics startup probe invocation");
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
            Write(new { phase = "failure", code = "unexpected", type = error.GetType().Name, pid = Environment.ProcessId });
            return 66;
        }
    }

    private static async Task RunAsync(string mode)
    {
        using var release = new ManualResetEventSlim();
        using var listener = new MeterListener();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = 0;
        var armed = false;
        var shouldBlock = mode.StartsWith("blocked-", StringComparison.Ordinal) || mode is "cancelled" or "deadline";
        var shouldThrow = mode.StartsWith("poison-", StringComparison.Ordinal) || mode == "disabled-poison";
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Meter.Name != AgentDiagnostics.SourceName) return;
            Interlocked.Increment(ref published);
            if (!Volatile.Read(ref armed)) return;
            if (mode == "poison-last" && instrument.Name != AgentDiagnostics.SqlProjectLockTerminalAbortCompletionMetricName) return;
            if (!entered.TrySetResult()) return;
            if (shouldBlock) release.Wait();
            if (shouldThrow) throw new InvalidOperationException("private initializer secret");
        };
        if (mode == "prewarmed") TouchDiagnostics();
        listener.Start();
        Require(published == 0, "prewarmed-instruments");
        var operation = AgentDiagnosticsStartupService.ProcessInitialization;
        Require(operation.Attempts == 0 && operation.Retained == 0, "prewarmed-operation");
        Volatile.Write(ref armed, true);
        Write(new { phase = "cold", published, pid = Environment.ProcessId });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Testing" });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentObservability:Enabled"] = mode == "disabled-poison" ? "false" : "true",
            ["AgentObservability:Otlp:Enabled"] = "false",
            ["AgentObservability:ServiceInstanceId"] = "diagnostics-startup-probe"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.Configure<HostOptions>(options => options.ServicesStartConcurrently = mode.EndsWith("concurrent", StringComparison.Ordinal) || mode is "poison-last" or "disabled-poison");
        builder.Services.AddAgentObservability(builder.Configuration, builder.Environment);
        var workload = new Workload();
        builder.Services.AddSingleton<IHostedService>(workload);
        var app = builder.Build();
        app.MapGet("/health/live", () => Results.Text("healthy"));
        var started = false;
        using var startedRegistration = app.Lifetime.ApplicationStarted.Register(() => Volatile.Write(ref started, true));
        using var cancellation = new CancellationTokenSource();
        try
        {
            var startup = app.StartAsync(cancellation.Token);
            await Task.WhenAny(startup, entered.Task).WaitAsync(Deadline);
            if (!entered.Task.IsCompleted)
            {
                await startup.WaitAsync(Deadline);
                Require(workload.Starts == 1 && started && Addresses(app).Count == 1, "unexpected-prebarrier-failure");
                Write(new { phase = "bypassed", workloadStarts = workload.Starts, applicationStarted = started, addresses = Addresses(app).Count, attempts = operation.Attempts, pid = Environment.ProcessId });
            }
            Require(entered.Task.IsCompleted, "startup-barrier-missing");
            if (shouldBlock)
            {
                Require(!startup.IsCompleted && workload.Starts == 0 && !Volatile.Read(ref started) && Addresses(app).Count == 0, "workload-started-before-initialization");
                Require(operation.Attempts == 1 && operation.Retained == 1 && !operation.Completion.IsCompleted, "physical-retention-missing");
                Write(new { phase = "blocked", workloadStarts = workload.Starts, addresses = Addresses(app).Count, applicationStarted = started, retained = operation.Retained, attempts = operation.Attempts, pid = Environment.ProcessId });
                var control = await Console.In.ReadLineAsync().WaitAsync(Deadline);
                Require(control == (mode == "cancelled" ? "cancel" : mode == "deadline" ? "wait" : "release"), "control-required");
                if (mode == "cancelled") cancellation.Cancel();
                else if (mode != "deadline") release.Set();
            }
            if (shouldThrow || mode is "cancelled" or "deadline")
            {
                await RequireFailureAsync(startup, mode);
                Require(workload.Starts == 0 && !started && Addresses(app).Count == 0, "failed-host-started");
                var retainedBeforeRelease = operation.Retained;
                Require(retainedBeforeRelease == (shouldBlock ? 1 : 0), "failure-released-active-callback");
                Write(new { phase = "rejected", reason = shouldThrow ? "poisoned" : mode, workloadStarts = workload.Starts, addresses = Addresses(app).Count, applicationStarted = started, retained = retainedBeforeRelease, attempts = operation.Attempts, published, pid = Environment.ProcessId });
                release.Set();
                var initialized = await operation.Completion.WaitAsync(Deadline);
                Require(initialized == !shouldThrow && operation.Retained == 0, "unexpected-initializer-outcome");
                var barrier = app.Services.GetRequiredService<AgentDiagnosticsStartupService>();
                var original = barrier.StartingAsync(CancellationToken.None);
                Require(ReferenceEquals(original, barrier.StartAsync(CancellationToken.None)), "startup-redispatched");
                await RequireFailureAsync(original, mode);
                Require(operation.Attempts == 1 && workload.Starts == 0, "late-completion-resurrected-host");
                Write(new { phase = "settled", initialized, retained = operation.Retained, attempts = operation.Attempts, originalFailurePreserved = true, pid = Environment.ProcessId });
            }
            else
            {
                await startup.WaitAsync(Deadline);
                Require(await operation.Completion.WaitAsync(Deadline) && operation.Attempts == 1 && operation.Retained == 0, "initializer-not-complete");
                Require(TouchDiagnostics() && workload.Starts == 1 && started && Addresses(app).Count == 1, "host-not-started");
                var address = Addresses(app).Single();
                Require(address.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "non-loopback-address");
                using var client = new HttpClient { Timeout = Deadline };
                using var response = await client.GetAsync(address + "/health/live");
                Require((int)response.StatusCode == 200 && await response.Content.ReadAsStringAsync() == "healthy", "loopback-health-failed");
                Write(new { phase = "started", workloadStarts = workload.Starts, applicationStarted = started, addresses = Addresses(app).Count, httpStatus = (int)response.StatusCode, retained = operation.Retained, attempts = operation.Attempts, initialized = true, pid = Environment.ProcessId });
            }
        }
        finally
        {
            release.Set();
            if (operation.Attempts != 0) await operation.Completion.WaitAsync(Deadline);
            Require(operation.Retained == 0 && operation.TryJoinWorker(Deadline), "worker-not-joined");
            await app.StopAsync().WaitAsync(Deadline);
            await app.DisposeAsync().AsTask().WaitAsync(Deadline);
            Write(new { phase = "cleanup", retained = operation.Retained, workerJoined = true, hostDisposed = true, pid = Environment.ProcessId });
        }
    }

    private static async Task RequireFailureAsync(Task startup, string mode)
    {
        try
        {
            await startup.WaitAsync(Deadline);
        }
        catch (OperationCanceledException) when (mode == "cancelled") { return; }
        catch (InvalidOperationException error) when (mode != "cancelled")
        {
            Require(error.InnerException is null, "observer-exception-retained");
            Require(error.Message == (mode == "deadline" ? AgentDiagnosticsStartupService.TimeoutMessage : AgentDiagnosticsStartupService.FailureMessage), "unsafe-startup-error");
            return;
        }
        throw new ProbeFailure("startup-was-not-rejected");
    }

    private static ICollection<string> Addresses(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TouchDiagnostics()
    {
        RuntimeHelpers.RunClassConstructor(typeof(AgentDiagnostics).TypeHandle);
        return AgentDiagnostics.InstrumentsInitialized;
    }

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
