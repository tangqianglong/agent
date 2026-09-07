using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using CodingAgent.Application.Observability;
using Microsoft.Data.SqlClient;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

[Collection(JobRunCompletionTelemetryCollection.Name)]
public sealed class OperatorRevocationTelemetryTests
{
    internal const string Completed = "coding_agent.operator_revocation.lookups";
    internal const string InFlight = "coding_agent.operator_revocation.in_flight";
    internal const string Id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public void ObservableContract_HasOnlyEightCompletionAndTwoGaugeSeries_ActualSdkExportIsCumulative()
    {
        var before = Capture();
        Assert.Equal(10, before.Count);
        var exporter = new Exporter();
        using var reader = new PeriodicExportingMetricReader(exporter, int.MaxValue, 5_000)
        { TemporalityPreference = MetricReaderTemporalityPreference.Cumulative };
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(AgentDiagnostics.SourceName).AddReader(reader).Build();
        for (var i = 0; i < 2; i++)
        {
            Assert.True(provider.ForceFlush(5_000));
            var exported = new Dictionary<string, long>();
            while (exporter.Rows.TryDequeue(out var row))
            {
                Assert.Equal("CodingAgent", row.Meter);
                Assert.Equal("1.0.0", row.Version);
                Assert.Equal("{lookup}", row.Unit);
                Assert.Equal(row.Name == Completed ? MetricType.LongSum : MetricType.LongGauge, row.Type);
                if (row.Name == Completed) Assert.Equal(AggregationTemporality.Cumulative, row.Temporality);
                Assert.True(exported.TryAdd(Key(row.Name, row.Tags), row.Value));
            }
            Assert.Equal(before.OrderBy(x => x.Key), exported.OrderBy(x => x.Key));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task QueuedCallerCancellation_CountsPhysicalWaitersAndSettlesExactlyOnce(int count)
    {
        var before = Capture();
        using var source = Source(30);
        var gate = Gate(source);
        await gate.WaitAsync();
        using var caller = new CancellationTokenSource();
        var tasks = Enumerable.Range(0, count).Select(_ => source.GetRevocationsAsync([Id], caller.Token)).ToArray();
        try
        {
            Assert.Equal(Value(before, "queue") + count, Value(Capture(), "queue"));
            Assert.Equal(Value(before, "query"), Value(Capture(), "query"));
            await caller.CancelAsync();
            foreach (var task in tasks)
            {
                var canceled = Assert.IsAssignableFrom<OperationCanceledException>(await Observe(task));
                Assert.Equal(caller.Token, canceled.CancellationToken);
            }
            AssertDelta(before, "queue", "caller_canceled", count);
            Assert.Equal(0, gate.CurrentCount);
        }
        finally
        {
            await caller.CancelAsync();
            foreach (var task in tasks) await Settle(task);
            Assert.Equal(0, gate.CurrentCount);
            gate.Release();
        }
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task QueueDeadline_IsNotQueryOrCallerCancellation()
    {
        var before = Capture();
        using var source = Source(1);
        var gate = Gate(source);
        await gate.WaitAsync();
        using var caller = new CancellationTokenSource();
        var task = source.GetRevocationsAsync([Id], caller.Token);
        try
        {
            Assert.IsType<CommandApprovalOperatorCredentialRevocationUnavailableException>(await Observe(task));
            AssertDelta(before, "queue", "deadline", 1);
            Assert.False(caller.IsCancellationRequested);
            Assert.Equal(0, gate.CurrentCount);
        }
        finally { await caller.CancelAsync(); await Settle(task); gate.Release(); }
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("caller_canceled")]
    [InlineData("unavailable")]
    public async Task RealSqlClient_QueryOwnershipAndCompletionReflectActualSettledOperation(string outcome)
    {
        var before = Capture();
        using var peer = new PreloginPeer();
        using var source = Source(outcome == "deadline" ? 1 : 30, peer.ConnectionString);
        using var caller = new CancellationTokenSource();
        var task = source.GetRevocationsAsync([Id], caller.Token);
        try
        {
            await peer.AcceptAsync();
            Assert.Equal(Value(before, "query") + 1, Value(Capture(), "query"));
            Assert.Equal(Value(before, "queue"), Value(Capture(), "queue"));
            Assert.Equal(0, Gate(source).CurrentCount);
            if (outcome == "caller_canceled") await caller.CancelAsync();
            if (outcome == "unavailable") peer.Dispose();
            var error = await Observe(task);
            if (outcome == "caller_canceled")
                Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            else Assert.IsType<CommandApprovalOperatorCredentialRevocationUnavailableException>(error);
            AssertDelta(before, "query", outcome, 1);
            Assert.Equal(1, Gate(source).CurrentCount);
        }
        finally { await caller.CancelAsync(); peer.Dispose(); await Settle(task); }
    }

    [Theory]
    [InlineData("pre_canceled")]
    [InlineData("invalid_ids")]
    [InlineData("disposed")]
    public async Task RejectedBeforeAdmission_DoesNotStartAccounting(string reason)
    {
        var before = Capture();
        using var source = Source();
        using var caller = new CancellationTokenSource();
        if (reason == "pre_canceled") await caller.CancelAsync();
        if (reason == "disposed") source.Dispose();
        var error = await Observe(source.GetRevocationsAsync(reason == "invalid_ids" ? [] : [Id], caller.Token));
        Assert.NotNull(error);
        Assert.Equal(before.OrderBy(x => x.Key), Capture().OrderBy(x => x.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostileMeasurementCallback_DoesNotBlockSourceCancellationOrLockRecovery(bool block)
    {
        var before = Capture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var listener = new MeterListener();
        var enabled = 0;
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == Completed)
            { Interlocked.Increment(ref enabled); current.EnableMeasurementEvents(instrument); }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            entered.Set();
            if (block) release.Wait();
            else throw new InvalidOperationException("isolated metric observer failure");
        });
        listener.Start();
        Assert.Equal(1, enabled);
        var collector = Task.Run(() => Record.Exception(listener.RecordObservableInstruments));
        using var peer = new PreloginPeer();
        using var source = Source(30, peer.ConnectionString);
        using var caller = new CancellationTokenSource();
        Task? query = null;
        Task? queued = null;
        try
        {
            Assert.True(entered.Wait(Limit));
            if (block) Assert.False(collector.IsCompleted);
            query = source.GetRevocationsAsync([Id], caller.Token);
            await peer.AcceptAsync();
            queued = source.GetRevocationsAsync([Id], caller.Token);
            Assert.Equal(Value(before, "queue") + 1, Value(Capture(), "queue"));
            Assert.Equal(Value(before, "query") + 1, Value(Capture(), "query"));
            await caller.CancelAsync();
            Assert.IsAssignableFrom<OperationCanceledException>(await Observe(query));
            Assert.IsAssignableFrom<OperationCanceledException>(await Observe(queued));
            Assert.Equal(1, Gate(source).CurrentCount);
            if (block) Assert.False(collector.IsCompleted);
            var after = Capture();
            Assert.Equal(Value(before, "queue", "caller_canceled") + 1, Value(after, "queue", "caller_canceled"));
            Assert.Equal(Value(before, "query", "caller_canceled") + 1, Value(after, "query", "caller_canceled"));
            Assert.Equal(Value(before, "queue"), Value(after, "queue"));
            Assert.Equal(Value(before, "query"), Value(after, "query"));
        }
        finally
        {
            release.Set();
            await caller.CancelAsync();
            peer.Dispose();
            if (query is not null) await Settle(query);
            if (queued is not null) await Settle(queued);
            var observerError = await collector.WaitAsync(Limit);
            if (block) Assert.Null(observerError);
            else Assert.NotNull(observerError);
        }
    }

    [Fact]
    public void PrimitiveState_SuccessClassificationAndSaturation_AreNotLiveSqlEvidence()
    {
        _ = Capture();
        // Reflection lets the identical regression source compile before this diagnostics type exists.
        var type = typeof(AgentDiagnostics).Assembly.GetType("CodingAgent.Application.Observability.AgentOperatorRevocationDiagnostics");
        Assert.NotNull(type);
        var field = type.GetField("Completed", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        var values = Assert.IsType<long[]>(field.GetValue(null));
        Assert.Equal(8, values.Length);
        var phase = type.GetNestedType("Phase")!;
        var outcome = type.GetNestedType("Outcome")!;
        void Invoke(string name, params object[] args) => type.GetMethod(name)!.Invoke(null, args);
        var before = Capture();
        Invoke("BeginQueue");
        Invoke("EnterQuery");
        Invoke("Settle", Enum.Parse(phase, "Query"), Enum.Parse(outcome, "Succeeded"));
        AssertDelta(before, "query", "succeeded", 1);
        var original = Interlocked.Exchange(ref values[4], long.MaxValue - 1);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                Invoke("BeginQueue"); Invoke("EnterQuery");
                Invoke("Settle", Enum.Parse(phase, "Query"), Enum.Parse(outcome, "Succeeded"));
            }
            Assert.Equal(long.MaxValue, Value(Capture(), "query", "succeeded"));
        }
        finally { Interlocked.Exchange(ref values[4], original); }
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("throwing")]
    [InlineData("prewarmed")]
    public async Task FreshProcess_ColdAndPoisonedPublicationCannotBecomeAnAuthorizationDependency(string scenario)
    {
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        var host = Path.Combine(runtime.Parent!.Parent!.Parent!.FullName, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        var start = new ProcessStartInfo(host)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add(typeof(OperatorRevocationTelemetryTests).Assembly.Location);
        start.ArgumentList.Add("--operator-revocation-telemetry-probe");
        start.ArgumentList.Add(scenario);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var text = await stdout.WaitAsync(Limit);
            Assert.Empty(await stderr.WaitAsync(Limit));
            Assert.Equal(scenario == "prewarmed" ? 65 : 0, process.ExitCode);
            using var result = JsonDocument.Parse(text);
            Assert.Equal(process.Id, result.RootElement.GetProperty("pid").GetInt32());
            Assert.Equal(scenario == "prewarmed" ? "prewarmed_rejected" : "settled", result.RootElement.GetProperty("phase").GetString());
            if (scenario != "prewarmed")
            {
                Assert.Equal(0, result.RootElement.GetProperty("coldPublications").GetInt32());
                Assert.True(result.RootElement.GetProperty("initializerJoined").GetBoolean());
                Assert.Equal(0, result.RootElement.GetProperty("retained").GetInt64());
                Assert.Equal(2, result.RootElement.GetProperty("canceled").GetInt64());
            }
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(Limit); }
        }
    }

    internal static SqlServerCommandApprovalOperatorCredentialRevocationSource Source(int seconds = 1, string? connectionString = null) => new(
        connectionString ?? "Server=127.0.0.1,1;Database=telemetry_test;Integrated Security=true;Encrypt=true;Connect Timeout=3;Pooling=false;ConnectRetryCount=0",
        new AgentCommandApprovalOperatorOptions { QueryTimeoutSeconds = seconds });
    internal static SemaphoreSlim Gate(SqlServerCommandApprovalOperatorCredentialRevocationSource source) =>
        (SemaphoreSlim)typeof(SqlServerCommandApprovalOperatorCredentialRevocationSource).GetField("_queryGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(source)!;
    private static Task<Exception?> Observe(Task task) => Record.ExceptionAsync(() => task.WaitAsync(Limit));
    private static async Task Settle(Task task)
    {
        _ = await Record.ExceptionAsync(() => task.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(task.IsCompleted, "Owned lookup must settle before disposing the source.");
    }

    private static Dictionary<string, long> Capture()
    {
        _ = AgentDiagnostics.Meter;
        var result = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name is Completed or InFlight)
            {
                Assert.Equal("{lookup}", instrument.Unit);
                if (instrument.Name == Completed) Assert.IsType<ObservableCounter<long>>(instrument);
                else Assert.IsType<ObservableGauge<long>>(instrument);
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Assert.True(result.TryAdd(Key(instrument.Name, tags.ToArray()), value)));
        listener.Start(); listener.RecordObservableInstruments();
        return result;
    }
    private static string Key(string name, KeyValuePair<string, object?>[] tags)
    {
        Assert.Equal(name == Completed ? 2 : 1, tags.Length);
        var map = tags.ToDictionary(x => x.Key, x => Assert.IsType<string>(x.Value));
        Assert.Contains(map["phase"], new[] { "queue", "query" });
        if (name == InFlight) return map["phase"];
        Assert.Contains(map["outcome"], new[] { "succeeded", "deadline", "caller_canceled", "unavailable" });
        return map["phase"] + ":" + map["outcome"];
    }
    private static long Value(Dictionary<string, long> snapshot, string phase, string? outcome = null) =>
        snapshot.GetValueOrDefault(outcome is null ? phase : phase + ":" + outcome);
    private static void AssertDelta(Dictionary<string, long> before, string phase, string outcome, int delta)
    {
        var after = Capture();
        Assert.Equal(Value(before, phase, outcome) + delta, Value(after, phase, outcome));
        foreach (var key in before.Keys)
            Assert.Equal(before[key] + (key == phase + ":" + outcome ? delta : 0), after[key]);
    }

    private sealed class PreloginPeer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private TcpClient? _peer;
        public string ConnectionString { get; }
        public PreloginPeer()
        {
            _listener.Start();
            ConnectionString = new SqlConnectionStringBuilder
            {
                DataSource = $"tcp:127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}",
                InitialCatalog = "isolated_telemetry_test",
                UserID = "isolated_test_user",
                Password = "not-a-real-sql-credential",
                Encrypt = true,
                TrustServerCertificate = false,
                Pooling = false,
                ConnectRetryCount = 0,
                ConnectTimeout = 3
            }.ConnectionString;
        }
        public async Task AcceptAsync()
        {
            using var guard = new CancellationTokenSource(Limit);
            _peer = await _listener.AcceptTcpClientAsync(guard.Token);
            var header = new byte[8];
            await _peer.GetStream().ReadExactlyAsync(header, guard.Token);
            Assert.Equal(0x12, header[0]);
        }
        public void Dispose() { _peer?.Dispose(); _listener.Stop(); }
    }
    private sealed record ExportRow(string Name, string Meter, string? Version, string? Unit, MetricType Type,
        AggregationTemporality Temporality, KeyValuePair<string, object?>[] Tags, long Value);
    private sealed class Exporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<ExportRow> Rows { get; } = new();
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name is not (Completed or InFlight)) continue;
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags) tags.Add(tag);
                    Rows.Enqueue(new(metric.Name, metric.MeterName, metric.MeterVersion, metric.Unit, metric.MetricType,
                        metric.Temporality, tags.ToArray(), metric.Name == Completed ? point.GetSumLong() : point.GetGaugeLastValueLong()));
                }
            }
            return ExportResult.Success;
        }
    }
}
