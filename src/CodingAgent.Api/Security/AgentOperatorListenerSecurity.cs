using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;

namespace CodingAgent.Api.Security;

internal sealed class AgentOperatorKestrelOptionsSetup(
    AgentHostOptions hostOptions,
    AgentManagementListenerOptions managementOptions,
    AgentOperatorListenerOptions operatorOptions,
    AgentHttpTransportOptions transportOptions,
    AgentOperatorTlsMaterialProvider materialProvider,
    AgentListenerConnectionAdmission connectionAdmission)
    : IConfigureOptions<KestrelServerOptions>
{
    internal const string ServerNameRejectionMessage =
        "The dedicated operator listener requires the reviewed TLS server name.";

    public void Configure(KestrelServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!managementOptions.Enabled && (!hostOptions.RunsApi || !operatorOptions.Enabled))
            return;

        ConfigureEndpoints(
            options,
            managementOptions,
            operatorOptions,
            transportOptions,
            materialProvider,
            connectionAdmission,
            includeOperatorListener: hostOptions.RunsApi);
    }

    internal static void ConfigureEndpoints(
        KestrelServerOptions options,
        AgentManagementListenerOptions managementOptions,
        AgentOperatorListenerOptions operatorOptions,
        AgentHttpTransportOptions transportOptions,
        AgentOperatorTlsMaterialProvider materialProvider,
        AgentListenerConnectionAdmission connectionAdmission,
        bool includeOperatorListener = true,
        IPAddress? listenAddress = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(managementOptions);
        ArgumentNullException.ThrowIfNull(operatorOptions);
        ArgumentNullException.ThrowIfNull(transportOptions);
        ArgumentNullException.ThrowIfNull(materialProvider);
        ArgumentNullException.ThrowIfNull(connectionAdmission);
        if (!transportOptions.HasValidRanges())
            throw new InvalidOperationException(
                "Listener connection budgets cannot be configured from an invalid HTTP transport contract.");

        if (managementOptions.Enabled)
        {
            if (!managementOptions.HasValidEndpointContract() ||
                !managementOptions.IsCompatibleWith(operatorOptions))
            {
                throw new InvalidOperationException(
                    "The dedicated management listener cannot be configured from an invalid contract.");
            }

            ConfigureListenEndpoint(
                options,
                listenAddress,
                managementOptions.PublicPort,
                AgentListenerPlane.Public,
                transportOptions.MaxConcurrentConnections,
                connectionAdmission,
                HttpProtocols.Http1AndHttp2);
            ConfigureListenEndpoint(
                options,
                listenAddress,
                managementOptions.Port,
                AgentListenerPlane.Management,
                transportOptions.ManagementMaxConcurrentConnections,
                connectionAdmission,
                HttpProtocols.Http1);
        }
        else if (includeOperatorListener && operatorOptions.Enabled)
        {
            ConfigureListenEndpoint(
                options,
                listenAddress,
                operatorOptions.PublicPort,
                AgentListenerPlane.Public,
                transportOptions.MaxConcurrentConnections,
                connectionAdmission,
                HttpProtocols.Http1AndHttp2);
        }

        if (!includeOperatorListener || !operatorOptions.Enabled)
            return;

        if (!operatorOptions.HasValidEndpointContract() ||
            !operatorOptions.HasCompleteTlsConfiguration() ||
            (managementOptions.Enabled && !managementOptions.IsCompatibleWith(operatorOptions)))
        {
            throw new InvalidOperationException(
                "The dedicated operator listener cannot be configured from an invalid contract.");
        }

        materialProvider.InitializeRequired();
        ConfigureListenEndpoint(
            options,
            listenAddress,
            operatorOptions.Port,
            AgentListenerPlane.Operator,
            transportOptions.OperatorMaxConcurrentConnections,
            connectionAdmission,
            listenOptions =>
        {
            listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
            listenOptions.UseHttps(new TlsHandshakeCallbackOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(operatorOptions.TlsHandshakeTimeoutSeconds),
                OnConnection = context =>
                {
                    try
                    {
                        ValidateServerName(
                            context.ClientHelloInfo.ServerName,
                            operatorOptions.ServerCertificateDnsName);
                    }
                    catch (AuthenticationException)
                    {
                        connectionAdmission.RecordOperatorSecurityRejection(
                            AgentOperatorListenerRejectionReason.ServerName);
                        throw;
                    }

                    var lease = materialProvider.AcquireRequiredMaterial(context.Connection);
                    try
                    {
                        _ = context.Connection.ConnectionClosed.Register(
                            static state =>
                                ((AgentOperatorTlsMaterialProvider.AgentOperatorTlsMaterialLease)state!).Dispose(),
                            lease);
                        var material = lease.Material;
                        return ValueTask.FromResult(new SslServerAuthenticationOptions
                        {
                            ServerCertificateContext = material.ServerCertificateContext,
                            ClientCertificateRequired = true,
                            RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                                ValidateClientCertificate(
                                    lease,
                                    connectionAdmission,
                                    certificate,
                                    chain,
                                    errors),
                            EnabledSslProtocols = material.EnabledSslProtocols,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                            AllowRenegotiation = false,
                            EncryptionPolicy = EncryptionPolicy.RequireEncryption
                        });
                    }
                    catch
                    {
                        lease.Dispose();
                        throw;
                    }
                }
            });
        });
    }

    internal static void ValidateServerName(string? serverName, string expectedServerName)
    {
        if (string.IsNullOrEmpty(serverName) ||
            !string.Equals(serverName, expectedServerName, StringComparison.OrdinalIgnoreCase))
        {
            // Do not include the untrusted ClientHello value in the exception or logs.
            throw new AuthenticationException(ServerNameRejectionMessage);
        }
    }

    // Retain the focused operator-only helper contract for existing non-production test hosts.
    internal static void ConfigureEndpoints(
        KestrelServerOptions options,
        AgentOperatorListenerOptions operatorOptions,
        AgentHttpTransportOptions transportOptions,
        AgentOperatorTlsMaterialProvider materialProvider,
        AgentListenerConnectionAdmission connectionAdmission,
        IPAddress? listenAddress = null) =>
        ConfigureEndpoints(
            options,
            new AgentManagementListenerOptions(),
            operatorOptions,
            transportOptions,
            materialProvider,
            connectionAdmission,
            includeOperatorListener: true,
            listenAddress: listenAddress);

    private static bool ValidateClientCertificate(
        AgentOperatorTlsMaterialProvider.AgentOperatorTlsMaterialLease lease,
        AgentListenerConnectionAdmission connectionAdmission,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors)
    {
        try
        {
            bool accepted;
            if (certificate is null)
            {
                accepted = false;
            }
            else if (certificate is X509Certificate2 certificate2)
            {
                accepted = lease.ValidateClientCertificate(certificate2, chain, errors);
            }
            else
            {
                using var converted = new X509Certificate2(certificate);
                accepted = lease.ValidateClientCertificate(converted, chain, errors);
            }

            if (!accepted)
            {
                connectionAdmission.RecordOperatorSecurityRejection(
                    AgentOperatorListenerRejectionReason.ClientCertificate);
            }

            return accepted;
        }
        catch
        {
            connectionAdmission.RecordOperatorSecurityRejection(
                AgentOperatorListenerRejectionReason.ClientCertificate);
            throw;
        }
    }

    private static void ConfigureListenEndpoint(
        KestrelServerOptions options,
        IPAddress? listenAddress,
        int port,
        AgentListenerPlane plane,
        long connectionLimit,
        AgentListenerConnectionAdmission connectionAdmission,
        HttpProtocols protocols) =>
        ConfigureListenEndpoint(
            options,
            listenAddress,
            port,
            plane,
            connectionLimit,
            connectionAdmission,
            endpoint => endpoint.Protocols = protocols);

    private static void ConfigureListenEndpoint(
        KestrelServerOptions options,
        IPAddress? listenAddress,
        int port,
        AgentListenerPlane plane,
        long connectionLimit,
        AgentListenerConnectionAdmission connectionAdmission,
        Action<ListenOptions> configure)
    {
        void Configure(ListenOptions endpoint)
        {
            // Register admission before TLS/HTTP middleware so excess sockets are disposed
            // without consuming handshake or request-processing resources.
            endpoint.Use(next =>
                new AgentListenerConnectionLimitMiddleware(
                    next,
                    connectionAdmission,
                    plane,
                    connectionLimit).OnConnectionAsync);
            configure(endpoint);
        }

        if (listenAddress is null)
            options.ListenAnyIP(port, Configure);
        else
            options.Listen(listenAddress, port, Configure);
    }
}

internal sealed class AgentOperatorListenerStartupValidator(
    AgentOperatorListenerOptions options,
    AgentOperatorTlsMaterialProvider materialProvider) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options.Enabled)
            materialProvider.InitializeRequired();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
