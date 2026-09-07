using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerAgentJobCommandApprovalSuspensionTests
{
    [SqlServerConfiguredTheory]
    [InlineData(AgentJobStatus.Succeeded, AgentRunStatus.Succeeded, "job.completed")]
    [InlineData(AgentJobStatus.Failed, AgentRunStatus.Failed, "job.failed")]
    [InlineData(AgentJobStatus.Failed, AgentRunStatus.TimedOut, "job.completed")]
    [InlineData(AgentJobStatus.Failed, AgentRunStatus.MaxIterationsExceeded, "job.run-attempt-reconciled")]
    [InlineData(AgentJobStatus.Cancelled, AgentRunStatus.Cancelled, "approval.rejected")]
    [InlineData(AgentJobStatus.Cancelled, AgentRunStatus.Cancelled, "job.completed")]
    public async Task CancellationProcedure_ValidTerminalReplayReturnsAuthoritativeNoOp(
        AgentJobStatus jobStatus,
        AgentRunStatus runStatus,
        string eventType)
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync($"terminal-replay-{jobStatus}-{runStatus}-{eventType}");
        var terminal = CreateTerminalReplaySnapshot(
            fixture.JobLease.Snapshot,
            jobStatus,
            runStatus,
            eventType);
        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));
        var before = await ReadTerminalReplaySignatureAsync(fixture.ConnectionString, terminal.Job.JobId);

        Assert.False(await fixture.JobStore.RequestCancellationAsync(
            terminal.Job.JobId,
            CancellationToken.None));

        var after = await ReadTerminalReplaySignatureAsync(fixture.ConnectionString, terminal.Job.JobId);
        Assert.Equal(before, after);
        var persisted = Assert.IsType<AgentJobSnapshot>(await fixture.JobStore.LoadJobAsync(
            terminal.Job.JobId,
            CancellationToken.None));
        Assert.Equal(jobStatus, persisted.Job.Status);
        Assert.Equal(runStatus, persisted.Job.RunStatus);
        Assert.False(persisted.Job.CancellationRequested);
        Assert.Null(persisted.Job.WaitState);
        Assert.NotNull(persisted.Job.CompletedAt);
        Assert.NotNull(persisted.Job.Result);
        Assert.Equal(runStatus, persisted.Job.Result.Status);
        Assert.Equal(eventType, persisted.Events[^1].Progress.EventType);
    }

    [SqlServerConfiguredTheory]
    [InlineData("payload-status")]
    [InlineData("payload-run-status")]
    [InlineData("payload-event-sequence")]
    [InlineData("event-envelope-sequence")]
    [InlineData("event-before-completion")]
    [InlineData("event-type")]
    [InlineData("result-status")]
    [InlineData("terminal-lease")]
    public async Task CancellationProcedure_CorruptTerminalReplayFailsClosed(string corruption)
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("terminal-replay-corrupt-" + corruption);
        var terminal = CreateTerminalReplaySnapshot(
            fixture.JobLease.Snapshot,
            AgentJobStatus.Succeeded,
            AgentRunStatus.Succeeded,
            "job.completed");
        Assert.True(await fixture.JobStore.SaveLeasedAsync(
            terminal,
            fixture.JobLease.LeaseOwner,
            fixture.JobLease.FencingToken,
            releaseLease: true,
            CancellationToken.None));
        await CorruptTerminalReplayAsync(
            fixture.ConnectionString,
            terminal.Job.JobId,
            terminal.Job.LastEventSequence,
            corruption);

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            fixture.JobStore.RequestCancellationAsync(terminal.Job.JobId, CancellationToken.None));

        Assert.Equal(51277, exception.Number);
    }

    private static AgentJobSnapshot CreateTerminalReplaySnapshot(
        AgentJobSnapshot snapshot,
        AgentJobStatus jobStatus,
        AgentRunStatus runStatus,
        string eventType)
    {
        var completedAt = DateTimeOffset.UtcNow.AddMilliseconds(-10);
        var eventAt = DateTimeOffset.UtcNow;
        var failureReason = jobStatus == AgentJobStatus.Succeeded
            ? null
            : $"terminal {runStatus}";
        snapshot.Job.Status = jobStatus;
        snapshot.Job.RunStatus = runStatus;
        snapshot.Job.WaitState = null;
        snapshot.Job.CompletedAt = completedAt;
        snapshot.Job.FailureReason = failureReason;
        snapshot.Job.CurrentMessage = failureReason ?? "terminal succeeded";
        snapshot.Job.CancellationRequested = false;
        snapshot.Job.Result = new AgentRunResult
        {
            RunId = Guid.NewGuid(),
            ConversationId = snapshot.Job.Request.ConversationId ?? Guid.Empty,
            Status = runStatus,
            FailureReason = failureReason,
            CompletedAt = completedAt
        };
        var sequence = ++snapshot.Job.LastEventSequence;
        snapshot.Events.Add(new AgentJobEvent
        {
            JobId = snapshot.Job.JobId,
            Sequence = sequence,
            Progress = new AgentRunProgress
            {
                RunId = snapshot.Job.Result.RunId,
                Status = runStatus,
                EventType = eventType,
                Message = snapshot.Job.CurrentMessage,
                Approved = eventType switch
                {
                    "approval.approved" => true,
                    "approval.rejected" => false,
                    _ => null
                },
                Timestamp = eventAt
            }
        });
        return snapshot;
    }

    private static async Task CorruptTerminalReplayAsync(
        string connectionString,
        Guid jobId,
        long finalSequence,
        string corruption)
    {
        var escapedJobId = jobId.ToString("D");
        var sql = corruption switch
        {
            "payload-status" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(Payload, N'$.status', N'Failed')
                WHERE JobId = '{escapedJobId}';
                """,
            "payload-run-status" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(Payload, N'$.runStatus', N'Failed')
                WHERE JobId = '{escapedJobId}';
                """,
            "payload-event-sequence" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(
                    Payload,
                    N'$.lastEventSequence',
                    TRY_CONVERT(bigint, JSON_VALUE(Payload, N'$.lastEventSequence')) + 1)
                WHERE JobId = '{escapedJobId}';
                """,
            "event-envelope-sequence" => $"""
                UPDATE agent.AgentJobEvents
                SET Payload = JSON_MODIFY(Payload, N'$.sequence', Sequence + 1)
                WHERE JobId = '{escapedJobId}' AND Sequence = {finalSequence};
                """,
            "event-before-completion" => $"""
                UPDATE jobEvent
                SET
                    jobEvent.CreatedAt = DATEADD(
                        SECOND,
                        -1,
                        TRY_CONVERT(datetimeoffset(7), JSON_VALUE(job.Payload, N'$.completedAt'))),
                    jobEvent.Payload = JSON_MODIFY(
                        jobEvent.Payload,
                        N'$.progress.timestamp',
                        CONVERT(
                            nvarchar(48),
                            DATEADD(
                                SECOND,
                                -1,
                                TRY_CONVERT(datetimeoffset(7), JSON_VALUE(job.Payload, N'$.completedAt'))),
                            127))
                FROM agent.AgentJobEvents AS jobEvent
                INNER JOIN agent.AgentJobs AS job ON job.JobId = jobEvent.JobId
                WHERE jobEvent.JobId = '{escapedJobId}' AND jobEvent.Sequence = {finalSequence};
                """,
            "event-type" => $"""
                UPDATE agent.AgentJobEvents
                SET Payload = JSON_MODIFY(Payload, N'$.progress.eventType', N'job.queued')
                WHERE JobId = '{escapedJobId}' AND Sequence = {finalSequence};
                """,
            "result-status" => $"""
                UPDATE agent.AgentJobs
                SET Payload = JSON_MODIFY(Payload, N'$.result.status', N'Failed')
                WHERE JobId = '{escapedJobId}';
                """,
            "terminal-lease" => $"""
                UPDATE agent.AgentJobs
                SET LeaseOwner = N'corrupt-terminal-owner',
                    LeaseExpiresAt = DATEADD(MINUTE, 5, SYSUTCDATETIME())
                WHERE JobId = '{escapedJobId}';
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(corruption), corruption, null)
        };
        await ExecuteAsync(connectionString, sql);
    }

    private static async Task<TerminalReplaySignature> ReadTerminalReplaySignatureAsync(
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
                (SELECT COUNT_BIG(*) FROM agent.AgentJobEvents AS event WHERE event.JobId = job.JobId),
                (SELECT COUNT_BIG(*) FROM agent.AgentJobCancellationRequests AS request WHERE request.JobId = job.JobId)
            FROM agent.AgentJobs AS job
            WHERE job.JobId = @JobId;
            """;
        command.Parameters.AddWithValue("@JobId", jobId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new TerminalReplaySignature(
            reader.GetByte(0),
            reader.GetString(1),
            reader.GetDateTimeOffset(2),
            reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetDateTimeOffset(5),
            reader.GetInt64(6),
            reader.GetInt64(7));
    }

    private sealed record TerminalReplaySignature(
        byte Status,
        string Payload,
        DateTimeOffset UpdatedAt,
        bool CancellationRequested,
        string? LeaseOwner,
        DateTimeOffset? LeaseExpiresAt,
        long EventCount,
        long CancellationRequestCount);
}
