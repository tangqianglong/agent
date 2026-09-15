using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class DockerAdmissionEvidenceExpiryTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(DockerRuntimeAdmissionFreshness.Cached)]
    [InlineData(DockerRuntimeAdmissionFreshness.Fresh)]
    public async Task ExpiredPositive_CannotAuthorizeWhileRefreshIsPending(DockerRuntimeAdmissionFreshness freshness)
    {
        var observed = await ExerciseExpiredAsync(freshness);
        Assert.True(observed.RefreshHeldAllWaiters);
        Assert.Equal(2, observed.ProbeCalls);
        Assert.All(observed.Decisions, decision =>
        {
            Assert.False(decision.CanExecute);
            Assert.Equal("docker-daemon-identity-mismatch", decision.Reason);
        });
    }

    [Theory]
    [InlineData(DockerRuntimeAdmissionFreshness.Cached)]
    [InlineData(DockerRuntimeAdmissionFreshness.Fresh)]
    public async Task ExpiredNegative_IsReprobedBeforeDenyingRecovery(DockerRuntimeAdmissionFreshness freshness)
    {
        var observed = await ExerciseExpiredAsync(freshness, first: DockerDaemonProbeStatus.IdentityMismatch,
            refreshed: DockerDaemonProbeStatus.Verified);
        Assert.True(observed.RefreshHeldAllWaiters);
        Assert.Equal(2, observed.ProbeCalls);
        Assert.All(observed.Decisions, decision =>
        {
            Assert.True(decision.CanExecute);
            Assert.Equal("docker-daemon-verified", decision.Reason);
        });
    }

    [Theory]
    [InlineData(DockerRuntimeAdmissionFreshness.Cached)]
    [InlineData(DockerRuntimeAdmissionFreshness.Fresh)]
    public async Task MultipleWaiters_CannotReuseExpiredPositive(DockerRuntimeAdmissionFreshness freshness)
    {
        var observed = await ExerciseExpiredAsync(freshness, waiters: 24);
        Assert.True(observed.RefreshHeldAllWaiters);
        Assert.Equal(24, observed.Decisions.Length);
        Assert.Equal(2, observed.ProbeCalls);
        Assert.All(observed.Decisions, decision => Assert.False(decision.CanExecute));
    }

    [Theory]
    [InlineData(DockerRuntimeAdmissionFreshness.Cached)]
    [InlineData(DockerRuntimeAdmissionFreshness.Fresh)]
    public async Task CallerCancellation_DoesNotMakeExpiredProofValidForSurvivor(DockerRuntimeAdmissionFreshness freshness)
    {
        var observed = await ExerciseExpiredAsync(freshness, waiters: 2, cancelFirst: true);
        Assert.True(observed.OwnerCancelled);
        Assert.True(observed.RefreshHeldAllWaiters);
        Assert.Equal(2, observed.ProbeCalls);
        Assert.Single(observed.Decisions);
        Assert.False(observed.Decisions[0].CanExecute);
    }

    [Theory]
    [InlineData(DockerRuntimeAdmissionFreshness.Cached)]
    [InlineData(DockerRuntimeAdmissionFreshness.Fresh)]
    public async Task FailedRefresh_CannotFallBackToExpiredSuccess(DockerRuntimeAdmissionFreshness freshness)
    {
        var observed = await ExerciseExpiredAsync(freshness, throwOnRefresh: true);
        Assert.True(observed.RefreshHeldAllWaiters);
        Assert.Equal(2, observed.ProbeCalls);
        Assert.All(observed.Decisions, decision =>
        {
            Assert.False(decision.CanExecute);
            Assert.Equal("docker-daemon-unavailable", decision.Reason);
        });
        Assert.All(observed.LogMessages, message => Assert.DoesNotContain("private-", message, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(DockerRuntimeAdmissionFreshness.Cached)]
    [InlineData(DockerRuntimeAdmissionFreshness.Fresh)]
    public async Task LoggingFailure_RemainsFailClosed(DockerRuntimeAdmissionFreshness freshness)
    {
        using var logger = new ProbeLogger { ThrowAll = true };
        var probe = new ControlledProbe();
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(probe, logger);
        var decision = await Check(gate, freshness).WaitAsync(Bound);
        Assert.False(decision.CanExecute);
        Assert.Equal("docker-daemon-unavailable", decision.Reason);
        Assert.Equal(1, probe.Calls);
        Assert.All(logger.Messages, message => Assert.DoesNotContain("private-", message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HealthyCachedEvidence_IsStillReused()
    {
        using var logger = new ProbeLogger();
        var probe = new ControlledProbe();
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(probe, logger);
        Assert.True((await Check(gate, DockerRuntimeAdmissionFreshness.Cached).WaitAsync(Bound)).CanExecute);
        Assert.True((await Check(gate, DockerRuntimeAdmissionFreshness.Cached).WaitAsync(Bound)).CanExecute);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task SequentialFreshRequests_StillReprobe()
    {
        using var logger = new ProbeLogger();
        var probe = new ControlledProbe();
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(probe, logger);
        Assert.True((await Check(gate, DockerRuntimeAdmissionFreshness.Fresh).WaitAsync(Bound)).CanExecute);
        Assert.False((await Check(gate, DockerRuntimeAdmissionFreshness.Fresh).WaitAsync(Bound)).CanExecute);
        Assert.Equal(2, probe.Calls);
    }

    [Theory]
    [InlineData(DockerRuntimeAdmissionFreshness.Cached)]
    [InlineData(DockerRuntimeAdmissionFreshness.Fresh)]
    public async Task CancelledEntry_DoesNotDispatchProbe(DockerRuntimeAdmissionFreshness freshness)
    {
        using var logger = new ProbeLogger();
        var probe = new ControlledProbe();
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(probe, logger);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Check(gate, freshness, cancellation.Token).WaitAsync(Bound));
        Assert.Equal(0, probe.Calls);
        Assert.Empty(logger.Messages);
    }

    private async Task<Observation> ExerciseExpiredAsync(
        DockerRuntimeAdmissionFreshness freshness, int waiters = 1, bool cancelFirst = false,
        DockerDaemonProbeStatus first = DockerDaemonProbeStatus.Verified,
        DockerDaemonProbeStatus refreshed = DockerDaemonProbeStatus.IdentityMismatch, bool throwOnRefresh = false)
    {
        using var logger = new ProbeLogger { HoldFirst = true };
        using var cancellation = new CancellationTokenSource();
        var probe = new ControlledProbe
        {
            First = first, Refreshed = refreshed, BlockRefresh = true, ThrowOnRefresh = throwOnRefresh
        };
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(probe, logger);
        var checks = new List<Task<DockerRuntimeOperationAdmissionDecision>>();
        try
        {
            checks.Add(Check(gate, freshness, cancellation.Token));
            await logger.Entered.Task.WaitAsync(Bound);
            for (var index = 1; index < waiters; index++)
                checks.Add(Check(gate, freshness));
            var ownerCancelled = false;
            if (cancelFirst)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checks[0].WaitAsync(Bound));
                ownerCancelled = true;
            }

            // Probe completion precedes log entry in the production gate. Hold publication
            // beyond its existing one-second TTL using real monotonic elapsed time.
            await Task.Delay(TimeSpan.FromMilliseconds(1150));
            var heldMilliseconds = Stopwatch.GetElapsedTime(logger.EnteredTimestamp).TotalMilliseconds;
            Assert.True(heldMilliseconds >= 1000);
            Assert.Equal(1, probe.Calls);
            Assert.False(logger.Settled.Task.IsCompleted);
            logger.Release.Set();

            var active = cancelFirst ? checks.Skip(1).ToArray() : checks.ToArray();
            var all = Task.WhenAll(active);
            await Task.WhenAny(all, probe.RefreshEntered.Task).WaitAsync(Bound);
            var refreshHeldAll = probe.Calls == 2 && active.All(task => !task.IsCompleted);
            probe.ReleaseRefresh.TrySetResult();
            var decisions = await all.WaitAsync(Bound);
            await logger.Settled.Task.WaitAsync(Bound);
            var observed = new Observation(probe.Calls, refreshHeldAll, ownerCancelled, heldMilliseconds,
                decisions, logger.Messages.ToArray());
            output.WriteLine(JsonSerializer.Serialize(observed));
            return observed;
        }
        finally
        {
            logger.Release.Set();
            probe.ReleaseRefresh.TrySetResult();
            foreach (var check in checks)
                await Record.ExceptionAsync(() => check.WaitAsync(Bound));
            if (logger.Entered.Task.IsCompleted)
                await logger.Settled.Task.WaitAsync(Bound);
        }
    }

    private static Task<DockerRuntimeOperationAdmissionDecision> Check(
        DockerDaemonRuntimeOperationAdmissionGate gate, DockerRuntimeAdmissionFreshness freshness,
        CancellationToken token = default) => gate.CheckAsync(DockerRuntimeOperationKind.CommandDispatch, freshness, token);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Observation(int ProbeCalls, bool RefreshHeldAllWaiters, bool OwnerCancelled,
        double LogHeldMilliseconds, DockerRuntimeOperationAdmissionDecision[] Decisions, string[] LogMessages);

    private sealed class ControlledProbe : IDockerDaemonProbe
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public DockerDaemonProbeStatus First { get; init; } = DockerDaemonProbeStatus.Verified;
        public DockerDaemonProbeStatus Refreshed { get; init; } = DockerDaemonProbeStatus.IdentityMismatch;
        public bool BlockRefresh { get; init; }
        public bool ThrowOnRefresh { get; init; }
        public TaskCompletionSource RefreshEntered { get; } = Signal();
        public TaskCompletionSource ReleaseRefresh { get; } = Signal();

        public async Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            // Cancellation of one request must not cancel the gate-owned physical probe.
            Assert.False(cancellationToken.CanBeCanceled);
            if (Interlocked.Increment(ref _calls) == 1)
                return new DockerDaemonProbeResult(First);
            RefreshEntered.TrySetResult();
            if (BlockRefresh)
                await ReleaseRefresh.Task.WaitAsync(Bound);
            if (ThrowOnRefresh)
                throw new IOException("private-reprobe-failure");
            return new DockerDaemonProbeResult(Refreshed);
        }
    }

    private sealed class ProbeLogger : ILogger<DockerDaemonRuntimeOperationAdmissionGate>, IDisposable
    {
        private int _calls;
        public bool HoldFirst { get; init; }
        public bool ThrowAll { get; init; }
        public long EnteredTimestamp { get; private set; }
        public TaskCompletionSource Entered { get; } = Signal();
        public TaskCompletionSource Settled { get; } = Signal();
        public ManualResetEventSlim Release { get; } = new();
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue(formatter(state, exception));
            if (Interlocked.Increment(ref _calls) == 1)
            {
                try
                {
                    EnteredTimestamp = Stopwatch.GetTimestamp();
                    Entered.TrySetResult();
                    if (HoldFirst && !Release.Wait(Bound))
                        throw new TimeoutException("Test did not release the log hold.");
                }
                finally { Settled.TrySetResult(); }
            }
            if (ThrowAll)
                throw new IOException("private-logger-failure");
        }

        public void Dispose() => Release.Dispose();
    }
}
