using System.Data;
using System.Text.Json;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerAgentJobCommandApprovalSuspensionTests
{
    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_AwaitingCommandApprovalCancelsJobAndApprovalWithExactReceiptsAndReplay()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-awaiting-exact");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);

        Assert.True(await fixture.JobStore.RequestCancellationAsync(wait.Job.JobId, CancellationToken.None));

        var persisted = Assert.IsType<AgentJobSnapshot>(
            await fixture.JobStore.LoadJobAsync(wait.Job.JobId, CancellationToken.None));
        Assert.Equal(AgentJobStatus.Cancelled, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Cancelled, persisted.Job.RunStatus);
        Assert.Null(persisted.Job.WaitState);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.NotNull(persisted.Job.CompletedAt);
        Assert.Null(persisted.Job.Result);
        Assert.Equal("Background job was cancelled.", persisted.Job.FailureReason);
        Assert.Equal(persisted.Job.FailureReason, persisted.Job.CurrentMessage);
        Assert.Equal(3, persisted.Job.LastEventSequence);
        Assert.Equal(3, persisted.Events.Count);
        Assert.Equal("job.cancelled", persisted.Events[^1].Progress.EventType);
        Assert.Equal(request.ApprovalId.ToString(), persisted.Events[^1].Progress.WorkItemId);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    job.Status,
                    job.CancellationRequested,
                    job.LeaseOwner,
                    job.LeaseExpiresAt,
                    JSON_VALUE(job.Payload, N'$.status'),
                    JSON_VALUE(job.Payload, N'$.runStatus'),
                    JSON_QUERY(job.Payload, N'$.waitState'),
                    JSON_VALUE(job.Payload, N'$.cancellationRequested'),
                    TRY_CONVERT(bigint, JSON_VALUE(job.Payload, N'$.lastEventSequence')),
                    approval.Status,
                    approval.DecisionAt,
                    approval.DecisionActor,
                    approval.DecisionReasonCode,
                    approval.DecisionTicketHash,
                    approval.DecisionIdempotencyKeyHash,
                    approval.ConsumedAt,
                    approval.UpdatedAt,
                    finalApproval.ApprovalSequence,
                    finalApproval.EventType,
                    finalApproval.FromStatus,
                    finalApproval.ToStatus,
                    finalApproval.ReasonCode,
                    finalApproval.Actor,
                    finalApproval.DecisionTicketHash,
                    finalApproval.DecisionIdempotencyKeyHash,
                    finalApproval.LeaseOwner,
                    finalApproval.FencingToken,
                    finalApproval.WorkerVersion,
                    finalApproval.CreatedAt,
                    finalJob.Sequence,
                    JSON_VALUE(finalJob.Payload, N'$.progress.status'),
                    JSON_VALUE(finalJob.Payload, N'$.progress.eventType'),
                    JSON_VALUE(finalJob.Payload, N'$.progress.workItemId'),
                    finalJob.CreatedAt,
                    (SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents AS ae
                     WHERE ae.ApprovalId = approval.ApprovalId),
                    (SELECT COUNT(*) FROM agent.AgentJobEvents AS je
                     WHERE je.JobId = job.JobId)
                FROM agent.AgentJobs AS job
                INNER JOIN agent.AgentCommandApprovalRequests AS approval ON approval.JobId = job.JobId
                INNER JOIN agent.AgentCommandApprovalEvents AS finalApproval
                    ON finalApproval.ApprovalId = approval.ApprovalId
                   AND finalApproval.ApprovalSequence = 2
                INNER JOIN agent.AgentJobEvents AS finalJob
                    ON finalJob.JobId = job.JobId
                   AND finalJob.Sequence = 3
                WHERE job.JobId = @JobId AND approval.ApprovalId = @ApprovalId;
                """;
            command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId });
            command.Parameters.Add(new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId });
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((byte)AgentJobStatus.Cancelled, reader.GetByte(0));
            Assert.True(reader.GetBoolean(1));
            Assert.True(reader.IsDBNull(2));
            Assert.True(reader.IsDBNull(3));
            Assert.Equal("Cancelled", reader.GetString(4));
            Assert.Equal("Cancelled", reader.GetString(5));
            Assert.True(reader.IsDBNull(6));
            Assert.Equal("true", reader.GetString(7));
            Assert.Equal(3L, reader.GetInt64(8));
            Assert.Equal((byte)DurableCommandApprovalStatus.Cancelled, reader.GetByte(9));
            var decisionAt = reader.GetDateTimeOffset(10);
            Assert.Equal("system", reader.GetString(11));
            Assert.Equal("approval.job-cancelled", reader.GetString(12));
            Assert.True(reader.IsDBNull(13));
            Assert.True(reader.IsDBNull(14));
            Assert.True(reader.IsDBNull(15));
            Assert.True(reader.GetDateTimeOffset(16) >= decisionAt);
            Assert.Equal(2, reader.GetInt32(17));
            Assert.Equal("Cancelled", reader.GetString(18));
            Assert.Equal((byte)DurableCommandApprovalStatus.Pending, reader.GetByte(19));
            Assert.Equal((byte)DurableCommandApprovalStatus.Cancelled, reader.GetByte(20));
            Assert.Equal("approval.job-cancelled", reader.GetString(21));
            Assert.Equal("system", reader.GetString(22));
            Assert.True(reader.IsDBNull(23));
            Assert.True(reader.IsDBNull(24));
            Assert.True(reader.IsDBNull(25));
            Assert.True(reader.IsDBNull(26));
            Assert.True(reader.IsDBNull(27));
            Assert.Equal(decisionAt, reader.GetDateTimeOffset(28));
            Assert.Equal(3L, reader.GetInt64(29));
            Assert.Equal("Cancelled", reader.GetString(30));
            Assert.Equal("job.cancelled", reader.GetString(31));
            Assert.Equal(request.ApprovalId.ToString(), reader.GetString(32));
            Assert.Equal(decisionAt, reader.GetDateTimeOffset(33));
            Assert.Equal(2, reader.GetInt32(34));
            Assert.Equal(3, reader.GetInt32(35));
            Assert.False(await reader.ReadAsync());
        }

        Assert.False(await fixture.JobStore.RequestCancellationAsync(wait.Job.JobId, CancellationToken.None));
        Assert.Equal(2, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentCommandApprovalEvents WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
        Assert.Equal(3, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_CorruptCreationReceiptRollsBackWithoutSplitState()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-corrupt-created");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(wait, fixture.JournalLease, request, CancellationToken.None);
        await ExecuteAsync(
            fixture.ConnectionString,
            $"UPDATE agent.AgentCommandApprovalEvents SET CreatedAt = DATEADD(NANOSECOND, 100, CreatedAt) WHERE ApprovalId = '{request.ApprovalId:D}' AND ApprovalSequence = 1;");

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            fixture.JobStore.RequestCancellationAsync(wait.Job.JobId, CancellationToken.None));

        Assert.Equal(51272, exception.Number);
        await AssertPendingAndSuspendedAsync(fixture, request, wait.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_JobPayloadSequenceDriftRollsBackWithoutSplitState()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-job-payload-drift");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(wait, fixture.JournalLease, request, CancellationToken.None);
        await ExecuteAsync(
            fixture.ConnectionString,
            $"UPDATE agent.AgentJobs SET Payload = JSON_MODIFY(Payload, N'$.lastEventSequence', 999) WHERE JobId = '{wait.Job.JobId:D}';");

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            fixture.JobStore.RequestCancellationAsync(wait.Job.JobId, CancellationToken.None));

        Assert.Equal(51271, exception.Number);
        await AssertPendingAndSuspendedAsync(fixture, request, wait.Job.JobId);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_CorruptCancellationReceiptMakesReplayFailClosed()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-corrupt-replay");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(wait, fixture.JournalLease, request, CancellationToken.None);
        Assert.True(await fixture.JobStore.RequestCancellationAsync(wait.Job.JobId, CancellationToken.None));
        await ExecuteAsync(
            fixture.ConnectionString,
            $"UPDATE agent.AgentJobEvents SET Payload = JSON_MODIFY(Payload, N'$.progress.message', N'corrupt') WHERE JobId = '{wait.Job.JobId:D}' AND Sequence = 3;");

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            fixture.JobStore.RequestCancellationAsync(wait.Job.JobId, CancellationToken.None));

        Assert.Equal(51273, exception.Number);
        Assert.Equal((byte)AgentJobStatus.Cancelled, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        Assert.Equal((byte)DurableCommandApprovalStatus.Cancelled, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId }));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_RunningJobSetsOnlyDurableCancellationFlagAndPreservesLease()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-running");

        Assert.True(await fixture.JobStore.RequestCancellationAsync(
            fixture.JobLease.Snapshot.Job.JobId,
            CancellationToken.None));

        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            fixture.JobLease.Snapshot.Job.JobId,
            CancellationToken.None));
        Assert.Equal(AgentJobStatus.Running, persisted.Job.Status);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.Null(persisted.Job.CompletedAt);
        Assert.Single(persisted.Events);
        Assert.Equal(fixture.JobLease.LeaseOwner, await ScalarAsync<string>(
            fixture.ConnectionString,
            "SELECT LeaseOwner FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = persisted.Job.JobId }));
        Assert.Equal("true", await ScalarAsync<string>(
            fixture.ConnectionString,
            "SELECT JSON_VALUE(Payload, N'$.cancellationRequested') FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = persisted.Job.JobId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobEvents WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = persisted.Job.JobId }));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = persisted.Job.JobId }));
        Assert.Equal((byte)AgentJobStatus.Running, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT FromStatus FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = persisted.Job.JobId }));

        Assert.True(await fixture.JobStore.RequestCancellationAsync(
            fixture.JobLease.Snapshot.Job.JobId,
            CancellationToken.None));
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = persisted.Job.JobId }));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_CorruptRunningRequestReceiptMakesReplayFailClosed()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-running-corrupt-request-receipt");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));
        await ExecuteAsync(
            fixture.ConnectionString,
            $"UPDATE agent.AgentJobCancellationRequests SET RequestFingerprintSha256 = '{new string('0', 64)}' WHERE JobId = '{jobId:D}';");

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));

        Assert.Equal(51274, exception.Number);
        Assert.Equal((byte)AgentJobStatus.Running, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId }));
        Assert.True(await ScalarAsync<bool>(
            fixture.ConnectionString,
            "SELECT CancellationRequested FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId }));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_QueuedJobPersistsExactTerminalSnapshotAndReceipt()
    {
        database.RequireAvailable();
        var queued = await CreateQueuedCancellationFixtureAsync("cancel-queued");

        Assert.True(await queued.Store.RequestCancellationAsync(queued.JobId, CancellationToken.None));

        var persisted = Assert.IsType<AgentJobSnapshot>(
            await queued.Store.LoadJobAsync(queued.JobId, CancellationToken.None));
        Assert.Equal(AgentJobStatus.Cancelled, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Cancelled, persisted.Job.RunStatus);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.NotNull(persisted.Job.CompletedAt);
        Assert.Equal(2, persisted.Job.LastEventSequence);
        Assert.Equal(2, persisted.Events.Count);
        Assert.Equal("job.cancelled", persisted.Events[^1].Progress.EventType);
        Assert.Null(persisted.Events[^1].Progress.WorkItemId);
        Assert.Equal(1, await ScalarAsync<int>(
            queued.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = queued.JobId }));
        Assert.False(await queued.Store.RequestCancellationAsync(queued.JobId, CancellationToken.None));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_ConcurrentGrantConvergesWithoutCancelledJobRetainingGrantedCapability()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-race-grant");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var cancellationTask = RunCancellationAfterGateAsync(fixture.JobStore, wait.Job.JobId, gate.Task);
        var decisionTask = RunDecisionAfterGateAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Granted,
            new string('b', 64),
            gate.Task);
        gate.SetResult();
        var cancellation = await cancellationTask;
        var decision = await decisionTask;

        var jobStatus = (AgentJobStatus)await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId });
        var approvalStatus = (DurableCommandApprovalStatus)await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId });

        Assert.False(jobStatus == AgentJobStatus.Cancelled && approvalStatus == DurableCommandApprovalStatus.Granted);
        if (jobStatus == AgentJobStatus.Cancelled)
        {
            Assert.Equal(DurableCommandApprovalStatus.Cancelled, approvalStatus);
            Assert.True(cancellation.Accepted);
            Assert.Null(cancellation.Error);
            Assert.NotNull(decision.Error);
        }
        else
        {
            Assert.Equal(AgentJobStatus.Queued, jobStatus);
            Assert.Equal(DurableCommandApprovalStatus.Granted, approvalStatus);
            Assert.NotNull(decision.Result);
            Assert.Equal(51272, cancellation.Error?.Number);
        }
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_ConcurrentDenyConvergesToCancelledJobWithoutPendingCapability()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-race-deny");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding);
        await fixture.JobStore.SuspendForCommandApprovalAsync(
            wait,
            fixture.JournalLease,
            request,
            CancellationToken.None);
        var pendingUpdatedAt = await LoadApprovalUpdatedAtAsync(fixture.ConnectionString, request.ApprovalId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var cancellationTask = RunCancellationAfterGateAsync(fixture.JobStore, wait.Job.JobId, gate.Task);
        var decisionTask = RunDecisionAfterGateAsync(
            fixture,
            request,
            pendingUpdatedAt,
            DurableCommandApprovalStatus.Denied,
            new string('c', 64),
            gate.Task);
        gate.SetResult();
        var cancellation = await cancellationTask;
        var decision = await decisionTask;

        Assert.True(cancellation.Accepted);
        Assert.Null(cancellation.Error);
        Assert.Equal((byte)AgentJobStatus.Cancelled, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        var approvalStatus = (DurableCommandApprovalStatus)await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId });
        Assert.Contains(
            approvalStatus,
            new[] { DurableCommandApprovalStatus.Denied, DurableCommandApprovalStatus.Cancelled });
        Assert.NotEqual(DurableCommandApprovalStatus.Pending, approvalStatus);
        if (approvalStatus == DurableCommandApprovalStatus.Cancelled)
            Assert.NotNull(decision.Error);
        else
            Assert.NotNull(decision.Result);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_ConcurrentExpiryConvergesToCancelledJobWithoutPendingCapability()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-race-expiry");
        var wait = CreateWaitSnapshot(fixture.JobLease.Snapshot, "等待命令执行审批。");
        var request = CreateSuspension(fixture.Definition, fixture.Binding, TimeSpan.FromSeconds(1));
        await fixture.JobStore.SuspendForCommandApprovalAsync(wait, fixture.JournalLease, request, CancellationToken.None);
        var expiryStore = CreateExpiryStore(fixture.ConnectionString);
        var candidate = await WaitForExpiredCandidateAsync(expiryStore, request.ApprovalId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var cancellationTask = RunCancellationAfterGateAsync(fixture.JobStore, wait.Job.JobId, gate.Task);
        var expiryTask = RunExpiryAfterGateAsync(expiryStore, candidate, gate.Task);
        gate.SetResult();
        var cancellation = await cancellationTask;
        var expiry = await expiryTask;

        Assert.True(cancellation.Accepted);
        Assert.Null(cancellation.Error);
        Assert.Equal((byte)AgentJobStatus.Cancelled, await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = wait.Job.JobId }));
        var approvalStatus = (DurableCommandApprovalStatus)await ScalarAsync<byte>(
            fixture.ConnectionString,
            "SELECT Status FROM agent.AgentCommandApprovalRequests WHERE ApprovalId = @ApprovalId;",
            new SqlParameter("@ApprovalId", SqlDbType.UniqueIdentifier) { Value = request.ApprovalId });
        Assert.Contains(
            approvalStatus,
            new[] { DurableCommandApprovalStatus.Expired, DurableCommandApprovalStatus.Cancelled });
        Assert.NotEqual(DurableCommandApprovalStatus.Pending, approvalStatus);
        Assert.True(expiry.Result is not null || expiry.Error is not null);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_RejectsMissingOrNonCanonicalOwnerWithoutMutatingJob()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-owner-input-validation");
        var owner = fixture.JobLease.Snapshot.Owner;
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        var missingTenant = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            fixture.ConnectionString,
            $"""
            EXEC agent.RequestAgentJobCancellation
                @JobId = '{jobId:D}',
                @TenantIdSha256 = NULL,
                @PrincipalIdSha256 = '{owner.PrincipalIdSha256}';
            """));
        var uppercasePrincipal = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            fixture.ConnectionString,
            $"""
            EXEC agent.RequestAgentJobCancellation
                @JobId = '{jobId:D}',
                @TenantIdSha256 = '{owner.TenantIdSha256}',
                @PrincipalIdSha256 = '{new string('A', 64)}';
            """));

        Assert.Equal(51270, missingTenant.Number);
        Assert.Equal(51270, uppercasePrincipal.Number);
        var persisted = Assert.IsType<AgentJobSnapshot>(
            await fixture.JobStore.LoadJobAsync(jobId, CancellationToken.None));
        Assert.False(persisted.Job.CancellationRequested);
        Assert.NotEqual(AgentJobStatus.Cancelled, persisted.Job.Status);
        Assert.Equal(0, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT COUNT(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId }));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationProcedure_RuntimeCanExecuteButOperatorCannot()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-permission");
        const string runtimeUser = "job_cancel_runtime_test";
        const string operatorUser = "job_cancel_operator_test";
        await ExecuteAsync(
            fixture.ConnectionString,
            $"""
            CREATE USER [{runtimeUser}] WITHOUT LOGIN;
            ALTER ROLE coding_agent_runtime ADD MEMBER [{runtimeUser}];
            CREATE USER [{operatorUser}] WITHOUT LOGIN;
            ALTER ROLE coding_agent_command_approval_operator ADD MEMBER [{operatorUser}];
            """);
        var owner = fixture.JobLease.Snapshot.Owner;
        var statement = $"""
            EXEC agent.RequestAgentJobCancellation
                @JobId = '{fixture.JobLease.Snapshot.Job.JobId:D}',
                @TenantIdSha256 = '{owner.TenantIdSha256}',
                @PrincipalIdSha256 = '{owner.PrincipalIdSha256}';
            """;

        Assert.Equal(-1, await ExecuteAsUserErrorNumberAsync(fixture.ConnectionString, runtimeUser, statement));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(fixture.ConnectionString, operatorUser, statement));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "SELECT COUNT_BIG(*) FROM agent.AgentCommandApprovalRequests;"));
    }

    private async Task<QueuedCancellationFixture> CreateQueuedCancellationFixtureAsync(string identity)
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
        var snapshot = new AgentJobSnapshot(
            job,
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
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        return new QueuedCancellationFixture(connectionString, store, jobId, identity);
    }

    private static async Task<CancellationAttempt> RunCancellationAfterGateAsync(
        SqlServerAgentJobStore store,
        Guid jobId,
        Task gate)
    {
        await gate;
        try
        {
            return new CancellationAttempt(
                await store.RequestCancellationAsync(jobId, CancellationToken.None),
                null);
        }
        catch (SqlException exception)
        {
            return new CancellationAttempt(false, exception);
        }
    }

    private static async Task<DecisionAttempt> RunDecisionAfterGateAsync(
        Fixture fixture,
        AgentCommandApprovalSuspension request,
        DateTimeOffset expectedUpdatedAt,
        DurableCommandApprovalStatus status,
        string idempotencyKey,
        Task gate)
    {
        await gate;
        return await TryDecideAsync(fixture, request, expectedUpdatedAt, status, idempotencyKey);
    }

    private static async Task<ExpiryAttempt> RunExpiryAfterGateAsync(
        SqlServerCommandApprovalExpiryStore store,
        CommandApprovalExpiryCandidate candidate,
        Task gate)
    {
        await gate;
        try
        {
            return new ExpiryAttempt(
                await store.ExpireAndRequeueAsync(candidate, CancellationToken.None),
                null);
        }
        catch (SqlException exception)
        {
            return new ExpiryAttempt(null, exception);
        }
    }

    private sealed record QueuedCancellationFixture(
        string ConnectionString,
        SqlServerAgentJobStore Store,
        Guid JobId,
        string Identity);

    private sealed record CancellationAttempt(bool Accepted, SqlException? Error);

    private sealed record ExpiryAttempt(CommandApprovalExpiryResult? Result, SqlException? Error);
}
