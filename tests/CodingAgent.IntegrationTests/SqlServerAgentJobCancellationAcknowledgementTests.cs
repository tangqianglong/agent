using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerAgentJobCommandApprovalSuspensionTests
{
    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_RunningRequestPersistsExactTerminalStateAndEvent()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-success");
        Assert.True(await fixture.JobStore.RequestCancellationAsync(
            fixture.JobLease.Snapshot.Job.JobId,
            CancellationToken.None));
        var terminal = CreateRunningCancellationAcknowledgement(fixture.JobLease.Snapshot);

        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            terminal.Job.JobId,
            CancellationToken.None));
        Assert.Equal(AgentJobStatus.Cancelled, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Cancelled, persisted.Job.RunStatus);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.Null(persisted.Job.WaitState);
        Assert.Null(persisted.Job.Result);
        Assert.NotNull(persisted.Job.CompletedAt);
        Assert.Equal(terminal.Job.LastEventSequence, persisted.Job.LastEventSequence);
        var terminalEvent = Assert.Single(
            persisted.Events,
            jobEvent => jobEvent.Sequence == persisted.Job.LastEventSequence);
        Assert.Equal("job.cancelled", terminalEvent.Progress.EventType);
        Assert.Equal(AgentRunStatus.Cancelled, terminalEvent.Progress.Status);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                Status,
                CancellationRequested,
                LeaseOwner,
                LeaseExpiresAt,
                JSON_VALUE(Payload, N'$.status'),
                JSON_VALUE(Payload, N'$.runStatus'),
                JSON_VALUE(Payload, N'$.cancellationRequested'),
                TRY_CONVERT(bigint, JSON_VALUE(Payload, N'$.lastEventSequence')),
                (SELECT COUNT_BIG(*) FROM agent.AgentJobCancellationRequests AS request
                 WHERE request.JobId = job.JobId),
                (SELECT COUNT_BIG(*) FROM agent.AgentJobEvents AS event
                 WHERE event.JobId = job.JobId
                   AND event.Sequence = TRY_CONVERT(bigint, JSON_VALUE(job.Payload, N'$.lastEventSequence'))
                   AND JSON_VALUE(event.Payload, N'$.progress.eventType') = N'job.cancelled'
                   AND TRY_CONVERT(datetimeoffset(7), JSON_VALUE(event.Payload, N'$.progress.timestamp')) = event.CreatedAt)
            FROM agent.AgentJobs AS job
            WHERE JobId = @JobId;
            """;
        command.Parameters.AddWithValue("@JobId", terminal.Job.JobId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((byte)AgentJobStatus.Cancelled, reader.GetByte(0));
        Assert.True(reader.GetBoolean(1));
        Assert.True(reader.IsDBNull(2));
        Assert.True(reader.IsDBNull(3));
        Assert.Equal("Cancelled", reader.GetString(4));
        Assert.Equal("Cancelled", reader.GetString(5));
        Assert.Equal("true", reader.GetString(6));
        Assert.Equal(terminal.Job.LastEventSequence, reader.GetInt64(7));
        Assert.Equal(1, reader.GetInt64(8));
        Assert.Equal(1, reader.GetInt64(9));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_FreshTakeoverFenceSettlesEarlierRequestReceipt()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-takeover");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));
        await ExecuteAsync(
            fixture.ConnectionString,
            $"UPDATE agent.AgentJobs SET LeaseExpiresAt = DATEADD(MILLISECOND, -1, SYSUTCDATETIME()) WHERE JobId = '{jobId:D}';");

        var takeover = Assert.IsType<AgentJobLease>(await fixture.JobStore.TryClaimNextAsync(
            "approval-worker-2",
            TimeSpan.FromMinutes(5),
            CancellationToken.None));
        Assert.True(takeover.FencingToken > fixture.JobLease.FencingToken);
        Assert.True(takeover.Snapshot.Job.CancellationRequested);
        var terminal = CreateRunningCancellationAcknowledgement(takeover.Snapshot);

        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            terminal,
            takeover.LeaseOwner,
            takeover.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            jobId,
            CancellationToken.None));
        Assert.Equal(AgentJobStatus.Cancelled, persisted.Job.Status);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.Null(persisted.Job.Result);
        Assert.Equal("job.cancelled", persisted.Events[^1].Progress.EventType);
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT CASE WHEN LeaseOwner IS NULL THEN 1 ELSE 0 END FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", System.Data.SqlDbType.UniqueIdentifier) { Value = jobId }));
        Assert.Equal(fixture.JobLease.LeaseOwner, await ScalarAsync<string>(
            fixture.ConnectionString,
            "SELECT LeaseOwner FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", System.Data.SqlDbType.UniqueIdentifier) { Value = jobId }));
        Assert.Equal(fixture.JobLease.FencingToken, await ScalarAsync<long>(
            fixture.ConnectionString,
            "SELECT FencingToken FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", System.Data.SqlDbType.UniqueIdentifier) { Value = jobId }));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_LateRequestAfterCancelledFinalizationSnapshotNormalizesAndSettles()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-late-finalization");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        var runId = fixture.JournalLease.RunId;
        var intermediate = fixture.JobLease.Snapshot;
        intermediate.Job.Status = AgentJobStatus.Running;
        intermediate.Job.RunStatus = AgentRunStatus.Integrating;
        intermediate.Job.WaitState = null;
        intermediate.Job.CompletedAt = null;
        intermediate.Job.FailureReason = null;
        intermediate.Job.CancellationRequested = false;
        intermediate.Job.Result = new AgentRunResult
        {
            RunId = runId,
            ConversationId = Guid.NewGuid(),
            Status = AgentRunStatus.Cancelled,
            FailureReason = "Orchestrator observed cancellation before the durable request arrived.",
            CompletedAt = DateTimeOffset.UtcNow
        };
        intermediate.Job.CurrentMessage =
            "Orchestrator 已完成；正在执行可恢复的工作区清理并提交 RunAttempt 终态。";
        var finalizationSequence = ++intermediate.Job.LastEventSequence;
        intermediate.Events.Add(new AgentJobEvent
        {
            JobId = jobId,
            Sequence = finalizationSequence,
            Progress = new AgentRunProgress
            {
                RunId = runId,
                Status = AgentRunStatus.Integrating,
                EventType = "job.run-finalization-started",
                Message = intermediate.Job.CurrentMessage,
                Timestamp = DateTimeOffset.UtcNow
            }
        });

        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            intermediate,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: false,
            CancellationToken.None));
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));

        var afterRequest = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            jobId,
            CancellationToken.None));
        Assert.True(afterRequest.Job.CancellationRequested);
        Assert.Equal(AgentJobStatus.Running, afterRequest.Job.Status);
        Assert.Equal(AgentRunStatus.Integrating, afterRequest.Job.RunStatus);
        Assert.Equal(AgentRunStatus.Cancelled, Assert.IsType<AgentRunResult>(afterRequest.Job.Result).Status);
        var terminal = CreateRunningCancellationAcknowledgement(afterRequest);

        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));
        Assert.False(await fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            jobId,
            CancellationToken.None));
        Assert.Equal(AgentJobStatus.Cancelled, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Cancelled, persisted.Job.RunStatus);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.Null(persisted.Job.Result);
        Assert.Null(persisted.Job.WaitState);
        Assert.Equal(1, await ScalarAsync<int>(
            fixture.ConnectionString,
            "SELECT CASE WHEN LeaseOwner IS NULL THEN 1 ELSE 0 END FROM agent.AgentJobs WHERE JobId = @JobId;",
            new SqlParameter("@JobId", System.Data.SqlDbType.UniqueIdentifier) { Value = jobId }));
        Assert.Equal(1L, await ScalarAsync<long>(
            fixture.ConnectionString,
            "SELECT COUNT_BIG(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", System.Data.SqlDbType.UniqueIdentifier) { Value = jobId }));
        Assert.Single(persisted.Events, item => item.Progress.EventType == "job.run-finalization-started");
        Assert.Single(persisted.Events, item => item.Progress.EventType == "job.cancelled");
        Assert.DoesNotContain(persisted.Events, item => item.Progress.EventType == "job.completed");
        Assert.Equal("job.cancelled", persisted.Events[^1].Progress.EventType);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_MismatchedFinalizationLineageDoesNotNormalizeOrSettle()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-mismatched-finalization");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));

        var resultRunId = fixture.JournalLease.RunId;
        var eventRunId = Guid.NewGuid();
        var intermediate = fixture.JobLease.Snapshot;
        intermediate.Job.Status = AgentJobStatus.Running;
        intermediate.Job.RunStatus = AgentRunStatus.Integrating;
        intermediate.Job.WaitState = null;
        intermediate.Job.CompletedAt = null;
        intermediate.Job.FailureReason = null;
        intermediate.Job.CancellationRequested = false;
        intermediate.Job.Result = new AgentRunResult
        {
            RunId = resultRunId,
            ConversationId = Guid.NewGuid(),
            Status = AgentRunStatus.Cancelled,
            FailureReason = "The result must not be normalized against an unrelated event lineage.",
            CompletedAt = DateTimeOffset.UtcNow
        };
        intermediate.Job.CurrentMessage = "正在验证取消终态只能接管精确匹配的恢复链。";
        var finalizationSequence = ++intermediate.Job.LastEventSequence;
        intermediate.Events.Add(new AgentJobEvent
        {
            JobId = jobId,
            Sequence = finalizationSequence,
            Progress = new AgentRunProgress
            {
                RunId = eventRunId,
                Status = AgentRunStatus.Integrating,
                EventType = "job.run-finalization-started",
                Message = intermediate.Job.CurrentMessage,
                Timestamp = DateTimeOffset.UtcNow
            }
        });

        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            intermediate,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: false,
            CancellationToken.None));
        var beforeTerminal = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            jobId,
            CancellationToken.None));
        Assert.True(beforeTerminal.Job.CancellationRequested);
        Assert.Equal(AgentRunStatus.Cancelled, Assert.IsType<AgentRunResult>(beforeTerminal.Job.Result).Status);
        var terminal = CreateRunningCancellationAcknowledgement(beforeTerminal);

        var exception = await Assert.ThrowsAsync<SqlException>(() => fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        Assert.Equal(51276, exception.Number);
        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            jobId,
            CancellationToken.None));
        Assert.Equal(AgentJobStatus.Running, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Integrating, persisted.Job.RunStatus);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.Equal(AgentRunStatus.Cancelled, Assert.IsType<AgentRunResult>(persisted.Job.Result).Status);
        Assert.Equal(finalizationSequence, persisted.Job.LastEventSequence);
        Assert.Single(persisted.Events, item => item.Progress.EventType == "job.run-finalization-started");
        Assert.DoesNotContain(persisted.Events, item => item.Progress.EventType == "job.cancelled");
        Assert.Equal(1L, await ScalarAsync<long>(
            fixture.ConnectionString,
            "SELECT COUNT_BIG(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", System.Data.SqlDbType.UniqueIdentifier) { Value = jobId }));
    }
    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_RequestRejectsSucceededFinalizationSnapshotWithoutMutation()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-invalid-finalization-result");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        var runId = fixture.JournalLease.RunId;
        var intermediate = fixture.JobLease.Snapshot;
        intermediate.Job.Status = AgentJobStatus.Running;
        intermediate.Job.RunStatus = AgentRunStatus.Integrating;
        intermediate.Job.WaitState = null;
        intermediate.Job.CompletedAt = null;
        intermediate.Job.FailureReason = null;
        intermediate.Job.CancellationRequested = false;
        intermediate.Job.Result = new AgentRunResult
        {
            RunId = runId,
            ConversationId = Guid.NewGuid(),
            Status = AgentRunStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow
        };
        intermediate.Job.CurrentMessage = "正在提交一个不可被取消请求接管的成功终态。";
        var finalizationSequence = ++intermediate.Job.LastEventSequence;
        intermediate.Events.Add(new AgentJobEvent
        {
            JobId = jobId,
            Sequence = finalizationSequence,
            Progress = new AgentRunProgress
            {
                RunId = runId,
                Status = AgentRunStatus.Integrating,
                EventType = "job.run-finalization-started",
                Message = intermediate.Job.CurrentMessage,
                Timestamp = DateTimeOffset.UtcNow
            }
        });

        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            intermediate,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: false,
            CancellationToken.None));

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));

        Assert.Equal(51271, exception.Number);
        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            jobId,
            CancellationToken.None));
        Assert.Equal(AgentJobStatus.Running, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Integrating, persisted.Job.RunStatus);
        Assert.False(persisted.Job.CancellationRequested);
        Assert.Equal(AgentRunStatus.Succeeded, Assert.IsType<AgentRunResult>(persisted.Job.Result).Status);
        Assert.Equal(finalizationSequence, persisted.Job.LastEventSequence);
        Assert.Single(persisted.Events, item => item.Progress.EventType == "job.run-finalization-started");
        Assert.Equal(0L, await ScalarAsync<long>(
            fixture.ConnectionString,
            "SELECT COUNT_BIG(*) FROM agent.AgentJobCancellationRequests WHERE JobId = @JobId;",
            new SqlParameter("@JobId", System.Data.SqlDbType.UniqueIdentifier) { Value = jobId }));
    }
    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_MissingRequestReceiptRollsBackTerminalSave()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-missing-receipt");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));
        await ExecuteAsync(
            fixture.ConnectionString,
            $"DELETE FROM agent.AgentJobCancellationRequests WHERE JobId = '{jobId:D}';");
        var terminal = CreateRunningCancellationAcknowledgement(fixture.JobLease.Snapshot);

        var exception = await Assert.ThrowsAsync<SqlException>(() => fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        Assert.Equal(51274, exception.Number);
        await AssertRunningCancellationStateUnchangedAsync(fixture, expectedEventCount: 1);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_CorruptRequestFingerprintRollsBackTerminalSave()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-corrupt-fingerprint");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));
        await ExecuteAsync(
            fixture.ConnectionString,
            $"""
            UPDATE agent.AgentJobCancellationRequests
            SET RequestFingerprintSha256 = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
            WHERE JobId = '{jobId:D}';
            """);
        var terminal = CreateRunningCancellationAcknowledgement(fixture.JobLease.Snapshot);

        var exception = await Assert.ThrowsAsync<SqlException>(() => fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        Assert.Equal(51274, exception.Number);
        await AssertRunningCancellationStateUnchangedAsync(fixture, expectedEventCount: 1);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_TerminalEventBeforeRequestRollsBackTerminalSave()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-early-event");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));
        var requestedAt = await ReadCancellationRequestedAtAsync(fixture.ConnectionString, jobId);
        var terminal = CreateRunningCancellationAcknowledgement(
            fixture.JobLease.Snapshot,
            requestedAt.AddTicks(-1));

        var exception = await Assert.ThrowsAsync<SqlException>(() => fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        Assert.Equal(51276, exception.Number);
        await AssertRunningCancellationStateUnchangedAsync(fixture, expectedEventCount: 1);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_StaleFenceReturnsLeaseLostWithoutTerminalState()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-stale-fence");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));
        var terminal = CreateRunningCancellationAcknowledgement(fixture.JobLease.Snapshot);

        Assert.False(await fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken + 1,
            releaseLease: true,
            CancellationToken.None));

        await AssertRunningCancellationStateUnchangedAsync(fixture, expectedEventCount: 1);
    }

    [SqlServerConfiguredFact]
    public async Task LeasedSave_AfterCancellationRequestPreservesPayloadFlagAndBlocksNonCancelledTerminal()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-stale-payload");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));

        var progress = fixture.JobLease.Snapshot;
        progress.Job.RunStatus = AgentRunStatus.Developing;
        progress.Job.CurrentMessage = "仍在收敛取消请求。";
        progress.Job.CancellationRequested = false;
        var progressSequence = ++progress.Job.LastEventSequence;
        progress.Events.Add(new AgentJobEvent
        {
            JobId = jobId,
            Sequence = progressSequence,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.Developing,
                EventType = "job.progress",
                Message = progress.Job.CurrentMessage
            }
        });

        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            progress,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: false,
            CancellationToken.None));
        var afterProgress = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            jobId,
            CancellationToken.None));
        Assert.True(afterProgress.Job.CancellationRequested);
        Assert.Equal(AgentJobStatus.Running, afterProgress.Job.Status);

        afterProgress.Job.Status = AgentJobStatus.Succeeded;
        afterProgress.Job.RunStatus = AgentRunStatus.Succeeded;
        afterProgress.Job.CompletedAt = DateTimeOffset.UtcNow;
        afterProgress.Job.CurrentMessage = "不应越过已经接受的取消请求。";
        var terminalSequence = ++afterProgress.Job.LastEventSequence;
        afterProgress.Events.Add(new AgentJobEvent
        {
            JobId = jobId,
            Sequence = terminalSequence,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.Succeeded,
                EventType = "job.completed",
                Message = afterProgress.Job.CurrentMessage
            }
        });

        Assert.False(await fixture.JobStore.SaveLeasedAsync(
            afterProgress,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            jobId,
            CancellationToken.None));
        Assert.Equal(AgentJobStatus.Running, persisted.Job.Status);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.Equal(progressSequence, persisted.Job.LastEventSequence);
        Assert.DoesNotContain(persisted.Events, item => item.Progress.EventType == "job.completed");
    }

    [SqlServerConfiguredFact]
    public async Task CancellationAcknowledgement_RuntimeCanExecuteWithoutReceiptReadButOperatorCannot()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-ack-role-boundary");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        Assert.True(await fixture.JobStore.RequestCancellationAsync(jobId, CancellationToken.None));
        var suffix = Guid.NewGuid().ToString("N");
        var runtimeUser = "cancel_ack_runtime_" + suffix;
        var operatorUser = "cancel_ack_operator_" + suffix;
        await ExecuteAsync(
            fixture.ConnectionString,
            $"""
            CREATE USER [{runtimeUser}] WITHOUT LOGIN;
            ALTER ROLE coding_agent_runtime ADD MEMBER [{runtimeUser}];
            CREATE USER [{operatorUser}] WITHOUT LOGIN;
            ALTER ROLE coding_agent_command_approval_operator ADD MEMBER [{operatorUser}];
            """);

        var runtimeStatement = $"""
            BEGIN TRANSACTION;
            DECLARE @TerminalAt datetimeoffset(7) = SYSUTCDATETIME();
            EXEC agent.AssertAgentJobCancellationAcknowledgement
                @JobId = '{jobId:D}',
                @LeaseOwner = N'{fixture.JobLease.LeaseOwner.Replace("'", "''", StringComparison.Ordinal)}',
                @FencingToken = {fixture.JobLease.FencingToken},
                @TerminalEventSequence = {fixture.JobLease.Snapshot.Job.LastEventSequence + 1},
                @TerminalEventCreatedAt = @TerminalAt;
            ROLLBACK TRANSACTION;
            """;
        var operatorStatement = $"""
            DECLARE @TerminalAt datetimeoffset(7) = SYSUTCDATETIME();
            EXEC agent.AssertAgentJobCancellationAcknowledgement
                @JobId = '{jobId:D}',
                @LeaseOwner = N'{fixture.JobLease.LeaseOwner.Replace("'", "''", StringComparison.Ordinal)}',
                @FencingToken = {fixture.JobLease.FencingToken},
                @TerminalEventSequence = {fixture.JobLease.Snapshot.Job.LastEventSequence + 1},
                @TerminalEventCreatedAt = @TerminalAt;
            """;

        Assert.Equal(-1, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            runtimeStatement));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            runtimeUser,
            "SELECT COUNT_BIG(*) FROM agent.AgentJobCancellationRequests;"));
        Assert.Equal(229, await ExecuteAsUserErrorNumberAsync(
            fixture.ConnectionString,
            operatorUser,
            operatorStatement));
    }

    private static AgentJobSnapshot CreateRunningCancellationAcknowledgement(
        AgentJobSnapshot snapshot,
        DateTimeOffset? terminalAt = null)
    {
        var completedAt = terminalAt ?? DateTimeOffset.UtcNow;
        snapshot.Job.Status = AgentJobStatus.Cancelled;
        snapshot.Job.RunStatus = AgentRunStatus.Cancelled;
        snapshot.Job.WaitState = null;
        snapshot.Job.CompletedAt = completedAt;
        snapshot.Job.Result = null;
        snapshot.Job.FailureReason = "后台任务已取消。";
        snapshot.Job.CurrentMessage = snapshot.Job.FailureReason;
        snapshot.Job.CancellationRequested = true;
        var sequence = ++snapshot.Job.LastEventSequence;
        snapshot.Events.Add(new AgentJobEvent
        {
            JobId = snapshot.Job.JobId,
            Sequence = sequence,
            Progress = new AgentRunProgress
            {
                Status = AgentRunStatus.Cancelled,
                EventType = "job.cancelled",
                Message = snapshot.Job.CurrentMessage,
                Timestamp = completedAt
            }
        });
        return snapshot;
    }

    private static async Task<DateTimeOffset> ReadCancellationRequestedAtAsync(
        string connectionString,
        Guid jobId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT RequestedAt
            FROM agent.AgentJobCancellationRequests
            WHERE JobId = @JobId;
            """;
        command.Parameters.AddWithValue("@JobId", jobId);
        return Assert.IsType<DateTimeOffset>(await command.ExecuteScalarAsync());
    }

    private static async Task AssertRunningCancellationStateUnchangedAsync(
        Fixture fixture,
        int expectedEventCount)
    {
        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            fixture.JobLease.Snapshot.Job.JobId,
            CancellationToken.None));
        Assert.Equal(AgentJobStatus.Running, persisted.Job.Status);
        Assert.True(persisted.Job.CancellationRequested);
        Assert.Equal(expectedEventCount, persisted.Events.Count);
        Assert.DoesNotContain(persisted.Events, item => item.Progress.EventType == "job.cancelled");
    }
}
