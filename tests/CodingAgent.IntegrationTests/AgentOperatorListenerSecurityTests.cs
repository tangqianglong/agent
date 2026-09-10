using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class AgentOperatorListenerSecurityTests : IAsyncLifetime
{
    private TemporaryOperatorPkiMaterial? _pki;
    private AgentManagementListenerOptions? _managementOptions;
    private AgentOperatorListenerOptions? _options;
    private AgentHttpTransportOptions? _transportOptions;
    private AgentListenerConnectionAdmission? _connectionAdmission;
    private AgentOperatorTlsMaterial? _tlsMaterial;
    private AgentOperatorTlsRotationMetrics? _rotationMetrics;
    private AgentOperatorTlsMaterialProvider? _materialProvider;
    private WebApplication? _application;

    public async Task InitializeAsync()
    {
        _pki = TemporaryOperatorPkiMaterial.Create();
        var publicPort = ReserveLoopbackPort();
        var managementPort = ReserveDistinctLoopbackPort(publicPort);
        var operatorPort = ReserveDistinctLoopbackPort(publicPort, managementPort);

        _managementOptions = new AgentManagementListenerOptions
        {
            Enabled = true,
            PublicPort = publicPort,
            Port = managementPort
        };
        _options = _pki.CreateOptions(publicPort, operatorPort);
        _transportOptions = new AgentHttpTransportOptions();
        _connectionAdmission = new AgentListenerConnectionAdmission();
        _tlsMaterial = AgentOperatorTlsMaterial.Load(_options, DateTimeOffset.UtcNow);
        _rotationMetrics = new AgentOperatorTlsRotationMetrics();
        _materialProvider = new AgentOperatorTlsMaterialProvider(
            _options,
            TimeProvider.System,
            _rotationMetrics,
            NullLogger<AgentOperatorTlsMaterialProvider>.Instance);
        _materialProvider.InitializeRequired();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing"
        });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_managementOptions);
        builder.Services.AddSingleton(_options);
        builder.WebHost.UseKestrel(options =>
            AgentOperatorKestrelOptionsSetup.ConfigureEndpoints(
                options,
                _managementOptions,
                _options,
                _transportOptions,
                _materialProvider,
                _connectionAdmission,
                listenAddress: IPAddress.Loopback));

        _application = builder.Build();
        _application.UseMiddleware<CorrelationIdMiddleware>();
        _application.UseMiddleware<AgentOperatorListenerIsolationMiddleware>();
        _application.MapGet("/api/operator/probe", () => Results.Text("operator"));
        _application.MapGet("/api/public/probe", () => Results.Text("public"));
        _application.MapGet("/health/live", () => Results.Text("healthy"));
        _application.MapFallback(() => Results.NotFound());
        await _application.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_application is not null)
            await _application.DisposeAsync();
        _materialProvider?.Dispose();
        _connectionAdmission?.Dispose();
        _rotationMetrics?.Dispose();
        _tlsMaterial?.Dispose();
        _pki?.Dispose();
    }

    [Fact]
    public async Task OperatorListener_TrustedClientCertificateReachesOperatorRoute()
    {
        using var client = CreateOperatorClient(RequiredPki.TrustedClientCertificate);

        using var response = await client.GetAsync("/api/operator/probe");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("operator", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OperatorListener_HotRotationActivatesReplacementTrustAndRetiresExistingConnection()
    {
        using var replacement = TemporaryOperatorPkiMaterial.Create();
        using var pooledOldClient = CreateOperatorClient(
            RequiredPki.TrustedClientCertificate,
            RequiredPki.ServerRootCertificate);
        using (var initialResponse = await pooledOldClient.GetAsync("/api/operator/probe"))
        {
            Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
            _ = await initialResponse.Content.ReadAsStringAsync();
        }
        Assert.Equal(1, RequiredMaterialProvider.GetStatus().ActiveMaterialLeases);

        RequiredPki.PublishFrom(replacement);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, RequiredMaterialProvider.Reload());
        await WaitUntilAsync(
            () => RequiredMaterialProvider.GetStatus().ActiveMaterialLeases == 0,
            TimeSpan.FromSeconds(5));

        var retiredConnectionException = await Record.ExceptionAsync(() =>
            pooledOldClient.GetAsync("/api/operator/probe"));
        Assert.IsAssignableFrom<HttpRequestException>(retiredConnectionException);

        using var replacementClient = CreateOperatorClient(
            replacement.TrustedClientCertificate,
            replacement.ServerRootCertificate);
        using var replacementResponse = await replacementClient.GetAsync("/api/operator/probe");
        Assert.Equal(HttpStatusCode.OK, replacementResponse.StatusCode);
        Assert.Equal("operator", await replacementResponse.Content.ReadAsStringAsync());

        using var oldIdentityAgainstReplacementServer = CreateOperatorClient(
            RequiredPki.TrustedClientCertificate,
            replacement.ServerRootCertificate);
        var oldIdentityException = await Record.ExceptionAsync(() =>
            oldIdentityAgainstReplacementServer.GetAsync("/api/operator/probe"));
        Assert.IsAssignableFrom<HttpRequestException>(oldIdentityException);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unexpected.example.invalid")]
    [InlineData("coding-agent-operator.coding-agent-system.svc.example.invalid")]
    public void OperatorListener_ServerNamePolicyRejectsMissingOrUnexpectedSni(string? serverName)
    {
        var exception = Assert.Throws<AuthenticationException>(() =>
            AgentOperatorKestrelOptionsSetup.ValidateServerName(
                serverName,
                AgentOperatorListenerOptions.ProductionServerCertificateDnsName));

        Assert.Equal(AgentOperatorKestrelOptionsSetup.ServerNameRejectionMessage, exception.Message);
        if (!string.IsNullOrEmpty(serverName))
            Assert.DoesNotContain(serverName, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("coding-agent-operator.coding-agent-system.svc")]
    [InlineData("CODING-AGENT-OPERATOR.CODING-AGENT-SYSTEM.SVC")]
    public void OperatorListener_ServerNamePolicyAcceptsOnlyReviewedDnsIdentity(string serverName)
    {
        AgentOperatorKestrelOptionsSetup.ValidateServerName(
            serverName,
            AgentOperatorListenerOptions.ProductionServerCertificateDnsName);
    }

    [Fact]
    public async Task OperatorListener_UnexpectedSniRejectsTlsHandshakeBeforeMaterialLease()
    {
        var measurements = new ConcurrentBag<OperatorSecurityRejectionMeasurement>();
        using var listener = CreateOperatorSecurityRejectionListener(measurements);
        const string untrustedServerName = "unexpected.example.invalid";
        using var client = CreateOperatorClient(
            RequiredPki.TrustedClientCertificate,
            targetHost: untrustedServerName,
            allowServerNameMismatch: true);

        var exception = await Record.ExceptionAsync(() => client.GetAsync("/api/operator/probe"));

        Assert.IsAssignableFrom<HttpRequestException>(exception);
        Assert.Equal(0, RequiredMaterialProvider.GetStatus().ActiveMaterialLeases);
        AssertOperatorSecurityRejections(
            listener,
            measurements,
            AgentListenerConnectionAdmission.OperatorServerNameReason);
        Assert.DoesNotContain(
            measurements.SelectMany(static item => item.Tags.Values),
            value => string.Equals(value, untrustedServerName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OperatorListener_MissingSniRejectsTlsHandshakeBeforeMaterialLease()
    {
        var measurements = new ConcurrentBag<OperatorSecurityRejectionMeasurement>();
        using var listener = CreateOperatorSecurityRejectionListener(measurements);
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, RequiredOptions.Port);
        await using var stream = new NetworkStream(socket, ownsSocket: true);
        using var sslStream = new SslStream(stream, leaveInnerStreamOpen: false, (_, _, _, _) => true);
        var authenticationOptions = new SslClientAuthenticationOptions
        {
            TargetHost = string.Empty,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificates = new X509CertificateCollection
            {
                RequiredPki.TrustedClientCertificate
            }
        };

        var exception = await Record.ExceptionAsync(() =>
            sslStream.AuthenticateAsClientAsync(authenticationOptions, CancellationToken.None));

        Assert.NotNull(exception);
        Assert.True(
            exception is AuthenticationException or IOException,
            $"Unexpected exception type: {exception.GetType().FullName}");
        Assert.Equal(0, RequiredMaterialProvider.GetStatus().ActiveMaterialLeases);
        AssertOperatorSecurityRejections(
            listener,
            measurements,
            AgentListenerConnectionAdmission.OperatorServerNameReason);
    }

    [Fact]
    public async Task OperatorListener_MissingClientCertificateRejectsTlsHandshake()
    {
        var measurements = new ConcurrentBag<OperatorSecurityRejectionMeasurement>();
        using var listener = CreateOperatorSecurityRejectionListener(measurements);
        using var client = CreateOperatorClient(clientCertificate: null);

        var exception = await Record.ExceptionAsync(() => client.GetAsync("/api/operator/probe"));

        Assert.IsAssignableFrom<HttpRequestException>(exception);
        AssertOperatorSecurityRejections(
            listener,
            measurements,
            AgentListenerConnectionAdmission.OperatorClientCertificateReason);
    }

    [Fact]
    public async Task OperatorListener_IncompleteTlsHandshakeIsClosedAtConfiguredDeadline()
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, RequiredOptions.Port);

        var stopwatch = Stopwatch.StartNew();
        var buffer = new byte[1];
        using var deadline = new CancellationTokenSource(
            TimeSpan.FromSeconds(RequiredOptions.TlsHandshakeTimeoutSeconds + 5));
        try
        {
            var received = await socket.ReceiveAsync(buffer, SocketFlags.None, deadline.Token);
            Assert.Equal(0, received);
        }
        catch (SocketException exception)
        {
            Assert.Contains(
                exception.SocketErrorCode,
                new[] { SocketError.ConnectionReset, SocketError.ConnectionAborted });
        }
        stopwatch.Stop();

        Assert.InRange(
            stopwatch.Elapsed,
            TimeSpan.FromSeconds(RequiredOptions.TlsHandshakeTimeoutSeconds - 1),
            TimeSpan.FromSeconds(RequiredOptions.TlsHandshakeTimeoutSeconds + 5));
    }

    [Fact]
    public async Task OperatorListener_UntrustedClientCertificateRejectsTlsHandshake()
    {
        var measurements = new ConcurrentBag<OperatorSecurityRejectionMeasurement>();
        using var listener = CreateOperatorSecurityRejectionListener(measurements);
        using var client = CreateOperatorClient(RequiredPki.UntrustedClientCertificate);

        var exception = await Record.ExceptionAsync(() => client.GetAsync("/api/operator/probe"));

        Assert.IsAssignableFrom<HttpRequestException>(exception);
        AssertOperatorSecurityRejections(
            listener,
            measurements,
            AgentListenerConnectionAdmission.OperatorClientCertificateReason);
    }

    [Fact]
    public async Task PublicListener_OperatorPathReturnsCanonicalNotFoundDespiteHostHeader()
    {
        using var client = CreatePublicClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/operator/probe");
        request.Headers.Host = AgentOperatorListenerOptions.ProductionServerCertificateDnsName;

        using var response = await client.SendAsync(request);

        await AssertCanonicalNotFoundAsync(response);
    }

    [Fact]
    public async Task OperatorListener_PublicHealthAndStaticPathsReturnCanonicalNotFound()
    {
        using var client = CreateOperatorClient(RequiredPki.TrustedClientCertificate);

        foreach (var path in new[] { "/api/public/probe", "/health/live", "/index.html", "/" })
        {
            using var response = await client.GetAsync(path);
            await AssertCanonicalNotFoundAsync(response);
        }
    }

    [Fact]
    public async Task PublicListener_HealthPathReturnsCanonicalNotFound()
    {
        using var client = CreatePublicClient();

        using var response = await client.GetAsync("/health/live");

        await AssertCanonicalNotFoundAsync(response);
    }

    [Fact]
    public async Task ManagementListener_HealthPathRemainsAvailable()
    {
        using var client = CreateManagementClient();

        using var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("healthy", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ManagementListener_ApplicationAndOperatorPathsReturnCanonicalNotFound()
    {
        using var client = CreateManagementClient();

        foreach (var path in new[] { "/api/public/probe", "/api/operator/probe", "/index.html", "/" })
        {
            using var response = await client.GetAsync(path);
            await AssertCanonicalNotFoundAsync(response);
        }
    }

    [Fact]
    public async Task PublicListener_PublicPathRemainsAvailable()
    {
        using var client = CreatePublicClient();

        using var response = await client.GetAsync("/api/public/probe");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PublicListener_RejectsTlsProtocolConfusion()
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{RequiredOptions.PublicPort}"),
            Timeout = TimeSpan.FromSeconds(10)
        };

        var exception = await Record.ExceptionAsync(() => client.GetAsync("/api/public/probe"));

        Assert.IsAssignableFrom<HttpRequestException>(exception);
    }

    [Fact]
    public async Task OperatorListener_RejectsPlaintextProtocolConfusion()
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{RequiredOptions.Port}"),
            Timeout = TimeSpan.FromSeconds(10)
        };

        var exception = await Record.ExceptionAsync(() => client.GetAsync("/api/operator/probe"));

        Assert.IsAssignableFrom<HttpRequestException>(exception);
    }

    [Fact]
    public async Task IsolationMiddleware_UnknownLocalPortFailsClosed()
    {
        var nextCalled = false;
        var middleware = new AgentOperatorListenerIsolationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            RequiredManagementOptions,
            RequiredOptions);
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = ReserveLoopbackPort();
        while (context.Connection.LocalPort is var port &&
               (port == RequiredOptions.PublicPort ||
                port == RequiredManagementOptions.Port ||
                port == RequiredOptions.Port))
        {
            context.Connection.LocalPort = ReserveLoopbackPort();
        }
        context.Request.Path = "/api/operator/probe";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
    }

    [Fact]
    public void TlsMaterial_UsesCustomClientTrustAndRejectsInvalidLeafSemantics()
    {
        Assert.True(RequiredTlsMaterial.ValidateClientCertificate(
            RequiredPki.TrustedClientCertificate,
            peerChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(RequiredTlsMaterial.ValidateClientCertificate(
            RequiredPki.UntrustedClientCertificate,
            peerChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(RequiredTlsMaterial.ValidateClientCertificate(
            RequiredPki.ExpiredClientCertificate,
            peerChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(RequiredTlsMaterial.ValidateClientCertificate(
            RequiredPki.WrongEkuClientCertificate,
            peerChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(RequiredTlsMaterial.ValidateClientCertificate(
            RequiredPki.MissingDigitalSignatureClientCertificate,
            peerChain: null,
            SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Theory]
    [InlineData(OperatorServerCertificateProfile.Expired)]
    [InlineData(OperatorServerCertificateProfile.WrongExtendedKeyUsage)]
    [InlineData(OperatorServerCertificateProfile.MissingDigitalSignature)]
    public void TlsMaterial_RejectsInvalidServerCertificateSemantics(
        OperatorServerCertificateProfile profile)
    {
        using var pki = TemporaryOperatorPkiMaterial.Create(serverProfile: profile);
        var options = pki.CreateOptions(ReserveLoopbackPort(), ReserveLoopbackPort());
        EnsureDistinctPorts(options);

        Assert.Throws<InvalidOperationException>(() =>
            AgentOperatorTlsMaterial.Load(options, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(OperatorClientAuthorityProfile.NonCertificateAuthority)]
    [InlineData(OperatorClientAuthorityProfile.MissingCertificateSigningUsage)]
    public void TlsMaterial_RejectsInvalidClientTrustAnchorSemantics(
        OperatorClientAuthorityProfile profile)
    {
        using var pki = TemporaryOperatorPkiMaterial.Create(clientAuthorityProfile: profile);
        var options = pki.CreateOptions(ReserveLoopbackPort(), ReserveLoopbackPort());
        EnsureDistinctPorts(options);

        Assert.Throws<InvalidOperationException>(() =>
            AgentOperatorTlsMaterial.Load(options, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void TlsMaterial_RejectsServerCertificatePrivateKeyMismatch()
    {
        using var pki = TemporaryOperatorPkiMaterial.Create();
        pki.ReplaceServerPrivateKeyWithUnrelatedKey();
        var options = pki.CreateOptions(ReserveLoopbackPort(), ReserveLoopbackPort());
        EnsureDistinctPorts(options);

        Assert.Throws<InvalidOperationException>(() =>
            AgentOperatorTlsMaterial.Load(options, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OperatorSecurityRejectionListener_IgnoresOtherAdmissionInstances(bool foreignCreatedAfterListener)
    {
        AgentListenerConnectionAdmission? foreign = foreignCreatedAfterListener
            ? null : new AgentListenerConnectionAdmission();
        try
        {
            var measurements = new ConcurrentBag<OperatorSecurityRejectionMeasurement>();
            using var listener = CreateOperatorSecurityRejectionListener(measurements);
            foreign ??= new AgentListenerConnectionAdmission();
            foreign.RecordOperatorSecurityRejection(AgentOperatorListenerRejectionReason.ConnectionLimit);
            Assert.NotNull(_connectionAdmission);
            _connectionAdmission.RecordOperatorSecurityRejection(AgentOperatorListenerRejectionReason.ClientCertificate);

            AssertOperatorSecurityRejections(
                listener,
                measurements,
                AgentListenerConnectionAdmission.OperatorClientCertificateReason);
            Assert.Single(measurements, item => item.Value != 0);
        }
        finally
        {
            foreign?.Dispose();
        }
    }

    private MeterListener CreateOperatorSecurityRejectionListener(
        ConcurrentBag<OperatorSecurityRejectionMeasurement> measurements)
    {
        Assert.NotNull(_connectionAdmission);
        var meter = _connectionAdmission.TelemetryMeter;
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter) &&
                    instrument.Name == AgentListenerConnectionAdmission.OperatorSecurityRejectionMetricName)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            var tagValues = tags.ToArray().ToDictionary(
                pair => pair.Key,
                pair => pair.Value?.ToString(),
                StringComparer.Ordinal);
            measurements.Add(new OperatorSecurityRejectionMeasurement(measurement, tagValues));
        });
        listener.Start();
        return listener;
    }

    private static void AssertOperatorSecurityRejections(
        MeterListener listener,
        ConcurrentBag<OperatorSecurityRejectionMeasurement> measurements,
        string expectedReason)
    {
        listener.RecordObservableInstruments();
        var reasons = new[]
        {
            AgentListenerConnectionAdmission.OperatorConnectionLimitReason,
            AgentListenerConnectionAdmission.OperatorServerNameReason,
            AgentListenerConnectionAdmission.OperatorClientCertificateReason
        };
        Assert.Equal(3, measurements.Count);
        Assert.Equal(3, measurements.Select(item => item.Tags.GetValueOrDefault("reason"))
            .Distinct(StringComparer.Ordinal).Count());
        Assert.All(measurements, item =>
        {
            Assert.Equal(new[] { "reason" }, item.Tags.Keys.Order().ToArray());
            var reason = item.Tags.GetValueOrDefault("reason");
            Assert.Contains(reason, reasons);
            Assert.Equal(string.Equals(reason, expectedReason, StringComparison.Ordinal) ? 1L : 0L, item.Value);
        });
    }

    private sealed record OperatorSecurityRejectionMeasurement(
        long Value,
        IReadOnlyDictionary<string, string?> Tags);

    private TemporaryOperatorPkiMaterial RequiredPki =>
        _pki ?? throw new InvalidOperationException("The test PKI has not been initialized.");

    private AgentManagementListenerOptions RequiredManagementOptions =>
        _managementOptions ?? throw new InvalidOperationException("The management listener options have not been initialized.");

    private AgentOperatorListenerOptions RequiredOptions =>
        _options ?? throw new InvalidOperationException("The listener options have not been initialized.");

    private AgentOperatorTlsMaterial RequiredTlsMaterial =>
        _tlsMaterial ?? throw new InvalidOperationException("The TLS material has not been initialized.");

    private AgentOperatorTlsMaterialProvider RequiredMaterialProvider =>
        _materialProvider ?? throw new InvalidOperationException("The TLS material provider has not been initialized.");

    private HttpClient CreateManagementClient() => new()
    {
        BaseAddress = new Uri($"http://127.0.0.1:{RequiredManagementOptions.Port}"),
        Timeout = TimeSpan.FromSeconds(10)
    };

    private HttpClient CreatePublicClient() => new()
    {
        BaseAddress = new Uri($"http://127.0.0.1:{RequiredOptions.PublicPort}"),
        Timeout = TimeSpan.FromSeconds(10)
    };

    private HttpClient CreateOperatorClient(
        X509Certificate2? clientCertificate,
        X509Certificate2? serverRootCertificate = null,
        string targetHost = AgentOperatorListenerOptions.ProductionServerCertificateDnsName,
        bool allowServerNameMismatch = false)
    {
        var trustedServerRoot = serverRootCertificate ?? RequiredPki.ServerRootCertificate;
        var sslOptions = new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                ValidateServerCertificate(
                    trustedServerRoot,
                    certificate,
                    chain,
                    allowServerNameMismatch
                        ? errors & ~SslPolicyErrors.RemoteCertificateNameMismatch
                        : errors)
        };
        if (clientCertificate is not null)
            sslOptions.ClientCertificates = new X509CertificateCollection { clientCertificate };

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = ConnectOperatorLoopbackAsync,
            SslOptions = sslOptions
        };
        return new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://{targetHost}:{RequiredOptions.Port}"),
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    private async ValueTask<Stream> ConnectOperatorLoopbackAsync(
        SocketsHttpConnectionContext _,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, RequiredOptions.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool ValidateServerCertificate(
        X509Certificate2 trustedServerRoot,
        X509Certificate? certificate,
        X509Chain? peerChain,
        SslPolicyErrors policyErrors)
    {
        if (certificate is null ||
            (policyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        try
        {
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(trustedServerRoot);
            chain.ChainPolicy.ExtraStore.Add(trustedServerRoot);
            if (peerChain is not null)
            {
                for (var index = 1; index < peerChain.ChainElements.Count; index++)
                    chain.ChainPolicy.ExtraStore.Add(peerChain.ChainElements[index].Certificate);
            }
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            if (!chain.Build(leaf) || chain.ChainElements.Count < 2)
                return false;

            return CryptographicOperations.FixedTimeEquals(
                chain.ChainElements[^1].Certificate.RawDataMemory.Span,
                trustedServerRoot.RawDataMemory.Span);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("The operator TLS connection did not retire before the deadline.");
            await Task.Delay(25);
        }
    }

    private static async Task AssertCanonicalNotFoundAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.TryGetValues(CorrelationIdMiddleware.HeaderName, out var values));
        var headerCorrelationId = Assert.Single(values);
        Assert.Matches("^[0-9a-f]{32}$", headerCorrelationId);

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("API endpoint not found", payload.GetProperty("title").GetString());
        Assert.Equal(StatusCodes.Status404NotFound, payload.GetProperty("status").GetInt32());
        Assert.Equal(headerCorrelationId, payload.GetProperty("correlationId").GetString());
    }

    private static int ReserveDistinctLoopbackPort(params int[] excluded)
    {
        int port;
        do
        {
            port = ReserveLoopbackPort();
        }
        while (excluded.Contains(port));
        return port;
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void EnsureDistinctPorts(AgentOperatorListenerOptions options)
    {
        while (options.Port == options.PublicPort)
            options.Port = ReserveLoopbackPort();
    }
}
