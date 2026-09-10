using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogFreshnessTests
{
    [Theory]
    [InlineData(-24)]
    [InlineData(0)]
    [InlineData(24)]
    public async Task UtcJump_DoesNotExpireCatalogBeforeElapsedTtl(int jumpHours)
    {
        var clock = new IndependentClock();
        var handler = new Handler(_ => Task.FromResult(Response()));
        using var catalog = Create(handler, clock);
        var first = await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);

        clock.JumpUtc(TimeSpan.FromHours(jumpHours));
        clock.AdvanceElapsed(TimeSpan.FromSeconds(299));
        var cached = await catalog.GetModelsAsync(CancellationToken.None);

        Assert.Same(first, cached);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(-24)]
    [InlineData(0)]
    [InlineData(24)]
    public async Task ElapsedTtl_ExpiresCatalogDespiteUtcJumpOrFrozenUtc(int jumpHours)
    {
        var clock = new IndependentClock();
        var handler = new Handler(_ => Task.FromResult(Response()));
        using var catalog = Create(handler, clock);
        var first = await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);

        clock.JumpUtc(TimeSpan.FromHours(jumpHours));
        clock.AdvanceElapsed(TimeSpan.FromSeconds(300));
        var refreshed = await catalog.GetModelsAsync(CancellationToken.None);

        Assert.NotSame(first, refreshed);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(clock.GetUtcNow(), refreshed.RetrievedAt);
        Assert.Equal(first.RetrievedAt.AddHours(jumpHours), refreshed.RetrievedAt);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    [InlineData(86_400)]
    public async Task ConfiguredTtl_ExpiresAtExactBoundary_NotOneTimestampTickEarlier(int ttlSeconds)
    {
        // Frequency intentionally differs from TimeSpan ticks and the host Stopwatch.
        var clock = new IndependentClock();
        var handler = new Handler(_ => Task.FromResult(Response()));
        using var catalog = Create(handler, clock, ttlSeconds);
        var first = await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);

        clock.AdvanceElapsed(TimeSpan.FromSeconds(ttlSeconds) - TimeSpan.FromMilliseconds(1));
        clock.JumpUtc(TimeSpan.FromSeconds(ttlSeconds) - TimeSpan.FromMilliseconds(1));
        Assert.Same(first, await catalog.GetModelsAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls);

        clock.AdvanceElapsed(TimeSpan.FromMilliseconds(1));
        clock.JumpUtc(TimeSpan.FromMilliseconds(1));
        Assert.NotSame(first, await catalog.GetModelsAsync(CancellationToken.None));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CacheHit_DoesNotSlideTheOriginalTtl()
    {
        var clock = new IndependentClock();
        var handler = new Handler(_ => Task.FromResult(Response()));
        using var catalog = Create(handler, clock);
        var first = await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);

        for (var hit = 0; hit < 2; hit++)
        {
            clock.AdvanceElapsed(TimeSpan.FromSeconds(100));
            Assert.Same(first, await catalog.GetModelsAsync(CancellationToken.None));
        }
        clock.AdvanceElapsed(TimeSpan.FromSeconds(100));
        Assert.NotSame(first, await catalog.GetModelsAsync(CancellationToken.None));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CacheAge_StartsAtSuccessfulPublication_NotConstructionOrRequestStart()
    {
        var clock = new IndependentClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async call =>
        {
            if (call == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return Response();
        });
        using var catalog = Create(handler, clock);
        clock.AdvanceElapsed(TimeSpan.FromHours(1));
        clock.JumpUtc(TimeSpan.FromHours(1));
        var request = catalog.GetModelsAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.AdvanceElapsed(TimeSpan.FromHours(1));
            clock.JumpUtc(TimeSpan.FromHours(1));
            release.TrySetResult();
            var first = await request.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(clock.GetUtcNow(), first.RetrievedAt);
            await WaitForSettlementAsync(catalog);

            clock.AdvanceElapsed(TimeSpan.FromSeconds(299));
            clock.JumpUtc(TimeSpan.FromSeconds(299));
            Assert.Same(first, await catalog.GetModelsAsync(CancellationToken.None));
            clock.AdvanceElapsed(TimeSpan.FromSeconds(1));
            clock.JumpUtc(TimeSpan.FromSeconds(1));
            Assert.NotSame(first, await catalog.GetModelsAsync(CancellationToken.None));
            Assert.Equal(2, handler.Calls);
        }
        finally
        {
            release.TrySetResult();
            await request.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedExpiredRefresh_DoesNotServeStaleOrRenewTtl_AndCanRecover(bool malformed)
    {
        var clock = new IndependentClock();
        var handler = new Handler(call => Task.FromResult(call != 2
            ? Response()
            : malformed ? Response("{\"data\":null}") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var catalog = Create(handler, clock);
        var first = await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);
        clock.AdvanceElapsed(TimeSpan.FromSeconds(300));
        clock.JumpUtc(TimeSpan.FromHours(-24));

        if (malformed)
            await Assert.ThrowsAsync<InvalidDataException>(() => catalog.GetModelsAsync(CancellationToken.None));
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => catalog.GetModelsAsync(CancellationToken.None));
        await WaitForSettlementAsync(catalog);
        var recovered = await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);
        Assert.NotSame(first, recovered);
        Assert.Equal(3, handler.Calls);

        clock.AdvanceElapsed(TimeSpan.FromSeconds(299));
        Assert.Same(recovered, await catalog.GetModelsAsync(CancellationToken.None));
        clock.AdvanceElapsed(TimeSpan.FromSeconds(1));
        Assert.NotSame(recovered, await catalog.GetModelsAsync(CancellationToken.None));
        Assert.Equal(4, handler.Calls);
    }

    [Fact]
    public async Task ExpiredCatalog_UsesOneRefresh_CallerCancellationDoesNotCancelOtherWaiters()
    {
        var clock = new IndependentClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async call =>
        {
            if (call == 2)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return Response();
        });
        using var catalog = Create(handler, clock);
        var seed = await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);
        clock.AdvanceElapsed(TimeSpan.FromSeconds(300));
        using var caller = new CancellationTokenSource();
        var canceled = catalog.GetModelsAsync(caller.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var waiters = Enumerable.Range(0, 12)
                .Select(_ => catalog.GetModelsAsync(CancellationToken.None)).ToArray();
            caller.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            Assert.Equal(caller.Token, error.CancellationToken);
            Assert.All(waiters, waiter => Assert.False(waiter.IsCompleted));
            Assert.Equal(2, handler.Calls);

            release.TrySetResult();
            var results = await Task.WhenAll(waiters).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(results, result => Assert.Same(results[0], result));
            Assert.NotSame(seed, results[0]);
            Assert.Equal(2, handler.Calls);
        }
        finally
        {
            release.TrySetResult();
            try { await canceled.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledCaller_IsRejectedBeforeFreshOrExpiredCacheRead(bool expired)
    {
        var clock = new IndependentClock();
        var handler = new Handler(_ => Task.FromResult(Response()));
        using var catalog = Create(handler, clock);
        await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);
        if (expired)
            clock.AdvanceElapsed(TimeSpan.FromSeconds(300));
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.GetModelsAsync(caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposedCatalog_DoesNotServeFreshOrExpiredCache(bool expired)
    {
        var clock = new IndependentClock();
        var handler = new Handler(_ => Task.FromResult(Response()));
        using var catalog = Create(handler, clock);
        await catalog.GetModelsAsync(CancellationToken.None);
        await WaitForSettlementAsync(catalog);
        if (expired)
            clock.AdvanceElapsed(TimeSpan.FromSeconds(300));
        catalog.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => catalog.GetModelsAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    private static OpenAIModelCatalogService Create(HttpMessageHandler handler, TimeProvider clock, int ttlSeconds = 300) =>
        new(new OpenAIOptions
        {
            Endpoint = "https://provider.example/v1", ApiKey = "synthetic-freshness-key",
            ModelId = "gpt-5.5", ModelCatalogCacheSeconds = ttlSeconds
        }, handler, NullLogger<OpenAIModelCatalogService>.Instance, timeProvider: clock);

    private static HttpResponseMessage Response(string payload = "{\"data\":[{\"id\":\"gpt-5.5\"}]}") => new(HttpStatusCode.OK)
    {
        Content = new StringContent(payload, Encoding.UTF8, "application/json")
    };

    private static async Task WaitForSettlementAsync(OpenAIModelCatalogService catalog)
    {
        // Only observe the existing detached cleanup barrier; never mutate production state.
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var sync = typeof(OpenAIModelCatalogService).GetField("_refreshSync", flags)!.GetValue(catalog)!;
        var operation = typeof(OpenAIModelCatalogService).GetField("_refreshOperation", flags)!;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            lock (sync)
            {
                if (operation.GetValue(catalog) is null)
                    return;
            }
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5), "Refresh cleanup did not settle.");
            await Task.Delay(1);
        }
    }

    private sealed class Handler(Func<int, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(Interlocked.Increment(ref _calls));
    }

    private sealed class IndependentClock : TimeProvider
    {
        private long _utcTicks = new DateTimeOffset(2026, 9, 10, 0, 0, 0, TimeSpan.Zero).Ticks;
        private long _timestamp = 123_456_789;
        public override long TimestampFrequency => 1_000;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void JumpUtc(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
        public void AdvanceElapsed(TimeSpan delta) => Interlocked.Add(ref _timestamp,
            checked(delta.Ticks * TimestampFrequency / TimeSpan.TicksPerSecond));
    }
}
