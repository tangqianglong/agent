using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class DurableClaimBackoffTests
{
    [Fact]
    public void FailureDelay_DoublesUntilConfiguredCap()
    {
        var backoff = new DurableClaimBackoff(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(800),
            jitterRatio: 0);

        var delays = Enumerable.Range(0, 6)
            .Select(_ => backoff.GetNextFailureDelay())
            .ToArray();

        Assert.Equal(
            [
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromMilliseconds(200),
                TimeSpan.FromMilliseconds(400),
                TimeSpan.FromMilliseconds(800),
                TimeSpan.FromMilliseconds(800),
                TimeSpan.FromMilliseconds(800)
            ],
            delays);
        Assert.Equal(6, backoff.ConsecutiveFailures);
    }

    [Fact]
    public void Reset_AfterSuccessfulClaimRestartsFailureSequence()
    {
        var backoff = new DurableClaimBackoff(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(5),
            jitterRatio: 0);

        Assert.Equal(TimeSpan.FromMilliseconds(100), backoff.GetNextFailureDelay());
        Assert.Equal(TimeSpan.FromMilliseconds(200), backoff.GetNextFailureDelay());

        backoff.Reset();

        Assert.Equal(0, backoff.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromMilliseconds(100), backoff.GetNextFailureDelay());
    }

    [Fact]
    public void Jitter_StaysWithinConfiguredRangeAndNeverExceedsCap()
    {
        var samples = new Queue<double>([0, 1, 1, 1]);
        var backoff = new DurableClaimBackoff(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(250),
            jitterRatio: 0.2,
            nextRandomDouble: () => samples.Dequeue());

        Assert.Equal(TimeSpan.FromMilliseconds(80), backoff.GetIdleDelay());
        Assert.Equal(TimeSpan.FromMilliseconds(120), backoff.GetNextFailureDelay());
        Assert.Equal(TimeSpan.FromMilliseconds(240), backoff.GetNextFailureDelay());
        Assert.Equal(TimeSpan.FromMilliseconds(250), backoff.GetNextFailureDelay());
    }

    [Fact]
    public async Task StopAsync_CancelsLongClaimFailureBackoff()
    {
        var store = new AlwaysFailingClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions
            {
                MaxConcurrentJobs = 1,
                MaxQueueDepth = 10,
                MaxEventsPerJob = 100,
                LeaseDurationSeconds = 90,
                LeaseHeartbeatSeconds = 20,
                DurablePollIntervalMilliseconds = 30_000,
                DurablePollMaxBackoffSeconds = 30,
                DurablePollJitterRatio = 0,
                WorkerId = "backoff-cancellation-test"
            },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Worker });

        await manager.StartAsync(CancellationToken.None);
        await store.FirstFailureObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
    }

    private sealed class AlwaysFailingClaimStore : IAgentJobStore
    {
        public bool SupportsDistributedLeases => true;

        public TaskCompletionSource FirstFailureObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) => FailClaim();

        public Task<AgentJobLease?> TryClaimNextDecisionAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) => FailClaim();

        private Task<AgentJobLease?> FailClaim()
        {
            FirstFailureObserved.TrySetResult();
            return Task.FromException<AgentJobLease?>(new InvalidOperationException("simulated SQL outage"));
        }
    }
}
