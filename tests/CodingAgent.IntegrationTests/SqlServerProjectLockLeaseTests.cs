using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Coordination;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Observability;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class SqlServerProjectLockLeaseTests
{
    private static readonly TimeSpan LongProbeInterval = TimeSpan.FromHours(1);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DisposalAdmission_FirstCallClosesBeforeCleanupWorkerStarts(bool alreadyLost, bool cancelledCaller)
    {
        using var time = new PausedCleanupStartTimeProvider();
        var session = new FakeSession();
        var gate = new FakeCommandGate();
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:disposal-admission", LongProbeInterval,
            TimeSpan.FromSeconds(1), gate, InlineCleanupDispatcher.Instance, time);
        if (alreadyLost)
            session.RaiseConnectionLost();

        var disposal = lease.DisposeAsync().AsTask();
        try
        {
            await time.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            // The background coordinator has not changed lifecycle state or begun cleanup.
            // Disposal callers must nevertheless share one task and already have no authority.
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 16)
                .Select(_ => Task.Run(() => new[] { lease.DisposeAsync().AsTask() })));
            Assert.All(concurrent, item => Assert.Same(disposal, Assert.Single(item)));
            Assert.False(disposal.IsCompleted);
            using var caller = new CancellationTokenSource();
            if (cancelledCaller)
                caller.Cancel();
            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(caller.Token).AsTask());
            Assert.Contains("being released", exception.Message, StringComparison.Ordinal);
            Assert.Equal(0, gate.WaitCount);
            Assert.Equal(0, session.ProbeCount);
            Assert.Equal(0, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
        }
        finally
        {
            time.Release();
            await disposal.WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.Equal(1, gate.WaitCount);
        Assert.Equal(1, gate.ReleaseCount);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, session.AbortCount);
        Assert.Same(disposal, lease.DisposeAsync().AsTask());
        var retired = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
        Assert.Contains("already been released", retired.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisposalAdmission_AdmittedProbeCannotReturnAuthorityAfterFirstDisposeCall()
    {
        using var time = new PausedCleanupStartTimeProvider();
        var probeEntered = NewCompletion();
        var finishProbe = NewCompletion();
        var session = new FakeSession
        {
            Probe = async _ =>
            {
                probeEntered.TrySetResult();
                await finishProbe.Task;
            }
        };
        var gate = new FakeCommandGate();
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:disposal-pending-probe", LongProbeInterval,
            TimeSpan.FromSeconds(1), gate, InlineCleanupDispatcher.Instance, time);
        var probe = lease.EnsureActiveAsync(CancellationToken.None).AsTask();
        Task? disposal = null;
        try
        {
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            disposal = lease.DisposeAsync().AsTask();
            await time.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(probe.IsCompleted);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
            finishProbe.TrySetResult();
            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => probe.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Contains("being released", exception.Message, StringComparison.Ordinal);
            Assert.Equal(1, session.ProbeCount);
            Assert.Equal(1, gate.ReleaseCount);
        }
        finally
        {
            finishProbe.TrySetResult();
            time.Release();
            _ = await Record.ExceptionAsync(() => probe.WaitAsync(TimeSpan.FromSeconds(2)));
            await (disposal ?? lease.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, session.AbortCount);
    }

    [Fact]
    public async Task DisposalAdmission_MonitorWaitingForGateCannotStartProbeAfterFirstDisposeCall()
    {
        using var time = new PausedCleanupStartTimeProvider();
        var gateEntered = NewCompletion();
        var allowGate = NewCompletion();
        var gateReleased = NewCompletion();
        var gate = new FakeCommandGate
        {
            WaitOperation = async token =>
            {
                gateEntered.TrySetResult();
                await allowGate.Task.WaitAsync(token);
            },
            ReleaseOperation = () => gateReleased.TrySetResult()
        };
        var session = new FakeSession();
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:disposal-pending-monitor", TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(1), gate, InlineCleanupDispatcher.Instance, time);
        Task? disposal = null;
        try
        {
            await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            disposal = lease.DisposeAsync().AsTask();
            await time.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            allowGate.TrySetResult();
            await gateReleased.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, session.ProbeCount);
            Assert.Equal(0, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
            Assert.False(disposal.IsCompleted);
        }
        finally
        {
            allowGate.TrySetResult();
            time.Release();
            await (disposal ?? lease.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(2, gate.WaitCount);
        Assert.Equal(2, gate.ReleaseCount);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, session.AbortCount);
    }

    // Pause only the first timestamp on the dedicated cleanup worker. This exposes the
    // scheduling boundary deterministically without widening any custody/test deadlines.
    private sealed class PausedCleanupStartTimeProvider : TimeProvider, IDisposable
    {
        private readonly ManualResetEventSlim _resume = new();
        private int _calls;
        public TaskCompletionSource Entered { get; } = NewCompletion();
        public override long TimestampFrequency => TimeProvider.System.TimestampFrequency;
        public override long GetTimestamp()
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Entered.TrySetResult();
                if (!_resume.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("The test did not release the cleanup start barrier.");
            }
            return TimeProvider.System.GetTimestamp();
        }
        public void Release() => _resume.Set();
        public void Dispose() => _resume.Dispose();
    }

    [Fact]
    public async Task DisposeAsync_CancelsLifetimeBeforeWaitingForInFlightProbe()
    {
        var probeEntered = NewCompletion();
        var allowProbeToFinish = NewCompletion();
        var session = new FakeSession
        {
            Probe = async _ =>
            {
                probeEntered.TrySetResult();
                await allowProbeToFinish.Task;
            }
        };
        var lease = CreateLease(session);

        var ensure = lease.EnsureActiveAsync(CancellationToken.None).AsTask();
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var dispose = lease.DisposeAsync().AsTask();

        await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
        Assert.False(dispose.IsCompleted);

        allowProbeToFinish.TrySetResult();
        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() => ensure);
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task ConnectionLoss_CancelsLifetimeAndFailsClosed()
    {
        var session = new FakeSession();
        var lease = CreateLease(session);

        session.RaiseConnectionLost();

        Assert.True(lease.LeaseLostToken.IsCancellationRequested);
        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
        await lease.DisposeAsync();

        Assert.Equal(0, session.ProbeCount);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task ConnectionLoss_DoesNotWaitForBlockingConsumerCallback()
    {
        var callbackEntered = NewCompletion();
        var allowCallbackToFinish = NewCompletion();
        var session = new FakeSession();
        var lease = CreateLease(session);
        using var registration = lease.LeaseLostToken.Register(() =>
        {
            callbackEntered.TrySetResult();
            allowCallbackToFinish.Task.GetAwaiter().GetResult();
        });

        var connectionLoss = Task.Run(session.RaiseConnectionLost);
        Task? dispose = null;
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await connectionLoss.WaitAsync(TimeSpan.FromMilliseconds(500));

            Assert.True(lease.LeaseLostToken.IsCancellationRequested);
            await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());

            dispose = lease.DisposeAsync().AsTask();
            await dispose.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(1, session.DisposeCount);
            Assert.False(allowCallbackToFinish.Task.IsCompleted);
        }
        finally
        {
            allowCallbackToFinish.TrySetResult();
            await connectionLoss.WaitAsync(TimeSpan.FromSeconds(2));
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }
    [Fact]
    public async Task DisposeAsync_DoesNotWaitForBlockingConsumerCallback()
    {
        var callbackEntered = NewCompletion();
        var allowCallbackToFinish = NewCompletion();
        var session = new FakeSession();
        var lease = CreateLease(session);
        using var registration = lease.LeaseLostToken.Register(() =>
        {
            callbackEntered.TrySetResult();
            allowCallbackToFinish.Task.GetAwaiter().GetResult();
        });

        var dispose = Task.Run(async () => await lease.DisposeAsync());
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await dispose.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(lease.LeaseLostToken.IsCancellationRequested);
            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(1, session.DisposeCount);
            Assert.False(allowCallbackToFinish.Task.IsCompleted);
        }
        finally
        {
            allowCallbackToFinish.TrySetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ConnectionLoss_CancelsInFlightProbeBeforeBlockedConsumerCallbackSettles()
    {
        var probeEntered = NewCompletion();
        var callbackEntered = NewCompletion();
        var allowCallbackToFinish = NewCompletion();
        var session = new FakeSession
        {
            Probe = async cancellationToken =>
            {
                probeEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };
        var lease = CreateLease(session);
        using var registration = lease.LeaseLostToken.Register(() =>
        {
            callbackEntered.TrySetResult();
            allowCallbackToFinish.Task.GetAwaiter().GetResult();
        });

        var ensure = lease.EnsureActiveAsync(CancellationToken.None).AsTask();
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var connectionLoss = Task.Run(session.RaiseConnectionLost);
        Task? dispose = null;
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await connectionLoss.WaitAsync(TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() => ensure);

            dispose = lease.DisposeAsync().AsTask();
            await dispose.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(1, session.ProbeCount);
            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(1, session.DisposeCount);
            Assert.False(allowCallbackToFinish.Task.IsCompleted);
        }
        finally
        {
            allowCallbackToFinish.TrySetResult();
            await connectionLoss.WaitAsync(TimeSpan.FromSeconds(2));
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ThrowingConsumerCallback_DoesNotPoisonLeaseCleanup()
    {
        var callbackInvoked = NewCompletion();
        var session = new FakeSession();
        var lease = CreateLease(session);
        using var registration = lease.LeaseLostToken.Register(() =>
        {
            callbackInvoked.TrySetResult();
            throw new InvalidOperationException("injected consumer callback failure");
        });

        session.RaiseConnectionLost();

        Assert.True(lease.LeaseLostToken.IsCancellationRequested);
        await callbackInvoked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task BlockedThenThrowingConsumerCallback_DoesNotDelayOrPoisonCleanup()
    {
        var callbackEntered = NewCompletion();
        var callbackSettled = NewCompletion();
        var allowCallbackToFinish = NewCompletion();
        var session = new FakeSession();
        var lease = CreateLease(session);
        using var registration = lease.LeaseLostToken.Register(() =>
        {
            callbackEntered.TrySetResult();
            try
            {
                allowCallbackToFinish.Task.GetAwaiter().GetResult();
                throw new InvalidOperationException("injected late consumer callback failure");
            }
            finally
            {
                callbackSettled.TrySetResult();
            }
        });

        var connectionLoss = Task.Run(session.RaiseConnectionLost);
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await connectionLoss.WaitAsync(TimeSpan.FromMilliseconds(500));
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(1, session.DisposeCount);
            Assert.False(allowCallbackToFinish.Task.IsCompleted);
        }
        finally
        {
            allowCallbackToFinish.TrySetResult();
            await callbackSettled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await connectionLoss.WaitAsync(TimeSpan.FromSeconds(2));
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task RepeatedConnectionLossAndConcurrentDispose_WithBlockedCallback_CleansUpOnce()
    {
        var callbackEntered = NewCompletion();
        var allowCallbackToFinish = NewCompletion();
        var session = new FakeSession();
        var lease = CreateLease(session);
        using var registration = lease.LeaseLostToken.Register(() =>
        {
            callbackEntered.TrySetResult();
            allowCallbackToFinish.Task.GetAwaiter().GetResult();
        });

        var connectionLosses = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(session.RaiseConnectionLost))
            .ToArray();
        Task[]? disposals = null;
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.WhenAll(connectionLosses).WaitAsync(TimeSpan.FromSeconds(2));

            disposals = Enumerable.Range(0, 8)
                .Select(_ => lease.DisposeAsync().AsTask())
                .ToArray();
            await Task.WhenAll(disposals).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(lease.LeaseLostToken.IsCancellationRequested);
            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(1, session.DisposeCount);
            Assert.False(allowCallbackToFinish.Task.IsCompleted);
        }
        finally
        {
            allowCallbackToFinish.TrySetResult();
            await Task.WhenAll(connectionLosses).WaitAsync(TimeSpan.FromSeconds(2));
            await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ConcurrentDisposeAsync_CallersAwaitOneReleaseOperation()
    {
        var releaseEntered = NewCompletion();
        var allowReleaseToFinish = NewCompletion();
        var session = new FakeSession
        {
            Release = async _ =>
            {
                releaseEntered.TrySetResult();
                await allowReleaseToFinish.Task;
            }
        };
        var lease = CreateLease(session);

        var first = lease.DisposeAsync().AsTask();
        await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = lease.DisposeAsync().AsTask();

        Assert.True(lease.LeaseLostToken.IsCancellationRequested);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        allowReleaseToFinish.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task ReleaseFailure_StillDisposesSessionAndIsStableForRetries()
    {
        var failure = new InvalidOperationException("injected release failure");
        var session = new FakeSession
        {
            Release = _ => Task.FromException(failure)
        };
        var lease = CreateLease(session);

        var first = await Assert.ThrowsAsync<InvalidOperationException>(
            () => lease.DisposeAsync().AsTask());
        var second = await Assert.ThrowsAsync<InvalidOperationException>(
            () => lease.DisposeAsync().AsTask());

        Assert.Same(failure, first);
        Assert.Same(failure, second);
        Assert.True(lease.LeaseLostToken.IsCancellationRequested);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, session.AbortCount);
        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ReleaseFailureThenSessionDisposeTimeout_RemainsAuthoritativeForConcurrentCallers()
    {
        var time = new ManualCleanupTimeProvider();
        var releaseFailure = new InvalidOperationException("injected release failure before timeout");
        var disposeEntered = NewCompletion();
        var allowDisposeToFinish = NewCompletion();
        var session = new FakeSession
        {
            Release = _ => Task.FromException(releaseFailure),
            DisposeOperation = () =>
            {
                disposeEntered.TrySetResult();
                return new ValueTask(allowDisposeToFinish.Task);
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:timeout-precedence",
            LongProbeInterval,
            TimeSpan.FromMilliseconds(200),
            new FakeCommandGate(),
            InlineCleanupDispatcher.Instance,
            time);
        var firstDispose = lease.DisposeAsync().AsTask();
        var secondDispose = lease.DisposeAsync().AsTask();

        try
        {
            await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromMilliseconds(200));
            var first = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => firstDispose.WaitAsync(TimeSpan.FromSeconds(2)));
            var second = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => secondDispose.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Same(first, second);
            Assert.Equal("session-dispose", first.Phase);
            Assert.Same(releaseFailure, first.InnerException);
            Assert.Contains("server-side release is unconfirmed", first.Message, StringComparison.Ordinal);
            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(1, session.DisposeCount);
            Assert.Equal(1, session.AbortCount);
        }
        finally
        {
            allowDisposeToFinish.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandGateFailure_NeverAuthorizesReleaseAndStillDisposesSession(
        bool synchronousFailure)
    {
        var gateFailure = new InvalidOperationException("injected command-gate failure");
        var commandGate = new FakeCommandGate();
        if (synchronousFailure)
            commandGate.WaitOperation = _ => throw gateFailure;
        else
            commandGate.WaitOperation = _ => Task.FromException(gateFailure);
        var session = new FakeSession();
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:gate-failure",
            LongProbeInterval,
            TimeSpan.FromSeconds(1),
            commandGate);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => lease.DisposeAsync().AsTask());

        Assert.Same(gateFailure, exception);
        Assert.Equal(1, commandGate.WaitCount);
        Assert.Equal(0, commandGate.ReleaseCount);
        Assert.Equal(0, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, session.AbortCount);
        Assert.True(lease.LeaseLostToken.IsCancellationRequested);
    }

    [Fact]
    public async Task CommandGateFailureThenSessionDisposeFailure_AbortsWithoutAuthorizingRelease()
    {
        var gateFailure = new InvalidOperationException("injected command-gate failure before disposal");
        var disposeFailure = new IOException("injected session disposal failure after gate failure");
        var commandGate = new FakeCommandGate
        {
            WaitOperation = _ => Task.FromException(gateFailure)
        };
        var session = new FakeSession
        {
            DisposeOperation = () => new ValueTask(Task.FromException(disposeFailure))
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:gate-and-dispose-failure",
            LongProbeInterval,
            TimeSpan.FromSeconds(1),
            commandGate);

        var exception = await Assert.ThrowsAsync<AggregateException>(
            () => lease.DisposeAsync().AsTask());

        Assert.Collection(
            exception.InnerExceptions,
            inner => Assert.Same(gateFailure, inner),
            inner => Assert.Same(disposeFailure, inner));
        Assert.Equal(1, commandGate.WaitCount);
        Assert.Equal(0, commandGate.ReleaseCount);
        Assert.Equal(0, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
    }

    [Fact]
    public async Task CommandGateReleaseFailure_IsReportedAfterSessionCleanup()
    {
        var gateReleaseFailure = new InvalidOperationException("injected command-gate release failure");
        var commandGate = new FakeCommandGate
        {
            ReleaseOperation = () => throw gateReleaseFailure
        };
        var session = new FakeSession();
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:gate-release-failure",
            LongProbeInterval,
            TimeSpan.FromSeconds(1),
            commandGate);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => lease.DisposeAsync().AsTask());

        Assert.Same(gateReleaseFailure, exception);
        Assert.Equal(1, commandGate.WaitCount);
        Assert.Equal(1, commandGate.ReleaseCount);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, session.AbortCount);
    }

    [Fact]
    public async Task MultipleNonTimeoutCleanupFailures_RemainAggregated()
    {
        var releaseFailure = new InvalidOperationException("injected release failure");
        var disposeFailure = new IOException("injected session disposal failure");
        var session = new FakeSession
        {
            Release = _ => Task.FromException(releaseFailure),
            DisposeOperation = () => new ValueTask(Task.FromException(disposeFailure))
        };
        var lease = CreateLease(session);

        var exception = await Assert.ThrowsAsync<AggregateException>(
            () => lease.DisposeAsync().AsTask());

        Assert.Collection(
            exception.InnerExceptions,
            inner => Assert.Same(releaseFailure, inner),
            inner => Assert.Same(disposeFailure, inner));
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
    }

    [Fact]
    public async Task SessionDisposeFailure_AfterConfirmedReleaseAbortsAndPreservesFailureForRetries()
    {
        var disposeFailure = new IOException("injected session disposal failure after release");
        var session = new FakeSession
        {
            DisposeOperation = () => new ValueTask(Task.FromException(disposeFailure))
        };
        var lease = CreateLease(session);

        var first = await Assert.ThrowsAsync<IOException>(() => lease.DisposeAsync().AsTask());
        var second = await Assert.ThrowsAsync<IOException>(() => lease.DisposeAsync().AsTask());

        Assert.Same(disposeFailure, first);
        Assert.Same(disposeFailure, second);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
    }

    [Fact]
    public async Task SessionDisposeFailure_AbortFailureDoesNotReplaceGracefulCleanupFailure()
    {
        var disposeFailure = new IOException("injected authoritative session disposal failure");
        var abortFailure = new InvalidOperationException("injected terminal abort failure");
        var session = new FakeSession
        {
            DisposeOperation = () => new ValueTask(Task.FromException(disposeFailure)),
            AbortAction = () => throw abortFailure
        };
        var lease = CreateLease(session);

        var exception = await Assert.ThrowsAsync<IOException>(() => lease.DisposeAsync().AsTask());

        Assert.Same(disposeFailure, exception);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
    }

    [Fact]
    public async Task ConcurrentDisposeAsync_SessionDisposeFailureSharesResultAndAbortsOnce()
    {
        var disposeEntered = NewCompletion();
        var disposeCompletion = NewCompletion();
        var disposeFailure = new IOException("injected concurrent session disposal failure");
        var session = new FakeSession
        {
            DisposeOperation = () =>
            {
                disposeEntered.TrySetResult();
                return new ValueTask(disposeCompletion.Task);
            }
        };
        var lease = CreateLease(session);
        var firstDispose = lease.DisposeAsync().AsTask();
        var secondDispose = lease.DisposeAsync().AsTask();

        await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        disposeCompletion.TrySetException(disposeFailure);
        var first = await Assert.ThrowsAsync<IOException>(() => firstDispose);
        var second = await Assert.ThrowsAsync<IOException>(() => secondDispose);

        Assert.Same(disposeFailure, first);
        Assert.Same(first, second);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
    }

    [Fact]
    public async Task DisposeAsync_MonitorTimeoutAbortsSessionAndReportsUnconfirmedRelease()
    {
        var probeEntered = NewCompletion();
        var allowProbeToFinish = NewCompletion();
        var session = new FakeSession
        {
            Probe = async _ =>
            {
                probeEntered.TrySetResult();
                await allowProbeToFinish.Task;
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:monitor-timeout",
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(200));

        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal("monitor", exception.Phase);
            Assert.Equal(TimeSpan.FromMilliseconds(200), exception.CleanupTimeout);
            Assert.Contains("server-side release is unconfirmed", exception.Message, StringComparison.Ordinal);
            Assert.Contains("coding-agent:test:monitor-timeout", exception.Message, StringComparison.Ordinal);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(0, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
            Assert.True(lease.LeaseLostToken.IsCancellationRequested);
        }
        finally
        {
            allowProbeToFinish.TrySetResult();
        }
    }

    [Fact]
    public async Task DisposeAsync_CommandGateTimeoutAbortsWithoutStartingRelease()
    {
        var probeEntered = NewCompletion();
        var allowProbeToFinish = NewCompletion();
        var session = new FakeSession
        {
            Probe = async _ =>
            {
                probeEntered.TrySetResult();
                await allowProbeToFinish.Task;
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:gate-timeout",
            LongProbeInterval,
            TimeSpan.FromMilliseconds(200));
        var ensure = lease.EnsureActiveAsync(CancellationToken.None).AsTask();

        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal("command-gate", exception.Phase);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(0, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
        }
        finally
        {
            allowProbeToFinish.TrySetResult();
            await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() => ensure);
        }
    }

    [Fact]
    public async Task DisposeAsync_ReleaseTimeoutAbortsWithoutStartingGracefulDispose()
    {
        var time = new ManualCleanupTimeProvider();
        var releaseEntered = NewCompletion();
        var allowReleaseToFinish = NewCompletion();
        var session = new FakeSession
        {
            Release = async _ =>
            {
                releaseEntered.TrySetResult();
                await allowReleaseToFinish.Task;
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:release-timeout",
            LongProbeInterval,
            TimeSpan.FromMilliseconds(200),
            new FakeCommandGate(),
            InlineCleanupDispatcher.Instance,
            time);

        var dispose = lease.DisposeAsync().AsTask();
        try
        {
            await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromMilliseconds(200));
            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal("release", exception.Phase);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
        }
        finally
        {
            allowReleaseToFinish.TrySetResult();
        }
    }

    [Fact]
    public async Task DisposeAsync_SessionDisposeTimeoutAbortsAfterConfirmedRelease()
    {
        var time = new ManualCleanupTimeProvider();
        var disposeEntered = NewCompletion();
        var allowDisposeToFinish = NewCompletion();
        var session = new FakeSession
        {
            DisposeOperation = () =>
            {
                disposeEntered.TrySetResult();
                return new ValueTask(allowDisposeToFinish.Task);
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:dispose-timeout",
            LongProbeInterval,
            TimeSpan.FromMilliseconds(200),
            new FakeCommandGate(),
            InlineCleanupDispatcher.Instance,
            time);

        var dispose = lease.DisposeAsync().AsTask();
        try
        {
            await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromMilliseconds(200));
            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal("session-dispose", exception.Phase);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(1, session.ReleaseCount);
            Assert.Equal(1, session.DisposeCount);
        }
        finally
        {
            allowDisposeToFinish.TrySetResult();
        }
    }

    [Fact]
    public async Task ConcurrentDisposeAsync_CallersReceiveSameCleanupTimeoutInstance()
    {
        var time = new ManualCleanupTimeProvider();
        var releaseEntered = NewCompletion();
        var allowReleaseToFinish = NewCompletion();
        var session = new FakeSession
        {
            Release = async _ =>
            {
                releaseEntered.TrySetResult();
                await allowReleaseToFinish.Task;
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:shared-timeout",
            LongProbeInterval,
            TimeSpan.FromMilliseconds(200),
            new FakeCommandGate(),
            InlineCleanupDispatcher.Instance,
            time);
        var disposals = Enumerable.Range(0, 8)
            .Select(_ => lease.DisposeAsync().AsTask())
            .ToArray();

        try
        {
            await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromMilliseconds(200));
            var exceptions = new List<ProjectLockCleanupTimeoutException>();
            foreach (var disposal in disposals)
            {
                exceptions.Add(await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                    () => disposal.WaitAsync(TimeSpan.FromSeconds(2))));
            }

            Assert.All(exceptions, exception => Assert.Equal("release", exception.Phase));
            Assert.All(exceptions.Skip(1), exception => Assert.Same(exceptions[0], exception));
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(1, session.ReleaseCount);
        }
        finally
        {
            allowReleaseToFinish.TrySetResult();
        }
    }

    [Fact]
    public async Task DisposeAsync_BlockingProviderInvocationsDoNotDependOnThreadPoolWorkers()
    {
        bool? releaseRanOnThreadPool = null;
        bool? disposeRanOnThreadPool = null;
        var session = new FakeSession
        {
            Release = _ =>
            {
                releaseRanOnThreadPool = Thread.CurrentThread.IsThreadPoolThread;
                return Task.CompletedTask;
            },
            DisposeOperation = () =>
            {
                disposeRanOnThreadPool = Thread.CurrentThread.IsThreadPoolThread;
                return ValueTask.CompletedTask;
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:cleanup-threadpool-independence",
            LongProbeInterval,
            TimeSpan.FromSeconds(2));

        await lease.DisposeAsync();

        Assert.False(releaseRanOnThreadPool);
        Assert.False(disposeRanOnThreadPool);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task CleanupDispatcher_RejectsExcessProviderWorkAndReleasesAdmissionAfterSettlement()
    {
        var entered = NewCompletion();
        using var allowFirstToReturn = new ManualResetEventSlim();
        var dispatcher = new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(1);
        var first = dispatcher.RunAsync(
            () =>
            {
                entered.TrySetResult();
                allowFirstToReturn.Wait();
                return Task.CompletedTask;
            },
            "release");

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var exception = await Assert.ThrowsAsync<SqlServerProjectLockCleanupDispatchUnavailableException>(
                () => dispatcher.RunAsync(() => Task.CompletedTask, "session-dispose"));

            Assert.Equal("session-dispose", exception.Phase);
            Assert.Equal(1, exception.MaximumConcurrentOperations);
            Assert.Contains("completion is unconfirmed", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            allowFirstToReturn.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(2));
        }

        await dispatcher.RunAsync(() => Task.CompletedTask, "release").WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("release")]
    [InlineData("session-dispose")]
    public async Task CleanupDispatcher_BlockedRejectionObserverCannotDelaySaturationOrRecovery(string phase)
    {
        var instrument = AgentDiagnostics.SqlProjectLockCleanupDispatchRejections;
        var observerEntered = NewCompletion();
        using var allowObserverToReturn = new ManualResetEventSlim();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, current) =>
        {
            if (ReferenceEquals(published, instrument))
                current.EnableMeasurementEvents(published);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "phase" && Equals(tag.Value, phase))
                {
                    observerEntered.TrySetResult();
                    allowObserverToReturn.Wait();
                }
            }
        });
        listener.Start();
        var dispatcher = new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(1);
        var providerEntered = NewCompletion();
        var allowProviderToReturn = NewCompletion();
        var first = dispatcher.RunAsync(() =>
        {
            providerEntered.TrySetResult();
            return allowProviderToReturn.Task;
        }, "release");
        Task? observation = null;
        Task? rejected = null;
        try
        {
            await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            // Collection blocks after the fix; synchronous Counter.Add blocks the rejecting
            // worker before the fix. Neither is allowed to hold cleanup admission decisions.
            observation = Task.Factory.StartNew(listener.RecordObservableInstruments,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            rejected = Task.Factory.StartNew(
                () => dispatcher.RunAsync(() => Task.CompletedTask, phase),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var exception = await Assert.ThrowsAsync<SqlServerProjectLockCleanupDispatchUnavailableException>(
                () => rejected.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(phase, exception.Phase);
            Assert.Equal(1, exception.MaximumConcurrentOperations);
            Assert.False(allowObserverToReturn.IsSet);

            allowProviderToReturn.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(2));
            await dispatcher.RunAsync(() => Task.CompletedTask, phase).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(allowObserverToReturn.IsSet);
        }
        finally
        {
            allowObserverToReturn.Set();
            allowProviderToReturn.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(2));
            if (rejected is not null)
                _ = await Record.ExceptionAsync(() => rejected.WaitAsync(TimeSpan.FromSeconds(2)));
            if (observation is not null)
                await observation.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData("release")]
    [InlineData("session-dispose")]
    public async Task DisposeAsync_BlockedRejectionObserverCannotDelayTerminalAbort(string phase)
    {
        var instrument = AgentDiagnostics.SqlProjectLockCleanupDispatchRejections;
        var observerEntered = NewCompletion();
        using var allowObserverToReturn = new ManualResetEventSlim();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, current) =>
        {
            if (ReferenceEquals(published, instrument))
                current.EnableMeasurementEvents(published);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "phase" && Equals(tag.Value, phase))
                {
                    observerEntered.TrySetResult();
                    allowObserverToReturn.Wait();
                }
            }
        });
        listener.Start();
        var time = new ManualCleanupTimeProvider();
        var dispatcher = new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(1);
        var providerEntered = NewCompletion();
        var allowProviderToReturn = NewCompletion();
        var first = dispatcher.RunAsync(() =>
        {
            providerEntered.TrySetResult();
            return allowProviderToReturn.Task;
        }, "release");
        var session = new FakeSession();
        var gate = new FakeCommandGate();
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:blocked-cleanup-metric", LongProbeInterval,
            TimeSpan.FromMilliseconds(200), gate, dispatcher, time);
        Task? observation = null;
        Task? dispose = null;
        try
        {
            await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            observation = Task.Factory.StartNew(listener.RecordObservableInstruments,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            dispose = Task.Run(async () => await lease.DisposeAsync());
            await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var failure = await Assert.ThrowsAsync<AggregateException>(
                () => dispose.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Collection(failure.InnerExceptions,
                item => Assert.Equal("release", Assert.IsType<SqlServerProjectLockCleanupDispatchUnavailableException>(item).Phase),
                item => Assert.Equal("session-dispose", Assert.IsType<SqlServerProjectLockCleanupDispatchUnavailableException>(item).Phase));
            Assert.Equal(0, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(1, gate.ReleaseCount);
            Assert.True(lease.LeaseLostToken.IsCancellationRequested);
            Assert.Same(failure, await Assert.ThrowsAsync<AggregateException>(() => lease.DisposeAsync().AsTask()));
            Assert.False(allowObserverToReturn.IsSet);
            Assert.False(first.IsCompleted);
        }
        finally
        {
            allowObserverToReturn.Set();
            allowProviderToReturn.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(2));
            _ = await Record.ExceptionAsync(() => lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
            if (dispose is not null)
                _ = await Record.ExceptionAsync(() => dispose.WaitAsync(TimeSpan.FromSeconds(2)));
            if (observation is not null)
                await observation.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task CleanupDispatcher_ReportsInUseAndSaturationByFixedPhase()
    {
        _ = AgentDiagnostics.SqlProjectLockCleanupDispatchInUse;
        _ = AgentDiagnostics.SqlProjectLockCleanupDispatchRejections;
        var inUseMeasurements = new ConcurrentQueue<long>();
        var rejectionMeasurements = new ConcurrentQueue<(long Value, string? Phase, int TagCount)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, AgentDiagnostics.Meter) &&
                instrument.Name is AgentDiagnostics.SqlProjectLockCleanupDispatchInUseMetricName or
                    AgentDiagnostics.SqlProjectLockCleanupDispatchRejectionMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == AgentDiagnostics.SqlProjectLockCleanupDispatchInUseMetricName)
            {
                inUseMeasurements.Enqueue(value);
                return;
            }

            string? phase = null;
            var tagCount = 0;
            foreach (var tag in tags)
            {
                tagCount++;
                if (tag.Key == "phase")
                    phase = tag.Value as string;
            }

            rejectionMeasurements.Enqueue((value, phase, tagCount));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        var beforeRejections = rejectionMeasurements.Last(measurement => measurement.Phase == "session-dispose").Value;

        var entered = NewCompletion();
        using var allowFirstToReturn = new ManualResetEventSlim();
        var dispatcher = new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(1);
        var first = dispatcher.RunAsync(
            () =>
            {
                entered.TrySetResult();
                allowFirstToReturn.Wait();
                return Task.CompletedTask;
            },
            "release");

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            listener.RecordObservableInstruments();
            Assert.Equal(1, inUseMeasurements.Last());

            var exception = await Assert.ThrowsAsync<SqlServerProjectLockCleanupDispatchUnavailableException>(
                () => dispatcher.RunAsync(() => Task.CompletedTask, "session-dispose"));

            Assert.Equal("session-dispose", exception.Phase);
            listener.RecordObservableInstruments();
            Assert.Contains(rejectionMeasurements, measurement =>
                measurement == (beforeRejections + 1, "session-dispose", 1));
            Assert.Equal(1, inUseMeasurements.Last());
        }
        finally
        {
            allowFirstToReturn.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(2));
        }

        listener.RecordObservableInstruments();
        Assert.Equal(0, inUseMeasurements.Last());
    }

    [Fact]
    public void CleanupRejectionCounter_HasStableObservableIdentityAndTwoFixedSeries()
    {
        var instrument = Assert.IsType<ObservableCounter<long>>(AgentDiagnostics.SqlProjectLockCleanupDispatchRejections);
        Assert.Same(AgentDiagnostics.Meter, instrument.Meter);
        Assert.Equal("CodingAgent", instrument.Meter.Name);
        Assert.Equal("1.0.0", instrument.Meter.Version);
        Assert.Equal("coding_agent.sql_project_lock.cleanup_dispatch.rejections", instrument.Name);
        Assert.Equal("{operation}", instrument.Unit);
        _ = CollectCleanupRejectionTotals();
    }

    [Fact]
    public async Task CleanupRejectionCounter_ConcurrentSaturationAndRepeatedCollectionDoNotLoseOrResetTotals()
    {
        var before = CollectCleanupRejectionTotals();
        var dispatcher = new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(1);
        var providerEntered = NewCompletion();
        var allowProviderToReturn = NewCompletion();
        var first = dispatcher.RunAsync(() =>
        {
            providerEntered.TrySetResult();
            return allowProviderToReturn.Task;
        }, "release");
        try
        {
            await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            for (var round = 0; round < 3; round++)
            {
                await Task.WhenAll(Enumerable.Range(0, 64).Select(index => Task.Run(async () =>
                {
                    var phase = index % 2 == 0 ? "release" : "session-dispose";
                    var failure = await Assert.ThrowsAsync<SqlServerProjectLockCleanupDispatchUnavailableException>(
                        () => dispatcher.RunAsync(() => throw new InvalidOperationException("rejected provider must not run"), phase));
                    Assert.Equal(phase, failure.Phase);
                }))).WaitAsync(TimeSpan.FromSeconds(2));
            }
            var after = CollectCleanupRejectionTotals();
            Assert.Equal(before["release"] + 96, after["release"]);
            Assert.Equal(before["session-dispose"] + 96, after["session-dispose"]);
            var repeated = CollectCleanupRejectionTotals();
            Assert.Equal(after["release"], repeated["release"]);
            Assert.Equal(after["session-dispose"], repeated["session-dispose"]);
            Assert.False(first.IsCompleted);
        }
        finally
        {
            allowProviderToReturn.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(2));
        }
        await dispatcher.RunAsync(() => Task.CompletedTask, "release").WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void CleanupRejectionCounter_PreservesTotalsAcrossListenerDisconnect()
    {
        var before = CollectCleanupRejectionTotals();
        Assert.True(AgentDiagnostics.TryRecordSqlProjectLockCleanupDispatchRejection("release"));
        Assert.True(AgentDiagnostics.TryRecordSqlProjectLockCleanupDispatchRejection("session-dispose"));
        var after = CollectCleanupRejectionTotals();
        Assert.Equal(before["release"] + 1, after["release"]);
        Assert.Equal(before["session-dispose"] + 1, after["session-dispose"]);
    }

    [Fact]
    public void CleanupRejectionCounter_OpenTelemetrySdkExportsStableCumulativeLongSum()
    {
        var before = CollectCleanupRejectionTotals();
        var exporter = new CleanupRejectionExporter();
        using var reader = new PeriodicExportingMetricReader(
            exporter,
            exportIntervalMilliseconds: int.MaxValue,
            exportTimeoutMilliseconds: 5_000)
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
            Assert.Equal("{operation}", snapshot.Unit);
            Assert.Equal(2, snapshot.Points.Count);
            var totals = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var point in snapshot.Points)
            {
                var tag = Assert.Single(point.Tags);
                Assert.Equal("phase", tag.Key);
                var phase = Assert.IsType<string>(tag.Value);
                Assert.Contains(phase, new[] { "release", "session-dispose" });
                Assert.True(point.Value >= 0);
                Assert.True(totals.TryAdd(phase, point.Value));
            }
            return totals;
        }

        var first = CollectExportedTotals();
        Assert.Equal(before["release"], first["release"]);
        Assert.Equal(before["session-dispose"], first["session-dispose"]);
        Assert.True(AgentDiagnostics.TryRecordSqlProjectLockCleanupDispatchRejection("release"));
        Assert.True(AgentDiagnostics.TryRecordSqlProjectLockCleanupDispatchRejection("session-dispose"));
        Assert.True(AgentDiagnostics.TryRecordSqlProjectLockCleanupDispatchRejection("session-dispose"));
        var after = CollectExportedTotals();
        Assert.Equal(first["release"] + 1, after["release"]);
        Assert.Equal(first["session-dispose"] + 2, after["session-dispose"]);
        var repeated = CollectExportedTotals();
        Assert.Equal(after["release"], repeated["release"]);
        Assert.Equal(after["session-dispose"], repeated["session-dispose"]);
    }

    private sealed record CleanupRejectionExportPoint(long Value, KeyValuePair<string, object?>[] Tags);

    private sealed record CleanupRejectionExportSnapshot(
        MetricType Type,
        AggregationTemporality Temporality,
        string MeterName,
        string? MeterVersion,
        string? Unit,
        List<CleanupRejectionExportPoint> Points);

    private sealed class CleanupRejectionExporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<CleanupRejectionExportSnapshot> Snapshots { get; } = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.Name != AgentDiagnostics.SqlProjectLockCleanupDispatchRejections.Name)
                    continue;
                var points = new List<CleanupRejectionExportPoint>();
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<KeyValuePair<string, object?>>();
                    foreach (var tag in point.Tags)
                        tags.Add(tag);
                    points.Add(new CleanupRejectionExportPoint(point.GetSumLong(), tags.ToArray()));
                }
                Snapshots.Enqueue(new CleanupRejectionExportSnapshot(
                    metric.MetricType, metric.Temporality, metric.MeterName, metric.MeterVersion, metric.Unit, points));
            }
            return ExportResult.Success;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Release")]
    [InlineData("session")]
    [InlineData("resource-with-secret-material")]
    public void CleanupRejectionCounter_RejectsUnreviewedPhaseWithoutPublishingOrChangingTotals(string? phase)
    {
        var before = CollectCleanupRejectionTotals();
        Assert.False(AgentDiagnostics.TryRecordSqlProjectLockCleanupDispatchRejection(phase!));
        var after = CollectCleanupRejectionTotals();
        Assert.Equal(before["release"], after["release"]);
        Assert.Equal(before["session-dispose"], after["session-dispose"]);
    }

    private static Dictionary<string, long> CollectCleanupRejectionTotals()
    {
        var instrument = AgentDiagnostics.SqlProjectLockCleanupDispatchRejections;
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (published, current) =>
        {
            if (ReferenceEquals(published, instrument))
                current.EnableMeasurementEvents(published);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Assert.Equal(1, tags.Length);
            Assert.Equal("phase", tags[0].Key);
            var phase = Assert.IsType<string>(tags[0].Value);
            Assert.Contains(phase, new[] { "release", "session-dispose" });
            Assert.True(value >= 0);
            Assert.True(totals.TryAdd(phase, value));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        Assert.Equal(2, totals.Count);
        Assert.True(totals.ContainsKey("release"));
        Assert.True(totals.ContainsKey("session-dispose"));
        return totals;
    }

    [Fact]
    public async Task CleanupDispatcher_HostileMetricListenerDoesNotChangeSaturationOrRecovery()
    {
        _ = AgentDiagnostics.SqlProjectLockCleanupDispatchInUse;
        _ = AgentDiagnostics.SqlProjectLockCleanupDispatchRejections;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, AgentDiagnostics.Meter) &&
                instrument.Name is AgentDiagnostics.SqlProjectLockCleanupDispatchInUseMetricName or
                    AgentDiagnostics.SqlProjectLockCleanupDispatchRejectionMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated SQL cleanup dispatcher metric listener failure"));
        listener.Start();

        var entered = NewCompletion();
        using var allowFirstToReturn = new ManualResetEventSlim();
        var dispatcher = new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(1);
        var first = dispatcher.RunAsync(
            () =>
            {
                entered.TrySetResult();
                allowFirstToReturn.Wait();
                return Task.CompletedTask;
            },
            "release");

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var exception = await Assert.ThrowsAsync<SqlServerProjectLockCleanupDispatchUnavailableException>(
                () => dispatcher.RunAsync(() => Task.CompletedTask, "session-dispose"));

            Assert.Equal("session-dispose", exception.Phase);
            Assert.Equal(1, exception.MaximumConcurrentOperations);
            Assert.NotNull(Record.Exception(listener.RecordObservableInstruments));
        }
        finally
        {
            allowFirstToReturn.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(2));
        }

        await dispatcher.RunAsync(() => Task.CompletedTask, "release").WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task CleanupDispatcher_InUseMetricSettlesAfterProviderFailures()
    {
        _ = AgentDiagnostics.SqlProjectLockCleanupDispatchInUse;
        long currentInUse = -1;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument.Meter, AgentDiagnostics.Meter) &&
                instrument.Name == AgentDiagnostics.SqlProjectLockCleanupDispatchInUseMetricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) =>
            Volatile.Write(ref currentInUse, value));
        listener.Start();

        var dispatcher = new BoundedLongRunningSqlServerProjectLockCleanupDispatcher(1);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispatcher.RunAsync(
                () => throw new InvalidOperationException("simulated synchronous provider failure"),
                "release"));
        listener.RecordObservableInstruments();
        Assert.Equal(0, Volatile.Read(ref currentInUse));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispatcher.RunAsync(
                async () =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("simulated asynchronous provider failure");
                },
                "session-dispose"));
        listener.RecordObservableInstruments();
        Assert.Equal(0, Volatile.Read(ref currentInUse));

        await dispatcher.RunAsync(() => Task.CompletedTask, "release");
        listener.RecordObservableInstruments();
        Assert.Equal(0, Volatile.Read(ref currentInUse));
    }

    [Fact]
    public async Task DisposeAsync_DispatchSaturationDisposesSessionAndKeepsReleaseUnconfirmed()
    {
        var dispatcher = new RejectFirstCleanupDispatcher();
        var session = new FakeSession();
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:cleanup-dispatch-saturation",
            LongProbeInterval,
            TimeSpan.FromSeconds(2),
            new SemaphoreSlimProjectLockCommandGate(),
            dispatcher);

        var exception = await Assert.ThrowsAsync<SqlServerProjectLockCleanupDispatchUnavailableException>(
            () => lease.DisposeAsync().AsTask());

        Assert.Equal("release", exception.Phase);
        Assert.Equal(1, exception.MaximumConcurrentOperations);
        Assert.Contains("completion is unconfirmed", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(0, session.AbortCount);
        Assert.Equal(2, dispatcher.InvocationCount);
    }

    [Fact]
    public async Task DisposeAsync_ReturnsBeforeSynchronousBlockingReleaseInvocationSettles()
    {
        var releaseEntered = NewCompletion();
        using var allowReleaseToReturn = new ManualResetEventSlim();
        var session = new FakeSession
        {
            Release = _ =>
            {
                releaseEntered.TrySetResult();
                allowReleaseToReturn.Wait();
                return Task.CompletedTask;
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:blocking-release-invocation",
            LongProbeInterval,
            TimeSpan.FromMilliseconds(200));
        Task? dispose = null;
        var publicInvocation = Task.Run(() =>
        {
            dispose = lease.DisposeAsync().AsTask();
        });

        try
        {
            await publicInvocation.WaitAsync(TimeSpan.FromMilliseconds(500));
            await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose!.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal("release", exception.Phase);
            Assert.Equal(1, session.AbortCount);
        }
        finally
        {
            allowReleaseToReturn.Set();
            await publicInvocation.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task DisposeAsync_ReturnsBeforeSynchronousBlockingDisposeInvocationSettles()
    {
        var disposeEntered = NewCompletion();
        using var allowDisposeToReturn = new ManualResetEventSlim();
        var session = new FakeSession
        {
            DisposeOperation = () =>
            {
                disposeEntered.TrySetResult();
                allowDisposeToReturn.Wait();
                return ValueTask.CompletedTask;
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:blocking-dispose-invocation",
            LongProbeInterval,
            TimeSpan.FromMilliseconds(200));
        Task? dispose = null;
        var publicInvocation = Task.Run(() =>
        {
            dispose = lease.DisposeAsync().AsTask();
        });

        try
        {
            await publicInvocation.WaitAsync(TimeSpan.FromMilliseconds(500));
            await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose!.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal("session-dispose", exception.Phase);
            Assert.Equal(1, session.AbortCount);
        }
        finally
        {
            allowDisposeToReturn.Set();
            await publicInvocation.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task LateReleaseFaultDoesNotReplaceStableCleanupTimeoutResult()
    {
        var time = new ManualCleanupTimeProvider();
        var releaseEntered = NewCompletion();
        var releaseCompletion = NewCompletion();
        var session = new FakeSession
        {
            Release = _ =>
            {
                releaseEntered.TrySetResult();
                return releaseCompletion.Task;
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:late-release-fault",
            LongProbeInterval,
            TimeSpan.FromMilliseconds(200),
            new FakeCommandGate(),
            InlineCleanupDispatcher.Instance,
            time);
        var dispose = lease.DisposeAsync().AsTask();

        try
        {
            await releaseEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromMilliseconds(200));
            var first = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(TimeSpan.FromSeconds(2)));
            releaseCompletion.TrySetException(new InvalidOperationException("injected late release failure"));
            await Task.Yield();
            var second = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => lease.DisposeAsync().AsTask());

            Assert.Same(first, second);
            Assert.Equal("release", second.Phase);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(0, session.DisposeCount);
        }
        finally
        {
            releaseCompletion.TrySetResult();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    public void Constructor_RejectsOutOfRangeCleanupTimeout(int timeoutSeconds)
    {
        var session = new FakeSession();

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SqlServerProjectLockLease(
                session,
                "coding-agent:test:invalid-cleanup-timeout",
                LongProbeInterval,
                TimeSpan.FromSeconds(timeoutSeconds)));

        Assert.Equal("cleanupTimeout", exception.ParamName);
    }

    [Fact]
    public async Task MonitorProbeFailure_CancelsLifetimeAndDisposesSession()
    {
        var session = new FakeSession
        {
            Probe = _ => Task.FromException(new InvalidOperationException("injected probe failure"))
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:monitor-failure",
            TimeSpan.FromMilliseconds(10));

        await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
        await lease.DisposeAsync();

        Assert.True(session.ProbeCount >= 1);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task LeaseLinkedCallerToken_IsStillClassifiedAsLeaseLoss()
    {
        var probeEntered = NewCompletion();
        var session = new FakeSession
        {
            Probe = async cancellationToken =>
            {
                probeEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };
        var lease = CreateLease(session);
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            CancellationToken.None,
            lease.LeaseLostToken);

        var ensure = lease.EnsureActiveAsync(linkedCancellation.Token).AsTask();
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        session.RaiseConnectionLost();

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() => ensure);
        await lease.DisposeAsync();
    }
    [Fact]
    public async Task CallerCancellation_DoesNotPoisonAnOtherwiseActiveLease()
    {
        var probeEntered = NewCompletion();
        var session = new FakeSession
        {
            Probe = async cancellationToken =>
            {
                probeEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };
        var lease = CreateLease(session);
        using var cancellation = new CancellationTokenSource();

        var ensure = lease.EnsureActiveAsync(cancellation.Token).AsTask();
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ensure);
        Assert.False(lease.LeaseLostToken.IsCancellationRequested);

        session.Probe = _ => Task.CompletedTask;
        await lease.EnsureActiveAsync(CancellationToken.None);
        await lease.DisposeAsync();
    }

    [Fact]
    public async Task EnsureActive_ProbeFailureThenGateReleaseFailure_RemainsLeaseLossWithBothCauses()
    {
        var probeFailure = new IOException("injected ownership probe failure");
        var gateFailure = new InvalidOperationException("injected command-gate release failure");
        var commandGate = new FakeCommandGate
        {
            ReleaseOperation = () => throw gateFailure
        };
        var session = new FakeSession
        {
            Probe = _ => Task.FromException(probeFailure)
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:ensure-probe-and-gate-release-failure",
            LongProbeInterval,
            TimeSpan.FromSeconds(1),
            commandGate);

        try
        {
            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            var evidence = Assert.IsType<AggregateException>(exception.InnerException);
            Assert.Collection(
                evidence.InnerExceptions,
                first => Assert.Same(probeFailure, first),
                second => Assert.Same(gateFailure, second));
            await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));

            var later = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.Same(evidence, later.InnerException);
        }
        finally
        {
            commandGate.ReleaseOperation = () => { };
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task EnsureActive_CallerCancellationThenGateReleaseFailure_FailsClosedWithBothCauses()
    {
        var probeEntered = NewCompletion();
        var gateFailure = new InvalidOperationException("injected command-gate release failure");
        var commandGate = new FakeCommandGate
        {
            ReleaseOperation = () => throw gateFailure
        };
        var session = new FakeSession
        {
            Probe = async cancellationToken =>
            {
                probeEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:caller-cancellation-and-gate-release-failure",
            LongProbeInterval,
            TimeSpan.FromSeconds(1),
            commandGate);
        using var cancellation = new CancellationTokenSource();

        try
        {
            var ensure = lease.EnsureActiveAsync(cancellation.Token).AsTask();
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();

            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(() => ensure);
            var evidence = Assert.IsType<AggregateException>(exception.InnerException);
            Assert.Collection(
                evidence.InnerExceptions,
                first => Assert.IsAssignableFrom<OperationCanceledException>(first),
                second => Assert.Same(gateFailure, second));
            await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
        }
        finally
        {
            commandGate.ReleaseOperation = () => { };
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task EnsureActive_SuccessThenGateReleaseFailure_FailsClosed()
    {
        var gateFailure = new InvalidOperationException("injected command-gate release failure");
        var commandGate = new FakeCommandGate
        {
            ReleaseOperation = () => throw gateFailure
        };
        var session = new FakeSession();
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:successful-probe-and-gate-release-failure",
            LongProbeInterval,
            TimeSpan.FromSeconds(1),
            commandGate);

        try
        {
            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());

            Assert.Same(gateFailure, exception.InnerException);
            await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
            Assert.Equal(1, session.ProbeCount);
            Assert.Equal(1, commandGate.ReleaseCount);
        }
        finally
        {
            commandGate.ReleaseOperation = () => { };
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task EnsureActive_PrimaryFailureWithSuccessfulGateRelease_PreservesExceptionObject()
    {
        var primaryFailure = new ProjectLockLeaseLostException("injected authoritative lease loss");
        var commandGate = new FakeCommandGate();
        var session = new FakeSession
        {
            Probe = _ => Task.FromException(primaryFailure)
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:preserved-primary-failure",
            LongProbeInterval,
            TimeSpan.FromSeconds(1),
            commandGate);

        var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());

        Assert.Same(primaryFailure, exception);
        Assert.Equal(1, commandGate.ReleaseCount);
        await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
        await lease.DisposeAsync();
    }

    [Fact]
    public async Task Monitor_ProbeFailureThenGateReleaseFailure_RetainsBothCausesForLaterCallers()
    {
        var probeFailure = new IOException("injected monitor ownership probe failure");
        var gateFailure = new InvalidOperationException("injected monitor command-gate release failure");
        var commandGate = new FakeCommandGate
        {
            ReleaseOperation = () => throw gateFailure
        };
        var session = new FakeSession
        {
            Probe = _ => Task.FromException(probeFailure)
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:monitor-probe-and-gate-release-failure",
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(1),
            commandGate);

        try
        {
            await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
            commandGate.ReleaseOperation = () => { };

            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            var evidence = Assert.IsType<AggregateException>(exception.InnerException);
            Assert.Collection(
                evidence.InnerExceptions,
                first => Assert.Same(probeFailure, first),
                second => Assert.Same(gateFailure, second));
        }
        finally
        {
            commandGate.ReleaseOperation = () => { };
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task Monitor_GateReleaseFailureAfterSuccessfulProbe_CancelsLeaseAndRetainsCause()
    {
        var gateFailure = new InvalidOperationException("injected monitor command-gate release failure");
        var commandGate = new FakeCommandGate
        {
            ReleaseOperation = () => throw gateFailure
        };
        var session = new FakeSession();
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:monitor-gate-release-failure",
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(1),
            commandGate);

        try
        {
            await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
            commandGate.ReleaseOperation = () => { };

            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.Same(gateFailure, exception.InnerException);
            Assert.True(session.ProbeCount >= 1);
        }
        finally
        {
            commandGate.ReleaseOperation = () => { };
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task Monitor_GateWaitFailure_RetainsCauseForLaterCallers()
    {
        var waitFailure = new InvalidOperationException("injected monitor command-gate wait failure");
        var commandGate = new FakeCommandGate
        {
            WaitOperation = _ => Task.FromException(waitFailure)
        };
        var session = new FakeSession();
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:monitor-gate-wait-failure",
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromSeconds(1),
            commandGate);

        try
        {
            await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
            commandGate.WaitOperation = _ => Task.CompletedTask;

            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.Same(waitFailure, exception.InnerException);
            Assert.Equal(0, session.ProbeCount);
        }
        finally
        {
            commandGate.WaitOperation = _ => Task.CompletedTask;
            await lease.DisposeAsync();
        }
    }

    [Fact]
    public async Task Monitor_RetainedCauseIsStableForConcurrentLaterCallers()
    {
        var probeFailure = new IOException("injected stable monitor ownership probe failure");
        var session = new FakeSession
        {
            Probe = _ => Task.FromException(probeFailure)
        };
        var lease = new SqlServerProjectLockLease(
            session,
            "coding-agent:test:monitor-stable-retained-cause",
            TimeSpan.FromMilliseconds(10));

        await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
        var calls = Enumerable.Range(0, 16)
            .Select(_ => Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => lease.EnsureActiveAsync(CancellationToken.None).AsTask()))
            .ToArray();

        var exceptions = await Task.WhenAll(calls);

        Assert.All(exceptions, exception => Assert.Same(probeFailure, exception.InnerException));
        await lease.DisposeAsync();
    }

    [Theory]
    [InlineData("monitor")]
    [InlineData("command-gate")]
    public async Task CleanupDeadline_EarlierPendingPhaseCanExpireWithoutEnteringRelease(string phase)
    {
        var time = new ManualCleanupTimeProvider();
        var entered = NewCompletion();
        var allowFinish = NewCompletion();
        var session = new FakeSession();
        var gate = new FakeCommandGate();
        if (phase == "monitor")
        {
            session.Probe = _ => { entered.TrySetResult(); return allowFinish.Task; };
        }
        else
        {
            gate.WaitOperation = _ => { entered.TrySetResult(); return allowFinish.Task; };
        }
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:earlier-phase-expiry",
            phase == "monitor" ? TimeSpan.FromMilliseconds(10) : LongProbeInterval,
            TimeSpan.FromMilliseconds(200), gate, InlineCleanupDispatcher.Instance, time);
        try
        {
            if (phase == "monitor")
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var dispose = lease.DisposeAsync().AsTask();
            if (phase == "command-gate")
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitForCancellationAsync(lease.LeaseLostToken, TimeSpan.FromSeconds(2));
            time.Advance(TimeSpan.FromMilliseconds(200));

            var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
                () => dispose.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal(phase, exception.Phase);
            Assert.Equal(0, session.ReleaseCount);
            Assert.Equal(0, session.DisposeCount);
            Assert.Equal(1, session.AbortCount);
            Assert.Equal(1, time.CallbackCount);
        }
        finally
        {
            allowFinish.TrySetResult();
            // If setup fails, do not strand this fixture's manual deadline.
            time.Advance(TimeSpan.FromMilliseconds(200));
            _ = await Record.ExceptionAsync(() => lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        }
    }

    [Theory]
    [InlineData("command-gate", "success")]
    [InlineData("release", "success")]
    [InlineData("session-dispose", "success")]
    [InlineData("command-gate", "fault")]
    [InlineData("release", "fault")]
    [InlineData("session-dispose", "fault")]
    [InlineData("command-gate", "cancel")]
    [InlineData("release", "cancel")]
    [InlineData("session-dispose", "cancel")]
    public async Task CleanupDeadline_ElapsedWithoutTimerDeliveryRejectsLatePhaseCompletion(string phase, string outcome)
    {
        var time = new ManualCleanupTimeProvider();
        Exception failure = outcome == "cancel"
            ? new OperationCanceledException("injected phase cancellation")
            : new IOException("injected phase fault");
        Task Finish(string currentPhase)
        {
            if (currentPhase != phase)
                return Task.CompletedTask;
            time.Advance(TimeSpan.FromMilliseconds(200), fireTimers: false);
            return outcome == "success" ? Task.CompletedTask : Task.FromException(failure);
        }
        var gate = new FakeCommandGate { WaitOperation = _ => Finish("command-gate") };
        var session = new FakeSession
        {
            Release = _ => Finish("release"),
            DisposeOperation = () => new ValueTask(Finish("session-dispose"))
        };
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:late-phase-completion", LongProbeInterval,
            TimeSpan.FromMilliseconds(200), gate, InlineCleanupDispatcher.Instance, time);

        var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
            () => lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Equal(phase, exception.Phase);
        Assert.Equal(TimeSpan.FromMilliseconds(200), exception.CleanupTimeout);
        Assert.Contains("server-side release is unconfirmed", exception.Message, StringComparison.Ordinal);
        if (outcome != "success")
            Assert.Same(failure, exception.InnerException);
        Assert.Equal(0, time.CallbackCount);
        Assert.Equal(1, time.TimerCount);
        Assert.Equal(1, session.AbortCount);
        Assert.Equal(phase == "command-gate" ? 0 : 1, session.ReleaseCount);
        Assert.Equal(phase == "session-dispose" ? 1 : 0, session.DisposeCount);
        // Even an overdue successful gate acquisition must be released, never leaked.
        Assert.Equal(phase != "command-gate" || outcome == "success" ? 1 : 0, gate.ReleaseCount);
        var repeated = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(() => lease.DisposeAsync().AsTask());
        Assert.Same(exception, repeated);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("session-dispose")]
    public async Task CleanupDeadline_DelayedDispatchCannotStartProviderAfterExpiry(string delayedPhase)
    {
        var time = new ManualCleanupTimeProvider();
        var session = new FakeSession();
        var dispatcher = new ExpiringCleanupDispatcher(time, delayedPhase);
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:overdue-dispatch", LongProbeInterval,
            TimeSpan.FromMilliseconds(200), new FakeCommandGate(), dispatcher, time);

        var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
            () => lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Equal(delayedPhase, exception.Phase);
        Assert.Equal(delayedPhase == "release" ? 0 : 1, session.ReleaseCount);
        Assert.Equal(0, session.DisposeCount);
        Assert.Equal(1, session.AbortCount);
        Assert.Equal(0, time.CallbackCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupDeadline_UsesOneCumulativeWindowAcrossPhases(bool fireTimers)
    {
        var time = new ManualCleanupTimeProvider();
        var gate = new FakeCommandGate
        {
            WaitOperation = _ => { time.Advance(TimeSpan.FromMilliseconds(60), fireTimers); return Task.CompletedTask; }
        };
        var session = new FakeSession
        {
            Release = _ => { time.Advance(TimeSpan.FromMilliseconds(60), fireTimers); return Task.CompletedTask; },
            DisposeOperation = () => { time.Advance(TimeSpan.FromMilliseconds(80), fireTimers); return ValueTask.CompletedTask; }
        };
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:cumulative-deadline", LongProbeInterval,
            TimeSpan.FromMilliseconds(200), gate, InlineCleanupDispatcher.Instance, time);

        var exception = await Assert.ThrowsAsync<ProjectLockCleanupTimeoutException>(
            () => lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Equal("session-dispose", exception.Phase);
        Assert.Equal(TimeSpan.FromMilliseconds(200), time.Elapsed);
        Assert.Equal(1, time.TimerCount);
        Assert.Equal(fireTimers ? 1 : 0, time.CallbackCount);
        Assert.Equal(1, session.AbortCount);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Equal(1, gate.ReleaseCount);
    }

    [Fact]
    public async Task CleanupDeadline_WithinCumulativeWindowCompletesWithoutAbort()
    {
        var time = new ManualCleanupTimeProvider();
        var session = new FakeSession
        {
            Release = _ => { time.Advance(TimeSpan.FromMilliseconds(100)); return Task.CompletedTask; },
            DisposeOperation = () => { time.Advance(TimeSpan.FromMilliseconds(99)); return ValueTask.CompletedTask; }
        };
        var lease = new SqlServerProjectLockLease(
            session, "coding-agent:test:within-deadline", LongProbeInterval,
            TimeSpan.FromMilliseconds(200), new FakeCommandGate(), InlineCleanupDispatcher.Instance, time);

        await lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(TimeSpan.FromMilliseconds(199), time.Elapsed);
        Assert.Equal(0, time.CallbackCount);
        Assert.Equal(1, time.TimerCount);
        Assert.Equal(0, session.AbortCount);
        Assert.Equal(1, session.ReleaseCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public void CleanupDeadline_NullTimeProviderIsRejected()
    {
        var exception = Assert.Throws<ArgumentNullException>(() => new SqlServerProjectLockLease(
            new FakeSession(), "coding-agent:test:null-cleanup-clock", LongProbeInterval,
            TimeSpan.FromMilliseconds(200), new FakeCommandGate(), InlineCleanupDispatcher.Instance, null!));
        Assert.Equal("cleanupTimeProvider", exception.ParamName);
    }

    private sealed class ExpiringCleanupDispatcher(ManualCleanupTimeProvider time, string delayedPhase)
        : ISqlServerProjectLockCleanupDispatcher
    {
        public Task RunAsync(Func<Task> operation, string phase)
        {
            if (phase == delayedPhase)
                time.Advance(TimeSpan.FromMilliseconds(200), fireTimers: false);
            return operation();
        }
    }

    // Clock advancement and timer delivery are deliberately separate: runtime timer callbacks
    // can be delayed even though the monotonic cleanup budget has already elapsed.
    private sealed class ManualCleanupTimeProvider : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<ManualTimer> _timers = [];
        private long _timestamp;
        private int _callbackCount;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);
        public TimeSpan Elapsed => TimeSpan.FromTicks(GetTimestamp());
        public int CallbackCount => Volatile.Read(ref _callbackCount);
        public int TimerCount { get { lock (_sync) return _timers.Count; } }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_sync) _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan amount, bool fireTimers = true)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(amount, TimeSpan.Zero);
            Interlocked.Add(ref _timestamp, amount.Ticks);
            if (!fireTimers)
                return;
            ManualTimer[] timers;
            lock (_sync) timers = _timers.ToArray();
            foreach (var timer in timers)
                timer.FireIfDue();
        }

        private sealed class ManualTimer(ManualCleanupTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            private readonly object _sync = new();
            private long _due = long.MaxValue;
            private bool _disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                    throw new NotSupportedException("The cleanup fixture expects a single one-shot timer.");
                lock (_sync)
                {
                    if (_disposed) return false;
                    _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : checked(owner.GetTimestamp() + dueTime.Ticks);
                    return true;
                }
            }
            public void FireIfDue()
            {
                lock (_sync)
                {
                    if (_disposed || _due > owner.GetTimestamp()) return;
                    _due = long.MaxValue;
                }
                Interlocked.Increment(ref owner._callbackCount);
                callback(state);
            }
            public void Dispose() { lock (_sync) _disposed = true; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static SqlServerProjectLockLease CreateLease(FakeSession session) =>
        new(session, "coding-agent:test:lease", LongProbeInterval);

    private static TaskCompletionSource NewCompletion() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitForCancellationAsync(CancellationToken token, TimeSpan timeout)
    {
        if (token.IsCancellationRequested)
            return;

        var completion = NewCompletion();
        using var registration = token.Register(static state =>
        {
            ((TaskCompletionSource)state!).TrySetResult();
        }, completion);
        await completion.Task.WaitAsync(timeout);
    }

    private sealed class FakeCommandGate : ISqlServerProjectLockCommandGate
    {
        private int _releaseCount;
        private int _waitCount;

        public int ReleaseCount => Volatile.Read(ref _releaseCount);

        public int WaitCount => Volatile.Read(ref _waitCount);

        public Action ReleaseOperation { get; set; } = () => { };

        public Func<CancellationToken, Task> WaitOperation { get; set; } =
            _ => Task.CompletedTask;

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _waitCount);
            return WaitOperation(cancellationToken);
        }

        public void Release()
        {
            Interlocked.Increment(ref _releaseCount);
            ReleaseOperation();
        }
    }

    private sealed class InlineCleanupDispatcher : ISqlServerProjectLockCleanupDispatcher
    {
        internal static readonly InlineCleanupDispatcher Instance = new();

        private InlineCleanupDispatcher() { }

        public Task RunAsync(Func<Task> operation, string phase)
        {
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentException.ThrowIfNullOrWhiteSpace(phase);
            return operation();
        }
    }

    private sealed class RejectFirstCleanupDispatcher : ISqlServerProjectLockCleanupDispatcher
    {
        private int _invocationCount;

        public int InvocationCount => Volatile.Read(ref _invocationCount);

        public Task RunAsync(Func<Task> operation, string phase)
        {
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentException.ThrowIfNullOrWhiteSpace(phase);
            if (Interlocked.Increment(ref _invocationCount) == 1)
            {
                return Task.FromException(
                    new SqlServerProjectLockCleanupDispatchUnavailableException(phase, 1));
            }

            return operation();
        }
    }

    private sealed class FakeSession : ISqlServerProjectLockSession
    {
        private int _abortCount;
        private int _disposeCount;
        private int _probeCount;
        private int _releaseCount;

        public event Action? ConnectionLost;

        public bool IsOpen { get; set; } = true;

        public int AbortCount => Volatile.Read(ref _abortCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public int ProbeCount => Volatile.Read(ref _probeCount);

        public int ReleaseCount => Volatile.Read(ref _releaseCount);

        public Action AbortAction { get; set; } = () => { };

        public Func<ValueTask> DisposeOperation { get; set; } = () => ValueTask.CompletedTask;

        public Func<CancellationToken, Task> Probe { get; set; } = _ => Task.CompletedTask;

        public Func<CancellationToken, Task> Release { get; set; } = _ => Task.CompletedTask;

        public async Task ProbeOwnershipAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _probeCount);
            await Probe(cancellationToken);
        }

        public async Task ReleaseAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _releaseCount);
            await Release(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            IsOpen = false;
            return DisposeOperation();
        }

        public void Abort()
        {
            Interlocked.Increment(ref _abortCount);
            IsOpen = false;
            AbortAction();
        }

        public void RaiseConnectionLost()
        {
            IsOpen = false;
            ConnectionLost?.Invoke();
            IsOpen = true;
        }
    }
}

