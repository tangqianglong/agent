using CodingAgent.Api.Jobs;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerAgentJobCommandApprovalSuspensionTests
{
    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_QueuedAcceptanceReplaysExactlyWithoutDuplicateMutation()
    {
        database.RequireAvailable();
        var fixture = await CreateQueuedCancellationFixtureAsync("cancel-idempotency-queued");
        var idempotency = Idempotency('a', '1');

        var accepted = await fixture.Store.RequestCancellationAsync(
            fixture.JobId,
            idempotency,
            CancellationToken.None);
        var replay = await fixture.Store.RequestCancellationAsync(
            fixture.JobId,
            idempotency,
            CancellationToken.None);

        Assert.Equal(AgentJobCancellationDisposition.Accepted, accepted.Disposition);
        Assert.NotNull(accepted.RequestId);
        Assert.Equal(AgentJobStatus.Cancelled, accepted.JobStatus);
        Assert.Equal(AgentJobCancellationDisposition.ExactReplay, replay.Disposition);
        Assert.Equal(accepted.RequestId, replay.RequestId);
        Assert.Equal(AgentJobStatus.Cancelled, replay.JobStatus);
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationRequests",
            "JobId",
            fixture.JobId));
        Assert.Equal(2, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobEvents",
            "JobId",
            fixture.JobId));
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "JobId",
            fixture.JobId));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_SameKeyDifferentRequestFailsWithTypedConflict()
    {
        database.RequireAvailable();
        var fixture = await CreateQueuedCancellationFixtureAsync("cancel-idempotency-conflict");
        var first = Idempotency('b', '2');
        var conflicting = new AgentJobCancellationIdempotency(first.KeyHash, Hash('3'));
        Assert.Equal(
            AgentJobCancellationDisposition.Accepted,
            (await fixture.Store.RequestCancellationAsync(
                fixture.JobId,
                first,
                CancellationToken.None)).Disposition);

        var exception = await Assert.ThrowsAsync<AgentJobCancellationIdempotencyConflictException>(() =>
            fixture.Store.RequestCancellationAsync(
                fixture.JobId,
                conflicting,
                CancellationToken.None));

        Assert.Equal(fixture.JobId, exception.JobId);
        Assert.Equal(51280, Assert.IsType<SqlException>(exception.InnerException).Number);
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "JobId",
            fixture.JobId));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_DifferentKeysOnSameJobRecordTerminalReplayIndependently()
    {
        database.RequireAvailable();
        var fixture = await CreateQueuedCancellationFixtureAsync("cancel-idempotency-multi-key");
        var first = Idempotency('c', '4');
        var second = Idempotency('d', '4');

        var accepted = await fixture.Store.RequestCancellationAsync(
            fixture.JobId,
            first,
            CancellationToken.None);
        var terminalReplay = await fixture.Store.RequestCancellationAsync(
            fixture.JobId,
            second,
            CancellationToken.None);
        var firstReplay = await fixture.Store.RequestCancellationAsync(
            fixture.JobId,
            first,
            CancellationToken.None);
        var secondReplay = await fixture.Store.RequestCancellationAsync(
            fixture.JobId,
            second,
            CancellationToken.None);

        Assert.Equal(AgentJobCancellationDisposition.Accepted, accepted.Disposition);
        Assert.Equal(AgentJobCancellationDisposition.TerminalReplay, terminalReplay.Disposition);
        Assert.Equal(accepted.RequestId, terminalReplay.RequestId);
        Assert.Equal(AgentJobCancellationDisposition.ExactReplay, firstReplay.Disposition);
        Assert.Equal(AgentJobCancellationDisposition.ExactReplay, secondReplay.Disposition);
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationRequests",
            "JobId",
            fixture.JobId));
        Assert.Equal(2, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "JobId",
            fixture.JobId));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_RunningAcceptanceReplaysWithoutReplacingReceipt()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-idempotency-running");
        var jobId = fixture.JobLease.Snapshot.Job.JobId;
        var idempotency = Idempotency('e', '5');

        var accepted = await fixture.JobStore.RequestCancellationAsync(
            jobId,
            idempotency,
            CancellationToken.None);
        var replay = await fixture.JobStore.RequestCancellationAsync(
            jobId,
            idempotency,
            CancellationToken.None);

        Assert.Equal(AgentJobCancellationDisposition.Accepted, accepted.Disposition);
        Assert.Equal(AgentJobStatus.Running, accepted.JobStatus);
        Assert.Equal(AgentJobCancellationDisposition.ExactReplay, replay.Disposition);
        Assert.Equal(accepted.RequestId, replay.RequestId);
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationRequests",
            "JobId",
            jobId));
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "JobId",
            jobId));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_TerminalNoOpPersistsAndReplaysWithoutCancellationReceipt()
    {
        database.RequireAvailable();
        var fixture = await CreateFixtureAsync("cancel-idempotency-terminal");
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
        var idempotency = Idempotency('f', '6');

        var first = await fixture.JobStore.RequestCancellationAsync(
            terminal.Job.JobId,
            idempotency,
            CancellationToken.None);
        var replay = await fixture.JobStore.RequestCancellationAsync(
            terminal.Job.JobId,
            idempotency,
            CancellationToken.None);

        Assert.Equal(AgentJobCancellationDisposition.TerminalReplay, first.Disposition);
        Assert.Null(first.RequestId);
        Assert.Equal(AgentJobStatus.Succeeded, first.JobStatus);
        Assert.Equal(AgentJobCancellationDisposition.ExactReplay, replay.Disposition);
        Assert.Equal(0, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationRequests",
            "JobId",
            terminal.Job.JobId));
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "JobId",
            terminal.Job.JobId));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_NotFoundIsDurableAndKeyCannotBeRebound()
    {
        database.RequireAvailable();
        var fixture = await CreateQueuedCancellationFixtureAsync("cancel-idempotency-not-found");
        var missingJobId = Guid.NewGuid();
        var idempotency = Idempotency('1', '7');

        var missing = await fixture.Store.RequestCancellationAsync(
            missingJobId,
            idempotency,
            CancellationToken.None);
        var replay = await fixture.Store.RequestCancellationAsync(
            missingJobId,
            idempotency,
            CancellationToken.None);

        Assert.Equal(AgentJobCancellationDisposition.NotFound, missing.Disposition);
        Assert.Equal(AgentJobCancellationDisposition.ExactReplay, replay.Disposition);
        Assert.Null(replay.JobStatus);
        var conflict = await Assert.ThrowsAsync<AgentJobCancellationIdempotencyConflictException>(() =>
            fixture.Store.RequestCancellationAsync(
                fixture.JobId,
                new AgentJobCancellationIdempotency(idempotency.KeyHash, Hash('8')),
                CancellationToken.None));
        Assert.Equal(51280, Assert.IsType<SqlException>(conflict.InnerException).Number);
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "IdempotencyKeySha256",
            idempotency.KeyHash));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_CrossOwnerAndMissingConvergeToDurableNotFoundWithoutMutation()
    {
        database.RequireAvailable();
        var fixture = await CreateQueuedCancellationFixtureAsync("cancel-idempotency-owner-boundary");
        var realOwner = AgentResourceOwner.LocalDevelopment;
        var crossOwner = new AgentResourceOwner(realOwner.TenantIdSha256, new string('c', 64));
        var crossOwnerIdempotency = Idempotency('e', '6');
        var missingIdempotency = Idempotency('f', '7');
        var missingJobId = Guid.NewGuid();

        var crossOwnerFirst = await fixture.Store.RequestCancellationAsync(
            fixture.JobId,
            crossOwner,
            crossOwnerIdempotency,
            CancellationToken.None);
        var crossOwnerReplay = await fixture.Store.RequestCancellationAsync(
            fixture.JobId,
            crossOwner,
            crossOwnerIdempotency,
            CancellationToken.None);
        var missingFirst = await fixture.Store.RequestCancellationAsync(
            missingJobId,
            realOwner,
            missingIdempotency,
            CancellationToken.None);
        var missingReplay = await fixture.Store.RequestCancellationAsync(
            missingJobId,
            realOwner,
            missingIdempotency,
            CancellationToken.None);

        Assert.Equal(AgentJobCancellationDisposition.NotFound, crossOwnerFirst.Disposition);
        Assert.Equal(AgentJobCancellationDisposition.ExactReplay, crossOwnerReplay.Disposition);
        Assert.Equal(AgentJobCancellationDisposition.NotFound, missingFirst.Disposition);
        Assert.Equal(AgentJobCancellationDisposition.ExactReplay, missingReplay.Disposition);
        Assert.Null(crossOwnerFirst.RequestId);
        Assert.Null(crossOwnerFirst.JobStatus);
        Assert.Null(missingFirst.RequestId);
        Assert.Null(missingFirst.JobStatus);

        var persisted = Assert.IsType<AgentJobSnapshot>(
            await fixture.Store.LoadJobAsync(fixture.JobId, CancellationToken.None));
        Assert.Equal(realOwner, persisted.Owner);
        Assert.Equal(AgentJobStatus.Queued, persisted.Job.Status);
        Assert.False(persisted.Job.CancellationRequested);
        Assert.Single(persisted.Events);
        Assert.Equal(0, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationRequests",
            "JobId",
            fixture.JobId));
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "JobId",
            fixture.JobId));
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "JobId",
            missingJobId));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_ActiveDecisionConflictDoesNotReserveKey()
    {
        database.RequireAvailable();
        var fixture = await CreateActiveDecisionCancellationFixtureAsync(
            AgentJobStatus.ApprovalIntegrating,
            claimLease: false);
        var idempotency = Idempotency('2', '9');

        var exception = await Assert.ThrowsAsync<AgentJobCancellationConflictException>(() =>
            fixture.Store.RequestCancellationAsync(
                fixture.JobId,
                idempotency,
                CancellationToken.None));

        Assert.Equal(51278, Assert.IsType<SqlException>(exception.InnerException).Number);
        Assert.Equal(0, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "IdempotencyKeySha256",
            idempotency.KeyHash));
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_CorruptLedgerFingerprintFailsClosed()
    {
        database.RequireAvailable();
        var fixture = await CreateQueuedCancellationFixtureAsync("cancel-idempotency-corrupt-ledger");
        var idempotency = Idempotency('3', 'a');
        Assert.Equal(
            AgentJobCancellationDisposition.Accepted,
            (await fixture.Store.RequestCancellationAsync(
                fixture.JobId,
                idempotency,
                CancellationToken.None)).Disposition);
        await ExecuteAsync(
            fixture.ConnectionString,
            $"UPDATE agent.AgentJobCancellationIdempotency SET RecordFingerprintSha256 = '{Hash('0')}' " +
            $"WHERE IdempotencyKeySha256 = '{idempotency.KeyHash}';");

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            fixture.Store.RequestCancellationAsync(
                fixture.JobId,
                idempotency,
                CancellationToken.None));

        Assert.Equal(51281, exception.Number);
    }

    [SqlServerConfiguredFact]
    public async Task CancellationIdempotency_ConcurrentSameKeyDifferentJobsHasSingleBinding()
    {
        database.RequireAvailable();
        var fixture = await CreateQueuedCancellationFixtureAsync("cancel-idempotency-concurrent-binding");
        var secondJobId = await AddQueuedJobAsync(fixture.Store, "second queued job");
        var keyHash = Hash('4');
        using var gate = new ManualResetEventSlim(false);

        var firstTask = Task.Run(async () =>
        {
            gate.Wait();
            return await CaptureCancellationAsync(
                fixture.Store,
                fixture.JobId,
                new AgentJobCancellationIdempotency(keyHash, Hash('b')));
        });
        var secondTask = Task.Run(async () =>
        {
            gate.Wait();
            return await CaptureCancellationAsync(
                fixture.Store,
                secondJobId,
                new AgentJobCancellationIdempotency(keyHash, Hash('c')));
        });
        gate.Set();
        var attempts = await Task.WhenAll(firstTask, secondTask);

        Assert.Single(attempts, attempt => attempt.Result?.Disposition == AgentJobCancellationDisposition.Accepted);
        var conflict = Assert.Single(attempts, attempt => attempt.Error is not null).Error;
        Assert.Equal(51280, Assert.IsType<SqlException>(conflict!.InnerException).Number);
        Assert.Equal(1, await CountAsync(
            fixture.ConnectionString,
            "agent.AgentJobCancellationIdempotency",
            "IdempotencyKeySha256",
            keyHash));
        var snapshots = new[]
        {
            Assert.IsType<AgentJobSnapshot>(await fixture.Store.LoadJobAsync(fixture.JobId, CancellationToken.None)),
            Assert.IsType<AgentJobSnapshot>(await fixture.Store.LoadJobAsync(secondJobId, CancellationToken.None))
        };
        Assert.Single(snapshots, snapshot => snapshot.Job.Status == AgentJobStatus.Cancelled);
        Assert.Single(snapshots, snapshot => snapshot.Job.Status == AgentJobStatus.Queued);
    }

    private static AgentJobCancellationIdempotency Idempotency(char key, char request) =>
        new(Hash(key), Hash(request));

    private static string Hash(char value) => new(value, 64);

    private static async Task<Guid> AddQueuedJobAsync(SqlServerAgentJobStore store, string message)
    {
        var jobId = Guid.NewGuid();
        var job = new AgentRunJob
        {
            JobId = jobId,
            Status = AgentJobStatus.Queued,
            RunStatus = AgentRunStatus.Pending,
            CurrentMessage = message,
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
                        Message = message
                    }
                }
            ]);
        Assert.True(await store.TryCreateAsync(snapshot, 10, CancellationToken.None));
        return jobId;
    }

    private static async Task<int> CountAsync(
        string connectionString,
        string table,
        string column,
        object value)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {column} = @Value;";
        command.Parameters.AddWithValue("@Value", value);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<KeyedCancellationAttempt> CaptureCancellationAsync(
        SqlServerAgentJobStore store,
        Guid jobId,
        AgentJobCancellationIdempotency idempotency)
    {
        try
        {
            return new KeyedCancellationAttempt(
                await store.RequestCancellationAsync(jobId, idempotency, CancellationToken.None),
                null);
        }
        catch (AgentJobCancellationIdempotencyConflictException exception)
        {
            return new KeyedCancellationAttempt(null, exception);
        }
    }

    private sealed record KeyedCancellationAttempt(
        AgentJobCancellationResult? Result,
        AgentJobCancellationIdempotencyConflictException? Error);
}
