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

[Collection(DurableLeaseLossTelemetryCollection.Name)]
public sealed class DurableLeaseLossTelemetryTests
{
    [Fact]
    public async Task CancellationReconciliation_HostileLeaseLossObserverCannotBlockAuthorityConvergence()
    {
        var jobId = Guid.NewGuid();
        var stale = new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Running,
            RunStatus = AgentRunStatus.Developing,
            LastEventSequence = 4,
            CurrentMessage = "stale-local-lease"
        }, []);
        var authoritative = new AgentJobSnapshot(new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Running,
            RunStatus = AgentRunStatus.Developing,
            LastEventSequence = 9,
            CancellationRequested = true,
            CurrentMessage = "durable-authority"
        }, []);
        var store = new ProjectionDurableStore(authoritative);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: DisabledWorkerExecutionAdmissionGate.Instance,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Api });
        var staleState = CreateManagedLeasedState(manager, stale);
        AddManagedState(manager, jobId, staleState);

        var observations = 0;
        var observedTagCount = -1;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.LeaseLossMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            if (instrument.Name != AgentDiagnostics.LeaseLossMetricName)
                return;

            Volatile.Write(ref observedTagCount, tags.Length);
            Interlocked.Increment(ref observations);
            throw new InvalidOperationException("simulated hostile durable lease-loss observer");
        });
        listener.Start();

        var reconciled = await InvokeReloadAfterCancellationConflictAsync(
            manager,
            jobId,
            AgentResourceOwner.LocalDevelopment);

        Assert.NotNull(reconciled);
        Assert.Equal("durable-authority", reconciled.Job.CurrentMessage);
        Assert.Equal(1, Volatile.Read(ref observations));
        Assert.Equal(0, Volatile.Read(ref observedTagCount));
        Assert.True(GetCancellation(staleState).IsCancellationRequested);
        Assert.Null(GetProperty(staleState, "Lease"));
        Assert.Equal(1, GetIntField(staleState, "LeaseLost"));

        var cachedState = GetManagedState(manager, jobId);
        Assert.NotSame(staleState, cachedState);
        Assert.Equal("durable-authority", GetJob(cachedState).CurrentMessage);
        Assert.True(GetJob(cachedState).CancellationRequested);
    }

    private static object CreateManagedLeasedState(AgentJobManager manager, AgentJobSnapshot snapshot)
    {
        // These managers use TimeProvider.System; lease age must use that same monotonic clock.
        var leaseStarted = TimeProvider.System.GetTimestamp();
        var lease = new AgentJobLease(
            snapshot,
            "test-worker",
            17,
            DateTimeOffset.UtcNow.AddMinutes(1),
            CancellationRequested: false);
        return typeof(AgentJobManager)
            .GetMethod("CreateManagedJob", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, [lease, leaseStarted])!;
    }

    private static void AddManagedState(AgentJobManager manager, Guid jobId, object state)
    {
        var jobs = GetJobs(manager);
        var added = (bool)jobs.GetType()
            .GetMethod("TryAdd", [typeof(Guid), state.GetType()])!
            .Invoke(jobs, [jobId, state])!;
        Assert.True(added);
    }

    private static object GetManagedState(AgentJobManager manager, Guid jobId)
    {
        var jobs = GetJobs(manager);
        return jobs.GetType().GetProperty("Item")!.GetValue(jobs, [jobId])!;
    }

    private static object GetJobs(AgentJobManager manager) =>
        typeof(AgentJobManager)
            .GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;

    private static async Task<AgentJobSnapshot?> InvokeReloadAfterCancellationConflictAsync(
        AgentJobManager manager,
        Guid jobId,
        AgentResourceOwner owner)
    {
        var task = (Task<AgentJobSnapshot?>)typeof(AgentJobManager)
            .GetMethod("ReloadAfterCancellationConflictAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, [jobId, owner, CancellationToken.None])!;
        return await task;
    }

    private static CancellationTokenSource GetCancellation(object state) =>
        (CancellationTokenSource)GetProperty(state, "Cancellation")!;

    private static AgentRunJob GetJob(object state) =>
        (AgentRunJob)GetProperty(state, "Job")!;

    private static object? GetProperty(object state, string name) =>
        state.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)!.GetValue(state);

    private static int GetIntField(object state, string name) =>
        (int)state.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public)!.GetValue(state)!;

    private sealed class ProjectionDurableStore(AgentJobSnapshot snapshot) : IAgentJobStore
    {
        private readonly ConcurrentDictionary<Guid, AgentJobSnapshot> _snapshots =
            new(new[] { new KeyValuePair<Guid, AgentJobSnapshot>(snapshot.Job.JobId, snapshot) });

        public bool SupportsDistributedLeases => true;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>(_snapshots.Values.ToArray());

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken) =>
            Task.FromResult(_snapshots.TryGetValue(jobId, out var value) ? value : null);

        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken)
        {
            _snapshots[value.Job.JobId] = value;
            return Task.CompletedTask;
        }
    }
}
