using System.Net;
using System.Net.Sockets;
using System.Text;
using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace CodingAgent.IntegrationTests;

public sealed class KestrelHttp1LineTerminatorTests
{
    [Fact]
    public void StartupPolicy_FreezesStrictHttp1CrLfSwitch()
    {
        AgentKestrelAppContextPolicy.Apply();

        Assert.True(AppContext.TryGetSwitch(
            AgentKestrelAppContextPolicy.DisableHttp1LineFeedTerminatorsSwitchName,
            out var isEnabled));
        Assert.True(isEnabled);
    }

    [Theory]
    [InlineData("request-line")]
    [InlineData("header-line")]
    public async Task RealKestrel_AcceptsCrLfAndRejectsBareLf(string malformedComponent)
    {
        using var factory = new TestWebApplicationFactory();
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = factory.CreateClient();
        var endpoint = Assert.IsType<Uri>(client.BaseAddress);

        var validResponse = await SendRawRequestAsync(
            endpoint,
            $"GET /health/live HTTP/1.1\r\nHost: {endpoint.Host}\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", validResponse, StringComparison.Ordinal);

        var invalidRequest = malformedComponent switch
        {
            "request-line" =>
                $"GET /health/live HTTP/1.1\nHost: {endpoint.Host}\r\nConnection: close\r\n\r\n",
            "header-line" =>
                $"GET /health/live HTTP/1.1\r\nHost: {endpoint.Host}\nConnection: close\r\n\r\n",
            _ => throw new ArgumentOutOfRangeException(nameof(malformedComponent))
        };

        var invalidResponse = await SendRawRequestAsync(endpoint, invalidRequest);

        Assert.DoesNotContain("HTTP/1.1 200", invalidResponse, StringComparison.Ordinal);
        if (invalidResponse.Length > 0)
            Assert.StartsWith("HTTP/1.1 400", invalidResponse, StringComparison.Ordinal);
    }

    private static async Task<string> SendRawRequestAsync(Uri endpoint, string request)
    {
        using var connection = new TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var stream = connection.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        return await ReadUntilPeerTerminatesAsync(stream, TimeSpan.FromSeconds(5));
    }

    private static async Task<string> ReadUntilPeerTerminatesAsync(NetworkStream stream, TimeSpan timeout)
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

        Assert.True(output.Length <= 64 * 1024, "Kestrel response exceeded the bounded test capture.");
        return Encoding.ASCII.GetString(output.ToArray());
    }
}
