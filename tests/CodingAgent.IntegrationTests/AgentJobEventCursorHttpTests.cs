using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

[Collection(JobEventStreamMetricsCollection.Name)]
public sealed class AgentJobEventCursorHttpTests
{
    private const string ApiKey = "integration-cursor-api-key-at-least-32-characters";
    private static readonly AgentResourceOwner TestOwner = new(
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");

    [Fact]
    public async Task RealKestrel_RejectsRepeatedAfterQueryBeforeStorage_AndRecordsInvalidAfter()
    {
        var store = CreateTerminalStore();
        var beforeCursor = CollectCursorTotals();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements);
        using var factory = CreateFactory(store);
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var response = await SendRawHttp11Async(
            endpoint,
            $"GET /api/jobs/{store.JobId:D}/events?after=1&after=1 HTTP/1.1\r\n" +
            $"Host: {endpoint.Authority}\r\n" +
            $"Authorization: Bearer {ApiKey}\r\n" +
            "Accept: text/event-stream\r\n" +
            "Connection: close\r\n\r\n",
            timeout.Token);

        Assert.StartsWith("HTTP/1.1 400", response, StringComparison.Ordinal);
        Assert.Contains("Invalid event cursor", response, StringComparison.Ordinal);
        Assert.Equal(0, store.JobReadCount);
        Assert.Equal(0, store.EventPageReadCount);
        AssertOnlyCursorIncrement(beforeCursor, CollectCursorTotals(listener, measurements), "invalid_after");
    }

    [Fact]
    public async Task RealKestrel_RejectsRepeatedLastEventIdHeaderLinesBeforeStorage_AndRecordsInvalidLastEventId()
    {
        var store = CreateTerminalStore();
        var beforeCursor = CollectCursorTotals();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements);
        using var factory = CreateFactory(store);
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var response = await SendRawHttp11Async(
            endpoint,
            $"GET /api/jobs/{store.JobId:D}/events HTTP/1.1\r\n" +
            $"Host: {endpoint.Authority}\r\n" +
            $"Authorization: Bearer {ApiKey}\r\n" +
            "Accept: text/event-stream\r\n" +
            "Last-Event-ID: 1\r\n" +
            "Last-Event-ID: 1\r\n" +
            "Connection: close\r\n\r\n",
            timeout.Token);

        Assert.StartsWith("HTTP/1.1 400", response, StringComparison.Ordinal);
        Assert.Contains("Invalid event cursor", response, StringComparison.Ordinal);
        Assert.Equal(0, store.JobReadCount);
        Assert.Equal(0, store.EventPageReadCount);
        AssertOnlyCursorIncrement(beforeCursor, CollectCursorTotals(listener, measurements), "invalid_last_event_id");
    }

    [Fact]
    public async Task RealKestrel_AcceptsMatchingCursorSources_StreamsOnlySubsequentEvents_AndIgnoresTelemetryFailure()
    {
        var store = CreateTerminalStore();
        var beforeCursor = CollectCursorTotals();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements, throwAfterCapture: true);
        using var factory = CreateFactory(store);
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        using var request = CreateBearerRequest(
            $"/api/jobs/{store.JobId:D}/events?after=3",
            lastEventId: "3");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        var payload = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Contains(
            "no-transform",
            string.Join(",", response.Headers.GetValues("Cache-Control")),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["identity"], response.Content.Headers.ContentEncoding);
        Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
        Assert.Equal("Last-Event-ID", Assert.Single(response.Headers.Vary));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Equal([4L, 5L], ReadEventIds(payload));
        Assert.Equal(3, store.JobReadCount);
        Assert.Equal(2, store.EventPageReadCount);
        var observerFailure = Record.Exception(listener.RecordObservableInstruments);
        Assert.NotNull(observerFailure);
        Assert.Contains("simulated cursor telemetry observer failure", observerFailure.ToString(), StringComparison.Ordinal);
        AssertOnlyCursorIncrement(beforeCursor, CollectCursorTotals(), "matching_both");
    }

    [Fact]
    public async Task RealKestrelHttp2_RejectsRepeatedLastEventIdValuesBeforeStorage_AndRecordsInvalidLastEventId()
    {
        var store = CreateTerminalStore();
        var beforeCursor = CollectCursorTotals();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements);
        using var factory = CreateFactory(store);
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback,
            0,
            listenOptions => listenOptions.Protocols = HttpProtocols.Http2));
        using var client = factory.CreateClient();
        using var request = CreateHttp2BearerRequest(
            $"/api/jobs/{store.JobId:D}/events",
            "1",
            "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var response = await client.SendAsync(request, timeout.Token);
        var payload = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpVersion.Version20, response.Version);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Invalid event cursor", payload, StringComparison.Ordinal);
        Assert.Equal(0, store.JobReadCount);
        Assert.Equal(0, store.EventPageReadCount);
        AssertOnlyCursorIncrement(beforeCursor, CollectCursorTotals(listener, measurements), "invalid_last_event_id");
    }

    [Fact]
    public async Task RealKestrelHttp2_AcceptsMatchingCursorSources_WithUntransformedUnbufferedResponseContract()
    {
        var store = CreateTerminalStore();
        var beforeCursor = CollectCursorTotals();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements, throwAfterCapture: true);
        using var factory = CreateFactory(store);
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback,
            0,
            listenOptions => listenOptions.Protocols = HttpProtocols.Http2));
        using var client = factory.CreateClient();
        using var request = CreateHttp2BearerRequest(
            $"/api/jobs/{store.JobId:D}/events?after=3",
            "3");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        var payload = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpVersion.Version20, response.Version);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Contains(
            "no-transform",
            string.Join(",", response.Headers.GetValues("Cache-Control")),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["identity"], response.Content.Headers.ContentEncoding);
        Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
        Assert.Equal("Last-Event-ID", Assert.Single(response.Headers.Vary));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.False(response.Headers.Contains("Connection"));
        Assert.False(response.Headers.Contains("Transfer-Encoding"));
        Assert.Equal([4L, 5L], ReadEventIds(payload));
        Assert.Equal(3, store.JobReadCount);
        Assert.Equal(2, store.EventPageReadCount);
        var observerFailure = Record.Exception(listener.RecordObservableInstruments);
        Assert.NotNull(observerFailure);
        Assert.Contains("simulated cursor telemetry observer failure", observerFailure.ToString(), StringComparison.Ordinal);
        AssertOnlyCursorIncrement(beforeCursor, CollectCursorTotals(), "matching_both");
    }

    [Fact]
    public async Task RealKestrel_RejectsConflictingCursorSourcesBeforeStorage_AndRecordsConflict()
    {
        var store = CreateTerminalStore();
        var beforeCursor = CollectCursorTotals();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements);
        using var factory = CreateFactory(store);
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        using var request = CreateBearerRequest(
            $"/api/jobs/{store.JobId:D}/events?after=2",
            lastEventId: "3");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var response = await client.SendAsync(request, timeout.Token);
        var payload = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Invalid event cursor", payload, StringComparison.Ordinal);
        Assert.Equal(0, store.JobReadCount);
        Assert.Equal(0, store.EventPageReadCount);
        AssertOnlyCursorIncrement(beforeCursor, CollectCursorTotals(listener, measurements), "conflict");
    }

    [Fact]
    public void CursorResolutionTelemetry_AcceptsOnlyFixedPayloadFreeOutcomes()
    {
        var beforeCursor = CollectCursorTotals();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements);
        foreach (var outcome in CursorOutcomes)
            Assert.True(AgentDiagnostics.TryRecordJobEventCursorResolution(outcome));
        var afterValid = CollectCursorTotals(listener, measurements);
        foreach (var outcome in CursorOutcomes)
            Assert.Equal(beforeCursor[outcome] + 1, afterValid[outcome]);

        Assert.False(AgentDiagnostics.TryRecordJobEventCursorResolution(string.Empty));
        Assert.False(AgentDiagnostics.TryRecordJobEventCursorResolution("after=123"));
        Assert.False(AgentDiagnostics.TryRecordJobEventCursorResolution(Guid.NewGuid().ToString("D")));
        Assert.False(AgentDiagnostics.TryRecordJobEventCursorResolution(null!));
        AssertCursorTotalsEqual(afterValid, CollectCursorTotals(listener, measurements));
        Assert.Equal(CursorOutcomes, measurements.Select(ReadOutcome));
    }

    public static IEnumerable<object[]> CursorObserverCases()
    {
        foreach (var http2 in new[] { false, true })
            foreach (var throws in new[] { false, true })
            {
                foreach (var outcome in CursorOutcomes)
                    yield return [http2, outcome, throws, false];
                yield return [http2, "invalid_after", throws, true];
            }
    }

    [Theory]
    [MemberData(nameof(CursorObserverCases))]
    public async Task CursorResolution_HostileObserverCannotBlockResponseOrRetainPermit(
        bool http2,
        string outcome,
        bool throws,
        bool checkPermitFirst)
    {
        var version = http2 ? HttpVersion.Version20 : HttpVersion.Version11;
        var store = CreateTerminalStore();
        var cursorAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = CreateFactory(store, maxConcurrentEventStreams: 1, cursorAdmitted);
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback, 0,
            listenOptions => listenOptions.Protocols = http2 ? HttpProtocols.Http2 : HttpProtocols.Http1));
        using var bootstrap = factory.CreateClient();
        using var client = new HttpClient(new SocketsHttpHandler()) { BaseAddress = bootstrap.BaseAddress };
        using var followup = new HttpClient(new SocketsHttpHandler()) { BaseAddress = bootstrap.BaseAddress };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var instrument = AgentDiagnostics.JobEventCursorResolutions;
        var observerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowObserverToReturn = new ManualResetEventSlim();
        using var hostile = new MeterListener();
        hostile.InstrumentPublished = (published, current) =>
        {
            if (ReferenceEquals(published, instrument))
                current.EnableMeasurementEvents(published);
        };
        hostile.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            observerEntered.TrySetResult();
            if (throws)
                throw new InvalidOperationException("test cursor observer failure");
            allowObserverToReturn.Wait();
        });
        hostile.Start();
        Task? collection = null;
        Task<HttpResponseMessage>? pendingResponse = null;
        using var request = CreateCursorObserverRequest(store.JobId, outcome, version);
        try
        {
            collection = Task.Factory.StartNew(() => { _ = Record.Exception(hostile.RecordObservableInstruments); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            pendingResponse = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // The collector can enter before HTTP admission. Do not let the probe steal the sole permit.
            await cursorAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            if (checkPermitFirst)
            {
                Assert.Equal(0, store.JobReadCount);
                Assert.Equal(0, store.EventPageReadCount);
                Assert.Equal(0, CollectActiveStreamCount());
                await AssertCursorPermitReclaimedAsync(followup, store.JobId, version, timeout.Token);
            }

            using var response = await pendingResponse.WaitAsync(TimeSpan.FromSeconds(2));
            var payload = await response.Content.ReadAsStringAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(version, response.Version);
            if (outcome is "invalid_after" or "invalid_last_event_id" or "conflict")
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                using var problem = JsonDocument.Parse(payload);
                Assert.Equal("Invalid event cursor", problem.RootElement.GetProperty("title").GetString());
                Assert.Equal(400, problem.RootElement.GetProperty("status").GetInt32());
                Assert.Equal(0, store.JobReadCount);
                Assert.Equal(0, store.EventPageReadCount);
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
                Assert.True(response.Headers.CacheControl?.NoStore);
                Assert.True(response.Headers.CacheControl?.NoCache);
                Assert.Equal(["identity"], response.Content.Headers.ContentEncoding);
                Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
                Assert.Equal("Last-Event-ID", Assert.Single(response.Headers.Vary));
                Assert.False(response.Headers.Contains("Set-Cookie"));
                Assert.Equal(outcome == "missing" ? [1L, 2L, 3L, 4L, 5L] : [4L, 5L], ReadEventIds(payload));
                Assert.Equal(outcome == "missing" ? 5 : 3, store.JobReadCount);
                Assert.Equal(outcome == "missing" ? 4 : 2, store.EventPageReadCount);
            }
            if (!checkPermitFirst)
                await AssertCursorPermitReclaimedAsync(followup, store.JobId, version, timeout.Token);
            Assert.Equal(0, CollectActiveStreamCount());
            Assert.False(allowObserverToReturn.IsSet);
            if (!throws)
                Assert.False(collection.IsCompleted);
        }
        finally
        {
            allowObserverToReturn.Set();
            try
            {
                if (pendingResponse is not null)
                    (await pendingResponse.WaitAsync(TimeSpan.FromSeconds(3))).Dispose();
            }
            finally
            {
                if (collection is not null)
                    await collection.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    private static HttpRequestMessage CreateCursorObserverRequest(Guid jobId, string outcome, Version version)
    {
        var query = outcome switch
        {
            "after" or "matching_both" => "?after=3",
            "invalid_after" => "?after=1&after=1",
            "conflict" => "?after=2",
            _ => string.Empty
        };
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/jobs/{jobId:D}/events{query}")
        {
            Version = version,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (outcome is "last_event_id" or "matching_both" or "conflict")
            request.Headers.TryAddWithoutValidation("Last-Event-ID", "3");
        else if (outcome == "invalid_last_event_id")
            request.Headers.TryAddWithoutValidation("Last-Event-ID", ["1", "1"]);
        return request;
    }

    private static async Task AssertCursorPermitReclaimedAsync(
        HttpClient client, Guid jobId, Version version, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var request = CreateCursorObserverRequest(jobId, "invalid_after", version);
            using var response = await client.SendAsync(request, cancellationToken).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(version, response.Version);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                await Task.Delay(25, cancellationToken);
                continue;
            }
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            Assert.Contains("Invalid event cursor", payload, StringComparison.Ordinal);
            return;
        }
        throw new Xunit.Sdk.XunitException("Cursor observer retained the SSE permit before storage/active-stream admission.");
    }

    private static long CollectActiveStreamCount()
    {
        long? count = null;
        var instrument = AgentDiagnostics.JobEventStreamsActive;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, current) =>
        {
            if (ReferenceEquals(published, instrument))
                current.EnableMeasurementEvents(published);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Assert.Empty(tags.ToArray());
            count = value;
        });
        listener.Start();
        listener.RecordObservableInstruments();
        Assert.NotNull(count);
        return count.Value;
    }

    private static readonly string[] CursorOutcomes =
        ["missing", "after", "last_event_id", "matching_both", "invalid_after", "invalid_last_event_id", "conflict"];

    [Fact]
    public void CursorCounter_PreservesObservableIdentityAndExactlySevenOutcomeSeries()
    {
        var instrument = Assert.IsType<ObservableCounter<long>>(AgentDiagnostics.JobEventCursorResolutions);
        Assert.Same(AgentDiagnostics.Meter, instrument.Meter);
        Assert.Equal("CodingAgent", instrument.Meter.Name);
        Assert.Equal("1.0.0", instrument.Meter.Version);
        Assert.Equal("coding_agent.job_events.cursor.resolutions", instrument.Name);
        Assert.Equal("{request}", instrument.Unit);
        Assert.Equal(CursorOutcomes.Length, CollectCursorTotals().Count);
    }

    [Fact]
    public async Task CursorCounter_ConcurrentRecordingAndRepeatedCollectionPreserveEachOutcome()
    {
        var expected = CollectCursorTotals();
        for (var round = 0; round < 3; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 64 * CursorOutcomes.Length).Select(index => Task.Run(() =>
                Assert.True(AgentDiagnostics.TryRecordJobEventCursorResolution(CursorOutcomes[index % CursorOutcomes.Length])))));
            foreach (var outcome in CursorOutcomes)
                expected[outcome] += 64;
            AssertCursorTotalsEqual(expected, CollectCursorTotals());
            AssertCursorTotalsEqual(expected, CollectCursorTotals());
        }
    }

    [Fact]
    public void CursorCounter_RecordsWithoutListenerAndPreservesTotalsAcrossReconnect()
    {
        var expected = CollectCursorTotals();
        foreach (var outcome in CursorOutcomes)
        {
            Assert.True(AgentDiagnostics.TryRecordJobEventCursorResolution(outcome));
            expected[outcome]++;
            AssertCursorTotalsEqual(expected, CollectCursorTotals());
        }
        AssertCursorTotalsEqual(expected, CollectCursorTotals());
    }

    [Fact]
    public void CursorCounter_OpenTelemetrySdkExportsSevenCumulativeLongSumSeries()
    {
        var expected = CollectCursorTotals();
        var exporter = new CursorMetricExporter(AgentDiagnostics.JobEventCursorResolutionMetricName);
        using var reader = new PeriodicExportingMetricReader(
            exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: 5_000)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(AgentDiagnostics.Meter.Name)
            .AddReader(reader)
            .Build();

        Dictionary<string, long> CollectExportedTotals()
        {
            Assert.True(provider.ForceFlush(5_000));
            Assert.True(exporter.Snapshots.TryDequeue(out var snapshot));
            Assert.Empty(exporter.Snapshots);
            Assert.Equal(MetricType.LongSum, snapshot.Type);
            Assert.Equal(AggregationTemporality.Cumulative, snapshot.Temporality);
            Assert.Equal("CodingAgent", snapshot.MeterName);
            Assert.Equal("1.0.0", snapshot.MeterVersion);
            Assert.Equal("{request}", snapshot.Unit);
            Assert.Equal(CursorOutcomes.Length, snapshot.Points.Count);
            var totals = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var point in snapshot.Points)
            {
                var tag = Assert.Single(point.Tags);
                Assert.Equal("outcome", tag.Key);
                var outcome = Assert.IsType<string>(tag.Value);
                Assert.Contains(outcome, CursorOutcomes);
                Assert.True(totals.TryAdd(outcome, point.Value));
            }
            return totals;
        }

        AssertCursorTotalsEqual(expected, CollectExportedTotals());
        foreach (var outcome in CursorOutcomes)
        {
            Assert.True(AgentDiagnostics.TryRecordJobEventCursorResolution(outcome));
            expected[outcome]++;
        }
        AssertCursorTotalsEqual(expected, CollectExportedTotals());
        AssertCursorTotalsEqual(expected, CollectExportedTotals());
        AssertCursorTotalsEqual(expected, CollectCursorTotals());
    }

    private static void AssertCursorTotalsEqual(
        IReadOnlyDictionary<string, long> expected,
        IReadOnlyDictionary<string, long> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (outcome, value) in expected)
            Assert.Equal(value, actual[outcome]);
    }

    private sealed record CursorExportPoint(long Value, KeyValuePair<string, object?>[] Tags);

    private sealed record CursorExportSnapshot(
        MetricType Type,
        AggregationTemporality Temporality,
        string MeterName,
        string? MeterVersion,
        string? Unit,
        List<CursorExportPoint> Points);

    private sealed class CursorMetricExporter(string metricName) : BaseExporter<Metric>
    {
        public ConcurrentQueue<CursorExportSnapshot> Snapshots { get; } = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name != metricName)
                    continue;
                var points = new List<CursorExportPoint>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags)
                        tags.Add(tag);
                    points.Add(new CursorExportPoint(point.GetSumLong(), tags.ToArray()));
                }
                Snapshots.Enqueue(new CursorExportSnapshot(
                    metric.MetricType, metric.Temporality, metric.MeterName, metric.MeterVersion, metric.Unit, points));
            }
            return ExportResult.Success;
        }
    }

    private static Dictionary<string, long> CollectCursorTotals()
    {
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements);
        return CollectCursorTotals(listener, measurements);
    }

    private static Dictionary<string, long> CollectCursorTotals(
        MeterListener listener, ConcurrentQueue<CapturedMeasurement> measurements)
    {
        _ = AgentDiagnostics.JobEventCursorResolutions;
        measurements.Clear();
        listener.RecordObservableInstruments();
        Assert.Equal(CursorOutcomes.Length, measurements.Count);
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var measurement in measurements)
        {
            var outcome = ReadOutcome(measurement);
            Assert.Contains(outcome, CursorOutcomes);
            Assert.True(measurement.Value >= 0);
            Assert.True(totals.TryAdd(outcome, measurement.Value));
        }
        return totals;
    }

    private static TerminalPagedDurableStore CreateTerminalStore()
    {
        var jobId = Guid.NewGuid();
        var job = new AgentRunJob
        {
            JobId = jobId,
            Request = new AgentRunRequest { ResourceOwner = TestOwner },
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 5,
            CompletedAt = DateTimeOffset.UtcNow
        };
        return new TerminalPagedDurableStore(new AgentJobSnapshot(
            job,
            Enumerable.Range(1, 5)
                .Select(sequence => CreateEvent(jobId, sequence))
                .ToList())
        {
            Owner = TestOwner
        });
    }

    private static WebApplicationFactory<Program> CreateFactory(
        TerminalPagedDurableStore store,
        int maxConcurrentEventStreams = 4,
        TaskCompletionSource? cursorAdmitted = null) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentHost:Role", "Combined");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentHost:Role"] = "Combined",
                    ["AgentJobs:EventReadBatchSize"] = "2",
                    ["AgentJobs:MaxConcurrentEventStreams"] = maxConcurrentEventStreams.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:Credentials:0:ApiKey"] = ApiKey,
                    ["AgentApi:Credentials:0:CredentialIdSha256"] =
                        "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                    ["AgentApi:Credentials:0:TenantIdSha256"] = TestOwner.TenantIdSha256,
                    ["AgentApi:Credentials:0:PrincipalIdSha256"] = TestOwner.PrincipalIdSha256,
                    ["AgentApi:Credentials:0:Scopes:0"] = "JobsRead",
                    ["AgentApi:Credentials:0:Scopes:1"] = "JobsSubmit",
                    ["AgentApi:Credentials:0:Scopes:2"] = "JobsControl",
                    ["AgentApi:GlobalPermitLimit"] = "100",
                    ["AgentApi:JobSubmissionPermitLimit"] = "100",
                    ["AgentApi:RateLimitWindowSeconds"] = "3600"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentJobStore>();
                services.AddSingleton<IAgentJobStore>(store);
                if (cursorAdmitted is not null)
                    services.Configure<MvcOptions>(options =>
                        options.Filters.Add(new CursorAdmissionFilter(cursorAdmitted)));
            });
        });

    private sealed class CursorAdmissionFilter(TaskCompletionSource admitted) : IActionFilter
    {
        public void OnActionExecuting(ActionExecutingContext context) => admitted.TrySetResult();

        public void OnActionExecuted(ActionExecutedContext context) { }
    }

    private static MeterListener CreateMetricListener(
        ConcurrentQueue<CapturedMeasurement> measurements,
        bool throwAfterCapture = false)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.JobEventCursorResolutionMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            measurements.Enqueue(new CapturedMeasurement(measurement, tags.ToArray()));
            if (throwAfterCapture)
                throw new InvalidOperationException("simulated cursor telemetry observer failure");
        });
        listener.Start();
        return listener;
    }

    private static HttpRequestMessage CreateBearerRequest(string path, string lastEventId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        return request;
    }

    private static HttpRequestMessage CreateHttp2BearerRequest(
        string path,
        params string[] lastEventIds)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        foreach (var lastEventId in lastEventIds)
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        return request;
    }

    private static async Task<string> SendRawHttp11Async(
        Uri endpoint,
        string request,
        CancellationToken cancellationToken)
    {
        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, cancellationToken);
        await using var stream = connection.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), cancellationToken);

        using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (output.Length <= 64 * 1024)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, cancellationToken);
            }
            catch (IOException)
            {
                break;
            }

            if (read == 0)
                break;

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        Assert.True(output.Length <= 64 * 1024, "Kestrel response exceeded the test bound.");
        return Encoding.ASCII.GetString(output.ToArray());
    }

    private static long[] ReadEventIds(string payload) =>
        payload.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("id: ", StringComparison.Ordinal))
            .Select(line => long.Parse(line[4..], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();

    private static void AssertOnlyCursorIncrement(
        IReadOnlyDictionary<string, long> before,
        IReadOnlyDictionary<string, long> after,
        string incrementedOutcome)
    {
        Assert.Equal(before.Count, after.Count);
        Assert.Contains(incrementedOutcome, before.Keys);
        foreach (var (outcome, value) in before)
            Assert.Equal(value + (outcome == incrementedOutcome ? 1 : 0), after[outcome]);
    }

    private static string ReadOutcome(CapturedMeasurement measurement)
    {
        var tag = Assert.Single(measurement.Tags);
        Assert.Equal("outcome", tag.Key);
        return Assert.IsType<string>(tag.Value);
    }

    private static AgentJobEvent CreateEvent(Guid jobId, long sequence) => new()
    {
        JobId = jobId,
        Sequence = sequence,
        Progress = new AgentRunProgress
        {
            EventType = "test.event",
            Message = $"event-{sequence}",
            Timestamp = DateTimeOffset.UtcNow
        }
    };

    private sealed class TerminalPagedDurableStore(AgentJobSnapshot snapshot) : IAgentJobStore
    {
        private int _jobReadCount;
        private int _eventPageReadCount;

        public Guid JobId => snapshot.Job.JobId;
        public bool SupportsDistributedLeases => true;
        public int JobReadCount => Volatile.Read(ref _jobReadCount);
        public int EventPageReadCount => Volatile.Read(ref _eventPageReadCount);

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _jobReadCount);
            return Task.FromResult<AgentJobSnapshot?>(jobId == snapshot.Job.JobId ? snapshot : null);
        }

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            CancellationToken cancellationToken) =>
            LoadEventPageAsync(
                jobId,
                afterSequence,
                maxCount,
                AgentResourceOwner.LocalDevelopment,
                cancellationToken);

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            AgentResourceOwner owner,
            CancellationToken cancellationToken)
        {
            if (maxCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxCount));

            Interlocked.Increment(ref _eventPageReadCount);
            if (snapshot.Owner != owner)
                return Task.FromResult<IReadOnlyList<AgentJobEvent>>([]);

            return Task.FromResult<IReadOnlyList<AgentJobEvent>>(snapshot.Events
                .Where(item => item.JobId == jobId && item.Sequence > afterSequence)
                .OrderBy(item => item.Sequence)
                .Take(maxCount)
                .ToArray());
        }

        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            Task.FromResult<AgentJobLease?>(null);
    }

    private sealed record CapturedMeasurement(
        long Value,
        KeyValuePair<string, object?>[] Tags);
}
