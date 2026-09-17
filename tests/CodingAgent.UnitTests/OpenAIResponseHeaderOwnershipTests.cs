using System.Net;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIResponseHeaderOwnershipTests
{
    [Theory]
    [InlineData("invalid-operation", false, false)]
    [InlineData("invalid-operation", false, true)]
    [InlineData("invalid-operation", true, false)]
    [InlineData("invalid-operation", true, true)]
    [InlineData("io", false, false)]
    [InlineData("io", false, true)]
    [InlineData("io", true, false)]
    [InlineData("io", true, true)]
    [InlineData("cancelled", false, false)]
    [InlineData("cancelled", false, true)]
    [InlineData("cancelled", true, false)]
    [InlineData("cancelled", true, true)]
    public async Task HeaderFailure_DisposesReceivedResponseWithoutMaskingCause(
        string failureKind,
        bool throwOnDispose,
        bool occupyBudget)
    {
        Exception failure = failureKind switch
        {
            "invalid-operation" => new InvalidOperationException("header calculation failed"),
            "io" => new IOException("header calculation failed"),
            "cancelled" => new OperationCanceledException("header calculation failed"),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind))
        };
        var content = new ProbeContent("computed", failure, throwOnDispose);
        var received = new ProbeResponse(content);
        var budget = CreateBudget();
        using var holder = occupyBudget ? await budget.AcquireAsync(8, CancellationToken.None) : null;
        using var invoker = CreateInvoker(received, budget);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://provider.example/v1/chat/completions");
        try
        {
            var observed = await Record.ExceptionAsync(() => invoker.SendAsync(request, CancellationToken.None));

            Assert.Same(failure, observed);
            Assert.Equal(1, content.ComputeCount);
            Assert.Equal(0, content.SerializeCount);
            Assert.Equal(occupyBudget ? 8 : 0, budget.ReservedBytes);
            Assert.Equal(0, budget.WaitingCount);
            Assert.Equal(1, received.DisposeCount);
            Assert.Equal(1, content.DisposeCount);
        }
        finally
        {
            CleanupIfStillOwned(received);
        }
        holder?.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
        using var recovery = await budget.AcquireAsync(8, CancellationToken.None);
        Assert.Equal(8, recovery.ReservedBytes);
    }

    [Theory]
    [InlineData("declared")]
    [InlineData("computed")]
    [InlineData("unknown")]
    public async Task Healthy_TransfersResponseAndRetainsFullBudgetUntilDisposal(string lengthKind)
    {
        var content = new ProbeContent(lengthKind);
        content.Headers.TryAddWithoutValidation("X-Provider-Trace", "safe-test-trace");
        var received = new ProbeResponse(content);
        var budget = CreateBudget();
        using var invoker = CreateInvoker(received, budget);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://provider.example/v1/chat/completions");
        try
        {
            using (var returned = await invoker.SendAsync(request, CancellationToken.None))
            {
                Assert.Same(received, returned);
                Assert.IsType<OpenAIResponseBodyLimitContent>(returned.Content);
                Assert.Equal(0, received.DisposeCount);
                Assert.Equal(0, content.DisposeCount);
                Assert.Equal(8, budget.ReservedBytes);
                Assert.Equal(0, budget.WaitingCount);
                Assert.Equal("safe-test-trace", Assert.Single(returned.Content.Headers.GetValues("X-Provider-Trace")));
                Assert.Equal(content.Payload, await returned.Content.ReadAsByteArrayAsync());
                Assert.Equal(8, budget.ReservedBytes);
            }
            Assert.Equal(1, received.DisposeCount);
            Assert.Equal(1, content.DisposeCount);
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            CleanupIfStillOwned(received);
        }
    }

    [Theory]
    [InlineData("declared", false)]
    [InlineData("declared", true)]
    [InlineData("computed", false)]
    [InlineData("computed", true)]
    public async Task Healthy_OversizeRejectionDisposesExactlyOnceBeforeAdmission(
        string lengthKind,
        bool throwOnDispose)
    {
        var content = new ProbeContent(lengthKind, throwOnDispose: throwOnDispose, payloadBytes: 9);
        var received = new ProbeResponse(content);
        var budget = CreateBudget();
        using var holder = await budget.AcquireAsync(8, CancellationToken.None);
        using var invoker = CreateInvoker(received, budget);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://provider.example/v1/chat/completions");
        try
        {
            var failure = await Assert.ThrowsAsync<OpenAIResponseBodyLimitExceededException>(() =>
                invoker.SendAsync(request, CancellationToken.None));

            Assert.Equal(8, failure.MaximumBytes);
            Assert.Equal(9, failure.ObservedBytes);
            Assert.Equal(0, content.SerializeCount);
            Assert.Equal(1, received.DisposeCount);
            Assert.Equal(1, content.DisposeCount);
            Assert.Equal(8, budget.ReservedBytes);
            Assert.Equal(0, budget.WaitingCount);
        }
        finally
        {
            CleanupIfStillOwned(received);
        }
    }

    private static OpenAIResponseBufferBudget CreateBudget() => new(8, 1, TimeSpan.FromSeconds(5));

    private static HttpMessageInvoker CreateInvoker(ProbeResponse response, OpenAIResponseBufferBudget budget) =>
        new(new OpenAIResponseBodyLimitHandler(new ResponseHandler(response), 8, budget));

    private static void CleanupIfStillOwned(ProbeResponse response)
    {
        if (response.DisposeCount != 0)
            return;
        try
        {
            response.Dispose();
        }
        catch (InvalidOperationException)
        {
            // Even pristine RED must clean up the deliberately hostile test response.
        }
    }

    private sealed class ResponseHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(response);
    }

    private sealed class ProbeResponse : HttpResponseMessage
    {
        public ProbeResponse(HttpContent content) : base(HttpStatusCode.OK) => Content = content;

        public int DisposeCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                DisposeCount++;
            base.Dispose(disposing);
        }
    }

    private sealed class ProbeContent : HttpContent
    {
        private readonly string _lengthKind;
        private readonly Exception? _headerFailure;
        private readonly bool _throwOnDispose;

        public ProbeContent(
            string lengthKind,
            Exception? headerFailure = null,
            bool throwOnDispose = false,
            int payloadBytes = 4)
        {
            _lengthKind = lengthKind;
            _headerFailure = headerFailure;
            _throwOnDispose = throwOnDispose;
            Payload = Enumerable.Repeat((byte)'x', payloadBytes).ToArray();
            if (lengthKind == "declared")
                Headers.ContentLength = payloadBytes;
        }

        public byte[] Payload { get; }
        public int ComputeCount { get; private set; }
        public int SerializeCount { get; private set; }
        public int DisposeCount { get; private set; }

        protected override bool TryComputeLength(out long length)
        {
            ComputeCount++;
            if (_headerFailure is not null)
                throw _headerFailure;
            length = Payload.Length;
            return _lengthKind != "unknown";
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            SerializeCount++;
            return stream.WriteAsync(Payload).AsTask();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                DisposeCount++;
            base.Dispose(disposing);
            if (disposing && _throwOnDispose)
                throw new InvalidOperationException("cleanup failed after disposing content");
        }
    }
}
