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

public sealed class AgentJobEventPagingTests
{
    [Fact]
    public async Task DefaultStorePageContract_SortsBoundsAndRejectsInvalidPageSize()
    {
        var jobId = Guid.NewGuid();
        IAgentJobStore store = new DefaultContractStore(new AgentJobSnapshot(
            new AgentRunJob { JobId = jobId, LastEventSequence = 3 },
            [
                CreateEvent(jobId, 3),
                CreateEvent(jobId, 1),
                CreateEvent(jobId, 2)
            ]));

        var page = await store.LoadEventPageAsync(jobId, 0, 2, CancellationToken.None);

        Assert.Equal([1L, 2L], page.Select(item => item.Sequence));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.LoadEventPageAsync(jobId, 0, 0, CancellationToken.None));
    }

    [Fact]
    public async Task ProcessLocalReads_AreSortedAndBoundedByConfiguredPageSize()
    {
        var jobId = Guid.NewGuid();
        var snapshot = new AgentJobSnapshot(
            new AgentRunJob
            {
                JobId = jobId,
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded,
                LastEventSequence = 5,
                CompletedAt = DateTimeOffset.UtcNow
            },
            [
                CreateEvent(jobId, 5),
                CreateEvent(jobId, 2),
                CreateEvent(jobId, 4),
                CreateEvent(jobId, 1),
                CreateEvent(jobId, 3)
            ]);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            new DefaultContractStore(snapshot),
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            var first = await manager.GetEventsAsync(jobId, 0, CancellationToken.None);
            var second = await manager.GetEventsAsync(jobId, first[^1].Sequence, CancellationToken.None);
            var third = await manager.GetEventsAsync(jobId, second[^1].Sequence, CancellationToken.None);

            Assert.Equal([1L, 2L], first.Select(item => item.Sequence));
            Assert.Equal([3L, 4L], second.Select(item => item.Sequence));
            Assert.Equal([5L], third.Select(item => item.Sequence));
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableRead_CrossOwnerReturnsEmptyWithOnePageReadAndNoJobPreflight()
    {
        var jobId = Guid.NewGuid();
        var snapshot = new AgentJobSnapshot(
            new AgentRunJob { JobId = jobId, LastEventSequence = 1 },
            [CreateEvent(jobId, 1)]);
        var store = new TerminalPagedDurableStore(snapshot);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var crossOwner = new AgentResourceOwner(
            snapshot.Owner.TenantIdSha256,
            new string('c', 64));

        var events = await manager.GetEventsAsync(
            jobId,
            afterSequence: 0,
            crossOwner,
            CancellationToken.None);

        Assert.Empty(events);
        Assert.Equal(0, store.JobReadCount);
        Assert.Equal(1, store.EventPageReadCount);
        Assert.Equal(crossOwner, store.LastEventPageOwner);
    }

    [Fact]
    public async Task TerminalSse_DrainsEveryDurablePageInOrderWithoutDuplicateLookAheadReads()
    {
        var jobId = Guid.NewGuid();
        var job = new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 5,
            CompletedAt = DateTimeOffset.UtcNow
        };
        var store = new TerminalPagedDurableStore(
            new AgentJobSnapshot(job, Enumerable.Range(1, 5)
                .Select(sequence => CreateEvent(jobId, sequence))
                .ToList()));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = new AgentJobsController(
            manager,
            new AgentApiOptions(),
            new SourceIdentityBindingVerifier(new SourceMutationLockOptions()),
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        await using var responseBody = new MemoryStream();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.Response.Body = responseBody;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await controller.Events(jobId, cancellationToken: timeout.Token);

        responseBody.Position = 0;
        using var reader = new StreamReader(responseBody);
        var payload = await reader.ReadToEndAsync(timeout.Token);
        var ids = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("id: ", StringComparison.Ordinal))
            .Select(line => long.Parse(line[4..], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal([1L, 2L, 3L, 4L, 5L], ids);
        Assert.Equal(4, store.EventPageReadCount);
    }

    [Fact]
    public async Task TerminalSse_ResumesFromStandardLastEventIdHeader()
    {
        var jobId = Guid.NewGuid();
        var job = new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 5,
            CompletedAt = DateTimeOffset.UtcNow
        };
        var store = new TerminalPagedDurableStore(
            new AgentJobSnapshot(job, Enumerable.Range(1, 5)
                .Select(sequence => CreateEvent(jobId, sequence))
                .ToList()));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = new AgentJobsController(
            manager,
            new AgentApiOptions(),
            new SourceIdentityBindingVerifier(new SourceMutationLockOptions()),
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        await using var responseBody = new MemoryStream();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.Request.Headers["Last-Event-ID"] = "3";
        controller.Response.Body = responseBody;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await controller.Events(jobId, cancellationToken: timeout.Token);

        responseBody.Position = 0;
        using var reader = new StreamReader(responseBody);
        var payload = await reader.ReadToEndAsync(timeout.Token);
        var ids = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("id: ", StringComparison.Ordinal))
            .Select(line => long.Parse(line[4..], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal([4L, 5L], ids);
        Assert.Equal(2, store.EventPageReadCount);
    }

    [Fact]
    public async Task TerminalSse_ResumesFromCanonicalAfterQuery()
    {
        var result = await RunTerminalSseAsync("?after=3", default);

        Assert.Equal([4L, 5L], result.EventIds);
        Assert.Equal(3, result.JobReadCount);
        Assert.Equal(2, result.EventPageReadCount);
    }

    [Fact]
    public async Task TerminalSse_AcceptsMatchingAfterAndLastEventId()
    {
        var result = await RunTerminalSseAsync("?after=3", "3");

        Assert.Equal([4L, 5L], result.EventIds);
        Assert.Equal(3, result.JobReadCount);
        Assert.Equal(2, result.EventPageReadCount);
    }

    [Theory]
    [InlineData("after", "")]
    [InlineData("after", "01")]
    [InlineData("after", "+1")]
    [InlineData("after", " 1")]
    [InlineData("after", "-1")]
    [InlineData("after", "9223372036854775808")]
    [InlineData("Last-Event-ID", "")]
    [InlineData("Last-Event-ID", "01")]
    [InlineData("Last-Event-ID", "+1")]
    [InlineData("Last-Event-ID", " 1")]
    [InlineData("Last-Event-ID", "-1")]
    [InlineData("Last-Event-ID", "9223372036854775808")]
    public async Task Sse_RejectsNonCanonicalCursorBeforeReadingStorage(string source, string value)
    {
        await AssertCursorRejectedBeforeStorageAsync(request =>
        {
            if (source == "after")
                request.QueryString = new QueryString($"?after={Uri.EscapeDataString(value)}");
            else
                request.Headers["Last-Event-ID"] = value;
        });
    }

    [Theory]
    [InlineData("after")]
    [InlineData("Last-Event-ID")]
    public async Task Sse_RejectsDuplicateCursorSourceBeforeReadingStorage(string source)
    {
        await AssertCursorRejectedBeforeStorageAsync(request =>
        {
            if (source == "after")
            {
                request.QueryString = new QueryString("?after=1&after=1");
            }
            else
            {
                request.Headers["Last-Event-ID"] = new Microsoft.Extensions.Primitives.StringValues(
                    new[] { "1", "1" });
            }
        });
    }

    [Fact]
    public async Task Sse_RejectsConflictingCursorSourcesBeforeReadingStorage()
    {
        await AssertCursorRejectedBeforeStorageAsync(request =>
        {
            request.QueryString = new QueryString("?after=2");
            request.Headers["Last-Event-ID"] = "3";
        });
    }

    [Fact]
    public async Task Sse_RejectsInvalidLastEventIdBeforeReadingStorage()
    {
        var jobId = Guid.NewGuid();
        var store = new TerminalPagedDurableStore(new AgentJobSnapshot(
            new AgentRunJob
            {
                JobId = jobId,
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded
            },
            []));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = new AgentJobsController(
            manager,
            new AgentApiOptions(),
            new SourceIdentityBindingVerifier(new SourceMutationLockOptions()),
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        await using var responseBody = new MemoryStream();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.Request.Headers["Last-Event-ID"] = "invalid";
        controller.Response.Body = responseBody;

        await controller.Events(jobId, cancellationToken: CancellationToken.None);

        Assert.Equal(StatusCodes.Status400BadRequest, controller.Response.StatusCode);
        Assert.Equal(0, store.JobReadCount);
        Assert.Equal(0, store.EventPageReadCount);
    }

    private static async Task<(long[] EventIds, int JobReadCount, int EventPageReadCount)> RunTerminalSseAsync(
        string? queryString,
        Microsoft.Extensions.Primitives.StringValues lastEventId)
    {
        var jobId = Guid.NewGuid();
        var job = new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Succeeded,
            RunStatus = AgentRunStatus.Succeeded,
            LastEventSequence = 5,
            CompletedAt = DateTimeOffset.UtcNow
        };
        var store = new TerminalPagedDurableStore(
            new AgentJobSnapshot(job, Enumerable.Range(1, 5)
                .Select(sequence => CreateEvent(jobId, sequence))
                .ToList()));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = new AgentJobsController(
            manager,
            new AgentApiOptions(),
            new SourceIdentityBindingVerifier(new SourceMutationLockOptions()),
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        await using var responseBody = new MemoryStream();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        if (queryString is not null)
            controller.Request.QueryString = new QueryString(queryString);
        if (lastEventId.Count > 0)
            controller.Request.Headers["Last-Event-ID"] = lastEventId;
        controller.Response.Body = responseBody;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await controller.Events(jobId, cancellationToken: timeout.Token);

        responseBody.Position = 0;
        using var reader = new StreamReader(responseBody);
        var payload = await reader.ReadToEndAsync(timeout.Token);
        var ids = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("id: ", StringComparison.Ordinal))
            .Select(line => long.Parse(line[4..], System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        return (ids, store.JobReadCount, store.EventPageReadCount);
    }

    private static async Task AssertCursorRejectedBeforeStorageAsync(Action<HttpRequest> configureRequest)
    {
        var jobId = Guid.NewGuid();
        var store = new TerminalPagedDurableStore(new AgentJobSnapshot(
            new AgentRunJob
            {
                JobId = jobId,
                Status = AgentJobStatus.Succeeded,
                RunStatus = AgentRunStatus.Succeeded
            },
            []));
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var controller = new AgentJobsController(
            manager,
            new AgentApiOptions(),
            new SourceIdentityBindingVerifier(new SourceMutationLockOptions()),
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        await using var responseBody = new MemoryStream();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        configureRequest(controller.Request);
        controller.Response.Body = responseBody;

        await controller.Events(jobId, cancellationToken: CancellationToken.None);

        Assert.Equal(StatusCodes.Status400BadRequest, controller.Response.StatusCode);
        Assert.Equal(0, store.JobReadCount);
        Assert.Equal(0, store.EventPageReadCount);
    }

    private static AgentJobEvent CreateEvent(Guid jobId, long sequence) => new()
    {
        JobId = jobId,
        Sequence = sequence,
        Progress = new AgentRunProgress
        {
            EventType = "test.event",
            Message = $"event-{sequence}",
            Timestamp = DateTimeOffset.UtcNow
        }
    };

    private sealed class DefaultContractStore(AgentJobSnapshot snapshot) : IAgentJobStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([snapshot]);

        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TerminalPagedDurableStore(AgentJobSnapshot snapshot) : IAgentJobStore
    {
        public bool SupportsDistributedLeases => true;
        public int JobReadCount { get; private set; }
        public int EventPageReadCount { get; private set; }
        public AgentResourceOwner? LastEventPageOwner { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            JobReadCount++;
            return Task.FromResult<AgentJobSnapshot?>(jobId == snapshot.Job.JobId ? snapshot : null);
        }

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            CancellationToken cancellationToken) =>
            LoadEventPageAsync(
                jobId,
                afterSequence,
                maxCount,
                AgentResourceOwner.LocalDevelopment,
                cancellationToken);

        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(
            Guid jobId,
            long afterSequence,
            int maxCount,
            AgentResourceOwner owner,
            CancellationToken cancellationToken)
        {
            EventPageReadCount++;
            LastEventPageOwner = owner;
            if (snapshot.Owner != owner)
                return Task.FromResult<IReadOnlyList<AgentJobEvent>>([]);

            return Task.FromResult<IReadOnlyList<AgentJobEvent>>(snapshot.Events
                .Where(item => item.JobId == jobId && item.Sequence > afterSequence)
                .OrderBy(item => item.Sequence)
                .Take(maxCount)
                .ToArray());
        }

        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
