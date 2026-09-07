using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.IntegrationTests;

public sealed class PromptMemoryAdmissionEndpointTests : IDisposable
{
    private const string ProjectionMetricName = "coding_agent.run_overload.projections";
    private const string RetryDeferralMetricName = "coding_agent.job_retry.deferrals";
    private readonly string _storage = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-prompt-memory-overload-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SynchronousRun_QueueFull_ReturnsStableSanitized503Contract()
    {
        var orchestrator = new RejectingOrchestrator(AgentPromptMemoryAdmissionFailure.QueueFull);
        var measurements = new ConcurrentQueue<Dictionary<string, object?>>();
        using var listener = ListenForMetrics(ProjectionMetricName, measurements);
        using var factory = CreateFactory(orchestrator, enableSynchronousRuns: true);
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/agent/run", new
        {
            task = "secret-prompt-must-not-leak",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal("urn:coding-agent:problem:execution-capacity-unavailable", root.GetProperty("type").GetString());
        Assert.Equal("Agent execution capacity is temporarily unavailable", root.GetProperty("title").GetString());
        Assert.Equal((int)HttpStatusCode.ServiceUnavailable, root.GetProperty("status").GetInt32());
        Assert.Equal(
            "Execution stopped before the rejected prompt operation was dispatched.",
            root.GetProperty("detail").GetString());
        Assert.Equal("agent_prompt_memory_queue_full", root.GetProperty("code").GetString());
        Assert.True(root.GetProperty("retryable").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("correlationId").GetString()));
        Assert.DoesNotContain("secret-prompt-must-not-leak", body, StringComparison.Ordinal);
        Assert.DoesNotContain("777123", body, StringComparison.Ordinal);
        Assert.DoesNotContain("999999", body, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(AgentPromptMemoryAdmissionRejectedException), body, StringComparison.Ordinal);
        Assert.Equal(1, orchestrator.CallCount);

        Assert.Contains(measurements, tags =>
            Equals(tags["surface"], "synchronous") &&
            Equals(tags["reason"], "queue-full") &&
            tags.Count == 2);
    }

    [Fact]
    public async Task DurableRun_CapacityTimeout_PersistsStableMachineFailureWithoutAutomaticRetry()
    {
        var orchestrator = new RejectingOrchestrator(AgentPromptMemoryAdmissionFailure.CapacityTimeout);
        var measurements = new ConcurrentQueue<Dictionary<string, object?>>();
        using var listener = ListenForMetrics(ProjectionMetricName, measurements);
        using var factory = CreateFactory(orchestrator, enableSynchronousRuns: false);
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/jobs", new
        {
            task = "secret-durable-prompt-must-not-leak",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var createdDocument = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var jobId = createdDocument.RootElement.GetProperty("jobId").GetGuid();

        JsonDocument? terminalDocument = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var poll = await client.GetAsync($"/api/jobs/{jobId}");
            Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
            var candidate = JsonDocument.Parse(await poll.Content.ReadAsStringAsync());
            if (candidate.RootElement.GetProperty("status").GetString() == nameof(AgentJobStatus.Failed))
            {
                terminalDocument = candidate;
                break;
            }

            candidate.Dispose();
            await Task.Delay(25);
        }

        Assert.NotNull(terminalDocument);
        using (terminalDocument)
        {
            var root = terminalDocument.RootElement;
            Assert.Equal("agent_prompt_memory_capacity_timeout", root.GetProperty("failureCode").GetString());
            Assert.Equal(5, root.GetProperty("retryAfterSeconds").GetInt32());
            Assert.Equal(
                "Execution capacity is temporarily unavailable; retry this job later.",
                root.GetProperty("failureReason").GetString());
            var result = root.GetProperty("result");
            Assert.Equal("agent_prompt_memory_capacity_timeout", result.GetProperty("failureCode").GetString());
            Assert.Equal(5, result.GetProperty("retryAfterSeconds").GetInt32());
            Assert.Equal(root.GetProperty("failureReason").GetString(), result.GetProperty("failureReason").GetString());
            var projectedFailureJson = string.Join(
                "\n",
                root.GetProperty("failureReason").GetString(),
                root.GetProperty("currentMessage").GetString(),
                result.GetRawText());
            Assert.DoesNotContain("secret-durable-prompt-must-not-leak", projectedFailureJson, StringComparison.Ordinal);
            Assert.DoesNotContain("777123", projectedFailureJson, StringComparison.Ordinal);
            Assert.DoesNotContain("999999", projectedFailureJson, StringComparison.Ordinal);
            Assert.DoesNotContain("ManualRecovery", projectedFailureJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(
                nameof(AgentPromptMemoryAdmissionRejectedException),
                projectedFailureJson,
                StringComparison.Ordinal);
        }

        using var eventsResponse = await client.GetAsync($"/api/jobs/{jobId}/events");
        Assert.Equal(HttpStatusCode.OK, eventsResponse.StatusCode);
        var eventStream = await eventsResponse.Content.ReadAsStringAsync();
        Assert.Contains("agent_prompt_memory_capacity_timeout", eventStream, StringComparison.Ordinal);
        Assert.Contains("\"retryAfterSeconds\":5", eventStream, StringComparison.Ordinal);
        Assert.DoesNotContain("777123", eventStream, StringComparison.Ordinal);
        Assert.DoesNotContain("999999", eventStream, StringComparison.Ordinal);
        Assert.DoesNotContain("ManualRecovery", eventStream, StringComparison.OrdinalIgnoreCase);

        await Task.Delay(200);
        Assert.Equal(1, orchestrator.CallCount);
        Assert.Contains(measurements, tags =>
            Equals(tags["surface"], "durable") &&
            Equals(tags["reason"], "capacity-timeout") &&
            tags.Count == 2);
    }

    [Theory]
    [InlineData(AgentPromptMemoryAdmissionFailure.QueueFull, "queue-full")]
    [InlineData(AgentPromptMemoryAdmissionFailure.CapacityTimeout, "capacity-timeout")]
    public async Task DurableRetry_BeforeAdvertisedCooldown_ReturnsStable503WithoutCreatingChild(
        AgentPromptMemoryAdmissionFailure failure,
        string expectedReason)
    {
        var expectedCauseCode = failure switch
        {
            AgentPromptMemoryAdmissionFailure.QueueFull =>
                AgentPromptMemoryAdmissionRejectedException.QueueFullFailureCode,
            AgentPromptMemoryAdmissionFailure.CapacityTimeout =>
                AgentPromptMemoryAdmissionRejectedException.CapacityTimeoutFailureCode,
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        var orchestrator = new RejectingOrchestrator(failure);
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var measurements = new ConcurrentQueue<Dictionary<string, object?>>();
        using var listener = ListenForMetrics(RetryDeferralMetricName, measurements);
        using var factory = CreateFactory(
            orchestrator,
            enableSynchronousRuns: false,
            timeProvider);
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/jobs", new
        {
            task = "secret-retry-cooldown-prompt-must-not-leak",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var createdDocument = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var jobId = createdDocument.RootElement.GetProperty("jobId").GetGuid();

        var completedAt = await WaitForFailedCompletionAsync(client, jobId);
        timeProvider.SetUtcNow(completedAt);
        using var retryRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{jobId}/retry");
        retryRequest.Headers.Add("Idempotency-Key", $"prompt-overload-retry-cooldown-{expectedReason}");
        using var retry = await client.SendAsync(retryRequest);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, retry.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), retry.Headers.RetryAfter?.Delta);
        Assert.False(retry.Headers.Contains("Idempotency-Replayed"));
        var body = await retry.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);
        var root = problem.RootElement;
        Assert.Equal("urn:coding-agent:problem:retry-deferred", root.GetProperty("type").GetString());
        Assert.Equal("Agent job retry is temporarily deferred", root.GetProperty("title").GetString());
        Assert.Equal((int)HttpStatusCode.ServiceUnavailable, root.GetProperty("status").GetInt32());
        Assert.Equal(
            "The parent job's advertised retry delay has not elapsed.",
            root.GetProperty("detail").GetString());
        Assert.Equal("agent_job_retry_deferred", root.GetProperty("code").GetString());
        Assert.Equal(expectedCauseCode, root.GetProperty("causeCode").GetString());
        Assert.Equal(5, root.GetProperty("retryAfterSeconds").GetInt32());
        Assert.True(root.GetProperty("retryable").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("correlationId").GetString()));
        Assert.DoesNotContain("secret-retry-cooldown-prompt-must-not-leak", body, StringComparison.Ordinal);
        Assert.Equal(1, orchestrator.CallCount);
        Assert.Single(Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly));
        Assert.Contains(measurements, tags =>
            Equals(tags["reason"], expectedReason) &&
            tags.Count == 1);

        timeProvider.Advance(TimeSpan.FromSeconds(5));
        using var acceptedRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{jobId}/retry");
        acceptedRequest.Headers.Add("Idempotency-Key", $"prompt-overload-retry-cooldown-{expectedReason}");
        using var accepted = await client.SendAsync(acceptedRequest);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("false", Assert.Single(accepted.Headers.GetValues("Idempotency-Replayed")));
        using var acceptedDocument = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        Assert.Equal(jobId, acceptedDocument.RootElement.GetProperty("parentJobId").GetGuid());
        Assert.Equal(2, acceptedDocument.RootElement.GetProperty("attempt").GetInt32());
    }

    [Theory]
    [InlineData(AgentPromptMemoryAdmissionFailure.QueueFull)]
    [InlineData(AgentPromptMemoryAdmissionFailure.CapacityTimeout)]
    public async Task DurableRetry_HostileDeferralMetricObserver_DoesNotChange503OrCreateChild(
        AgentPromptMemoryAdmissionFailure failure)
    {
        var orchestrator = new RejectingOrchestrator(failure);
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var hostileListener = new MeterListener();
        hostileListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == RetryDeferralMetricName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        hostileListener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("hostile retry-deferral observer"));
        hostileListener.Start();
        using var factory = CreateFactory(
            orchestrator,
            enableSynchronousRuns: false,
            timeProvider);
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/jobs", new
        {
            task = "secret-hostile-retry-observer-prompt-must-not-leak",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var createdDocument = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var jobId = createdDocument.RootElement.GetProperty("jobId").GetGuid();

        var completedAt = await WaitForFailedCompletionAsync(client, jobId);
        timeProvider.SetUtcNow(completedAt);
        using var retry = await client.PostAsync($"/api/jobs/{jobId}/retry", content: null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, retry.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), retry.Headers.RetryAfter?.Delta);
        var body = await retry.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);
        Assert.Equal("agent_job_retry_deferred", problem.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain("secret-hostile-retry-observer-prompt-must-not-leak", body, StringComparison.Ordinal);
        Assert.Equal(1, orchestrator.CallCount);
        Assert.Single(Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly));
    }

    private static async Task<DateTimeOffset> WaitForFailedCompletionAsync(HttpClient client, Guid jobId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var poll = await client.GetAsync($"/api/jobs/{jobId}");
            Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
            using var candidate = JsonDocument.Parse(await poll.Content.ReadAsStringAsync());
            if (candidate.RootElement.GetProperty("status").GetString() == nameof(AgentJobStatus.Failed))
                return candidate.RootElement.GetProperty("completedAt").GetDateTimeOffset();

            await Task.Delay(25);
        }

        throw new Xunit.Sdk.XunitException($"Job {jobId} did not reach Failed within the polling budget.");
    }

    private WebApplicationFactory<Program> CreateFactory(
        IAgentOrchestrator orchestrator,
        bool enableSynchronousRuns,
        TimeProvider? timeProvider = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentJobs:Provider"] = "File",
                    ["AgentJobs:StoragePath"] = _storage,
                    ["AgentJobs:DurablePollIntervalMilliseconds"] = "50",
                    ["AgentConversations:Provider"] = "File",
                    ["AgentJournal:Provider"] = "Disabled",
                    ["AgentApi:EnableSynchronousRuns"] = enableSynchronousRuns.ToString(),
                    ["SourceMutationLock:IdentityMode"] = "Path",
                    ["SourceMutationLock:RequireSignedBindings"] = "false"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentOrchestrator>();
                services.AddSingleton(orchestrator);
                if (timeProvider is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(timeProvider);
                }
            });
        });

    private static MeterListener ListenForMetrics(
        string metricName,
        ConcurrentQueue<Dictionary<string, object?>> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == metricName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            if (measurement != 1)
                return;

            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
                values[tag.Key] = tag.Value;
            measurements.Enqueue(values);
        });
        listener.Start();
        return listener;
    }

    public void Dispose()
    {
        if (!Directory.Exists(_storage))
            return;

        try
        {
            Directory.Delete(_storage, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class RejectingOrchestrator(AgentPromptMemoryAdmissionFailure failure) : IAgentOrchestrator
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) => Reject();

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) => Reject();

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) => Reject();

        private Task<AgentRunResult> Reject()
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromException<AgentRunResult>(new AgentPromptMemoryAdmissionRejectedException(
                failure,
                requestedCharacters: 777123,
                capacityCharacters: 999999));
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private long _utcTicks = utcNow.UtcDateTime.Ticks;

        public override DateTimeOffset GetUtcNow() =>
            new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void SetUtcNow(DateTimeOffset value) =>
            Interlocked.Exchange(ref _utcTicks, value.UtcDateTime.Ticks);

        public void Advance(TimeSpan duration) =>
            Interlocked.Add(ref _utcTicks, duration.Ticks);
    }
}
