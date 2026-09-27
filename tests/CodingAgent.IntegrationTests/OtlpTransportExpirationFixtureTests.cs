using System.Net;
using System.Reflection;
using CodingAgent.Api.Configuration;
using Xunit.Sdk;

namespace CodingAgent.IntegrationTests;

public sealed class OtlpTransportExpirationFixtureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_PreservesOuterPipelineAndTransfersOwnership(bool synchronous)
    {
        using var original = CreateTransport(OperatingSystem.IsWindows());
        var nodeBuffers = original is AgentOtlpNodeHttpHandler node
            ? new[] { ReadField<byte[]>(node, "_caPem"), ReadField<byte[]>(node, "_clientCertificatePem"), ReadField<byte[]>(node, "_clientKeyPem") }
            : [];
        var lease = new ProbeLease(original);
        using var client = new HttpClient(lease);
        using var replacement = new ProbeTransport();

        var returned = OtlpTransportExpirationTests.ReplaceUnstartedTransport(client, replacement);

        Assert.Same(replacement, returned);
        var handlerField = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(handlerField);
        Assert.Same(lease, handlerField.GetValue(client));
        Assert.Same(replacement, lease.InnerHandler);
        Assert.Equal(0, lease.DisposeCalls);
        Assert.Equal(0, replacement.DisposeCalls);
        if (original is AgentOtlpNodeHttpHandler retired)
        {
            Assert.Equal(1, ReadField<int>(retired, "_disposed"));
            Assert.Null(FieldValue(retired, "_session"));
            Assert.All(nodeBuffers, buffer => Assert.All(buffer, value => Assert.Equal((byte)0, value)));
            foreach (var field in new[] { "_caPem", "_clientCertificatePem", "_clientKeyPem" })
                Assert.Null(FieldValue(retired, field));
        }

        // Only the in-memory replacement is dispatched; no Node process or socket is started.
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://unused.invalid/v1/traces");
        using var response = synchronous ? client.Send(request) : await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, lease.DispatchCalls);
        Assert.Equal(1, replacement.DispatchCalls);

        client.Dispose();
        Assert.Equal(1, lease.DisposeCalls);
        Assert.Equal(1, replacement.DisposeCalls);
    }

    [Fact]
    public void Replacement_RejectsWrongPlatformTransportBeforeMutation()
    {
        using var original = CreateTransport(!OperatingSystem.IsWindows());
        var lease = new ProbeLease(original);
        using var client = new HttpClient(lease);
        using var replacement = new ProbeTransport();

        Assert.ThrowsAny<XunitException>(() => OtlpTransportExpirationTests.ReplaceUnstartedTransport(client, replacement));

        Assert.Same(original, lease.InnerHandler);
        Assert.Equal(0, lease.DisposeCalls);
        Assert.Equal(0, replacement.DisposeCalls);
        Assert.Equal(0, replacement.DispatchCalls);
        if (original is AgentOtlpNodeHttpHandler node)
        {
            Assert.Equal(0, ReadField<int>(node, "_disposed"));
            Assert.Null(FieldValue(node, "_session"));
        }
    }

    [Fact]
    public void Replacement_RejectsUnknownTransportBeforeMutation()
    {
        using var original = new ProbeTransport();
        var lease = new ProbeLease(original);
        using var client = new HttpClient(lease);
        using var replacement = new ProbeTransport();

        Assert.ThrowsAny<XunitException>(() => OtlpTransportExpirationTests.ReplaceUnstartedTransport(client, replacement));

        Assert.Same(original, lease.InnerHandler);
        Assert.Equal(0, original.DisposeCalls);
        Assert.Equal(0, replacement.DisposeCalls);
        Assert.Equal(0, lease.DispatchCalls);
    }

    [Fact]
    public void Replacement_RejectsMissingOuterPipelineBeforeMutation()
    {
        using var original = new ProbeTransport();
        using var client = new HttpClient(original);
        using var replacement = new ProbeTransport();

        Assert.ThrowsAny<XunitException>(() => OtlpTransportExpirationTests.ReplaceUnstartedTransport(client, replacement));

        Assert.Equal(0, original.DisposeCalls);
        Assert.Equal(0, replacement.DisposeCalls);
        Assert.Equal(0, original.DispatchCalls);
    }

    private static HttpMessageHandler CreateTransport(bool node) => node
        ? new AgentOtlpNodeHttpHandler(
            Path.Combine(Path.GetTempPath(), "not-started-node.exe"),
            Path.Combine(Path.GetTempPath(), "not-started-worker.cjs"),
            Path.GetTempPath(),
            "synthetic-not-a-certificate"u8.ToArray(),
            "synthetic-not-a-client-certificate"u8.ToArray(),
            "synthetic-not-a-private-key"u8.ToArray(),
            TimeSpan.FromSeconds(2))
        : new SocketsHttpHandler();

    private static object? FieldValue(AgentOtlpNodeHttpHandler handler, string name)
    {
        var field = typeof(AgentOtlpNodeHttpHandler).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field.GetValue(handler);
    }

    private static T ReadField<T>(AgentOtlpNodeHttpHandler handler, string name) =>
        Assert.IsType<T>(FieldValue(handler, name));

    private sealed class ProbeLease(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int DispatchCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            DispatchCalls++;
            return base.Send(request, cancellationToken);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            DispatchCalls++;
            return base.SendAsync(request, cancellationToken);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCalls++;
            base.Dispose(disposing);
        }
    }

    private sealed class ProbeTransport : HttpMessageHandler
    {
        public int DispatchCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            DispatchCalls++;
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCalls++;
            base.Dispose(disposing);
        }
    }
}
