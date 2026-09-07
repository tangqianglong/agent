using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;

namespace CodingAgent.IntegrationTests;

internal static class SelfDiagnosticsStartupProbe
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly string[] Modes = ["healthy-sequential", "healthy-concurrent", "blocked-sequential", "blocked-concurrent", "cancelled", "deadline", "dispose-pending", "disabled"];

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || !Modes.Contains(args[1], StringComparer.Ordinal))
        {
            Console.Error.WriteLine("unsupported self diagnostics startup probe invocation");
            return 64;
        }
        try { await RunAsync(args[1]); return 0; }
        catch (ProbeFailure error) { Write(new { phase = "failure", code = error.Code, pid = Environment.ProcessId }); return 65; }
        catch (Exception error) { Write(new { phase = "failure", code = "unexpected", type = error.GetType().Name, pid = Environment.ProcessId }); return 66; }
    }

    private static async Task RunAsync(string mode)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Testing" });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{AgentObservabilityOptions.SectionName}:Enabled"] = (mode != "disabled").ToString(),
            [$"{AgentObservabilityOptions.SectionName}:Otlp:Enabled"] = "false"
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.Configure<HostOptions>(options => options.ServicesStartConcurrently = mode.EndsWith("concurrent", StringComparison.Ordinal));
        builder.Services.AddAgentObservability(builder.Configuration, builder.Environment);
        var workload = new Workload();
        builder.Services.AddSingleton<IHostedService>(workload);
        var app = builder.Build();
        app.MapGet("/startup-proof", () => "ready");
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sdkType = typeof(Sdk).Assembly.GetType("OpenTelemetry.Internal.OpenTelemetrySdkEventSource", throwOnError: true)!;
        var source = (EventSource)sdkType.GetField("Log", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
        Require(source.Name == "OpenTelemetry-Sdk" && !source.IsEnabled(), "preexisting-self-diagnostic-listener");
        var shouldBlock = mode.StartsWith("blocked-", StringComparison.Ordinal) || mode is "cancelled" or "deadline" or "dispose-pending";
        var ambient = new AsyncLocal<string?> { Value = "private startup context" };
        using var activity = new Activity("self diagnostics startup caller").Start();
        var commands = 0;
        var contextLeaks = 0;
        EventHandler<EventCommandEventArgs> callback = (_, args) =>
        {
            if (args.Command != EventCommand.Enable) return;
            Interlocked.Increment(ref commands);
            if (ambient.Value is not null || Activity.Current is not null || Thread.CurrentThread.IsThreadPoolThread)
                Interlocked.Increment(ref contextLeaks);
            entered.TrySetResult();
            if (shouldBlock) release.Wait();
        };
        source.EventCommandExecuted += callback;
        Task<IHostedService[]>? resolution = null;
        Task? starting = null;
        object? owner = null;
        var applicationStarted = false;
        using var registration = app.Lifetime.ApplicationStarted.Register(() => applicationStarted = true);
        try
        {
            Write(new { phase = "cold", source = source.Name, commands, pid = Environment.ProcessId });
            resolution = Task.Run(() => app.Services.GetServices<IHostedService>().ToArray());
            try { await resolution.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { throw new ProbeFailure("event-listener-constructor-escaped-startup-barrier"); }
            Require(commands == 0, "constructor-executed-subscription");
            owner = resolution.Result.SingleOrDefault(service => service.GetType().Name == "AgentSelfDiagnosticsStartupService");
            Require((owner is not null) == (mode != "disabled"), "production-registration");
            if (owner is not null) Require(Read<int>(owner, "Attempts") == 0 && Read<int>(owner, "Retained") == 0, "constructor-started-worker");
            Write(new { phase = "constructed", commands, workloadStarts = workload.Starts, applicationStarted, pid = Environment.ProcessId });
            starting = Task.Run(async () => await app.StartAsync(cancellation.Token));
            if (shouldBlock)
            {
                await entered.Task.WaitAsync(Limit);
                Require(!starting.IsCompleted && workload.Starts == 0 && !applicationStarted, "workload-before-subscription");
                Require(Read<int>(owner!, "Attempts") == 1 && Read<int>(owner!, "Retained") == 1, "retention-before-return");
                Require(!Read<bool>(owner!, "ListenerOwned"), "partial-listener-published");
                Write(new { phase = "blocked", retained = 1, attempts = 1, workloadStarts = workload.Starts, applicationStarted, pid = Environment.ProcessId });
                if (mode == "cancelled") cancellation.Cancel();
                else if (mode == "dispose-pending") ((IDisposable)owner!).Dispose();
                if (mode != "deadline" && mode != "cancelled") release.Set();
            }
            var rejected = mode is "cancelled" or "deadline" or "dispose-pending";
            if (rejected)
            {
                Exception? failure = null;
                try { await starting.WaitAsync(Limit); } catch (Exception error) { failure = error; }
                Require(failure is not null && failure is not TimeoutException, "startup-not-rejected");
                Require(workload.Starts == 0 && !applicationStarted, "rejected-host-started");
                if (mode != "dispose-pending") Require(Read<int>(owner!, "Retained") == 1, "timeout-released-physical-callback");
                var barrier = (IHostedLifecycleService)owner!;
                var original = barrier.StartingAsync(CancellationToken.None);
                Require(ReferenceEquals(original, barrier.StartingAsync(CancellationToken.None)), "repeated-start-replaced-task");
                try { await original; throw new ProbeFailure("rejected-host-resurrected"); } catch (ProbeFailure) { throw; } catch (Exception) { }
                Write(new { phase = "rejected", mode, attempts = Read<int>(owner!, "Attempts"), retained = Read<int>(owner!, "Retained"), workloadStarts = workload.Starts, applicationStarted, pid = Environment.ProcessId });
                release.Set();
            }
            else
            {
                await starting.WaitAsync(Limit);
                Require(workload.Starts == 1 && applicationStarted, "healthy-workload-missing");
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var client = new HttpClient { Timeout = Limit };
                Require(await client.GetStringAsync(address + "/startup-proof") == "ready", "kestrel-unreachable");
                Require(mode == "disabled" ? commands == 0 : commands >= 1 && Read<bool>(owner!, "ListenerOwned"), "subscription-outcome");
                Write(new { phase = "healthy", mode, commands, workloadStarts = workload.Starts, applicationStarted, httpProbe = true, pid = Environment.ProcessId });
                await app.StopAsync().WaitAsync(Limit);
            }
            if (owner is not null)
            {
                await Read<Task>(owner, "Completion").WaitAsync(Limit);
                Require(Read<int>(owner, "Attempts") == 1 && Read<int>(owner, "Retained") == 0, "physical-retention-leaked");
                Require((bool)owner.GetType().GetMethod("TryJoinWorker", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, [Limit])!, "worker-not-joined");
                if (rejected) Require(!Read<bool>(owner, "ListenerOwned"), "late-listener-published");
            }
            Require(contextLeaks == 0, "caller-context-in-command-callback");
        }
        finally
        {
            release.Set();
            if (resolution is not null) await resolution.WaitAsync(Limit);
            if (starting is not null) { try { await starting.WaitAsync(Limit); } catch (Exception) { } }
            await app.DisposeAsync().AsTask().WaitAsync(Limit);
            source.EventCommandExecuted -= callback;
        }
        Require(!source.IsEnabled(), "listener-leaked-after-dispose");
        Require(owner is null || !Read<bool>(owner, "ListenerOwned"), "owner-not-released");
        Write(new { phase = "cleanup", retained = owner is null ? 0 : Read<int>(owner, "Retained"), sourceDisabled = !source.IsEnabled(), contextLeaks, hostDisposed = true, pid = Environment.ProcessId });
    }

    private static T Read<T>(object value, string property) => (T)value.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!;
    private static void Require(bool condition, string code) { if (!condition) throw new ProbeFailure(code); }
    private static void Write(object value) { Console.WriteLine(JsonSerializer.Serialize(value)); Console.Out.Flush(); }
    private sealed class ProbeFailure(string code) : Exception { internal string Code { get; } = code; }
    private sealed class Workload : IHostedService
    {
        internal int Starts;
        public Task StartAsync(CancellationToken cancellationToken) { Interlocked.Increment(ref Starts); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
