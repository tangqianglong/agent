using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.InteropServices;
using CodingAgent.Api.Coordination;
using CodingAgent.Application.Observability;
using Microsoft.Data.SqlClient;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class SqlServerTerminalAbortTelemetryTests
{
    private const string PendingMetric = "coding_agent.sql_project_lock.terminal_abort.pending";
    private const string CompletionMetric = "coding_agent.sql_project_lock.terminal_abort.completions";
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TerminalCalls_PreserveFinallyOrderAndExceptionPrecedence_AccountExactlyOnce(
        bool closeFails, bool disposeFails)
    {
        var before = ReadState();
        var order = new ConcurrentQueue<string>();
        var closeFailure = new InvalidOperationException("private-close-canary");
        var disposeFailure = new InvalidOperationException("private-dispose-canary");
        var task = Start(() =>
        {
            order.Enqueue("close");
            if (closeFails) throw closeFailure;
        }, () =>
        {
            order.Enqueue("dispose");
            if (disposeFails) throw disposeFailure;
        });
        var failure = await Record.ExceptionAsync(() => task.WaitAsync(Watchdog));
        Assert.Same(disposeFails ? disposeFailure : closeFails ? closeFailure : null, failure);
        Assert.Equal(new[] { "close", "dispose" }, order.ToArray());
        var failed = closeFails || disposeFails;
        Assert.Equal(before with
        {
            Completed = before.Completed + (failed ? 0 : 1),
            Failed = before.Failed + (failed ? 1 : 0)
        }, ReadState());
        AssertMetrics(ReadState());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PendingCloseOrDispose_RemainsOwnedUntilActualSettlementAndLateFailure(
        bool blockDispose, bool lateFailure)
    {
        var before = ReadState();
        using var unblock = new ManualResetEventSlim();
        var entered = Completion();
        void Block()
        {
            entered.TrySetResult();
            Assert.True(unblock.Wait(Watchdog));
            if (lateFailure) throw new InvalidOperationException("private-late-failure");
        }
        var task = Start(blockDispose ? () => { } : Block, blockDispose ? Block : () => { });
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            Assert.False(task.IsCompleted);
            Assert.Equal(before with { Pending = before.Pending + 1 }, ReadState());
            AssertMetrics(ReadState());
            // A distinct completed abort cannot release this blocked operation's accounting.
            await Start(() => { }, () => { }).WaitAsync(Watchdog);
            Assert.False(task.IsCompleted);
            Assert.Equal(before with { Pending = before.Pending + 1, Completed = before.Completed + 1 }, ReadState());
            AssertMetrics(ReadState());
        }
        finally
        {
            unblock.Set();
            var failure = await Record.ExceptionAsync(() => task.WaitAsync(Watchdog));
            if (lateFailure) Assert.IsType<InvalidOperationException>(failure);
            else Assert.Null(failure);
        }
        Assert.Equal(before with
        {
            Completed = before.Completed + (lateFailure ? 1 : 2),
            Failed = before.Failed + (lateFailure ? 1 : 0)
        }, ReadState());
        AssertMetrics(ReadState());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostileMeasurementObserver_CannotHoldAbortCallerOrWorker(bool throws)
    {
        _ = AgentDiagnostics.InstrumentsInitialized;
        var before = ReadState();
        using var unblock = new ManualResetEventSlim();
        var entered = Completion();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is PendingMetric or CompletionMetric)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            entered.TrySetResult();
            if (throws) throw new InvalidOperationException("hostile observer");
            Assert.True(unblock.Wait(Watchdog));
        });
        listener.Start();
        var collect = Task.Run(listener.RecordObservableInstruments);
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            await Start(() => { }, () => { }).WaitAsync(Watchdog);
            Assert.Equal(before with { Completed = before.Completed + 1 }, ReadState());
        }
        finally
        {
            unblock.Set();
            var failure = await Record.ExceptionAsync(() => collect.WaitAsync(Watchdog));
            if (throws) Assert.NotNull(failure);
            else Assert.Null(failure);
        }
    }

    [Fact]
    public async Task ConcreteSqlConnectionAbort_IsWiredAndIdempotentWithoutClaimingServerRelease()
    {
        _ = AgentDiagnostics.InstrumentsInitialized;
        var before = ReadState();
        using var connection = new SqlConnection();
        var session = (ISqlServerProjectLockSession)Activator.CreateInstance(
            typeof(SqlServerProjectLockSession), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [connection, "private-resource-canary"], culture: null)!;
        session.Abort();
        session.Abort();
        await session.DisposeAsync();
        await WaitUntilAsync(() => ReadState().Pending == before.Pending && ReadState().Completed == before.Completed + 1);
        Assert.False(session.IsOpen);
        Assert.Equal(before with { Completed = before.Completed + 1 }, ReadState());
        AssertMetrics(ReadState());
    }

    [Fact]
    public async Task OpenTelemetry_ExportsPendingGaugeAndTwoCumulativeOutcomeSeries()
    {
        _ = AgentDiagnostics.InstrumentsInitialized;
        var before = ReadState();
        var exporter = new AbortExporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5_000)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(AgentDiagnostics.SourceName).AddReader(reader).Build();
        void AssertExport(Snapshot expected)
        {
            Assert.True(provider.ForceFlush(5_000));
            Assert.True(exporter.Snapshots.TryDequeue(out var metrics));
            Assert.Empty(exporter.Snapshots);
            var gauge = Assert.Single(metrics, x => x.Name == PendingMetric);
            Assert.Equal(MetricType.LongGauge, gauge.Type);
            var pending = Assert.Single(gauge.Points);
            Assert.Empty(pending.Tags);
            Assert.Equal(expected.Pending, pending.Value);
            var counter = Assert.Single(metrics, x => x.Name == CompletionMetric);
            Assert.Equal(MetricType.LongSum, counter.Type);
            Assert.Equal(AggregationTemporality.Cumulative, counter.Temporality);
            Assert.Equal(2, counter.Points.Count);
            foreach (var item in metrics)
            {
                Assert.Equal("CodingAgent", item.Meter);
                Assert.Equal("1.0.0", item.Version);
                Assert.Equal("{operation}", item.Unit);
            }
            var values = counter.Points.ToDictionary(point =>
            {
                var tag = Assert.Single(point.Tags);
                Assert.Equal("outcome", tag.Key);
                return Assert.IsType<string>(tag.Value);
            }, point => point.Value);
            Assert.Equal(expected.Completed, values["completed"]);
            Assert.Equal(expected.Failed, values["failed"]);
        }
        AssertExport(before);
        using var unblock = new ManualResetEventSlim();
        var entered = Completion();
        var task = Start(() => { entered.TrySetResult(); Assert.True(unblock.Wait(Watchdog)); }, () => { });
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            AssertExport(before with { Pending = before.Pending + 1 });
        }
        finally
        {
            unblock.Set();
            await task.WaitAsync(Watchdog);
        }
        var failed = Start(() => throw new InvalidOperationException("secret-export-canary"), () => { });
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.WaitAsync(Watchdog));
        var final = before with { Completed = before.Completed + 1, Failed = before.Failed + 1 };
        AssertExport(final);
        AssertExport(final); // Observable totals are never reset by collection.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdPublicationObserver_IsNeverInvokedByTerminalAbort(bool throws)
    {
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
            Path.Combine(runtime.Parent!.Parent!.Parent!.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        Assert.True(Path.IsPathFullyQualified(host) && File.Exists(host));
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(SqlServerTerminalAbortTelemetryTests).Assembly.Location);
        start.ArgumentList.Add("--sql-terminal-abort-telemetry-probe");
        start.ArgumentList.Add(throws ? "throwing" : "blocked");
        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, child.ExitCode);
            Assert.Equal("cold-terminal-abort:passed", (await stdout).Trim());
            Assert.Empty(await stderr);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(Watchdog);
            }
        }
    }

    // Only the test executable's explicit probe route invokes this. Constants/reflection keep the process cold.
    internal static async Task<int> RunColdProbeAsync(string[] args)
    {
        if (args.Length != 2 || args[1] is not ("blocked" or "throwing")) return 64;
        using var release = new ManualResetEventSlim();
        using var listener = new MeterListener();
        var publications = 0;
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Meter.Name != AgentDiagnostics.SourceName) return;
            Interlocked.Increment(ref publications);
            if (args[1] == "throwing") throw new InvalidOperationException("cold publication");
            release.Wait(TimeSpan.FromSeconds(10));
        };
        listener.Start();
        Task? task = null;
        try
        {
            Assert.Equal(0, Volatile.Read(ref publications));
            task = Task.Run(async () => await Start(() => { }, () => { }));
            await task.WaitAsync(Watchdog);
            Assert.Equal(new Snapshot(0, 1, 0), ReadState());
            Assert.Equal(0, Volatile.Read(ref publications));
            Console.WriteLine("cold-terminal-abort:passed");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name);
            return 65;
        }
        finally
        {
            release.Set();
            if (task is not null) _ = await Record.ExceptionAsync(() => task.WaitAsync(Watchdog));
        }
    }

    private static Task Start(Action close, Action dispose)
    {
        var method = typeof(SqlServerProjectLockSession).GetMethod("BeginTerminalConnectionAbort",
            BindingFlags.Static | BindingFlags.NonPublic, [typeof(Action), typeof(Action)]);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task>(method.Invoke(null, [close, dispose]));
    }

    private static Snapshot ReadState()
    {
        var type = typeof(AgentDiagnostics).Assembly.GetType(
            "CodingAgent.Application.Observability.AgentSqlTerminalAbortDiagnostics");
        Assert.NotNull(type);
        var value = type.GetMethod("Read")!.Invoke(null, null)!;
        long Get(string name) => Assert.IsType<long>(value.GetType().GetProperty(name)!.GetValue(value));
        return new(Get("Pending"), Get("Completed"), Get("Failed"));
    }

    private static void AssertMetrics(Snapshot expected)
    {
        _ = AgentDiagnostics.InstrumentsInitialized;
        var samples = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name != AgentDiagnostics.SourceName ||
                instrument.Name is not (PendingMetric or CompletionMetric)) return;
            Assert.Equal("{operation}", instrument.Unit);
            if (instrument.Name == PendingMetric) Assert.IsType<ObservableGauge<long>>(instrument);
            else Assert.IsType<ObservableCounter<long>>(instrument);
            owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == PendingMetric)
            {
                Assert.Empty(tags.ToArray());
                Assert.True(samples.TryAdd("pending", value));
            }
            else
            {
                var tag = Assert.Single(tags.ToArray());
                Assert.Equal("outcome", tag.Key);
                var outcome = Assert.IsType<string>(tag.Value);
                Assert.Contains(outcome, new[] { "completed", "failed" });
                Assert.True(samples.TryAdd(outcome, value));
            }
        });
        listener.Start();
        listener.RecordObservableInstruments();
        Assert.Equal(3, samples.Count);
        Assert.Equal(expected.Pending, samples["pending"]);
        Assert.Equal(expected.Completed, samples["completed"]);
        Assert.Equal(expected.Failed, samples["failed"]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(start) < Watchdog);
            await Task.Delay(10);
        }
    }

    private static TaskCompletionSource Completion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed record Snapshot(long Pending, long Completed, long Failed);
    private sealed record Point(long Value, KeyValuePair<string, object?>[] Tags);
    private sealed record ExportSnapshot(string Name, MetricType Type, AggregationTemporality Temporality,
        string Meter, string? Version, string? Unit, List<Point> Points);

    private sealed class AbortExporter : BaseExporter<Metric>
    {
        internal ConcurrentQueue<List<ExportSnapshot>> Snapshots { get; } = new();
        public override ExportResult Export(in Batch<Metric> batch)
        {
            var snapshots = new List<ExportSnapshot>();
            foreach (var metric in batch)
            {
                if (metric.Name is not (PendingMetric or CompletionMetric)) continue;
                var points = new List<Point>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags) tags.Add(tag);
                    points.Add(new(metric.Name == PendingMetric ? point.GetGaugeLastValueLong() : point.GetSumLong(), tags.ToArray()));
                }
                snapshots.Add(new(metric.Name, metric.MetricType, metric.Temporality,
                    metric.MeterName, metric.MeterVersion, metric.Unit, points));
            }
            if (snapshots.Count > 0) Snapshots.Enqueue(snapshots);
            return ExportResult.Success;
        }
    }
}
