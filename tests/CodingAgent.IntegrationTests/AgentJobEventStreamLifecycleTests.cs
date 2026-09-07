using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Controllers;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Security;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(JobEventStreamMetricsCollection.Name)]
public sealed class AgentJobEventStreamLifecycleTests
{
    [Fact]
    public async Task ApplicationStopping_CancelsInFlightStoreRead_AndReturnsRetryable503BeforeResponseStarts()
    {
        var jobId = Guid.NewGuid();
        var store = new LifecycleStore(CreateQueuedSnapshot(jobId), blockEventRead: true);
        using var lifetime = new TestHostApplicationLifetime();
        using var listener = CreateMetricListener(out var measurements);
        var beforeClosed = CollectClosedTotals(listener, measurements);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = CreateController(
            manager,
            lifetime,
            new AgentJobOptions { EventStreamRetryAfterSeconds = 7 });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var streamTask = controller.Events(jobId, cancellationToken: timeout.Token);
        await store.EventReadStarted.Task.WaitAsync(timeout.Token);
        lifetime.StopApplication();
        await streamTask.WaitAsync(timeout.Token);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, controller.Response.StatusCode);
        Assert.Equal("7", controller.Response.Headers.RetryAfter);
        controller.Response.Body.Position = 0;
        using var problem = await JsonDocument.ParseAsync(controller.Response.Body, cancellationToken: timeout.Token);
        Assert.Equal(
            "Agent event stream service is stopping",
            problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(
            "event_stream_stopping",
            problem.RootElement.GetProperty("code").GetString());
        AssertOnlyCloseIncrement(beforeClosed, CollectClosedTotals(listener, measurements), "application_stopping");
    }

    [Fact]
    public async Task ApplicationStopping_BestEffort503WriteFailure_DoesNotEscapeOrMisclassify()
    {
        var jobId = Guid.NewGuid();
        var store = new LifecycleStore(CreateQueuedSnapshot(jobId), blockEventRead: true);
        using var lifetime = new TestHostApplicationLifetime();
        using var listener = CreateMetricListener(out var measurements);
        var beforeClosed = CollectClosedTotals(listener, measurements);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = CreateController(
            manager,
            lifetime,
            new AgentJobOptions { EventStreamRetryAfterSeconds = 7 },
            new ThrowingResponseStream());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var streamTask = controller.Events(jobId, cancellationToken: timeout.Token);
        await store.EventReadStarted.Task.WaitAsync(timeout.Token);
        lifetime.StopApplication();
        await streamTask.WaitAsync(timeout.Token);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, controller.Response.StatusCode);
        Assert.Equal("7", controller.Response.Headers.RetryAfter);
        AssertOnlyCloseIncrement(beforeClosed, CollectClosedTotals(listener, measurements), "application_stopping");
    }

    [Fact]
    public async Task ClientDisconnectIoFailure_IsClosedWithoutUnhandledError()
    {
        var jobId = Guid.NewGuid();
        var eventPage = new[]
        {
            new AgentJobEvent
            {
                JobId = jobId,
                Sequence = 1,
                Progress = new AgentRunProgress { EventType = "job.started", Message = "started" }
            }
        };
        var store = new LifecycleStore(CreateQueuedSnapshot(jobId), firstEventPage: eventPage);
        using var lifetime = new TestHostApplicationLifetime();
        using var listener = CreateMetricListener(out var measurements);
        var beforeClosed = CollectClosedTotals(listener, measurements);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        using var disconnected = new CancellationTokenSource();
        var controller = CreateController(
            manager,
            lifetime,
            new AgentJobOptions(),
            new ThrowingResponseStream(disconnected.Cancel));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await controller.Events(jobId, cancellationToken: disconnected.Token).WaitAsync(timeout.Token);

        Assert.Equal(StatusCodes.Status200OK, controller.Response.StatusCode);
        AssertOnlyCloseIncrement(beforeClosed, CollectClosedTotals(listener, measurements), "client_cancelled");
    }

    [Fact]
    public async Task JobRemovedAfterAdmission_ClosesWithoutHeartbeatOrInfinitePolling()
    {
        var jobId = Guid.NewGuid();
        var store = new LifecycleStore(CreateQueuedSnapshot(jobId), removeAfterInitialRead: true);
        using var lifetime = new TestHostApplicationLifetime();
        using var listener = CreateMetricListener(out var measurements);
        var beforeClosed = CollectClosedTotals(listener, measurements);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = CreateController(manager, lifetime, new AgentJobOptions());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await controller.Events(jobId, cancellationToken: timeout.Token).WaitAsync(timeout.Token);

        Assert.Equal(StatusCodes.Status200OK, controller.Response.StatusCode);
        Assert.Equal("text/event-stream", controller.Response.ContentType);
        Assert.Equal(1, store.EventPageReadCount);
        Assert.Equal(2, store.JobReadCount);
        Assert.Equal(0, controller.Response.Body.Length);
        AssertOnlyCloseIncrement(beforeClosed, CollectClosedTotals(listener, measurements), "job_missing");
    }

    [Fact]
    public async Task TerminalSse_DisablesServerBufferingAndPinsStreamingHeadersBeforeFirstWrite()
    {
        var jobId = Guid.NewGuid();
        var store = new LifecycleStore(new AgentJobSnapshot(
            new AgentRunJob
            {
                JobId = jobId,
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded,
                CreatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow
            },
            []));
        using var lifetime = new TestHostApplicationLifetime();
        using var listener = CreateMetricListener(out var measurements);
        var beforeClosed = CollectClosedTotals(listener, measurements);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = CreateController(manager, lifetime, new AgentJobOptions());
        var innerFeature = Assert.IsAssignableFrom<IHttpResponseBodyFeature>(
            controller.HttpContext.Features.Get<IHttpResponseBodyFeature>());
        var trackingFeature = new TrackingResponseBodyFeature(innerFeature);
        controller.HttpContext.Features.Set<IHttpResponseBodyFeature>(trackingFeature);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await controller.Events(jobId, cancellationToken: timeout.Token).WaitAsync(timeout.Token);

        Assert.True(trackingFeature.DisableBufferingCalled);
        Assert.Equal(StatusCodes.Status200OK, controller.Response.StatusCode);
        Assert.Equal("text/event-stream", controller.Response.ContentType);
        Assert.Equal("no-store, no-cache, no-transform", controller.Response.Headers.CacheControl);
        Assert.Equal("identity", controller.Response.Headers.ContentEncoding);
        Assert.Equal("no", controller.Response.Headers["X-Accel-Buffering"]);
        Assert.Equal("Last-Event-ID", Assert.Single(controller.Response.Headers.Vary));
        Assert.Equal(2, store.JobReadCount);
        Assert.Equal(1, store.EventPageReadCount);
        AssertOnlyCloseIncrement(beforeClosed, CollectClosedTotals(listener, measurements), "terminal");
    }

    [Fact]
    public async Task ResponseWriteFailure_PreservesOriginalExceptionAndRecordsOnlyErrorOutcome()
    {
        var jobId = Guid.NewGuid();
        var store = new LifecycleStore(CreateQueuedSnapshot(jobId), firstEventPage:
        [
            new AgentJobEvent
            {
                JobId = jobId,
                Sequence = 1,
                Progress = new AgentRunProgress { EventType = "job.started", Message = "started" }
            }
        ]);
        using var lifetime = new TestHostApplicationLifetime();
        using var listener = CreateMetricListener(out var measurements);
        var beforeClosed = CollectClosedTotals(listener, measurements);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var original = new InvalidOperationException("test response write failure");
        var controller = CreateController(manager, lifetime, new AgentJobOptions(),
            new ThrowingResponseStream(() => throw original));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => controller.Events(jobId, cancellationToken: timeout.Token).WaitAsync(timeout.Token));

        Assert.Same(original, thrown);
        AssertOnlyCloseIncrement(beforeClosed, CollectClosedTotals(listener, measurements), "error");
    }

    private static Dictionary<string, long> CollectClosedTotals(
        MeterListener listener,
        ConcurrentQueue<CapturedMeasurement> measurements)
    {
        _ = AgentDiagnostics.JobEventStreamsClosed;
        measurements.Clear();
        listener.RecordObservableInstruments();
        Assert.Equal(5, measurements.Count);
        return measurements.ToDictionary(measurement => measurement.Outcome!, measurement => measurement.Value);
    }

    private static void AssertOnlyCloseIncrement(
        IReadOnlyDictionary<string, long> before,
        IReadOnlyDictionary<string, long> after,
        string incrementedOutcome)
    {
        Assert.Equal(before.Count, after.Count);
        Assert.Contains(incrementedOutcome, before.Keys);
        foreach (var (outcome, value) in before)
            Assert.Equal(value + (outcome == incrementedOutcome ? 1 : 0), after[outcome]);
    }

    private static AgentJobsController CreateController(
        AgentJobManager manager,
        IHostApplicationLifetime lifetime,
        AgentJobOptions options,
        Stream? responseBody = null)
    {
        var controller = new AgentJobsController(
            manager,
            new AgentApiOptions(),
            new SourceIdentityBindingVerifier(new SourceMutationLockOptions()),
            applicationLifetime: lifetime,
            jobOptions: options,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.Response.Body = responseBody ?? new MemoryStream();
        return controller;
    }

    private static MeterListener CreateMetricListener(
        out ConcurrentQueue<CapturedMeasurement> measurements)
    {
        measurements = new ConcurrentQueue<CapturedMeasurement>();
        var captured = measurements;
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.JobEventStreamsClosedMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome")
                    outcome = tag.Value as string;
            }
            captured.Enqueue(new CapturedMeasurement(instrument.Name, value, outcome));
        });
        listener.Start();
        return listener;
    }

    private static AgentJobSnapshot CreateQueuedSnapshot(Guid jobId) => new(
        new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Queued,
            RunStatus = AgentRunStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        },
        []);

    private sealed class LifecycleStore(
        AgentJobSnapshot initialSnapshot,
        bool blockEventRead = false,
        bool removeAfterInitialRead = false,
        IReadOnlyList<AgentJobEvent>? firstEventPage = null) : IAgentJobStore
    {
        public bool SupportsDistributedLeases => true;
        public TaskCompletionSource EventReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int EventPageReadCount { get; private set; }
        public int JobReadCount { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            JobReadCount++;
            var exists = jobId == initialSnapshot.Job.JobId &&
                (!removeAfterInitialRead || JobReadCount == 1);
            return Task.FromResult<AgentJobSnapshot?>(exists ? initialSnapshot : null);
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

        public async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            AgentResourceOwner owner,
            CancellationToken cancellationToken)
        {
            EventPageReadCount++;
            EventReadStarted.TrySetResult();
            if (blockEventRead)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (initialSnapshot.Owner != owner)
                return [];

            return EventPageReadCount == 1 && firstEventPage is not null
                ? firstEventPage
                : [];
        }

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class TrackingResponseBodyFeature(IHttpResponseBodyFeature inner) : IHttpResponseBodyFeature
    {
        public bool DisableBufferingCalled { get; private set; }
        public Stream Stream => inner.Stream;
        public PipeWriter Writer => inner.Writer;

        public void DisableBuffering()
        {
            DisableBufferingCalled = true;
            inner.DisableBuffering();
        }

        public Task StartAsync(CancellationToken cancellationToken = default) =>
            inner.StartAsync(cancellationToken);

        public Task SendFileAsync(
            string path,
            long offset,
            long? count,
            CancellationToken cancellationToken = default) =>
            inner.SendFileAsync(path, offset, count, cancellationToken);

        public Task CompleteAsync() => inner.CompleteAsync();
    }

    private sealed class ThrowingResponseStream(Action? beforeThrow = null) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            beforeThrow?.Invoke();
            throw new IOException("Simulated disconnected response body.");
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            beforeThrow?.Invoke();
            return ValueTask.FromException(new IOException("Simulated disconnected response body."));
        }
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        // Event-stream shutdown tests run after host startup has completed.
        public CancellationToken ApplicationStarted => new(canceled: true);
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }

    private sealed record CapturedMeasurement(string Name, long Value, string? Outcome);
}
