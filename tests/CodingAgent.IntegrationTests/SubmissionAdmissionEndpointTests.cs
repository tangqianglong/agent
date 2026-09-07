using System.Net;
using System.Net.Http.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.IntegrationTests;

public sealed class SubmissionAdmissionEndpointTests : IDisposable
{
    private readonly string _storage = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-submission-admission-tests",
        Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("/api/jobs")]
    [InlineData("/api/agent/run")]
    public async Task FrozenAdmission_ReturnsUniform503BeforeBindingOrExecution(string endpoint)
    {
        var gate = new MutableGate(AgentSubmissionAdmissionOutcome.Frozen, retryAfterSeconds: 47);
        var orchestrator = new CountingOrchestrator();
        using var factory = CreateFactory(gate, orchestrator, explicitIdentity: true);
        using var client = factory.CreateClient();
        var checksBeforeRequest = gate.CheckCount;

        using var response = await client.PostAsJsonAsync(endpoint, new
        {
            task = "must not run",
            projectPath = Path.GetTempPath(),
            sourceIdentity = "tenant-a/storage-7/repository-42",
            requireHumanApproval = false
        });

        await AssertUniformUnavailableAsync(response);
        Assert.Equal(0, orchestrator.CallCount);
        Assert.Equal(checksBeforeRequest + 1, gate.CheckCount);
    }

    [Fact]
    public async Task FrozenAdmission_BlocksRetryBeforeJobLookup()
    {
        var gate = new MutableGate(AgentSubmissionAdmissionOutcome.Frozen, retryAfterSeconds: 47);
        using var factory = CreateFactory(gate, new CountingOrchestrator());
        using var client = factory.CreateClient();
        var checksBeforeRequest = gate.CheckCount;

        using var response = await client.PostAsync($"/api/jobs/{Guid.NewGuid()}/retry", null);

        await AssertUniformUnavailableAsync(response);
        Assert.Equal(checksBeforeRequest + 1, gate.CheckCount);
    }

    [Fact]
    public async Task FrozenAdmission_BlocksIdempotencyReplay()
    {
        var gate = new MutableGate(AgentSubmissionAdmissionOutcome.Open, retryAfterSeconds: 47);
        using var factory = CreateFactory(gate, new CountingOrchestrator());
        using var client = factory.CreateClient();
        var payload = new
        {
            task = "create once",
            projectPath = Path.GetTempPath(),
            sourceIdentity = "tenant-a/storage-7/repository-42",
            requireHumanApproval = false
        };

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, "/api/jobs")
        {
            Content = JsonContent.Create(payload)
        };
        firstRequest.Headers.Add("Idempotency-Key", "submission-freeze-replay");
        using var first = await client.SendAsync(firstRequest);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);

        gate.Outcome = AgentSubmissionAdmissionOutcome.Frozen;
        var checksBeforeReplay = gate.CheckCount;
        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, "/api/jobs")
        {
            Content = JsonContent.Create(payload)
        };
        replayRequest.Headers.Add("Idempotency-Key", "submission-freeze-replay");
        using var replay = await client.SendAsync(replayRequest);

        await AssertUniformUnavailableAsync(replay);
        Assert.Equal(checksBeforeReplay + 1, gate.CheckCount);
    }

    [Theory]
    [InlineData("GET", "/api/jobs/{0}")]
    [InlineData("POST", "/api/jobs/{0}/cancel")]
    [InlineData("POST", "/api/jobs/{0}/approve")]
    [InlineData("POST", "/api/jobs/{0}/reject")]
    public async Task FrozenAdmission_DoesNotBlockDrainAndDecisionEndpoints(string method, string route)
    {
        var gate = new MutableGate(AgentSubmissionAdmissionOutcome.Frozen, retryAfterSeconds: 47);
        using var factory = CreateFactory(gate, new CountingOrchestrator());
        using var client = factory.CreateClient();
        var checksBeforeRequest = gate.CheckCount;
        using var request = new HttpRequestMessage(
            new HttpMethod(method),
            string.Format(System.Globalization.CultureInfo.InvariantCulture, route, Guid.NewGuid()));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(checksBeforeRequest, gate.CheckCount);
    }

    private WebApplicationFactory<Program> CreateFactory(
        MutableGate gate,
        CountingOrchestrator orchestrator,
        bool explicitIdentity = false) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentJobs:Provider"] = "File",
                    ["AgentJobs:StoragePath"] = _storage,
                    ["AgentConversations:Provider"] = "File",
                    ["AgentJournal:Provider"] = "Disabled",
                    ["AgentApi:EnableSynchronousRuns"] = "true",
                    ["SourceMutationLock:IdentityMode"] = explicitIdentity ? "Explicit" : "Path",
                    ["SourceMutationLock:RequireSignedBindings"] = explicitIdentity.ToString(),
                    ["SourceMutationLock:BindingSigningKeys:0"] = explicitIdentity ? new string('k', 32) : string.Empty
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentSubmissionAdmissionGate>();
                services.RemoveAll<IAgentOrchestrator>();
                services.AddSingleton<IAgentSubmissionAdmissionGate>(gate);
                services.AddSingleton<IAgentOrchestrator>(orchestrator);
            });
        });

    private static async Task AssertUniformUnavailableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(47), response.Headers.RetryAfter?.Delta);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Agent submissions are temporarily unavailable", body, StringComparison.Ordinal);
        Assert.Contains("New submissions are not being accepted. Retry later.", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Frozen", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("operator", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ticket", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("workspace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sql", body, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_storage)) return;
        try
        {
            Directory.Delete(_storage, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class MutableGate(
        AgentSubmissionAdmissionOutcome outcome,
        int retryAfterSeconds) : IAgentSubmissionAdmissionGate
    {
        private int _outcome = (int)outcome;
        private int _checkCount;

        public AgentSubmissionAdmissionOutcome Outcome
        {
            get => (AgentSubmissionAdmissionOutcome)Volatile.Read(ref _outcome);
            set => Volatile.Write(ref _outcome, (int)value);
        }

        public int CheckCount => Volatile.Read(ref _checkCount);
        public TimeSpan RetryAfter { get; } = TimeSpan.FromSeconds(retryAfterSeconds);

        public Task<AgentSubmissionAdmissionDecision> CheckAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _checkCount);
            return Task.FromResult(new AgentSubmissionAdmissionDecision(Outcome, RetryAfter));
        }
    }

    private sealed class CountingOrchestrator : IAgentOrchestrator
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunCore(request, cancellationToken);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) => RunCore(request, cancellationToken);

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) => RunCore(request, cancellationToken, executionContext.RunId);

        private Task<AgentRunResult> RunCore(
            AgentRunRequest request,
            CancellationToken cancellationToken,
            Guid? runId = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(new AgentRunResult
            {
                RunId = runId ?? Guid.NewGuid(),
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            });
        }
    }
}
