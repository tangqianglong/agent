using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public enum OtlpLoopbackTransport
{
    HttpProtobuf,
    Grpc
}

internal enum OtlpLoopbackResponse
{
    Success,
    Unauthorized
}

internal sealed record OtlpLoopbackTlsOptions(
    X509Certificate2 ServerCertificate,
    X509Certificate2 ClientCertificateAuthority);

internal sealed class OtlpLoopbackCollector : IAsyncDisposable
{
    private static readonly byte[] EmptyGrpcMessage = [0, 0, 0, 0, 0];

    private readonly WebApplication _application;
    private readonly Channel<OtlpLoopbackRequest> _requests;
    private readonly ConcurrentQueue<string> _observedPaths;

    private OtlpLoopbackCollector(
        WebApplication application,
        Channel<OtlpLoopbackRequest> requests,
        ConcurrentQueue<string> observedPaths,
        Uri endpoint)
    {
        _application = application;
        _requests = requests;
        _observedPaths = observedPaths;
        Endpoint = endpoint;
    }

    public Uri Endpoint { get; }

    public static async Task<OtlpLoopbackCollector> StartAsync(
        OtlpLoopbackTransport transport,
        OtlpLoopbackResponse response = OtlpLoopbackResponse.Success,
        OtlpLoopbackTlsOptions? tls = null,
        CancellationToken cancellationToken = default)
    {
        var requests = Channel.CreateUnbounded<OtlpLoopbackRequest>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        var observedPaths = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(
                IPAddress.Loopback,
                0,
                listenOptions =>
                {
                    listenOptions.Protocols = transport == OtlpLoopbackTransport.Grpc
                        ? HttpProtocols.Http2
                        : HttpProtocols.Http1;
                    if (tls is not null)
                    {
                        listenOptions.UseHttps(new HttpsConnectionAdapterOptions
                        {
                            ServerCertificate = tls.ServerCertificate,
                            ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                            ClientCertificateValidation = (certificate, chain, _) =>
                                ValidateClientCertificate(certificate, chain, tls.ClientCertificateAuthority)
                        });
                    }
                });
        });

        var application = builder.Build();
        application.Run(async context =>
        {
            await using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);

            var path = context.Request.Path.Value ?? string.Empty;
            observedPaths.Enqueue(path);
            await requests.Writer.WriteAsync(
                new OtlpLoopbackRequest(
                    context.Request.Method,
                    path,
                    context.Request.Protocol,
                    context.Request.ContentType,
                    context.Request.Headers.ToDictionary(
                        header => header.Key,
                        header => header.Value.Select(value => value ?? string.Empty).ToArray(),
                        StringComparer.OrdinalIgnoreCase),
                    body.ToArray(),
                    context.Connection.ClientCertificate?.Thumbprint),
                context.RequestAborted);

            if (transport == OtlpLoopbackTransport.Grpc)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/grpc";
                context.Response.DeclareTrailer("grpc-status");
                context.Response.DeclareTrailer("grpc-message");
                await context.Response.Body.WriteAsync(EmptyGrpcMessage, context.RequestAborted);
                context.Response.AppendTrailer(
                    "grpc-status",
                    response == OtlpLoopbackResponse.Success ? "0" : "16");
                if (response == OtlpLoopbackResponse.Unauthorized)
                    context.Response.AppendTrailer("grpc-message", "unauthenticated");
            }
            else if (response == OtlpLoopbackResponse.Unauthorized)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "text/plain";
                await context.Response.WriteAsync("unauthorized", context.RequestAborted);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/x-protobuf";
            }
        });

        try
        {
            await application.StartAsync(cancellationToken);
            var addresses = application.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()
                ?.Addresses;
            var address = Assert.Single(addresses ?? []);
            return new OtlpLoopbackCollector(application, requests, observedPaths, new Uri(address));
        }
        catch
        {
            await application.DisposeAsync();
            throw;
        }
    }

    private static bool ValidateClientCertificate(
        X509Certificate2? certificate,
        X509Chain? peerChain,
        X509Certificate2 certificateAuthority)
    {
        if (certificate is null)
            return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(certificateAuthority);
        chain.ChainPolicy.ExtraStore.Add(certificateAuthority);
        if (peerChain is not null)
        {
            for (var index = 1; index < peerChain.ChainElements.Count; index++)
                chain.ChainPolicy.ExtraStore.Add(peerChain.ChainElements[index].Certificate);
        }

        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2"));
        return chain.Build(certificate);
    }

    public async Task<OtlpLoopbackRequest> WaitForRequestAsync(
        string path,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);

        try
        {
            while (await _requests.Reader.WaitToReadAsync(linkedSource.Token))
            {
                while (_requests.Reader.TryRead(out var request))
                {
                    if (string.Equals(request.Path, path, StringComparison.Ordinal))
                        return request;
                }
            }
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for loopback OTLP request path '{path}'. " +
                $"Observed paths: {string.Join(", ", _observedPaths)}.");
        }

        throw new InvalidOperationException("The loopback OTLP request channel completed unexpectedly.");
    }

    public async ValueTask DisposeAsync()
    {
        _requests.Writer.TryComplete();
        using var stopSource = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            await _application.StopAsync(stopSource.Token);
        }
        catch (OperationCanceledException) when (stopSource.IsCancellationRequested)
        {
            // Best-effort shutdown must not mask the test result.
        }

        await _application.DisposeAsync();
    }
}

internal sealed record OtlpLoopbackRequest(
    string Method,
    string Path,
    string Protocol,
    string? ContentType,
    IReadOnlyDictionary<string, string[]> Headers,
    byte[] Body,
    string? ClientCertificateThumbprint)
{
    public string GetRequiredHeader(string name)
    {
        Assert.True(Headers.TryGetValue(name, out var values), $"Expected header '{name}' was not received.");
        return Assert.Single(values!);
    }
}

