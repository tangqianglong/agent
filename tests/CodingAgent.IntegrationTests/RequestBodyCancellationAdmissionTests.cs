using System.Buffers;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace CodingAgent.IntegrationTests;

public sealed class RequestBodyCancellationAdmissionTests
{
    [Theory]
    [InlineData("fallback")]
    [InlineData("zero-length")]
    [InlineData("feature")]
    public async Task AlreadyCancelledBodylessRequest_DoesNotEnterEndpoint(string detection)
    {
        using var cancellation = new CancellationTokenSource();
        using var original = new EofControlledStream([]);
        var context = Context(original, cancellation.Token);
        context.Request.Headers.Remove("Transfer-Encoding");
        if (detection == "zero-length") context.Request.ContentLength = 0;
        if (detection == "feature")
        {
            context.Request.ContentLength = 1;
            context.Request.Headers.TransferEncoding = "chunked";
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new DetectionFeature());
        }
        var pool = new RecordingPool();
        var calls = 0;
        var middleware = Middleware(_ => { calls++; return Task.CompletedTask; }, pool);
        cancellation.Cancel();

        var error = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));

        AssertSettled(context, original, pool, 0);
        Assert.Equal(0, original.ReadCalls);
        AssertDenied(error, calls, cancellation.Token);
    }

    [Fact]
    public async Task CancellationDuringBodylessDetection_IsCheckedAtEndpointBoundary()
    {
        using var cancellation = new CancellationTokenSource();
        using var original = new EofControlledStream([]);
        var context = Context(original, cancellation.Token);
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new DetectionFeature(cancellation.Cancel));
        var pool = new RecordingPool();
        var calls = 0;
        var middleware = Middleware(_ => { calls++; return Task.CompletedTask; }, pool);

        var error = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));

        AssertSettled(context, original, pool, 0);
        Assert.Equal(0, original.ReadCalls);
        AssertDenied(error, calls, cancellation.Token);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(65_536, false)]
    [InlineData(65_536, true)]
    [InlineData(65_537, false)]
    [InlineData(65_537, true)]
    [InlineData(131_072, false)]
    [InlineData(131_072, true)]
    public async Task SuccessfulEofAfterCancellation_DoesNotAdmitOrLeakBuffers(int length, bool asyncEof)
    {
        using var cancellation = new CancellationTokenSource();
        using var original = new EofControlledStream(Payload(length));
        var context = Context(original, cancellation.Token);
        var pool = new RecordingPool();
        var calls = 0;
        FileBufferingReadStream? buffered = null;
        string? tempFile = null;
        original.OnEof = async () =>
        {
            (buffered, tempFile) = AssertBuffered(context, length);
            if (asyncEof) await Task.Yield();
            cancellation.Cancel(); // Deliberately return successful EOF with a now-cancelled token.
        };
        var middleware = Middleware(_ => { calls++; return Task.CompletedTask; }, pool);

        var error = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));

        AssertSettled(context, original, pool, 2, buffered, tempFile);
        AssertReadTokens(original, cancellation.Token);
        AssertDenied(error, calls, cancellation.Token);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65_537)]
    public async Task NonCooperativePendingRead_RetainsOwnershipUntilItSettlesThenDenies(int length)
    {
        using var cancellation = new CancellationTokenSource();
        using var original = new EofControlledStream(Payload(length));
        var context = Context(original, cancellation.Token);
        var pool = new RecordingPool();
        var calls = 0;
        FileBufferingReadStream? buffered = null;
        string? tempFile = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        original.OnEof = async () =>
        {
            (buffered, tempFile) = AssertBuffered(context, length);
            entered.SetResult();
            await release.Task; // Physical read intentionally ignores request cancellation.
        };
        var middleware = Middleware(_ => { calls++; return Task.CompletedTask; }, pool);
        var pending = middleware.InvokeAsync(context);
        Exception? error;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            Assert.False(pending.IsCompleted);
            Assert.Same(buffered, context.Request.Body);
            Assert.Equal(2, pool.RentalCount);
            Assert.Equal(length > 65_536 ? 1 : 0, pool.ReturnCount);
            pool.AssertReturnedClean();
            Assert.True(original.CanRead);
            if (tempFile is not null) Assert.True(File.Exists(tempFile));
        }
        finally
        {
            release.TrySetResult();
            error = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        AssertSettled(context, original, pool, 2, buffered, tempFile);
        AssertReadTokens(original, cancellation.Token);
        AssertDenied(error, calls, cancellation.Token);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65_536)]
    [InlineData(65_537)]
    [InlineData(131_072)]
    public async Task UncancelledRequest_RemainsReplayableAndHostOwned(int length)
    {
        using var cancellation = new CancellationTokenSource();
        var payload = Payload(length);
        using var original = new EofControlledStream(payload);
        var context = Context(original, cancellation.Token);
        var pool = new RecordingPool();
        var calls = 0;
        FileBufferingReadStream? buffered = null;
        string? tempFile = null;
        var middleware = Middleware(async ctx =>
        {
            calls++;
            (buffered, tempFile) = AssertBuffered(ctx, length);
            Assert.Equal(0, buffered.Position);
            Assert.Equal(cancellation.Token, ctx.RequestAborted);
            using var replay = new MemoryStream();
            await buffered.CopyToAsync(replay, ctx.RequestAborted);
            Assert.Equal(payload, replay.ToArray());
            buffered.Position = 0;
            Assert.Equal(length == 0 ? -1 : payload[0], buffered.ReadByte());
        }, pool);

        await middleware.InvokeAsync(context);

        Assert.Equal(1, calls);
        Assert.False(cancellation.IsCancellationRequested);
        AssertSettled(context, original, pool, 2, buffered, tempFile);
        AssertReadTokens(original, cancellation.Token);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65_537)]
    public async Task EndpointCancellationAfterAdmission_DoesNotRewriteSuccessfulCompletion(int length)
    {
        using var cancellation = new CancellationTokenSource();
        using var original = new EofControlledStream(Payload(length));
        var context = Context(original, cancellation.Token);
        var pool = new RecordingPool();
        var calls = 0;
        FileBufferingReadStream? buffered = null;
        string? tempFile = null;
        var middleware = Middleware(ctx =>
        {
            calls++;
            (buffered, tempFile) = AssertBuffered(ctx, length);
            cancellation.Cancel();
            return Task.CompletedTask;
        }, pool);

        await middleware.InvokeAsync(context);

        Assert.Equal(1, calls);
        Assert.True(cancellation.IsCancellationRequested);
        AssertSettled(context, original, pool, 2, buffered, tempFile);
    }

    private static RequestBodyLimitMiddleware Middleware(RequestDelegate next, ArrayPool<byte> pool) =>
        new(next, new AgentHttpTransportOptions { MaxRequestBodyBytes = 131_072 }, pool);

    private static DefaultHttpContext Context(Stream body, CancellationToken cancellationToken)
    {
        var context = new DefaultHttpContext { RequestAborted = cancellationToken };
        context.Request.Method = "POST";
        context.Request.Headers.TransferEncoding = "chunked";
        context.Request.Body = body;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static (FileBufferingReadStream Buffered, string? TempFile) AssertBuffered(HttpContext context, int length)
    {
        var buffered = Assert.IsType<FileBufferingReadStream>(context.Request.Body);
        Assert.Equal(length, buffered.Length);
        Assert.Equal(length <= 65_536, buffered.InMemory);
        var tempFile = buffered.TempFileName;
        if (length > 65_536)
        {
            Assert.NotNull(tempFile);
            Assert.True(File.Exists(tempFile));
        }
        else Assert.Null(tempFile);
        return (buffered, tempFile);
    }

    private static void AssertSettled(
        HttpContext context,
        EofControlledStream original,
        RecordingPool pool,
        int expectedRentals,
        FileBufferingReadStream? buffered = null,
        string? tempFile = null)
    {
        Assert.Same(original, context.Request.Body);
        Assert.True(original.CanRead); // The host, not the middleware, still owns this stream.
        Assert.Equal(expectedRentals, pool.RentalCount);
        Assert.Equal(expectedRentals, pool.ReturnCount);
        pool.AssertReturnedClean();
        if (buffered is not null) Assert.False(buffered.CanRead);
        if (tempFile is not null) Assert.False(File.Exists(tempFile));
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length); // No synthetic transport error for cancellation.
    }

    private static void AssertDenied(Exception? error, int calls, CancellationToken originalToken)
    {
        Assert.True(calls == 0, "Cancelled request crossed the downstream admission boundary.");
        var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(originalToken, cancellation.CancellationToken);
        Assert.True(cancellation.CancellationToken.IsCancellationRequested);
    }

    private static void AssertReadTokens(EofControlledStream stream, CancellationToken expected)
    {
        Assert.NotEmpty(stream.ReadTokens);
        Assert.All(stream.ReadTokens, token => Assert.Equal(expected, token));
    }

    private static byte[] Payload(int length) => Enumerable.Range(0, length).Select(i => (byte)(i % 251 + 1)).ToArray();

    private sealed class DetectionFeature(Action? onDetection = null) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get { onDetection?.Invoke(); return false; } }
    }

    private sealed class EofControlledStream(byte[] payload) : MemoryStream(payload)
    {
        public Func<Task> OnEof { get; set; } = () => Task.CompletedTask;
        public int ReadCalls { get; private set; }
        public List<CancellationToken> ReadTokens { get; } = [];

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            ReadTokens.Add(cancellationToken);
            var read = Read(buffer.Span); // Do not let MemoryStream's cooperative async check hide the boundary.
            if (read == 0) await OnEof();
            return read;
        }
    }

    private sealed class RecordingPool : ArrayPool<byte>
    {
        private readonly List<byte[]> _rentals = [];
        private readonly List<(byte[] Buffer, bool Clean)> _returns = [];
        public int RentalCount => _rentals.Count;
        public int ReturnCount => _returns.Count;

        public override byte[] Rent(int minimumLength)
        {
            var buffer = new byte[minimumLength * 2];
            Array.Fill(buffer, (byte)0xA5);
            _rentals.Add(buffer);
            return buffer;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Contains(_rentals, item => ReferenceEquals(item, array));
            Assert.DoesNotContain(_returns, item => ReferenceEquals(item.Buffer, array));
            _returns.Add((array, array.All(value => value == 0)));
        }

        public void AssertReturnedClean() =>
            Assert.All(_returns, item => Assert.True(item.Clean, "Request bytes reached the underlying pool before erasure."));
    }
}
