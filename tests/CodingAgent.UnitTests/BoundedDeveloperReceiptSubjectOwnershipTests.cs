using System.Buffers;
using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class BoundedDeveloperReceiptSubjectOwnershipTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly DeveloperReceiptAuthentication Authentication = new("test", "ES256", "test", 1, "test");

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task AbandonedSigning_OwnsSlicedSubjectUntilPhysicalSettlement(
        bool hardDeadline, bool managedMemory, bool disposeBoundary)
    {
        byte[] backing = [90, 91, 1, 2, 3, 4, 5, 92, 93];
        byte[] expected = [1, 2, 3, 4, 5];
        using var manager = new BorrowedMemory(backing);
        ReadOnlyMemory<byte> subject = managedMemory ? manager.Borrowed.Slice(2, 5) : backing.AsMemory(2, 5);
        var started = Signal();
        var release = Signal();
        var late = new TaskCompletionSource<(byte[] Bytes, byte[] Signature)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlines = new ManualDeadlines();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var caller = new CancellationTokenSource();
        byte[]? firstRead = null;
        var inner = new CapturingAuthenticator
        {
            Handler = async (domain, memory, _) =>
            {
                Assert.Equal("receipt/test-v1", domain);
                firstRead = memory.ToArray();
                started.TrySetResult();
                await release.Task;
                try
                {
                    var bytes = memory.ToArray();
                    var signature = key.SignData(memory.Span, HashAlgorithmName.SHA256);
                    late.TrySetResult((bytes, signature));
                    return Authentication;
                }
                catch (Exception exception)
                {
                    late.TrySetException(exception);
                    throw;
                }
            }
        };
        using var boundary = Create(inner, deadlines);
        try
        {
            var pending = boundary.SignAsync("receipt/test-v1", subject, caller.Token).AsTask();
            await started.Task.WaitAsync(TestTimeout);
            if (hardDeadline)
            {
                deadlines.Hard.TrySetResult();
                await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => pending.WaitAsync(TestTimeout));
            }
            else
            {
                caller.Cancel();
                var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeout));
                Assert.Equal(caller.Token, exception.CancellationToken);
            }

            // Reuse/disposal occurs only AFTER the boundary's returned task is terminal.
            Array.Fill(backing, (byte)127);
            if (managedMemory)
                ((IDisposable)manager).Dispose();
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
                () => boundary.SignAsync("receipt/test-v1", expected, CancellationToken.None).AsTask());
            Assert.Equal(1, inner.AsyncCalls);
            Assert.Equal(DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated, boundary.GetRuntimeStatus().Condition);
            if (disposeBoundary)
                boundary.Dispose();
            Assert.Equal(0, inner.DisposeCalls);
            release.TrySetResult();
            var observed = await late.Task.WaitAsync(TestTimeout);
            Assert.Equal(expected, firstRead);
            Assert.Equal(expected, observed.Bytes);
            Assert.True(key.VerifyData(expected, observed.Signature, HashAlgorithmName.SHA256));
            Assert.False(key.VerifyData(backing.AsSpan(2, 5), observed.Signature, HashAlgorithmName.SHA256));
            if (!disposeBoundary)
            {
                inner.Handler = (_, _, _) => ValueTask.FromResult(Authentication);
                await UntilAdmitted(boundary);
                Assert.Equal(2, inner.AsyncCalls);
            }
        }
        finally
        {
            release.TrySetResult();
            boundary.Dispose();
            await inner.Disposed.Task.WaitAsync(TestTimeout);
        }
        Assert.Equal(1, inner.DisposeCalls);
        Assert.Equal(0, inner.SyncCalls);
    }

    public static TheoryData<bool, string?> InvalidDomains()
    {
        var data = new TheoryData<bool, string?>();
        foreach (var synchronous in new[] { false, true })
            foreach (var domain in new string?[] { null, "", " ", "UPPER", "under_score", "receipt\ntest", "réceipt", new('a', 129) })
                data.Add(synchronous, domain);
        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidDomains))]
    public async Task InvalidDomain_IsRejectedBeforeDeadlineOrProviderWithoutLeakingCapacity(bool synchronous, string? domain)
    {
        var inner = new CapturingAuthenticator();
        var deadlines = new ManualDeadlines();
        using var boundary = Create(inner, deadlines);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Invoke(boundary, synchronous, domain!, new byte[] { 1 }));
        Assert.Equal("receiptDomain", error.ParamName);
        Assert.Equal(0, inner.AsyncCalls);
        Assert.Equal(0, deadlines.Calls);
        Assert.Same(Authentication, await boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None));
        Assert.Equal(1, inner.AsyncCalls);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 16385)]
    [InlineData(true, 16385)]
    public async Task InvalidSubject_IsRejectedBeforeDeadlineOrProviderWithoutLeakingCapacity(bool synchronous, int length)
    {
        var inner = new CapturingAuthenticator();
        var deadlines = new ManualDeadlines();
        using var boundary = Create(inner, deadlines);
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Invoke(boundary, synchronous, "domain", new byte[length]));
        Assert.Equal("receiptSubject", error.ParamName);
        Assert.Equal(0, inner.AsyncCalls);
        Assert.Equal(0, deadlines.Calls);
        Assert.Same(Authentication, await boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidDomainAndSubject_RetainCanonicalDomainErrorPrecedence(bool synchronous)
    {
        using var boundary = Create(new CapturingAuthenticator(), new ManualDeadlines());
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Invoke(boundary, synchronous, "UPPER", []));
        Assert.Equal("receiptDomain", error.ParamName);
    }

    [Fact]
    public void SynchronousOversizedSubject_IsRejectedBeforeProportionalAllocation()
    {
        using var boundary = Create(new CapturingAuthenticator(), new ManualDeadlines());
        Assert.Throws<ArgumentOutOfRangeException>(() => boundary.Sign("domain", new byte[16385]));
        var oversized = new byte[4 * 1024 * 1024];
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<ArgumentOutOfRangeException>(() => boundary.Sign("domain", oversized));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(allocated, 0, 64 * 1024);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 16384)]
    [InlineData(true, 16384)]
    public async Task InclusiveBounds_PreserveExactSliceDomainAndAsyncDispatch(bool synchronous, int length)
    {
        var bytes = new byte[length + 4];
        RandomNumberGenerator.Fill(bytes);
        var expected = bytes.AsSpan(2, length).ToArray();
        var domain = new string('a', 128);
        var inner = new CapturingAuthenticator
        {
            Handler = (actualDomain, memory, token) =>
            {
                Assert.Equal(domain, actualDomain);
                Assert.Equal(expected, memory.ToArray());
                Assert.True(token.CanBeCanceled);
                return ValueTask.FromResult(Authentication);
            }
        };
        using var boundary = Create(inner, new ManualDeadlines());
        var actual = synchronous ? boundary.Sign(domain, bytes.AsSpan(2, length)) :
            await boundary.SignAsync(domain, bytes.AsMemory(2, length), CancellationToken.None);
        Assert.Same(Authentication, actual);
        Assert.Equal(1, inner.AsyncCalls);
        Assert.Equal(0, inner.SyncCalls);
    }

    [Fact]
    public async Task OwnedCopy_PrecedesDeadlineCallbacksAndProviderPublication()
    {
        byte[] backing = [1, 2, 3];
        using var manager = new BorrowedMemory(backing);
        var inner = new CapturingAuthenticator
        {
            Handler = (_, memory, _) =>
            {
                Assert.Equal(new byte[] { 1, 2, 3 }, memory.ToArray());
                return ValueTask.FromResult(Authentication);
            }
        };
        var deadlines = new ManualDeadlines { OnCreate = () => ((IDisposable)manager).Dispose() };
        using var boundary = Create(inner, deadlines);
        Assert.Same(Authentication, await boundary.SignAsync("domain", manager.Borrowed, CancellationToken.None));
    }

    [Fact]
    public async Task UnreadableMemory_ReleasesAdmissionWithoutDeadlineOrProviderWork()
    {
        using var manager = new BorrowedMemory([1]);
        ((IDisposable)manager).Dispose();
        var inner = new CapturingAuthenticator();
        var deadlines = new ManualDeadlines();
        using var boundary = Create(inner, deadlines);
        for (var attempt = 0; attempt < 2; attempt++)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => boundary.SignAsync("domain", manager.Borrowed, CancellationToken.None).AsTask());
        Assert.Equal(0, inner.AsyncCalls);
        Assert.Equal(0, deadlines.Calls);
        Assert.Same(Authentication, await boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposedBoundary_WinsOverInvalidInputAndCallerCancellation(bool synchronous)
    {
        using var manager = new BorrowedMemory([1]);
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var deadlines = new ManualDeadlines();
        var inner = new CapturingAuthenticator();
        using var boundary = Create(inner, deadlines);
        boundary.Dispose();
        if (synchronous)
            Assert.Throws<ObjectDisposedException>(() => boundary.Sign("UPPER", []));
        else
            await Assert.ThrowsAsync<ObjectDisposedException>(() => boundary.SignAsync("UPPER", manager.Borrowed, caller.Token).AsTask());
        Assert.Equal(0, manager.Reads);
        Assert.Equal(0, deadlines.Calls);
        Assert.Equal(0, inner.AsyncCalls);
    }

    [Fact]
    public async Task PreCancelledCaller_WinsBeforeInputReadAndKeepsTokenIdentity()
    {
        using var manager = new BorrowedMemory([1]);
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var inner = new CapturingAuthenticator();
        var deadlines = new ManualDeadlines();
        using var boundary = Create(inner, deadlines);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => boundary.SignAsync("UPPER", manager.Borrowed, caller.Token).AsTask());
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(0, manager.Reads);
        Assert.Equal(0, inner.AsyncCalls);
        Assert.Equal(0, deadlines.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaturatedBoundary_WinsBeforeInvalidInputOrExtraWork(bool synchronous)
    {
        var started = Signal();
        var release = Signal();
        var inner = new CapturingAuthenticator
        {
            Handler = async (_, _, _) => { started.TrySetResult(); await release.Task; return Authentication; }
        };
        var deadlines = new ManualDeadlines();
        using var boundary = Create(inner, deadlines);
        var pending = boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask();
        try
        {
            await started.Task.WaitAsync(TestTimeout);
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => Invoke(boundary, synchronous, "UPPER", []));
            Assert.Equal(1, inner.AsyncCalls);
            Assert.Equal(2, deadlines.Calls);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(TestTimeout);
        }
    }

    private static async Task Invoke(BoundedDeveloperReceiptAuthenticator boundary, bool synchronous, string domain, byte[] subject)
    {
        if (synchronous)
            boundary.Sign(domain, subject);
        else
            await boundary.SignAsync(domain, subject, CancellationToken.None);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static BoundedDeveloperReceiptAuthenticator Create(CapturingAuthenticator inner, ManualDeadlines deadlines) =>
        new(inner, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), 1, TimeSpan.FromSeconds(30),
            NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance, deadlines.Delay);

    private static async Task UntilAdmitted(BoundedDeveloperReceiptAuthenticator boundary)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            try
            {
                await boundary.SignAsync("domain", new byte[] { 1 }, timeout.Token);
                return;
            }
            catch (DeveloperReceiptAuthenticationProviderUnavailableException)
            {
                await Task.Yield();
            }
        }
    }

    private sealed class ManualDeadlines
    {
        public TaskCompletionSource Hard { get; } = Signal();
        public Action? OnCreate { get; init; }
        public int Calls { get; private set; }
        public Task Delay(TimeSpan delay, CancellationToken token)
        {
            Calls++;
            OnCreate?.Invoke();
            // Only the first operation can be terminated by the test's hard-deadline signal.
            return Calls == 2 ? Hard.Task.WaitAsync(token) : Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
    }

    private sealed class BorrowedMemory(byte[] bytes) : MemoryManager<byte>
    {
        private bool _disposed;
        public int Reads { get; private set; }
        public Memory<byte> Borrowed => CreateMemory(bytes.Length);
        public override Span<byte> GetSpan()
        {
            Reads++;
            ObjectDisposedException.ThrowIf(_disposed, this);
            return bytes;
        }
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) => _disposed = true;
    }

    private sealed class CapturingAuthenticator : IDeveloperReceiptAuthenticator, IDisposable
    {
        private int _asyncCalls;
        private int _syncCalls;
        private int _disposeCalls;
        public Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<DeveloperReceiptAuthentication>> Handler { get; set; } =
            (_, _, _) => ValueTask.FromResult(Authentication);
        public TaskCompletionSource Disposed { get; } = Signal();
        public int AsyncCalls => Volatile.Read(ref _asyncCalls);
        public int SyncCalls => Volatile.Read(ref _syncCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public bool CanSign => true;
        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() => new(DeveloperReceiptAuthenticationRuntimeCondition.Ready);
        public DeveloperReceiptAuthentication Sign(string receiptDomain, ReadOnlySpan<byte> receiptSubject)
        {
            Interlocked.Increment(ref _syncCalls);
            return Authentication;
        }
        public ValueTask<DeveloperReceiptAuthentication> SignAsync(string receiptDomain, ReadOnlyMemory<byte> receiptSubject, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asyncCalls);
            return Handler(receiptDomain, receiptSubject, cancellationToken);
        }
        public bool Verify(string receiptDomain, DeveloperReceiptAuthentication authentication, ReadOnlySpan<byte> receiptSubject) => false;
        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCalls);
            Disposed.TrySetResult();
        }
    }
}
