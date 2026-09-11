using CodingAgent.Api.Coordination;
using CodingAgent.Application.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(ProcessTelemetryCollection.Name)]
public sealed class SqlServerProjectLockVerificationAdmissionTests
{
    [Fact]
    public async Task AlreadyCancelledCaller_DoesNotEnterGateOrProbe()
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());

        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(0, fixture.Gate.WaitCount);
        Assert.Equal(0, fixture.Gate.ReleaseCount);
        Assert.Equal(0, fixture.Session.ProbeCount);
        await AssertHealthyAsync(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GateCompletesAfterCallerCancellation_DoesNotStartProbe(bool asynchronous)
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        fixture.Gate.Wait = _ => CompleteAtBoundaryAsync(asynchronous, caller.Cancel);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());

        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(1, fixture.Gate.WaitCount);
        Assert.Equal(1, fixture.Gate.ReleaseCount);
        Assert.Equal(0, fixture.Session.ProbeCount);
        await AssertHealthyAsync(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProbeCompletesAfterCallerCancellation_DoesNotReturnSuccess(bool asynchronous)
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        fixture.Session.Probe = _ => CompleteAtBoundaryAsync(asynchronous, caller.Cancel);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());

        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(1, fixture.Session.ProbeCount);
        Assert.Equal(1, fixture.Gate.WaitCount);
        Assert.Equal(1, fixture.Gate.ReleaseCount);
        await AssertHealthyAsync(fixture);
    }

    [Fact]
    public async Task CallerCancellationDuringGateRelease_DoesNotReturnSuccess()
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        fixture.Gate.OnRelease = caller.Cancel;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());

        Assert.Equal(caller.Token, exception.CancellationToken);
        Assert.Equal(1, fixture.Session.ProbeCount);
        Assert.Equal(1, fixture.Gate.ReleaseCount);
        await AssertHealthyAsync(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLossDuringGateRelease_TakesPrecedenceOverCallerCancellation(bool cancelCaller)
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        fixture.Gate.OnRelease = () =>
        {
            fixture.Session.LoseConnection();
            if (cancelCaller)
                caller.Cancel();
        };

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());

        var waits = fixture.Gate.WaitCount;
        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => fixture.Lease.EnsureActiveAsync(CancellationToken.None).AsTask());
        Assert.Equal(waits, fixture.Gate.WaitCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalDuringGateRelease_RevokesVerificationBeforeReturn(bool cancelCaller)
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        Task? disposal = null;
        fixture.Gate.OnRelease = () =>
        {
            fixture.Gate.OnRelease = () => { };
            disposal = fixture.Lease.DisposeAsync().AsTask();
            if (cancelCaller)
                caller.Cancel();
        };

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());

        Assert.NotNull(disposal);
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => fixture.Lease.EnsureActiveAsync(CancellationToken.None).AsTask());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LossBeforeDependencyReturns_RemainsLeaseLoss(bool duringProbe, bool asynchronous)
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        Func<CancellationToken, Task> operation = _ => CompleteAtBoundaryAsync(asynchronous, () =>
        {
            fixture.Session.LoseConnection();
            caller.Cancel();
        });
        if (duringProbe)
            fixture.Session.Probe = operation;
        else
            fixture.Gate.Wait = operation;

        await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());

        Assert.Equal(duringProbe ? 1 : 0, fixture.Session.ProbeCount);
        Assert.Equal(1, fixture.Gate.ReleaseCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LateCancellationAndGateReleaseFailure_PreserveBothCauses(bool duringProbe, bool asynchronous)
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        var gateFailure = new IOException("injected gate release failure");
        Func<CancellationToken, Task> operation = _ => CompleteAtBoundaryAsync(asynchronous, caller.Cancel);
        if (duringProbe)
            fixture.Session.Probe = operation;
        else
            fixture.Gate.Wait = operation;
        fixture.Gate.OnRelease = () => throw gateFailure;

        var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());

        var evidence = Assert.IsType<AggregateException>(exception.InnerException);
        Assert.Collection(evidence.InnerExceptions,
            first => Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(first).CancellationToken),
            second => Assert.Same(gateFailure, second));
        Assert.Equal(duringProbe ? 1 : 0, fixture.Session.ProbeCount);
        Assert.Equal(1, fixture.Gate.ReleaseCount);
        var later = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
            () => fixture.Lease.EnsureActiveAsync(CancellationToken.None).AsTask());
        Assert.Same(evidence, later.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingProbeFailure_IsNotReplacedByCancellationDuringRelease(bool cancellationFailure)
    {
        await using var fixture = new Fixture();
        using var caller = new CancellationTokenSource();
        Exception primary = cancellationFailure
            ? new OperationCanceledException("injected probe interruption")
            : new IOException("injected ownership failure");
        fixture.Session.Probe = _ => Task.FromException(primary);
        fixture.Gate.OnRelease = caller.Cancel;

        if (cancellationFailure)
        {
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());
            Assert.Same(primary, exception);
            await AssertHealthyAsync(fixture);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => fixture.Lease.EnsureActiveAsync(caller.Token).AsTask());
            Assert.Same(primary, exception.InnerException);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedGateAdmission_NeverReleasesAnUnownedPermit(bool cancellationFailure)
    {
        await using var fixture = new Fixture();
        Exception primary = cancellationFailure
            ? new OperationCanceledException("injected gate interruption")
            : new IOException("injected gate failure");
        fixture.Gate.Wait = _ => Task.FromException(primary);

        if (cancellationFailure)
        {
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => fixture.Lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.Same(primary, exception);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<ProjectLockLeaseLostException>(
                () => fixture.Lease.EnsureActiveAsync(CancellationToken.None).AsTask());
            Assert.Same(primary, exception.InnerException);
        }
        Assert.Equal(1, fixture.Gate.WaitCount);
        Assert.Equal(0, fixture.Gate.ReleaseCount);
        Assert.Equal(0, fixture.Session.ProbeCount);
        if (cancellationFailure)
            await AssertHealthyAsync(fixture);
    }

    [Fact]
    public async Task SuccessfulVerification_BalancesGateAndKeepsLeaseReusable()
    {
        await using var fixture = new Fixture();
        await fixture.Lease.EnsureActiveAsync(CancellationToken.None);
        Assert.Equal(1, fixture.Gate.WaitCount);
        Assert.Equal(1, fixture.Gate.ReleaseCount);
        Assert.Equal(1, fixture.Session.ProbeCount);
        await AssertHealthyAsync(fixture);
    }

    private static async Task CompleteAtBoundaryAsync(bool asynchronous, Action atBoundary)
    {
        if (asynchronous)
            await Task.Yield();
        atBoundary(); // Deliberately ignore the dependency token and complete successfully.
    }

    private static async Task AssertHealthyAsync(Fixture fixture)
    {
        fixture.ResetHooks();
        Assert.False(fixture.Lease.LeaseLostToken.IsCancellationRequested);
        var waits = fixture.Gate.WaitCount;
        var releases = fixture.Gate.ReleaseCount;
        await fixture.Lease.EnsureActiveAsync(CancellationToken.None);
        Assert.False(fixture.Lease.LeaseLostToken.IsCancellationRequested);
        Assert.Equal(waits + 1, fixture.Gate.WaitCount);
        Assert.Equal(releases + 1, fixture.Gate.ReleaseCount);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public Session Session { get; } = new();
        public CommandGate Gate { get; } = new();
        public SqlServerProjectLockLease Lease { get; }

        public Fixture() => Lease = new SqlServerProjectLockLease(
            Session, "coding-agent:test:verification-admission", TimeSpan.FromHours(1),
            TimeSpan.FromSeconds(2), Gate, new InlineCleanupDispatcher());

        public void ResetHooks()
        {
            Session.Probe = _ => Task.CompletedTask;
            Gate.Wait = _ => Task.CompletedTask;
            Gate.OnRelease = () => { };
        }

        public async ValueTask DisposeAsync()
        {
            ResetHooks();
            await Lease.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class CommandGate : ISqlServerProjectLockCommandGate
    {
        private int _waitCount;
        private int _releaseCount;
        public int WaitCount => Volatile.Read(ref _waitCount);
        public int ReleaseCount => Volatile.Read(ref _releaseCount);
        public Func<CancellationToken, Task> Wait { get; set; } = _ => Task.CompletedTask;
        public Action OnRelease { get; set; } = () => { };

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _waitCount);
            return Wait(cancellationToken);
        }

        public void Release()
        {
            Interlocked.Increment(ref _releaseCount);
            OnRelease();
        }
    }

    private sealed class Session : ISqlServerProjectLockSession
    {
        private int _probeCount;
        public event Action? ConnectionLost;
        public bool IsOpen { get; private set; } = true;
        public int ProbeCount => Volatile.Read(ref _probeCount);
        public Func<CancellationToken, Task> Probe { get; set; } = _ => Task.CompletedTask;

        public Task ProbeOwnershipAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _probeCount);
            return Probe(cancellationToken);
        }

        public void LoseConnection()
        {
            IsOpen = false;
            ConnectionLost?.Invoke();
        }

        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Abort() => IsOpen = false;
        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InlineCleanupDispatcher : ISqlServerProjectLockCleanupDispatcher
    {
        public Task RunAsync(Func<Task> operation, string phase) => operation();
    }
}
