using System.Buffers;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace CodingAgent.IntegrationTests;

public sealed class RequestBodyBufferOwnershipTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(16_384, false)]
    [InlineData(16_384, true)]
    [InlineData(65_536, false)]
    [InlineData(65_536, true)]
    public void Pool_ErasesEntireRentalBeforeUnderlyingReturn(int requested, bool clearArray)
    {
        var inner = new RecordingPool();
        var pool = new RequestBodyBufferPool(inner);
        var buffer = pool.Rent(requested);
        Assert.Same(inner.Rentals.Single(), buffer);
        Assert.Equal(requested * 2, buffer.Length);
        Assert.All(buffer, value => Assert.Equal(0xA5, value));
        pool.Return(buffer, clearArray);
        inner.AssertSettled(1);
    }

    [Fact]
    public void Pool_RejectsNullWithoutInvokingUnderlyingPool()
    {
        var inner = new RecordingPool();
        var pool = new RequestBodyBufferPool(inner);
        Assert.Throws<ArgumentNullException>(() => pool.Return(null!));
        Assert.Equal(0, inner.ReturnCount);
    }

    [Fact]
    public void Pool_ErasesBeforeUnderlyingReturnThrows()
    {
        var inner = new RecordingPool { ThrowOnReturnNumber = 1 };
        var pool = new RequestBodyBufferPool(inner);
        var rental = pool.Rent(123);
        Assert.Throws<InjectedPoolException>(() => pool.Return(rental));
        inner.AssertSettled(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16_383)]
    [InlineData(16_384)]
    [InlineData(65_535)]
    [InlineData(65_536)]
    [InlineData(65_537)]
    [InlineData(131_072)]
    public async Task Request_IsReplayableWithoutEarlyErasure_ThenEveryRentalIsErased(int length)
    {
        var payload = Payload(length);
        using var original = new MemoryStream(payload);
        var context = Context(original);
        var pool = new RecordingPool();
        var entered = false;
        string? tempFile = null;
        var middleware = Middleware(async ctx =>
        {
            entered = true;
            var buffered = Assert.IsType<FileBufferingReadStream>(ctx.Request.Body);
            Assert.Equal(0, buffered.Position);
            Assert.Equal(length <= 65_536, buffered.InMemory);
            if (!buffered.InMemory)
            {
                tempFile = buffered.TempFileName;
                Assert.True(File.Exists(tempFile));
                Assert.Equal(1, pool.ReturnCount); // Only the old in-memory buffer was released.
                pool.AssertReturnedClean();
            }
            else
            {
                Assert.Equal(0, pool.ReturnCount);
            }
            using var copy = new MemoryStream();
            await buffered.CopyToAsync(copy);
            Assert.Equal(payload, copy.ToArray());
            buffered.Position = 0;
            Assert.Equal(length == 0 ? -1 : payload[0], buffered.ReadByte());
        }, pool);

        await middleware.InvokeAsync(context);

        Assert.True(entered);
        Assert.Same(original, context.Request.Body);
        Assert.True(original.CanRead);
        pool.AssertSettled(2);
        if (tempFile is not null) Assert.False(File.Exists(tempFile));
    }

    [Theory]
    [InlineData("declared", 413)]
    [InlineData("encoding", 415)]
    [InlineData("no-body", 200)]
    public async Task EarlyExit_DoesNotRent(string mode, int expectedStatus)
    {
        using var original = new MemoryStream(Payload(512));
        var context = Context(original);
        var pool = new RecordingPool();
        if (mode == "declared") context.Request.ContentLength = 257;
        if (mode == "encoding") context.Request.Headers.ContentEncoding = "gzip";
        if (mode == "no-body") context.Request.Headers.Remove("Transfer-Encoding");
        var entered = false;
        var middleware = Middleware(_ => { entered = true; return Task.CompletedTask; }, pool, 256);

        await middleware.InvokeAsync(context);

        Assert.Equal(mode == "no-body", entered);
        Assert.Equal(expectedStatus, context.Response.StatusCode);
        Assert.Same(original, context.Request.Body);
        Assert.Equal(0, pool.RentalCount);
        Assert.Equal(0, pool.ReturnCount);
    }

    [Theory]
    [InlineData(256, 200)]
    [InlineData(257, 413)]
    public async Task UnknownLength_KeepsExactLimitAndCleansAllBuffers(int length, int expectedStatus)
    {
        using var original = new MemoryStream(Payload(length));
        var context = Context(original);
        var pool = new RecordingPool();
        var entered = false;
        var middleware = Middleware(_ => { entered = true; return Task.CompletedTask; }, pool, 256);

        await middleware.InvokeAsync(context);

        Assert.Equal(length <= 256, entered);
        Assert.Equal(expectedStatus, context.Response.StatusCode);
        Assert.Same(original, context.Request.Body);
        pool.AssertSettled(2);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("cancel")]
    [InlineData("disposed")]
    [InlineData("413")]
    [InlineData("408")]
    public async Task PartialReadFailure_CleansEvenBytesWrittenByFailingRead(string fault)
    {
        Exception failure = fault switch
        {
            "io" => new IOException("synthetic failure"),
            "cancel" => new OperationCanceledException(),
            "disposed" => new ObjectDisposedException("synthetic source"),
            "413" => new BadHttpRequestException("synthetic limit", 413),
            "408" => new BadHttpRequestException("synthetic rate timeout", 408),
            _ => throw new ArgumentException(nameof(fault))
        };
        using var original = new PartialFailureStream(failure);
        var context = Context(original);
        var pool = new RecordingPool();
        var entered = false;
        var middleware = Middleware(_ => { entered = true; return Task.CompletedTask; }, pool);

        var observed = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));

        if (fault is "413" or "408")
        {
            Assert.Null(observed);
            Assert.Equal(int.Parse(fault), context.Response.StatusCode);
        }
        else Assert.Same(failure, observed);
        Assert.False(entered);
        Assert.Same(original, context.Request.Body);
        Assert.True(original.CanRead);
        pool.AssertSettled(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownstreamFailure_DisposesMemoryOrFileBufferWithoutClosingOriginal(bool spill)
    {
        using var original = new MemoryStream(Payload(spill ? 70_000 : 100));
        var context = Context(original);
        var pool = new RecordingPool();
        var failure = new InvalidOperationException("synthetic downstream failure");
        string? tempFile = null;
        var middleware = Middleware(ctx =>
        {
            var buffered = Assert.IsType<FileBufferingReadStream>(ctx.Request.Body);
            tempFile = buffered.TempFileName;
            if (spill) Assert.True(File.Exists(tempFile));
            throw failure;
        }, pool);

        Assert.Same(failure, await Record.ExceptionAsync(() => middleware.InvokeAsync(context)));

        Assert.Same(original, context.Request.Body);
        pool.AssertSettled(2);
        if (tempFile is not null) Assert.False(File.Exists(tempFile));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RentFailure_RestoresOriginalAndReleasesAnyEarlierRental(int rentalNumber)
    {
        using var original = new MemoryStream(Payload(123));
        var context = Context(original);
        var pool = new RecordingPool { ThrowOnRentNumber = rentalNumber };
        var middleware = Middleware(_ => throw new InvalidOperationException("must not reach next"), pool);

        await Assert.ThrowsAsync<InjectedPoolException>(() => middleware.InvokeAsync(context));

        Assert.Same(original, context.Request.Body);
        Assert.True(original.CanRead);
        pool.AssertSettled(rentalNumber - 1);
    }

    [Fact]
    public async Task ScratchReturnFailure_StillRestoresBodyAndReleasesFrameworkRental()
    {
        using var original = new MemoryStream(Payload(123));
        var context = Context(original);
        var pool = new RecordingPool { ThrowOnReturnNumber = 1 };
        var middleware = Middleware(_ => Task.CompletedTask, pool);

        await Assert.ThrowsAsync<InjectedPoolException>(() => middleware.InvokeAsync(context));

        Assert.Same(original, context.Request.Body);
        pool.AssertSettled(2);
    }

    [Fact]
    public async Task PendingRead_IsNotReturnedBeforeCancellationSettles()
    {
        using var cancellation = new CancellationTokenSource();
        using var original = new BlockingStream();
        var context = Context(original);
        context.RequestAborted = cancellation.Token;
        var pool = new RecordingPool();
        var middleware = Middleware(_ => throw new InvalidOperationException("must not reach next"), pool);
        var pending = middleware.InvokeAsync(context);
        try
        {
            await original.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, pool.RentalCount);
            Assert.Equal(0, pool.ReturnCount);
            Assert.False(pending.IsCompleted);
        }
        finally { cancellation.Cancel(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(original, context.Request.Body);
        pool.AssertSettled(2);
    }

    [Fact]
    public async Task ConcurrentRequests_KeepIndependentOwnershipUntilEachDownstreamSettles()
    {
        var pool = new RecordingPool();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstBody = new MemoryStream(Payload(99));
        using var secondBody = new MemoryStream(Payload(177));
        var first = Context(firstBody);
        var second = Context(secondBody);
        var middleware = Middleware(async ctx =>
        {
            var isFirst = ReferenceEquals(ctx, first);
            (isFirst ? firstEntered : secondEntered).SetResult();
            await (isFirst ? firstRelease : secondRelease).Task;
            using var copy = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(copy);
            Assert.Equal(Payload(isFirst ? 99 : 177), copy.ToArray());
        }, pool);
        var task1 = middleware.InvokeAsync(first);
        var task2 = middleware.InvokeAsync(second);
        try
        {
            await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, pool.RentalCount);
            Assert.Equal(0, pool.ReturnCount);
            firstRelease.SetResult();
            await task1.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, pool.ReturnCount);
            pool.AssertReturnedClean();
            Assert.False(task2.IsCompleted);
            secondRelease.SetResult();
            await task2.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(firstBody, first.Request.Body);
            Assert.Same(secondBody, second.Request.Body);
            pool.AssertSettled(4);
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
            await Task.WhenAll(task1, task2).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static RequestBodyLimitMiddleware Middleware(RequestDelegate next, ArrayPool<byte> pool, int limit = 131_072) =>
        new(next, new AgentHttpTransportOptions { MaxRequestBodyBytes = limit }, pool);

    private static DefaultHttpContext Context(Stream body)
    {
        var context = new DefaultHttpContext { RequestServices = new EmptyServices() };
        context.Request.Method = "POST";
        context.Request.Headers.TransferEncoding = "chunked";
        context.Request.Body = body;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static byte[] Payload(int count) => Enumerable.Range(0, count).Select(i => (byte)(i % 251 + 1)).ToArray();

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class InjectedPoolException : Exception;

    // This pool deliberately never clears a return, including clearArray:true. It records
    // the bytes on entry, before a retaining/dropping implementation could obscure a leak.
    private sealed class RecordingPool : ArrayPool<byte>
    {
        private readonly object _sync = new();
        private readonly List<byte[]> _rentals = [];
        private readonly List<(byte[] Buffer, bool Clean)> _returns = [];
        private int _rentAttempts;
        public int ThrowOnRentNumber { get; init; }
        public int ThrowOnReturnNumber { get; init; }
        public byte[][] Rentals { get { lock (_sync) return _rentals.ToArray(); } }
        public int RentalCount { get { lock (_sync) return _rentals.Count; } }
        public int ReturnCount { get { lock (_sync) return _returns.Count; } }

        public override byte[] Rent(int minimumLength)
        {
            lock (_sync)
            {
                if (++_rentAttempts == ThrowOnRentNumber) throw new InjectedPoolException();
                var array = new byte[Math.Max(1, minimumLength * 2)];
                Array.Fill(array, (byte)0xA5);
                _rentals.Add(array);
                return array;
            }
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            lock (_sync)
            {
                Assert.Contains(_rentals, item => ReferenceEquals(item, array));
                Assert.DoesNotContain(_returns, item => ReferenceEquals(item.Buffer, array));
                _returns.Add((array, array.All(value => value == 0)));
                if (_returns.Count == ThrowOnReturnNumber) throw new InjectedPoolException();
            }
        }

        public void AssertReturnedClean()
        {
            lock (_sync) Assert.All(_returns, item => Assert.True(item.Clean, "Dirty bytes reached underlying Return."));
        }

        public void AssertSettled(int expected)
        {
            Assert.Equal(expected, RentalCount);
            Assert.Equal(expected, ReturnCount);
            AssertReturnedClean();
        }
    }

    private sealed class PartialFailureStream(Exception failure) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span[..Math.Min(buffer.Length, 37)].Fill(0x53);
            return ValueTask.FromException<int>(failure);
        }
    }

    private sealed class BlockingStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span[..Math.Min(buffer.Length, 37)].Fill(0x53);
            Entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
