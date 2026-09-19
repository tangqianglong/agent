using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Api.Security;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed partial class SqlServerAgentJobCommandApprovalSuspensionTests(SqlServerAgentJobStoreDatabase database)
{
    private const string DecisionActorSha256 = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string DecisionIdempotencyKeySha256 = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
    private const string DecisionTicketSha256 = "9999999999999999999999999999999999999999999999999999999999999999";
    private const string TestProjectScopeSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly AgentDeploymentRouteIdentity DeploymentRoute = new(
        AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
        new string('a', 64));

    [SqlServerConfiguredFact]
    public async Task SuspendForCommandApprovalAsync_CreatesExactRequestPersistsWaitAndReleasesLeaseAtomically()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("atomic");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);

        var result = await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);

        Assert.False(result.IdempotentReplay);
        Assert.Equal(request.ApprovalId, result.ApprovalId);
        Assert.Equal(request.OperationId, result.OperationId);
        Assert.True(result.RequestedAt < result.ExpiresAt);
        Assert.InRange(
            result.ExpiresAt - result.RequestedAt,
            TimeSpan.FromSeconds(119),
            TimeSpan.FromSeconds(121));

        var persisted = Assert.IsType<AgentJobSnapshot>(
            await fixture.JobStore.LoadJobAsync(wait.Job.JobId, CancellationToken.None));
        Assert.Equal(AgentJobStatus.AwaitingApproval, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.AwaitingApproval, persisted.Job.RunStatus);
        Assert.Equal(AgentJobWaitKind.CommandExecution, persisted.Job.WaitState?.Kind);
        Assert.Equal(2, persisted.Events.Count);
        Assert.Equal("job.command-approval-requested", persisted.Events[^1].Progress.EventType);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                job.Status, job.LeaseOwner, job.LeaseExpiresAt, job.FencingToken,
                job.DeploymentRouteSchemaVersion, job.DeploymentRouteSha256,
                approval.Status, approval.OperationId, approval.CommandFingerprintSha256,
                approval.AuthorizationPolicySha256, approval.OperationInputHash,
                (SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents AS event
                 WHERE event.ApprovalId = approval.ApprovalId),
                operation.Status, operation.DispatchCount
            FROM agent.AgentJobs AS job
            INNER JOIN agent.AgentCommandApprovalRequests AS approval ON approval.JobId = job.JobId
            INNER JOIN agent.AgentActionOperations AS operation ON operation.OperationId = approval.OperationId
            WHERE job.JobId = @JobId AND approval.ApprovalId = @ApprovalId;
            """;
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId });
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
        {
            Value = request.ApprovalId
        });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((byte)AgentJobStatus.AwaitingApproval, reader.GetByte(0));
        Assert.True(reader.IsDBNull(1));
        Assert.True(reader.IsDBNull(2));
        Assert.Equal(fixture.JobLease.FencingToken, reader.GetInt64(3));
        Assert.Equal(DeploymentRoute.SchemaVersion, reader.GetInt16(4));
        Assert.Equal(DeploymentRoute.Sha256, reader.GetString(5));
        Assert.Equal((byte)DurableCommandApprovalStatus.Pending, reader.GetByte(6));
        Assert.Equal(fixture.Definition.OperationId, reader.GetGuid(7));
        Assert.Equal(fixture.Binding.CommandFingerprintSha256, reader.GetString(8));
        Assert.Equal(fixture.Binding.AuthorizationPolicySha256, reader.GetString(9));
        Assert.Equal(fixture.Definition.InputHash, reader.GetString(10));
        Assert.Equal(1, reader.GetInt32(11));
        Assert.Equal((byte)DurableOperationStatus.Prepared, reader.GetByte(12));
        Assert.Equal(0, reader.GetInt32(13));
        Assert.False(await reader.ReadAsync());

        var replay = await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalRequests WHERE OperationId = @OperationId;",
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = request.OperationId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task SuspendForCommandApprovalAsync_StaleFenceCreatesNoRequestAndLeavesJobRunning()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("stale-fence");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var staleLease = fixture.JournalLease with
        {
            FencingToken = fixture.JournalLease.FencingToken + 1
        };

        await Assert.ThrowsAsync<AgentJobLeaseLostException>(() =>
            fixture.JobStore.SuspendForCommandApprovalAsync(
                wait,
                staleLease,
                CreateSuspension(fixture.Definition, fixture.Binding),
                CancellationToken.None));

        Assert.Equal(0, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal((byte)AgentJobStatus.Running, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal(fixture.JobLease.LeaseOwner, await ScalarAsync<string>(
            fixture.ConnectionString,
            "SELECT LeaseOwner FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task SuspendForCommandApprovalAsync_JobEventFailureRollsBackRequestJobAndLeaseRelease()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("rollback");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await ExecuteAsync(
            fixture.ConnectionString,
            """
            CREATE TRIGGER agent.TR_AgentJobEvents_RejectCommandApprovalTest
            ON agent.AgentJobEvents
            AFTER INSERT
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS
                (
                    SELECT 1
                    FROM inserted
                    WHERE JSON_VALUE(Payload, N'$.progress.eventType') = N'job.command-approval-requested'
                )
                    THROW 51990, 'Injected command approval job-event failure.', 1;
            END;
            """);

        try
        {
            var exception = await Assert.ThrowsAsync<SqlException>(() =>
                fixture.JobStore.SuspendForCommandApprovalAsync(
                    wait,
                    fixture.JournalLease,
                    request,
                    CancellationToken.None));
            Assert.Equal(51990, exception.Number);
        }
        finally
        {
            await ExecuteAsync(
                fixture.ConnectionString,
                "DROP TRIGGER IF EXISTS agent.TR_AgentJobEvents_RejectCommandApprovalTest;");
        }

        Assert.Equal(0, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal((byte)AgentJobStatus.Running, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal(fixture.JobLease.LeaseOwner, await ScalarAsync<string>(
            fixture.ConnectionString,
            "SELECT LeaseOwner FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task SuspensionProcedure_RuntimeCanUseOwnershipChainWhileDirectApprovalAccessStaysDenied()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("runtime-role");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        const string runtimeUser = "command_approval_suspend_runtime_test";
        const string operatorUser = "command_approval_suspend_operator_test";

        await ExecuteAsync(
            fixture.ConnectionString,
            $"""
            CREATE USER [{runtimeUser}] WITHOUT LOGIN;
            ALTER ROLE coding_agent_runtime ADD MEMBER [{runtimeUser}];
            CREATE USER [{operatorUser}] WITHOUT LOGIN;
            ALTER ROLE coding_agent_command_approval_operator ADD MEMBER [{operatorUser}];
            """);

        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "EXEC agent.CreateAgentCommandApprovalRequest;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "SELECT COUNT_BIG(*) FROM agent.AgentCommandApprovalRequests;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "UPDATE agent.AgentCommandApprovalRequests SET UpdatedAt = UpdatedAt WHERE ApprovalId = NEWID();"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            operatorUser,
            "EXEC agent.SuspendAgentJobForCommandApproval;"));

        var result = await SuspendAsUserAsync(fixture, wait, request, runtimeUser);

        Assert.False(result.IdempotentReplay);
        Assert.Equal(request.ApprovalId, result.ApprovalId);
        Assert.Equal(request.OperationId, result.OperationId);
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal((byte)AgentJobStatus.AwaitingApproval, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task OperatorStore_ListPendingAsync_PageSizeOneUsesStableCursorWithoutDuplicatesOrOmissions()
    {
        database.RequireAvailable();
        var firstFixture = await CreateFixtureAsync("operator-list-1");
        var requests = new List<AgentCommandApprovalSuspension>();

        for (var index = 0; index < 3; index++)
        {
            var fixture = index == 0
                ? firstFixture
                : await CreateFixtureInDatabaseAsync(
                    firstFixture.ConnectionString,
                    $"operator-list-{index + 1}");
            var request = CreateSuspension(fixture.Definition, fixture.Binding);
            await fixture.JobStore.SuspendForCommandApprovalAsync(
                CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。"),
                fixture.JournalLease,
                request,
                CancellationToken.None);
            requests.Add(request);
        }

        var expectedApprovalIds = await LoadOrderedPendingApprovalIdsAsync(firstFixture.ConnectionString);
        Assert.Equal(3, expectedApprovalIds.Count);
        Assert.Equal(
            requests.Select(request => request.ApprovalId).OrderBy(value => value).ToArray(),
            expectedApprovalIds.OrderBy(value => value).ToArray());

        var store = CreateOperatorStore(firstFixture.ConnectionString);
        var observedApprovalIds = new List<Guid>();
        var observedCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;

        do
        {
            var page = await store.ListPendingAsync(TestProjectScopeSha256, cursor, 1, CancellationToken.None);
            var item = Assert.Single(page.Items);
            Assert.Equal(DurableCommandApprovalStatus.Pending, item.Status);
            Assert.Equal(AgentJobStatus.AwaitingApproval, item.JobStatus);
            observedApprovalIds.Add(item.ApprovalId);

            cursor = page.NextCursor;
            if (cursor is not null)
                Assert.True(observedCursors.Add(cursor), "Operator cursor must advance monotonically.");
        }
        while (cursor is not null);

        Assert.Equal(expectedApprovalIds, observedApprovalIds);
        Assert.Equal(3, observedApprovalIds.Distinct().Count());
    }

    [SqlServerConfiguredFact]
    public async Task OperatorStore_GetAsync_ReturnsExactScopeDigestsAndStatusAndMissingIsNull()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("operator-get");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        var suspension = await fixture.JobStore.SuspendForCommandApprovalAsync(
            CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。"),
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var expectedUpdatedAt = await LoadApprovalUpdatedAtAsync(
            fixture.ConnectionString,
            request.ApprovalId);
        var store = CreateOperatorStore(fixture.ConnectionString);

        var detail = Assert.IsType<CommandApprovalOperatorDetail>(
            await store.GetAsync(request.ApprovalId, request.ProjectScopeSha256, CancellationToken.None));

        Assert.Equal(request.ApprovalId, detail.ApprovalId);
        Assert.Equal(fixture.JournalLease.JobId, detail.JobId);
        Assert.Equal(fixture.JournalLease.RunId, detail.RunId);
        Assert.Equal(fixture.JournalLease.RunAttemptId, detail.RunAttemptId);
        Assert.Equal(fixture.Definition.NodeExecutionId, detail.NodeExecutionId);
        Assert.Equal(request.OperationId, detail.OperationId);
        Assert.Equal(DurableCommandApprovalStatus.Pending, detail.Status);
        Assert.Equal(fixture.Binding.RequestSchemaVersion, detail.RequestSchemaVersion);
        Assert.Equal(
            fixture.Binding.CommandFingerprintSchemaVersion,
            detail.CommandFingerprintSchemaVersion);
        Assert.Equal(fixture.Binding.CommandFingerprintSha256, detail.CommandFingerprintSha256);
        Assert.Equal(
            fixture.Binding.WorkspaceFingerprintSchemaVersion,
            detail.WorkspaceFingerprintSchemaVersion);
        Assert.Equal(fixture.Binding.WorkspaceFingerprintSha256, detail.WorkspaceFingerprintSha256);
        Assert.Equal(fixture.Binding.HardPolicySchemaVersion, detail.HardPolicySchemaVersion);
        Assert.Equal(fixture.Binding.HardPolicySha256, detail.HardPolicySha256);
        Assert.Equal(
            fixture.Binding.AuthorizationPolicySchemaVersion,
            detail.AuthorizationPolicySchemaVersion);
        Assert.Equal(fixture.Binding.AuthorizationPolicySha256, detail.AuthorizationPolicySha256);
        Assert.Equal(
            fixture.Binding.ExecutionEnvironmentSchemaVersion,
            detail.ExecutionEnvironmentSchemaVersion);
        Assert.Equal(fixture.Binding.ExecutionEnvironmentSha256, detail.ExecutionEnvironmentSha256);
        Assert.Equal(
            fixture.Binding.TargetEnvironmentSchemaVersion,
            detail.TargetEnvironmentSchemaVersion);
        Assert.Equal(fixture.Binding.TargetEnvironmentSha256, detail.TargetEnvironmentSha256);
        Assert.Equal(fixture.Binding.ToolArtifactSchemaVersion, detail.ToolArtifactSchemaVersion);
        Assert.Equal(fixture.Binding.ToolArtifactSha256, detail.ToolArtifactSha256);
        Assert.Equal(fixture.Binding.OperationInputHash, detail.OperationInputHash);
        Assert.Equal(request.RequestReasonCode, detail.RequestReasonCode);
        Assert.Equal(suspension.RequestedAt, detail.RequestedAt);
        Assert.Equal(suspension.ExpiresAt, detail.ExpiresAt);
        Assert.Equal(expectedUpdatedAt, detail.UpdatedAt);
        Assert.False(detail.IsExpired);
        Assert.Equal(AgentJobStatus.AwaitingApproval, detail.JobStatus);
        Assert.Null(detail.DecisionAt);
        Assert.Null(detail.DecisionActorSha256);
        Assert.Null(detail.DecisionReasonCode);
        Assert.Null(detail.ConsumedAt);

        Assert.Null(await store.GetAsync(Guid.NewGuid(), request.ProjectScopeSha256, CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_GrantRequeuesClaimableJobAndResolverSeesExactGrant()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-grant");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);

        var decision = await DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted);

        Assert.Equal(request.ApprovalId, decision.ApprovalId);
        Assert.Equal(request.OperationId, decision.OperationId);
        Assert.Equal(DurableCommandApprovalStatus.Granted, decision.Status);
        Assert.False(decision.IdempotentReplay);
        Assert.Equal(AgentJobStatus.Queued, decision.JobStatus);
        Assert.True(decision.Requeued);
        Assert.True(decision.DecisionAt <= decision.JobUpdatedAt);

        var queued = Assert.IsType<AgentJobSnapshot>(
            await fixture.JobStore.LoadJobAsync(wait.Job.JobId, CancellationToken.None));
        Assert.Equal(AgentJobStatus.Queued, queued.Job.Status);
        Assert.Equal(AgentRunStatus.Pending, queued.Job.RunStatus);
        Assert.Null(queued.Job.WaitState);
        Assert.Null(queued.Job.Result);
        Assert.Null(queued.Job.FailureReason);
        Assert.Null(queued.Job.CompletedAt);
        Assert.False(queued.Job.CancellationRequested);
        Assert.Equal(3, queued.Job.LastEventSequence);
        Assert.Equal(3, queued.Events.Count);
        Assert.Equal("job.command-approval-granted", queued.Events[^1].Progress.EventType);
        Assert.Equal(AgentRunStatus.Pending, queued.Events[^1].Progress.Status);
        Assert.Equal(request.ApprovalId, Guid.Parse(queued.Events[^1].Progress.WorkItemId!));
        Assert.True(queued.Events[^1].Progress.Approved);

        var claimed = Assert.IsType<AgentJobLease>(await fixture.JobStore.TryClaimNextAsync(
            "approval-worker-2",
            TimeSpan.FromMinutes(5),
            CancellationToken.None));
        Assert.Equal(wait.Job.JobId, claimed.Snapshot.Job.JobId);
        Assert.Equal(AgentJobStatus.Running, claimed.Snapshot.Job.Status);
        Assert.True(claimed.FencingToken > fixture.JobLease.FencingToken);

        var takeoverLease = fixture.JournalLease with
        {
            LeaseOwner = claimed.LeaseOwner,
            FencingToken = claimed.FencingToken
        };
        var resolution = await new SqlServerDurableCommandApprovalResolver(fixture.ConnectionString)
            .ResolveAsync(takeoverLease, request.OperationId, fixture.Binding);
        Assert.Equal(DurableCommandApprovalResolutionStatus.Granted, resolution.Status);
        Assert.Equal(request.ApprovalId, Assert.IsType<DurableCommandApprovalProof>(resolution.Proof).ApprovalId);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_DenyRequeuesClaimableJobAndResolverReturnsDenied()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-deny");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);

        var decision = await DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Denied);

        Assert.Equal(DurableCommandApprovalStatus.Denied, decision.Status);
        Assert.False(decision.IdempotentReplay);
        Assert.Equal(AgentJobStatus.Queued, decision.JobStatus);
        Assert.True(decision.Requeued);
        var queued = Assert.IsType<AgentJobSnapshot>(
            await fixture.JobStore.LoadJobAsync(wait.Job.JobId, CancellationToken.None));
        Assert.Equal(AgentJobStatus.Queued, queued.Job.Status);
        Assert.Equal("job.command-approval-denied", queued.Events[^1].Progress.EventType);
        Assert.False(queued.Events[^1].Progress.Approved);

        var claimed = Assert.IsType<AgentJobLease>(await fixture.JobStore.TryClaimNextAsync(
            "approval-denial-worker-2",
            TimeSpan.FromMinutes(5),
            CancellationToken.None));
        var takeoverLease = fixture.JournalLease with
        {
            LeaseOwner = claimed.LeaseOwner,
            FencingToken = claimed.FencingToken
        };
        var resolution = await new SqlServerDurableCommandApprovalResolver(fixture.ConnectionString)
            .ResolveAsync(takeoverLease, request.OperationId, fixture.Binding);
        Assert.Equal(DurableCommandApprovalResolutionStatus.Denied, resolution.Status);
        Assert.Null(resolution.Proof);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_IdempotentReplayAfterClaimDoesNotDuplicateReceipts()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-replay-after-claim");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        var first = await DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted);
        var claimed = Assert.IsType<AgentJobLease>(await fixture.JobStore.TryClaimNextAsync(
            "approval-replay-worker-2",
            TimeSpan.FromMinutes(5),
            CancellationToken.None));

        var replay = await DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted);

        Assert.True(replay.IdempotentReplay);
        Assert.False(replay.Requeued);
        Assert.Equal(DurableCommandApprovalStatus.Granted, replay.Status);
        Assert.Equal(AgentJobStatus.Running, replay.JobStatus);
        Assert.Equal(first.DecisionAt, replay.DecisionAt);
        Assert.Equal(first.UpdatedAt, replay.UpdatedAt);
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(3, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal(claimed.LeaseOwner, await ScalarAsync<string>(
            fixture.ConnectionString,
            "SELECT LeaseOwner FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_GrantedConsumedReplayStillValidatesOriginalResumeReceipt()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-consumed-replay");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        var first = await DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted);
        var claimed = Assert.IsType<AgentJobLease>(await fixture.JobStore.TryClaimNextAsync(
            "approval-consume-worker-2",
            TimeSpan.FromMinutes(5),
            CancellationToken.None));
        var takeoverLease = fixture.JournalLease with
        {
            LeaseOwner = claimed.LeaseOwner,
            FencingToken = claimed.FencingToken
        };
        var resolver = new SqlServerDurableCommandApprovalResolver(fixture.ConnectionString);
        var granted = await resolver.ResolveAsync(takeoverLease, request.OperationId, fixture.Binding);
        var proof = Assert.IsType<DurableCommandApprovalProof>(granted.Proof);
        var operationStore = new SqlServerDurableOperationStore(
            fixture.ConnectionString,
            TestWriterArtifactIdentity.Identity);
        var authorization = await operationStore.AuthorizeDispatchAsync(
            takeoverLease,
            request.OperationId,
            "process:approval-consumed-replay",
            approvalRequirement: DurableCommandApprovalRequirement.Required(proof));
        Assert.True(authorization.DispatchGranted);

        var replay = await DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted);

        Assert.True(replay.IdempotentReplay);
        Assert.False(replay.Requeued);
        Assert.Equal(DurableCommandApprovalStatus.Consumed, replay.Status);
        Assert.Equal(AgentJobStatus.Running, replay.JobStatus);
        Assert.Equal(first.DecisionAt, replay.DecisionAt);
        Assert.Equal(3, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(3, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_StaleUpdatedAtRollsBackDecisionAndLeavesJobSuspended()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-stale");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);

        var exception = await Assert.ThrowsAsync<SqlException>(() => DecideAsync(
            fixture,
            request,
            pendingUpdatedAt.AddTicks(-1),
            DurableCommandApprovalStatus.Granted));

        Assert.Equal(51213, exception.Number);
        await AssertPendingAndSuspendedAsync(fixture, request, wait.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_WrongExecutionScopeRollsBackDecisionAndLeavesJobSuspended()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-wrong-scope");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);

        var exception = await Assert.ThrowsAsync<SqlException>(() => DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted,
            nodeExecutionId: Guid.NewGuid()));

        Assert.Equal(51211, exception.Number);
        await AssertPendingAndSuspendedAsync(fixture, request, wait.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_JobPayloadSequenceDriftRollsBackApprovalDecision()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-payload-drift");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        await ExecuteAsync(
            fixture.ConnectionString,
            $"UPDATE agent.AgentJobs SET Payload = JSON_MODIFY(Payload, N'$.lastEventSequence', 999) WHERE JobId = '{wait.Job.JobId}';");

        var exception = await Assert.ThrowsAsync<SqlException>(() => DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted));

        Assert.Equal(51216, exception.Number);
        Assert.Equal((byte)DurableCommandApprovalStatus.Pending, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal((byte)AgentJobStatus.AwaitingApproval, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_JobEventFailureRollsBackApprovalDecisionAndRequeue()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-event-rollback");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        await ExecuteAsync(
            fixture.ConnectionString,
            """
            CREATE TRIGGER agent.TR_AgentJobEvents_RejectCommandApprovalResumeTest
            ON agent.AgentJobEvents
            AFTER INSERT
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS
                (
                    SELECT 1
                    FROM inserted
                    WHERE JSON_VALUE(Payload, N'$.progress.eventType') IN
                        (N'job.command-approval-granted', N'job.command-approval-denied')
                )
                    THROW 51991, 'Injected command approval resume-event failure.', 1;
            END;
            """);

        try
        {
            var exception = await Assert.ThrowsAsync<SqlException>(() => DecideAsync(
                fixture,
                request,
                pendingUpdatedAt,
                DurableCommandApprovalStatus.Granted));
            Assert.Equal(51991, exception.Number);
        }
        finally
        {
            await ExecuteAsync(
                fixture.ConnectionString,
                "DROP TRIGGER IF EXISTS agent.TR_AgentJobEvents_RejectCommandApprovalResumeTest;");
        }

        await AssertPendingAndSuspendedAsync(fixture, request, wait.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task OperatorQueriesAndDecisionWrapper_UseOwnershipChainWhileRuntimeAndDirectAccessStayDenied()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-role");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        const string runtimeUser = "command_approval_decide_runtime_test";
        const string operatorUser = "command_approval_decide_operator_test";
        await ExecuteAsync(
            fixture.ConnectionString,
            $"""
            CREATE USER [{runtimeUser}] WITHOUT LOGIN;
            ALTER ROLE coding_agent_runtime ADD MEMBER [{runtimeUser}];
            CREATE USER [{operatorUser}] WITHOUT LOGIN;
            ALTER ROLE coding_agent_command_approval_operator ADD MEMBER [{operatorUser}];
            """);

        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            $"EXEC agent.ListPendingAgentCommandApprovalsForOperator @ProjectScopeSha256 = '{request.ProjectScopeSha256}', @PageSize = 1;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            $"EXEC agent.GetAgentCommandApprovalForOperator @ApprovalId = '{request.ApprovalId}', @ProjectScopeSha256 = '{request.ProjectScopeSha256}';"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "EXEC agent.DecideAgentCommandApprovalAndRequeueJob;"));

        Assert.Equal(-1, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            operatorUser,
            $"EXEC agent.ListPendingAgentCommandApprovalsForOperator @ProjectScopeSha256 = '{request.ProjectScopeSha256}', @PageSize = 1;"));
        Assert.Equal(-1, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            operatorUser,
            $"EXEC agent.GetAgentCommandApprovalForOperator @ApprovalId = '{request.ApprovalId}', @ProjectScopeSha256 = '{request.ProjectScopeSha256}';"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            operatorUser,
            "EXEC agent.DecideAgentCommandApprovalRequest;"));

        await AssertOperatorProtectedTablePermissionsAsync(fixture.ConnectionString, operatorUser);

        var listColumns = await LoadProcedureColumnNamesAsUserAsync(
            fixture.ConnectionString,
            operatorUser,
            "agent.ListPendingAgentCommandApprovalsForOperator",
            command =>
            {
                command.Parameters.Add(new SqlParameter("@ProjectScopeSha256", SqlDbType.VarChar, 128)
                {
                    Value = request.ProjectScopeSha256
                });
                command.Parameters.Add(new SqlParameter("@PageSize", SqlDbType.Int) { Value = 1 });
            });
        Assert.Equal(OperatorListColumns, listColumns);
        AssertNoSensitiveOperatorColumns(listColumns);

        var detailColumns = await LoadProcedureColumnNamesAsUserAsync(
            fixture.ConnectionString,
            operatorUser,
            "agent.GetAgentCommandApprovalForOperator",
            command =>
            {
                command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
                {
                    Value = request.ApprovalId
                });
                command.Parameters.Add(new SqlParameter("@ProjectScopeSha256", SqlDbType.VarChar, 128)
                {
                    Value = request.ProjectScopeSha256
                });
            });
        Assert.Equal(OperatorDetailColumns, detailColumns);
        AssertNoSensitiveOperatorColumns(detailColumns);

        var decision = await DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted,
            userName: operatorUser);

        Assert.Equal(DurableCommandApprovalStatus.Granted, decision.Status);
        Assert.True(decision.Requeued);
        Assert.Equal(AgentJobStatus.Queued, decision.JobStatus);
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_ConcurrentGrantAndDenyCommitExactlyOneTerminalDecision()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-concurrent");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var grantTask = Task.Run(async () =>
        {
            await start.Task;
            return await TryDecideAsync(
                fixture,
                request,
                pendingUpdatedAt,
                DurableCommandApprovalStatus.Granted,
                new string('f', 64));
        });
        var denyTask = Task.Run(async () =>
        {
            await start.Task;
            return await TryDecideAsync(
                fixture,
                request,
                pendingUpdatedAt,
                DurableCommandApprovalStatus.Denied,
                new string('d', 64));
        });
        start.SetResult();

        var attempts = await Task.WhenAll(grantTask, denyTask);
        var committed = Assert.Single(attempts, item => item.Result is not null);
        var rejected = Assert.Single(attempts, item => item.Error is not null);
        Assert.Equal(51212, rejected.Error!.Number);
        Assert.False(committed.Result!.IdempotentReplay);
        Assert.True(committed.Result.Requeued);
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(3, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal((byte)committed.Result.Status, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_MissingResumeReceiptMakesReplayFailClosed()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-missing-receipt");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        await DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted);
        await ExecuteAsync(
            fixture.ConnectionString,
            $"DELETE FROM agent.AgentJobEvents WHERE JobId = '{wait.Job.JobId}' AND Sequence = 3;");

        var exception = await Assert.ThrowsAsync<SqlException>(() => DecideAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted));

        Assert.Equal(51218, exception.Number);
        Assert.Equal((byte)DurableCommandApprovalStatus.Granted, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal((byte)AgentJobStatus.Queued, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task DecisionProcedure_JobUpdateFailureRollsBackDecisionAndInsertedResumeReceipt()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("decision-job-update-rollback");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        await ExecuteAsync(
            fixture.ConnectionString,
            """
            CREATE TRIGGER agent.TR_AgentJobs_RejectCommandApprovalRequeueTest
            ON agent.AgentJobs
            AFTER UPDATE
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS
                (
                    SELECT 1
                    FROM inserted AS currentRow
                    INNER JOIN deleted AS previousRow ON previousRow.JobId = currentRow.JobId
                    WHERE previousRow.Status = 2 AND currentRow.Status = 0
                )
                    THROW 51992, 'Injected command approval requeue failure.', 1;
            END;
            """);

        try
        {
            var exception = await Assert.ThrowsAsync<SqlException>(() => DecideAsync(
                fixture,
                request,
                pendingUpdatedAt,
                DurableCommandApprovalStatus.Granted));
            Assert.Equal(51992, exception.Number);
        }
        finally
        {
            await ExecuteAsync(
                fixture.ConnectionString,
                "DROP TRIGGER IF EXISTS agent.TR_AgentJobs_RejectCommandApprovalRequeueTest;");
        }

        await AssertPendingAndSuspendedAsync(fixture, request, wait.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task ExpiryReaperStore_FreshTransitionPersistsExactReceiptsAndReplayIsIdempotent()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("expiry-fresh-replay");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding, TimeSpan.FromSeconds(1));
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var store = CreateExpiryStore(fixture.ConnectionString);
        var candidate = await WaitForExpiredCandidateAsync(store, request.ApprovalId);

        var fresh = await store.ExpireAndRequeueAsync(candidate, CancellationToken.None);

        Assert.Equal(DurableCommandApprovalStatus.Expired, fresh.Status);
        Assert.False(fresh.IdempotentReplay);
        Assert.True(fresh.Requeued);
        Assert.Equal(AgentJobStatus.Queued, fresh.JobStatus);
        Assert.True(fresh.DecisionAt <= fresh.UpdatedAt);
        Assert.True(fresh.UpdatedAt <= fresh.JobUpdatedAt);

        var replay = await store.ExpireAndRequeueAsync(candidate, CancellationToken.None);

        Assert.Equal(DurableCommandApprovalStatus.Expired, replay.Status);
        Assert.True(replay.IdempotentReplay);
        Assert.False(replay.Requeued);
        Assert.Equal(AgentJobStatus.Queued, replay.JobStatus);
        Assert.Equal(fresh.DecisionAt, replay.DecisionAt);
        Assert.Equal(fresh.UpdatedAt, replay.UpdatedAt);
        Assert.Equal(fresh.JobUpdatedAt, replay.JobUpdatedAt);
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentCommandApprovalEvents
            WHERE ApprovalId = @ApprovalId
              AND ApprovalSequence = 2
              AND EventType = N'Expired'
              AND FromStatus = 0
              AND ToStatus = 3
              AND ReasonCode = N'approval.expired'
              AND Actor = N'system';
            """,
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(3, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentJobEvents
            WHERE JobId = @JobId
              AND JSON_VALUE(Payload, N'$.progress.eventType') = N'job.command-approval-expired'
              AND LOWER(JSON_VALUE(Payload, N'$.progress.approved')) = N'false';
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task ExpiryReaperStore_RepairsSplitStateWithoutDuplicatingApprovalReceipt()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("expiry-split-repair");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding, TimeSpan.FromSeconds(1));
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var store = CreateExpiryStore(fixture.ConnectionString);
        var candidate = await WaitForExpiredCandidateAsync(store, request.ApprovalId);
        await ExecuteExpiryProcedureAsync(
            fixture.ConnectionString,
            "agent.ExpireAgentCommandApprovalRequest",
            candidate);

        Assert.Equal((byte)DurableCommandApprovalStatus.Expired, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal((byte)AgentJobStatus.AwaitingApproval, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));

        var repaired = await store.ExpireAndRequeueAsync(candidate, CancellationToken.None);

        Assert.True(repaired.IdempotentReplay);
        Assert.True(repaired.Requeued);
        Assert.Equal(AgentJobStatus.Queued, repaired.JobStatus);
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            """
            SELECT COUNT(*) FROM agent.AgentJobEvents
            WHERE JobId = @JobId
              AND JSON_VALUE(Payload, N'$.progress.eventType') = N'job.command-approval-expired';
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task ExpiryReaperStore_StaleUpdatedAtFailsClosedAndLeavesApprovalSuspended()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("expiry-stale-token");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding, TimeSpan.FromSeconds(1));
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var store = CreateExpiryStore(fixture.ConnectionString);
        var candidate = await WaitForExpiredCandidateAsync(store, request.ApprovalId);

        var exception = await Assert.ThrowsAsync<CommandApprovalExpiryConflictException>(() =>
            store.ExpireAndRequeueAsync(
                candidate with { UpdatedAt = candidate.UpdatedAt.AddTicks(-1) },
                CancellationToken.None));

        Assert.Equal(51222, exception.SqlErrorNumber);
        await AssertPendingAndSuspendedAsync(fixture, request, wait.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task ExpiryReaperStore_CorruptApprovalCreationReceiptRollsBackWithoutPartialExpiry()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("expiry-corrupt-approval-receipt");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding, TimeSpan.FromSeconds(1));
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var store = CreateExpiryStore(fixture.ConnectionString);
        var candidate = await WaitForExpiredCandidateAsync(store, request.ApprovalId);
        await ExecuteAsync(
            fixture.ConnectionString,
            "DELETE FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = '" + request.ApprovalId + "';");

        var exception = await Assert.ThrowsAsync<CommandApprovalExpiryIntegrityException>(() =>
            store.ExpireAndRequeueAsync(candidate, CancellationToken.None));

        Assert.Equal(51224, exception.SqlErrorNumber);
        Assert.Equal((byte)DurableCommandApprovalStatus.Pending, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(0, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal((byte)AgentJobStatus.AwaitingApproval, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task ExpiryReaperStore_CorruptJobPayloadRollsBackApprovalExpiry()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("expiry-corrupt-job-payload");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding, TimeSpan.FromSeconds(1));
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var store = CreateExpiryStore(fixture.ConnectionString);
        var candidate = await WaitForExpiredCandidateAsync(store, request.ApprovalId);
        await ExecuteAsync(
            fixture.ConnectionString,
            "UPDATE agent.AgentJobs SET Payload = JSON_MODIFY(Payload, N'$.lastEventSequence', 999) WHERE JobId = '" +
            wait.Job.JobId + "';");

        var exception = await Assert.ThrowsAsync<CommandApprovalExpiryIntegrityException>(() =>
            store.ExpireAndRequeueAsync(candidate, CancellationToken.None));

        Assert.Equal(51225, exception.SqlErrorNumber);
        await AssertPendingAndSuspendedAsync(fixture, request, wait.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task ExpiryReaperStore_ConcurrentTransitionsCommitOneFreshAndOneExactReplay()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("expiry-concurrent");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding, TimeSpan.FromSeconds(1));
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var store = CreateExpiryStore(fixture.ConnectionString);
        var candidate = await WaitForExpiredCandidateAsync(store, request.ApprovalId);

        var results = await Task.WhenAll(
            store.ExpireAndRequeueAsync(candidate, CancellationToken.None),
            store.ExpireAndRequeueAsync(candidate, CancellationToken.None));

        var fresh = Assert.Single(results, result => !result.IdempotentReplay && result.Requeued);
        var replay = Assert.Single(results, result => result.IdempotentReplay && !result.Requeued);
        Assert.Equal(fresh.DecisionAt, replay.DecisionAt);
        Assert.Equal(fresh.UpdatedAt, replay.UpdatedAt);
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            """
            SELECT COUNT(*) FROM agent.AgentJobEvents
            WHERE JobId = @JobId
              AND JSON_VALUE(Payload, N'$.progress.eventType') = N'job.command-approval-expired';
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task ExpiryReaperProcedures_EnforceRuntimeOperatorPermissionsAndReturnSafeListShape()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("expiry-permissions");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding, TimeSpan.FromSeconds(1));
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var store = CreateExpiryStore(fixture.ConnectionString);
        var candidate = await WaitForExpiredCandidateAsync(store, request.ApprovalId);
        const string runtimeUser = "command_approval_expiry_runtime_test";
        const string operatorUser = "command_approval_expiry_operator_test";
        await ExecuteAsync(
            fixture.ConnectionString,
            "CREATE USER [" + runtimeUser + "] WITHOUT LOGIN;\n" +
            "ALTER ROLE coding_agent_runtime ADD MEMBER [" + runtimeUser + "];\n" +
            "CREATE USER [" + operatorUser + "] WITHOUT LOGIN;\n" +
            "ALTER ROLE coding_agent_command_approval_operator ADD MEMBER [" + operatorUser + "];\n");

        Assert.Equal(-1, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "EXEC agent.ListExpiredAgentCommandApprovalsForReaper @PageSize = 1;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "EXEC agent.ExpireAgentCommandApprovalRequest;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            operatorUser,
            "EXEC agent.ListExpiredAgentCommandApprovalsForReaper @PageSize = 1;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            operatorUser,
            "EXEC agent.ExpireAgentCommandApprovalAndRequeueJob;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            operatorUser,
            "EXEC agent.ExpireAgentCommandApprovalRequest;"));

        var columns = await LoadProcedureColumnNamesAsUserAsync(
            fixture.ConnectionString,
            runtimeUser,
            "agent.ListExpiredAgentCommandApprovalsForReaper",
            command => command.Parameters.Add(new SqlParameter("@PageSize", SqlDbType.Int) { Value = 1 }));
        Assert.Equal(ExpiryReaperListColumns, columns);
        Assert.DoesNotContain(columns, column =>
            column.Contains("Payload", StringComparison.OrdinalIgnoreCase) ||
            column.Contains("Command", StringComparison.OrdinalIgnoreCase) ||
            column.Contains("Path", StringComparison.OrdinalIgnoreCase) ||
            column.Contains("Environment", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(-1, await ExecuteExpiryAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "agent.ExpireAgentCommandApprovalAndRequeueJob",
            candidate));
        Assert.Equal((byte)AgentJobStatus.Queued, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task ExpiryReaperStore_PageSizeOneUsesSqlGuidCursorWithoutDuplicatesOrOmissions()
    {
        database.RequireAvailable();
        var firstFixture = await CreateFixtureAsync("expiry-page-1");
        var firstWait = CreateWaitSnapshot(firstFixture.JobLease.Snapshot, "等待命令执行审批。");
        var firstRequest = CreateSuspension(firstFixture.Definition, firstFixture.Binding);
        await firstFixture.JobStore.SuspendForCommandApprovalAsync(
            firstWait,
            firstFixture.JournalLease,
            firstRequest,
            CancellationToken.None);
        var secondFixture = await CreateFixtureInDatabaseAsync(firstFixture.ConnectionString, "expiry-page-2");
        var secondWait = CreateWaitSnapshot(secondFixture.JobLease.Snapshot, "等待命令执行审批。");
        var secondRequest = CreateSuspension(secondFixture.Definition, secondFixture.Binding);
        await secondFixture.JobStore.SuspendForCommandApprovalAsync(
            secondWait,
            secondFixture.JournalLease,
            secondRequest,
            CancellationToken.None);
        await ExecuteAsync(
            firstFixture.ConnectionString,
            """
            DECLARE @ExpiresAt datetimeoffset(7) =
                DATEADD(millisecond, 1, (SELECT MAX(RequestedAt) FROM agent.AgentCommandApprovalRequests));
            UPDATE agent.AgentCommandApprovalRequests SET ExpiresAt = @ExpiresAt;
            """);
        var store = CreateExpiryStore(firstFixture.ConnectionString);
        var candidates = await WaitForExpiredCandidatesAsync(store, 2);
        var expected = candidates
            .OrderBy(candidate => candidate.Cursor, Comparer<CommandApprovalExpiryCursor>.Create(
                SqlServerCommandApprovalExpiryStore.CompareCursors))
            .Select(candidate => candidate.ApprovalId)
            .ToArray();

        var firstPage = await store.ListExpiredAsync(null, 1, CancellationToken.None);
        var secondPage = await store.ListExpiredAsync(firstPage[0].Cursor, 1, CancellationToken.None);
        var thirdPage = await store.ListExpiredAsync(secondPage[0].Cursor, 1, CancellationToken.None);

        Assert.Equal(expected, new[] { firstPage[0].ApprovalId, secondPage[0].ApprovalId });
        Assert.Empty(thirdPage);
        Assert.NotEqual(firstPage[0].ApprovalId, secondPage[0].ApprovalId);
        Assert.Equal(firstPage[0].ExpiresAt, secondPage[0].ExpiresAt);
    }

    private static SqlServerCommandApprovalExpiryStore CreateExpiryStore(string connectionString) =>
        new(
            connectionString,
            new AgentCommandApprovalExpiryOptions
            {
                Enabled = true,
                BatchSize = 100,
                QueryPageSize = 50,
                PollIntervalSeconds = 5,
                CommandTimeoutSeconds = 30
            });

    private static async Task<CommandApprovalExpiryCandidate> WaitForExpiredCandidateAsync(
        SqlServerCommandApprovalExpiryStore store,
        Guid approvalId)
    {
        var candidates = await WaitForExpiredCandidatesAsync(
            store,
            1,
            items => items.Any(item => item.ApprovalId == approvalId));
        return Assert.Single(candidates, item => item.ApprovalId == approvalId);
    }

    private static Task<IReadOnlyList<CommandApprovalExpiryCandidate>> WaitForExpiredCandidatesAsync(
        SqlServerCommandApprovalExpiryStore store,
        int minimumCount) =>
        WaitForExpiredCandidatesAsync(store, minimumCount, items => items.Count >= minimumCount);

    private static async Task<IReadOnlyList<CommandApprovalExpiryCandidate>> WaitForExpiredCandidatesAsync(
        SqlServerCommandApprovalExpiryStore store,
        int minimumCount,
        Func<IReadOnlyList<CommandApprovalExpiryCandidate>, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        IReadOnlyList<CommandApprovalExpiryCandidate> candidates = [];
        while (DateTimeOffset.UtcNow < deadline)
        {
            candidates = await store.ListExpiredAsync(
                null,
                AgentCommandApprovalExpiryOptions.SqlMaximumPageSize,
                CancellationToken.None);
            if (candidates.Count >= minimumCount && predicate(candidates))
                return candidates;
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        throw new TimeoutException(
            $"Timed out waiting for at least {minimumCount} expired command approvals; observed {candidates.Count}.");
    }

    private static async Task ExecuteExpiryProcedureAsync(
        string connectionString,
        string procedureName,
        CommandApprovalExpiryCandidate candidate)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = procedureName;
        command.CommandTimeout = 30;
        AddExpiryParameters(command, candidate);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ExecuteExpiryAsUserErrorNumberAsync(
        string connectionString,
        string userName,
        string procedureName,
        CommandApprovalExpiryCandidate candidate)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var executeAs = connection.CreateCommand())
        {
            executeAs.CommandText =
                "EXECUTE AS USER = N'" + userName.Replace("'", "''", StringComparison.Ordinal) + "';";
            await executeAs.ExecuteNonQueryAsync();
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = procedureName;
            command.CommandTimeout = 30;
            AddExpiryParameters(command, candidate);
            try
            {
                await command.ExecuteNonQueryAsync();
                return -1;
            }
            catch (SqlException exception)
            {
                return exception.Number;
            }
        }
        finally
        {
            await using var revert = connection.CreateCommand();
            revert.CommandText = "REVERT;";
            await revert.ExecuteNonQueryAsync();
        }
    }

    private static void AddExpiryParameters(
        SqlCommand command,
        CommandApprovalExpiryCandidate candidate)
    {
        command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
        {
            Value = candidate.ApprovalId
        });
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
        {
            Value = candidate.JobId
        });
        command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier)
        {
            Value = candidate.RunId
        });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = candidate.RunAttemptId
        });
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier)
        {
            Value = candidate.NodeExecutionId
        });
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = candidate.OperationId
        });
        command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt)
        {
            Value = (byte)candidate.Status
        });
        command.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
        {
            Value = candidate.UpdatedAt
        });
    }

    private async Task<Fixture> CreateFixtureAsync(string identity)
    {
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await ExecuteAsync(
            connectionString,
            """
            EXEC agent.SetAgentSubmissionAdmissionMode
                @ExpectedVersion = 1,
                @NewMode = 0,
                @ChangeTicketSha256 = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',
                @ActorSha256 = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
            """);
        return await CreateFixtureInDatabaseAsync(connectionString, identity);
    }

    private static async Task<Fixture> CreateFixtureInDatabaseAsync(
        string connectionString,
        string identity)
    {
        var store = CreateStore(connectionString);
        await store.InitializeAsync(CancellationToken.None);

        var jobId = Guid.NewGuid();
        var job = new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Queued,
            RunStatus = AgentRunStatus.Pending,
            CurrentMessage = "任务已进入队列。",
            LastEventSequence = 1
        };
        var created = new AgentJobSnapshot(job,
        [
            new AgentJobEvent
            {
                JobId = jobId,
                Sequence = 1,
                Progress = new AgentRunProgress
                {
                    Status = AgentRunStatus.Pending,
                    EventType = "job.queued",
                    Message = job.CurrentMessage
                }
            }
        ]);
        Assert.True(await store.TryCreateAsync(created, 10, CancellationToken.None));
        var jobLease = Assert.IsType<AgentJobLease>(await store.TryClaimNextAsync(
            "approval-worker-1",
            TimeSpan.FromMinutes(5),
            CancellationToken.None));

        var runId = Guid.NewGuid();
        var runAttemptId = OperationIdentity.CreateRunAttemptId(jobId, 1);
        var actionLease = new ActionJournalLease(
            jobId,
            jobLease.LeaseOwner,
            jobLease.FencingToken,
            "worker/v1",
            "orchestrator/v1");
        var repository = new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        await repository.PrepareRunAttemptAsync(
            actionLease,
            new RunAttemptDefinition(
                runAttemptId,
                1,
                runId,
                Hash("approval-run:" + identity),
                actionLease.OrchestratorVersion,
                actionLease.WorkerVersion,
                WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
                WriterArtifactSha256: TestWriterArtifactIdentity.Sha256));

        var journalLease = new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            1,
            jobLease.LeaseOwner,
            jobLease.FencingToken,
            actionLease.WorkerVersion,
            actionLease.OrchestratorVersion,
            1);
        var definition = CreateDefinition(runAttemptId, identity);
        var operationStore = new SqlServerDurableOperationStore(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await operationStore.GetOrPrepareAsync(journalLease, definition);
        return new Fixture(
            connectionString,
            store,
            jobLease,
            journalLease,
            definition,
            CreateBinding(definition));
    }

    private static AgentJobSnapshot CreateWaitSnapshot(AgentJobSnapshot source, string message)
    {
        source.Job.Status = AgentJobStatus.AwaitingApproval;
        source.Job.RunStatus = AgentRunStatus.AwaitingApproval;
        source.Job.WaitState = new AgentJobWaitState { Kind = AgentJobWaitKind.CommandExecution };
        source.Job.CurrentMessage = message;
        source.Job.CompletedAt = null;
        source.Job.FailureReason = null;
        var sequence = ++source.Job.LastEventSequence;
        source.Events.Add(new AgentJobEvent
        {
            JobId = source.Job.JobId,
            Sequence = sequence,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.AwaitingApproval,
                EventType = "job.command-approval-requested",
                Message = message
            }
        });
        return source;
    }

    private static AgentCommandApprovalSuspension CreateSuspension(
        DurableOperationDefinition definition,
        DurableCommandApprovalBinding binding,
        TimeSpan? approvalDuration = null) =>
        new(
            Guid.NewGuid(),
            definition.OperationId,
            AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion,
            TestProjectScopeSha256,
            binding,
            approvalDuration ?? TimeSpan.FromMinutes(2),
            "approval.command.requested",
            new string('8', 64),
            new string('9', 64),
            new string('a', 64));

    private static DurableOperationDefinition CreateDefinition(Guid runAttemptId, string identity)
    {
        var nodeKey = "workflow/approval-suspension/" + identity;
        const string actionKey = "command/execute";
        const string actionType = "process/command";
        var inputHash = Hash("approval-operation:" + identity);
        return new DurableOperationDefinition(
            OperationIdentity.CreateOperationId(runAttemptId, nodeKey, actionKey, actionType, inputHash),
            OperationIdentity.CreateNodeExecutionId(runAttemptId, nodeKey),
            nodeKey,
            Hash("approval-node:" + identity),
            "command.node",
            "command-node/v1",
            1,
            actionKey,
            actionType,
            DurableReplayClass.VerifyThenRetry,
            inputHash,
            "command-handler/v1",
            1,
            1,
            DurableCommandExecutionContractProtocol.Create(
                new CommandExecutionEnvironmentFingerprint(
                    CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                    DurableCommandExecutionContractProtocol.DockerBackend,
                    new string('5', 64)),
                new CommandTargetEnvironmentFingerprint(
                    CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
                    CommandTargetEnvironmentContractProtocol.DescriptorContractId,
                    new string('6', 64)),
                "command-handler/v1",
                new AgentWriterArtifactIdentity(
                    AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
                    new string('7', 64))));
    }

    private static DurableCommandApprovalBinding CreateBinding(DurableOperationDefinition definition)
    {
        var contract = definition.CommandExecutionContract!;
        return new DurableCommandApprovalBinding(
            DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion,
            1,
            new string('1', 64),
            1,
            new string('2', 64),
            1,
            new string('3', 64),
            1,
            new string('4', 64),
            contract.EnvironmentSchemaVersion,
            contract.EnvironmentSha256,
            contract.TargetEnvironmentSchemaVersion!.Value,
            contract.TargetEnvironmentSha256!,
            contract.ToolArtifactSchemaVersion!.Value,
            contract.ToolArtifactSha256!,
            definition.InputHash);
    }

    private static readonly string[] ExpiryReaperListColumns =
    [
        "ApprovalId",
        "JobId",
        "RunId",
        "RunAttemptId",
        "NodeExecutionId",
        "OperationId",
        "Status",
        "ExpiresAt",
        "UpdatedAt"
    ];

    private static readonly string[] OperatorListColumns =
    [
        "ApprovalId",
        "JobId",
        "RunId",
        "RunAttemptId",
        "NodeExecutionId",
        "OperationId",
        "Status",
        "RequestReasonCode",
        "RequestedAt",
        "ExpiresAt",
        "UpdatedAt",
        "IsExpired",
        "JobStatus",
        "JobUpdatedAt"
    ];

    private static readonly string[] OperatorDetailColumns =
    [
        "ApprovalId",
        "JobId",
        "RunId",
        "RunAttemptId",
        "NodeExecutionId",
        "OperationId",
        "Status",
        "ProjectScopeSchemaVersion",
        "ProjectScopeSha256",
        "RequestSchemaVersion",
        "CommandFingerprintSchemaVersion",
        "CommandFingerprintSha256",
        "WorkspaceFingerprintSchemaVersion",
        "WorkspaceFingerprintSha256",
        "HardPolicySchemaVersion",
        "HardPolicySha256",
        "AuthorizationPolicySchemaVersion",
        "AuthorizationPolicySha256",
        "ExecutionEnvironmentSchemaVersion",
        "ExecutionEnvironmentSha256",
        "TargetEnvironmentSchemaVersion",
        "TargetEnvironmentSha256",
        "ToolArtifactSchemaVersion",
        "ToolArtifactSha256",
        "OperationInputHash",
        "RequestReasonCode",
        "RequestedAt",
        "ExpiresAt",
        "DecisionAt",
        "DecisionActorSha256",
        "DecisionAuthorizationSha256",
        "DecisionReasonCode",
        "ConsumedAt",
        "UpdatedAt",
        "IsExpired",
        "JobStatus",
        "JobUpdatedAt"
    ];

    private static readonly string[] ProtectedOperatorTables =
    [
        "AgentCommandApprovalRequests",
        "AgentCommandApprovalEvents",
        "AgentJobs",
        "AgentJobEvents"
    ];

    private static readonly string[] ForbiddenOperatorTablePermissions =
    [
        "SELECT",
        "INSERT",
        "UPDATE",
        "DELETE",
        "ALTER",
        "CONTROL",
        "TAKE OWNERSHIP"
    ];

    private static SqlServerCommandApprovalOperatorStore CreateOperatorStore(string connectionString) =>
        new(
            connectionString,
            new AgentCommandApprovalOperatorOptions
            {
                Enabled = true,
                MaximumPageSize = 100,
                QueryTimeoutSeconds = 30,
                DecisionTimeoutSeconds = 30
            });

    private static async Task<IReadOnlyList<Guid>> LoadOrderedPendingApprovalIdsAsync(
        string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT ApprovalId FROM agent.AgentCommandApprovalRequests " +
            "WHERE Status = 0 ORDER BY RequestedAt, ApprovalId;";
        var approvalIds = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            approvalIds.Add(reader.GetGuid(0));
        return approvalIds;
    }

    private static async Task<IReadOnlyList<string>> LoadProcedureColumnNamesAsUserAsync(
        string connectionString,
        string userName,
        string procedureName,
        Action<SqlCommand> configure)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var executeAs = connection.CreateCommand())
        {
            executeAs.CommandText =
                "EXECUTE AS USER = N'" + userName.Replace("'", "''", StringComparison.Ordinal) + "';";
            await executeAs.ExecuteNonQueryAsync();
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = procedureName;
            configure(command);
            await using var reader = await command.ExecuteReaderAsync();
            return Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        }
        finally
        {
            await using var revert = connection.CreateCommand();
            revert.CommandText = "REVERT;";
            await revert.ExecuteNonQueryAsync();
        }
    }

    private static void AssertNoSensitiveOperatorColumns(IReadOnlyList<string> columns)
    {
        var forbiddenColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Payload",
            "ConsumedLeaseOwner",
            "DecisionTicketHash",
            "DecisionIdempotencyKeyHash",
            "Command",
            "CommandText",
            "Executable",
            "Arguments",
            "Argv",
            "Path",
            "WorkspacePath",
            "WorkingDirectory",
            "Environment",
            "EnvironmentVariables",
            "TargetEnvironmentDescriptor"
        };

        Assert.DoesNotContain(columns, forbiddenColumns.Contains);
    }

    private static async Task AssertOperatorProtectedTablePermissionsAsync(
        string connectionString,
        string operatorUser)
    {
        var updateColumns = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["AgentCommandApprovalRequests"] = "UpdatedAt",
            ["AgentCommandApprovalEvents"] = "ReasonCode",
            ["AgentJobs"] = "UpdatedAt",
            ["AgentJobEvents"] = "Payload"
        };

        foreach (var table in ProtectedOperatorTables)
        {
            var qualifiedTable = "agent." + table;
            Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
                connectionString,
                operatorUser,
                $"SELECT TOP (0) * FROM {qualifiedTable};"));
            Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
                connectionString,
                operatorUser,
                $"INSERT INTO {qualifiedTable} DEFAULT VALUES;"));
            Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
                connectionString,
                operatorUser,
                $"UPDATE {qualifiedTable} SET [{updateColumns[table]}] = [{updateColumns[table]}] WHERE 1 = 0;"));
            Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
                connectionString,
                operatorUser,
                $"DELETE FROM {qualifiedTable} WHERE 1 = 0;"));
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var executeAs = connection.CreateCommand())
        {
            executeAs.CommandText =
                "EXECUTE AS USER = N'" + operatorUser.Replace("'", "''", StringComparison.Ordinal) + "';";
            await executeAs.ExecuteNonQueryAsync();
        }

        try
        {
            foreach (var table in ProtectedOperatorTables)
            {
                foreach (var permission in ForbiddenOperatorTablePermissions)
                {
                    var includesColumns = permission is "SELECT" or "INSERT" or "UPDATE";
                    await using var command = connection.CreateCommand();
                    command.CommandText =
                        "DECLARE @ObjectPermission int = HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission); " +
                        "SELECT CASE " +
                        "WHEN @ObjectPermission IS NULL THEN NULL " +
                        "WHEN @ObjectPermission = 1 THEN 1 " +
                        "WHEN @IncludesColumns = 1 AND OBJECT_ID(@Securable, N'U') IS NULL THEN 0 " +
                        "WHEN @IncludesColumns = 1 AND EXISTS " +
                        "(SELECT 1 FROM sys.columns AS columns " +
                        " WHERE columns.object_id = OBJECT_ID(@Securable, N'U') " +
                        " AND HAS_PERMS_BY_NAME(@Securable, N'OBJECT', @Permission, columns.name, N'COLUMN') = 1) " +
                        "THEN 1 ELSE 0 END;";
                    command.Parameters.Add(new SqlParameter("@Securable", SqlDbType.NVarChar, 776)
                    {
                        Value = "agent." + table
                    });
                    command.Parameters.Add(new SqlParameter("@Permission", SqlDbType.NVarChar, 128)
                    {
                        Value = permission
                    });
                    command.Parameters.Add(new SqlParameter("@IncludesColumns", SqlDbType.Bit)
                    {
                        Value = includesColumns
                    });
                    var effectivePermission = await command.ExecuteScalarAsync();
                    Assert.Equal(0, Assert.IsType<int>(effectivePermission));
                }
            }
        }
        finally
        {
            await using var revert = connection.CreateCommand();
            revert.CommandText = "REVERT;";
            await revert.ExecuteNonQueryAsync();
        }
    }

    private static SqlServerAgentJobStore CreateStore(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = connectionString,
                ["AgentJobs:ImportLegacyJsonOnEmpty"] = "false"
            })
            .Build();
        var legacy = new FileAgentJobStore(
            Path.Combine(Path.GetTempPath(), "CodingAgent", "sql-command-approval-tests", Guid.NewGuid().ToString("N")),
            NullLogger<FileAgentJobStore>.Instance);
        return new SqlServerAgentJobStore(
            configuration,
            legacy,
            NullLogger<SqlServerAgentJobStore>.Instance,
            DeploymentRoute,
            new AgentJobOptions());
    }

    private static async Task<AgentCommandApprovalSuspensionResult> SuspendAsUserAsync(
        Fixture fixture,
        AgentJobSnapshot snapshot,
        AgentCommandApprovalSuspension request,
        string userName)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
        await ExecuteOnConnectionAsync(
            connection,
            transaction,
            "EXECUTE AS USER = N'" + userName.Replace("'", "''", StringComparison.Ordinal) + "';");
        try
        {
            AgentCommandApprovalSuspensionResult result;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandType = CommandType.StoredProcedure;
                command.CommandText = "agent.SuspendAgentJobForCommandApproval";
                var binding = request.Binding;
                command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
                {
                    Value = request.ApprovalId
                });
                command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
                {
                    Value = snapshot.Job.JobId
                });
                command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier)
                {
                    Value = fixture.JournalLease.RunId
                });
                command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
                {
                    Value = fixture.JournalLease.RunAttemptId
                });
                command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
                {
                    Value = request.OperationId
                });
                command.Parameters.Add(new SqlParameter("@ProjectScopeSchemaVersion", SqlDbType.SmallInt)
                {
                    Value = request.ProjectScopeSchemaVersion
                });
                AddDigestParameter(command, "@ProjectScopeSha256", request.ProjectScopeSha256);
                command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 400)
                {
                    Value = fixture.JournalLease.LeaseOwner
                });
                command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt)
                {
                    Value = fixture.JournalLease.FencingToken
                });
                command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt)
                {
                    Value = (byte)snapshot.Job.Status
                });
                command.Parameters.Add(new SqlParameter("@Payload", SqlDbType.NVarChar, -1)
                {
                    Value = JsonSerializer.Serialize(snapshot.Job, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                });
                command.Parameters.Add(new SqlParameter("@CancellationRequested", SqlDbType.Bit)
                {
                    Value = snapshot.Job.CancellationRequested
                });
                command.Parameters.Add(new SqlParameter("@ApprovalDurationSeconds", SqlDbType.Int)
                {
                    Value = checked((int)Math.Ceiling(request.ApprovalDuration.TotalSeconds))
                });
                AddBindingParameters(command, binding);
                command.Parameters.Add(new SqlParameter("@RequestReasonCode", SqlDbType.NVarChar, 256)
                {
                    Value = request.RequestReasonCode
                });
                AddDigestParameter(command, "@ActorSha256", request.ActorSha256);
                AddDigestParameter(command, "@IdempotencyKeySha256", request.IdempotencyKeySha256);
                AddDigestParameter(command, "@TicketSha256", request.TicketSha256);

                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                result = new AgentCommandApprovalSuspensionResult(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetDateTimeOffset(2),
                    reader.GetDateTimeOffset(3),
                    reader.GetBoolean(4));
                Assert.False(await reader.ReadAsync());
            }

            await ExecuteOnConnectionAsync(connection, transaction, "REVERT;");
            await transaction.CommitAsync();
            return result;
        }
        catch
        {
            try
            {
                await ExecuteOnConnectionAsync(connection, transaction, "REVERT;");
            }
            catch (SqlException)
            {
            }

            await transaction.RollbackAsync();
            throw;
        }
    }

    private static async Task<DateTimeOffset> LoadApprovalUpdatedAtAsync(
        string connectionString,
        Guid approvalId) =>
        await ScalarAsync<DateTimeOffset>(
            connectionString,
            "SELECT UpdatedAt FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = approvalId });

    private static async Task<CommandApprovalDecisionResult> DecideAsync(
        Fixture fixture,
        AgentCommandApprovalSuspension request,
        DateTimeOffset expectedUpdatedAt,
        DurableCommandApprovalStatus decisionStatus,
        Guid? nodeExecutionId = null,
        string? userName = null,
        string? idempotencyKeySha256 = null)
    {
        if (decisionStatus is not (DurableCommandApprovalStatus.Granted or DurableCommandApprovalStatus.Denied))
            throw new ArgumentOutOfRangeException(nameof(decisionStatus));

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        if (userName is not null)
        {
            await using var executeAs = connection.CreateCommand();
            executeAs.CommandText =
                "EXECUTE AS USER = N'" + userName.Replace("'", "''", StringComparison.Ordinal) + "';";
            await executeAs.ExecuteNonQueryAsync();
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandType = CommandType.StoredProcedure;
            command.CommandText = "agent.DecideAgentCommandApprovalAndRequeueJob";
            command.CommandTimeout = 120;
            command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier)
            {
                Value = request.ApprovalId
            });
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier)
            {
                Value = fixture.JournalLease.JobId
            });
            command.Parameters.Add(new SqlParameter("@RunId", SqlDbType.UniqueIdentifier)
            {
                Value = fixture.JournalLease.RunId
            });
            command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = fixture.JournalLease.RunAttemptId
            });
            command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier)
            {
                Value = nodeExecutionId ?? fixture.Definition.NodeExecutionId
            });
            command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
            {
                Value = request.OperationId
            });
            command.Parameters.Add(new SqlParameter("@ProjectScopeSchemaVersion", SqlDbType.SmallInt)
            {
                Value = request.ProjectScopeSchemaVersion
            });
            command.Parameters.Add(new SqlParameter("@ProjectScopeSha256", SqlDbType.VarChar, 128)
            {
                Value = request.ProjectScopeSha256
            });
            command.Parameters.Add(new SqlParameter("@AuthorizationContractVersion", SqlDbType.SmallInt)
            {
                Value = AgentCommandApprovalOperatorOptions.AuthorizationContractVersion
            });
            command.Parameters.Add(new SqlParameter("@AuthorizationRole", SqlDbType.TinyInt)
            {
                Value = (byte)CommandApprovalOperatorRole.Approver
            });
            command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt)
            {
                Value = (byte)DurableCommandApprovalStatus.Pending
            });
            command.Parameters.Add(new SqlParameter("@ExpectedUpdatedAt", SqlDbType.DateTimeOffset)
            {
                Value = expectedUpdatedAt
            });
            command.Parameters.Add(new SqlParameter("@DecisionStatus", SqlDbType.TinyInt)
            {
                Value = (byte)decisionStatus
            });
            command.Parameters.Add(new SqlParameter("@DecisionReasonCode", SqlDbType.NVarChar, 256)
            {
                Value = decisionStatus == DurableCommandApprovalStatus.Granted
                    ? "approval.test.granted"
                    : "approval.test.denied"
            });
            command.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128)
            {
                Value = DecisionActorSha256
            });
            command.Parameters.Add(new SqlParameter("@DecisionAuthorizationSha256", SqlDbType.VarChar, 128)
            {
                Value = CommandApprovalOperatorCredentialResolver.ComputeAuthorizationSha256(
                    DecisionActorSha256,
                    CommandApprovalOperatorRole.Approver,
                    request.ProjectScopeSha256)
            });
            command.Parameters.Add(new SqlParameter("@IdempotencyKeySha256", SqlDbType.VarChar, 128)
            {
                Value = idempotencyKeySha256 ?? DecisionIdempotencyKeySha256
            });
            command.Parameters.Add(new SqlParameter("@TicketSha256", SqlDbType.VarChar, 128)
            {
                Value = DecisionTicketSha256
            });

            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var result = new CommandApprovalDecisionResult(
                reader.GetGuid(0),
                reader.GetGuid(1),
                (DurableCommandApprovalStatus)reader.GetByte(2),
                reader.GetDateTimeOffset(3),
                reader.GetDateTimeOffset(4),
                reader.GetBoolean(5),
                (AgentJobStatus)reader.GetByte(6),
                reader.GetDateTimeOffset(7),
                reader.GetBoolean(8));
            Assert.False(await reader.ReadAsync());
            return result;
        }
        finally
        {
            if (userName is not null)
            {
                await using var revert = connection.CreateCommand();
                revert.CommandText = "REVERT;";
                await revert.ExecuteNonQueryAsync();
            }
        }
    }

    private static async Task<DecisionAttempt> TryDecideAsync(
        Fixture fixture,
        AgentCommandApprovalSuspension request,
        DateTimeOffset expectedUpdatedAt,
        DurableCommandApprovalStatus decisionStatus,
        string idempotencyKeySha256)
    {
        try
        {
            return new DecisionAttempt(
                await DecideAsync(
                    fixture,
                    request,
                    expectedUpdatedAt,
                    decisionStatus,
                    idempotencyKeySha256: idempotencyKeySha256),
                null);
        }
        catch (SqlException exception)
        {
            return new DecisionAttempt(null, exception);
        }
    }

    private static async Task AssertPendingAndSuspendedAsync(
        Fixture fixture,
        AgentCommandApprovalSuspension request,
        Guid jobId)
    {
        Assert.Equal((byte)DurableCommandApprovalStatus.Pending, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal((byte)AgentJobStatus.AwaitingApproval, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId }));
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId }));
    }

    private static void AddBindingParameters(SqlCommand command, DurableCommandApprovalBinding binding)
    {
        command.Parameters.Add(new SqlParameter("@RequestSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.RequestSchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@CommandFingerprintSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.CommandFingerprintSchemaVersion
        });
        AddDigestParameter(command, "@CommandFingerprintSha256", binding.CommandFingerprintSha256);
        command.Parameters.Add(new SqlParameter("@WorkspaceFingerprintSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.WorkspaceFingerprintSchemaVersion
        });
        AddDigestParameter(command, "@WorkspaceFingerprintSha256", binding.WorkspaceFingerprintSha256);
        command.Parameters.Add(new SqlParameter("@HardPolicySchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.HardPolicySchemaVersion
        });
        AddDigestParameter(command, "@HardPolicySha256", binding.HardPolicySha256);
        command.Parameters.Add(new SqlParameter("@AuthorizationPolicySchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.AuthorizationPolicySchemaVersion
        });
        AddDigestParameter(command, "@AuthorizationPolicySha256", binding.AuthorizationPolicySha256);
        command.Parameters.Add(new SqlParameter("@ExecutionEnvironmentSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.ExecutionEnvironmentSchemaVersion
        });
        AddDigestParameter(command, "@ExecutionEnvironmentSha256", binding.ExecutionEnvironmentSha256);
        command.Parameters.Add(new SqlParameter("@TargetEnvironmentSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.TargetEnvironmentSchemaVersion
        });
        AddDigestParameter(command, "@TargetEnvironmentSha256", binding.TargetEnvironmentSha256);
        command.Parameters.Add(new SqlParameter("@ToolArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = binding.ToolArtifactSchemaVersion
        });
        AddDigestParameter(command, "@ToolArtifactSha256", binding.ToolArtifactSha256);
        AddDigestParameter(command, "@OperationInputHash", binding.OperationInputHash);
    }

    private static void AddDigestParameter(SqlCommand command, string name, string? value) =>
        command.Parameters.Add(new SqlParameter(name, SqlDbType.VarChar, 128)
        {
            Value = value is null ? DBNull.Value : value
        });

    private static async Task<int> ExecuteAsUserErrorNumberAsync(
        string connectionString,
        string userName,
        string statement)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "EXECUTE AS USER = N'" + userName.Replace("'", "''", StringComparison.Ordinal) + "';\n" +
            "BEGIN TRY\n" +
            "    EXEC sys.sp_executesql @Statement;\n" +
            "    SET @ErrorNumber = -1;\n" +
            "END TRY\n" +
            "BEGIN CATCH\n" +
            "    SET @ErrorNumber = ERROR_NUMBER();\n" +
            "END CATCH;\n" +
            "REVERT;";
        command.Parameters.Add(new SqlParameter("@Statement", SqlDbType.NVarChar, -1) { Value = statement });
        var errorNumber = command.Parameters.Add("@ErrorNumber", SqlDbType.Int);
        errorNumber.Direction = ParameterDirection.InputOutput;
        errorNumber.Value = 0;
        await command.ExecuteNonQueryAsync();
        return (int)errorNumber.Value;
    }

    private static async Task ExecuteOnConnectionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string commandText)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string connectionString, string commandText)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(
        string connectionString,
        string commandText,
        SqlParameter parameter)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 120;
        command.Parameters.Add(parameter);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? throw new InvalidOperationException("Scalar query returned NULL.")
            : (T)Convert.ChangeType(value, typeof(T));
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record DecisionAttempt(CommandApprovalDecisionResult? Result, SqlException? Error);

    private sealed record CommandApprovalDecisionResult(
        Guid ApprovalId,
        Guid OperationId,
        DurableCommandApprovalStatus Status,
        DateTimeOffset DecisionAt,
        DateTimeOffset UpdatedAt,
        bool IdempotentReplay,
        AgentJobStatus JobStatus,
        DateTimeOffset JobUpdatedAt,
        bool Requeued);

    private sealed record Fixture(
        string ConnectionString,
        SqlServerAgentJobStore JobStore,
        AgentJobLease JobLease,
        AgentJournalExecutionLease JournalLease,
        DurableOperationDefinition Definition,
        DurableCommandApprovalBinding Binding);
}
