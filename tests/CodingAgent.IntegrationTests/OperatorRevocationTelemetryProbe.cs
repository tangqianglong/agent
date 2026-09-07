using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CodingAgent.Application.Observability;

namespace CodingAgent.IntegrationTests;

// Fresh process only. No production initialization hooks, callbacks, or reset APIs are added.
internal static class OperatorRevocationTelemetryProbe
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || args[1] is not ("blocked" or "throwing" or "prewarmed")) return 64;
        try { return await Run(args[1]); }
        catch (Exception error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { pid = Environment.ProcessId, phase = "failure", type = error.GetType().Name }));
            return 66;
        }
    }
    private static async Task<int> Run(string scenario)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var listener = new MeterListener();
        var publications = 0;
        var armed = false;
        if (scenario == "prewarmed") Initialize();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Meter.Name != AgentDiagnostics.SourceName) return;
            Interlocked.Increment(ref publications);
            if (!armed) return;
            entered.Set();
            if (scenario == "blocked") release.Wait();
            else throw new InvalidOperationException("isolated publication fault");
        };
        listener.Start();
        if (publications != 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { pid = Environment.ProcessId, phase = "prewarmed_rejected" }));
            return 65;
        }
        using var source = OperatorRevocationTelemetryTests.Source(30);
        var gate = OperatorRevocationTelemetryTests.Gate(source);
        await gate.WaitAsync();
        Task? initializer = null;
        try
        {
            await CancelQueued(source);
            if (publications != 0) throw new InvalidOperationException("cold publication occurred");
            var coldPublications = publications;
            armed = true;
            initializer = Task.Run(() => { try { Initialize(); } catch (TypeInitializationException) when (scenario == "throwing") { } });
            if (!entered.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("listener not exercised");
            if (scenario == "blocked" && initializer.IsCompleted) throw new InvalidOperationException("publication not blocked");
            if (scenario == "throwing") await initializer.WaitAsync(TimeSpan.FromSeconds(10));
            await CancelQueued(source);
            if (gate.CurrentCount != 0) throw new InvalidOperationException("foreign holder released");
            var type = typeof(AgentDiagnostics).Assembly.GetType("CodingAgent.Application.Observability.AgentOperatorRevocationDiagnostics")
                ?? throw new InvalidOperationException("missing primitive state");
            var queued = (long)type.GetMethod("ReadInFlight")!.Invoke(null, [Enum.Parse(type.GetNestedType("Phase")!, "Queue")])!;
            var canceled = (long)type.GetMethod("ReadCompleted")!.Invoke(null,
                [Enum.Parse(type.GetNestedType("Phase")!, "Queue"), Enum.Parse(type.GetNestedType("Outcome")!, "CallerCanceled")])!;
            if (queued != 0 || canceled != 2) throw new InvalidOperationException("accounting mismatch");
            release.Set();
            await initializer.WaitAsync(TimeSpan.FromSeconds(10));
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId,
                phase = "settled",
                coldPublications,
                initializerJoined = initializer.IsCompleted,
                retained = queued,
                canceled
            }));
            return 0;
        }
        finally
        {
            release.Set();
            if (initializer is not null) await initializer.WaitAsync(TimeSpan.FromSeconds(10));
            gate.Release();
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Initialize() => RuntimeHelpers.RunClassConstructor(typeof(AgentDiagnostics).TypeHandle);
    private static async Task CancelQueued(CodingAgent.Api.CommandApprovals.SqlServerCommandApprovalOperatorCredentialRevocationSource source)
    {
        using var caller = new CancellationTokenSource();
        var pending = source.GetRevocationsAsync([OperatorRevocationTelemetryTests.Id], caller.Token);
        try
        {
            if (pending.IsCompleted) throw new InvalidOperationException("lookup did not queue");
            await caller.CancelAsync();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); throw new InvalidOperationException("lookup not canceled"); }
            catch (OperationCanceledException error) when (error.CancellationToken == caller.Token) { }
        }
        finally
        {
            await caller.CancelAsync();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
        }
    }
}
