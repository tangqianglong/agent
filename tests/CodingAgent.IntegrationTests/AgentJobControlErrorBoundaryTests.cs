using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Middleware;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.IntegrationTests;

public sealed class AgentJobControlErrorBoundaryTests
{
    private const string ApiKey = "synthetic-job-control-boundary-api-key-523";
    private const string CorrelationId = "52352352352345238523523523523523";
    private const string PublicDetail =
        "The job control request could not be completed. Check the current job state before attempting another action.";
    private static readonly Guid JobId = new("52352352-3523-4523-8523-523523523523");

    public static TheoryData<string, bool, bool> FaultCases => new()
    {
        { "approve", false, false }, { "approve", false, true },
        { "approve", true, false }, { "approve", true, true },
        { "reject", false, false }, { "reject", false, true },
        { "reject", true, false }, { "reject", true, true },
        { "retry", false, false }, { "retry", false, true },
        { "retry", true, false }, { "retry", true, true }
    };

    [Theory]
    [MemberData(nameof(FaultCases))]
    public async Task ActualHttp_UnexpectedDurableReadFailure_UsesBoundedPublicDetail(
        string action,
        bool asynchronous,
        bool idempotent)
    {
        // Deliberately synthetic: no real credentials, paths or provider access are used.
        var secret = "SYNTHETIC_ONLY_PASSWORD_523_" + new string('x', 32_768);
        var failure = new InvalidOperationException(
            "Server=synthetic.invalid;Password=" + secret + ";Path=/synthetic/private\r\nbackend-detail",
            new IOException("synthetic-inner-diagnostic-523"));
        failure.Data["synthetic-provider-key"] = "synthetic-provider-value-523";
        var store = new BoundaryStore(failure, asynchronous);
        using var factory = CreateFactory(store);
        using var client = factory.CreateClient();
        using var request = CreateRequest(action, idempotent);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(problem);
        Assert.Equal(409, problem.Status);
        Assert.Equal(ExpectedTitle(action), problem.Title);
        Assert.Equal(CorrelationId, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        Assert.Equal(CorrelationId, Assert.IsType<JsonElement>(problem.Extensions["correlationId"]).GetString());
        Assert.Equal(1, store.ReadCount);
        Assert.Equal(0, store.WriteCount);
        Assert.False(response.Headers.Contains("Idempotency-Replayed"));
        Assert.Equal(PublicDetail, problem.Detail);
        Assert.True(Encoding.UTF8.GetByteCount(body) < 1024);
        Assert.DoesNotContain("SYNTHETIC_ONLY_PASSWORD_523", body, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic.invalid", body, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-inner-diagnostic", body, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-provider", body, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(InvalidOperationException), body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("approve", false)]
    [InlineData("approve", true)]
    [InlineData("reject", false)]
    [InlineData("reject", true)]
    [InlineData("retry", false)]
    [InlineData("retry", true)]
    public async Task HealthyControl_MissingJob_RemainsNotFoundWithoutMutation(string action, bool idempotent)
    {
        var store = new BoundaryStore();
        using var factory = CreateFactory(store);
        using var client = factory.CreateClient();
        using var request = CreateRequest(action, idempotent);
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(1, store.ReadCount);
        Assert.Equal(0, store.WriteCount);
        Assert.Equal(CorrelationId, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
    }

    [Theory]
    [InlineData("approve", "no-auth", HttpStatusCode.Unauthorized)]
    [InlineData("reject", "no-auth", HttpStatusCode.Unauthorized)]
    [InlineData("retry", "no-auth", HttpStatusCode.Unauthorized)]
    [InlineData("approve", "read-only", HttpStatusCode.Forbidden)]
    [InlineData("reject", "read-only", HttpStatusCode.Forbidden)]
    [InlineData("retry", "read-only", HttpStatusCode.Forbidden)]
    [InlineData("approve", "duplicate-key", HttpStatusCode.BadRequest)]
    [InlineData("reject", "duplicate-key", HttpStatusCode.BadRequest)]
    [InlineData("retry", "duplicate-key", HttpStatusCode.BadRequest)]
    public async Task HealthyControl_AdmissionRejectsBeforeStorage(
        string action,
        string rejection,
        HttpStatusCode expectedStatus)
    {
        var store = new BoundaryStore(new InvalidOperationException("must-not-be-reached"));
        using var factory = CreateFactory(store, readOnly: rejection == "read-only");
        using var client = factory.CreateClient();
        using var request = CreateRequest(action, idempotent: true);
        if (rejection == "no-auth") request.Headers.Authorization = null;
        if (rejection == "duplicate-key") request.Headers.Add("Idempotency-Key", "another-key");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(0, store.ReadCount);
        Assert.Equal(0, store.WriteCount);
        Assert.DoesNotContain("must-not-be-reached", body, StringComparison.Ordinal);
        Assert.Equal(CorrelationId, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
    }

    [Theory]
    [InlineData("approve", "invalid-key", HttpStatusCode.BadRequest)]
    [InlineData("reject", "invalid-key", HttpStatusCode.BadRequest)]
    [InlineData("retry", "invalid-key", HttpStatusCode.BadRequest)]
    [InlineData("approve", "idempotency-conflict", HttpStatusCode.Conflict)]
    [InlineData("reject", "idempotency-conflict", HttpStatusCode.Conflict)]
    [InlineData("retry", "idempotency-conflict", HttpStatusCode.Conflict)]
    [InlineData("approve", "unavailable", HttpStatusCode.ServiceUnavailable)]
    [InlineData("reject", "unavailable", HttpStatusCode.ServiceUnavailable)]
    [InlineData("approve", "fencing-exhausted", HttpStatusCode.ServiceUnavailable)]
    [InlineData("reject", "fencing-exhausted", HttpStatusCode.ServiceUnavailable)]
    [InlineData("retry", "queue-full", HttpStatusCode.TooManyRequests)]
    public async Task HealthyControl_ExplicitTypedErrors_RetainTheirPublicContract(
        string action,
        string kind,
        HttpStatusCode expectedStatus)
    {
        Exception failure = kind switch
        {
            "invalid-key" => new AgentJobInvalidIdempotencyKeyException("The idempotency key is invalid."),
            "idempotency-conflict" when action == "retry" => new AgentJobIdempotencyConflictException(),
            "idempotency-conflict" => new AgentJobDecisionIdempotencyConflictException(JobId),
            "unavailable" => new AgentJobDecisionIdempotencyUnavailableException(),
            "fencing-exhausted" => new AgentJobFencingTokenExhaustedException(),
            "queue-full" => new AgentJobQueueFullException(100),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var store = new BoundaryStore(failure, asynchronous: true);
        using var factory = CreateFactory(store);
        using var client = factory.CreateClient();
        using var request = CreateRequest(action, idempotent: true);
        using var response = await client.SendAsync(request);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.NotNull(problem);
        Assert.Equal((int)expectedStatus, problem.Status);
        Assert.Equal(failure.Message, problem.Detail);
        Assert.Equal(CorrelationId, Assert.IsType<JsonElement>(problem.Extensions["correlationId"]).GetString());
        if (kind == "fencing-exhausted")
        {
            Assert.Equal("urn:coding-agent:problem:fencing-token-capacity-exhausted", problem.Type);
            Assert.Equal("任务租约 fencing token 容量已耗尽", problem.Title);
            Assert.Equal(
                "fencing_token_capacity_exhausted",
                Assert.IsType<JsonElement>(problem.Extensions["code"]).GetString());
        }
        Assert.Equal(1, store.ReadCount);
        Assert.Equal(0, store.WriteCount);
        if (kind == "queue-full")
            Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
    }

    private static string ExpectedTitle(string action) => action switch
    {
        "approve" => "任务当前无法批准",
        "reject" => "任务当前无法拒绝",
        "retry" => "任务当前不可重试",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static HttpRequestMessage CreateRequest(string action, bool idempotent)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{JobId:D}/{action}")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, CorrelationId);
        if (idempotent) request.Headers.Add("Idempotency-Key", "synthetic-job-control-boundary-523");
        return request;
    }

    private static WebApplicationFactory<Program> CreateFactory(BoundaryStore store, bool readOnly = false) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentHost:Role", "Combined");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentHost:Role"] = "Combined",
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:RequireIdempotencyKeyForMutations"] = "false",
                    ["AgentApi:Credentials:0:ApiKey"] = ApiKey,
                    ["AgentApi:Credentials:0:CredentialIdSha256"] = new string('c', 64),
                    ["AgentApi:Credentials:0:TenantIdSha256"] = new string('a', 64),
                    ["AgentApi:Credentials:0:PrincipalIdSha256"] = new string('b', 64),
                    ["AgentApi:Credentials:0:Scopes:0"] = "JobsRead",
                    ["AgentApi:Credentials:0:Scopes:1"] = "JobsSubmit",
                    ["AgentApi:Credentials:0:Scopes:2"] = "JobsControl",
                    ["AgentApi:GlobalPermitLimit"] = "100",
                    ["AgentApi:JobSubmissionPermitLimit"] = "100"
                }.Where(pair => !readOnly ||
                    (pair.Key != "AgentApi:Credentials:0:Scopes:1" &&
                     pair.Key != "AgentApi:Credentials:0:Scopes:2"))));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentJobStore>();
                services.AddSingleton<IAgentJobStore>(store);
            });
        });

    private sealed class BoundaryStore(Exception? failure = null, bool asynchronous = false) : IAgentJobStore
    {
        private int _reads;
        private int _writes;
        public int ReadCount => Volatile.Read(ref _reads);
        public int WriteCount => Volatile.Read(ref _writes);
        public bool SupportsDistributedLeases => true;
        public bool SupportsDurableDecisionIdempotency => true;
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _writes);
            throw new InvalidOperationException("Test does not authorize persistence.");
        }

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken)
        {
            Assert.Equal(JobId, jobId);
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _reads);
            if (asynchronous) return CompleteAsync();
            if (failure is not null) throw failure;
            return Task.FromResult<AgentJobSnapshot?>(null);
        }

        private async Task<AgentJobSnapshot?> CompleteAsync()
        {
            await Task.Yield();
            if (failure is not null) throw failure;
            return null;
        }
    }
}
