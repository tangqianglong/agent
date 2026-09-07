using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Contracts;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.IntegrationTests;

public sealed class HostRoleEndpointTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    [Fact]
    public async Task ApiRole_MapsControllers_ButNeverClaimsWorkerLeases()
    {
        var store = new RoleProbeJobStore();
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/jobs", new RunAgentRequest
        {
            Task = "verify API-only host",
            ProjectPath = Path.GetTempPath()
        });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await Task.Delay(150);
        Assert.Equal(0, store.JobClaimCalls);
        Assert.Equal(0, store.DecisionClaimCalls);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task ApiRole_ApprovalEndpoints_PersistIntent_Return202_AndEnforceDecisionConsistency()
    {
        var store = new RoleProbeJobStore();
        var job = CreateAwaitingApprovalJob(ApprovalIntegrationMode.CherryPick);
        store.Seed(job);
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();

        var approve = await client.PostAsJsonAsync(
            $"/api/jobs/{job.JobId}/approve",
            new { integrationMode = "cherryPick" });

        Assert.Equal(HttpStatusCode.Accepted, approve.StatusCode);
        Assert.Equal($"/api/jobs/{job.JobId}", approve.Headers.Location?.AbsolutePath);
        var accepted = await approve.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        Assert.Equal(AgentJobStatus.ApprovalIntegrating, accepted?.Status);
        Assert.Equal(1, accepted?.Result?.Approval?.DecisionJournalVersion);
        Assert.Null(accepted?.Result?.Approval?.DecisionExecutionStartedAt);
        Assert.Equal(1, store.DecisionSubmitCalls);

        var sameDecision = await client.PostAsJsonAsync(
            $"/api/jobs/{job.JobId}/approve",
            new { integrationMode = "cherryPick" });
        Assert.Equal(HttpStatusCode.Accepted, sameDecision.StatusCode);
        Assert.Equal(1, store.DecisionSubmitCalls);

        var differentMode = await client.PostAsJsonAsync(
            $"/api/jobs/{job.JobId}/approve",
            new { integrationMode = "commitOnly" });
        Assert.Equal(HttpStatusCode.Conflict, differentMode.StatusCode);
        Assert.Equal(1, store.DecisionSubmitCalls);
        Assert.Equal(0, store.JobClaimCalls);
        Assert.Equal(0, store.DecisionClaimCalls);
    }

    [Fact]
    public async Task ApiRole_RejectEndpoint_PersistsIntent_Returns202_AndRejectsOppositeDecision()
    {
        var store = new RoleProbeJobStore();
        var job = CreateAwaitingApprovalJob(ApprovalIntegrationMode.CommitOnly);
        store.Seed(job);
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();

        var reject = await client.PostAsync($"/api/jobs/{job.JobId}/reject", null);

        Assert.Equal(HttpStatusCode.Accepted, reject.StatusCode);
        Assert.Equal($"/api/jobs/{job.JobId}", reject.Headers.Location?.AbsolutePath);
        var accepted = await reject.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        Assert.Equal(AgentJobStatus.Rejecting, accepted?.Status);
        Assert.Equal(1, accepted?.Result?.Approval?.DecisionJournalVersion);
        Assert.Null(accepted?.Result?.Approval?.DecisionExecutionStartedAt);
        Assert.Equal(1, store.DecisionSubmitCalls);

        Assert.Equal(
            HttpStatusCode.Accepted,
            (await client.PostAsync($"/api/jobs/{job.JobId}/reject", null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync(
                $"/api/jobs/{job.JobId}/approve",
                new { integrationMode = "commitOnly" })).StatusCode);
        Assert.Equal(1, store.DecisionSubmitCalls);
        Assert.Equal(0, store.JobClaimCalls);
        Assert.Equal(0, store.DecisionClaimCalls);
    }

    [Theory]
    [InlineData(true, AgentJobStatus.ApprovalIntegrating)]
    [InlineData(false, AgentJobStatus.Rejecting)]
    public async Task ApiRole_CancelActiveDecision_ReturnsExplicit409WithoutMutatingIntent(
        bool approve,
        AgentJobStatus decisionStatus)
    {
        var store = new RoleProbeJobStore();
        var job = CreateAwaitingApprovalJob(ApprovalIntegrationMode.CherryPick);
        store.Seed(job);
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();

        using var decision = approve
            ? await client.PostAsJsonAsync(
                $"/api/jobs/{job.JobId}/approve",
                new { integrationMode = "cherryPick" })
            : await client.PostAsync($"/api/jobs/{job.JobId}/reject", null);
        Assert.Equal(HttpStatusCode.Accepted, decision.StatusCode);
        var active = await decision.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions);
        Assert.Equal(decisionStatus, active?.Status);
        Assert.False(active?.CancellationRequested);

        using var cancellationRequest = CreateCancellationRequest(
            job.JobId,
            "active-decision-cancellation-key");
        using var cancellation = await client.SendAsync(cancellationRequest);

        Assert.Equal(HttpStatusCode.Conflict, cancellation.StatusCode);
        var problem = await cancellation.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.NotNull(problem);
        Assert.Equal((int)HttpStatusCode.Conflict, problem.Status);
        Assert.Equal("任务正在执行不可中断的审批决定", problem.Title);
        Assert.Contains("durable decision", problem.Detail, StringComparison.Ordinal);
        Assert.Equal(1, store.CancellationCalls);

        var persisted = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(job.JobId, CancellationToken.None));
        Assert.Equal(decisionStatus, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Integrating, persisted.Job.RunStatus);
        Assert.False(persisted.Job.CancellationRequested);
        Assert.Equal(0, store.CancellationIdempotencyLedgerCount);
    }

    [Fact]
    public async Task ApiRole_KeyedCancellation_ReturnsAcceptedThenExactReplayHeaders()
    {
        var store = new RoleProbeJobStore();
        var job = CreateQueuedJob();
        store.Seed(job);
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();

        using var firstRequest = CreateCancellationRequest(job.JobId, "cancel-once-key");
        using var first = await client.SendAsync(firstRequest);
        using var replayRequest = CreateCancellationRequest(job.JobId, "cancel-once-key");
        using var replay = await client.SendAsync(replayRequest);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("false", Assert.Single(first.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal("Accepted", Assert.Single(first.Headers.GetValues("Cancellation-Disposition")));
        Assert.True((await first.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))?.CancellationRequested);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal("ExactReplay", Assert.Single(replay.Headers.GetValues("Cancellation-Disposition")));
        Assert.True((await replay.Content.ReadFromJsonAsync<AgentRunJob>(JsonOptions))?.CancellationRequested);
        Assert.Equal(2, store.CancellationCalls);
        Assert.Equal(1, store.CancellationIdempotencyLedgerCount);
    }

    [Fact]
    public async Task ApiRole_KeyedCancellationConflict_Returns409WithoutMutatingSecondJob()
    {
        var store = new RoleProbeJobStore();
        var firstJob = CreateQueuedJob();
        var secondJob = CreateQueuedJob();
        store.Seed(firstJob);
        store.Seed(secondJob);
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();

        using var firstRequest = CreateCancellationRequest(firstJob.JobId, "shared-cancel-key");
        using var first = await client.SendAsync(firstRequest);
        using var conflictingRequest = CreateCancellationRequest(secondJob.JobId, "shared-cancel-key");
        using var conflict = await client.SendAsync(conflictingRequest);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var problem = await conflict.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal((int)HttpStatusCode.Conflict, problem?.Status);
        Assert.Equal("Idempotency-Key 已用于不同取消请求", problem?.Title);
        Assert.Equal(1, store.CancellationIdempotencyLedgerCount);
        var persisted = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(secondJob.JobId, CancellationToken.None));
        Assert.False(persisted.Job.CancellationRequested);
    }

    [Fact]
    public async Task ApiRole_KeyedCancellationNotFound_Replays404WithExactReplayHeader()
    {
        var store = new RoleProbeJobStore();
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();
        var jobId = Guid.NewGuid();

        using var firstRequest = CreateCancellationRequest(jobId, "missing-cancel-key");
        using var first = await client.SendAsync(firstRequest);
        using var replayRequest = CreateCancellationRequest(jobId, "missing-cancel-key");
        using var replay = await client.SendAsync(replayRequest);

        Assert.Equal(HttpStatusCode.NotFound, first.StatusCode);
        Assert.Equal("false", Assert.Single(first.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal("NotFound", Assert.Single(first.Headers.GetValues("Cancellation-Disposition")));
        Assert.Equal(HttpStatusCode.NotFound, replay.StatusCode);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal("ExactReplay", Assert.Single(replay.Headers.GetValues("Cancellation-Disposition")));
        Assert.Equal(1, store.CancellationIdempotencyLedgerCount);
    }

    [Fact]
    public async Task ApiRole_KeyedCancellationUnsupported_Returns503BeforeStoreMutation()
    {
        var store = new RoleProbeJobStore
        {
            SupportsDurableCancellationIdempotency = false
        };
        var job = CreateQueuedJob();
        store.Seed(job);
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();

        using var request = CreateCancellationRequest(job.JobId, "unsupported-cancel-key");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal((int)HttpStatusCode.ServiceUnavailable, problem?.Status);
        Assert.Equal("取消请求幂等存储不可用", problem?.Title);
        Assert.Equal(0, store.CancellationCalls);
        Assert.Equal(0, store.CancellationIdempotencyLedgerCount);
        var persisted = Assert.IsType<AgentJobSnapshot>(
            await store.LoadJobAsync(job.JobId, CancellationToken.None));
        Assert.False(persisted.Job.CancellationRequested);
    }

    [Fact]
    public async Task ApiRole_InvalidCancellationIdempotencyKeys_Return400BeforeStoreMutation()
    {
        var store = new RoleProbeJobStore();
        var job = CreateQueuedJob();
        store.Seed(job);
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();
        var invalidKeys = new[]
        {
            "   ",
            "bad\u0001key",
            new string('界', 86)
        };

        foreach (var invalidKey in invalidKeys)
        {
            using var request = CreateCancellationRequest(job.JobId, invalidKey);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
            Assert.Equal((int)HttpStatusCode.BadRequest, problem?.Status);
            Assert.Equal("无效的 Idempotency-Key", problem?.Title);
        }

        Assert.Equal(0, store.CancellationCalls);
        Assert.Equal(0, store.CancellationIdempotencyLedgerCount);
    }

    [Fact]
    public async Task ApiRole_MultipleCancellationIdempotencyHeaders_Return400BeforeStoreMutation()
    {
        var store = new RoleProbeJobStore();
        var job = CreateQueuedJob();
        store.Seed(job);
        using var factory = CreateFactory(AgentHostRole.Api, store);
        using var client = factory.CreateClient();

        using var request = CreateCancellationRequest(job.JobId, "first-key", "second-key");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(JsonOptions);
        Assert.Equal((int)HttpStatusCode.BadRequest, problem?.Status);
        Assert.Equal("无效的 Idempotency-Key", problem?.Title);
        Assert.Equal(0, store.CancellationCalls);
        Assert.Equal(0, store.CancellationIdempotencyLedgerCount);
    }

    [Fact]
    public async Task WorkerRole_MapsOnlyHealth_AndRunsDurableClaimLoops()
    {
        var store = new RoleProbeJobStore();
        using var factory = CreateFactory(AgentHostRole.Worker, store);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/jobs/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);

        await WaitUntilAsync(
            () => store.JobClaimCalls > 0 && store.DecisionClaimCalls > 0,
            TimeSpan.FromSeconds(3));
    }

    private static HttpRequestMessage CreateCancellationRequest(Guid jobId, params string[] idempotencyKeys)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{jobId}/cancel");
        if (idempotencyKeys.Length > 0)
            Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKeys));
        return request;
    }

    private static AgentRunJob CreateQueuedJob() => new()
    {
        Request = new AgentRunRequest
        {
            Task = "cancel queued job",
            ProjectPath = Path.GetTempPath()
        },
        Status = AgentJobStatus.Queued,
        RunStatus = AgentRunStatus.Pending,
        CurrentMessage = "queued"
    };

    private static AgentRunJob CreateAwaitingApprovalJob(ApprovalIntegrationMode mode)
    {
        var projectPath = Path.GetTempPath();
        return new AgentRunJob
        {
            Request = new AgentRunRequest
            {
                ConversationId = Guid.NewGuid(),
                Task = "host role approval test",
                ProjectPath = projectPath,
                RequireHumanApproval = true,
                ApprovalMode = mode
            },
            Status = AgentJobStatus.AwaitingApproval,
            RunStatus = AgentRunStatus.AwaitingApproval,
            CurrentMessage = "Awaiting approval.",
            Result = new AgentRunResult
            {
                Status = AgentRunStatus.AwaitingApproval,
                CommitSha = new string('c', 40),
                Approval = new ApprovalCheckpoint
                {
                    RepositoryRoot = projectPath,
                    SourcePath = projectPath,
                    WorktreePath = Path.Combine(projectPath, "coding-agent-role-test", Guid.NewGuid().ToString("N")),
                    TemporaryBranch = "coding-agent/role-test",
                    BaseHeadSha = new string('a', 40),
                    SourceStatus = "clean",
                    CommitSha = new string('c', 40),
                    IntegrationMode = mode
                }
            }
        };
    }

    private static WebApplicationFactory<Program> CreateFactory(AgentHostRole role, RoleProbeJobStore store) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentHost:Role", role.ToString());
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            TestDeploymentRouteMaterial.ConfigureMatchingDockerWorker(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentHost:Role"] = role.ToString(),
                    ["AgentJobs:Provider"] = "SqlServer",
                    ["AgentJournal:Provider"] = "SqlServer",
                    ["ConnectionStrings:CodingAgent"] = "Server=unused;Initial Catalog=unused;",
                    ["AgentJobs:SqlServer:ConnectionString"] = "Server=unused;Initial Catalog=unused;",
                    ["AgentJobs:DurablePollIntervalMilliseconds"] = "50",
                    ["AgentApi:RequireApiKey"] = "false",
                    ["OpenTelemetry:Enabled"] = "false"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAgentJobStore>();
                services.AddSingleton<IAgentJobStore>(store);
                services.RemoveAll<IActionJournalRepository>();
                services.AddSingleton<IActionJournalRepository, RoleProbeActionJournalRepository>();
                services.RemoveAll<ILlmRunFinalizationStore>();
                services.AddSingleton<ILlmRunFinalizationStore>(
                    NoopLlmRunFinalizationStore.Instance);
                services.RemoveAll<IDeveloperSessionRunFinalizationStore>();
                services.AddSingleton<IDeveloperSessionRunFinalizationStore>(
                    NoopDeveloperSessionRunFinalizationStore.Instance);
                services.RemoveAll<IWorkerExecutionAdmissionGate>();
                services.AddSingleton<IWorkerExecutionAdmissionGate>(
                    role == AgentHostRole.Api
                        ? DisabledWorkerExecutionAdmissionGate.Instance
                        : TestAdmissionGates.OpenWorker);
            });
        });

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("The worker host did not start its durable claim loops.");
            await Task.Delay(25);
        }
    }

    private sealed class NoopLlmRunFinalizationStore : ILlmRunFinalizationStore
    {
        public static readonly NoopLlmRunFinalizationStore Instance = new();

        private NoopLlmRunFinalizationStore()
        {
        }

        public Task<RunAttemptLlmOperationConvergence> ConvergeRunAttemptLlmOperationsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RunAttemptLlmOperationConvergence(0, 0, 0, 0, 0));
    }

    private sealed class RoleProbeActionJournalRepository : IActionJournalRepository
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<RunAttemptHandle> PrepareRunAttemptAsync(
            ActionJournalLease lease,
            RunAttemptDefinition definition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RunAttemptActionConvergence> ConvergeRunAttemptActionsAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new RunAttemptActionConvergence(0, 0, 0, 0, 0));

        public Task<RunAttemptHandle> TransitionRunAttemptAsync(
            ActionJournalLease lease,
            Guid runAttemptId,
            RunAttemptTransition transition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<NodeExecutionHandle> PrepareNodeExecutionAsync(
            ActionJournalLease lease,
            NodeExecutionDefinition definition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ActionOperationHandle> PrepareActionOperationAsync(
            ActionJournalLease lease,
            ActionOperationDefinition definition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ActionOperationHandle> TransitionActionOperationAsync(
            ActionJournalLease lease,
            Guid operationId,
            ActionOperationTransition transition,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<VerifiedActionOutput?> GetVerifiedOutputAsync(
            Guid operationId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ActionOperationEvent>> GetEventsAsync(
            Guid operationId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RoleProbeJobStore : IAgentJobStore
    {
        private readonly ConcurrentDictionary<Guid, AgentJobSnapshot> _jobs = new();
        private readonly object _createSync = new();
        private readonly object _cancellationSync = new();
        private readonly Dictionary<string, CancellationLedgerEntry> _cancellationLedger = [];
        private int _jobClaimCalls;
        private int _decisionClaimCalls;
        private int _decisionSubmitCalls;
        private int _cancellationCalls;

        public bool SupportsDistributedLeases => true;
        public bool SupportsDurableCancellationIdempotency { get; set; } = true;
        public int JobClaimCalls => Volatile.Read(ref _jobClaimCalls);
        public int DecisionClaimCalls => Volatile.Read(ref _decisionClaimCalls);
        public int DecisionSubmitCalls => Volatile.Read(ref _decisionSubmitCalls);
        public int CancellationCalls => Volatile.Read(ref _cancellationCalls);
        public int CancellationIdempotencyLedgerCount
        {
            get
            {
                lock (_cancellationSync) return _cancellationLedger.Count;
            }
        }

        public void Seed(AgentRunJob job) => _jobs[job.JobId] = new AgentJobSnapshot(job, []);

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>(_jobs.Values.ToArray());

        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken) =>
            Task.FromResult(_jobs.TryGetValue(jobId, out var snapshot) ? snapshot : null);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken)
        {
            _jobs[snapshot.Job.JobId] = snapshot;
            return Task.CompletedTask;
        }

        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(
            AgentJobSnapshot snapshot,
            int maxActiveJobs,
            int maxAttemptsPerLineage,
            CancellationToken cancellationToken)
        {
            if (maxAttemptsPerLineage <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerLineage));
            return TryCreateIdempotentAsync(snapshot, maxActiveJobs, cancellationToken);
        }

        public Task<AgentJobCreateResult> TryCreateIdempotentAsync(
            AgentJobSnapshot snapshot,
            int maxActiveJobs,
            CancellationToken cancellationToken)
        {
            lock (_createSync)
            {
                if (snapshot.Idempotency is { } idempotency)
                {
                    var keyed = _jobs.Values
                        .Where(item => string.Equals(
                            item.Idempotency?.KeyHash,
                            idempotency.KeyHash,
                            StringComparison.Ordinal))
                        .ToArray();
                    if (keyed.Length > 1)
                        throw new InvalidOperationException("Duplicate durable idempotency ledger entries were detected.");
                    if (keyed.Length == 1)
                    {
                        return Task.FromResult(string.Equals(
                            keyed[0].Idempotency!.RequestHash,
                            idempotency.RequestHash,
                            StringComparison.Ordinal)
                                ? AgentJobCreateResult.Replayed(keyed[0])
                                : AgentJobCreateResult.Conflict());
                    }
                }

                if (snapshot.Job.ParentJobId is Guid parentJobId)
                {
                    var successors = _jobs.Values
                        .Where(item => item.Job.ParentJobId == parentJobId)
                        .ToArray();
                    if (successors.Length > 1)
                        throw new InvalidOperationException("Duplicate durable retry successors were detected.");
                    if (successors.Length == 1)
                        return Task.FromResult(AgentJobCreateResult.SuccessorExists(successors[0]));
                }

                if (_jobs.Values.Count(item => !item.Job.IsTerminal) >= maxActiveJobs)
                    return Task.FromResult(AgentJobCreateResult.CapacityExceeded());
                return Task.FromResult(_jobs.TryAdd(snapshot.Job.JobId, snapshot)
                    ? AgentJobCreateResult.Created(snapshot)
                    : AgentJobCreateResult.Conflict());
            }
        }

        public Task<bool> TrySubmitDecisionAsync(
            AgentJobSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            if (!_jobs.TryGetValue(snapshot.Job.JobId, out var current) ||
                current.Job.Status != AgentJobStatus.AwaitingApproval ||
                snapshot.Job.Status is not (AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting))
                return Task.FromResult(false);

            if (!_jobs.TryUpdate(snapshot.Job.JobId, snapshot, current))
                return Task.FromResult(false);

            Interlocked.Increment(ref _decisionSubmitCalls);
            return Task.FromResult(true);
        }

        public async Task<bool> RequestCancellationAsync(Guid jobId, CancellationToken cancellationToken) =>
            (await RequestCancellationAsync(
                jobId,
                AgentResourceOwner.LocalDevelopment,
                null,
                cancellationToken)).WasAccepted;

        public Task<AgentJobCancellationResult> RequestCancellationAsync(
            Guid jobId,
            AgentJobCancellationIdempotency? idempotency,
            CancellationToken cancellationToken) =>
            RequestCancellationAsync(
                jobId,
                AgentResourceOwner.LocalDevelopment,
                idempotency,
                cancellationToken);

        public Task<AgentJobCancellationResult> RequestCancellationAsync(
            Guid jobId,
            AgentResourceOwner owner,
            AgentJobCancellationIdempotency? idempotency,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _cancellationCalls);
            lock (_cancellationSync)
            {
                if (idempotency is not null &&
                    _cancellationLedger.TryGetValue(idempotency.KeyHash, out var existing))
                {
                    if (existing.JobId != jobId ||
                        !string.Equals(existing.RequestHash, idempotency.RequestHash, StringComparison.Ordinal))
                    {
                        throw new AgentJobCancellationIdempotencyConflictException(jobId);
                    }

                    return Task.FromResult(AgentJobCancellationResult.ExactReplay(
                        existing.InitialResult.RequestId,
                        existing.InitialResult.JobStatus,
                        existing.InitialResult.JobUpdatedAt));
                }

                AgentJobCancellationResult result;
                if (!_jobs.TryGetValue(jobId, out var snapshot) || snapshot.Owner != owner)
                {
                    result = AgentJobCancellationResult.NotFound();
                }
                else if (snapshot.Job.Status is AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting)
                {
                    throw new AgentJobCancellationConflictException(jobId);
                }
                else if (snapshot.Job.IsTerminal)
                {
                    result = AgentJobCancellationResult.TerminalReplay(jobStatus: snapshot.Job.Status);
                }
                else
                {
                    snapshot.Job.CancellationRequested = true;
                    result = AgentJobCancellationResult.Accepted(Guid.NewGuid(), snapshot.Job.Status);
                }

                if (idempotency is not null)
                {
                    _cancellationLedger.Add(
                        idempotency.KeyHash,
                        new CancellationLedgerEntry(jobId, idempotency.RequestHash, result));
                }

                return Task.FromResult(result);
            }
        }

        public Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _jobClaimCalls);
            return Task.FromResult<AgentJobLease?>(null);
        }

        public Task<AgentJobLease?> TryClaimNextDecisionAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _decisionClaimCalls);
            return Task.FromResult<AgentJobLease?>(null);
        }

        private sealed record CancellationLedgerEntry(
            Guid JobId,
            string RequestHash,
            AgentJobCancellationResult InitialResult);
    }
}


