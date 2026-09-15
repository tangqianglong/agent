using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.HttpSys;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class HttpRequestBodyLimitTests
{
    private const int TestLimit = 256;

    [Fact]
    public void HostOptions_ApplyRequestBodyAndKestrelResourceLimits()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        var limits = factory.Services.GetRequiredService<IOptions<KestrelServerOptions>>()
            .Value.Limits;

        Assert.Equal(TestLimit, limits.MaxRequestBodySize);
        Assert.Equal(AgentHttpTransportOptions.ProductionMaxRequestBufferBytes, limits.MaxRequestBufferSize);
        Assert.Equal(AgentHttpTransportOptions.ProductionMaxResponseBufferBytes, limits.MaxResponseBufferSize);
        Assert.Equal(AgentHttpTransportOptions.ProductionMaxRequestLineSize, limits.MaxRequestLineSize);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionMaxRequestHeadersTotalSize,
            limits.MaxRequestHeadersTotalSize);
        Assert.Equal(AgentHttpTransportOptions.ProductionMaxRequestHeaderCount, limits.MaxRequestHeaderCount);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionHttp2MaxRequestHeaderFieldSize,
            limits.Http2.MaxRequestHeaderFieldSize);
        Assert.Equal(
            TimeSpan.FromSeconds(AgentHttpTransportOptions.ProductionRequestHeadersTimeoutSeconds),
            limits.RequestHeadersTimeout);
        Assert.Equal(
            TimeSpan.FromSeconds(AgentHttpTransportOptions.ProductionKeepAliveTimeoutSeconds),
            limits.KeepAliveTimeout);
        Assert.NotNull(limits.MinRequestBodyDataRate);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionMinRequestBodyDataRateBytesPerSecond,
            limits.MinRequestBodyDataRate.BytesPerSecond);
        Assert.Equal(
            TimeSpan.FromSeconds(
                AgentHttpTransportOptions.ProductionMinRequestBodyDataRateGracePeriodSeconds),
            limits.MinRequestBodyDataRate.GracePeriod);
        Assert.NotNull(limits.MinResponseDataRate);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionMinResponseDataRateBytesPerSecond,
            limits.MinResponseDataRate.BytesPerSecond);
        Assert.Equal(
            TimeSpan.FromSeconds(
                AgentHttpTransportOptions.ProductionMinResponseDataRateGracePeriodSeconds),
            limits.MinResponseDataRate.GracePeriod);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionMaxConcurrentConnections,
            limits.MaxConcurrentConnections);
        var transport = factory.Services.GetRequiredService<AgentHttpTransportOptions>();
        Assert.Equal(
            AgentHttpTransportOptions.ProductionManagementMaxConcurrentConnections,
            transport.ManagementMaxConcurrentConnections);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionOperatorMaxConcurrentConnections,
            transport.OperatorMaxConcurrentConnections);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionMaxConcurrentUpgradedConnections,
            limits.MaxConcurrentUpgradedConnections);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionHttp2MaxStreamsPerConnection,
            limits.Http2.MaxStreamsPerConnection);
        Assert.Equal(AgentHttpTransportOptions.ProductionHttp2HeaderTableSize, limits.Http2.HeaderTableSize);
        Assert.Equal(AgentHttpTransportOptions.ProductionHttp2MaxFrameSize, limits.Http2.MaxFrameSize);
        Assert.Equal(
            TimeSpan.FromSeconds(AgentHttpTransportOptions.ProductionHttp2KeepAlivePingDelaySeconds),
            limits.Http2.KeepAlivePingDelay);
        Assert.Equal(
            TimeSpan.FromSeconds(AgentHttpTransportOptions.ProductionHttp2KeepAlivePingTimeoutSeconds),
            limits.Http2.KeepAlivePingTimeout);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionHttp2InitialConnectionWindowSize,
            limits.Http2.InitialConnectionWindowSize);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionHttp2InitialStreamWindowSize,
            limits.Http2.InitialStreamWindowSize);
        var socket = factory.Services.GetRequiredService<IOptions<SocketTransportOptions>>().Value;
        Assert.Equal(AgentHttpTransportOptions.ProductionSocketBacklog, socket.Backlog);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionSocketMaxReadBufferBytes,
            socket.MaxReadBufferSize);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionSocketMaxWriteBufferBytes,
            socket.MaxWriteBufferSize);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionSocketWaitForDataBeforeAllocatingBuffer,
            socket.WaitForDataBeforeAllocatingBuffer);
        Assert.Equal(AgentHttpTransportOptions.ProductionSocketNoDelay, socket.NoDelay);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionSocketUnsafePreferInlineScheduling,
            socket.UnsafePreferInlineScheduling);
        Assert.Equal(
            TestLimit,
            factory.Services.GetRequiredService<IOptions<IISServerOptions>>()
                .Value.MaxRequestBodySize);
        Assert.Equal(
            TestLimit,
            factory.Services.GetRequiredService<IOptions<HttpSysOptions>>()
                .Value.MaxRequestBodySize);
        Assert.Equal(
            TestLimit,
            factory.Services.GetRequiredService<IOptions<FormOptions>>()
                .Value.MultipartBodyLengthLimit);
    }

    [Fact]
    public void HostOptions_ApplyConfiguredPipeBuffersWithoutRequiringWholeBodyBuffering()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AgentHttpTransport:MaxRequestBufferBytes", "32768");
            builder.UseSetting("AgentHttpTransport:MaxResponseBufferBytes", "4096");
        });
        using var client = factory.CreateClient();
        var limits = factory.Services.GetRequiredService<IOptions<KestrelServerOptions>>()
            .Value.Limits;

        Assert.Equal(32768, limits.MaxRequestBufferSize);
        Assert.Equal(4096, limits.MaxResponseBufferSize);
        Assert.True(limits.MaxRequestBufferSize < limits.MaxRequestBodySize);
    }

    [Fact]
    public void HostOptions_ApplyConfiguredSocketTransportEnvelope()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AgentHttpTransport:SocketBacklog", "96");
            builder.UseSetting("AgentHttpTransport:SocketMaxReadBufferBytes", "65536");
            builder.UseSetting("AgentHttpTransport:SocketMaxWriteBufferBytes", "32768");
            builder.UseSetting("AgentHttpTransport:SocketWaitForDataBeforeAllocatingBuffer", "false");
            builder.UseSetting("AgentHttpTransport:SocketNoDelay", "false");
            builder.UseSetting("AgentHttpTransport:SocketUnsafePreferInlineScheduling", "true");
        });
        using var client = factory.CreateClient();
        var socket = factory.Services.GetRequiredService<IOptions<SocketTransportOptions>>().Value;

        Assert.Equal(96, socket.Backlog);
        Assert.Equal(65536, socket.MaxReadBufferSize);
        Assert.Equal(32768, socket.MaxWriteBufferSize);
        Assert.False(socket.WaitForDataBeforeAllocatingBuffer);
        Assert.False(socket.NoDelay);
        Assert.True(socket.UnsafePreferInlineScheduling);
    }

    [Fact]
    public void HostOptions_ApplyConfiguredMinimumResponseDataRate()
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AgentHttpTransport:MinResponseDataRateBytesPerSecond", "2048");
            builder.UseSetting("AgentHttpTransport:MinResponseDataRateGracePeriodSeconds", "15");
        });
        using var client = factory.CreateClient();
        var minimum = factory.Services.GetRequiredService<IOptions<KestrelServerOptions>>()
            .Value.Limits.MinResponseDataRate;

        Assert.NotNull(minimum);
        Assert.Equal(2048, minimum.BytesPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(15), minimum.GracePeriod);
    }

    [Theory]
    [InlineData("8191", "8192", "4096")]
    [InlineData("8192", "4096", "16384")]
    public void Host_RejectsRequestBufferBelowRequestParserEnvelope(
        string requestBuffer,
        string requestLine,
        string requestHeaders)
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("AgentHttpTransport:MaxRequestBufferBytes", requestBuffer);
            builder.UseSetting("AgentHttpTransport:MaxRequestLineSize", requestLine);
            builder.UseSetting("AgentHttpTransport:MaxRequestHeadersTotalSize", requestHeaders);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            AgentHttpTransportOptions.RangeValidationMessage,
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1048577")]
    public void Host_RejectsInvalidRequestBodyLimitBeforeServingTraffic(string configuredLimit)
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("AgentHttpTransport:MaxRequestBodyBytes", configuredLimit));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            AgentHttpTransportOptions.RangeValidationMessage,
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AgentHttpTransport:MaxRequestBufferBytes", "0")]
    [InlineData("AgentHttpTransport:MaxRequestBufferBytes", "1048577")]
    [InlineData("AgentHttpTransport:MaxResponseBufferBytes", "-1")]
    [InlineData("AgentHttpTransport:MaxResponseBufferBytes", "1048577")]
    [InlineData("AgentHttpTransport:MaxRequestLineSize", "0")]
    [InlineData("AgentHttpTransport:MaxRequestHeadersTotalSize", "0")]
    [InlineData("AgentHttpTransport:MaxRequestHeaderCount", "0")]
    [InlineData("AgentHttpTransport:Http2MaxRequestHeaderFieldSize", "0")]
    [InlineData("AgentHttpTransport:RequestHeadersTimeoutSeconds", "0")]
    [InlineData("AgentHttpTransport:KeepAliveTimeoutSeconds", "301")]
    [InlineData("AgentHttpTransport:MinRequestBodyDataRateBytesPerSecond", "0")]
    [InlineData("AgentHttpTransport:MinRequestBodyDataRateGracePeriodSeconds", "1")]
    [InlineData("AgentHttpTransport:MinRequestBodyDataRateGracePeriodSeconds", "61")]
    [InlineData("AgentHttpTransport:MinResponseDataRateBytesPerSecond", "0")]
    [InlineData("AgentHttpTransport:MinResponseDataRateBytesPerSecond", "NaN")]
    [InlineData("AgentHttpTransport:MinResponseDataRateGracePeriodSeconds", "1")]
    [InlineData("AgentHttpTransport:MinResponseDataRateGracePeriodSeconds", "61")]
    [InlineData("AgentHttpTransport:MaxConcurrentConnections", "0")]
    [InlineData("AgentHttpTransport:ManagementMaxConcurrentConnections", "0")]
    [InlineData("AgentHttpTransport:OperatorMaxConcurrentConnections", "10001")]
    [InlineData("AgentHttpTransport:MaxConcurrentUpgradedConnections", "257")]
    [InlineData("AgentHttpTransport:Http2MaxStreamsPerConnection", "0")]
    [InlineData("AgentHttpTransport:Http2HeaderTableSize", "-1")]
    [InlineData("AgentHttpTransport:Http2HeaderTableSize", "65537")]
    [InlineData("AgentHttpTransport:Http2MaxFrameSize", "16383")]
    [InlineData("AgentHttpTransport:Http2MaxFrameSize", "16777216")]
    [InlineData("AgentHttpTransport:Http2KeepAlivePingDelaySeconds", "0")]
    [InlineData("AgentHttpTransport:Http2KeepAlivePingDelaySeconds", "301")]
    [InlineData("AgentHttpTransport:Http2KeepAlivePingTimeoutSeconds", "0")]
    [InlineData("AgentHttpTransport:Http2KeepAlivePingTimeoutSeconds", "61")]
    [InlineData("AgentHttpTransport:Http2InitialConnectionWindowSize", "65534")]
    [InlineData("AgentHttpTransport:Http2InitialStreamWindowSize", "65534")]
    [InlineData("AgentHttpTransport:Http2InitialConnectionWindowSize", "16777217")]
    [InlineData("AgentHttpTransport:Http2InitialStreamWindowSize", "262145")]
    [InlineData("AgentHttpTransport:SocketBacklog", "0")]
    [InlineData("AgentHttpTransport:SocketBacklog", "4097")]
    [InlineData("AgentHttpTransport:SocketMaxReadBufferBytes", "4095")]
    [InlineData("AgentHttpTransport:SocketMaxReadBufferBytes", "8192")]
    [InlineData("AgentHttpTransport:SocketMaxReadBufferBytes", "1048577")]
    [InlineData("AgentHttpTransport:SocketMaxWriteBufferBytes", "4095")]
    [InlineData("AgentHttpTransport:SocketMaxWriteBufferBytes", "1048577")]
    public void Host_RejectsInvalidKestrelResourceLimitBeforeServingTraffic(
        string setting,
        string value)
    {
        using var factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting(setting, value));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            AgentHttpTransportOptions.RangeValidationMessage,
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeclaredOversizedJson_ReturnsCanonicalProblemDetailsWithoutModelBinding()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        var correlationId = Guid.NewGuid().ToString("D").ToUpperInvariant();
        using var request = CreatePost(new ByteArrayContent(new byte[TestLimit + 1]), correlationId);
        request.Content!.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");

        using var response = await client.SendAsync(request);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(correlationId.Replace("-", string.Empty).ToLowerInvariant(),
            response.Headers.GetValues("X-Correlation-ID").Single());
        Assert.Equal(413, payload.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Request body too large", payload.RootElement.GetProperty("title").GetString());
        Assert.Equal(TestLimit, payload.RootElement.GetProperty("maxRequestBodyBytes").GetInt64());
        Assert.Equal(
            correlationId.Replace("-", string.Empty).ToLowerInvariant(),
            payload.RootElement.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task UnknownLengthOversizedJson_ReturnsPayloadTooLarge()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        using var content = new UnknownLengthContent(new byte[TestLimit + 1]);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        using var request = CreatePost(content);
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(413, payload.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(
            response.Headers.GetValues("X-Correlation-ID").Single(),
            payload.RootElement.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task RealKestrel_ChunkedOversizedBodyReturnsCanonicalProblemDetails()
    {
        using var factory = CreateFactory(TestLimit);
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        using var content = new UnknownLengthContent(new byte[TestLimit + 1]);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        using var request = CreatePost(content);
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(413, payload.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(
            response.Headers.GetValues("X-Correlation-ID").Single(),
            payload.RootElement.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task BodyExactlyAtLimit_IsRewoundForModelBinding()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        var json = "{\"role\":\"User\",\"content\":\"accepted\"}";
        var body = Encoding.UTF8.GetBytes(json + new string(' ', TestLimit - Encoding.UTF8.GetByteCount(json)));
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        using var request = CreatePost(content);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task UnknownLengthBodyUnderLimit_IsRewoundForModelBinding()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        using var content = new UnknownLengthContent(
            Encoding.UTF8.GetBytes("{\"role\":\"User\",\"content\":\"accepted\"}"));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        using var request = CreatePost(content);
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task CompressedRequestBody_IsRejectedWithoutDecompressionOrHeaderReflection()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        var body = Compress("{\"role\":\"User\",\"content\":\"secret-marker\"}");
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        content.Headers.ContentEncoding.Add("gzip-secret-marker");
        using var request = CreatePost(content);

        using var response = await client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();
        using var payload = JsonDocument.Parse(responseBody);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("Unsupported request content encoding", payload.RootElement.GetProperty("title").GetString());
        Assert.DoesNotContain("gzip-secret-marker", responseBody, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-marker", responseBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyCompressedRequestBody_IsRejectedFailClosed()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        using var content = new ByteArrayContent([]);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        content.Headers.ContentEncoding.Add("gzip");
        using var request = CreatePost(content);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task IdentityContentEncoding_IsAcceptedCaseInsensitively()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        using var content = new StringContent(
            "{\"role\":\"User\",\"content\":\"accepted\"}",
            Encoding.UTF8,
            "application/json");
        content.Headers.ContentEncoding.Add("IDENTITY");
        using var request = CreatePost(content);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task MultipleContentEncodings_AreRejectedFailClosed()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        content.Headers.TryAddWithoutValidation("Content-Encoding", ["identity", "identity"]);
        using var request = CreatePost(content);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task OversizedMultipartBody_IsRejectedByGlobalTransportLimit()
    {
        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        using var content = new ByteArrayContent(new byte[TestLimit + 1]);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=agent-boundary");
        using var request = CreatePost(content);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task RejectionMetric_UsesOnlyBoundedReasonValues()
    {
        var observed = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.HttpRequestBodyRejectionMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "reason" && tag.Value is string reason)
                    observed.Add(reason);
            }
        });
        listener.Start();

        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        using (var oversized = CreatePost(new ByteArrayContent(new byte[TestLimit + 1])))
            _ = await client.SendAsync(oversized);
        using (var compressedContent = new StringContent("{}", Encoding.UTF8, "application/json"))
        {
            compressedContent.Headers.ContentEncoding.Add("gzip");
            using var compressed = CreatePost(compressedContent);
            _ = await client.SendAsync(compressed);
        }
        using (var streamedContent = new UnknownLengthContent(new byte[TestLimit + 1]))
        {
            streamedContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
            using var streamed = CreatePost(streamedContent);
            streamed.Headers.TransferEncodingChunked = true;
            _ = await client.SendAsync(streamed);
        }

        Assert.True(AgentDiagnostics.TryRecordHttpRequestBodyRejection("request-body-rate-timeout"));
        Assert.True(AgentDiagnostics.TryRecordHttpRequestBodyRejection("buffer-capacity"));
        Assert.Contains("declared-too-large", observed);
        Assert.Contains("streamed-too-large", observed);
        Assert.Contains("unsupported-content-encoding", observed);
        Assert.Contains("request-body-rate-timeout", observed);
        Assert.Contains("buffer-capacity", observed);
        Assert.All(observed, reason => Assert.Contains(
            reason,
            new[]
            {
                "declared-too-large",
                "streamed-too-large",
                "unsupported-content-encoding",
                "request-body-rate-timeout",
                "buffer-capacity"
            }));
        Assert.False(AgentDiagnostics.TryRecordHttpRequestBodyRejection("attacker-controlled-value"));
    }

    [Fact]
    public async Task HostileMetricListener_DoesNotChangePayloadTooLargeResponse()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.HttpRequestBodyRejectionMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("hostile metric observer"));
        listener.Start();

        using var factory = CreateFactory(TestLimit);
        using var client = factory.CreateClient();
        using var request = CreatePost(new ByteArrayContent(new byte[TestLimit + 1]));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory(int limit) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("AgentHttpTransport:MaxRequestBodyBytes", limit.ToString()));

    private static HttpRequestMessage CreatePost(HttpContent content, string? correlationId = null)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/conversations/{Guid.NewGuid():D}/messages")
        {
            Content = content
        };
        if (correlationId is not null)
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId);
        return request;
    }

    private static byte[] Compress(string value)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(value));
        return output.ToArray();
    }

    private static string Flatten(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
            messages.Add(current.Message);
        return string.Join(" | ", messages);
    }

    private sealed class UnknownLengthContent(byte[] payload) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(payload).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}


