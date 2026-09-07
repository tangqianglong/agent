using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

[Collection(JobEventStreamMetricsCollection.Name)]
public sealed class AgentJobEventStreamConcurrencyTests
{
    private const string PrimaryApiKey = "integration-primary-api-key-at-least-32-characters";
    private const string SecondaryApiKey = "integration-secondary-api-key-at-least-32-characters";
    private const string TenantIdSha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PrincipalIdSha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public async Task EventStreams_UseOneReplicaWideBudgetAcrossCredentials_AndReleasePermit()
    {
        var beforeRejections = CollectRejectionTotal();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements);
        using var factory = CreateFactory(globalPermitLimit: 100);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var jobId = await CreateQueuedJobAsync(client, PrimaryApiKey);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var first = await OpenEventStreamAsync(client, jobId, PrimaryApiKey, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("text/event-stream", first.Content.Headers.ContentType?.MediaType);
        await WaitForActiveStreamCountAsync(listener, measurements, expected: 1, timeout.Token);

        using (var ordinary = CreateBearerRequest(HttpMethod.Get, $"/api/jobs/{jobId:D}", SecondaryApiKey))
        using (var ordinaryResponse = await client.SendAsync(ordinary, timeout.Token))
        {
            Assert.Equal(HttpStatusCode.OK, ordinaryResponse.StatusCode);
        }

        using (var second = await OpenEventStreamAsync(client, jobId, SecondaryApiKey, timeout.Token))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
            Assert.Equal("1", Assert.Single(second.Headers.GetValues("Retry-After")));
            using var problem = JsonDocument.Parse(await second.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(
                "Job event stream capacity exhausted",
                problem.RootElement.GetProperty("title").GetString());
        }

        Assert.Equal(beforeRejections + 1, CollectRejectionTotal());
        first.Dispose();
        await WaitForActiveStreamCountAsync(listener, measurements, expected: 0, timeout.Token);

        using var third = await OpenEventStreamWithRetryAsync(
            client,
            jobId,
            SecondaryApiKey,
            timeout.Token);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        third.Dispose();
        await WaitForActiveStreamCountAsync(listener, measurements, expected: 0, timeout.Token);
    }

    [Fact]
    public async Task Http2MultiplexedStreams_UseOneReplicaWideBudget_AndReleasePermit()
    {
        var beforeRejections = CollectRejectionTotal();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        var connectionIds = new ConcurrentQueue<string>();
        using var listener = CreateMetricListener(measurements);
        using var factory = CreateFactory(globalPermitLimit: 100, connectionIds);
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback,
            0,
            listenOptions => listenOptions.Protocols = HttpProtocols.Http2));
        // The options overload defaults BaseAddress to http://localhost and would replace
        // WebApplicationFactory's dynamically published Kestrel endpoint. The parameterless
        // overload preserves the real loopback address selected for port 0.
        using var client = factory.CreateClient();
        var jobId = await CreateQueuedJobAsync(client, PrimaryApiKey, HttpVersion.Version20);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var first = await OpenEventStreamAsync(
            client,
            jobId,
            PrimaryApiKey,
            timeout.Token,
            HttpVersion.Version20);
        Assert.Equal(HttpVersion.Version20, first.Version);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await WaitForActiveStreamCountAsync(listener, measurements, expected: 1, timeout.Token);

        using (var second = await OpenEventStreamAsync(
                   client,
                   jobId,
                   SecondaryApiKey,
                   timeout.Token,
                   HttpVersion.Version20))
        {
            Assert.Equal(HttpVersion.Version20, second.Version);
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
            Assert.Equal("1", Assert.Single(second.Headers.GetValues("Retry-After")));
            using var problem = JsonDocument.Parse(
                await second.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(
                "Job event stream capacity exhausted",
                problem.RootElement.GetProperty("title").GetString());
        }

        Assert.Equal(beforeRejections + 1, CollectRejectionTotal());
        var multiplexedConnectionIds = connectionIds.ToArray();
        Assert.Equal(2, multiplexedConnectionIds.Length);
        Assert.Single(multiplexedConnectionIds.Distinct(StringComparer.Ordinal));

        first.Dispose();
        await WaitForActiveStreamCountAsync(listener, measurements, expected: 0, timeout.Token);

        using var third = await OpenEventStreamWithRetryAsync(
            client,
            jobId,
            SecondaryApiKey,
            timeout.Token,
            HttpVersion.Version20);
        Assert.Equal(HttpVersion.Version20, third.Version);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        third.Dispose();
        await WaitForActiveStreamCountAsync(listener, measurements, expected: 0, timeout.Token);
        Assert.True(connectionIds.Count >= 3);
        Assert.Single(connectionIds.Distinct(StringComparer.Ordinal));
    }

    [Fact]
    public async Task GlobalFixedWindowRejection_KeepsGlobalRetryAfter_AndIsNotStreamCapacityTelemetry()
    {
        var beforeRejections = CollectRejectionTotal();
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = CreateMetricListener(measurements);
        // Current/next credentials share one stable principal partition; the submission consumes
        // the first permit and the admitted stream consumes the second.
        using var factory = CreateFactory(globalPermitLimit: 2);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        var jobId = await CreateQueuedJobAsync(client, PrimaryApiKey);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var first = await OpenEventStreamAsync(client, jobId, SecondaryApiKey, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await WaitForActiveStreamCountAsync(listener, measurements, expected: 1, timeout.Token);

        using (var globallyLimited = await OpenEventStreamAsync(
                   client,
                   jobId,
                   SecondaryApiKey,
                   timeout.Token))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, globallyLimited.StatusCode);
            Assert.Equal("3600", Assert.Single(globallyLimited.Headers.GetValues("Retry-After")));
            using var problem = JsonDocument.Parse(
                await globallyLimited.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal("Request rate limit exceeded", problem.RootElement.GetProperty("title").GetString());
        }

        Assert.Equal(beforeRejections, CollectRejectionTotal());

        first.Dispose();
        await WaitForActiveStreamCountAsync(listener, measurements, expected: 0, timeout.Token);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CapacityRejection_HostileMetricObserverCannotDelayHttpResponseOrPermitRecovery(
        bool http2,
        bool throws)
    {
        var version = http2 ? HttpVersion.Version20 : HttpVersion.Version11;
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var metrics = CreateMetricListener(measurements);
        using var factory = CreateFactory(globalPermitLimit: 100);
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback, 0,
            listenOptions => listenOptions.Protocols = http2 ? HttpProtocols.Http2 : HttpProtocols.Http1));
        using var bootstrapClient = factory.CreateClient();
        using var client = SseDisconnectTestClient.Create(bootstrapClient.BaseAddress!);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var jobId = await CreateQueuedJobAsync(client, PrimaryApiKey, version);
        using var first = await OpenEventStreamAsync(client, jobId, PrimaryApiKey, timeout.Token, version);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(version, first.Version);
        await WaitForActiveStreamCountAsync(metrics, measurements, 1, timeout.Token);

        var instrument = AgentDiagnostics.JobEventStreamsRejected;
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
                throw new InvalidOperationException("test metric observer failure");
            allowObserverToReturn.Wait();
        });
        hostile.Start();
        Task? collection = null;
        Task<HttpResponseMessage>? rejected = null;
        try
        {
            collection = Task.Factory.StartNew(() => { _ = Record.Exception(hostile.RecordObservableInstruments); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            rejected = OpenEventStreamAsync(client, jobId, SecondaryApiKey, timeout.Token, version);
            await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            using var response = await rejected.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(version, response.Version);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal("1", Assert.Single(response.Headers.GetValues("Retry-After")));
            using var problem = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("Job event stream capacity exhausted", problem.RootElement.GetProperty("title").GetString());
            Assert.Equal(429, problem.RootElement.GetProperty("status").GetInt32());
            Assert.True(Guid.TryParse(problem.RootElement.GetProperty("correlationId").GetString(), out _));
            Assert.False(allowObserverToReturn.IsSet);
            if (!throws)
                Assert.False(collection.IsCompleted);

            using (var ordinary = CreateBearerRequest(HttpMethod.Get, $"/api/jobs/{jobId:D}", SecondaryApiKey, version))
            using (var ordinaryResponse = await client.SendAsync(ordinary, timeout.Token).WaitAsync(TimeSpan.FromSeconds(2)))
                Assert.Equal(HttpStatusCode.OK, ordinaryResponse.StatusCode);

            first.Dispose();
            await WaitForActiveStreamCountAsync(metrics, measurements, 0, timeout.Token);
            using var recovered = await OpenEventStreamWithRetryAsync(client, jobId, SecondaryApiKey, timeout.Token, version);
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
            Assert.Equal(version, recovered.Version);
            recovered.Dispose();
            await WaitForActiveStreamCountAsync(metrics, measurements, 0, timeout.Token);
            Assert.False(allowObserverToReturn.IsSet);
            if (!throws)
                Assert.False(collection.IsCompleted);
        }
        finally
        {
            allowObserverToReturn.Set();
            first.Dispose();
            if (collection is not null)
                await collection.WaitAsync(TimeSpan.FromSeconds(2));
            if (rejected is not null)
                _ = await Record.ExceptionAsync(async () => (await rejected.WaitAsync(TimeSpan.FromSeconds(2))).Dispose());
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Finalization_HostileMetricObserverCannotRetainPermitOrDelayTerminalResponse(
        bool http2,
        bool terminal,
        bool throws)
    {
        var version = http2 ? HttpVersion.Version20 : HttpVersion.Version11;
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var metrics = CreateMetricListener(measurements);
        using var factory = CreateFactory(globalPermitLimit: 100);
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback, 0,
            listenOptions => listenOptions.Protocols = http2 ? HttpProtocols.Http2 : HttpProtocols.Http1));
        using var bootstrapClient = factory.CreateClient();
        using var client = SseDisconnectTestClient.Create(bootstrapClient.BaseAddress!);
        using var followupClient = SseDisconnectTestClient.Create(bootstrapClient.BaseAddress!);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var jobId = await CreateQueuedJobAsync(client, PrimaryApiKey, version);
        var nextJobId = await CreateQueuedJobAsync(client, PrimaryApiKey, version);
        using var first = await OpenEventStreamAsync(client, jobId, PrimaryApiKey, timeout.Token, version);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(version, first.Version);
        await WaitForActiveStreamCountAsync(metrics, measurements, 1, timeout.Token);

        var instrument = AgentDiagnostics.JobEventStreamsClosed;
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
                throw new InvalidOperationException("test closed metric observer failure");
            allowObserverToReturn.Wait();
        });
        hostile.Start();
        Task? collection = null;
        try
        {
            collection = Task.Factory.StartNew(() => { _ = Record.Exception(hostile.RecordObservableInstruments); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (terminal)
            {
                var store = factory.Services.GetRequiredService<IAgentJobStore>();
                var snapshot = Assert.IsType<AgentJobSnapshot>(await store.LoadJobAsync(jobId, timeout.Token));
                await store.SaveAsync(snapshot with
                {
                    Job = new AgentRunJob
                    {
                        JobId = jobId,
                        Request = snapshot.Job.Request,
                        Status = AgentJobStatus.Succeeded,
                        RunStatus = AgentRunStatus.Succeeded,
                        LastEventSequence = snapshot.Job.LastEventSequence,
                        CreatedAt = snapshot.Job.CreatedAt,
                        CompletedAt = DateTimeOffset.UtcNow
                    }
                }, timeout.Token);
            }
            else
            {
                first.Dispose();
                // Explicitly disconnect the transport, not just start HTTP/1.1 response draining.
                client.Dispose();
            }

            await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitForActiveStreamCountAsync(metrics, measurements, 0, timeout.Token);
            using (var ordinary = CreateBearerRequest(HttpMethod.Get, $"/api/jobs/{nextJobId:D}", SecondaryApiKey, version))
            using (var ordinaryResponse = await followupClient.SendAsync(ordinary, timeout.Token).WaitAsync(TimeSpan.FromSeconds(2)))
                Assert.Equal(HttpStatusCode.OK, ordinaryResponse.StatusCode);

            if (terminal)
            {
                var completedBody = await first.Content.ReadAsStringAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Contains("event: progress", completedBody, StringComparison.Ordinal);
            }

            using var recovered = await OpenEventStreamWithRetryAsync(followupClient, nextJobId, SecondaryApiKey, timeout.Token, version);
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
            Assert.Equal(version, recovered.Version);
            await WaitForActiveStreamCountAsync(metrics, measurements, 1, timeout.Token);
            Assert.False(allowObserverToReturn.IsSet);
            if (!throws)
                Assert.False(collection.IsCompleted);
            recovered.Dispose();
            await WaitForActiveStreamCountAsync(metrics, measurements, 0, timeout.Token);
            Assert.False(allowObserverToReturn.IsSet);
        }
        finally
        {
            allowObserverToReturn.Set();
            first.Dispose();
            if (collection is not null)
                await collection.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public void RejectionCounter_PreservesObservableIdentityAndOneUntaggedSeries()
    {
        var instrument = Assert.IsType<ObservableCounter<long>>(AgentDiagnostics.JobEventStreamsRejected);
        Assert.Same(AgentDiagnostics.Meter, instrument.Meter);
        Assert.Equal("CodingAgent", instrument.Meter.Name);
        Assert.Equal("1.0.0", instrument.Meter.Version);
        Assert.Equal("coding_agent.job_events.streams.rejected", instrument.Name);
        Assert.Equal("{stream}", instrument.Unit);
        Assert.True(CollectRejectionTotal() >= 0);
    }

    [Fact]
    public async Task RejectionCounter_ConcurrentRecordingAndRepeatedCollectionPreserveCumulativeTotal()
    {
        var before = CollectRejectionTotal();
        for (var round = 0; round < 3; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
                Assert.True(AgentDiagnostics.TryRecordJobEventStreamRejected()))));
            Assert.Equal(before + (round + 1) * 64, CollectRejectionTotal());
            Assert.Equal(before + (round + 1) * 64, CollectRejectionTotal());
        }
    }

    [Fact]
    public void RejectionCounter_RecordsWithoutListenerAndPreservesTotalAcrossReconnect()
    {
        var before = CollectRejectionTotal();
        Assert.True(AgentDiagnostics.TryRecordJobEventStreamRejected());
        Assert.Equal(before + 1, CollectRejectionTotal());
        Assert.True(AgentDiagnostics.TryRecordJobEventStreamRejected());
        Assert.Equal(before + 2, CollectRejectionTotal());
    }

    [Fact]
    public void RejectionCounter_OpenTelemetrySdkExportsCumulativeLongSumWithoutDynamicTags()
    {
        var before = CollectRejectionTotal();
        var exporter = new StreamMetricExporter(AgentDiagnostics.JobEventStreamsRejectedMetricName);
        using var reader = new PeriodicExportingMetricReader(
            exporter, exportIntervalMilliseconds: int.MaxValue, exportTimeoutMilliseconds: 5_000)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter(AgentDiagnostics.Meter.Name)
            .AddReader(reader)
            .Build();

        long CollectExportedTotal()
        {
            Assert.True(provider.ForceFlush(5_000));
            Assert.True(exporter.Snapshots.TryDequeue(out var snapshot));
            Assert.Empty(exporter.Snapshots);
            Assert.Equal(MetricType.LongSum, snapshot.Type);
            Assert.Equal(AggregationTemporality.Cumulative, snapshot.Temporality);
            Assert.Equal("CodingAgent", snapshot.MeterName);
            Assert.Equal("1.0.0", snapshot.MeterVersion);
            Assert.Equal("{stream}", snapshot.Unit);
            var point = Assert.Single(snapshot.Points);
            Assert.Empty(point.Tags);
            return point.Value;
        }

        Assert.Equal(before, CollectExportedTotal());
        Assert.True(AgentDiagnostics.TryRecordJobEventStreamRejected());
        Assert.True(AgentDiagnostics.TryRecordJobEventStreamRejected());
        Assert.Equal(before + 2, CollectExportedTotal());
        Assert.Equal(before + 2, CollectExportedTotal());
        Assert.Equal(before + 2, CollectRejectionTotal());
    }

    [Fact]
    public void ClosedCounter_PreservesObservableIdentityAndExactlyFiveOutcomeSeries()
    {
        var instrument = Assert.IsType<ObservableCounter<long>>(AgentDiagnostics.JobEventStreamsClosed);
        Assert.Same(AgentDiagnostics.Meter, instrument.Meter);
        Assert.Equal("CodingAgent", instrument.Meter.Name);
        Assert.Equal("1.0.0", instrument.Meter.Version);
        Assert.Equal("coding_agent.job_events.streams.closed", instrument.Name);
        Assert.Equal("{stream}", instrument.Unit);
        Assert.Equal(ClosedOutcomes.Length, CollectClosedTotals().Count);
    }

    [Fact]
    public async Task ClosedCounter_ConcurrentRecordingAndRepeatedCollectionPreserveEachOutcome()
    {
        var expected = CollectClosedTotals();
        for (var round = 0; round < 3; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 64 * ClosedOutcomes.Length).Select(index => Task.Run(() =>
                Assert.True(AgentDiagnostics.TryRecordJobEventStreamClosed(ClosedOutcomes[index % ClosedOutcomes.Length])))));
            foreach (var outcome in ClosedOutcomes)
                expected[outcome] += 64;
            AssertClosedTotalsEqual(expected, CollectClosedTotals());
            AssertClosedTotalsEqual(expected, CollectClosedTotals());
        }
    }

    [Fact]
    public void ClosedCounter_RecordsWithoutListenerAndPreservesTotalsAcrossReconnect()
    {
        var expected = CollectClosedTotals();
        foreach (var outcome in ClosedOutcomes)
        {
            Assert.True(AgentDiagnostics.TryRecordJobEventStreamClosed(outcome));
            expected[outcome]++;
            AssertClosedTotalsEqual(expected, CollectClosedTotals());
        }
        AssertClosedTotalsEqual(expected, CollectClosedTotals());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("TERMINAL")]
    [InlineData("request-123")]
    [InlineData("client_cancelled/credential")]
    public void ClosedCounter_RejectsUnknownOutcomesWithoutChangingAnySeries(string? outcome)
    {
        var before = CollectClosedTotals();
        Assert.False(AgentDiagnostics.TryRecordJobEventStreamClosed(outcome!));
        AssertClosedTotalsEqual(before, CollectClosedTotals());
    }

    [Fact]
    public void ClosedCounter_OpenTelemetrySdkExportsFiveCumulativeLongSumSeries()
    {
        var expected = CollectClosedTotals();
        var exporter = new StreamMetricExporter(AgentDiagnostics.JobEventStreamsClosedMetricName);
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
            Assert.Equal("{stream}", snapshot.Unit);
            Assert.Equal(ClosedOutcomes.Length, snapshot.Points.Count);
            var totals = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var point in snapshot.Points)
            {
                var tag = Assert.Single(point.Tags);
                Assert.Equal("outcome", tag.Key);
                var outcome = Assert.IsType<string>(tag.Value);
                Assert.Contains(outcome, ClosedOutcomes);
                Assert.True(totals.TryAdd(outcome, point.Value));
            }
            return totals;
        }

        AssertClosedTotalsEqual(expected, CollectExportedTotals());
        foreach (var outcome in ClosedOutcomes)
        {
            Assert.True(AgentDiagnostics.TryRecordJobEventStreamClosed(outcome));
            expected[outcome]++;
        }
        AssertClosedTotalsEqual(expected, CollectExportedTotals());
        AssertClosedTotalsEqual(expected, CollectExportedTotals());
        AssertClosedTotalsEqual(expected, CollectClosedTotals());
    }

    private static readonly string[] ClosedOutcomes =
        ["application_stopping", "client_cancelled", "error", "job_missing", "terminal"];

    private static Dictionary<string, long> CollectClosedTotals()
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        var instrument = AgentDiagnostics.JobEventStreamsClosed;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, current) =>
        {
            if (ReferenceEquals(published, instrument))
                current.EnableMeasurementEvents(published);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var tag = Assert.Single(tags.ToArray());
            Assert.Equal("outcome", tag.Key);
            var outcome = Assert.IsType<string>(tag.Value);
            Assert.Contains(outcome, ClosedOutcomes);
            Assert.True(value >= 0);
            Assert.True(totals.TryAdd(outcome, value));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        Assert.Equal(ClosedOutcomes.Length, totals.Count);
        return totals;
    }

    private static void AssertClosedTotalsEqual(
        IReadOnlyDictionary<string, long> expected,
        IReadOnlyDictionary<string, long> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (outcome, value) in expected)
            Assert.Equal(value, actual[outcome]);
    }

    private static long CollectRejectionTotal()
    {
        var values = new List<long>();
        var instrument = AgentDiagnostics.JobEventStreamsRejected;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, current) =>
        {
            if (ReferenceEquals(published, instrument))
                current.EnableMeasurementEvents(published);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Assert.True(tags.IsEmpty);
            Assert.True(value >= 0);
            values.Add(value);
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return Assert.Single(values);
    }

    private sealed record StreamExportPoint(long Value, KeyValuePair<string, object?>[] Tags);

    private sealed record StreamExportSnapshot(
        MetricType Type,
        AggregationTemporality Temporality,
        string MeterName,
        string? MeterVersion,
        string? Unit,
        List<StreamExportPoint> Points);

    private sealed class StreamMetricExporter(string metricName) : BaseExporter<Metric>
    {
        public ConcurrentQueue<StreamExportSnapshot> Snapshots { get; } = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name != metricName)
                    continue;
                var points = new List<StreamExportPoint>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags)
                        tags.Add(tag);
                    points.Add(new StreamExportPoint(point.GetSumLong(), tags.ToArray()));
                }
                Snapshots.Enqueue(new StreamExportSnapshot(
                    metric.MetricType, metric.Temporality, metric.MeterName, metric.MeterVersion, metric.Unit, points));
            }
            return ExportResult.Success;
        }
    }

    private static MeterListener CreateMetricListener(
        ConcurrentQueue<CapturedMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    AgentDiagnostics.JobEventStreamsActiveMetricName or
                    AgentDiagnostics.JobEventStreamsRejectedMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, value)));
        listener.Start();
        return listener;
    }

    private static WebApplicationFactory<Program> CreateFactory(
        int globalPermitLimit,
        ConcurrentQueue<string>? eventStreamConnectionIds = null) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentHost:Role", "Combined");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentHost:Role"] = "Combined",
                    ["AgentJobs:MaxConcurrentEventStreams"] = "1",
                    ["AgentJobs:EventStreamRetryAfterSeconds"] = "1",
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:Credentials:0:ApiKey"] = PrimaryApiKey,
                    ["AgentApi:Credentials:0:CredentialIdSha256"] =
                        "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                    ["AgentApi:Credentials:0:TenantIdSha256"] = TenantIdSha256,
                    ["AgentApi:Credentials:0:PrincipalIdSha256"] = PrincipalIdSha256,
                    ["AgentApi:Credentials:0:Scopes:0"] = nameof(AgentApiScope.JobsSubmit),
                    ["AgentApi:Credentials:0:Scopes:1"] = nameof(AgentApiScope.JobsRead),
                    ["AgentApi:Credentials:0:Scopes:2"] = nameof(AgentApiScope.JobsControl),
                    ["AgentApi:Credentials:1:ApiKey"] = SecondaryApiKey,
                    ["AgentApi:Credentials:1:CredentialIdSha256"] =
                        "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd",
                    ["AgentApi:Credentials:1:TenantIdSha256"] = TenantIdSha256,
                    ["AgentApi:Credentials:1:PrincipalIdSha256"] = PrincipalIdSha256,
                    ["AgentApi:Credentials:1:Scopes:0"] = nameof(AgentApiScope.JobsSubmit),
                    ["AgentApi:Credentials:1:Scopes:1"] = nameof(AgentApiScope.JobsRead),
                    ["AgentApi:Credentials:1:Scopes:2"] = nameof(AgentApiScope.JobsControl),
                    ["AgentApi:GlobalPermitLimit"] = globalPermitLimit.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["AgentApi:JobSubmissionPermitLimit"] = "100",
                    ["AgentApi:RateLimitWindowSeconds"] = "3600"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentJobStore>();
                services.AddSingleton<IAgentJobStore, QueuedDurableJobStore>();
                if (eventStreamConnectionIds is not null)
                {
                    services.AddSingleton(eventStreamConnectionIds);
                    services.AddSingleton<IStartupFilter, EventStreamConnectionCaptureStartupFilter>();
                }
            });
        });

    private static async Task<Guid> CreateQueuedJobAsync(
        HttpClient client,
        string apiKey,
        Version? version = null)
    {
        using var request = CreateBearerRequest(HttpMethod.Post, "/api/jobs", apiKey, version);
        request.Content = JsonContent.Create(new
        {
            task = "Hold a durable API-only job for SSE concurrency testing",
            projectPath = Path.GetTempPath(),
            sourceIdentity = "tenant-a/storage-7/repository-stream-budget",
            requireHumanApproval = false
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("jobId").GetGuid();
    }

    private static async Task<HttpResponseMessage> OpenEventStreamAsync(
        HttpClient client,
        Guid jobId,
        string apiKey,
        CancellationToken cancellationToken,
        Version? version = null)
    {
        using var request = CreateBearerRequest(
            HttpMethod.Get,
            $"/api/jobs/{jobId:D}/events",
            apiKey,
            version);
        return await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
    }

    private static async Task<HttpResponseMessage> OpenEventStreamWithRetryAsync(
        HttpClient client,
        Guid jobId,
        string apiKey,
        CancellationToken cancellationToken,
        Version? version = null)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var response = await OpenEventStreamAsync(
                client,
                jobId,
                apiKey,
                cancellationToken,
                version);
            if (response.StatusCode == HttpStatusCode.OK)
                return response;

            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            response.Dispose();
            await Task.Delay(25, cancellationToken);
        }

        throw new Xunit.Sdk.XunitException("Released SSE concurrency permit was not admitted again.");
    }

    private static HttpRequestMessage CreateBearerRequest(
        HttpMethod method,
        string path,
        string apiKey,
        Version? version = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (version is not null)
        {
            request.Version = version;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    private static async Task WaitForActiveStreamCountAsync(
        MeterListener listener,
        ConcurrentQueue<CapturedMeasurement> measurements,
        long expected,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            listener.RecordObservableInstruments();
            var latest = measurements
                .Where(measurement => measurement.Name == AgentDiagnostics.JobEventStreamsActiveMetricName)
                .Select(measurement => (long?)measurement.Value)
                .LastOrDefault();
            if (latest == expected)
                return;

            await Task.Delay(20, cancellationToken);
        }

        var observed = measurements
            .Where(measurement => measurement.Name == AgentDiagnostics.JobEventStreamsActiveMetricName)
            .Select(measurement => (long?)measurement.Value)
            .LastOrDefault();
        throw new Xunit.Sdk.XunitException(
            $"Expected active SSE stream gauge {expected}, observed {observed?.ToString() ?? "<missing>"}.");
    }

    private sealed class QueuedDurableJobStore : IAgentJobStore
    {
        private readonly ConcurrentDictionary<Guid, AgentJobSnapshot> _jobs = new();
        private readonly object _createSync = new();

        public bool SupportsDistributedLeases => true;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken) =>
            Task.FromResult(_jobs.TryGetValue(jobId, out var snapshot) ? snapshot : null);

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

            return Task.FromResult<IReadOnlyList<AgentJobEvent>>(
                _jobs.TryGetValue(jobId, out var snapshot) && snapshot.Owner == owner
                    ? snapshot.Events
                        .Where(item => item.Sequence > afterSequence)
                        .OrderBy(item => item.Sequence)
                        .Take(maxCount)
                        .ToArray()
                    : []);
        }

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            _jobs[snapshot.Job.JobId] = snapshot;
            return Task.CompletedTask;
        }

        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(
            AgentJobSnapshot snapshot,
            int maxActiveJobs,
            int maxAttemptsPerLineage,
            CancellationToken cancellationToken)
        {
            if (maxAttemptsPerLineage <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerLineage));

            lock (_createSync)
            {
                if (_jobs.Values.Count(item => !item.Job.IsTerminal) >= maxActiveJobs)
                    return Task.FromResult(AgentJobCreateResult.CapacityExceeded());

                return Task.FromResult(_jobs.TryAdd(snapshot.Job.JobId, snapshot)
                    ? AgentJobCreateResult.Created(snapshot)
                    : AgentJobCreateResult.Conflict());
            }
        }

        public Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            Task.FromResult<AgentJobLease?>(null);
    }

    private sealed class EventStreamConnectionCaptureStartupFilter(
        ConcurrentQueue<string> connectionIds) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            application =>
            {
                application.Use(async (context, nextMiddleware) =>
                {
                    if (context.Request.Path.Value?.EndsWith(
                            "/events",
                            StringComparison.Ordinal) == true)
                    {
                        connectionIds.Enqueue(context.Connection.Id);
                    }

                    await nextMiddleware();
                });
                next(application);
            };
    }

    private sealed record CapturedMeasurement(string Name, long Value);
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class JobEventStreamMetricsCollection
{
    public const string Name = "Job event stream metrics";
}
