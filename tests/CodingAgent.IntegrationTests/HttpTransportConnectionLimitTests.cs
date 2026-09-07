using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace CodingAgent.IntegrationTests;

public sealed class HttpTransportConnectionLimitTests
{
    [Fact]
    public async Task RealKestrel_RejectsRequestLineBeyondConfiguredLimit()
    {
        using var factory = CreateFactory("AgentHttpTransport:MaxRequestLineSize", "64");
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        var response = await SendRawRequestAsync(
            endpoint,
            $"GET /{new string('a', 80)} HTTP/1.1\r\n" +
            $"Host: {endpoint.Host}\r\nConnection: close\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 414", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealKestrel_RejectsHeaderCountBeyondConfiguredLimit()
    {
        using var factory = CreateFactory("AgentHttpTransport:MaxRequestHeaderCount", "2");
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        var response = await SendRawRequestAsync(
            endpoint,
            "GET /health/live HTTP/1.1\r\n" +
            $"Host: {endpoint.Host}\r\n" +
            "X-Test-A: a\r\nX-Test-B: b\r\nConnection: close\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 431", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealKestrel_RejectsHeadersBeyondConfiguredTotalSize()
    {
        using var factory = CreateFactory("AgentHttpTransport:MaxRequestHeadersTotalSize", "128");
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        var response = await SendRawRequestAsync(
            endpoint,
            "GET /health/live HTTP/1.1\r\n" +
            $"Host: {endpoint.Host}\r\n" +
            $"X-Fill: {new string('a', 160)}\r\nConnection: close\r\n\r\n");

        Assert.StartsWith("HTTP/1.1 431", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealKestrel_StopsPartialRequestHeadersAtConfiguredDeadline()
    {
        using var factory = CreateFactory(
            "AgentHttpTransport:RequestHeadersTimeoutSeconds",
            "1");
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var stream = connection.GetStream();
        var partialHeaders = Encoding.ASCII.GetBytes(
            $"GET /health/live HTTP/1.1\r\nHost: {endpoint.Host}");
        await stream.WriteAsync(partialHeaders);

        var stopwatch = Stopwatch.StartNew();
        var response = await ReadUntilPeerTerminatesAsync(stream, TimeSpan.FromSeconds(5));
        stopwatch.Stop();

        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));
        if (response.Length > 0)
            Assert.StartsWith("HTTP/1.1 408", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealKestrel_RejectsConnectionsBeyondConfiguredConcurrentLimit()
    {
        var exporter = new CapturingMetricExporter();
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AgentHttpTransport:MaxConcurrentConnections", "1");
            builder.ConfigureServices(services =>
            {
                services.AddOpenTelemetry().WithMetrics(metrics =>
                    metrics.AddReader(new PeriodicExportingMetricReader(
                        exporter,
                        exportIntervalMilliseconds: 300_000,
                        exportTimeoutMilliseconds: 5_000)));
            });
        });
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        using var admitted = new TcpClient();
        await admitted.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var admittedStream = admitted.GetStream();
        await admittedStream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /health/live HTTP/1.1\r\nHost: {endpoint.Host}"));
        await Task.Delay(250);

        using var rejected = new TcpClient();
        await rejected.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var rejectedStream = rejected.GetStream();
        await rejectedStream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /health/live HTTP/1.1\r\nHost: {endpoint.Host}\r\nConnection: close\r\n\r\n"));

        var response = await ReadUntilPeerTerminatesAsync(rejectedStream, TimeSpan.FromSeconds(3));
        Assert.Empty(response);

        admitted.Dispose();
        await Task.Delay(250);
        using var recovered = await client.GetAsync("/health/live", CancellationToken.None);
        Assert.Equal(System.Net.HttpStatusCode.OK, recovered.StatusCode);

        var meterProvider = factory.Services.GetRequiredService<MeterProvider>();
        Assert.True(meterProvider.ForceFlush(timeoutMilliseconds: 5_000));
        Assert.Contains("kestrel.rejected_connections", exporter.MetricNames);
    }


    [Fact]
    public async Task RealKestrelHttp2_AdvertisesBoundedFlowControlWindows()
    {
        using var factory = new TestWebApplicationFactory();
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback,
            0,
            listenOptions => listenOptions.Protocols = HttpProtocols.Http2));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var stream = connection.GetStream();
        await stream.WriteAsync(
            "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray(),
            CancellationToken.None);
        await stream.WriteAsync(
            new byte[] { 0, 0, 0, 4, 0, 0, 0, 0, 0 },
            CancellationToken.None);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int? headerTableSize = null;
        int? initialStreamWindow = null;
        int? maxConcurrentStreams = null;
        int? connectionWindowIncrement = null;

        for (var frameCount = 0; frameCount < 16 &&
             (headerTableSize is null || initialStreamWindow is null ||
              connectionWindowIncrement is null); frameCount++)
        {
            var frame = await ReadHttp2FrameAsync(stream, deadline.Token);
            if (frame.Type == 4 && (frame.Flags & 1) == 0 && frame.StreamId == 0)
            {
                Assert.Equal(0, frame.Payload.Length % 6);
                for (var offset = 0; offset < frame.Payload.Length; offset += 6)
                {
                    var identifier = BinaryPrimitives.ReadUInt16BigEndian(
                        frame.Payload.AsSpan(offset, 2));
                    var value = BinaryPrimitives.ReadUInt32BigEndian(
                        frame.Payload.AsSpan(offset + 2, 4));
                    if (identifier == 1)
                        headerTableSize = checked((int)value);
                    else if (identifier == 3)
                        maxConcurrentStreams = checked((int)value);
                    else if (identifier == 4)
                        initialStreamWindow = checked((int)value);
                }
            }
            else if (frame.Type == 8 && frame.StreamId == 0)
            {
                Assert.Equal(4, frame.Payload.Length);
                connectionWindowIncrement = checked((int)(
                    BinaryPrimitives.ReadUInt32BigEndian(frame.Payload) & 0x7fff_ffffu));
            }
        }

        Assert.Equal(AgentHttpTransportOptions.ProductionHttp2HeaderTableSize, headerTableSize);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionHttp2MaxStreamsPerConnection,
            maxConcurrentStreams);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionHttp2InitialStreamWindowSize,
            initialStreamWindow);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionHttp2InitialConnectionWindowSize - 65_535,
            connectionWindowIncrement);
    }


    [Fact]
    public async Task RealKestrelHttp2_RejectsFrameAboveProductionMaximum()
    {
        using var factory = new TestWebApplicationFactory();
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback,
            0,
            listenOptions => listenOptions.Protocols = HttpProtocols.Http2));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var stream = connection.GetStream();
        await stream.WriteAsync(
            "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray(),
            CancellationToken.None);
        await stream.WriteAsync(
            new byte[] { 0, 0, 0, 4, 0, 0, 0, 0, 0 },
            CancellationToken.None);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acknowledgedServerSettings = false;
        for (var frameCount = 0; frameCount < 16; frameCount++)
        {
            var frame = await ReadHttp2FrameAsync(stream, deadline.Token);
            if (frame.Type != 4 || (frame.Flags & 1) != 0 || frame.StreamId != 0)
                continue;

            await stream.WriteAsync(
                new byte[] { 0, 0, 0, 4, 1, 0, 0, 0, 0 },
                deadline.Token);
            acknowledgedServerSettings = true;
            break;
        }

        Assert.True(acknowledgedServerSettings);
        var oversizedLength = AgentHttpTransportOptions.ProductionHttp2MaxFrameSize + 1;
        var oversizedHeader = new byte[9];
        oversizedHeader[0] = (byte)((oversizedLength >> 16) & 0xff);
        oversizedHeader[1] = (byte)((oversizedLength >> 8) & 0xff);
        oversizedHeader[2] = (byte)(oversizedLength & 0xff);
        oversizedHeader[3] = 0;
        BinaryPrimitives.WriteInt32BigEndian(oversizedHeader.AsSpan(5, 4), 1);
        await stream.WriteAsync(oversizedHeader, deadline.Token);

        Http2Frame? goAway = null;
        for (var frameCount = 0; frameCount < 16 && goAway is null; frameCount++)
        {
            var frame = await ReadHttp2FrameAsync(stream, deadline.Token);
            if (frame.Type == 7 && frame.StreamId == 0)
                goAway = frame;
        }

        Assert.NotNull(goAway);
        Assert.True(goAway.Payload.Length >= 8);
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32BigEndian(goAway.Payload.AsSpan(4, 4)));
    }

    [Fact]
    public async Task RealKestrelHttp2_ClosesPeerThatDoesNotAcknowledgeKeepAlivePing()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AgentHttpTransport:Http2KeepAlivePingDelaySeconds", "1");
            builder.UseSetting("AgentHttpTransport:Http2KeepAlivePingTimeoutSeconds", "1");
        });
        factory.UseKestrel(options => options.Listen(
            IPAddress.Loopback,
            0,
            listenOptions => listenOptions.Protocols = HttpProtocols.Http2));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var stream = connection.GetStream();
        await stream.WriteAsync(
            "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray(),
            CancellationToken.None);
        await stream.WriteAsync(
            new byte[] { 0, 0, 0, 4, 0, 0, 0, 0, 0 },
            CancellationToken.None);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var acknowledgedServerSettings = false;
        Http2Frame? ping = null;
        var stopwatch = Stopwatch.StartNew();
        for (var frameCount = 0; frameCount < 24 && ping is null; frameCount++)
        {
            var frame = await ReadHttp2FrameAsync(stream, deadline.Token);
            if (frame.Type == 4 && (frame.Flags & 1) == 0 && frame.StreamId == 0)
            {
                Assert.False(acknowledgedServerSettings, "Kestrel sent duplicate non-ACK SETTINGS.");
                acknowledgedServerSettings = true;
                await stream.WriteAsync(
                    new byte[] { 0, 0, 0, 4, 1, 0, 0, 0, 0 },
                    deadline.Token);
            }
            else if (frame.Type == 6 && (frame.Flags & 1) == 0)
            {
                ping = frame;
            }
        }

        Assert.True(acknowledgedServerSettings);
        Assert.NotNull(ping);
        Assert.Equal(0, ping.StreamId);
        Assert.Equal(8, ping.Payload.Length);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(8));

        await AssertPeerClosesAsync(stream, TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task RealKestrel_StopsRequestBodyBelowConfiguredMinimumDataRate()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting(
                "AgentHttpTransport:MinRequestBodyDataRateBytesPerSecond",
                "1048576");
            builder.UseSetting(
                "AgentHttpTransport:MinRequestBodyDataRateGracePeriodSeconds",
                "2");
        });
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var stream = connection.GetStream();
        var partialBodyRequest = Encoding.ASCII.GetBytes(
            $"POST /api/conversations/{Guid.NewGuid():D}/messages HTTP/1.1\r\n" +
            $"Host: {endpoint.Host}\r\n" +
            "Content-Type: application/json\r\n" +
            "Content-Length: 100\r\n" +
            "Connection: close\r\n\r\n{");
        await stream.WriteAsync(partialBodyRequest);

        var stopwatch = Stopwatch.StartNew();
        var response = await ReadUntilPeerTerminatesAsync(stream, TimeSpan.FromSeconds(7));
        stopwatch.Stop();

        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(7));
        Assert.StartsWith("HTTP/1.1 408", response, StringComparison.Ordinal);
        Assert.Contains("application/problem+json", response, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"title\":\"Request body timeout\"", response, StringComparison.Ordinal);
        Assert.DoesNotContain("BadHttpRequestException", response, StringComparison.Ordinal);
    }


    private static async Task<Http2Frame> ReadHttp2FrameAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[9];
        await ReadExactlyAsync(stream, header, cancellationToken);
        var payloadLength = (header[0] << 16) | (header[1] << 8) | header[2];
        Assert.InRange(payloadLength, 0, 16 * 1024);
        var payload = new byte[payloadLength];
        await ReadExactlyAsync(stream, payload, cancellationToken);
        var streamId = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5, 4)) & 0x7fff_ffff;
        return new Http2Frame(header[3], header[4], streamId, payload);
    }

    private static async Task ReadExactlyAsync(
        NetworkStream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            Assert.True(read > 0, "HTTP/2 peer closed before the complete frame arrived.");
            offset += read;
        }
    }

    private static async Task AssertPeerClosesAsync(NetworkStream stream, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        var buffer = new byte[4096];
        while (true)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, deadline.Token);
            }
            catch (IOException)
            {
                return;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Assert.Fail("HTTP/2 peer did not close after the keep-alive PING timeout.");
                return;
            }

            if (read == 0)
                return;
        }
    }

    private sealed record Http2Frame(byte Type, byte Flags, int StreamId, byte[] Payload);

    private static WebApplicationFactory<Program> CreateFactory(string setting, string value) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting(setting, value));

    private static async Task<string> SendRawRequestAsync(Uri endpoint, string request)
    {
        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var stream = connection.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        return await ReadUntilPeerTerminatesAsync(stream, TimeSpan.FromSeconds(5));
    }

    private sealed class CapturingMetricExporter : BaseExporter<Metric>
    {
        private readonly ConcurrentDictionary<string, byte> _metricNames = new(StringComparer.Ordinal);

        public ICollection<string> MetricNames => _metricNames.Keys;

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
                _metricNames.TryAdd(metric.Name, 0);

            return ExportResult.Success;
        }
    }

    private static async Task<string> ReadUntilPeerTerminatesAsync(
        NetworkStream stream,
        TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var output = new MemoryStream();
        var buffer = new byte[4096];

        while (output.Length <= 64 * 1024)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, deadline.Token);
            }
            catch (IOException)
            {
                break;
            }

            if (read == 0)
                break;

            await output.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
        }

        Assert.True(output.Length <= 64 * 1024, "Kestrel timeout response exceeded the test bound.");
        return Encoding.ASCII.GetString(output.ToArray());
    }
}
