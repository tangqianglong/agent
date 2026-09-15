using System.Buffers;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Middleware;
using CodingAgent.Application.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class RequestBodyBufferAdmissionTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private const int PublicPort = 8080;
    private const int ManagementPort = 8081;
    private const int OperatorPort = 8082;
    private const int Limit = 131_072;

    [Theory]
    [InlineData(PublicPort, 64, 0)]
    [InlineData(PublicPort, 64, 65_537)]
    [InlineData(ManagementPort, 4, 0)]
    [InlineData(ManagementPort, 4, 65_537)]
    [InlineData(OperatorPort, 8, 0)]
    [InlineData(OperatorPort, 8, 65_537)]
    public async Task DownstreamRetention_IsBounded_AndCapacityRecovers(int port, int capacity, int length)
    {
        var gate = Gate();
        var entered = 0;
        using var services = Services();
        var middleware = Middleware(services, async context =>
        {
            Interlocked.Increment(ref entered);
            if (context.Items.ContainsKey("hold")) await gate.Task.WaitAsync(Deadline);
        });
        var active = new List<Task>();
        var held = new List<DefaultHttpContext>();
        try
        {
            for (var i = 0; i < capacity; i++)
            {
                var context = Context(port, length);
                context.Items["hold"] = true;
                held.Add(context);
                active.Add(middleware.InvokeAsync(context));
            }
            // Large bodies can spill asynchronously. Observe actual downstream admission, not time.
            await WaitForAsync(() => Volatile.Read(ref entered) == capacity);
            var rejected = Context(port, 1);
            await middleware.InvokeAsync(rejected).WaitAsync(Deadline);
            AssertRejected(rejected);
            Assert.Equal(capacity, entered);
            Assert.All(held, context => Assert.NotSame(context.Items["source"], context.Request.Body));
        }
        finally
        {
            gate.TrySetResult();
            await Task.WhenAll(active).WaitAsync(Deadline);
            foreach (var context in held) DisposeContext(context);
        }
        var recovered = Context(port, 1);
        await middleware.InvokeAsync(recovered).WaitAsync(Deadline);
        Assert.Equal(200, recovered.Response.StatusCode);
        Assert.Equal(capacity + 1, entered);
        Assert.Same(recovered.Items["source"], recovered.Request.Body);
        DisposeContext(recovered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreReadAdmission_DoesNotRentOrReadOverflow_AndCancellationWaitsForPhysicalRead(bool declared)
    {
        var release = Gate();
        using var cancellation = new CancellationTokenSource();
        var pool = new CountingPool();
        var entered = 0;
        var middleware = new RequestBodyLimitMiddleware(_ => { entered++; return Task.CompletedTask; },
            new AgentHttpTransportOptions(), pool);
        var sources = new List<PausedSource>();
        var active = new List<Task>();
        try
        {
            for (var i = 0; i < 64; i++)
            {
                var source = new PausedSource(release.Task);
                sources.Add(source);
                var context = Context(PublicPort, 0);
                context.Request.Body = source;
                context.RequestAborted = cancellation.Token;
                if (declared) context.Request.ContentLength = 1;
                active.Add(middleware.InvokeAsync(context));
            }
            await Task.WhenAll(sources.Select(source => source.Started.Task)).WaitAsync(Deadline);
            cancellation.Cancel();
            var rentalCount = pool.Rents;
            var rejected = Context(PublicPort, 1);
            await middleware.InvokeAsync(rejected).WaitAsync(Deadline);
            AssertRejected(rejected);
            Assert.Equal(rentalCount, pool.Rents);
            Assert.Equal(0, entered);
            Assert.All(active, task => Assert.False(task.IsCompleted));
        }
        finally
        {
            release.TrySetResult();
            foreach (var task in active)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Deadline));
            foreach (var source in sources) source.Dispose();
        }
        Assert.Equal(pool.Rents, pool.Returns);
        var recovered = Context(PublicPort, 1);
        await middleware.InvokeAsync(recovered).WaitAsync(Deadline);
        Assert.Equal(200, recovered.Response.StatusCode);
        Assert.Equal(1, entered);
        DisposeContext(recovered);
    }

    [Theory]
    [InlineData(PublicPort, 64)]
    [InlineData(ManagementPort, 4)]
    [InlineData(OperatorPort, 8)]
    public async Task DedicatedPlanes_HaveIndependentCapacity_WithFrozenLocalPortSelection(int port, int capacity)
    {
        var release = Gate();
        using var services = Services();
        var middleware = Middleware(services, context => context.Items.ContainsKey("hold")
            ? release.Task.WaitAsync(Deadline) : Task.CompletedTask);
        // Mutation after middleware construction must not redirect the resource partition.
        services.GetRequiredService<AgentManagementListenerOptions>().Port = 9091;
        services.GetRequiredService<AgentOperatorListenerOptions>().Port = 9092;
        var active = new List<Task>();
        try
        {
            for (var i = 0; i < capacity; i++)
            {
                var context = Context(port, 0);
                context.Items["hold"] = true;
                active.Add(middleware.InvokeAsync(context));
            }
            var rejected = Context(port, 1);
            rejected.Request.Host = new HostString("localhost", port == PublicPort ? ManagementPort : PublicPort);
            rejected.Request.Path = port == PublicPort ? "/health/ready" : "/api/jobs";
            await middleware.InvokeAsync(rejected).WaitAsync(Deadline);
            AssertRejected(rejected);
            foreach (var other in new[] { PublicPort, ManagementPort, OperatorPort }.Where(other => other != port))
            {
                var context = Context(other, 1);
                await middleware.InvokeAsync(context).WaitAsync(Deadline);
                Assert.Equal(200, context.Response.StatusCode);
                DisposeContext(context);
            }
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(active).WaitAsync(Deadline);
        }
    }

    [Theory]
    [InlineData("bodyless", 200)]
    [InlineData("oversized", 413)]
    [InlineData("encoding", 415)]
    public async Task EarlyPaths_KeepExistingSemanticsAtCapacity(string mode, int expectedStatus)
    {
        var release = Gate();
        var pool = new CountingPool();
        var middleware = new RequestBodyLimitMiddleware(context => context.Items.ContainsKey("hold")
            ? release.Task.WaitAsync(Deadline) : Task.CompletedTask, new AgentHttpTransportOptions(), pool);
        var active = new List<Task>();
        try
        {
            for (var i = 0; i < 64; i++)
            {
                var context = Context(PublicPort, 0);
                context.Items["hold"] = true;
                active.Add(middleware.InvokeAsync(context));
            }
            var before = pool.Rents;
            var contextToCheck = Context(PublicPort, 1);
            if (mode == "bodyless") contextToCheck.Request.Headers.Remove("Transfer-Encoding");
            if (mode == "oversized") contextToCheck.Request.ContentLength = Limit + 1;
            if (mode == "encoding") contextToCheck.Request.Headers.ContentEncoding = "gzip";
            await middleware.InvokeAsync(contextToCheck).WaitAsync(Deadline);
            Assert.Equal(expectedStatus, contextToCheck.Response.StatusCode);
            Assert.Equal(before, pool.Rents);
            Assert.Equal(0, ((MemoryStream)contextToCheck.Items["source"]!).Position);
            DisposeContext(contextToCheck);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(active).WaitAsync(Deadline);
        }
    }

    [Theory]
    [InlineData("read")]
    [InlineData("endpoint")]
    [InlineData("rent")]
    [InlineData("return")]
    public async Task Faults_DoNotLeakPermits_OrAdmitBeyondCapacity(string failure)
    {
        var release = Gate();
        var fail = true;
        var pool = new CountingPool();
        var middleware = new RequestBodyLimitMiddleware(context =>
        {
            if (fail && failure == "endpoint") throw new InjectedException();
            return context.Items.ContainsKey("hold") ? release.Task.WaitAsync(Deadline) : Task.CompletedTask;
        }, new AgentHttpTransportOptions(), pool);
        for (var i = 0; i < 65; i++)
        {
            pool.FailRent = failure == "rent";
            pool.FailReturn = failure == "return";
            var context = Context(PublicPort, 1);
            if (failure == "read") context.Request.Body = new FailingSource();
            var source = context.Request.Body;
            await Assert.ThrowsAsync<InjectedException>(() => middleware.InvokeAsync(context).WaitAsync(Deadline));
            Assert.Same(source, context.Request.Body);
            source.Dispose();
            DisposeContext(context);
        }
        fail = false;
        pool.FailRent = pool.FailReturn = false;
        var active = new List<Task>();
        try
        {
            for (var i = 0; i < 64; i++)
            {
                var context = Context(PublicPort, 0);
                context.Items["hold"] = true;
                active.Add(middleware.InvokeAsync(context));
                Assert.False(active[^1].IsCompleted);
            }
            var rejected = Context(PublicPort, 1);
            await middleware.InvokeAsync(rejected).WaitAsync(Deadline);
            AssertRejected(rejected);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(active).WaitAsync(Deadline);
        }
    }

    [Fact]
    public async Task ConcurrentAdmissions_NeverExceedCapacity()
    {
        var release = Gate();
        var allDecided = Gate();
        var admitted = 0;
        var rejected = 0;
        var decided = 0;
        var middleware = new RequestBodyLimitMiddleware(async _ =>
        {
            Interlocked.Increment(ref admitted);
            if (Interlocked.Increment(ref decided) == 128) allDecided.TrySetResult();
            await release.Task.WaitAsync(Deadline);
        }, new AgentHttpTransportOptions());
        var active = Enumerable.Range(0, 128).Select(_ => Task.Run(async () =>
        {
            var context = Context(PublicPort, 0);
            try
            {
                await middleware.InvokeAsync(context);
                if (context.Response.StatusCode == 503)
                {
                    Interlocked.Increment(ref rejected);
                    if (Interlocked.Increment(ref decided) == 128) allDecided.TrySetResult();
                }
            }
            finally { DisposeContext(context); }
        })).ToArray();
        try
        {
            await allDecided.Task.WaitAsync(Deadline);
            Assert.Equal(64, Volatile.Read(ref admitted));
            Assert.Equal(64, Volatile.Read(ref rejected));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(active).WaitAsync(Deadline);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Capacity_RemainsOwnedUntilScratchAndFrameworkReturnSettle(int blockedReturn)
    {
        var release = Gate();
        using var cleanupRelease = new ManualResetEventSlim();
        var cleanupStarted = Gate();
        var returnOrdinal = 0;
        var pool = new CountingPool
        {
            BeforeReturn = () =>
            {
                if (Interlocked.Increment(ref returnOrdinal) != blockedReturn) return;
                cleanupStarted.TrySetResult();
                if (!cleanupRelease.Wait(Deadline)) throw new TimeoutException();
            }
        };
        var middleware = new RequestBodyLimitMiddleware(context => context.Items.ContainsKey("hold")
            ? release.Task.WaitAsync(Deadline) : Task.CompletedTask, new AgentHttpTransportOptions(), pool);
        var active = new List<Task>();
        try
        {
            for (var i = 0; i < 63; i++)
            {
                var context = Context(PublicPort, 0);
                context.Items["hold"] = true;
                active.Add(middleware.InvokeAsync(context));
            }
            var settling = Context(PublicPort, 0);
            active.Add(Task.Run(() => middleware.InvokeAsync(settling)));
            await cleanupStarted.Task.WaitAsync(Deadline);
            var rejected = Context(PublicPort, 1);
            await middleware.InvokeAsync(rejected).WaitAsync(Deadline);
            AssertRejected(rejected);
            Assert.False(active[^1].IsCompleted);
        }
        finally
        {
            cleanupRelease.Set();
            release.TrySetResult();
            await Task.WhenAll(active).WaitAsync(Deadline);
        }
        Assert.Equal(pool.Rents, pool.Returns);
    }

    [Fact]
    public async Task AlreadyCancelledBody_DoesNotRentOrInvokeDownstream()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var pool = new CountingPool();
        var middleware = new RequestBodyLimitMiddleware(_ => throw new InjectedException(),
            new AgentHttpTransportOptions(), pool);
        var context = Context(PublicPort, 0);
        context.RequestAborted = cancellation.Token;
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => middleware.InvokeAsync(context));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(0, pool.Rents);
        Assert.Same(context.Items["source"], context.Request.Body);
        DisposeContext(context);
    }

    [Fact]
    public void CapacityDiagnostics_UseOnlyStableReason()
    {
        Assert.True(AgentDiagnostics.TryRecordHttpRequestBodyRejection("buffer-capacity"));
        Assert.False(AgentDiagnostics.TryRecordHttpRequestBodyRejection("buffer-capacity:private-request-data"));
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(Deadline);
        while (!predicate()) await Task.Delay(1, timeout.Token);
    }

    private static ServiceProvider Services() => new ServiceCollection()
        .AddSingleton(new AgentHttpTransportOptions())
        .AddSingleton(new AgentManagementListenerOptions { Enabled = true, Port = ManagementPort })
        .AddSingleton(new AgentOperatorListenerOptions { Enabled = true, Port = OperatorPort })
        .BuildServiceProvider();

    private static RequestBodyLimitMiddleware Middleware(IServiceProvider services, RequestDelegate next) =>
        ActivatorUtilities.CreateInstance<RequestBodyLimitMiddleware>(services, next);

    private static DefaultHttpContext Context(int port, int length)
    {
        var context = new DefaultHttpContext();
        var source = new MemoryStream(new byte[length]);
        context.Connection.LocalPort = port;
        context.Request.Headers.TransferEncoding = "chunked";
        context.Request.Body = source;
        context.Request.Path = "/api/jobs";
        context.Response.Body = new MemoryStream();
        context.Items["source"] = source;
        return context;
    }

    private static void AssertRejected(DefaultHttpContext context)
    {
        Assert.Equal(503, context.Response.StatusCode);
        Assert.Equal("1", context.Response.Headers.RetryAfter.ToString());
        Assert.Equal("application/problem+json", context.Response.ContentType);
        Assert.Same(context.Items["source"], context.Request.Body);
        Assert.Equal(0, ((MemoryStream)context.Items["source"]!).Position);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        var body = reader.ReadToEnd();
        Assert.Contains("Request body buffering is busy", body);
        Assert.DoesNotContain("private-request-data", body);
        DisposeContext(context);
    }

    private static void DisposeContext(DefaultHttpContext context)
    {
        ((Stream)context.Items["source"]!).Dispose();
        context.Response.Body.Dispose();
    }

    private sealed class InjectedException : Exception;

    private sealed class FailingSource : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new InjectedException());
    }

    private sealed class PausedSource(Task release) : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = Gate();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await release.WaitAsync(Deadline); // Deliberately ignore cancellation until physical EOF.
            return 0;
        }
    }

    private sealed class CountingPool : ArrayPool<byte>
    {
        internal int Rents;
        internal int Returns;
        internal Action? BeforeReturn;
        internal bool FailRent;
        internal bool FailReturn;
        public override byte[] Rent(int minimumLength)
        {
            if (FailRent) throw new InjectedException();
            Interlocked.Increment(ref Rents);
            return new byte[minimumLength];
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.All(array, value => Assert.Equal(0, value));
            BeforeReturn?.Invoke();
            Interlocked.Increment(ref Returns);
            if (FailReturn) throw new InjectedException();
        }
    }
}
