using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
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

public sealed class ListenerConnectionIsolationTests
{
    [Fact]
    public async Task RealKestrel_PublicSaturationPreservesManagementCapacityAndEachPlaneRecovers()
    {
        var publicPort = ReserveLoopbackPort();
        var managementPort = ReserveDistinctLoopbackPort(publicPort);
        var managementOptions = new AgentManagementListenerOptions
        {
            Enabled = true,
            PublicPort = publicPort,
            Port = managementPort
        };
        var operatorOptions = new AgentOperatorListenerOptions();
        var transportOptions = new AgentHttpTransportOptions
        {
            MaxConcurrentConnections = 1,
            ManagementMaxConcurrentConnections = 1,
            OperatorMaxConcurrentConnections = 1
        };
        using var rotationMetrics = new AgentOperatorTlsRotationMetrics();
        using var admission = new AgentListenerConnectionAdmission();
        using var materialProvider = new AgentOperatorTlsMaterialProvider(
            operatorOptions,
            TimeProvider.System,
            rotationMetrics,
            NullLogger<AgentOperatorTlsMaterialProvider>.Instance);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing"
        });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(managementOptions);
        builder.Services.AddSingleton(operatorOptions);
        builder.WebHost.UseKestrel(options =>
        {
            options.Limits.MaxConcurrentConnections = null;
            AgentOperatorKestrelOptionsSetup.ConfigureEndpoints(
                options,
                managementOptions,
                operatorOptions,
                transportOptions,
                materialProvider,
                admission,
                includeOperatorListener: false,
                listenAddress: IPAddress.Loopback);
        });

        await using var application = builder.Build();
        application.UseMiddleware<AgentOperatorListenerIsolationMiddleware>();
        application.MapGet("/api/public/probe", () => Results.Text("public"));
        application.MapGet("/health/live", () => Results.Text("healthy"));
        await application.StartAsync();

        using var heldPublic = await OpenPartialRequestAsync(publicPort, "/api/public/probe");
        await WaitUntilAsync(
            () => admission.GetActive(AgentListenerPlane.Public) == 1,
            TimeSpan.FromSeconds(3));

        var rejectedPublic = await SendCloseRequestAsync(publicPort, "/api/public/probe");
        Assert.Empty(rejectedPublic);
        Assert.Equal(
            "healthy",
            ExtractBody(await SendCloseRequestAsync(managementPort, "/health/live")));

        using var heldManagement = await OpenPartialRequestAsync(managementPort, "/health/live");
        await WaitUntilAsync(
            () => admission.GetActive(AgentListenerPlane.Management) == 1,
            TimeSpan.FromSeconds(3));
        var rejectedManagement = await SendCloseRequestAsync(managementPort, "/health/live");
        Assert.Empty(rejectedManagement);

        heldManagement.Dispose();
        heldPublic.Dispose();
        await WaitUntilAsync(
            () => admission.GetActive(AgentListenerPlane.Public) == 0 &&
                  admission.GetActive(AgentListenerPlane.Management) == 0,
            TimeSpan.FromSeconds(3));

        Assert.Equal(
            "public",
            ExtractBody(await SendCloseRequestAsync(publicPort, "/api/public/probe")));
        Assert.Equal(
            "healthy",
            ExtractBody(await SendCloseRequestAsync(managementPort, "/health/live")));
    }

    [Fact]
    public void AdmissionMetrics_UseOnlyFixedPlaneAndOutcomeDimensions()
    {
        using var admission = new AgentListenerConnectionAdmission();
        var measurements = new ConcurrentBag<MeasurementRecord>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (ReferenceEquals(instrument.Meter, admission.TelemetryMeter))
                    meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            var tagValues = tags.ToArray().ToDictionary(
                pair => pair.Key,
                pair => pair.Value?.ToString(),
                StringComparer.Ordinal);
            measurements.Add(new MeasurementRecord(instrument.Name, measurement, tagValues));
        });
        listener.Start();

        Assert.True(admission.TryAcquire(AgentListenerPlane.Public, 1, out var lease));
        Assert.False(admission.TryAcquire(AgentListenerPlane.Public, 1, out _));
        Assert.True(admission.TryAcquire(AgentListenerPlane.Operator, 1, out var operatorLease));
        Assert.False(admission.TryAcquire(AgentListenerPlane.Operator, 1, out _));
        listener.RecordObservableInstruments();
        lease!.Dispose();
        operatorLease!.Dispose();

        Assert.Contains(measurements, item =>
            item.Name == AgentListenerConnectionAdmission.AdmissionMetricName &&
            item.Tags.GetValueOrDefault("plane") == "public" &&
            item.Tags.GetValueOrDefault("outcome") == "accepted");
        Assert.Contains(measurements, item =>
            item.Name == AgentListenerConnectionAdmission.AdmissionMetricName &&
            item.Tags.GetValueOrDefault("plane") == "public" &&
            item.Tags.GetValueOrDefault("outcome") == "rejected");
        Assert.Contains(measurements, item =>
            item.Name == AgentListenerConnectionAdmission.ActiveMetricName &&
            item.Tags.GetValueOrDefault("plane") == "public" &&
            item.Value == 1);
        Assert.All(
            measurements.Where(item => item.Name == AgentListenerConnectionAdmission.AdmissionMetricName),
            item => Assert.Equal(new[] { "outcome", "plane" }, item.Tags.Keys.Order().ToArray()));
        Assert.Contains(measurements, item =>
            item.Name == AgentListenerConnectionAdmission.OperatorSecurityRejectionMetricName &&
            item.Tags.GetValueOrDefault("reason") ==
                AgentListenerConnectionAdmission.OperatorConnectionLimitReason);
        Assert.All(
            measurements.Where(item =>
                item.Name == AgentListenerConnectionAdmission.OperatorSecurityRejectionMetricName),
            item => Assert.Equal(new[] { "reason" }, item.Tags.Keys.Order().ToArray()));
    }

    [Fact]
    public void OperatorSecurityRejectionMetricListenerFailureCannotChangeAdmissionDecision()
    {
        using var admission = new AgentListenerConnectionAdmission();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (ReferenceEquals(instrument.Meter, admission.TelemetryMeter) &&
                    instrument.Name == AgentListenerConnectionAdmission.OperatorSecurityRejectionMetricName)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated operator rejection metric listener failure"));
        listener.Start();

        Assert.True(admission.TryAcquire(AgentListenerPlane.Operator, 1, out var lease));
        Assert.False(admission.TryAcquire(AgentListenerPlane.Operator, 1, out _));
        lease!.Dispose();
        Assert.Equal(0, admission.GetActive(AgentListenerPlane.Operator));
    }

    private static async Task<TcpClient> OpenPartialRequestAsync(int port, string path)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, CancellationToken.None);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"GET {path} HTTP/1.1\r\nHost: localhost"));
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<string> SendCloseRequestAsync(int port, string path)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, CancellationToken.None);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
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

        Assert.True(output.Length <= 64 * 1024);
        return Encoding.ASCII.GetString(output.ToArray());
    }

    private static string ExtractBody(string response)
    {
        Assert.StartsWith("HTTP/1.1 200", response, StringComparison.Ordinal);
        var separator = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(separator >= 0);
        return response[(separator + 4)..];
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("Listener connection count did not reach the expected state.");
            await Task.Delay(20);
        }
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

    private sealed record MeasurementRecord(
        string Name,
        long Value,
        IReadOnlyDictionary<string, string?> Tags);
}
