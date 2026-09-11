using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Security;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Tools;
using CodingAgent.Infrastructure.Projects;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.IntegrationTests;

public sealed class AgentJobsEndpointTests : IDisposable
{
    private const string CandidateMessage = "feat(agent): fake approval candidate";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "coding-agent-job-tests", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly FakeGitTool _git = new();
    private readonly FakeWorkspaceManager _workspaces = new();

    public AgentJobsEndpointTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentJobs:Provider", "File");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentJobs:Provider"] = "File",
                    ["AgentJobs:StoragePath"] = _storage
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentOrchestrator>();
                services.RemoveAll<IGitTool>();
                services.RemoveAll<IWorkspaceManager>();
                services.AddTransient<IAgentOrchestrator, FakeOrchestrator>();
                services.AddSingleton<IGitTool>(_git);
                services.AddSingleton<IWorkspaceManager>(_workspaces);
            });
        });
        _client = _factory.CreateClient();
    }

    [Fact]
    public async Task JobApi_ExecutesInBackground_PersistsResult_AndStreamsEvents()
    {
        var response = await _client.PostAsJsonAsync("/api/jobs", new
        {
            task = "Add a deterministic feature",
            projectPath = Path.GetTempPath(),
            sourceIdentity = " tenant-a/storage-7/repository-42 ",
            maxParallelism = 2,
            developerCandidateCount = 2,
            requireHumanApproval = false
        });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal(2, created.Request.DeveloperCandidateCount);
        Assert.Equal("tenant-a/storage-7/repository-42", created.Request.SourceIdentity);

        AgentRunJob? completed = null;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            completed = await _client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{created.JobId}", JsonOptions);
            if (completed?.IsTerminal == true) break;
            await Task.Delay(20);
        }

        Assert.NotNull(completed);
        Assert.Equal(AgentJobStatus.Succeeded, completed.Status);
        Assert.Equal(AgentRunStatus.Succeeded, completed.Result?.Status);
        Assert.True(File.Exists(Path.Combine(_storage, $"{created.JobId:N}.json")));

        using var eventsResponse = await _client.GetAsync($"/api/jobs/{created.JobId}/events");
        Assert.Equal(HttpStatusCode.OK, eventsResponse.StatusCode);
        var eventStream = await eventsResponse.Content.ReadAsStringAsync();
        Assert.Contains("job.queued", eventStream);
        Assert.Contains("fake.progress", eventStream);
        Assert.Contains("job.completed", eventStream);
    }


    [Fact]
    public async Task JobApi_ExplicitIdentityModeRejectsMissingIdentityBeforePersistence()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-explicit-identity-tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            using var factory = CreateFactory(
                storage,
                new FakeGitTool(),
                new FakeWorkspaceManager(),
                identityMode: SourceMutationLockIdentityMode.Explicit);
            using var client = factory.CreateClient();
            Assert.Equal(
                SourceMutationLockIdentityMode.Explicit,
                factory.Services.GetRequiredService<SourceMutationLockOptions>().IdentityMode);
            using var response = await client.PostAsJsonAsync("/api/jobs", new
            {
                task = "reject missing stable identity",
                projectPath = Path.GetTempPath(),
                requireHumanApproval = false
            });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("sourceIdentity", body, StringComparison.Ordinal);
            Assert.Empty(Directory.Exists(storage)
                ? Directory.EnumerateFiles(storage, "*.json", SearchOption.TopDirectoryOnly)
                : []);
        }
        finally
        {
            if (Directory.Exists(storage))
                Directory.Delete(storage, recursive: true);
        }
    }

    [Fact]
    public async Task JobApi_SignedBindingRejectsMissingSignatureBeforePersistence()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-signed-binding-tests",
            Guid.NewGuid().ToString("N"));
        try
        {
            using var factory = CreateFactory(
                storage,
                new FakeGitTool(),
                new FakeWorkspaceManager(),
                identityMode: SourceMutationLockIdentityMode.Explicit,
                requireSignedBindings: true,
                bindingSigningKey: new string('k', 32));
            using var client = factory.CreateClient();
            using var response = await client.PostAsJsonAsync("/api/jobs", new
            {
                task = "reject unsigned binding",
                projectPath = Path.GetTempPath(),
                sourceIdentity = "tenant-a/storage-7/repository-42",
                requireHumanApproval = false
            });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("X-Agent-Source-Binding-Signature", body, StringComparison.Ordinal);
            Assert.Empty(Directory.Exists(storage)
                ? Directory.EnumerateFiles(storage, "*.json", SearchOption.TopDirectoryOnly)
                : []);
        }
        finally
        {
            if (Directory.Exists(storage))
                Directory.Delete(storage, recursive: true);
        }
    }

    [Fact]
    public async Task JobApi_ValidSignedBindingIsAcceptedAndNormalizedBeforePersistence()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-signed-binding-tests",
            Guid.NewGuid().ToString("N"));
        var signingKey = new string('k', 32);
        var projectPath = Path.GetTempPath();
        const string suppliedIdentity = "  tenant-a/storage-7/repository-42  ";
        try
        {
            using var factory = CreateFactory(
                storage,
                new FakeGitTool(),
                new FakeWorkspaceManager(),
                identityMode: SourceMutationLockIdentityMode.Explicit,
                requireSignedBindings: true,
                bindingSigningKey: signingKey);
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/jobs")
            {
                Content = JsonContent.Create(new
                {
                    task = "accept signed binding",
                    projectPath,
                    sourceIdentity = suppliedIdentity,
                    requireHumanApproval = false
                })
            };
            request.Headers.TryAddWithoutValidation(
                "X-Agent-Source-Binding-Signature",
                SourceIdentityBindingVerifier.CreateSignature(signingKey, projectPath, suppliedIdentity));
            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var job = await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
            Assert.Equal("tenant-a/storage-7/repository-42", job?.Request.SourceIdentity);
            Assert.Single(Directory.EnumerateFiles(storage, "*.json", SearchOption.TopDirectoryOnly));
        }
        finally
        {
            if (Directory.Exists(storage))
                Directory.Delete(storage, recursive: true);
        }
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("tenant/repo\nforged")]
    public async Task JobApi_InvalidSourceIdentity_ReturnsBadRequest(string sourceIdentity)
    {
        using var response = await _client.PostAsJsonAsync("/api/jobs", new
        {
            task = "Reject an invalid source identity",
            projectPath = Path.GetTempPath(),
            sourceIdentity,
            requireHumanApproval = false
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(Directory.Exists(_storage)
            ? Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly)
            : []);
    }

    [Fact]
    public async Task IdempotencyKey_ConcurrentEquivalentSubmissions_CreateOneJobAndReplayIt()
    {
        const string key = "concurrent-equivalent-submission";
        var payload = new
        {
            task = "Create exactly one idempotent job",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        };

        var responses = await Task.WhenAll(
            PostJobAsync(_client, payload, key),
            PostJobAsync(_client, payload, key));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        var jobs = await Task.WhenAll(responses.Select(response =>
            response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions)));
        Assert.Single(jobs.Select(job => Assert.IsType<AgentRunJob>(job).JobId).Distinct());
        Assert.Equal(
            ["false", "true"],
            responses
                .Select(response => Assert.Single(response.Headers.GetValues("Idempotency-Replayed")))
                .Order(StringComparer.Ordinal)
                .ToArray());
        Assert.Single(Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly));

        foreach (var response in responses) response.Dispose();
    }

    [Fact]
    public async Task RetryIdempotencyKey_ConcurrentEquivalentRequests_CreateOneChildAndReplayIt()
    {
        using var originalResponse = await PostJobAsync(_client, new
        {
            task = "Create one original job for retry idempotency",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        }, "retry-idempotency-original");
        Assert.Equal(HttpStatusCode.Accepted, originalResponse.StatusCode);
        var original = Assert.IsType<AgentRunJob>(
            await originalResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
        await WaitForStatusAsync(_client, original.JobId, AgentJobStatus.Succeeded);

        const string retryKey = "concurrent-equivalent-retry";
        var responses = await Task.WhenAll(
            PostRetryAsync(_client, original.JobId, retryKey),
            PostRetryAsync(_client, original.JobId, retryKey));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        var retries = await Task.WhenAll(responses.Select(response =>
            response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions)));
        var retryJobs = retries.Select(Assert.IsType<AgentRunJob>).ToArray();
        Assert.Single(retryJobs.Select(job => job.JobId).Distinct());
        Assert.All(retryJobs, job =>
        {
            Assert.Equal(original.JobId, job.ParentJobId);
            Assert.Equal(2, job.Attempt);
        });
        Assert.Equal(
            ["false", "true"],
            responses
                .Select(response => Assert.Single(response.Headers.GetValues("Idempotency-Replayed")))
                .Order(StringComparer.Ordinal)
                .ToArray());
        Assert.Equal(2, Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly).Count());

        foreach (var response in responses) response.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_ConcurrentDistinctRequestsForSameParent_CreateSingleSuccessor(bool useDifferentKeys)
    {
        using var originalResponse = await PostJobAsync(_client, new
        {
            task = "Create one original job for retry successor uniqueness",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        }, $"retry-successor-original-{useDifferentKeys}");
        Assert.Equal(HttpStatusCode.Accepted, originalResponse.StatusCode);
        var original = Assert.IsType<AgentRunJob>(
            await originalResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
        await WaitForStatusAsync(_client, original.JobId, AgentJobStatus.Succeeded);

        var requests = useDifferentKeys
            ? new[]
            {
                PostRetryAsync(_client, original.JobId, "retry-successor-first"),
                PostRetryAsync(_client, original.JobId, "retry-successor-second")
            }
            : new[]
            {
                _client.PostAsync($"/api/jobs/{original.JobId}/retry", content: null),
                _client.PostAsync($"/api/jobs/{original.JobId}/retry", content: null)
            };
        var responses = await Task.WhenAll(requests);

        Assert.Equal(
            [HttpStatusCode.Accepted, HttpStatusCode.Conflict],
            responses.Select(response => response.StatusCode).Order().ToArray());

        var accepted = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Accepted);
        var child = Assert.IsType<AgentRunJob>(
            await accepted.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
        Assert.Equal(original.JobId, child.ParentJobId);
        Assert.Equal(2, child.Attempt);
        Assert.Equal("false", Assert.Single(accepted.Headers.GetValues("Idempotency-Replayed")));

        var conflict = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.False(conflict.Headers.Contains("Idempotency-Replayed"));
        var problem = Assert.IsType<Microsoft.AspNetCore.Mvc.ProblemDetails>(
            await conflict.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>());
        Assert.Equal((int)HttpStatusCode.Conflict, problem.Status);
        Assert.Equal(
            "agent_job_retry_successor_exists",
            Assert.IsType<JsonElement>(problem.Extensions["code"]).GetString());
        Assert.Equal(2, Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly).Count());

        foreach (var response in responses) response.Dispose();
    }

    [Fact]
    public async Task RetryIdempotencyKey_SameKeyForDifferentParents_ReturnsConflictWithoutCreatingChild()
    {
        async Task<AgentRunJob> CreateCompletedParentAsync(string task, string key)
        {
            using var response = await PostJobAsync(_client, new
            {
                task,
                projectPath = Path.GetTempPath(),
                requireHumanApproval = false
            }, key);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var parent = Assert.IsType<AgentRunJob>(
                await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
            return await WaitForStatusAsync(_client, parent.JobId, AgentJobStatus.Succeeded);
        }

        var firstParent = await CreateCompletedParentAsync(
            "first parent for retry idempotency conflict",
            "retry-conflict-parent-one");
        var secondParent = await CreateCompletedParentAsync(
            "second parent for retry idempotency conflict",
            "retry-conflict-parent-two");
        const string retryKey = "retry-key-must-bind-one-parent";

        using var accepted = await PostRetryAsync(_client, firstParent.JobId, retryKey);
        using var conflict = await PostRetryAsync(_client, secondParent.JobId, retryKey);

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("false", Assert.Single(accepted.Headers.GetValues("Idempotency-Replayed")));
        var child = Assert.IsType<AgentRunJob>(
            await accepted.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
        Assert.Equal(firstParent.JobId, child.ParentJobId);
        Assert.Equal(2, child.Attempt);

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var problem = await conflict.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>();
        Assert.Equal((int)HttpStatusCode.Conflict, problem?.Status);
        Assert.Equal("Idempotency-Key 已用于不同任务提交", problem?.Title);
        Assert.False(conflict.Headers.Contains("Idempotency-Replayed"));
        Assert.Equal(3, Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly).Count());
    }

    [Fact]
    public async Task RetryIdempotencyKey_InvalidOrMultipleValues_ReturnBadRequestWithoutPersistence()
    {
        using var originalResponse = await PostJobAsync(_client, new
        {
            task = "validate retry idempotency header",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        }, "retry-invalid-header-parent");
        Assert.Equal(HttpStatusCode.Accepted, originalResponse.StatusCode);
        var original = Assert.IsType<AgentRunJob>(
            await originalResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
        await WaitForStatusAsync(_client, original.JobId, AgentJobStatus.Succeeded);

        foreach (var invalidKey in new[] { "   ", new string('k', 257), new string('界', 86) })
        {
            using var response = await PostRetryAsync(_client, original.JobId, invalidKey);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(response.Headers.Contains("Idempotency-Replayed"));
        }

        using var multiple = await PostRetryAsync(_client, original.JobId, ["first", "second"]);
        Assert.Equal(HttpStatusCode.BadRequest, multiple.StatusCode);
        Assert.False(multiple.Headers.Contains("Idempotency-Replayed"));
        Assert.Single(Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task RetryIdempotencyKey_FileRestart_ReplaysSameChildAndPersistsOnlyDigests()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-retry-idempotency-restart",
            Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        var retryKey = "raw-retry-secret-" + Guid.NewGuid().ToString("N");
        Guid parentJobId;
        Guid childJobId;
        try
        {
            using (var firstFactory = CreateFactory(storage, git, workspaces))
            using (var firstClient = firstFactory.CreateClient())
            {
                using var originalResponse = await PostJobAsync(firstClient, new
                {
                    task = "persist a retry idempotency replay across restart",
                    projectPath = Path.GetTempPath(),
                    requireHumanApproval = false
                }, "retry-restart-parent");
                Assert.Equal(HttpStatusCode.Accepted, originalResponse.StatusCode);
                var original = Assert.IsType<AgentRunJob>(
                    await originalResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
                parentJobId = original.JobId;
                await WaitForStatusAsync(firstClient, parentJobId, AgentJobStatus.Succeeded);

                using var firstRetry = await PostRetryAsync(firstClient, parentJobId, retryKey);
                Assert.Equal(HttpStatusCode.Accepted, firstRetry.StatusCode);
                Assert.Equal("false", Assert.Single(firstRetry.Headers.GetValues("Idempotency-Replayed")));
                var child = Assert.IsType<AgentRunJob>(
                    await firstRetry.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
                childJobId = child.JobId;
                Assert.Equal(parentJobId, child.ParentJobId);
                Assert.Equal(2, child.Attempt);
                await WaitForStatusAsync(firstClient, childJobId, AgentJobStatus.Succeeded);
            }

            var persistedJson = await File.ReadAllTextAsync(Path.Combine(storage, $"{childJobId:N}.json"));
            Assert.DoesNotContain(retryKey, persistedJson, StringComparison.Ordinal);
            using (var document = JsonDocument.Parse(persistedJson))
            {
                var idempotency = document.RootElement.GetProperty("idempotency");
                Assert.Matches("^[0-9a-f]{64}$", idempotency.GetProperty("keyHash").GetString());
                Assert.Matches("^[0-9a-f]{64}$", idempotency.GetProperty("requestHash").GetString());
            }

            using var secondFactory = CreateFactory(storage, git, workspaces);
            using var secondClient = secondFactory.CreateClient();
            using var replay = await PostRetryAsync(secondClient, parentJobId, retryKey);

            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
            var replayedChild = Assert.IsType<AgentRunJob>(
                await replay.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
            Assert.Equal(childJobId, replayedChild.JobId);
            Assert.Equal(parentJobId, replayedChild.ParentJobId);
            Assert.Equal(2, replayedChild.Attempt);
            Assert.Equal(2, Directory.EnumerateFiles(storage, "*.json", SearchOption.TopDirectoryOnly).Count());
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task Retry_WhenQueueIsFull_Returns429WithRetryAfterWithoutCreatingChild()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-retry-queue-full",
            Guid.NewGuid().ToString("N"));
        var orchestrator = new CapacityBlockingOrchestrator();
        try
        {
            using var factory = CreateFactory(
                storage,
                new FakeGitTool(),
                new FakeWorkspaceManager(),
                orchestrator: orchestrator,
                maxQueueDepth: 1);
            using var client = factory.CreateClient();

            using var originalResponse = await PostJobAsync(client, new
            {
                task = "complete before capacity test",
                projectPath = Path.GetTempPath(),
                requireHumanApproval = false
            }, "retry-queue-full-parent");
            Assert.Equal(HttpStatusCode.Accepted, originalResponse.StatusCode);
            var original = Assert.IsType<AgentRunJob>(
                await originalResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
            await WaitForStatusAsync(client, original.JobId, AgentJobStatus.Succeeded);

            using var blockerResponse = await PostJobAsync(client, new
            {
                task = CapacityBlockingOrchestrator.BlockingTask,
                projectPath = Path.GetTempPath(),
                requireHumanApproval = false
            }, "retry-queue-full-blocker");
            Assert.Equal(HttpStatusCode.Accepted, blockerResponse.StatusCode);
            var blocker = Assert.IsType<AgentRunJob>(
                await blockerResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
            await orchestrator.BlockingCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            using var retry = await PostRetryAsync(client, original.JobId, "retry-queue-full-child");

            Assert.Equal(HttpStatusCode.TooManyRequests, retry.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(30), retry.Headers.RetryAfter?.Delta);
            var problem = await retry.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>();
            Assert.Equal((int)HttpStatusCode.TooManyRequests, problem?.Status);
            Assert.Equal("Agent 任务队列已满", problem?.Title);
            Assert.False(retry.Headers.Contains("Idempotency-Replayed"));
            Assert.Equal(2, Directory.EnumerateFiles(storage, "*.json", SearchOption.TopDirectoryOnly).Count());

            orchestrator.ReleaseBlockingCall();
            await WaitForStatusAsync(client, blocker.JobId, AgentJobStatus.Succeeded);
        }
        finally
        {
            orchestrator.ReleaseBlockingCall();
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task Retry_ExistingSuccessorWinsOverFullLocalCapacity()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-retry-successor-capacity-order",
            Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        Guid parentJobId;
        var blockingOrchestrator = new CapacityBlockingOrchestrator();
        try
        {
            using (var parentFactory = CreateFactory(storage, git, workspaces, maxQueueDepth: 1))
            using (var parentClient = parentFactory.CreateClient())
            {
                using var parentResponse = await PostJobAsync(parentClient, new
                {
                    task = CapacityBlockingOrchestrator.BlockingTask,
                    projectPath = Path.GetTempPath(),
                    requireHumanApproval = false
                }, "retry-successor-capacity-parent");
                Assert.Equal(HttpStatusCode.Accepted, parentResponse.StatusCode);
                parentJobId = Assert.IsType<AgentRunJob>(
                    await parentResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions)).JobId;
                await WaitForStatusAsync(parentClient, parentJobId, AgentJobStatus.Succeeded);
            }

            using var retryFactory = CreateFactory(
                storage,
                git,
                workspaces,
                orchestrator: blockingOrchestrator,
                maxQueueDepth: 1);
            using var retryClient = retryFactory.CreateClient();
            using var firstRetry = await PostRetryAsync(
                retryClient,
                parentJobId,
                "retry-successor-capacity-first");
            Assert.Equal(HttpStatusCode.Accepted, firstRetry.StatusCode);
            var child = Assert.IsType<AgentRunJob>(
                await firstRetry.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
            await blockingOrchestrator.BlockingCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            using var secondRetry = await PostRetryAsync(
                retryClient,
                parentJobId,
                "retry-successor-capacity-second");
            blockingOrchestrator.ReleaseBlockingCall();

            Assert.Equal(HttpStatusCode.Conflict, secondRetry.StatusCode);
            var problem = await secondRetry.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>();
            Assert.Equal("urn:coding-agent:problem:retry-successor-exists", problem?.Type);
            var code = Assert.IsType<JsonElement>(problem!.Extensions["code"]);
            Assert.Equal(
                AgentJobRetrySuccessorExistsException.FailureCode,
                code.GetString());
            Assert.Equal(2, Directory.EnumerateFiles(storage, "*.json", SearchOption.TopDirectoryOnly).Count());
            Assert.True(File.Exists(Path.Combine(storage, $"{child.JobId:N}.json")));
        }
        finally
        {
            blockingOrchestrator.ReleaseBlockingCall();
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task Retry_WhenLineageAttemptBudgetIsExhausted_ReturnsStableNonRetryable409()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-retry-attempt-budget",
            Guid.NewGuid().ToString("N"));
        try
        {
            var measurements = new ConcurrentQueue<long>();
            using var listener = ListenForCounter(
                AgentDiagnostics.JobRetryAttemptLimitRejectionMetricName,
                measurements);
            using var factory = CreateFactory(
                storage,
                new FakeGitTool(),
                new FakeWorkspaceManager(),
                maxAttemptsPerLineage: 2);
            using var client = factory.CreateClient();
            using var rootResponse = await PostJobAsync(client, new
            {
                task = "retry attempt budget root",
                projectPath = Path.GetTempPath(),
                requireHumanApproval = false
            }, "retry-attempt-budget-root");
            Assert.Equal(HttpStatusCode.Accepted, rootResponse.StatusCode);
            var root = Assert.IsType<AgentRunJob>(
                await rootResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
            await WaitForStatusAsync(client, root.JobId, AgentJobStatus.Succeeded);

            using var childResponse = await PostRetryAsync(
                client,
                root.JobId,
                "retry-attempt-budget-child");
            Assert.Equal(HttpStatusCode.Accepted, childResponse.StatusCode);
            var child = Assert.IsType<AgentRunJob>(
                await childResponse.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
            Assert.Equal(2, child.Attempt);
            await WaitForStatusAsync(client, child.JobId, AgentJobStatus.Succeeded);

            using var rejected = await PostRetryAsync(
                client,
                child.JobId,
                "retry-attempt-budget-exhausted");
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            var problem = Assert.IsType<Microsoft.AspNetCore.Mvc.ProblemDetails>(
                await rejected.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>());
            Assert.Equal("urn:coding-agent:problem:retry-attempt-limit", problem.Type);
            Assert.Equal(
                AgentJobRetryAttemptLimitReachedException.PublicDetail,
                problem.Detail);
            Assert.Equal(
                AgentJobRetryAttemptLimitReachedException.FailureCode,
                Assert.IsType<JsonElement>(problem.Extensions["code"]).GetString());
            Assert.Equal(
                2,
                Assert.IsType<JsonElement>(problem.Extensions["maxAttemptsPerLineage"]).GetInt32());
            Assert.False(Assert.IsType<JsonElement>(problem.Extensions["retryable"]).GetBoolean());
            Assert.Contains(1, measurements);
            Assert.Equal(2, Directory.EnumerateFiles(storage, "*.json", SearchOption.TopDirectoryOnly).Count());
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task IdempotencyKey_SameKeyWithDifferentPayload_ReturnsConflict()
    {
        const string key = "same-key-different-payload";
        using var first = await PostJobAsync(_client, new
        {
            task = "first semantic request",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        }, key);
        using var conflicting = await PostJobAsync(_client, new
        {
            task = "different semantic request",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        }, key);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);
        var problem = await conflicting.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>();
        Assert.Equal((int)HttpStatusCode.Conflict, problem?.Status);
        Assert.Single(Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task IdempotencyKey_PersistsOnlyDigest_AndReplaysAfterRestart()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-idempotency-restart", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        var key = "raw-secret-key-" + Guid.NewGuid().ToString("N");
        var payload = new
        {
            task = "survive an API restart",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        };
        Guid jobId;
        try
        {
            using (var firstFactory = CreateFactory(storage, git, workspaces))
            using (var firstClient = firstFactory.CreateClient())
            using (var first = await PostJobAsync(firstClient, payload, key))
            {
                Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
                Assert.Equal("false", Assert.Single(first.Headers.GetValues("Idempotency-Replayed")));
                jobId = Assert.IsType<AgentRunJob>(
                    await first.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions)).JobId;
            }

            var persistedJson = await File.ReadAllTextAsync(Path.Combine(storage, $"{jobId:N}.json"));
            Assert.DoesNotContain(key, persistedJson, StringComparison.Ordinal);
            using (var document = JsonDocument.Parse(persistedJson))
            {
                var idempotency = document.RootElement.GetProperty("idempotency");
                Assert.Equal(64, idempotency.GetProperty("keyHash").GetString()?.Length);
                Assert.Equal(64, idempotency.GetProperty("requestHash").GetString()?.Length);
            }

            using var secondFactory = CreateFactory(storage, git, workspaces);
            using var secondClient = secondFactory.CreateClient();
            using var replay = await PostJobAsync(secondClient, payload, key);
            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
            var replayedJob = Assert.IsType<AgentRunJob>(
                await replay.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions));
            Assert.Equal(jobId, replayedJob.JobId);
            Assert.Single(Directory.EnumerateFiles(storage, "*.json", SearchOption.TopDirectoryOnly));
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task IdempotencyKey_InvalidOrMultipleValues_ReturnBadRequest()
    {
        var payload = new
        {
            task = "validate idempotency header",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = false
        };

        foreach (var invalidKey in new[] { "   ", new string('k', 257), new string('界', 86) })
        {
            using var response = await PostJobAsync(_client, payload, invalidKey);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        using var multiple = await PostJobAsync(_client, payload, ["first", "second"]);
        Assert.Equal(HttpStatusCode.BadRequest, multiple.StatusCode);
        Assert.Empty(Directory.EnumerateFiles(_storage, "*.json", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task ApprovalApi_DurableIdempotency_RequiresCanonicalSingleHeaderBeforeMutation()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-approval-idempotency-header",
            Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(
                storage,
                git,
                workspaces,
                ApprovalIntegrationMode.CherryPick);
            using var factory = CreateFactory(
                storage,
                git,
                workspaces,
                requireIdempotencyKeyForMutations: true);
            using var client = factory.CreateClient();

            using (var missingApprove = await client.PostAsJsonAsync(
                       $"/api/jobs/{jobId}/approve",
                       new { integrationMode = "cherryPick" }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, missingApprove.StatusCode);
                Assert.False(missingApprove.Headers.Contains("Idempotency-Replayed"));
            }

            foreach (var invalidKey in new[]
                     {
                         "   ",
                         "comma,separated",
                         new string('k', 257),
                         new string('界', 86)
                     })
            {
                using var response = await PostApproveAsync(
                    client,
                    jobId,
                    "cherryPick",
                    invalidKey);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.False(response.Headers.Contains("Idempotency-Replayed"));
            }

            using (var multiple = await PostApproveAsync(
                       client,
                       jobId,
                       "cherryPick",
                       ["first", "second"]))
            {
                Assert.Equal(HttpStatusCode.BadRequest, multiple.StatusCode);
                Assert.False(multiple.Headers.Contains("Idempotency-Replayed"));
            }

            using (var missingReject = await client.PostAsync(
                       $"/api/jobs/{jobId}/reject",
                       content: null))
            {
                Assert.Equal(HttpStatusCode.BadRequest, missingReject.StatusCode);
                Assert.False(missingReject.Headers.Contains("Idempotency-Replayed"));
            }

            var persisted = await ReadPersistedSnapshotAsync(storage, jobId);
            Assert.Equal(AgentJobStatus.AwaitingApproval, persisted.Job.Status);
            Assert.Null(persisted.Job.Result?.Approval?.DecisionOperationId);
            Assert.Null(persisted.DecisionIdempotency);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalApi_DurableIdempotency_ReplaysAcrossRestartAndRejectsRequestDrift()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-approval-idempotency-replay",
            Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        const string rawKey = "approval-durable-replay-key";
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(
                storage,
                git,
                workspaces,
                ApprovalIntegrationMode.CherryPick);

            AgentRunJob firstJob;
            AgentJobSnapshot firstSnapshot;
            using (var firstFactory = CreateFactory(
                       storage,
                       git,
                       workspaces,
                       requireIdempotencyKeyForMutations: true))
            using (var firstClient = firstFactory.CreateClient())
            using (var first = await PostApproveAsync(
                       firstClient,
                       jobId,
                       "cherryPick",
                       rawKey))
            {
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);
                Assert.Equal(
                    "false",
                    Assert.Single(first.Headers.GetValues("Idempotency-Replayed")));
                firstJob = (await first.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!;
                firstSnapshot = await ReadPersistedSnapshotAsync(storage, jobId);
            }

            Assert.Equal(AgentJobStatus.Succeeded, firstJob.Status);
            Assert.Equal("approved", firstJob.Result?.Approval?.Decision);
            Assert.NotNull(firstJob.Result?.Approval?.DecisionOperationId);
            Assert.NotNull(firstJob.Result?.Approval?.DecisionStartedAt);
            Assert.NotNull(firstJob.Result?.Approval?.DecidedAt);
            var firstDecisionEvent = Assert.Single(
                firstSnapshot.Events,
                item => item.Progress.EventType == "approval.integration.started");
            Assert.NotNull(firstSnapshot.DecisionIdempotency);
            Assert.Equal(1, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);

            using var restartedFactory = CreateFactory(
                storage,
                git,
                workspaces,
                requireIdempotencyKeyForMutations: true);
            using var restartedClient = restartedFactory.CreateClient();
            using (var replay = await PostApproveAsync(
                       restartedClient,
                       jobId,
                       "cherryPick",
                       rawKey))
            {
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal(
                    "true",
                    Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
                var replayed = await replay.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
                Assert.Equal(
                    firstJob.Result?.Approval?.DecisionOperationId,
                    replayed?.Result?.Approval?.DecisionOperationId);
                Assert.Equal(
                    firstJob.Result?.Approval?.DecisionStartedAt,
                    replayed?.Result?.Approval?.DecisionStartedAt);
                Assert.Equal(
                    firstJob.Result?.Approval?.DecidedAt,
                    replayed?.Result?.Approval?.DecidedAt);
            }

            var afterReplay = await ReadPersistedSnapshotAsync(storage, jobId);
            var replayDecisionEvent = Assert.Single(
                afterReplay.Events,
                item => item.Progress.EventType == "approval.integration.started");
            Assert.Equal(firstSnapshot.Events.Count, afterReplay.Events.Count);
            Assert.Equal(firstDecisionEvent.Sequence, replayDecisionEvent.Sequence);
            Assert.Equal(firstDecisionEvent.Progress.Timestamp, replayDecisionEvent.Progress.Timestamp);
            Assert.Equal(1, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);

            using (var changedAction = await PostRejectAsync(restartedClient, jobId, rawKey))
            {
                Assert.Equal(HttpStatusCode.Conflict, changedAction.StatusCode);
                Assert.False(changedAction.Headers.Contains("Idempotency-Replayed"));
            }
            using (var changedMode = await PostApproveAsync(
                       restartedClient,
                       jobId,
                       "commitOnly",
                       rawKey))
            {
                Assert.Equal(HttpStatusCode.Conflict, changedMode.StatusCode);
                Assert.False(changedMode.Headers.Contains("Idempotency-Replayed"));
            }
            using (var differentKey = await PostApproveAsync(
                       restartedClient,
                       jobId,
                       "cherryPick",
                       "approval-different-key"))
            {
                Assert.Equal(HttpStatusCode.Conflict, differentKey.StatusCode);
                Assert.False(differentKey.Headers.Contains("Idempotency-Replayed"));
            }

            var persistedJson = await File.ReadAllTextAsync(
                Path.Combine(storage, $"{jobId:N}.json"));
            Assert.DoesNotContain(rawKey, persistedJson, StringComparison.Ordinal);
            Assert.Equal(1, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task RejectionApi_DurableIdempotency_ReplaysAcrossRestartWithoutRepeatingCleanup()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-rejection-idempotency-replay",
            Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        const string rawKey = "rejection-durable-replay-key";
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(
                storage,
                git,
                workspaces,
                ApprovalIntegrationMode.CommitOnly);

            AgentRunJob firstJob;
            using (var firstFactory = CreateFactory(
                       storage,
                       git,
                       workspaces,
                       requireIdempotencyKeyForMutations: true))
            using (var firstClient = firstFactory.CreateClient())
            using (var first = await PostRejectAsync(firstClient, jobId, rawKey))
            {
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);
                Assert.Equal(
                    "false",
                    Assert.Single(first.Headers.GetValues("Idempotency-Replayed")));
                firstJob = (await first.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!;
            }

            Assert.Equal(AgentJobStatus.Cancelled, firstJob.Status);
            Assert.Equal("rejected", firstJob.Result?.Approval?.Decision);
            Assert.NotNull(firstJob.Result?.Approval?.DecisionOperationId);
            Assert.Equal(1, workspaces.DeleteCalls);
            Assert.Equal(0, git.CherryPickCalls);

            using var restartedFactory = CreateFactory(
                storage,
                git,
                workspaces,
                requireIdempotencyKeyForMutations: true);
            using var restartedClient = restartedFactory.CreateClient();
            using (var replay = await PostRejectAsync(restartedClient, jobId, rawKey))
            {
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal(
                    "true",
                    Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
                var replayed = await replay.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
                Assert.Equal(
                    firstJob.Result?.Approval?.DecisionOperationId,
                    replayed?.Result?.Approval?.DecisionOperationId);
                Assert.Equal(
                    firstJob.Result?.Approval?.DecisionStartedAt,
                    replayed?.Result?.Approval?.DecisionStartedAt);
                Assert.Equal(
                    firstJob.Result?.Approval?.DecidedAt,
                    replayed?.Result?.Approval?.DecidedAt);
            }

            using var changedAction = await PostApproveAsync(
                restartedClient,
                jobId,
                "commitOnly",
                rawKey);
            Assert.Equal(HttpStatusCode.Conflict, changedAction.StatusCode);
            Assert.Equal(1, workspaces.DeleteCalls);
            Assert.Equal(0, git.CherryPickCalls);

            var persistedJson = await File.ReadAllTextAsync(
                Path.Combine(storage, $"{jobId:N}.json"));
            Assert.DoesNotContain(rawKey, persistedJson, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalApi_KeyedDecisionUnsupportedStoreFails503BeforeMutation()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-approval-idempotency-unavailable",
            Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(
                storage,
                git,
                workspaces,
                ApprovalIntegrationMode.CherryPick);
            using var factory = CreateFactory(
                storage,
                git,
                workspaces,
                requireIdempotencyKeyForMutations: true,
                jobStoreOverride: new NonDecisionIdempotentStore(storage));
            using var client = factory.CreateClient();
            using var response = await PostApproveAsync(
                client,
                jobId,
                "cherryPick",
                "unsupported-store-key");

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.False(response.Headers.Contains("Idempotency-Replayed"));
            var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
            Assert.Equal("审批请求幂等存储不可用", problem?.Title);

            var persisted = await ReadPersistedSnapshotAsync(storage, jobId);
            Assert.Equal(AgentJobStatus.AwaitingApproval, persisted.Job.Status);
            Assert.Null(persisted.Job.Result?.Approval?.DecisionOperationId);
            Assert.Null(persisted.DecisionIdempotency);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }


    [Fact]
    public async Task ApprovalApi_DurableIdempotency_LocalRecoveryCannotBypassPublishedDecisionLock()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-approval-idempotency-decision-lock",
            Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new BlockingFirstArchiveWorkspaceManager();
        try
        {
            using var factory = CreateFactory(
                storage,
                git,
                workspaces,
                requireIdempotencyKeyForMutations: true);
            using var client = factory.CreateClient();
            using var created = await PostJobAsync(client, new
            {
                task = "validate durable decision lock publication",
                projectPath = Path.GetTempPath(),
                sourceIdentity = "tenant-a/storage-7/repository-42",
                requireHumanApproval = true,
                approvalMode = "commitOnly"
            }, "decision-lock-create-key");
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var jobId = (await created.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!.JobId;
            await WaitForStatusAsync(client, jobId, AgentJobStatus.AwaitingApproval);

            var approvalTask = PostApproveAsync(
                client,
                jobId,
                "commitOnly",
                "decision-lock-approval-key");
            await workspaces.FirstArchiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                await Task.Delay(200);
                Assert.Equal(1, workspaces.ArchiveCalls);
            }
            finally
            {
                workspaces.ReleaseFirstArchive();
            }

            using var response = await approvalTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await Task.Delay(100);
            Assert.Equal(1, workspaces.ArchiveCalls);
        }
        finally
        {
            workspaces.ReleaseFirstArchive();
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }
    [Fact]
    public async Task ApprovalApi_DurableIdempotency_IsPrincipalScopedAndConcealsForeignJobs()
    {
        var storage = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-approval-idempotency-owner",
            Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        const string primaryApiKey = "primary-agent-api-key-0000000000000001";
        const string secondaryApiKey = "secondary-agent-api-key-0000000000001";
        const string sharedCreateKey = "principal-scoped-create-key";
        const string sharedDecisionKey = "principal-scoped-decision-key";
        var credentials = new[]
        {
            new AgentApiCredentialOptions
            {
                ApiKey = primaryApiKey,
                CredentialIdSha256 = new string('c', 64),
                TenantIdSha256 = new string('a', 64),
                PrincipalIdSha256 = new string('b', 64),
                Scopes =
                [
                    AgentApiScope.JobsSubmit,
                    AgentApiScope.JobsRead,
                    AgentApiScope.JobsControl
                ]
            },
            new AgentApiCredentialOptions
            {
                ApiKey = secondaryApiKey,
                CredentialIdSha256 = new string('f', 64),
                TenantIdSha256 = new string('d', 64),
                PrincipalIdSha256 = new string('e', 64),
                Scopes =
                [
                    AgentApiScope.JobsSubmit,
                    AgentApiScope.JobsRead,
                    AgentApiScope.JobsControl
                ]
            }
        };

        try
        {
            using var factory = CreateFactory(
                storage,
                git,
                workspaces,
                requireIdempotencyKeyForMutations: true,
                apiCredentials: credentials);
            using var primaryClient = factory.CreateClient();
            primaryClient.DefaultRequestHeaders.Add("X-Agent-Api-Key", primaryApiKey);
            using var secondaryClient = factory.CreateClient();
            secondaryClient.DefaultRequestHeaders.Add("X-Agent-Api-Key", secondaryApiKey);
            var payload = new
            {
                task = "validate principal-scoped approval idempotency",
                projectPath = Path.GetTempPath(),
                sourceIdentity = "tenant-a/storage-7/repository-42",
                requireHumanApproval = true,
                approvalMode = "commitOnly"
            };

            Guid primaryJobId;
            using (var created = await PostJobAsync(primaryClient, payload, sharedCreateKey))
            {
                Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
                primaryJobId = (await created.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!.JobId;
            }
            await WaitForStatusAsync(primaryClient, primaryJobId, AgentJobStatus.AwaitingApproval);

            using (var concealed = await PostApproveAsync(
                       secondaryClient,
                       primaryJobId,
                       "commitOnly",
                       sharedDecisionKey))
            {
                Assert.Equal(HttpStatusCode.NotFound, concealed.StatusCode);
            }

            using (var primaryDecision = await PostApproveAsync(
                       primaryClient,
                       primaryJobId,
                       "commitOnly",
                       sharedDecisionKey))
            {
                Assert.Equal(HttpStatusCode.OK, primaryDecision.StatusCode);
                Assert.Equal(
                    "false",
                    Assert.Single(primaryDecision.Headers.GetValues("Idempotency-Replayed")));
            }

            Guid secondaryJobId;
            using (var created = await PostJobAsync(secondaryClient, payload, sharedCreateKey))
            {
                Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
                secondaryJobId = (await created.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!.JobId;
            }
            Assert.NotEqual(primaryJobId, secondaryJobId);
            await WaitForStatusAsync(secondaryClient, secondaryJobId, AgentJobStatus.AwaitingApproval);

            using (var secondaryDecision = await PostApproveAsync(
                       secondaryClient,
                       secondaryJobId,
                       "commitOnly",
                       sharedDecisionKey))
            {
                Assert.Equal(HttpStatusCode.OK, secondaryDecision.StatusCode);
                Assert.Equal(
                    "false",
                    Assert.Single(secondaryDecision.Headers.GetValues("Idempotency-Replayed")));
            }

            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(2, workspaces.ArchiveCalls);
            var primaryJson = await File.ReadAllTextAsync(
                Path.Combine(storage, $"{primaryJobId:N}.json"));
            var secondaryJson = await File.ReadAllTextAsync(
                Path.Combine(storage, $"{secondaryJobId:N}.json"));
            Assert.DoesNotContain(sharedDecisionKey, primaryJson, StringComparison.Ordinal);
            Assert.DoesNotContain(sharedDecisionKey, secondaryJson, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalApi_LegacySourceWaitWithoutWaitState_RemainsApprovable()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-legacy-source-wait", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(
                storage,
                git,
                workspaces,
                ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job => job.WaitState = null);

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            using var response = await client.PostAsJsonAsync(
                $"/api/jobs/{jobId}/approve",
                new { integrationMode = "cherryPick" });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var approved = await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
            Assert.Equal(AgentJobStatus.Succeeded, approved?.Status);
            Assert.Equal("approved", approved?.Result?.Approval?.Decision);
            Assert.Null(approved?.WaitState);
            Assert.Equal(1, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalApi_CommandExecutionWaitRejectsSourceApproveAndRejectWithoutSideEffects()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-command-wait-conflict", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(
                storage,
                git,
                workspaces,
                ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job =>
                job.WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.CommandExecution });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            using var approve = await client.PostAsJsonAsync(
                $"/api/jobs/{jobId}/approve",
                new { integrationMode = "cherryPick" });
            using var reject = await client.PostAsync($"/api/jobs/{jobId}/reject", null);

            Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, reject.StatusCode);
            var snapshot = await client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{jobId}", JsonOptions);
            Assert.Equal(AgentJobStatus.AwaitingApproval, snapshot?.Status);
            Assert.Equal(AgentJobWaitKind.CommandExecution, snapshot?.WaitState?.Kind);
            Assert.Null(snapshot?.Result?.Approval?.DecisionOperationId);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalApi_AcceptsHumanApproval_ApprovesRejectsAndIsIdempotent()
    {
        var approvedJob = await CreateApprovalJobAsync(ApprovalIntegrationMode.CherryPick);

        var approve = await _client.PostAsJsonAsync($"/api/jobs/{approvedJob.JobId}/approve", new { integrationMode = "cherryPick" });
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var approved = await approve.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        Assert.Equal(AgentJobStatus.Succeeded, approved?.Status);
        Assert.Equal("approved", approved?.Result?.Approval?.Decision);
        Assert.Null(approved?.WaitState);
        Assert.Equal(ApprovalGitEvidence.DecisionVersion, approved?.Result?.Approval?.DecisionJournalVersion);
        Assert.Equal(ApprovalGitEvidence.IntegrationVersion, approved?.Result?.Approval?.IntegrationCommitEvidenceVersion);
        Assert.True(ApprovalGitEvidence.IsSha256(approved?.Result?.Approval?.IntegrationCommitIdentityHash));
        Assert.Equal(1, _git.CherryPickCalls);
        Assert.Equal(1, _workspaces.DeleteCalls);

        var approveAgain = await _client.PostAsJsonAsync($"/api/jobs/{approvedJob.JobId}/approve", new { integrationMode = "cherryPick" });
        Assert.Equal(HttpStatusCode.OK, approveAgain.StatusCode);
        Assert.Equal(1, _git.CherryPickCalls);
        Assert.Equal(1, _workspaces.DeleteCalls);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsync($"/api/jobs/{approvedJob.JobId}/reject", null)).StatusCode);

        var rejectedJob = await CreateApprovalJobAsync(ApprovalIntegrationMode.CommitOnly);
        var reject = await _client.PostAsync($"/api/jobs/{rejectedJob.JobId}/reject", null);
        Assert.Equal(HttpStatusCode.OK, reject.StatusCode);
        var rejected = await reject.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        Assert.Equal(AgentJobStatus.Cancelled, rejected?.Status);
        Assert.Equal("rejected", rejected?.Result?.Approval?.Decision);
        Assert.Null(rejected?.WaitState);
        Assert.Equal(2, _workspaces.DeleteCalls);

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/jobs/{rejectedJob.JobId}/reject", null)).StatusCode);
        Assert.Equal(2, _workspaces.DeleteCalls);
    }

    [Fact]
    public async Task CommitOnlyApproval_ArchivesWorktreeAndKeepsDistinctDecisionPhase()
    {
        var job = await CreateApprovalJobAsync(ApprovalIntegrationMode.CommitOnly);

        var response = await _client.PostAsJsonAsync(
            $"/api/jobs/{job.JobId}/approve",
            new { integrationMode = "commitOnly" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var approved = await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);

        Assert.Equal(AgentJobStatus.Succeeded, approved?.Status);
        Assert.Equal("approved", approved?.Result?.Approval?.Decision);
        Assert.Equal(ApprovalDecisionPhase.WorkspaceArchived, approved?.Result?.Approval?.DecisionPhase);
        Assert.Equal(1, _workspaces.ArchiveCalls);
        Assert.Equal(0, _workspaces.DeleteCalls);
        Assert.Equal(0, _git.CherryPickCalls);

        var second = await _client.PostAsJsonAsync(
            $"/api/jobs/{job.JobId}/approve",
            new { integrationMode = "commitOnly" });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, _workspaces.ArchiveCalls);
    }
    [Fact]
    public async Task ApprovalApi_PartialV2CandidateEvidence_FailsClosedWithoutJournalDowngrade()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                var checkpoint = job.Result?.Approval ?? throw new InvalidOperationException("Approval checkpoint missing.");
                Assert.Equal(ApprovalGitEvidence.CandidateVersion, checkpoint.CandidateCommitEvidenceVersion);
                checkpoint.CandidateCommitMessageHash = null;
            });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            using var response = await client.PostAsJsonAsync(
                $"/api/jobs/{jobId}/approve",
                new { integrationMode = "cherryPick" });

            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var failed = await WaitForStatusAsync(client, jobId, AgentJobStatus.Failed);
            Assert.Equal(ApprovalGitEvidence.DecisionVersion, failed.Result?.Approval?.DecisionJournalVersion);
            Assert.Equal("recovery-required", failed.Result?.Approval?.Decision);
            Assert.Contains("缺少完整候选 Commit evidence", failed.FailureReason);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalApi_RechecksRepositorySafetyBeforeCherryPick()
    {
        var job = await CreateApprovalJobAsync(ApprovalIntegrationMode.CherryPick);
        _git.SafetyResult = new CommandResult
        {
            Status = CommandExecutionStatus.Rejected,
            FileName = "git",
            Arguments = "safety-check",
            StandardError = "unsafe attributes"
        };

        var response = await _client.PostAsJsonAsync($"/api/jobs/{job.JobId}/approve", new { integrationMode = "cherryPick" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(1, _git.SafetyCalls);
        Assert.Equal(0, _git.CherryPickCalls);
        var snapshot = await _client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{job.JobId}", JsonOptions);
        Assert.Equal(AgentJobStatus.AwaitingApproval, snapshot?.Status);
        Assert.Null(snapshot?.Result?.Approval?.Decision);
    }

    [Fact]
    public async Task ApprovalApi_RejectsStaleHeadAndKeepsAwaitingState()
    {
        var job = await CreateApprovalJobAsync(ApprovalIntegrationMode.CherryPick);
        _git.Head = new string('b', 40);

        var response = await _client.PostAsJsonAsync($"/api/jobs/{job.JobId}/approve", new { integrationMode = "cherryPick" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var snapshot = await _client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{job.JobId}", JsonOptions);
        Assert.Equal(AgentJobStatus.AwaitingApproval, snapshot?.Status);
        Assert.Equal(AgentJobWaitKind.SourceIntegration, snapshot?.WaitState?.Kind);
        Assert.Null(snapshot?.Result?.Approval?.Decision);
        Assert.Equal(0, _git.CherryPickCalls);
    }

    [Fact]
    public async Task AwaitingApproval_IsRecoveredAfterServiceRestart()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-job-restart-tests", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        Guid jobId;
        try
        {
            using (var firstFactory = CreateFactory(storage, git, workspaces))
            using (var firstClient = firstFactory.CreateClient())
            {
                var response = await firstClient.PostAsJsonAsync("/api/jobs", new
                {
                    task = "Persist approval",
                    projectPath = Path.GetTempPath(),
                    requireHumanApproval = true,
                    approvalMode = "commitOnly"
                });
                var created = (await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!;
                jobId = created.JobId;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    var snapshot = await firstClient.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{jobId}", JsonOptions);
                    if (snapshot?.Status == AgentJobStatus.AwaitingApproval) break;
                    await Task.Delay(20);
                }
                Assert.Equal(AgentJobStatus.AwaitingApproval,
                    (await firstClient.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{jobId}", JsonOptions))?.Status);
            }

            using var secondFactory = CreateFactory(storage, git, workspaces);
            using var secondClient = secondFactory.CreateClient();
            var recovered = await secondClient.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{jobId}", JsonOptions);

            Assert.Equal(AgentJobStatus.AwaitingApproval, recovered?.Status);
            Assert.Equal(AgentRunStatus.AwaitingApproval, recovered?.RunStatus);
            Assert.NotNull(recovered?.Result?.Approval);
            Assert.Null(recovered?.Result?.Approval?.Decision);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }


    [Fact]
    public async Task ApprovalRecovery_RestartBeforeCherryPick_CompletesExactlyOnce()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job => PreparePersistedDecision(job, AgentJobStatus.ApprovalIntegrating));

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Succeeded);

            Assert.Equal("approved", recovered.Result?.Approval?.Decision);
            Assert.Equal(ApprovalDecisionPhase.WorkspaceCleaned, recovered.Result?.Approval?.DecisionPhase);
            Assert.Equal(1, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalRecovery_CherryPickCompletedBeforeCheckpoint_DoesNotRepeatSideEffect()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool { Head = new string('d', 40) };
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            git.Head = new string('d', 40);
            await MutatePersistedJobAsync(storage, jobId, job => PreparePersistedDecision(job, AgentJobStatus.ApprovalIntegrating));

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Succeeded);

            Assert.Equal("approved", recovered.Result?.Approval?.Decision);
            Assert.Equal(new string('d', 40), recovered.Result?.Approval?.IntegrationHeadSha);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalRecovery_V2CherryPickCompletedBeforeCheckpoint_DoesNotRepeatSideEffect()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool { Head = new string('d', 40) };
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            git.Head = new string('d', 40);
            await MutatePersistedJobAsync(storage, jobId, job =>
                PreparePersistedDecisionV2(job, AgentJobStatus.ApprovalIntegrating));

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Succeeded);

            Assert.Equal("approved", recovered.Result?.Approval?.Decision);
            Assert.Equal(ApprovalGitEvidence.DecisionVersion, recovered.Result?.Approval?.DecisionJournalVersion);
            Assert.Equal(ApprovalGitEvidence.IntegrationVersion, recovered.Result?.Approval?.IntegrationCommitEvidenceVersion);
            Assert.True(ApprovalGitEvidence.IsSha256(recovered.Result?.Approval?.IntegrationCommitIdentityHash));
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("tree")]
    [InlineData("message")]
    [InlineData("paths")]
    public async Task ApprovalRecovery_V2CandidateCommitDrift_RequiresManualRecovery(string drift)
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job =>
                PreparePersistedDecisionV2(job, AgentJobStatus.ApprovalIntegrating));
            switch (drift)
            {
                case "parent":
                    git.CandidateParent = new string('b', 40);
                    break;
                case "tree":
                    git.CandidateTree = new string('3', 40);
                    break;
                case "message":
                    git.ObservedCandidateMessage = "unexpected candidate message";
                    break;
                case "paths":
                    git.CandidateChangedFiles = ["B.cs"];
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(drift));
            }

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Failed);

            Assert.Equal("recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Equal(ApprovalGitEvidence.DecisionVersion, recovered.Result?.Approval?.DecisionJournalVersion);
            Assert.Contains("候选 Commit", recovered.FailureReason);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("message")]
    public async Task ApprovalRecovery_V2IntegratedCommitIdentityDrift_RequiresManualRecovery(string drift)
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool { Head = new string('d', 40) };
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            git.Head = new string('d', 40);
            await MutatePersistedJobAsync(storage, jobId, job =>
                PreparePersistedDecisionV2(job, AgentJobStatus.ApprovalIntegrating));
            if (drift == "parent")
                git.IntegratedParent = new string('b', 40);
            else
                git.IntegratedMessage = CandidateMessage;

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Failed);

            Assert.Equal("recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Contains(drift == "parent" ? "parent" : "trailer", recovered.FailureReason);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalRecovery_RepositoryIntegratedBeforeCleanup_RetriesOnlyCleanup()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool { Head = new string('d', 40) };
        var workspaces = new FakeWorkspaceManager { FailDeleteAttempts = 1 };
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            git.Head = new string('d', 40);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecision(job, AgentJobStatus.ApprovalIntegrating);
                job.Result!.Approval!.DecisionPhase = ApprovalDecisionPhase.RepositoryIntegrated;
                job.Result.Approval.IntegrationHeadSha = new string('d', 40);
            });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Succeeded);

            Assert.Equal("approved", recovered.Result?.Approval?.Decision);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(2, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Theory]
    [InlineData(true, AgentJobStatus.Succeeded)]
    [InlineData(false, AgentJobStatus.Failed)]
    public async Task ApprovalRecovery_V2RepositoryIntegratedDescendant_RequiresFrozenCommitAncestry(
        bool integrationCommitIsAncestor,
        AgentJobStatus expectedStatus)
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool
        {
            Head = new string('e', 40),
            IntegratedHeadIsAncestor = integrationCommitIsAncestor
        };
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            git.Head = new string('e', 40);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecisionV2(job, AgentJobStatus.ApprovalIntegrating);
                FreezeRepositoryIntegratedEvidence(job);
            });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, expectedStatus);

            Assert.Equal(integrationCommitIsAncestor ? "approved" : "recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(integrationCommitIsAncestor ? 1 : 0, workspaces.DeleteCalls);
            if (!integrationCommitIsAncestor)
                Assert.Contains("非快进变化", recovered.FailureReason);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Theory]
    [InlineData("candidate", "healthy")]
    [InlineData("candidate", "stderr")]
    [InlineData("candidate", "stderr-space")]
    [InlineData("candidate", "stderr-null")]
    [InlineData("candidate", "nonzero-exit")]
    [InlineData("candidate", "null-exit")]
    [InlineData("candidate", "failed")]
    [InlineData("candidate", "cancelled")]
    [InlineData("candidate", "timedout")]
    [InlineData("candidate", "null-result")]
    [InlineData("candidate", "null-output")]
    [InlineData("integrated", "healthy")]
    [InlineData("integrated", "stderr")]
    [InlineData("integrated", "stderr-space")]
    [InlineData("integrated", "stderr-null")]
    [InlineData("integrated", "nonzero-exit")]
    [InlineData("integrated", "null-exit")]
    [InlineData("integrated", "failed")]
    [InlineData("integrated", "cancelled")]
    [InlineData("integrated", "timedout")]
    [InlineData("integrated", "null-result")]
    [InlineData("integrated", "null-output")]
    public async Task GitMessageAdmission_EndpointRecoveryDoesNotTrustDiagnosticMessagesOrDeleteWorkspace(string phase, string defect)
    {
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        var fixtureRoot = Path.Combine(temporaryRoot, "coding-agent-approval-recovery");
        var storage = Path.Combine(fixtureRoot, Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [temporaryRoot], AllowedExecutables = ["dotnet", "git"] };
        security.CommandCapabilities["dotnet"].RequireIsolation = true;
        Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(security));
        var backend = new ApprovalMessageBackend(git, phase, defect);
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecisionV2(job, AgentJobStatus.ApprovalIntegrating);
                if (phase == "integrated") FreezeRepositoryIntegratedEvidence(job);
            });
            if (phase == "integrated") git.Head = new string('d', 40);
            // Concrete canonical-policy message reader is enabled only for restart recovery.
            git.MessageReader = new GitTool(new ShellTool(security, new AgentOptions(), backend));

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            AgentRunJob? recovered = null;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                recovered = await client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{jobId}", JsonOptions);
                if (recovered?.Status is AgentJobStatus.Succeeded or AgentJobStatus.Failed) break;
                await Task.Delay(20);
            }

            var healthy = defect == "healthy";
            Assert.NotNull(recovered);
            Assert.Equal(healthy ? AgentJobStatus.Succeeded : AgentJobStatus.Failed, recovered.Status);
            Assert.Equal(healthy ? "approved" : "recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Equal(ApprovalGitEvidence.DecisionVersion, recovered.Result?.Approval?.DecisionJournalVersion);
            Assert.Equal(healthy && phase == "candidate" ? 1 : 0, git.CherryPickCalls);
            Assert.Equal(healthy ? 1 : 0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
            var target = new string(phase == "candidate" ? 'c' : 'd', 40);
            Assert.Contains(target, backend.Revisions);
            if (!healthy)
            {
                Assert.Contains("message", recovered.FailureReason);
                Assert.Equal(target, backend.Revisions.Last());
                if (phase == "candidate") Assert.Single(backend.Revisions);
            }
        }
        finally
        {
            // Only this owned GUID job-store fixture; no Git repository or metadata is created/deleted.
            Assert.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixtureRoot)) + Path.DirectorySeparatorChar,
                Path.GetFullPath(storage), StringComparison.OrdinalIgnoreCase);
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    private sealed class ApprovalMessageBackend(FakeGitTool git, string phase, string defect) : ICommandExecutionBackend
    {
        public string Name => "controlled-approval-message";
        public bool IsIsolated(string executable) => false;
        public List<string> Revisions { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.Equal(5, command.Arguments.Count);
            var revision = command.Arguments[3];
            Assert.Equal(new[] { "log", "-1", "--format=%B", revision, "--" }, command.Arguments);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            var candidate = new string('c', 40);
            var integrated = new string('d', 40);
            Assert.True(revision == candidate || revision == integrated, "Unexpected read; no mutation backend exists.");
            Revisions.Add(revision);
            var message = revision == candidate ? git.ObservedCandidateMessage : git.IntegratedMessage;
            var result = new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = message + "\n" };
            if (revision == (phase == "candidate" ? candidate : integrated))
            {
                switch (defect)
                {
                    case "healthy": break;
                    case "stderr": result.StandardError = "warning: incomplete message evidence"; break;
                    case "stderr-space": result.StandardError = " "; break;
                    case "stderr-null": result.StandardError = null!; break;
                    case "nonzero-exit": result.ExitCode = 128; break;
                    case "null-exit": result.ExitCode = null; break;
                    case "failed": result.Status = CommandExecutionStatus.Failed; break;
                    case "cancelled": result.Status = CommandExecutionStatus.Cancelled; break;
                    case "timedout": result.Status = CommandExecutionStatus.TimedOut; break;
                    case "null-result": result = null!; break;
                    case "null-output": result.StandardOutput = null!; break;
                    default: throw new ArgumentOutOfRangeException(nameof(defect));
                }
            }
            return Task.FromResult(result);
        }
    }

    [Theory]
    [InlineData("parent", "healthy")]
    [InlineData("parent", "stderr")]
    [InlineData("tree", "stderr")]
    [InlineData("parent", "nonzero-exit")]
    [InlineData("tree", "nonzero-exit")]
    [InlineData("parent", "null-exit")]
    [InlineData("tree", "null-exit")]
    [InlineData("parent", "extra-LF")]
    [InlineData("tree", "extra-LF")]
    [InlineData("parent", "zero")]
    [InlineData("tree", "zero")]
    [InlineData("parent", "null-output")]
    [InlineData("tree", "null-output")]
    public async Task GitIdentityAdmission_EndpointRecoveryRejectsUntrustedCandidateWithoutSideEffects(
        string readerKind, string defect)
    {
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        var fixtureRoot = Path.Combine(temporaryRoot, "coding-agent-approval-recovery");
        var storage = Path.Combine(fixtureRoot, Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [temporaryRoot], AllowedExecutables = ["dotnet", "git"] };
        security.CommandCapabilities["dotnet"].RequireIsolation = true;
        Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(security));
        var backend = new ApprovalIdentityBackend(git, readerKind, defect);
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job =>
                PreparePersistedDecisionV2(job, AgentJobStatus.ApprovalIntegrating));
            // Only restart evidence uses the concrete reader; initial frozen evidence is unaffected.
            git.IdentityReader = new GitTool(new ShellTool(security, new AgentOptions(), backend));

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            AgentRunJob? recovered = null;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                recovered = await client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{jobId}", JsonOptions);
                if (recovered?.Status is AgentJobStatus.Succeeded or AgentJobStatus.Failed) break;
                await Task.Delay(20);
            }

            var healthy = defect == "healthy";
            Assert.NotNull(recovered);
            Assert.Equal(healthy ? AgentJobStatus.Succeeded : AgentJobStatus.Failed, recovered.Status);
            Assert.Equal(healthy ? "approved" : "recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Equal(ApprovalGitEvidence.DecisionVersion, recovered.Result?.Approval?.DecisionJournalVersion);
            Assert.Equal(healthy ? 1 : 0, git.CherryPickCalls);
            Assert.Equal(healthy ? 1 : 0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
            Assert.NotEmpty(backend.Expressions);
            if (!healthy)
            {
                Assert.Contains(readerKind, recovered.FailureReason);
                Assert.Equal(readerKind == "parent" ? 1 : 2, backend.Expressions.Count);
                Assert.DoesNotContain("HEAD", backend.Expressions);
            }
        }
        finally
        {
            // Only this test's GUID storage; no Git repository, metadata or user directory is created/deleted.
            Assert.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixtureRoot)) + Path.DirectorySeparatorChar,
                Path.GetFullPath(storage), StringComparison.OrdinalIgnoreCase);
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    private sealed class ApprovalIdentityBackend(FakeGitTool git, string readerKind, string defect) : ICommandExecutionBackend
    {
        public string Name => "controlled-approval-identity";
        public bool IsIsolated(string executable) => false;
        public List<string> Expressions { get; } = [];
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.Equal(2, command.Arguments.Count);
            Assert.Equal("rev-parse", command.Arguments[0]);
            Assert.True(command.ClearInheritedEnvironment);
            Assert.True(GitCommandEnvironmentPolicy.IsAuthorized(command.EnvironmentVariables));
            var expression = command.Arguments[1];
            Expressions.Add(expression);
            var candidate = new string('c', 40);
            var integrated = new string('d', 40);
            var identity = expression switch
            {
                "HEAD" => git.Head,
                var value when value == candidate + "^" => git.CandidateParent,
                var value when value == candidate + "^{tree}" => git.CandidateTree,
                var value when value == integrated + "^" => git.IntegratedParent,
                var value when value == integrated + "^{tree}" => git.IntegratedTree,
                _ => throw new InvalidOperationException("Unexpected identity read; no mutation backend is available.")
            };
            var result = new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0, StandardOutput = identity + "\n" };
            if (expression == candidate + (readerKind == "parent" ? "^" : "^{tree}"))
            {
                switch (defect)
                {
                    case "healthy": break;
                    case "stderr": result.StandardError = "warning: object evidence incomplete"; break;
                    case "nonzero-exit": result.ExitCode = 128; break;
                    case "null-exit": result.ExitCode = null; break;
                    case "extra-LF": result.StandardOutput += "\n"; break;
                    case "zero": result.StandardOutput = new string('0', 40) + "\n"; break;
                    case "null-output": result.StandardOutput = null!; break;
                    default: throw new ArgumentOutOfRangeException(nameof(defect));
                }
            }
            return Task.FromResult(result);
        }
    }

    [Theory]
    [InlineData(true, false, AgentJobStatus.Succeeded)]
    [InlineData(false, false, AgentJobStatus.Failed)]
    [InlineData(true, true, AgentJobStatus.Failed)]
    public async Task GitAncestryPolicy_EndpointRecoveryUsesRealPolicyWithoutDuplicateIntegration(
        bool reachable, bool deny, AgentJobStatus expectedStatus)
    {
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        var storage = Path.Combine(temporaryRoot, "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var security = new AgentSecurityOptions { AllowedWorkspaceRoots = [temporaryRoot], AllowedExecutables = ["dotnet", "git"] };
        security.CommandCapabilities["dotnet"].RequireIsolation = true;
        Assert.True(AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(security));
        if (deny) security.CommandCapabilities["git"].AllowedVerbs = "status";
        var backend = new ApprovalAncestryBackend(reachable);
        var reader = new GitTool(new ShellTool(security, new AgentOptions(), backend));
        var git = new FakeGitTool { Head = new string('e', 40), AncestryReader = reader };
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            git.Head = new string('e', 40);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecisionV2(job, AgentJobStatus.ApprovalIntegrating);
                FreezeRepositoryIntegratedEvidence(job);
            });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            AgentRunJob? recovered = null;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                recovered = await client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{jobId}", JsonOptions);
                if (recovered?.Status is AgentJobStatus.Succeeded or AgentJobStatus.Failed) break;
                await Task.Delay(20);
            }

            Assert.NotNull(recovered);
            Assert.Equal(expectedStatus, recovered.Status);
            Assert.Equal(expectedStatus == AgentJobStatus.Succeeded ? "approved" : "recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(expectedStatus == AgentJobStatus.Succeeded ? 1 : 0, workspaces.DeleteCalls);
            Assert.Equal(deny ? 0 : 1, backend.Calls);
            if (expectedStatus == AgentJobStatus.Failed) Assert.Contains("非快进变化", recovered.FailureReason);
        }
        finally
        {
            // This GUID fixture is owned by this test and must stay in its existing temp root.
            Assert.StartsWith(Path.TrimEndingDirectorySeparator(temporaryRoot) + Path.DirectorySeparatorChar,
                Path.GetFullPath(storage), StringComparison.OrdinalIgnoreCase);
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    private sealed class ApprovalAncestryBackend(bool reachable) : ICommandExecutionBackend
    {
        public string Name => "controlled-approval-ancestry";
        public bool IsIsolated(string executable) => false;
        public int Calls { get; private set; }
        public Task<CommandResult> ExecuteAsync(ShellCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("git", command.FileName);
            Assert.Equal(new[] { "log", "--no-patch", "--no-show-signature", "-1", "--format=%H",
                new string('d', 40) + "^{commit}", "^" + new string('e', 40) + "^{commit}", "--" }, command.Arguments);
            Assert.True(command.ClearInheritedEnvironment);
            Calls++;
            // Real GitTool/ShellTool/policy; controlled read-only evidence, no native mutations.
            return Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded, ExitCode = 0,
                StandardOutput = reachable ? string.Empty : new string('d', 40) + "\n" });
        }
    }

    [Fact]
    public async Task ApprovalRecovery_AmbiguousRepositoryState_RequiresManualRecovery()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool { Head = new string('b', 40) };
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            git.Head = new string('b', 40);
            await MutatePersistedJobAsync(storage, jobId, job => PreparePersistedDecision(job, AgentJobStatus.ApprovalIntegrating));

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Failed);

            Assert.Equal("recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Contains("无法证明目标提交已集成", recovered.FailureReason);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task RejectionRecovery_RestartAfterIntent_CleansWorkspaceAndCompletes()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CommitOnly);
            await MutatePersistedJobAsync(storage, jobId, job => PreparePersistedDecision(job, AgentJobStatus.Rejecting));

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Cancelled);

            Assert.Equal("rejected", recovered.Result?.Approval?.Decision);
            Assert.Equal(1, workspaces.DeleteCalls);
            Assert.Equal(0, git.CherryPickCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Theory]
    [InlineData(ApprovalIntegrationMode.CherryPick, ApprovalDecisionPhase.WorkspaceArchived)]
    [InlineData(ApprovalIntegrationMode.CherryPick, null)]
    [InlineData(ApprovalIntegrationMode.CommitOnly, ApprovalDecisionPhase.RepositoryIntegrated)]
    public async Task ApprovalRecovery_InvalidDurablePhase_RequiresManualRecovery(
        ApprovalIntegrationMode mode,
        ApprovalDecisionPhase? phase)
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, mode);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecision(job, AgentJobStatus.ApprovalIntegrating);
                job.Result!.Approval!.DecisionPhase = phase;
            });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Failed);

            Assert.Equal("recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Contains("恢复", recovered.FailureReason);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalRecovery_CommitOnlyWorkspaceArchived_CompletesWithoutRepeatingArchive()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CommitOnly);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecision(job, AgentJobStatus.ApprovalIntegrating);
                job.Result!.Approval!.DecisionPhase = ApprovalDecisionPhase.WorkspaceArchived;
            });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Succeeded);

            Assert.Equal("approved", recovered.Result?.Approval?.Decision);
            Assert.Equal(ApprovalDecisionPhase.WorkspaceArchived, recovered.Result?.Approval?.DecisionPhase);
            Assert.Equal(0, workspaces.ArchiveCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task RejectionRecovery_WorkspaceCleaned_CompletesWithoutRepeatingDelete()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CommitOnly);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecision(job, AgentJobStatus.Rejecting);
                job.Result!.Approval!.DecisionPhase = ApprovalDecisionPhase.WorkspaceCleaned;
            });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Cancelled);

            Assert.Equal("rejected", recovered.Result?.Approval?.Decision);
            Assert.Equal(ApprovalDecisionPhase.WorkspaceCleaned, recovered.Result?.Approval?.DecisionPhase);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task RejectionRecovery_InvalidDurablePhase_RequiresManualRecovery()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CommitOnly);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecision(job, AgentJobStatus.Rejecting);
                job.Result!.Approval!.DecisionPhase = ApprovalDecisionPhase.RepositoryIntegrated;
            });

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Failed);

            Assert.Equal("recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Contains("拒绝恢复状态无效", recovered.FailureReason);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalRecovery_BaseHeadWithChangedStatus_RequiresManualRecovery()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool { StatusOutput = "changed" };
        var workspaces = new FakeWorkspaceManager();
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job =>
                PreparePersistedDecision(job, AgentJobStatus.ApprovalIntegrating));

            using var factory = CreateFactory(storage, git, workspaces);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Failed);

            Assert.Equal("recovery-required", recovered.Result?.Approval?.Decision);
            Assert.Contains("工作区状态已变化", recovered.FailureReason);
            Assert.Equal(0, git.CherryPickCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task ApprovalRecovery_ProjectLeaseLostBeforeSideEffect_PreservesIntentAndRetriesExactlyOnce()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        var projectLocks = new FaultInjectingProjectLockProvider(failOnEnsureCall: 1);
        Guid? operationId = null;
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CherryPick);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecision(job, AgentJobStatus.ApprovalIntegrating);
                operationId = job.Result!.Approval!.DecisionOperationId;
            });

            using var factory = CreateFactory(storage, git, workspaces, projectLocks);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Succeeded);

            Assert.Equal(operationId, recovered.Result?.Approval?.DecisionOperationId);
            Assert.Equal("approved", recovered.Result?.Approval?.Decision);
            Assert.True(projectLocks.AcquireCalls >= 2);
            Assert.Equal("tenant-a/storage-7/repository-42", projectLocks.LastRequest?.SourceIdentity);
            Assert.Equal(1, git.CherryPickCalls);
            Assert.Equal(1, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }

    [Fact]
    public async Task RejectionRecovery_ProjectLeaseLostAtSecondProbe_PreservesIntentAndDeletesExactlyOnce()
    {
        var storage = Path.Combine(Path.GetTempPath(), "coding-agent-approval-recovery", Guid.NewGuid().ToString("N"));
        var git = new FakeGitTool();
        var workspaces = new FakeWorkspaceManager();
        var projectLocks = new FaultInjectingProjectLockProvider(failOnEnsureCall: 2);
        Guid? operationId = null;
        try
        {
            var jobId = await CreateStoppedApprovalJobAsync(storage, git, workspaces, ApprovalIntegrationMode.CommitOnly);
            await MutatePersistedJobAsync(storage, jobId, job =>
            {
                PreparePersistedDecision(job, AgentJobStatus.Rejecting);
                operationId = job.Result!.Approval!.DecisionOperationId;
            });

            using var factory = CreateFactory(storage, git, workspaces, projectLocks);
            using var client = factory.CreateClient();
            var recovered = await WaitForStatusAsync(client, jobId, AgentJobStatus.Cancelled);

            Assert.Equal(operationId, recovered.Result?.Approval?.DecisionOperationId);
            Assert.Equal("rejected", recovered.Result?.Approval?.Decision);
            Assert.True(projectLocks.AcquireCalls >= 2);
            Assert.Equal("tenant-a/storage-7/repository-42", projectLocks.LastRequest?.SourceIdentity);
            Assert.Equal(1, workspaces.DeleteCalls);
        }
        finally
        {
            if (Directory.Exists(storage)) Directory.Delete(storage, true);
        }
    }
    private static Task<HttpResponseMessage> PostApproveAsync(
        HttpClient client,
        Guid jobId,
        string integrationMode,
        string idempotencyKey) =>
        PostApproveAsync(client, jobId, integrationMode, [idempotencyKey]);

    private static async Task<HttpResponseMessage> PostApproveAsync(
        HttpClient client,
        Guid jobId,
        string integrationMode,
        IEnumerable<string> idempotencyKeys)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{jobId}/approve")
        {
            Content = JsonContent.Create(new { integrationMode })
        };
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKeys));
        return await client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostRejectAsync(
        HttpClient client,
        Guid jobId,
        string idempotencyKey) =>
        PostRejectAsync(client, jobId, [idempotencyKey]);

    private static async Task<HttpResponseMessage> PostRejectAsync(
        HttpClient client,
        Guid jobId,
        IEnumerable<string> idempotencyKeys)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{jobId}/reject");
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKeys));
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostRetryAsync(
        HttpClient client,
        Guid jobId,
        string idempotencyKey) =>
        await PostRetryAsync(client, jobId, [idempotencyKey]);

    private static async Task<HttpResponseMessage> PostRetryAsync(
        HttpClient client,
        Guid jobId,
        IEnumerable<string> idempotencyKeys)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{jobId}/retry");
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKeys));
        return await client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostJobAsync(HttpClient client, object payload, string idempotencyKey) =>
        PostJobAsync(client, payload, [idempotencyKey]);

    private static async Task<HttpResponseMessage> PostJobAsync(
        HttpClient client,
        object payload,
        IEnumerable<string> idempotencyKeys)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/jobs")
        {
            Content = JsonContent.Create(payload)
        };
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKeys));
        return await client.SendAsync(request);
    }

    private static MeterListener ListenForCounter(
        string metricName,
        ConcurrentQueue<long> measurements)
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
        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) =>
            measurements.Enqueue(measurement));
        listener.Start();
        return listener;
    }

    private static WebApplicationFactory<Program> CreateFactory(
        string storage,
        FakeGitTool git,
        IWorkspaceManager workspaces,
        IProjectLockProvider? projectLocks = null,
        SourceMutationLockIdentityMode identityMode = SourceMutationLockIdentityMode.Path,
        bool requireSignedBindings = false,
        string? bindingSigningKey = null,
        IAgentOrchestrator? orchestrator = null,
        int? maxQueueDepth = null,
        int? maxAttemptsPerLineage = null,
        bool requireIdempotencyKeyForMutations = false,
        IAgentJobStore? jobStoreOverride = null,
        IReadOnlyList<AgentApiCredentialOptions>? apiCredentials = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentJobs:Provider", "File");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["AgentJobs:Provider"] = "File",
                    ["AgentJobs:StoragePath"] = storage,
                    ["AgentJobs:DurablePollIntervalMilliseconds"] = "50",
                    ["SourceMutationLock:IdentityMode"] = identityMode.ToString(),
                    ["SourceMutationLock:RequireSignedBindings"] = requireSignedBindings.ToString(),
                    ["SourceMutationLock:BindingSigningKeys:0"] = bindingSigningKey ?? string.Empty,
                    ["AgentApi:RequireIdempotencyKeyForMutations"] =
                        requireIdempotencyKeyForMutations.ToString()
                };
                if (apiCredentials is { Count: > 0 })
                {
                    settings["AgentApi:RequireApiKey"] = "true";
                    for (var credentialIndex = 0; credentialIndex < apiCredentials.Count; credentialIndex++)
                    {
                        var credential = apiCredentials[credentialIndex];
                        var prefix = $"AgentApi:Credentials:{credentialIndex}";
                        settings[$"{prefix}:ApiKey"] = credential.ApiKey;
                        settings[$"{prefix}:CredentialIdSha256"] = credential.CredentialIdSha256;
                        settings[$"{prefix}:TenantIdSha256"] = credential.TenantIdSha256;
                        settings[$"{prefix}:PrincipalIdSha256"] = credential.PrincipalIdSha256;
                        for (var scopeIndex = 0; scopeIndex < credential.Scopes.Count; scopeIndex++)
                        {
                            settings[$"{prefix}:Scopes:{scopeIndex}"] =
                                credential.Scopes[scopeIndex].ToString();
                        }
                    }
                }
                if (maxQueueDepth is not null)
                {
                    settings["AgentJobs:MaxQueueDepth"] =
                        maxQueueDepth.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    settings["AgentJobs:MaxConcurrentJobs"] = "1";
                }
                if (maxAttemptsPerLineage is not null)
                {
                    settings["AgentJobs:MaxAttemptsPerLineage"] =
                        maxAttemptsPerLineage.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                configuration.AddInMemoryCollection(settings);
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentOrchestrator>();
                services.RemoveAll<IGitTool>();
                services.RemoveAll<IWorkspaceManager>();
                if (jobStoreOverride is not null)
                {
                    services.RemoveAll<IAgentJobStore>();
                    services.AddSingleton(jobStoreOverride);
                }
                if (orchestrator is null)
                    services.AddTransient<IAgentOrchestrator, FakeOrchestrator>();
                else
                    services.AddSingleton(orchestrator);
                services.AddSingleton<IGitTool>(git);
                services.AddSingleton<IWorkspaceManager>(workspaces);
                if (projectLocks is not null)
                {
                    services.RemoveAll<IProjectLockProvider>();
                    services.AddSingleton<IProjectLockProvider>(projectLocks);
                }
            });
        });

    private static async Task<Guid> CreateStoppedApprovalJobAsync(
        string storage,
        FakeGitTool git,
        IWorkspaceManager workspaces,
        ApprovalIntegrationMode mode)
    {
        Guid jobId;
        using (var factory = CreateFactory(storage, git, workspaces))
        using (var client = factory.CreateClient())
        {
            var response = await client.PostAsJsonAsync("/api/jobs", new
            {
                task = "Persist a recoverable approval decision",
                projectPath = Path.GetTempPath(),
                sourceIdentity = "tenant-a/storage-7/repository-42",
                requireHumanApproval = true,
                approvalMode = mode.ToString()
            });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            jobId = (await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!.JobId;
            await WaitForStatusAsync(client, jobId, AgentJobStatus.AwaitingApproval);
        }
        return jobId;
    }

    private static async Task<AgentRunJob> WaitForStatusAsync(
        HttpClient client,
        Guid jobId,
        AgentJobStatus expectedStatus)
    {
        AgentRunJob? last = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            last = await client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{jobId}", JsonOptions);
            if (last?.Status == expectedStatus) return last;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Job {jobId} did not reach {expectedStatus}; last status was {last?.Status}.");
    }

    private static async Task<AgentJobSnapshot> ReadPersistedSnapshotAsync(
        string storage,
        Guid jobId)
    {
        var path = Path.Combine(storage, $"{jobId:N}.json");
        return JsonSerializer.Deserialize<AgentJobSnapshot>(
                   await File.ReadAllTextAsync(path),
                   JsonOptions)
               ?? throw new InvalidOperationException("Persisted test snapshot was invalid.");
    }

    private static async Task MutatePersistedJobAsync(
        string storage,
        Guid jobId,
        Action<AgentRunJob> mutation)
    {
        var path = Path.Combine(storage, $"{jobId:N}.json");
        var snapshot = JsonSerializer.Deserialize<AgentJobSnapshot>(await File.ReadAllTextAsync(path), JsonOptions)
            ?? throw new InvalidOperationException("Persisted test snapshot was invalid.");
        mutation(snapshot.Job);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot, JsonOptions));
    }

    private static void PreparePersistedDecision(AgentRunJob job, AgentJobStatus status)
    {
        var checkpoint = job.Result?.Approval ?? throw new InvalidOperationException("Approval checkpoint missing.");
        checkpoint.DecisionOperationId = Guid.NewGuid();
        checkpoint.DecisionStartedAt = DateTimeOffset.UtcNow;
        checkpoint.DecisionJournalVersion = 1;
        checkpoint.DecisionExecutionStartedAt = DateTimeOffset.UtcNow;
        checkpoint.DecisionPhase = ApprovalDecisionPhase.Prepared;
        checkpoint.Decision = null;
        checkpoint.DecidedAt = null;
        checkpoint.IntegrationHeadSha = null;
        job.Status = status;
        job.RunStatus = AgentRunStatus.Integrating;
        job.CurrentMessage = "Persisted decision intent awaiting recovery.";
        job.CompletedAt = null;
        job.FailureReason = null;
    }

    private static void PreparePersistedDecisionV2(AgentRunJob job, AgentJobStatus status)
    {
        PreparePersistedDecision(job, status);
        var checkpoint = job.Result?.Approval ?? throw new InvalidOperationException("Approval checkpoint missing.");
        Assert.Equal(ApprovalGitEvidence.CandidateVersion, checkpoint.CandidateCommitEvidenceVersion);
        checkpoint.DecisionJournalVersion = ApprovalGitEvidence.DecisionVersion;
        checkpoint.IntegrationCommitEvidenceVersion = null;
        checkpoint.IntegrationCommitParentSha = null;
        checkpoint.IntegrationCommitTreeSha = null;
        checkpoint.IntegrationCommitMessageHash = null;
        checkpoint.IntegrationCommitIdentityHash = null;
    }

    private static void FreezeRepositoryIntegratedEvidence(AgentRunJob job)
    {
        var checkpoint = job.Result?.Approval ?? throw new InvalidOperationException("Approval checkpoint missing.");
        var integrationHead = new string('d', 40);
        var tree = checkpoint.CandidateCommitTreeSha
            ?? throw new InvalidOperationException("Candidate tree evidence missing.");
        var operationId = checkpoint.DecisionOperationId
            ?? throw new InvalidOperationException("Decision operation ID missing.");
        var message = ApprovalGitEvidence.BuildCherryPickMessage(CandidateMessage, checkpoint.CommitSha);
        var messageHash = ApprovalGitEvidence.HashMessage(message);
        checkpoint.DecisionPhase = ApprovalDecisionPhase.RepositoryIntegrated;
        checkpoint.IntegrationHeadSha = integrationHead;
        checkpoint.IntegrationCommitEvidenceVersion = ApprovalGitEvidence.IntegrationVersion;
        checkpoint.IntegrationCommitParentSha = checkpoint.BaseHeadSha;
        checkpoint.IntegrationCommitTreeSha = tree;
        checkpoint.IntegrationCommitMessageHash = messageHash;
        checkpoint.IntegrationCommitIdentityHash = ApprovalGitEvidence.ComputeIntegrationIdentity(
            operationId,
            checkpoint.BaseHeadSha,
            checkpoint.CommitSha,
            integrationHead,
            tree,
            messageHash);
    }

    private async Task<AgentRunJob> CreateApprovalJobAsync(ApprovalIntegrationMode mode)
    {
        _git.Head = new string('a', 40);
        var response = await _client.PostAsJsonAsync("/api/jobs", new
        {
            task = "Create an approval checkpoint",
            projectPath = Path.GetTempPath(),
            requireHumanApproval = true,
            approvalMode = mode.ToString()
        });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var snapshot = await _client.GetFromJsonAsync<AgentRunJob>($"/api/jobs/{created.JobId}", JsonOptions);
            if (snapshot?.Status == AgentJobStatus.AwaitingApproval)
            {
                Assert.Equal(AgentJobWaitKind.SourceIntegration, snapshot.WaitState?.Kind);
                return snapshot;
            }
            await Task.Delay(20);
        }
        throw new TimeoutException("Job did not enter AwaitingApproval.");
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        if (Directory.Exists(_storage)) Directory.Delete(_storage, true);
    }

    private sealed class FakeOrchestrator : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            RunCoreAsync(request, null, progressReporter, cancellationToken);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(executionContext);
            return RunCoreAsync(request, executionContext.RunId, progressReporter, cancellationToken);
        }

        private static async Task<AgentRunResult> RunCoreAsync(
            AgentRunRequest request,
            Guid? runId,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            var result = new AgentRunResult
            {
                RunId = runId ?? Guid.NewGuid(),
                Status = AgentRunStatus.Developing
            };
            await progressReporter.ReportAsync(new AgentRunProgress
            {
                RunId = result.RunId,
                Status = AgentRunStatus.Developing,
                EventType = "fake.progress",
                Message = "Fake developer is working."
            }, cancellationToken);
            result.Status = request.RequireHumanApproval ? AgentRunStatus.AwaitingApproval : AgentRunStatus.Succeeded;
            result.CompletedAt = request.RequireHumanApproval ? null : DateTimeOffset.UtcNow;
            if (request.RequireHumanApproval)
            {
                var patch = new CodePatch
                {
                    WorkItemId = "fake-approval",
                    AuthorRole = "DeveloperAgent",
                    Summary = "Add A.cs",
                    Changes =
                    [
                        new FilePatch
                        {
                            FilePath = "A.cs",
                            Operation = PatchOperation.Create,
                            NewContent = "public sealed class A {}"
                        }
                    ]
                };
                result.Changes.Add(patch);
                var fingerprint = new SourceIntegrationFingerprintProvider(
                    new ProjectPathValidator(new AgentSecurityOptions
                    {
                        AllowedWorkspaceRoots = [Path.GetTempPath()]
                    }),
                    new AgentOptions()).Create(result.Changes);
                result.CommitSha = new string('c', 40);
                result.Approval = new ApprovalCheckpoint
                {
                    RepositoryRoot = request.ProjectPath,
                    SourcePath = request.ProjectPath,
                    SourceLockIdentity = request.SourceIdentity,
                    WorktreePath = Path.Combine(Path.GetTempPath(), "fake-worktree", result.RunId.ToString("N")),
                    TemporaryBranch = "coding-agent/" + result.RunId.ToString("N"),
                    BaseHeadSha = new string('a', 40),
                    SourceStatus = "clean",
                    CommitSha = result.CommitSha,
                    Diff = "--- a/A.cs\n+++ b/A.cs",
                    ChangedFiles = ["A.cs"],
                    CandidateCommitEvidenceVersion = ApprovalGitEvidence.CandidateVersion,
                    CandidateCommitParentSha = new string('a', 40),
                    CandidateCommitTreeSha = new string('2', 40),
                    CandidateCommitMessageHash = ApprovalGitEvidence.HashMessage(CandidateMessage),
                    CandidateCommitPatchSetHash = fingerprint.PatchSetHash,
                    CandidateCommitPostTreeHash = fingerprint.PostTreeHash,
                    CandidateCommitAffectedPathsHash = ApprovalGitEvidence.HashPaths(["A.cs"]),
                    RiskSummary = "low",
                    IntegrationMode = request.ApprovalMode
                };
            }
            result.Validation = new ValidationSummary
            {
                Restore = Success("restore"),
                Build = Success("build"),
                Test = Success("test")
            };
            return result;
        }

        private static CommandResult Success(string command) => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = command,
            ExitCode = 0
        };
    }

    private sealed class CapacityBlockingOrchestrator : IAgentOrchestrator
    {
        public const string BlockingTask = "hold the only queue capacity slot";
        private readonly TaskCompletionSource _releaseBlockingCall =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource BlockingCallStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            RunCoreAsync(request, null, cancellationToken);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(executionContext);
            return RunCoreAsync(request, executionContext.RunId, cancellationToken);
        }

        public void ReleaseBlockingCall() => _releaseBlockingCall.TrySetResult();

        private async Task<AgentRunResult> RunCoreAsync(
            AgentRunRequest request,
            Guid? runId,
            CancellationToken cancellationToken)
        {
            if (string.Equals(request.Task, BlockingTask, StringComparison.Ordinal))
            {
                BlockingCallStarted.TrySetResult();
                await _releaseBlockingCall.Task.WaitAsync(cancellationToken);
            }

            return new AgentRunResult
            {
                RunId = runId ?? Guid.NewGuid(),
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }
    }

    private sealed class FakeGitTool : IGitTool
    {
        private static readonly string BaseHead = new('a', 40);
        private static readonly string TargetCommit = new('c', 40);
        private static readonly string IntegratedHead = new('d', 40);
        private static readonly string BaseTree = new('1', 40);
        private static readonly string TargetTree = new('2', 40);
        private static readonly string OtherTree = new('3', 40);

        public string Head { get; set; } = BaseHead;
        public int CherryPickCalls { get; private set; }
        public int SafetyCalls { get; private set; }
        public CommandResult SafetyResult { get; set; } = Success("safety-check");
        public string StatusOutput { get; set; } = "clean";
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<CommandResult> ValidateRepositorySafetyAsync(string projectPath, CancellationToken cancellationToken)
        {
            SafetyCalls++;
            return Task.FromResult(SafetyResult);
        }
        public string CandidateParent { get; set; } = BaseHead;
        public string CandidateTree { get; set; } = TargetTree;
        public string ObservedCandidateMessage { get; set; } = CandidateMessage;
        public IReadOnlyList<string>? CandidateChangedFiles { get; set; } = ["A.cs"];
        public string IntegratedParent { get; set; } = BaseHead;
        public string IntegratedTree { get; set; } = TargetTree;
        public string IntegratedMessage { get; set; } = ApprovalGitEvidence.BuildCherryPickMessage(CandidateMessage, TargetCommit);
        public bool IntegratedHeadIsAncestor { get; set; } = true;
        public IGitTool? AncestryReader { get; set; }
        public IGitTool? IdentityReader { get; set; }
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            IdentityReader?.GetHeadShaAsync(projectPath, cancellationToken) ?? Task.FromResult<string?>(Head);
        public Task<string?> GetCommitParentShaAsync(string repositoryRoot, string revision, CancellationToken cancellationToken) =>
            IdentityReader?.GetCommitParentShaAsync(repositoryRoot, revision, cancellationToken) ??
            Task.FromResult<string?>(string.Equals(revision, IntegratedHead, StringComparison.OrdinalIgnoreCase)
                ? IntegratedParent
                : CandidateParent);
        public IGitTool? MessageReader { get; set; }
        public Task<string?> GetCommitMessageAsync(string repositoryRoot, string revision, CancellationToken cancellationToken) =>
            MessageReader?.GetCommitMessageAsync(repositoryRoot, revision, cancellationToken) ??
            Task.FromResult<string?>(string.Equals(revision, IntegratedHead, StringComparison.OrdinalIgnoreCase)
                ? IntegratedMessage
                : ObservedCandidateMessage);
        public Task<IReadOnlyList<string>?> GetChangedFilesBetweenAsync(
            string repositoryRoot,
            string baseRevision,
            string targetRevision,
            CancellationToken cancellationToken) => Task.FromResult(CandidateChangedFiles);
        public Task<string?> GetTreeShaAsync(string repositoryRoot, string revision, CancellationToken cancellationToken) =>
            IdentityReader?.GetTreeShaAsync(repositoryRoot, revision, cancellationToken) ??
            Task.FromResult<string?>(revision switch
            {
                var value when string.Equals(value, TargetCommit, StringComparison.OrdinalIgnoreCase) => CandidateTree,
                var value when string.Equals(value, IntegratedHead, StringComparison.OrdinalIgnoreCase) => IntegratedTree,
                var value when string.Equals(value, BaseHead, StringComparison.OrdinalIgnoreCase) => BaseTree,
                _ => OtherTree
            });
        public Task<bool> IsAncestorAsync(string repositoryRoot, string ancestorSha, string descendantSha, CancellationToken cancellationToken) =>
            AncestryReader?.IsAncestorAsync(repositoryRoot, ancestorSha, descendantSha, cancellationToken) ??
            Task.FromResult(IntegratedHeadIsAncestor &&
                            string.Equals(ancestorSha, IntegratedHead, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(descendantSha, Head, StringComparison.OrdinalIgnoreCase));
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(Success("diff"));
        public Task<CommandResult> CommitAsync(string projectPath, string message, IReadOnlyCollection<string> relativePaths, CancellationToken cancellationToken) => Task.FromResult(Success("commit"));
        public Task<CommandResult> StatusAsync(string projectPath, CancellationToken cancellationToken) => Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded, StandardOutput = StatusOutput, ExitCode = 0 });
        public Task<CommandResult> CherryPickAsync(string repositoryRoot, string commitSha, CancellationToken cancellationToken)
        {
            CherryPickCalls++;
            Head = IntegratedHead;
            return Task.FromResult(Success("cherry-pick"));
        }
        public Task<CommandResult> AbortCherryPickAsync(string repositoryRoot, CancellationToken cancellationToken) => Task.FromResult(Success("cherry-pick --abort"));
        private static CommandResult Success(string command) => new() { Status = CommandExecutionStatus.Succeeded, FileName = "git", Arguments = command, ExitCode = 0 };
    }

    private sealed class FaultInjectingProjectLockProvider(int failOnEnsureCall) : IProjectLockProvider
    {
        private int _acquireCalls;
        private int _ensureCalls;

        public int AcquireCalls => Volatile.Read(ref _acquireCalls);

        public ProjectLockRequest? LastRequest { get; private set; }

        public ValueTask<IProjectLockLease> AcquireAsync(
            ProjectLockRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastRequest = request;
            Interlocked.Increment(ref _acquireCalls);
            return ValueTask.FromResult<IProjectLockLease>(new Lease(this));
        }

        private ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _ensureCalls) == failOnEnsureCall)
                throw new ProjectLockLeaseLostException("Injected source mutation lease loss.");
            return ValueTask.CompletedTask;
        }

        private sealed class Lease(FaultInjectingProjectLockProvider owner) : IProjectLockLease
        {
            public CancellationToken LeaseLostToken => CancellationToken.None;

            public ValueTask EnsureActiveAsync(CancellationToken cancellationToken) =>
                owner.EnsureActiveAsync(cancellationToken);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
    private sealed class NonDecisionIdempotentStore(string storage) : IAgentJobStore
    {
        private readonly FileAgentJobStore _inner = new(
            storage,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FileAgentJobStore>.Instance);

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            _inner.InitializeAsync(cancellationToken);

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            _inner.LoadAsync(cancellationToken);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            _inner.SaveAsync(snapshot, cancellationToken);
    }


    private sealed class BlockingFirstArchiveWorkspaceManager : IWorkspaceManager
    {
        private readonly TaskCompletionSource _releaseFirstArchive =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _archiveCalls;

        public TaskCompletionSource FirstArchiveStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ArchiveCalls => Volatile.Read(ref _archiveCalls);

        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(
            Guid runId,
            string sourcePath,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteWorkspaceAsync(
            WorkspaceHandle workspace,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task ArchiveWorkspaceAsync(
            WorkspaceHandle workspace,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _archiveCalls);
            if (call != 1) return;

            FirstArchiveStarted.TrySetResult();
            await _releaseFirstArchive.Task.WaitAsync(cancellationToken);
        }

        public void ReleaseFirstArchive() => _releaseFirstArchive.TrySetResult();
    }
    private sealed class FakeWorkspaceManager : IWorkspaceManager
    {
        private int _archiveCalls;
        private int _deleteCalls;
        private int _failDeleteAttempts;

        public int DeleteCalls => Volatile.Read(ref _deleteCalls);
        public int ArchiveCalls => Volatile.Read(ref _archiveCalls);
        public int FailDeleteAttempts
        {
            get => Volatile.Read(ref _failDeleteAttempts);
            set => Volatile.Write(ref _failDeleteAttempts, value);
        }
        public Task<WorkspaceHandle> CreateIsolatedWorkspaceAsync(Guid runId, string sourcePath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken)
        {
            var deleteCalls = Interlocked.Increment(ref _deleteCalls);
            if (deleteCalls <= FailDeleteAttempts)
                throw new IOException("Injected workspace cleanup failure.");
            return Task.CompletedTask;
        }
        public Task ArchiveWorkspaceAsync(WorkspaceHandle workspace, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _archiveCalls);
            return Task.CompletedTask;
        }
    }
}

