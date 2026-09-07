using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CodingAgent.IntegrationTests;

public sealed class SseDisconnectTestClientTests
{
    [Fact]
    public void Handler_DisablesResponseDrainingForExplicitDisconnectTests()
    {
        using var handler = SseDisconnectTestClient.CreateHandler();
        Assert.Equal(TimeSpan.Zero, handler.ResponseDrainTimeout);
    }

    [Theory]
    [InlineData(nameof(AgentJobEventStreamConcurrencyTests.CapacityRejection_HostileMetricObserverCannotDelayHttpResponseOrPermitRecovery), "client")]
    [InlineData(nameof(AgentJobEventStreamConcurrencyTests.Finalization_HostileMetricObserverCannotRetainPermitOrDelayTerminalResponse), "client")]
    [InlineData(nameof(AgentJobEventStreamConcurrencyTests.Finalization_HostileMetricObserverCannotRetainPermitOrDelayTerminalResponse), "followupClient")]
    public void HostileObserverTests_UseExplicitDisconnectClientForEveryStream(string methodName, string variableName)
    {
        var path = RepositoryTestPaths.GetRepositoryFile(
            "tests", "CodingAgent.IntegrationTests", "AgentJobEventStreamConcurrencyTests.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var method = Assert.Single(root.DescendantNodes().OfType<MethodDeclarationSyntax>(),
            candidate => candidate.Identifier.ValueText == methodName);
        var variable = Assert.Single(method.DescendantNodes().OfType<VariableDeclaratorSyntax>(),
            candidate => candidate.Identifier.ValueText == variableName);
        Assert.Equal("SseDisconnectTestClient.Create(bootstrapClient.BaseAddress!)", variable.Initializer?.Value.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposingUnfinishedResponse_ClosesPeerTransportWithoutDisposingClient(bool consumePrefix)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = SseDisconnectTestClient.Create(new Uri($"http://127.0.0.1:{endpoint.Port}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/events");
        var opening = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        using var peerStream = peer.GetStream();
        await ReadRequestHeadersAsync(peerStream, timeout.Token);
        await peerStream.WriteAsync(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nx\n\n\r\n"u8.ToArray(),
            timeout.Token);
        using var response = await opening;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        if (consumePrefix)
        {
            var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            var prefix = new byte[3];
            await body.ReadExactlyAsync(prefix, timeout.Token);
            Assert.Equal("x\n\n", Encoding.ASCII.GetString(prefix));
        }

        // The server never ends the chunked response. EOF/reset must come from
        // response disposal, not client disposal or cancellation of the request.
        response.Dispose();
        try
        {
            Assert.Equal(0, await peerStream.ReadAsync(new byte[1], timeout.Token));
        }
        catch (IOException exception) when (exception.InnerException is SocketException
        { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
        {
            // Either FIN or reset is a valid peer-observed disconnect.
        }
        Assert.False(timeout.IsCancellationRequested);

        // Keep the client alive and prove ordinary requests remain usable after
        // disposing the SSE response. This is not a client-wide shutdown test.
        var followup = client.GetAsync("/health", timeout.Token);
        using var nextPeer = await listener.AcceptTcpClientAsync(timeout.Token);
        using var nextStream = nextPeer.GetStream();
        await ReadRequestHeadersAsync(nextStream, timeout.Token);
        await nextStream.WriteAsync(
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray(), timeout.Token);
        using var followupResponse = await followup;
        Assert.Equal(HttpStatusCode.OK, followupResponse.StatusCode);
        Assert.Equal("OK", await followupResponse.Content.ReadAsStringAsync(timeout.Token));
    }

    private static async Task ReadRequestHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        for (var count = 0; count < 64; count++)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            Assert.NotNull(line);
            if (line.Length == 0)
                return;
        }
        Assert.Fail("Loopback request headers exceeded the test bound.");
    }
}
