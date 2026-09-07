using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(JobRunCompletionTelemetryCollection.Name)]
public sealed class JobSubmissionTelemetryTests : IDisposable
{
    private readonly string _storage = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-submission-telemetry-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DurableCommittedCreate_HostileObserverCannotReplaceSuccessOrLoseProjection()
    {
        var store = new RecordingDurableStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, maxQueueDepth: 1);
        var observations = 0;
        string? observedStorage = null;
        using var listener = CreateHostileListener(
            AgentDiagnostics.JobsCreatedMetricName,
            (_, tags) =>
            {
                Assert.Equal(1, tags.Length);
                Assert.Equal("storage", tags[0].Key);
                observedStorage = Assert.IsType<string>(tags[0].Value);
                Interlocked.Increment(ref observations);
            });

        var created = await manager.CreateAsync(
            CreateRequest("durable create remains authoritative"),
            parentJobId: null,
            CancellationToken.None);

        Assert.Equal(1, Volatile.Read(ref observations));
        Assert.Equal("durable", observedStorage);
        Assert.Equal(AgentJobStatus.Queued, created.Status);
        Assert.NotNull(await store.LoadJobAsync(created.JobId, CancellationToken.None));
        Assert.Equal(
            created.JobId,
            (await manager.GetAsync(created.JobId, CancellationToken.None))?.JobId);
    }

    [Fact]
    public async Task LocalCommittedCreate_HostileObserverCannotReleaseAdmissionOrOrphanQueueSignal()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, maxQueueDepth: 1);
        var observations = 0;
        string? observedStorage = null;
        using var listener = CreateHostileListener(
            AgentDiagnostics.JobsCreatedMetricName,
            (_, tags) =>
            {
                Assert.Equal(1, tags.Length);
                Assert.Equal("storage", tags[0].Key);
                observedStorage = Assert.IsType<string>(tags[0].Value);
                Interlocked.Increment(ref observations);
            });

        var created = await manager.CreateAsync(
            CreateRequest("local create remains queued"),
            parentJobId: null,
            idempotencyKey: "hostile-listener-local-create",
            CancellationToken.None);

        Assert.Equal(1, Volatile.Read(ref observations));
        Assert.Equal("local", observedStorage);
        Assert.False(created.Replayed);
        Assert.Equal(AgentJobStatus.Queued, created.Job.Status);
        Assert.Equal(0, GetAdmissionSlots(manager).CurrentCount);
        Assert.True(LocalQueueContains(manager, created.Job.JobId));
        Assert.Equal(
            created.Job.JobId,
            (await manager.GetAsync(created.Job.JobId, CancellationToken.None))?.JobId);
        Assert.Single(await store.LoadAsync(CancellationToken.None));

        var queueFull = await Assert.ThrowsAsync<AgentJobQueueFullException>(() =>
            manager.CreateAsync(
                CreateRequest("must remain blocked by first committed job"),
                parentJobId: null,
                idempotencyKey: "hostile-listener-second-create",
                CancellationToken.None));
        Assert.Equal(1, queueFull.Capacity);
        Assert.Single(await store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task LocalAdmissionDivergence_HostileObserverCannotReplaceStableQueueFullContract()
    {
        var store = new FileAgentJobStore(_storage, NullLogger<FileAgentJobStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, maxQueueDepth: 1);
        var admission = GetAdmissionSlots(manager);
        Assert.True(await admission.WaitAsync(0));
        var observations = 0;
        using var listener = CreateHostileListener(
            AgentDiagnostics.JobLocalAdmissionUnavailableMetricName,
            (_, tags) =>
            {
                Assert.Equal(0, tags.Length);
                Interlocked.Increment(ref observations);
            });

        try
        {
            var queueFull = await Assert.ThrowsAsync<AgentJobQueueFullException>(() =>
                manager.CreateAsync(
                    CreateRequest("preserve local admission rejection"),
                    parentJobId: null,
                    idempotencyKey: "hostile-listener-local-admission",
                    CancellationToken.None));

            Assert.Equal(1, queueFull.Capacity);
            Assert.Equal(1, Volatile.Read(ref observations));
            Assert.Empty(await store.LoadAsync(CancellationToken.None));
            Assert.Equal(0, admission.CurrentCount);
        }
        finally
        {
            admission.Release();
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("sql")]
    [InlineData("LOCAL")]
    [InlineData("remote")]
    public void JobCreatedWrapper_RejectsUnknownStorageWithoutPublishing(string storage)
    {
        var observations = 0;
        using var listener = CreateCountingListener(
            AgentDiagnostics.JobsCreatedMetricName,
            () => Interlocked.Increment(ref observations));

        Assert.False(AgentDiagnostics.TryRecordJobCreated(storage));
        Assert.Equal(0, Volatile.Read(ref observations));
    }

    public void Dispose()
    {
        if (Directory.Exists(_storage))
            Directory.Delete(_storage, recursive: true);
    }

    private AgentRunRequest CreateRequest(string task) => new()
    {
        ConversationId = Guid.NewGuid(),
        Task = task,
        ProjectPath = _storage
    };

    private static AgentJobManager CreateManager(
        ServiceProvider services,
        IAgentJobStore store,
        int maxQueueDepth) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions
            {
                MaxQueueDepth = maxQueueDepth,
                MaxConcurrentJobs = 1
            },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

    private static MeterListener CreateHostileListener(
        string metricName,
        Action<long, ReadOnlySpan<KeyValuePair<string, object?>>> observed)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == metricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            observed(value, tags);
            throw new InvalidOperationException("simulated hostile job-submission observer");
        });
        listener.Start();
        return listener;
    }

    private static MeterListener CreateCountingListener(string metricName, Action observed)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == metricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => observed());
        listener.Start();
        return listener;
    }

    private static SemaphoreSlim GetAdmissionSlots(AgentJobManager manager) =>
        (SemaphoreSlim)typeof(AgentJobManager)
            .GetField("_admissionSlots", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;

    private static bool LocalQueueContains(AgentJobManager manager, Guid jobId)
    {
        var queue = typeof(AgentJobManager)
            .GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        var index = Assert.IsAssignableFrom<IDictionary>(queue.GetType()
            .GetField("_index", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(queue));
        return index.Contains(jobId);
    }

    private sealed class RecordingDurableStore : IAgentJobStore
    {
        private readonly ConcurrentDictionary<Guid, AgentJobSnapshot> _snapshots = new();

        public bool SupportsDistributedLeases => true;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>(_snapshots.Values.ToArray());

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken) =>
            Task.FromResult(_snapshots.TryGetValue(jobId, out var snapshot) ? snapshot : null);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            _snapshots[snapshot.Job.JobId] = snapshot;
            return Task.CompletedTask;
        }
    }
}
