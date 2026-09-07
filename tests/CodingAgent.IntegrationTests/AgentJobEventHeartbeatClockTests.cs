using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Controllers;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Security;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(JobEventStreamMetricsCollection.Name)]
public sealed class AgentJobEventHeartbeatClockTests
{
    private const string Heartbeat = ": heartbeat\n\n";
    private static readonly DateTimeOffset EventTime = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Theory]
    [InlineData(0L, -86400, 0)]
    [InlineData(99_999_999L, -86400, 0)]
    [InlineData(100_000_000L, -86400, 0)]
    [InlineData(100_000_001L, -86400, 1)]
    [InlineData(0L, 0, 0)]
    [InlineData(99_999_999L, 0, 0)]
    [InlineData(100_000_000L, 0, 0)]
    [InlineData(100_000_001L, 0, 1)]
    [InlineData(0L, 86400, 0)]
    [InlineData(99_999_999L, 86400, 0)]
    [InlineData(100_000_000L, 86400, 0)]
    [InlineData(100_000_001L, 86400, 1)]
    public async Task Events_HeartbeatUsesElapsedTime_NotWallClock(
        long elapsedTicks, int wallDeltaSeconds, int expectedHeartbeats)
    {
        var result = await RunAsync([
            new Step(TimeSpan.FromTicks(elapsedTicks), TimeSpan.FromSeconds(wallDeltaSeconds)),
            Stop()
        ]);

        Assert.Equal(expectedHeartbeats == 0 ? "" : Heartbeat, result.Body);
        Assert.Equal([0, expectedHeartbeats], result.HeartbeatsBeforePages);
        Assert.Equal([0L, 0L], result.Cursors);
    }

    [Theory]
    [InlineData(1_000L)]
    [InlineData(10_000_000L)]
    [InlineData(1_000_000_000L)]
    public async Task Events_HonorsProviderTimestampFrequency_AndNonzeroOrigin(long frequency)
    {
        var result = await RunAsync([
            new Step(TimeSpan.FromSeconds(11), TimeSpan.FromDays(-1)),
            Stop()
        ], new IndependentClock(frequency));

        Assert.Equal(Heartbeat, result.Body);
        Assert.Equal([0, 1], result.HeartbeatsBeforePages);
    }

    [Fact]
    public async Task Events_HeartbeatFlushRestartsIdleInterval_AcrossOppositeClockSteps()
    {
        var result = await RunAsync([
            new Step(TimeSpan.FromSeconds(11), TimeSpan.FromDays(-1)),
            new Step(TimeSpan.FromSeconds(9), TimeSpan.FromDays(2)),
            new Step(TimeSpan.FromSeconds(2), TimeSpan.FromDays(-2)),
            Stop()
        ]);

        Assert.Equal(Heartbeat + Heartbeat, result.Body);
        Assert.Equal([0, 1, 1, 2], result.HeartbeatsBeforePages);
        Assert.Equal([0L, 0L, 0L, 0L], result.Cursors);
    }

    [Fact]
    public async Task Events_EventFlushRestartsIdleInterval_WithoutChangingEventOrCursor()
    {
        var result = await RunAsync([
            new Step(TimeSpan.FromSeconds(9), TimeSpan.Zero),
            new Step(TimeSpan.FromSeconds(2), TimeSpan.Zero, EmitEvent: true),
            new Step(TimeSpan.FromSeconds(9), TimeSpan.Zero),
            new Step(TimeSpan.FromSeconds(2), TimeSpan.Zero),
            Stop()
        ]);

        Assert.Equal([0, 0, 0, 0, 1], result.HeartbeatsBeforePages);
        Assert.Equal([0L, 0L, 1L, 1L, 1L], result.Cursors);
        Assert.StartsWith("id: 1\nevent: progress\ndata: ", result.Body);
        Assert.EndsWith("\n\n" + Heartbeat, result.Body);
        var data = Assert.Single(result.Body.Split('\n'), line => line.StartsWith("data: ", StringComparison.Ordinal));
        using var json = JsonDocument.Parse(data[6..]);
        Assert.Equal(1, json.RootElement.GetProperty("sequence").GetInt64());
        Assert.Equal(EventTime, json.RootElement.GetProperty("progress").GetProperty("timestamp").GetDateTimeOffset());
        Assert.Equal("Developing", json.RootElement.GetProperty("progress").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Events_TerminalOrMissingJobClosesBeforeOverdueHeartbeat(bool missing)
    {
        var result = await RunAsync([
            new Step(TimeSpan.FromSeconds(11), TimeSpan.FromDays(1), Terminal: !missing, Missing: missing)
        ]);

        Assert.Empty(result.Body);
        Assert.Equal([0], result.HeartbeatsBeforePages);
        Assert.Equal([0L], result.Cursors);
    }

    [Fact]
    public async Task Events_UsesInjectedProviderWithoutReadingUtcClock()
    {
        var result = await RunAsync([
            new Step(TimeSpan.FromSeconds(11), TimeSpan.Zero),
            Stop()
        ], new IndependentClock { RejectUtcReads = true });

        Assert.Equal(Heartbeat, result.Body);
    }

    private static Step Stop() => new(TimeSpan.Zero, TimeSpan.Zero, Terminal: true);

    private static async Task<StreamResult> RunAsync(Step[] steps, IndependentClock? clock = null)
    {
        clock ??= new IndependentClock();
        await using var body = new MemoryStream();
        var store = new ScriptedStore(clock, steps, () =>
            Encoding.UTF8.GetString(body.ToArray()).Split(Heartbeat, StringSplitOptions.None).Length - 1);
        // Match the production TimeProvider registration and MVC constructor activation path.
        await using var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = ActivatorUtilities.CreateInstance<AgentJobsController>(
            services, manager, new AgentApiOptions(),
            new SourceIdentityBindingVerifier(new SourceMutationLockOptions()),
            TestAdmissionGates.OpenSubmission);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.Response.Body = body;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await controller.Events(store.JobId, timeout.Token).WaitAsync(timeout.Token);

        Assert.False(timeout.IsCancellationRequested, "The finite scripted stream must close normally, not by timeout.");
        Assert.Equal(steps.Length, store.Cursors.Count);
        Assert.Equal(StatusCodes.Status200OK, controller.Response.StatusCode);
        Assert.Equal("text/event-stream", controller.Response.ContentType);
        Assert.Equal("no-store, no-cache, no-transform", controller.Response.Headers.CacheControl);
        Assert.Equal("identity", controller.Response.Headers.ContentEncoding);
        Assert.Equal("no", controller.Response.Headers["X-Accel-Buffering"]);
        Assert.Equal("Last-Event-ID", Assert.Single(controller.Response.Headers.Vary));
        return new StreamResult(Encoding.UTF8.GetString(body.ToArray()),
            store.HeartbeatsBeforePages.ToArray(), store.Cursors.ToArray());
    }

    private sealed record Step(TimeSpan Elapsed, TimeSpan WallDelta,
        bool EmitEvent = false, bool Terminal = false, bool Missing = false);
    private sealed record StreamResult(string Body, int[] HeartbeatsBeforePages, long[] Cursors);

    private sealed class IndependentClock(long frequency = TimeSpan.TicksPerSecond) : TimeProvider
    {
        private DateTimeOffset _utc = EventTime;
        private long _timestamp = checked(123 * frequency);
        public bool RejectUtcReads { get; init; }
        public override long TimestampFrequency => frequency;
        public override long GetTimestamp() => _timestamp;
        public override DateTimeOffset GetUtcNow() => RejectUtcReads
            ? throw new InvalidOperationException("SSE idle measurement must not read wall time.")
            : _utc;

        public void Advance(Step step)
        {
            _timestamp = checked(_timestamp + (long)(step.Elapsed.Ticks * (decimal)frequency / TimeSpan.TicksPerSecond));
            _utc += step.WallDelta;
        }
    }

    private sealed class ScriptedStore(IndependentClock clock, Step[] steps, Func<int> countHeartbeats) : IAgentJobStore
    {
        private Step? _current;
        private long _lastSequence;
        public Guid JobId { get; } = Guid.NewGuid();
        public List<long> Cursors { get; } = [];
        public List<int> HeartbeatsBeforePages { get; } = [];
        public bool SupportsDistributedLeases => true;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("SSE must not mutate job state.");

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            Assert.Equal(JobId, jobId);
            cancellationToken.ThrowIfCancellationRequested();
            if (_current?.Missing == true) return Task.FromResult<AgentJobSnapshot?>(null);
            return Task.FromResult<AgentJobSnapshot?>(new AgentJobSnapshot(new AgentRunJob
            {
                JobId = JobId,
                Status = _current?.Terminal == true ? AgentJobStatus.Succeeded : AgentJobStatus.Queued,
                RunStatus = _current?.Terminal == true ? AgentRunStatus.Succeeded : AgentRunStatus.Pending,
                CreatedAt = EventTime,
                LastEventSequence = _lastSequence
            }, []));
        }

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(Guid jobId, long afterSequence,
            int maxCount, AgentResourceOwner owner, CancellationToken cancellationToken)
        {
            Assert.Equal(JobId, jobId);
            Assert.Equal(AgentResourceOwner.LocalDevelopment, owner);
            Assert.Equal(_lastSequence, afterSequence);
            Assert.True(maxCount > 0);
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(Cursors.Count < steps.Length, "Stream polled beyond its terminal scripted page.");
            HeartbeatsBeforePages.Add(countHeartbeats());
            _current = steps[Cursors.Count];
            Cursors.Add(afterSequence);
            clock.Advance(_current);
            IReadOnlyList<AgentJobEvent> page = _current.EmitEvent ? [new AgentJobEvent
            {
                JobId = JobId,
                Sequence = ++_lastSequence,
                Progress = new AgentRunProgress
                {
                    Status = AgentRunStatus.Developing, Message = "clock-test", Timestamp = EventTime
                }
            }] : [];
            return Task.FromResult(page);
        }
    }
}
