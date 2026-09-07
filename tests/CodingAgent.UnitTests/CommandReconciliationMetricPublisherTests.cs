using System.Collections.Concurrent;
using System.Reflection;
using CodingAgent.Application.Observability;

namespace CodingAgent.UnitTests;

[Collection(DurableCommandTelemetryCollection.Name)]
public sealed class CommandReconciliationMetricPublisherTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65)]
    public void Constructor_RejectsCapacityOutsideHardLimit(int capacity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new CommandReconciliationMetricPublisher((_, _) => true, capacity));

    [Fact]
    public void Constructor_RejectsNullRecorder() =>
        Assert.Throws<ArgumentNullException>(() => new CommandReconciliationMetricPublisher(null!));

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("Completed", 1)]
    [InlineData("tenant-controlled", 1)]
    [InlineData("failure", 1)]
    [InlineData("completed", -1)]
    [InlineData("completed", double.NaN)]
    [InlineData("completed", double.PositiveInfinity)]
    public async Task InvalidSamples_DoNotReserveOrPublishOrCreateHealthSeries(string? outcome, double duration)
    {
        var publisher = new CommandReconciliationMetricPublisher((_, _) => throw new InvalidOperationException());
        Assert.False(publisher.TryPublish(outcome!, duration));
        publisher.Complete();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, publisher.Pending);
        Assert.Equal(0, publisher.Published);
        Assert.Equal(0, publisher.Failed);
        Assert.Equal(0, publisher.Rejected);
    }

    [Fact]
    public async Task BlockedConsumer_RetainedBoundIncludesActiveSampleAndHasNoCapacityWaiters()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var publisher = new CommandReconciliationMetricPublisher((_, _) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            release.Wait();
            return true;
        });
        try
        {
            Assert.True(publisher.TryPublish("completed", 0));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var accepted = 0;
            Parallel.For(0, 1_000, i =>
            {
                if (publisher.TryPublish("completed", i)) Interlocked.Increment(ref accepted);
            });
            Assert.Equal(63, accepted);
            Assert.Equal(64, publisher.Pending);
            Assert.Equal(937, publisher.Rejected);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(0, publisher.Published);
        }
        finally
        {
            release.Set();
            publisher.Complete();
            await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(64, calls);
        Assert.Equal(64, publisher.Published);
        Assert.Equal(0, publisher.Failed);
        Assert.Equal(0, publisher.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedObservation_ReleasesCapacityAndConsumerContinues(bool throws)
    {
        var calls = 0;
        var publisher = new CommandReconciliationMetricPublisher((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                if (throws) throw new IOException("hostile observer");
                return false;
            }
            return true;
        }, 1);
        try
        {
            Assert.True(publisher.TryPublish("unavailable", 1));
            await IdleAsync(publisher);
            Assert.Equal(1, publisher.Failed);
            Assert.True(publisher.TryPublish("completed", 2));
            await IdleAsync(publisher);
            Assert.Equal(1, publisher.Published);
            Assert.Equal(0, publisher.Rejected);
        }
        finally { publisher.Complete(); await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task SequentialSamples_PreserveAllSevenOutcomesDurationAndOrder()
    {
        string[] outcomes = ["completed", "running", "not_found", "unsupported", "identity_conflict", "unavailable", "invalid"];
        var recorded = new ConcurrentQueue<(string Outcome, double Duration)>();
        var publisher = new CommandReconciliationMetricPublisher((outcome, duration) => { recorded.Enqueue((outcome, duration)); return true; });
        for (var i = 0; i < outcomes.Length; i++) Assert.True(publisher.TryPublish(outcomes[i], i * 12.5));
        publisher.Complete();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(outcomes.Select((outcome, i) => (outcome, i * 12.5)), recorded);
        Assert.Equal(7, publisher.Published);
        Assert.Equal(0, publisher.Pending);
        Assert.Equal(0, publisher.Failed);
        Assert.Equal(0, publisher.Rejected);
    }

    [Fact]
    public async Task Complete_RejectsFurtherWritesWithoutLeakingReservations()
    {
        var publisher = new CommandReconciliationMetricPublisher((_, _) => true);
        publisher.Complete();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Parallel.For(0, 1_000, _ => Assert.False(publisher.TryPublish("completed", 1)));
        Assert.Equal(1_000, publisher.Rejected);
        Assert.Equal(0, publisher.Pending);
        Assert.Equal(0, publisher.Published);
        publisher.Complete();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consumer_DoesNotCaptureCallerExecutionContext(bool alreadySuppressed)
    {
        var identity = new AsyncLocal<string?> { Value = "private-request-identity" };
        string? observed = "not-run";
        CommandReconciliationMetricPublisher publisher;
        if (alreadySuppressed)
        {
            using var suppression = ExecutionContext.SuppressFlow();
            publisher = new CommandReconciliationMetricPublisher((_, _) => { observed = identity.Value; return true; });
        }
        else publisher = new CommandReconciliationMetricPublisher((_, _) => { observed = identity.Value; return true; });
        Assert.True(publisher.TryPublish("completed", 1));
        publisher.Complete();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(observed);
        Assert.Equal("private-request-identity", identity.Value);
    }

    [Theory]
    [InlineData("published")]
    [InlineData("failed")]
    [InlineData("rejected")]
    public async Task HealthTotals_SaturateWithoutResetOrOverflow(string fieldName)
    {
        var publisher = new CommandReconciliationMetricPublisher((_, _) => fieldName != "failed");
        var field = typeof(CommandReconciliationMetricPublisher).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(publisher, long.MaxValue);
        if (fieldName == "rejected") publisher.Complete();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(fieldName != "rejected", publisher.TryPublish("completed", 1));
            await IdleAsync(publisher);
        }
        publisher.Complete();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(long.MaxValue, field.GetValue(publisher));
        Assert.Equal(0, publisher.Pending);
    }

    private static async Task IdleAsync(CommandReconciliationMetricPublisher publisher)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (publisher.Pending != 0) await Task.Delay(5, timeout.Token);
    }
}
