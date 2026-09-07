using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerAgentJobCommandApprovalSuspensionTests
{
    [SqlServerConfiguredTheory]
    [InlineData(AgentJobStatus.ApprovalIntegrating, false)]
    [InlineData(AgentJobStatus.ApprovalIntegrating, true)]
    [InlineData(AgentJobStatus.Rejecting, false)]
    [InlineData(AgentJobStatus.Rejecting, true)]
    public async Task DecisionCancellationConflict_ValidActiveDecisionReturnsExplicitConflictWithoutMutation(
        AgentJobStatus decisionStatus,
        bool claimLease)
    {
        database.RequireAvailable();
        var fixture = await CreateActiveDecisionCancellationFixtureAsync(decisionStatus, claimLease);
        var before = await ReadActiveDecisionCancellationSignatureAsync(
            fixture.ConnectionString,
            fixture.JobId);

        var exception = await Assert.ThrowsAsync<AgentJobCancellationConflictException>(() =>
            fixture.Store.RequestCancellationAsync(fixture.JobId, CancellationToken.None));

        Assert.Equal(fixture.JobId, exception.JobId);
        Assert.Equal(51278, Assert.IsType<SqlException>(exception.InnerException).Number);
        var after = await ReadActiveDecisionCancellationSignatureAsync(
            fixture.ConnectionString,
            fixture.JobId);
        Assert.Equal(before, after);
        Assert.Equal(0, after.CancellationRequestCount);
        Assert.Equal(claimLease, after.LeaseOwner is not null);

        var persisted = Assert.IsType<AgentJobSnapshot>(
            await fixture.Store.LoadJobAsync(fixture.JobId, CancellationToken.None));
        Assert.Equal(decisionStatus, persisted.Job.Status);
        Assert.Equal(AgentRunStatus.Integrating, persisted.Job.RunStatus);
        Assert.False(persisted.Job.CancellationRequested);
        Assert.Null(persisted.Job.WaitState);
        Assert.Null(persisted.Job.CompletedAt);
        Assert.Null(persisted.Job.FailureReason);
        Assert.NotNull(persisted.Job.Result?.Approval?.DecisionOperationId);
        Assert.NotNull(persisted.Job.Result?.Approval?.DecisionStartedAt);
        Assert.Equal(persisted.Job.LastEventSequence, persisted.Events[^1].Sequence);
    }

    [SqlServerConfiguredTheory]
    [InlineData("payload-status")]
    [InlineData("payload-run-status")]
    [InlineData("decision-operation-id")]
    [InlineData("payload-event-sequence")]
    [InlineData("event-envelope-sequence")]
    [InlineData("event-envelope-job-id")]
    [InlineData("lease-pair")]
    public async Task DecisionCancellationConflict_CorruptActiveDecisionFailsClosedWithoutMutation(
        string corruption)
    {
        database.RequireAvailable();
        var fixture = await CreateActiveDecisionCancellationFixtureAsync(
            AgentJobStatus.ApprovalIntegrating,
            claimLease: false);
        await CorruptActiveDecisionCancellationFixtureAsync(fixture, corruption);
        var before = await ReadActiveDecisionCancellationSignatureAsync(
            fixture.ConnectionString,
            fixture.JobId);

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            fixture.Store.RequestCancellationAsync(fixture.JobId, CancellationToken.None));

        Assert.Equal(51279, exception.Number);
        var after = await ReadActiveDecisionCancellationSignatureAsync(
            fixture.ConnectionString,
            fixture.JobId);
        Assert.Equal(before, after);
        Assert.False(after.CancellationRequested);
        Assert.Equal(0, after.CancellationRequestCount);
    }

    private async Task<ActiveDecisionCancellationFixture> CreateActiveDecisionCancellationFixtureAsync(
        AgentJobStatus decisionStatus,
        bool claimLease)
    {
        if (decisionStatus is not (AgentJobStatus.ApprovalIntegrating or AgentJobStatus.Rejecting))
            throw new ArgumentOutOfRangeException(nameof(decisionStatus), decisionStatus, null);

        var baseFixture = await CreateFixtureAsync($"decision-cancellation-{decisionStatus}-{claimLease}");
        var snapshot = baseFixture.JobLease.Snapshot;
        var runId = baseFixture.JournalLease.RunId;
        var approval = new ApprovalCheckpoint
        {
            RepositoryRoot = Path.GetTempPath(),
            SourcePath = Path.GetTempPath(),
            WorktreePath = Path.Combine(
                Path.GetTempPath(),
                "coding-agent-decision-cancellation",
                snapshot.Job.JobId.ToString("N")),
            TemporaryBranch = "coding-agent/decision-cancellation",
            BaseHeadSha = new string('a', 40),
            SourceStatus = "clean",
            CommitSha = new string('c', 40),
            IntegrationMode = ApprovalIntegrationMode.CherryPick
        };
        snapshot.Job.Status = AgentJobStatus.AwaitingApproval;
        snapshot.Job.RunStatus = AgentRunStatus.AwaitingApproval;
        snapshot.Job.WaitState = null;
        snapshot.Job.CurrentMessage = "Awaiting source integration approval.";
        snapshot.Job.Result = new AgentRunResult
        {
            RunId = runId,
            ConversationId = snapshot.Job.Request.ConversationId ?? Guid.Empty,
            Status = AgentRunStatus.AwaitingApproval,
            CommitSha = approval.CommitSha,
            Approval = approval
        };
        snapshot.Job.FailureReason = null;
        snapshot.Job.CompletedAt = null;
        snapshot.Job.CancellationRequested = false;
        AppendActiveDecisionCancellationEvent(
            snapshot,
            AgentRunStatus.AwaitingApproval,
            "approval.requested",
            snapshot.Job.CurrentMessage,
            approved: null);
        Assert.True(await baseFixture.JobStore.SaveLeasedAsync(
            snapshot,
            baseFixture.JobLease.LeaseOwner,
            baseFixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));

        var decisionStartedAt = DateTimeOffset.UtcNow;
        approval.DecisionOperationId = Guid.NewGuid();
        approval.DecisionStartedAt = decisionStartedAt;
        approval.DecisionJournalVersion = 1;
        approval.DecisionExecutionStartedAt = null;
        approval.DecisionPhase = ApprovalDecisionPhase.Prepared;
        approval.Decision = null;
        approval.DecidedAt = null;
        snapshot.Job.Status = decisionStatus;
        snapshot.Job.RunStatus = AgentRunStatus.Integrating;
        snapshot.Job.WaitState = null;
        snapshot.Job.CurrentMessage = decisionStatus == AgentJobStatus.ApprovalIntegrating
            ? "Approval integration intent persisted."
            : "Approval rejection intent persisted.";
        snapshot.Job.Result.Status = AgentRunStatus.Integrating;
        snapshot.Job.CancellationRequested = false;
        AppendActiveDecisionCancellationEvent(
            snapshot,
            AgentRunStatus.Integrating,
            decisionStatus == AgentJobStatus.ApprovalIntegrating
                ? "approval.integration.started"
                : "approval.rejection.started",
            snapshot.Job.CurrentMessage,
            approved: decisionStatus == AgentJobStatus.ApprovalIntegrating);
        Assert.True(await baseFixture.JobStore.TrySubmitDecisionAsync(snapshot, CancellationToken.None));

        AgentJobLease? activeLease = null;
        if (claimLease)
        {
            activeLease = Assert.IsType<AgentJobLease>(await baseFixture.JobStore.TryClaimDecisionAsync(
                snapshot.Job.JobId,
                $"decision-cancellation-worker-{decisionStatus}",
                TimeSpan.FromMinutes(5),
                CancellationToken.None));
        }

        return new ActiveDecisionCancellationFixture(
            baseFixture.ConnectionString,
            baseFixture.JobStore,
            snapshot.Job.JobId,
            snapshot.Job.LastEventSequence,
            activeLease);
    }

    private static void AppendActiveDecisionCancellationEvent(
        AgentJobSnapshot snapshot,
        AgentRunStatus status,
        string eventType,
        string message,
        bool? approved)
    {
        var sequence = ++snapshot.Job.LastEventSequence;
        snapshot.Events.Add(new AgentJobEvent
        {
            JobId = snapshot.Job.JobId,
            Sequence = sequence,
            Progress = new AgentRunProgress
            {
                RunId = snapshot.Job.Result?.RunId,
                Status = status,
                EventType = eventType,
                Message = message,
                Approved = approved,
                Timestamp = DateTimeOffset.UtcNow
            }
        });
    }

    private static async Task CorruptActiveDecisionCancellationFixtureAsync(
        ActiveDecisionCancellationFixture fixture,
        string corruption)
    {
        var jobId = fixture.JobId.ToString("D");
        var replacementJobId = Guid.NewGuid().ToString("D");
        var sql = corruption switch
        {
            "payload-status" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(Payload, N'$.status', N'Rejecting')
                WHERE JobId = '{jobId}';
                """,
            "payload-run-status" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(Payload, N'$.runStatus', N'Running')
                WHERE JobId = '{jobId}';
                """,
            "decision-operation-id" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(Payload, N'$.result.approval.decisionOperationId', NULL)
                WHERE JobId = '{jobId}';
                """,
            "payload-event-sequence" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(
                    Payload,
                    N'$.lastEventSequence',
                    TRY_CONVERT(bigint, JSON_VALUE(Payload, N'$.lastEventSequence')) + 1)
                WHERE JobId = '{jobId}';
                """,
            "event-envelope-sequence" => $"""
                UPDATE agent.AgentJobEvents
                SET Payload = JSON_MODIFY(Payload, N'$.sequence', Sequence + 1)
                WHERE JobId = '{jobId}' AND Sequence = {fixture.FinalSequence};
                """,
            "event-envelope-job-id" => $"""
                UPDATE agent.AgentJobEvents
                SET Payload = JSON_MODIFY(Payload, N'$.jobId', N'{replacementJobId}')
                WHERE JobId = '{jobId}' AND Sequence = {fixture.FinalSequence};
                """,
            "lease-pair" => $"""
                ALTER TABLE agent.AgentJobs NOCHECK CONSTRAINT CK_AgentJobs_LeasePair;
                UPDATE agent.AgentJobs
                SET LeaseOwner = N'corrupt-active-decision-owner', LeaseExpiresAt = NULL
                WHERE JobId = '{jobId}';
                ALTER TABLE agent.AgentJobs CHECK CONSTRAINT CK_AgentJobs_LeasePair;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(corruption), corruption, null)
        };
        await ExecuteAsync(fixture.ConnectionString, sql);
    }

    private static async Task<ActiveDecisionCancellationSignature> ReadActiveDecisionCancellationSignatureAsync(
        string connectionString,
        Guid jobId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                job.Status,
                job.Payload,
                job.UpdatedAt,
                job.CancellationRequested,
                job.LeaseOwner,
                job.LeaseExpiresAt,
                job.FencingToken,
                (SELECT COUNT_BIG(*) FROM agent.AgentJobEvents AS event WHERE event.JobId = job.JobId),
                (SELECT TOP (1) event.Payload
                 FROM agent.AgentJobEvents AS event
                 WHERE event.JobId = job.JobId
                 ORDER BY event.Sequence DESC),
                (SELECT COUNT_BIG(*)
                 FROM agent.AgentJobCancellationRequests AS request
                 WHERE request.JobId = job.JobId)
            FROM agent.AgentJobs AS job
            WHERE job.JobId = @JobId;
            """;
        command.Parameters.AddWithValue("@JobId", jobId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new ActiveDecisionCancellationSignature(
            reader.GetByte(0),
            reader.GetString(1),
            reader.GetDateTimeOffset(2),
            reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetDateTimeOffset(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetString(8),
            reader.GetInt64(9));
    }

    private sealed record ActiveDecisionCancellationFixture(
        string ConnectionString,
        SqlServerAgentJobStore Store,
        Guid JobId,
        long FinalSequence,
        AgentJobLease? ActiveLease);

    private sealed record ActiveDecisionCancellationSignature(
        byte Status,
        string Payload,
        DateTimeOffset UpdatedAt,
        bool CancellationRequested,
        string? LeaseOwner,
        DateTimeOffset? LeaseExpiresAt,
        long FencingToken,
        long EventCount,
        string FinalEventPayload,
        long CancellationRequestCount);
}
