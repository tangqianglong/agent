using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class OtlpTransportExpirationTests
{
    private const string ExpiredMessage =
        "Configured OTLP mutual TLS transport material has expired; restart with renewed material is required.";

    [Theory]
    [InlineData(false, "client")]
    [InlineData(true, "client")]
    [InlineData(false, "collector")]
    [InlineData(true, "collector")]
    [InlineData(false, "additional-collector")]
    [InlineData(true, "additional-collector")]
    public async Task FactoryLease_ExpiryIsInclusiveAndSticky(bool synchronous, string earliest)
    {
        using var fixture = new MaterialFixture(earliest);
        var clock = new MutableClock(fixture.Now);
        using var client = fixture.CreateClient(clock);
        var inner = ReplaceUnstartedTransport(client, new RecordingHandler());
        // A readiness warning is not expiry. Even the final tick remains admissible.
        foreach (var now in new[] { fixture.Expires - TimeSpan.FromMinutes(15), fixture.Expires.AddTicks(-1) })
        {
            clock.UtcNow = now;
            using var request = Request();
            using var response = await SendAsync(client, synchronous, request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, Assert.IsType<ProbeContent>(request.Content).SerializationCalls);
        }
        Assert.Equal(2, inner.DispatchCalls);
        foreach (var now in new[] { fixture.Expires, fixture.Now, fixture.Expires.AddTicks(1) })
        {
            clock.UtcNow = now;
            await AssertRejectedAsync(client, synchronous);
        }
        Assert.Equal(2, inner.DispatchCalls);
    }

    [Theory]
    [InlineData(false, 0L)]
    [InlineData(true, 0L)]
    [InlineData(false, 1L)]
    [InlineData(true, 1L)]
    public async Task ActualFactory_ExpiredDispatchNeverConnects(bool synchronous, long offsetTicks)
    {
        using var fixture = new MaterialFixture("client");
        var clock = new MutableClock(fixture.Now);
        using var client = fixture.CreateClient(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = 0;
        var peer = AcceptAndCloseAsync();
        async Task AcceptAndCloseAsync()
        {
            using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
            Interlocked.Increment(ref accepted);
        }
        try
        {
            clock.UtcNow = fixture.Expires.AddTicks(offsetTicks);
            using var request = Request($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v1/traces");
            var error = await Record.ExceptionAsync(async () =>
            {
                using var response = await SendAsync(client, synchronous, request, deadline.Token);
            });
            Console.WriteLine($"expiration sync={synchronous};offsetTicks={offsetTicks};accepted={Volatile.Read(ref accepted)};serialized={Assert.IsType<ProbeContent>(request.Content).SerializationCalls}");
            AssertExpired(error);
            Assert.Equal(0, Volatile.Read(ref accepted));
            Assert.False(listener.Pending());
            Assert.False(peer.IsCompleted);
            Assert.Equal(0, Assert.IsType<ProbeContent>(request.Content).SerializationCalls);
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await peer; }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FactoryLease_ExpirationIsEnforcedWhenMonitoringIsDisabled(bool synchronous)
    {
        using var fixture = new MaterialFixture("collector");
        var clock = new MutableClock(fixture.Now);
        using var client = fixture.CreateClient(clock, monitoringEnabled: false);
        var inner = ReplaceUnstartedTransport(client, new RecordingHandler());
        clock.UtcNow = fixture.Expires;
        await AssertRejectedAsync(client, synchronous);
        Assert.Equal(0, inner.DispatchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FactoryLease_ConcurrentExpiredDispatchesNeverReachInnerHandler(bool synchronous)
    {
        using var fixture = new MaterialFixture("additional-collector");
        var clock = new MutableClock(fixture.Now);
        using var client = fixture.CreateClient(clock);
        var inner = ReplaceUnstartedTransport(client, new RecordingHandler());
        foreach (var now in new[] { fixture.Expires, fixture.Now })
        {
            clock.UtcNow = now;
            await Task.WhenAll(Enumerable.Range(0, 32)
                .Select(_ => Task.Run(() => AssertRejectedAsync(client, synchronous))));
        }
        Assert.Equal(0, inner.DispatchCalls);
    }

    [Fact]
    public async Task FactoryLease_ExpirationDoesNotClaimToRevokeAnAlreadyAdmittedRequest()
    {
        using var fixture = new MaterialFixture("client");
        var clock = new MutableClock(fixture.Now);
        using var client = fixture.CreateClient(clock);
        var inner = ReplaceUnstartedTransport(client, new HeldHandler());
        clock.UtcNow = fixture.Expires.AddTicks(-1);
        using var request = Request();
        var pending = client.SendAsync(request);
        try
        {
            await inner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.UtcNow = fixture.Expires;
            await AssertRejectedAsync(client, synchronous: false);
            Assert.False(pending.IsCompleted);
            Assert.Equal(1, inner.DispatchCalls);
        }
        finally
        {
            inner.Release.TrySetResult();
            using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Readiness_ObservedTransportExpirationSurvivesRollbackDisposalAndRegistration(bool synchronous)
    {
        using var fixture = new MaterialFixture("client");
        var clock = new MutableClock(fixture.Now);
        var state = fixture.CreateState();
        using var client = fixture.CreateClient(clock, state);
        var inner = ReplaceUnstartedTransport(client, new RecordingHandler());
        await AssertHealthAsync(state, clock, HealthStatus.Healthy);
        clock.UtcNow = fixture.Expires;
        await AssertRejectedAsync(client, synchronous);
        clock.UtcNow = fixture.Now;
        await AssertHealthAsync(state, clock, HealthStatus.Unhealthy, expired: true);
        client.Dispose();
        await AssertHealthAsync(state, clock, HealthStatus.Unhealthy, expired: true);
        using var replacement = fixture.CreateClient(clock, state);
        await AssertHealthAsync(state, clock, HealthStatus.Unhealthy, expired: true);
        replacement.Dispose();
        await AssertHealthAsync(state, clock, HealthStatus.Unhealthy, expired: true);
        Assert.Equal(0, inner.DispatchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Readiness_DisabledMonitoringDoesNotDisableExpirationAdmission(bool synchronous)
    {
        using var fixture = new MaterialFixture("collector");
        var clock = new MutableClock(fixture.Now);
        var state = fixture.CreateState(monitoringEnabled: false);
        using var client = fixture.CreateClient(clock, state);
        var inner = ReplaceUnstartedTransport(client, new RecordingHandler());
        clock.UtcNow = fixture.Expires;
        await AssertRejectedAsync(client, synchronous);
        foreach (var now in new[] { fixture.Expires, fixture.Now })
        {
            clock.UtcNow = now;
            var result = await AssertHealthAsync(state, clock, HealthStatus.Healthy);
            Assert.Equal("OTLP mutual TLS runtime material monitoring is not enabled.", result.Description);
        }
        Assert.Equal(0, inner.DispatchCalls);
    }

    [Fact]
    public async Task Readiness_ObservedExpirationIsIsolatedToItsRuntimeState()
    {
        using var fixture = new MaterialFixture("client");
        var clock = new MutableClock(fixture.Now);
        var retired = fixture.CreateState();
        var independent = fixture.CreateState();
        using var retiredClient = fixture.CreateClient(clock, retired);
        using var independentClient = fixture.CreateClient(clock, independent);
        var retiredInner = ReplaceUnstartedTransport(retiredClient, new RecordingHandler());
        var independentInner = ReplaceUnstartedTransport(independentClient, new RecordingHandler());
        clock.UtcNow = fixture.Expires;
        await AssertRejectedAsync(retiredClient, synchronous: false);
        clock.UtcNow = fixture.Now;
        await AssertHealthAsync(independent, clock, HealthStatus.Healthy);
        using var request = Request();
        using var response = await independentClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertHealthAsync(retired, clock, HealthStatus.Unhealthy, expired: true);
        Assert.Equal(0, retiredInner.DispatchCalls);
        Assert.Equal(1, independentInner.DispatchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Readiness_ConcurrentExpirationRemainsVisibleAfterRollback(bool synchronous)
    {
        using var fixture = new MaterialFixture("additional-collector");
        var clock = new MutableClock(fixture.Now);
        var state = fixture.CreateState();
        using var client = fixture.CreateClient(clock, state);
        var inner = ReplaceUnstartedTransport(client, new RecordingHandler());
        clock.UtcNow = fixture.Expires;
        await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => AssertRejectedAsync(client, synchronous))));
        clock.UtcNow = fixture.Now;
        await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            await AssertHealthAsync(state, clock, HealthStatus.Unhealthy, expired: true);
        })));
        Assert.Equal(0, inner.DispatchCalls);
    }

    [Fact]
    public async Task Readiness_HealthProbeDoesNotRetireAnUnobservedTransport()
    {
        using var fixture = new MaterialFixture("client");
        var clock = new MutableClock(fixture.Now);
        var state = fixture.CreateState();
        using var client = fixture.CreateClient(clock, state);
        var inner = ReplaceUnstartedTransport(client, new RecordingHandler());
        clock.UtcNow = fixture.Expires;
        await AssertHealthAsync(state, clock, HealthStatus.Unhealthy, expired: true);
        // Probes report current material but do not mutate transport admission state.
        clock.UtcNow = fixture.Now;
        await AssertHealthAsync(state, clock, HealthStatus.Healthy);
        using var request = Request();
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, inner.DispatchCalls);
    }

    private static async Task<HealthCheckResult> AssertHealthAsync(
        AgentOtlpTlsMaterialRuntimeState state, TimeProvider clock, HealthStatus expected, bool expired = false)
    {
        var result = await new AgentOtlpTlsMaterialHealthCheck(state, clock)
            .CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(expected, result.Status);
        if (expired)
            Assert.Equal("OTLP mutual TLS exporter transport material has expired.", result.Description);
        Assert.Null(result.Exception);
        Assert.Empty(result.Data);
        return result;
    }

    private static HttpRequestMessage Request(string uri = "https://collector.invalid/v1/traces")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ProbeContent() };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "synthetic-expiration-secret");
        return request;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, bool synchronous,
        HttpRequestMessage request, CancellationToken cancellationToken = default) => synchronous
        ? client.Send(request, cancellationToken)
        : await client.SendAsync(request, cancellationToken);

    private static async Task AssertRejectedAsync(HttpClient client, bool synchronous)
    {
        using var request = Request();
        var error = await Record.ExceptionAsync(async () =>
        {
            using var response = await SendAsync(client, synchronous, request);
        });
        AssertExpired(error);
        Assert.Equal(0, Assert.IsType<ProbeContent>(request.Content).SerializationCalls);
    }

    private static void AssertExpired(Exception? error)
    {
        var rejected = Assert.IsType<HttpRequestException>(error);
        Assert.Equal(ExpiredMessage, rejected.Message);
        Assert.Null(rejected.InnerException);
        Assert.Null(rejected.StatusCode);
        Assert.Empty(rejected.Data);
    }

    internal static T ReplaceUnstartedTransport<T>(HttpClient client, T replacement) where T : HttpMessageHandler
    {
        // Keep the exact production lease; replace only the unstarted platform transport.
        // These dispatch probes do not claim TLS wire acceptance or add production hooks.
        var field = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var lease = Assert.IsAssignableFrom<DelegatingHandler>(field.GetValue(client));
        HttpMessageHandler original = OperatingSystem.IsWindows()
            ? Assert.IsType<AgentOtlpNodeHttpHandler>(lease.InnerHandler)
            : Assert.IsType<SocketsHttpHandler>(lease.InnerHandler);
        lease.InnerHandler = replacement;
        original.Dispose();
        return replacement;
    }

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private long _ticks = initial.UtcTicks;
        public DateTimeOffset UtcNow
        {
            get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
        }
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private int _calls;
        public int DispatchCalls => Volatile.Read(ref _calls);
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            request.Content!.CopyTo(Stream.Null, null, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class HeldHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public int DispatchCalls => Volatile.Read(ref _calls);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ProbeContent : HttpContent
    {
        private static readonly byte[] Body = Encoding.UTF8.GetBytes("synthetic-expiration-body");
        private int _calls;
        public int SerializationCalls => Volatile.Read(ref _calls);
        protected override bool TryComputeLength(out long length) { length = Body.Length; return true; }
        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            stream.Write(Body);
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Interlocked.Increment(ref _calls);
            return stream.WriteAsync(Body).AsTask();
        }
    }

    private sealed class MaterialFixture : IDisposable
    {
        private readonly string _directory;
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset Expires { get; }
        private AgentOtlpExporterOptions Options { get; }

        public MaterialFixture(string earliest)
        {
            _directory = Path.Combine(Path.GetTempPath(), "otlp-expiration-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            Options = new AgentOtlpExporterOptions
            {
                Enabled = true,
                TlsCaCertificatePath = Path.Combine(_directory, "collector.pem"),
                TlsClientCertificatePath = Path.Combine(_directory, "client.pem"),
                TlsClientKeyPath = Path.Combine(_directory, "client.key"),
                ExportTimeoutMilliseconds = 5000
            };
            try
            {
                WindowsOtlpTestTransport.Configure(Options, _directory);
            }
            catch
            {
                // No certificate material exists yet. Do not enter store-aware Dispose.
                Directory.Delete(_directory); // Non-recursive: only the newly created empty scratch.
                throw;
            }
            // All keys stay ephemeral. No PFX/native certificate context or store mutations.
            using var issuerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var collectorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var extraKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var issuerRequest = CaRequest(issuerKey);
            using var issuer = issuerRequest.CreateSelfSigned(Now.AddHours(-1), Now.AddDays(3));
            using var collector = CaRequest(collectorKey).CreateSelfSigned(Now.AddHours(-1),
                earliest == "collector" ? Now.AddHours(1) : Now.AddDays(3));
            using var extra = CaRequest(extraKey).CreateSelfSigned(Now.AddHours(-1),
                earliest == "additional-collector" ? Now.AddHours(1) : Now.AddDays(3));
            var clientRequest = new CertificateRequest("CN=ephemeral-otlp-client", clientKey, HashAlgorithmName.SHA256);
            clientRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            clientRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            clientRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") }, true));
            using var client = clientRequest.Create(issuer, Now.AddMinutes(-30),
                earliest == "client" ? Now.AddHours(1) : Now.AddDays(2), RandomNumberGenerator.GetBytes(16));
            Expires = new[] { client, collector, extra, issuer }
                .Select(c => new DateTimeOffset(c.NotAfter.ToUniversalTime())).Min();
            File.WriteAllText(Options.TlsCaCertificatePath, collector.ExportCertificatePem() + "\n" + extra.ExportCertificatePem(), new UTF8Encoding(false));
            File.WriteAllText(Options.TlsClientCertificatePath, client.ExportCertificatePem() + "\n" + issuer.ExportCertificatePem(), new UTF8Encoding(false));
            File.WriteAllText(Options.TlsClientKeyPath, clientKey.ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
        }

        private static CertificateRequest CaRequest(ECDsa key)
        {
            var request = new CertificateRequest($"CN=ephemeral-otlp-ca-{Guid.NewGuid():N}", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            return request;
        }

        public AgentOtlpTlsMaterialRuntimeState CreateState(bool monitoringEnabled = true) =>
            new(monitoringEnabled, Options);

        public HttpClient CreateClient(TimeProvider clock, bool monitoringEnabled = true) =>
            CreateClient(clock, CreateState(monitoringEnabled));

        public HttpClient CreateClient(TimeProvider clock, AgentOtlpTlsMaterialRuntimeState state) =>
            AgentOtlpSecureHttpClientFactory.CreateFactory(Options, state, clock)();

        public void Dispose()
        {
            var directory = new DirectoryInfo(Path.GetFullPath(_directory));
            if (!string.Equals(directory.Parent!.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
                !directory.Name.StartsWith("otlp-expiration-", StringComparison.Ordinal) ||
                (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                directory.EnumerateFileSystemInfos().Any(entry => (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0))
                throw new InvalidOperationException("Unsafe expiration fixture cleanup path.");
            Directory.Delete(directory.FullName, recursive: true);
        }
    }
}
