using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class ReadinessDeadlineExecutionContextTests
{
    private static readonly AsyncLocal<string?> RequestContext = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimerCreation_DoesNotCaptureRequestContextOrAlterCallerFlow(bool alreadySuppressed)
    {
        RequestContext.Value = "request-context-marker";
        var clock = new ContextClock();
        var runner = new ContextRunner();
        using var coordinator = new AgentReadinessCoordinator(runner,
            new AgentReadinessOptions { HardDeadlineSeconds = 6, MaximumConcurrentWaiters = 4 },
            clock, NullLogger<AgentReadinessCoordinator>.Instance, new Lifetime());
        try
        {
            Task<HealthReport> request;
            if (alreadySuppressed)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    request = coordinator.CheckAsync();
                    Assert.True(ExecutionContext.IsFlowSuppressed());
                    Assert.Equal("request-context-marker", RequestContext.Value);
                }
            }
            else
            {
                request = coordinator.CheckAsync();
                Assert.False(ExecutionContext.IsFlowSuppressed());
                Assert.Equal("request-context-marker", RequestContext.Value);
            }
            Assert.Equal(HealthStatus.Healthy, (await request.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (coordinator.ExecutionInFlight) await Task.Delay(1, timeout.Token);
            Assert.Equal(1, clock.Created);
            Assert.True(clock.FlowWasSuppressed);
            Assert.True(clock.CaptureWasNull);
            Assert.Equal(1, clock.Disposed);
            Assert.False(ExecutionContext.IsFlowSuppressed());
            Assert.Equal(alreadySuppressed ? null : "request-context-marker", runner.SeenContext);
        }
        finally { RequestContext.Value = null; }
    }

    private sealed class ContextClock : TimeProvider
    {
        private int _disposed;
        public int Created { get; private set; }
        public int Disposed => Volatile.Read(ref _disposed);
        public bool FlowWasSuppressed { get; private set; }
        public bool CaptureWasNull { get; private set; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Created++;
            FlowWasSuppressed = ExecutionContext.IsFlowSuppressed();
            CaptureWasNull = ExecutionContext.Capture() is null;
            return new OwnedTimer(this);
        }
        private sealed class OwnedTimer(ContextClock owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Increment(ref owner._disposed);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class ContextRunner : IAgentReadinessCheckRunner
    {
        public string? SeenContext { get; private set; }
        public Task<HealthReport> CheckAsync(CancellationToken cancellationToken)
        {
            SeenContext = RequestContext.Value;
            return Task.FromResult(new HealthReport(new Dictionary<string, HealthReportEntry>(), HealthStatus.Healthy, TimeSpan.Zero));
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
