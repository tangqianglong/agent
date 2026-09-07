namespace CodingAgent.IntegrationTests;

// Response disposal in disconnect tests must close an unfinished HTTP/1 SSE
// response, rather than waiting for a drain timer before notifying the server.
internal static class SseDisconnectTestClient
{
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        ResponseDrainTimeout = TimeSpan.Zero
    };

    internal static HttpClient Create(Uri baseAddress) => new(CreateHandler())
    {
        BaseAddress = baseAddress
    };
}
