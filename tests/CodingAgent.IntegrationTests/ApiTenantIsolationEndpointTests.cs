using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.IntegrationTests;

public sealed class ApiTenantIsolationEndpointTests
{
    private const string TenantA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PrincipalA = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string PrincipalB = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string TenantC = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
    private const string PrincipalC = "1111111111111111111111111111111111111111111111111111111111111111";

    private const string CurrentKey = "tenant-a-current-api-key-000000000000000001";
    private const string NextKey = "tenant-a-next-api-key-00000000000000000002";
    private const string SameTenantOtherPrincipalKey = "tenant-a-principal-b-api-key-00000000000003";
    private const string OtherTenantKey = "tenant-c-principal-c-api-key-000000000000004";

    private static readonly AgentApiScope[] AllScopes =
    [
        AgentApiScope.JobsSubmit,
        AgentApiScope.JobsRead,
        AgentApiScope.JobsControl,
        AgentApiScope.ConversationsRead,
        AgentApiScope.ConversationsWrite
    ];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task OwnerBoundary_HidesEveryJobSurfaceFromDifferentPrincipalsAndTenants()
    {
        using var factory = CreateFactory(StandardCredentials());
        using var client = factory.CreateClient();
        var job = await CreateJobAsync(client, CurrentKey);

        foreach (var apiKey in new[] { SameTenantOtherPrincipalKey, OtherTenantKey })
        {
            await AssertStatusAsync(
                SendAsync(client, HttpMethod.Get, $"/api/jobs/{job.JobId:D}", apiKey),
                HttpStatusCode.NotFound);
            await AssertStatusAsync(
                SendAsync(client, HttpMethod.Get, $"/api/jobs/{job.JobId:D}/events", apiKey),
                HttpStatusCode.NotFound);
            await AssertStatusAsync(
                SendAsync(client, HttpMethod.Post, $"/api/jobs/{job.JobId:D}/cancel", apiKey),
                HttpStatusCode.NotFound);
            await AssertStatusAsync(
                SendAsync(client, HttpMethod.Post, $"/api/jobs/{job.JobId:D}/retry", apiKey),
                HttpStatusCode.NotFound);
            await AssertStatusAsync(
                SendAsync(client, HttpMethod.Post, $"/api/jobs/{job.JobId:D}/approve", apiKey, new { }),
                HttpStatusCode.NotFound);
            await AssertStatusAsync(
                SendAsync(client, HttpMethod.Post, $"/api/jobs/{job.JobId:D}/reject", apiKey),
                HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task ScopedKeyRotation_PreservesOwnerAccessAcrossDifferentCredentialIds()
    {
        using var factory = CreateFactory(StandardCredentials());
        using var client = factory.CreateClient();
        var original = await CreateJobAsync(client, CurrentKey);

        using (var readWithNext = await SendAsync(
                   client,
                   HttpMethod.Get,
                   $"/api/jobs/{original.JobId:D}",
                   NextKey))
        {
            Assert.Equal(HttpStatusCode.OK, readWithNext.StatusCode);
        }

        await WaitForStatusAsync(client, original.JobId, NextKey, AgentJobStatus.Succeeded);
        using var retry = await SendAsync(
            client,
            HttpMethod.Post,
            $"/api/jobs/{original.JobId:D}/retry",
            NextKey,
            idempotencyKey: "rotation-retry-1");
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        var child = await retry.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        Assert.NotNull(child);
        Assert.NotEqual(original.JobId, child.JobId);
        Assert.Equal(original.JobId, child.ParentJobId);

        using var readChildWithCurrent = await SendAsync(
            client,
            HttpMethod.Get,
            $"/api/jobs/{child.JobId:D}",
            CurrentKey);
        Assert.Equal(HttpStatusCode.OK, readChildWithCurrent.StatusCode);
    }

    [Fact]
    public async Task ScopedRotationCredentials_SharePrincipalRateLimitPartition()
    {
        using var factory = CreateFactory(
            StandardCredentials(),
            jobSubmissionPermitLimit: 1);
        using var client = factory.CreateClient();

        using var first = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/jobs",
            CurrentKey,
            CreateJobPayload("first rotation-partition submission"));
        using var rotated = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/jobs",
            NextKey,
            CreateJobPayload("second rotation-partition submission"));
        using var otherPrincipal = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/jobs",
            SameTenantOtherPrincipalKey,
            CreateJobPayload("independent principal submission"));

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, rotated.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, otherPrincipal.StatusCode);
    }

    [Fact]
    public async Task IdempotencyKey_IsNamespacedByTenantAndPrincipal()
    {
        using var factory = CreateFactory(StandardCredentials());
        using var client = factory.CreateClient();
        const string idempotencyKey = "shared-control-plane-request-42";
        var payload = CreateJobPayload("owner-scoped idempotency");

        using var firstA = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/jobs",
            CurrentKey,
            payload,
            idempotencyKey);
        using var firstB = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/jobs",
            SameTenantOtherPrincipalKey,
            payload,
            idempotencyKey);
        Assert.Equal(HttpStatusCode.Accepted, firstA.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, firstB.StatusCode);
        Assert.Equal("false", Assert.Single(firstA.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal("false", Assert.Single(firstB.Headers.GetValues("Idempotency-Replayed")));
        var jobA = await firstA.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        var jobB = await firstB.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        Assert.NotNull(jobA);
        Assert.NotNull(jobB);
        Assert.NotEqual(jobA.JobId, jobB.JobId);

        using var replayA = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/jobs",
            NextKey,
            payload,
            idempotencyKey);
        using var replayB = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/jobs",
            SameTenantOtherPrincipalKey,
            payload,
            idempotencyKey);
        Assert.Equal(HttpStatusCode.Accepted, replayA.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, replayB.StatusCode);
        Assert.Equal("true", Assert.Single(replayA.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal("true", Assert.Single(replayB.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal(jobA.JobId, (await replayA.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!.JobId);
        Assert.Equal(jobB.JobId, (await replayB.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!.JobId);
    }

    [Fact]
    public async Task Conversations_ArePartitionedByOwnerAndSharedAcrossRotatedKeys()
    {
        using var factory = CreateFactory(StandardCredentials());
        using var client = factory.CreateClient();
        var conversationId = Guid.NewGuid();

        var a1 = await PostConversationAsync(client, conversationId, CurrentKey, "owner-a-current");
        var b1 = await PostConversationAsync(client, conversationId, SameTenantOtherPrincipalKey, "owner-b");
        var c1 = await PostConversationAsync(client, conversationId, OtherTenantKey, "owner-c");
        var a2 = await PostConversationAsync(client, conversationId, NextKey, "owner-a-next");

        Assert.Equal(1, a1.Sequence);
        Assert.Equal(1, b1.Sequence);
        Assert.Equal(1, c1.Sequence);
        Assert.Equal(2, a2.Sequence);

        var messagesA = await GetConversationAsync(client, conversationId, NextKey);
        var messagesB = await GetConversationAsync(client, conversationId, SameTenantOtherPrincipalKey);
        var messagesC = await GetConversationAsync(client, conversationId, OtherTenantKey);

        Assert.Equal(new[] { "owner-a-current", "owner-a-next" }, messagesA.Select(entry => entry.Content));
        Assert.Equal(new[] { "owner-b" }, messagesB.Select(entry => entry.Content));
        Assert.Equal(new[] { "owner-c" }, messagesC.Select(entry => entry.Content));
    }

    [Fact]
    public async Task MissingEndpointScopes_ReturnForbiddenProblemInsteadOfLeakingResourceExistence()
    {
        var credentials = new[]
        {
            Credential(
                "read-only-api-key-000000000000000000000000001",
                '2',
                TenantA,
                PrincipalA,
                AgentApiScope.JobsRead),
            Credential(
                "submit-only-api-key-00000000000000000000000002",
                '3',
                TenantA,
                PrincipalA,
                AgentApiScope.JobsSubmit),
            Credential(
                "control-only-api-key-0000000000000000000000003",
                '4',
                TenantA,
                PrincipalA,
                AgentApiScope.JobsControl),
            Credential(
                "conversation-read-api-key-000000000000000000004",
                '5',
                TenantA,
                PrincipalA,
                AgentApiScope.ConversationsRead),
            Credential(
                "conversation-write-api-key-00000000000000000005",
                '6',
                TenantA,
                PrincipalA,
                AgentApiScope.ConversationsWrite)
        };
        using var factory = CreateFactory(credentials);
        using var client = factory.CreateClient();
        var jobId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();

        await AssertInsufficientScopeAsync(
            SendAsync(
                client,
                HttpMethod.Post,
                "/api/jobs",
                credentials[0].ApiKey,
                CreateJobPayload("scope-gated create")),
            AgentApiScope.JobsSubmit);
        await AssertInsufficientScopeAsync(
            SendAsync(client, HttpMethod.Get, $"/api/jobs/{jobId:D}", credentials[1].ApiKey),
            AgentApiScope.JobsRead);
        await AssertInsufficientScopeAsync(
            SendAsync(client, HttpMethod.Get, $"/api/jobs/{jobId:D}/events", credentials[1].ApiKey),
            AgentApiScope.JobsRead);
        await AssertInsufficientScopeAsync(
            SendAsync(client, HttpMethod.Post, $"/api/jobs/{jobId:D}/cancel", credentials[0].ApiKey),
            AgentApiScope.JobsControl);
        await AssertInsufficientScopeAsync(
            SendAsync(client, HttpMethod.Post, $"/api/jobs/{jobId:D}/approve", credentials[0].ApiKey, new { }),
            AgentApiScope.JobsControl);
        await AssertInsufficientScopeAsync(
            SendAsync(client, HttpMethod.Post, $"/api/jobs/{jobId:D}/reject", credentials[0].ApiKey),
            AgentApiScope.JobsControl);
        await AssertInsufficientScopeAsync(
            SendAsync(client, HttpMethod.Post, $"/api/jobs/{jobId:D}/retry", credentials[2].ApiKey),
            AgentApiScope.JobsSubmit,
            AgentApiScope.JobsControl);
        await AssertInsufficientScopeAsync(
            SendAsync(
                client,
                HttpMethod.Get,
                $"/api/conversations/{conversationId:D}/messages",
                credentials[4].ApiKey),
            AgentApiScope.ConversationsRead);
        await AssertInsufficientScopeAsync(
            SendAsync(
                client,
                HttpMethod.Post,
                $"/api/conversations/{conversationId:D}/messages",
                credentials[3].ApiKey,
                new { role = "User", content = "scope denied" }),
            AgentApiScope.ConversationsWrite);
    }

    private static IReadOnlyList<TestCredential> StandardCredentials() =>
    [
        Credential(CurrentKey, 'c', TenantA, PrincipalA, AllScopes),
        Credential(NextKey, 'd', TenantA, PrincipalA, AllScopes),
        Credential(SameTenantOtherPrincipalKey, '2', TenantA, PrincipalB, AllScopes),
        Credential(OtherTenantKey, '3', TenantC, PrincipalC, AllScopes)
    ];

    private static TestCredential Credential(
        string apiKey,
        char credentialDigestCharacter,
        string tenantIdSha256,
        string principalIdSha256,
        params AgentApiScope[] scopes) =>
        new(
            apiKey,
            new string(credentialDigestCharacter, 64),
            tenantIdSha256,
            principalIdSha256,
            scopes);

    private static WebApplicationFactory<Program> CreateFactory(
        IReadOnlyList<TestCredential> credentials,
        int jobSubmissionPermitLimit = 100) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentJobs:Provider", "File");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["AgentApi:RequireApiKey"] = "true",
                    ["AgentApi:GlobalPermitLimit"] = "1000",
                    ["AgentApi:JobSubmissionPermitLimit"] = jobSubmissionPermitLimit.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["AgentApi:RateLimitWindowSeconds"] = "3600",
                    ["AgentJobs:DurablePollIntervalMilliseconds"] = "50"
                };
                for (var index = 0; index < credentials.Count; index++)
                {
                    var credential = credentials[index];
                    settings[$"AgentApi:Credentials:{index}:ApiKey"] = credential.ApiKey;
                    settings[$"AgentApi:Credentials:{index}:CredentialIdSha256"] = credential.CredentialIdSha256;
                    settings[$"AgentApi:Credentials:{index}:TenantIdSha256"] = credential.TenantIdSha256;
                    settings[$"AgentApi:Credentials:{index}:PrincipalIdSha256"] = credential.PrincipalIdSha256;
                    for (var scopeIndex = 0; scopeIndex < credential.Scopes.Count; scopeIndex++)
                    {
                        settings[$"AgentApi:Credentials:{index}:Scopes:{scopeIndex}"] =
                            credential.Scopes[scopeIndex].ToString();
                    }
                }
                configuration.AddInMemoryCollection(settings);
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentOrchestrator>();
                services.AddSingleton<IAgentOrchestrator, ImmediateSuccessOrchestrator>();
            });
        });

    private static object CreateJobPayload(string task) => new
    {
        task,
        projectPath = Path.GetTempPath(),
        sourceIdentity = "tenant-a/storage-7/repository-42",
        requireHumanApproval = false
    };

    private static async Task<AgentRunJob> CreateJobAsync(
        HttpClient client,
        string apiKey,
        string? idempotencyKey = null)
    {
        using var response = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/jobs",
            apiKey,
            CreateJobPayload("create owner-isolated job"),
            idempotencyKey);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))!;
    }

    private static async Task<ConversationEntry> PostConversationAsync(
        HttpClient client,
        Guid conversationId,
        string apiKey,
        string content)
    {
        using var response = await SendAsync(
            client,
            HttpMethod.Post,
            $"/api/conversations/{conversationId:D}/messages",
            apiKey,
            new { role = "User", content });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ConversationEntry>(JsonOptions))!;
    }

    private static async Task<IReadOnlyList<ConversationEntry>> GetConversationAsync(
        HttpClient client,
        Guid conversationId,
        string apiKey)
    {
        using var response = await SendAsync(
            client,
            HttpMethod.Get,
            $"/api/conversations/{conversationId:D}/messages",
            apiKey);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<ConversationEntry>>(JsonOptions))!;
    }

    private static async Task<AgentRunJob> WaitForStatusAsync(
        HttpClient client,
        Guid jobId,
        string apiKey,
        AgentJobStatus expected)
    {
        AgentRunJob? last = null;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            using var response = await SendAsync(
                client,
                HttpMethod.Get,
                $"/api/jobs/{jobId:D}",
                apiKey);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            last = await response.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
            if (last?.Status == expected)
                return last;
            await Task.Delay(20);
        }
        throw new TimeoutException(
            $"Job {jobId:D} did not reach {expected}; last status was {last?.Status}.");
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string endpoint,
        string apiKey,
        object? body = null,
        string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (idempotencyKey is not null)
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static async Task AssertStatusAsync(
        Task<HttpResponseMessage> responseTask,
        HttpStatusCode expected)
    {
        using var response = await responseTask;
        Assert.Equal(expected, response.StatusCode);
    }

    private static async Task AssertInsufficientScopeAsync(
        Task<HttpResponseMessage> responseTask,
        params AgentApiScope[] expectedScopes)
    {
        using var response = await responseTask;
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var root = document.RootElement;
        Assert.Equal("urn:coding-agent:problem:insufficient-scope", root.GetProperty("type").GetString());
        Assert.Equal("insufficient_scope", root.GetProperty("code").GetString());
        Assert.Equal(
            expectedScopes.Select(scope => scope.ToString()),
            root.GetProperty("requiredScopes").EnumerateArray().Select(value => value.GetString()));
    }

    private sealed record TestCredential(
        string ApiKey,
        string CredentialIdSha256,
        string TenantIdSha256,
        string PrincipalIdSha256,
        IReadOnlyList<AgentApiScope> Scopes);

    private sealed class ImmediateSuccessOrchestrator : IAgentOrchestrator
    {
        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(CreateResult(request, Guid.NewGuid()));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromResult(CreateResult(request, Guid.NewGuid()));

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken) =>
            Task.FromResult(CreateResult(request, executionContext.RunId));

        private static AgentRunResult CreateResult(AgentRunRequest request, Guid runId) => new()
        {
            RunId = runId,
            ConversationId = request.ConversationId ?? runId,
            ResourceOwner = request.ResourceOwner,
            Status = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow,
            Validation = new ValidationSummary
            {
                Restore = Success("restore"),
                Build = Success("build"),
                Test = Success("test")
            }
        };

        private static CommandResult Success(string command) => new()
        {
            Status = CommandExecutionStatus.Succeeded,
            FileName = "dotnet",
            Arguments = command,
            ExitCode = 0
        };
    }
}
