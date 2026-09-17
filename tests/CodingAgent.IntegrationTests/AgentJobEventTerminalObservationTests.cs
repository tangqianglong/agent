using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Controllers;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Security;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(JobEventStreamMetricsCollection.Name)]
public sealed class AgentJobEventTerminalObservationTests
{
    private static readonly AgentResourceOwner Owner = new(new string('a', 64), new string('b', 64));
    private static readonly long[] Sequences = [4, 7, 9, 12, 15];

    public static IEnumerable<object[]> SettledCases()
    {
        foreach (var status in new[] { AgentJobStatus.Succeeded, AgentJobStatus.Failed, AgentJobStatus.Cancelled })
        foreach (var pageSize in new[] { 1, 2 })
        foreach (var cursor in new[] { "none", "after", "header", "matching" })
            yield return [status, pageSize, cursor];
    }

    public static IEnumerable<object[]> TransitionCases()
    {
        foreach (var args in SettledCases())
        foreach (var prefix in new[] { 0, 2 })
            yield return [args[0], args[1], args[2], prefix];
    }

    [Theory]
    [MemberData(nameof(SettledCases))]
    public Task SettledTerminalDrainsWithoutExtraLookAheadReads(AgentJobStatus status, int pageSize, string cursor) =>
        AssertDeliveryAsync(status, pageSize, cursor, prefix: 0, alreadySettled: true);

    [Theory]
    [MemberData(nameof(TransitionCases))]
    public Task CommitAfterEmptyPageCannotDropTerminalEvents(AgentJobStatus status, int pageSize, string cursor, int prefix) =>
        AssertDeliveryAsync(status, pageSize, cursor, prefix, alreadySettled: false);

    [Fact]
    public Task SentinelEmptyFirstPageCannotCertifyLaterTerminalSnapshot() =>
        AssertDeliveryAsync(AgentJobStatus.Succeeded, 2, "none", prefix: 0, alreadySettled: false);

    [Fact]
    public Task SentinelResumedStreamCannotSkipConcurrentCancellationEvents() =>
        AssertDeliveryAsync(AgentJobStatus.Cancelled, 1, "header", prefix: 2, alreadySettled: false);

    private static async Task AssertDeliveryAsync(AgentJobStatus status, int pageSize, string cursor, int prefix, bool alreadySettled)
    {
        var store = new TransitionStore(status, prefix, alreadySettled);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, pageSize);
        using var body = new FlushCountingStream();
        var controller = CreateController(manager, body, cursor);
        using var caller = new CancellationTokenSource();
        using var probe = new CloseProbe();
        var before = probe.Read();
        var request = controller.Events(store.JobId, caller.Token);
        try
        {
            var after = cursor == "none" ? 0 : 7;
            if (!alreadySettled)
            {
                await store.EmptyReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(request.IsCompleted);
                Assert.False(store.ReleaseEmptyRead.Task.IsCompleted);
                Assert.Equal(Sequences.Take(prefix).Where(sequence => sequence > after), ReadIds(body));
                // The page has already observed the old committed state. Publish the new job and
                // events together while that read is suspended, then return its frozen empty page.
                store.CommitTerminal();
                store.ReleaseEmptyRead.TrySetResult();
            }
            await request.WaitAsync(TimeSpan.FromSeconds(10));
            var expected = Sequences.Where(sequence => sequence > after).ToArray();
            Assert.Equal(expected, ReadIds(body));
            var text = Encoding.UTF8.GetString(body.ToArray());
            var frames = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(expected.Length, frames.Length);
            for (var index = 0; index < frames.Length; index++)
            {
                var lines = frames[index].Split('\n');
                Assert.Equal(3, lines.Length);
                Assert.Equal($"id: {expected[index]}", lines[0]);
                Assert.Equal("event: progress", lines[1]);
                Assert.StartsWith("data: ", lines[2]);
                using var json = JsonDocument.Parse(lines[2][6..]);
                Assert.Equal(store.JobId, json.RootElement.GetProperty("jobId").GetGuid());
                Assert.Equal(expected[index], json.RootElement.GetProperty("sequence").GetInt64());
                var progress = json.RootElement.GetProperty("progress");
                Assert.Equal($"event-{expected[index]}\n保持原样", progress.GetProperty("message").GetString());
                Assert.Equal(expected[index] == 15 ? MapStatus(status).ToString() : AgentRunStatus.Developing.ToString(),
                    progress.GetProperty("status").GetString());
            }
            Assert.Equal(StatusCodes.Status200OK, controller.Response.StatusCode);
            Assert.Equal("text/event-stream", controller.Response.ContentType);
            Assert.Equal("Last-Event-ID", controller.Response.Headers.Vary);
            Assert.Equal("no-store, no-cache, no-transform", controller.Response.Headers.CacheControl);
            Assert.Equal("identity", controller.Response.Headers.ContentEncoding);
            Assert.Equal("no", controller.Response.Headers["X-Accel-Buffering"]);
            Assert.False(caller.IsCancellationRequested);
            Assert.Equal(store.Pages.Count + 1, store.JobReads);
            // HttpResponse.WriteAsync may also flush its PipeWriter; require page delivery, not a host-specific flush count.
            Assert.True(body.Flushes >= store.Pages.Count(page => page.Sequences.Length > 0));
            Assert.Equal(alreadySettled ? 0 : 1, store.FrozenEmptyReads);
            Assert.Equal(alreadySettled ? 1 : 2, store.Pages.Count(page => page.Sequences.Length == 0));
            AssertPageContract(store, pageSize, after);
            probe.AssertClosed(before, "terminal");
        }
        finally
        {
            caller.Cancel();
            store.ReleaseEmptyRead.TrySetResult();
            await request.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData("retained-gap")]
    [InlineData("future-cursor")]
    [InlineData("exact-cursor")]
    public async Task TerminalWithoutAvailableEventsClosesWithoutWatermarkSpin(string scenario)
    {
        var store = new TransitionStore(AgentJobStatus.Succeeded, 0, alreadySettled: true)
        {
            PruneEvents = scenario == "retained-gap"
        };
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, 2);
        using var body = new FlushCountingStream();
        var controller = CreateController(manager, body, "none");
        var after = scenario == "future-cursor" ? long.MaxValue : scenario == "exact-cursor" ? 15 : 0;
        controller.Request.Headers["Last-Event-ID"] = after.ToString(CultureInfo.InvariantCulture);
        await controller.Events(store.JobId).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(body.ToArray());
        Assert.Single(store.Pages);
        Assert.Equal(2, store.JobReads);
        Assert.Equal(0, body.Flushes);
        AssertPageContract(store, 2, after);
    }

    [Theory]
    [InlineData("snapshot", "io")]
    [InlineData("snapshot", "oce")]
    [InlineData("snapshot", "denied")]
    [InlineData("page", "io")]
    [InlineData("page", "oce")]
    [InlineData("page", "denied")]
    public async Task TransitionReadFailureRemainsOriginalErrorNotSuccessfulTerminalClose(string boundary, string kind)
    {
        var store = new TransitionStore(AgentJobStatus.Failed, 0, alreadySettled: false);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, 2);
        using var body = new FlushCountingStream();
        var controller = CreateController(manager, body, "header");
        using var caller = new CancellationTokenSource();
        using var probe = new CloseProbe();
        var before = probe.Read();
        var error = kind switch
        {
            "io" => (Exception)new IOException("Authoritative post-transition read failure."),
            "oce" => new OperationCanceledException("Unrelated provider cancellation.", caller.Token),
            _ => new UnauthorizedAccessException("Authoritative post-transition access denial.")
        };
        var request = Record.ExceptionAsync(() => controller.Events(store.JobId, caller.Token));
        try
        {
            await store.EmptyReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(request.IsCompleted);
            store.CommitTerminal();
            store.Failure = error;
            store.FailureBoundary = boundary;
            store.ReleaseEmptyRead.TrySetResult();
            Assert.Same(error, await request.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(caller.IsCancellationRequested);
            Assert.Equal(1, store.Faults);
            Assert.Empty(body.ToArray());
            probe.AssertClosed(before, "error");
        }
        finally
        {
            caller.Cancel();
            store.ReleaseEmptyRead.TrySetResult();
            await request.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task ClientCancellationDuringCapturedEmptyReadDoesNotFetchOrEmitTerminalPage()
    {
        var store = new TransitionStore(AgentJobStatus.Cancelled, 0, alreadySettled: false);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, 2);
        using var body = new FlushCountingStream();
        var controller = CreateController(manager, body, "none");
        using var caller = new CancellationTokenSource();
        using var probe = new CloseProbe();
        var before = probe.Read();
        var request = controller.Events(store.JobId, caller.Token);
        try
        {
            await store.EmptyReadCaptured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(request.IsCompleted);
            store.CommitTerminal();
            caller.Cancel();
            await request.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(body.ToArray());
            Assert.Single(store.Pages);
            Assert.True(store.LastToken.IsCancellationRequested);
            probe.AssertClosed(before, "client_cancelled");
        }
        finally
        {
            caller.Cancel();
            store.ReleaseEmptyRead.TrySetResult();
            await request.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData("foreign-owner", 404, 1)]
    [InlineData("missing-scope", 403, 0)]
    [InlineData("invalid-cursor", 400, 0)]
    public async Task PreAdmissionFailureCannotReadEventPages(string scenario, int status, int jobReads)
    {
        var store = new TransitionStore(AgentJobStatus.Succeeded, 0, alreadySettled: true);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, 2);
        using var body = new FlushCountingStream();
        var controller = CreateController(manager, body, "none");
        var owner = scenario == "foreign-owner" ? new AgentResourceOwner(Owner.TenantIdSha256, new string('c', 64)) : Owner;
        SetPrincipal(controller, owner, scenario == "missing-scope" ? AgentApiScope.JobsSubmit : AgentApiScope.JobsRead);
        if (scenario == "invalid-cursor") controller.Request.Headers["Last-Event-ID"] = "01";
        await controller.Events(store.JobId).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(status, controller.Response.StatusCode);
        Assert.Equal(jobReads, store.JobReads);
        Assert.Empty(store.Pages);
        Assert.DoesNotContain("event: progress", Encoding.UTF8.GetString(body.ToArray()), StringComparison.Ordinal);
    }

    private static AgentRunStatus MapStatus(AgentJobStatus status) => status switch
    {
        AgentJobStatus.Succeeded => AgentRunStatus.Succeeded,
        AgentJobStatus.Failed => AgentRunStatus.Failed,
        AgentJobStatus.Cancelled => AgentRunStatus.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    private static AgentJobManager CreateManager(ServiceProvider services, IAgentJobStore store, int pageSize) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), store, NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = pageSize },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

    private static AgentJobsController CreateController(AgentJobManager manager, Stream body, string cursor)
    {
        var options = new AgentApiOptions
        {
            RequireApiKey = true,
            Credentials = [Credential('r', 'd', Owner, AgentApiScope.JobsRead),
                Credential('f', 'e', new AgentResourceOwner(Owner.TenantIdSha256, new string('c', 64)), AgentApiScope.JobsRead),
                Credential('s', 'f', Owner, AgentApiScope.JobsSubmit)]
        };
        var controller = new AgentJobsController(manager, options,
            new SourceIdentityBindingVerifier(new SourceMutationLockOptions()),
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            credentialResolver: new ApiKeyCredentialResolver(options))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Response.Body = body;
        SetPrincipal(controller, Owner, AgentApiScope.JobsRead);
        if (cursor is "after" or "matching") controller.Request.QueryString = new QueryString("?after=7");
        if (cursor is "header" or "matching") controller.Request.Headers["Last-Event-ID"] = "7";
        return controller;
    }

    private static void SetPrincipal(AgentJobsController controller, AgentResourceOwner owner, AgentApiScope scopes) =>
        controller.Request.Headers["X-Agent-Api-Key"] = new string(owner != Owner ? 'f' : scopes == AgentApiScope.JobsRead ? 'r' : 's', 40);

    private static AgentApiCredentialOptions Credential(char key, char id, AgentResourceOwner owner, AgentApiScope scope) =>
        new() { ApiKey = new string(key, 40), CredentialIdSha256 = new string(id, 64),
            TenantIdSha256 = owner.TenantIdSha256, PrincipalIdSha256 = owner.PrincipalIdSha256, Scopes = [scope] };

    private static long[] ReadIds(FlushCountingStream body) => Encoding.UTF8.GetString(body.ToArray())
        .Split('\n').Where(line => line.StartsWith("id: ", StringComparison.Ordinal))
        .Select(line => long.Parse(line[4..], CultureInfo.InvariantCulture)).ToArray();

    private static void AssertPageContract(TransitionStore store, int pageSize, long initialCursor)
    {
        var cursor = initialCursor;
        foreach (var page in store.Pages)
        {
            Assert.Equal(store.JobId, page.JobId);
            Assert.Equal(Owner, page.Owner);
            Assert.Equal(pageSize, page.MaxCount);
            Assert.Equal(cursor, page.After);
            Assert.InRange(page.Sequences.Length, 0, pageSize);
            Assert.Equal(page.Sequences.Order(), page.Sequences);
            Assert.All(page.Sequences, sequence => Assert.True(sequence > cursor));
            if (page.Sequences.Length > 0) cursor = page.Sequences[^1];
        }
    }

    private sealed record PageRead(Guid JobId, AgentResourceOwner Owner, long After, int MaxCount, long[] Sequences);

    private sealed class TransitionStore(AgentJobStatus terminalStatus, int prefix, bool alreadySettled) : IAgentJobStore
    {
        private bool _terminal = alreadySettled;
        private int _visibleCount = alreadySettled ? Sequences.Length : prefix;
        public Guid JobId { get; } = Guid.NewGuid();
        public bool SupportsDistributedLeases => true;
        public int JobReads { get; private set; }
        public int FrozenEmptyReads { get; private set; }
        public int Faults { get; private set; }
        public bool PruneEvents { get; init; }
        public Exception? Failure { get; set; }
        public string? FailureBoundary { get; set; }
        public CancellationToken LastToken { get; private set; }
        public ConcurrentQueue<PageRead> Pages { get; } = new();
        public TaskCompletionSource EmptyReadCaptured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEmptyRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CommitTerminal()
        {
            _visibleCount = Sequences.Length;
            _terminal = true;
        }

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JobReads++;
            ThrowIfArmed("snapshot");
            var job = new AgentRunJob
            {
                JobId = JobId,
                Status = _terminal ? terminalStatus : AgentJobStatus.Running,
                RunStatus = _terminal ? MapStatus(terminalStatus) : AgentRunStatus.Developing,
                LastEventSequence = _visibleCount == 0 ? 0 : Sequences[_visibleCount - 1],
                CreatedAt = DateTimeOffset.Parse("2026-09-17T00:00:00Z", CultureInfo.InvariantCulture),
                CompletedAt = _terminal ? DateTimeOffset.Parse("2026-09-17T00:01:00Z", CultureInfo.InvariantCulture) : null
            };
            return Task.FromResult<AgentJobSnapshot?>(jobId == JobId ? new AgentJobSnapshot(job, []) { Owner = Owner } : null);
        }

        public async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(Guid jobId, long afterSequence,
            int maxCount, AgentResourceOwner owner, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastToken = cancellationToken;
            ThrowIfArmed("page");
            var ids = PruneEvents || jobId != JobId || owner != Owner ? [] : Sequences.Take(_visibleCount)
                .Where(sequence => sequence > afterSequence).Take(maxCount).ToArray();
            Pages.Enqueue(new PageRead(jobId, owner, afterSequence, maxCount, ids));
            if (ids.Length == 0 && !_terminal)
            {
                FrozenEmptyReads++;
                EmptyReadCaptured.TrySetResult();
                await ReleaseEmptyRead.Task.WaitAsync(cancellationToken);
            }
            return ids.Select(sequence => new AgentJobEvent
            {
                JobId = JobId,
                Sequence = sequence,
                Progress = new AgentRunProgress
                {
                    EventType = sequence == 15 ? "terminal" : "progress",
                    Status = sequence == 15 ? MapStatus(terminalStatus) : AgentRunStatus.Developing,
                    Message = $"event-{sequence}\n保持原样"
                }
            }).ToArray();
        }

        private void ThrowIfArmed(string boundary)
        {
            if (FailureBoundary != boundary || Failure is null) return;
            Faults++;
            throw Failure;
        }

        public Task InitializeAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected initialization.");
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected full-history read.");
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An SSE request must not mutate storage.");
    }

    private sealed class FlushCountingStream : MemoryStream
    {
        public int Flushes { get; private set; }
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return base.FlushAsync(cancellationToken);
        }
    }

    private sealed class CloseProbe : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _values = new(StringComparer.Ordinal);
        public CloseProbe()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                    instrument.Name is AgentDiagnostics.JobEventStreamsClosedMetricName or AgentDiagnostics.JobEventStreamsActiveMetricName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var key = "active";
                foreach (var tag in tags)
                    if (tag.Key == "outcome") key = (string)tag.Value!;
                _values[key] = value;
            });
            _listener.Start();
        }
        public Dictionary<string, long> Read()
        {
            _ = AgentDiagnostics.JobEventStreamsClosed;
            _ = AgentDiagnostics.JobEventStreamsActive;
            _values.Clear();
            _listener.RecordObservableInstruments();
            Assert.Equal(6, _values.Count);
            return new(_values, StringComparer.Ordinal);
        }
        public void AssertClosed(Dictionary<string, long> before, string outcome)
        {
            var after = Read();
            Assert.Contains(outcome, after.Keys);
            foreach (var pair in before)
                Assert.Equal(pair.Value + (pair.Key == outcome ? 1 : 0), after[pair.Key]);
        }
        public void Dispose() => _listener.Dispose();
    }
}
