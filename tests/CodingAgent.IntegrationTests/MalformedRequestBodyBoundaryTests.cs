using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Middleware;
using CodingAgent.Application.Observability;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Xunit.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class MalformedRequestBodyBoundaryTests(ITestOutputHelper output)
{
    private const string Canary = "SYNTHETIC_PRIVATE_BODY_526";
    private const string Correlation = "13a22fdf29ef4772a684f3082ac5021a";

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(70_000)]
    public async Task PreReadBadRequest_IsSanitizedAndReleasesOwnedBuffers(int prefixLength)
    {
        var failure = new BadHttpRequestException(Canary, 400);
        using var source = new FailingBody(prefixLength, failure);
        var context = Context(source);
        var pool = new TrackingPool();
        var entered = false;
        var middleware = Middleware(_ => { entered = true; return Task.CompletedTask; }, pool);
        source.ObserveFailure = () => ObserveBufferedBody(context, prefixLength > 65_536);

        var observed = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));

        Assert.False(entered);
        Assert.Same(source, context.Request.Body);
        Assert.True(source.CanRead);
        pool.AssertSettled();
        source.AssertBufferDisposed();
        output.WriteLine($"MALFORMED526 construction-and-cleanup passed prefix={prefixLength}");
        Assert.Null(observed);
        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
        AssertProblem(Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("cancel")]
    [InlineData("disposed")]
    [InlineData("431")]
    [InlineData("500")]
    public async Task OtherPreReadFailures_AreNotReclassified(string fault)
    {
        Exception failure = fault switch
        {
            "io" => new IOException(Canary),
            "cancel" => new OperationCanceledException(Canary),
            "disposed" => new ObjectDisposedException(Canary),
            _ => new BadHttpRequestException(Canary, int.Parse(fault, CultureInfo.InvariantCulture))
        };
        using var source = new FailingBody(70_000, failure);
        var context = Context(source);
        var pool = new TrackingPool();
        source.ObserveFailure = () => ObserveBufferedBody(context, true);
        var middleware = Middleware(_ => throw new InvalidOperationException("must not reach endpoint"), pool);

        Assert.Same(failure, await Record.ExceptionAsync(() => middleware.InvokeAsync(context)));
        Assert.Same(source, context.Request.Body);
        Assert.True(source.CanRead);
        Assert.Equal(0, context.Response.Body.Length);
        pool.AssertSettled();
        source.AssertBufferDisposed();
    }

    public static IEnumerable<object[]> TransportRejectionCases()
    {
        foreach (var status in new[] { 408, 413 })
            foreach (var length in new[] { 0, 31, 70_000 })
                yield return [status, length];
    }

    [Theory]
    [MemberData(nameof(TransportRejectionCases))]
    public async Task ExistingTransportRejections_KeepTheirStatusAndCleanup(int status, int length)
    {
        using var observer = new BodyRejectionObserver();
        using var source = new FailingBody(length, new BadHttpRequestException(Canary, status));
        var context = Context(source);
        var pool = new TrackingPool();
        source.ObserveFailure = () => ObserveBufferedBody(context, length > 65_536);
        var middleware = Middleware(_ => throw new InvalidOperationException("must not reach endpoint"), pool);
        await middleware.InvokeAsync(context);
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Same(source, context.Request.Body);
        Assert.True(source.CanRead);
        source.AssertBufferDisposed();
        pool.AssertSettled();
        Assert.Equal("application/problem+json", context.Response.ContentType);
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.DoesNotContain(Canary, body);
        using var problem = JsonDocument.Parse(body);
        Assert.Equal(status, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(Correlation, problem.RootElement.GetProperty("correlationId").GetString());
        var measurement = Assert.Single(observer.Measurements);
        Assert.Equal(1, measurement.Value);
        var tag = Assert.Single(measurement.Tags);
        Assert.Equal("reason", tag.Key);
        Assert.Equal(status == 408 ? "request-body-rate-timeout" : "streamed-too-large", tag.Value);
    }

    public static IEnumerable<object[]> StartedResponseCases()
    {
        foreach (var status in new[] { 400, 408, 413 })
            foreach (var length in new[] { 0, 31, 70_000 })
                yield return [status, length];
    }

    [Theory]
    [MemberData(nameof(StartedResponseCases))]
    public async Task StartedResponse_BadRequestIsRethrownWithoutRewritingResponse(int status, int length)
    {
        using var observer = new BodyRejectionObserver();
        var failure = new BadHttpRequestException(Canary, status);
        using var source = new FailingBody(length, failure);
        var context = Context(source);
        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        var pool = new TrackingPool();
        source.ObserveFailure = () => ObserveBufferedBody(context, length > 65_536);
        var middleware = Middleware(_ => throw new InvalidOperationException("must not reach endpoint"), pool);
        Assert.True(context.Response.HasStarted);

        Assert.Same(failure, await Record.ExceptionAsync(() => middleware.InvokeAsync(context)));
        Assert.Equal(202, context.Response.StatusCode);
        Assert.Equal("preserved", context.Response.Headers["X-Sentinel"]);
        Assert.Equal(0, context.Response.Body.Length);
        Assert.Same(source, context.Request.Body);
        Assert.True(source.CanRead);
        source.AssertBufferDisposed();
        pool.AssertSettled();
        Assert.Empty(observer.Measurements);
    }

    public static IEnumerable<object[]> DownstreamFailureCases()
    {
        foreach (var status in new[] { 400, 408, 413 })
            foreach (var length in new[] { 0, 31, 70_000 })
                foreach (var started in new[] { false, true })
                    yield return [status, length, started];
    }

    [Theory]
    [MemberData(nameof(DownstreamFailureCases))]
    public async Task DownstreamBadRequest_IsNotClaimedAsTransportFailure(int status, int length, bool started)
    {
        using var observer = new BodyRejectionObserver();
        using var source = new MemoryStream(new byte[length]);
        var context = Context(source);
        if (started) context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        var pool = new TrackingPool();
        var failure = new BadHttpRequestException(Canary, status);
        var calls = 0;
        FileBufferingReadStream? buffered = null;
        string? tempFile = null;
        var responseBytes = Encoding.UTF8.GetBytes("endpoint-owned-response");
        var middleware = Middleware(ctx =>
        {
            calls++;
            buffered = ObserveBufferedBody(ctx, length > 65_536);
            tempFile = buffered.TempFileName;
            Assert.Equal(0, buffered.Position);
            Assert.Equal(length, buffered.Length);
            Assert.Equal(started, ctx.Response.HasStarted);
            ctx.Response.StatusCode = 202;
            ctx.Response.ContentType = "text/plain";
            ctx.Response.Headers["X-Sentinel"] = "preserved";
            ctx.Response.Body.Write(responseBytes);
            throw failure;
        }, pool);

        var observed = await Record.ExceptionAsync(() => middleware.InvokeAsync(context));
        Assert.Equal(1, calls);
        Assert.Same(source, context.Request.Body);
        Assert.True(source.CanRead);
        Assert.NotNull(buffered);
        Assert.False(buffered.CanRead);
        pool.AssertSettled();
        if (tempFile is not null) Assert.False(File.Exists(tempFile));
        output.WriteLine($"DOWNSTREAM580 status={status} length={length} started={started} " +
            $"sameException={ReferenceEquals(failure, observed)} responseStatus={context.Response.StatusCode} " +
            $"rejectionCount={observer.Measurements.Count}");
        Assert.Same(failure, observed);
        Assert.Equal(202, context.Response.StatusCode);
        Assert.Equal("text/plain", context.Response.ContentType);
        Assert.Equal("preserved", context.Response.Headers["X-Sentinel"]);
        Assert.Equal(responseBytes, ((MemoryStream)context.Response.Body).ToArray());
        Assert.Empty(observer.Measurements);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(70_000)]
    public async Task HealthyBody_IsRewoundAndDeliveredExactlyOnce(int length)
    {
        var payload = Enumerable.Range(0, length).Select(index => (byte)(index % 251)).ToArray();
        using var source = new MemoryStream(payload);
        var context = Context(source);
        var pool = new TrackingPool();
        var calls = 0;
        string? tempFile = null;
        var middleware = Middleware(async ctx =>
        {
            calls++;
            var buffered = ObserveBufferedBody(ctx, length > 65_536);
            tempFile = buffered.TempFileName;
            Assert.Equal(0, buffered.Position);
            using var copy = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(copy);
            Assert.Equal(payload, copy.ToArray());
            ctx.Response.StatusCode = 204;
        }, pool);

        await middleware.InvokeAsync(context);
        Assert.Equal(1, calls);
        Assert.Equal(204, context.Response.StatusCode);
        Assert.Same(source, context.Request.Body);
        Assert.True(source.CanRead);
        pool.AssertSettled();
        if (tempFile is not null) Assert.False(File.Exists(tempFile));
    }

    [Theory]
    [InlineData("chunk-size")]
    [InlineData("chunk-terminator")]
    [InlineData("trailer")]
    public async Task RealKestrel_MalformedFramingReturns400AndNeverPersistsMessage(string fault)
    {
        using var factory = new TestWebApplicationFactory();
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);
        var id = Guid.NewGuid();
        var path = $"/api/conversations/{id:D}/messages";
        var payload = "{\"role\":\"User\",\"content\":\"" + Canary + "\"}";
        var chunk = payload.Length.ToString("x", CultureInfo.InvariantCulture) + "\r\n" + payload;
        var malformed = fault switch
        {
            "chunk-size" => chunk + "\r\nZZ-" + Canary + "\r\n",
            "chunk-terminator" => chunk + "X\n0\r\n\r\n",
            "trailer" => chunk + "\r\n0\r\n" + Canary + "\r\n\r\n",
            _ => throw new InvalidOperationException("unknown fixture")
        };
        Assert.Equal(payload.Length, Encoding.ASCII.GetByteCount(payload));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, deadline.Token);
        await using var stream = connection.GetStream();
        var request = $"POST {path} HTTP/1.1\r\nHost: {endpoint.Host}\r\n" +
            $"X-Correlation-ID: {Correlation}\r\nContent-Type: application/json\r\n" +
            "Transfer-Encoding: chunked\r\nConnection: close\r\n\r\n" + malformed;
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), deadline.Token);
        using var responseBytes = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, deadline.Token)) != 0)
        {
            responseBytes.Write(buffer, 0, read);
            Assert.InRange(responseBytes.Length, 1, 65_536);
        }
        var response = Encoding.UTF8.GetString(responseBytes.ToArray());
        var separator = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(separator > 0, "Expected an actual complete HTTP response header block.");
        var headers = response[..separator];
        output.WriteLine($"MALFORMED526 socket fault={fault} status={headers.Split("\r\n")[0]}");
        using var get = await client.GetAsync(path, deadline.Token);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var entries = JsonDocument.Parse(await get.Content.ReadAsStringAsync(deadline.Token));
        Assert.Equal(0, entries.RootElement.GetArrayLength());
        using var healthy = await client.PostAsJsonAsync(path, new { role = "User", content = "healthy-after-rejection" }, deadline.Token);
        Assert.Equal(HttpStatusCode.Created, healthy.StatusCode);
        output.WriteLine("MALFORMED526 malformed message absent and healthy subsequent request passed");
        Assert.StartsWith("HTTP/1.1 400", headers, StringComparison.Ordinal);
        Assert.Contains("application/problem+json", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"X-Correlation-ID: {Correlation}", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cache-Control: no-store", headers, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Canary, response, StringComparison.Ordinal);
        AssertProblem(DecodeBody(headers, response[(separator + 4)..]));
    }

    private static string DecodeBody(string headers, string body)
    {
        if (!headers.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase)) return body;
        var decoded = new StringBuilder();
        while (true)
        {
            var lineEnd = body.IndexOf("\r\n", StringComparison.Ordinal);
            Assert.True(lineEnd > 0);
            var length = int.Parse(body[..lineEnd], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (length == 0) return decoded.ToString();
            body = body[(lineEnd + 2)..];
            Assert.InRange(length, 1, body.Length - 2);
            decoded.Append(body.AsSpan(0, length));
            Assert.Equal("\r\n", body.Substring(length, 2));
            body = body[(length + 2)..];
        }
    }

    private static void AssertProblem(string body)
    {
        using var json = JsonDocument.Parse(body);
        Assert.Equal(400, json.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Malformed request body", json.RootElement.GetProperty("title").GetString());
        Assert.Equal("The request body has invalid HTTP framing.", json.RootElement.GetProperty("detail").GetString());
        Assert.Equal(Correlation, json.RootElement.GetProperty("correlationId").GetString());
        Assert.DoesNotContain(Canary, body, StringComparison.Ordinal);
        Assert.DoesNotContain("BadHttpRequestException", body, StringComparison.Ordinal);
        Assert.False(json.RootElement.TryGetProperty("exception", out _));
    }

    private static FileBufferingReadStream ObserveBufferedBody(HttpContext context, bool spill)
    {
        var buffered = Assert.IsType<FileBufferingReadStream>(context.Request.Body);
        Assert.Equal(!spill, buffered.InMemory);
        if (spill) Assert.True(File.Exists(buffered.TempFileName));
        return buffered;
    }

    private static RequestBodyLimitMiddleware Middleware(RequestDelegate next, ArrayPool<byte> pool) =>
        new(next, new AgentHttpTransportOptions { MaxRequestBodyBytes = 131_072 }, pool);

    private static DefaultHttpContext Context(Stream source)
    {
        var context = new DefaultHttpContext { RequestServices = new EmptyServices(), TraceIdentifier = Correlation };
        context.Request.Method = "POST";
        context.Request.Headers.TransferEncoding = "chunked";
        context.Request.Body = source;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class BodyRejectionObserver : IDisposable
    {
        private static readonly AsyncLocal<Guid> Owner = new();
        private readonly Guid _previousOwner = Owner.Value;
        private readonly MeterListener _listener = new();
        public ConcurrentQueue<(long Value, KeyValuePair<string, object?>[] Tags)> Measurements { get; } = new();

        public BodyRejectionObserver()
        {
            var owner = Guid.NewGuid();
            Owner.Value = owner;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                    instrument.Name == AgentDiagnostics.HttpRequestBodyRejectionMetricName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                // Record only this request's execution context; never assert inside a
                // callback whose exception production intentionally isolates.
                if (Owner.Value == owner) Measurements.Enqueue((value, tags.ToArray()));
            });
            _listener.Start();
        }

        public void Dispose()
        {
            _listener.Dispose();
            Owner.Value = _previousOwner;
        }
    }

    private sealed class TrackingPool : ArrayPool<byte>
    {
        private readonly List<byte[]> _rentals = [];
        private readonly List<byte[]> _returns = [];
        public override byte[] Rent(int minimumLength)
        {
            var buffer = Enumerable.Repeat((byte)0xAC, minimumLength * 2).ToArray();
            _rentals.Add(buffer);
            return buffer;
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Contains(_rentals, item => ReferenceEquals(item, array));
            Assert.DoesNotContain(_returns, item => ReferenceEquals(item, array));
            Assert.All(array, value => Assert.Equal((byte)0, value));
            _returns.Add(array);
        }
        public void AssertSettled()
        {
            Assert.NotEmpty(_rentals);
            Assert.Equal(_rentals.Count, _returns.Count);
        }
    }

    private sealed class FailingBody(int prefixLength, Exception failure) : MemoryStream(new byte[prefixLength])
    {
        private FileBufferingReadStream? _buffered;
        private string? _tempFile;
        public Func<FileBufferingReadStream>? ObserveFailure { get; set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return base.ReadAsync(buffer, cancellationToken);
            _buffered = ObserveFailure?.Invoke();
            _tempFile = _buffered?.TempFileName;
            buffer.Span[..Math.Min(37, buffer.Length)].Fill(0x53);
            return ValueTask.FromException<int>(failure);
        }
        public void AssertBufferDisposed()
        {
            Assert.NotNull(_buffered);
            Assert.False(_buffered.CanRead);
            if (_tempFile is not null) Assert.False(File.Exists(_tempFile));
        }
    }

    private sealed class StartedResponseFeature : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = 202;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary { ["X-Sentinel"] = "preserved" };
        public Stream Body { get; set; } = new MemoryStream();
        public bool HasStarted => true;
        public void OnStarting(Func<object, Task> callback, object state) { }
        public void OnCompleted(Func<object, Task> callback, object state) { }
    }
}
