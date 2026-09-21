using System.Data;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerActionJournalTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void SchemaScript_TerminalLegacyRunAttemptDeadlineBackfillUsesOneWholeSecond()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript())
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains(
            "Terminal legacy rows are already non-executable. Backfilling exactly StartedAt + one whole second\n" +
            "    preserves the integer-second recovery contract without granting any executable budget.",
            script,
            StringComparison.Ordinal);
        Assert.Contains(
            "SET DeadlineAt = DATEADD(SECOND, 1, StartedAt)\n" +
            "WHERE Status BETWEEN 1 AND 4\n" +
            "  AND DeadlineAt IS NULL;",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "SET DeadlineAt = DATEADD(NANOSECOND, 100, StartedAt)",
            script,
            StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task PrepareRunAttempt_AttachReturnsSqlFrozenLlmBudget()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            repository,
            "worker-frozen-budget",
            104);

        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentRunAttempts
            SET LlmTokenAccountingVersion = 1,
                MaxLlmDispatches = 17,
                MaxLlmInputTokens = 5000,
                MaxLlmOutputTokens = 401,
                MaxLlmTotalTokens = 5401,
                UpdatedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = @RunAttemptId;
            """,
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = foundation.RunAttemptId
            });

        var attached = await repository.PrepareRunAttemptAsync(
            foundation.Lease,
            foundation.RunDefinition);

        Assert.Equal(
            new RunAttemptLlmBudget(17, 5_000, 401, 5_401),
            attached.FrozenLlmBudget);
    }

    [Fact]
    public void ChildMutationSqlContracts_FenceTheOwningRunningRunAttempt()
    {
        var lease = new ActionJournalLease(
            Guid.NewGuid(),
            "sql-contract-worker",
            73,
            "worker/v3",
            "orchestrator/v3");
        var kinds = Enum.GetValues<SqlServerActionJournalChildMutationCommandKind>();

        Assert.Equal(13, kinds.Length);
        using var connection = new SqlConnection();
        foreach (var kind in kinds)
        {
            using var command = SqlServerActionJournalRepository.CreateChildMutationCommand(
                connection,
                transaction: null,
                lease,
                kind);
            var sql = command.CommandText;

            Assert.Contains("DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();", sql, StringComparison.Ordinal);
            Assert.Contains(
                "agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))",
                sql,
                StringComparison.Ordinal);
            Assert.Contains(
                "INNER JOIN agent.AgentJobs AS j WITH (UPDLOCK, HOLDLOCK)",
                sql,
                StringComparison.Ordinal);
            Assert.Contains("ON j.JobId = r.JobId", sql, StringComparison.Ordinal);
            Assert.Contains("r.Status = @Running", sql, StringComparison.Ordinal);
            Assert.Contains("j.JobId = @JobId", sql, StringComparison.Ordinal);
            Assert.Contains("j.LeaseOwner = @LeaseOwner", sql, StringComparison.Ordinal);
            Assert.Contains("j.FencingToken = @FencingToken", sql, StringComparison.Ordinal);
            Assert.Contains("j.LeaseExpiresAt > @Now", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("leaseJob", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("FinalizationTargetStatus", sql, StringComparison.Ordinal);
            if (kind == SqlServerActionJournalChildMutationCommandKind.TransitionActionUpdate)
            {
                Assert.Contains("IF @TargetStatus = 1 AND EXISTS", sql, StringComparison.Ordinal);
                Assert.Contains("r.DeadlineAt <= @Now", sql, StringComparison.Ordinal);
                Assert.Contains(
                    "THROW 51046, 'Cannot dispatch a physical action after the durable run-attempt deadline.'",
                    sql,
                    StringComparison.Ordinal);
                Assert.Contains("(@TargetStatus <> 1 OR r.DeadlineAt > @Now)", sql, StringComparison.Ordinal);
            }
            else if (kind == SqlServerActionJournalChildMutationCommandKind.AssertActionPhysicalDispatchAllowed)
            {
                Assert.Contains("IF EXISTS", sql, StringComparison.Ordinal);
                Assert.Contains("o.Status = 1", sql, StringComparison.Ordinal);
                Assert.Contains("r.DeadlineAt <= @Now", sql, StringComparison.Ordinal);
                Assert.Contains(
                    "THROW 51046, 'Cannot dispatch a physical action after the durable run-attempt deadline.'",
                    sql,
                    StringComparison.Ordinal);
                Assert.Contains("r.DeadlineAt > @Now", sql, StringComparison.Ordinal);
                Assert.Contains("SELECT CAST(1 AS bit)", sql, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain("DeadlineAt", sql, StringComparison.Ordinal);
            }

            var running = command.Parameters["@Running"];
            Assert.NotNull(running);
            Assert.Equal(SqlDbType.TinyInt, running.SqlDbType);
            Assert.Equal((byte)RunAttemptStatus.Running, Assert.IsType<byte>(running.Value));
            Assert.Equal(lease.JobId, command.Parameters["@JobId"].Value);
            Assert.Equal(lease.LeaseOwner, command.Parameters["@LeaseOwner"].Value);
            Assert.Equal(lease.FencingToken, command.Parameters["@FencingToken"].Value);

            switch (kind)
            {
                case SqlServerActionJournalChildMutationCommandKind.ValidateNodeRunAttemptWriterArtifact:
                    Assert.Contains(
                        "SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256",
                        sql,
                        StringComparison.Ordinal);
                    Assert.Contains(
                        "FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))",
                        sql,
                        StringComparison.Ordinal);
                    break;
                case SqlServerActionJournalChildMutationCommandKind.PrepareNodeInsert:
                    Assert.Contains(
                        "FROM agent.AgentRunAttempts AS r WITH (UPDLOCK, HOLDLOCK, INDEX(PK_AgentRunAttempts))",
                        sql,
                        StringComparison.Ordinal);
                    break;
                case SqlServerActionJournalChildMutationCommandKind.ValidateActionNodeRunAttemptWriterArtifact:
                    Assert.Contains(
                        "SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256",
                        sql,
                        StringComparison.Ordinal);
                    goto case SqlServerActionJournalChildMutationCommandKind.PrepareNodeSelectById;
                case SqlServerActionJournalChildMutationCommandKind.PrepareNodeSelectById:
                case SqlServerActionJournalChildMutationCommandKind.PrepareNodeSelectByStableKey:
                    Assert.Contains("FROM agent.AgentNodeExecutions AS n", sql, StringComparison.Ordinal);
                    Assert.Contains("ON r.RunAttemptId = n.RunAttemptId", sql, StringComparison.Ordinal);
                    break;
                case SqlServerActionJournalChildMutationCommandKind.PrepareActionInsert:
                    Assert.Contains("FROM agent.AgentNodeExecutions AS n", sql, StringComparison.Ordinal);
                    Assert.Contains("ON r.RunAttemptId = n.RunAttemptId", sql, StringComparison.Ordinal);
                    break;
                case SqlServerActionJournalChildMutationCommandKind.ValidateActionOperationRunAttemptWriterArtifact:
                    Assert.Contains(
                        "SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256",
                        sql,
                        StringComparison.Ordinal);
                    goto case SqlServerActionJournalChildMutationCommandKind.PrepareActionSelectById;
                case SqlServerActionJournalChildMutationCommandKind.PrepareActionSelectById:
                case SqlServerActionJournalChildMutationCommandKind.PrepareActionSelectByStableKey:
                case SqlServerActionJournalChildMutationCommandKind.TransitionActionSelect:
                case SqlServerActionJournalChildMutationCommandKind.AssertActionPhysicalDispatchAllowed:
                case SqlServerActionJournalChildMutationCommandKind.TransitionActionUpdate:
                case SqlServerActionJournalChildMutationCommandKind.AppendActionEvent:
                    Assert.Contains("agent.AgentActionOperations AS o", sql, StringComparison.Ordinal);
                    Assert.Contains("ON n.NodeExecutionId = o.NodeExecutionId", sql, StringComparison.Ordinal);
                    Assert.Contains("ON r.RunAttemptId = n.RunAttemptId", sql, StringComparison.Ordinal);
                    break;
                default:
                    throw new InvalidOperationException($"Unhandled child mutation SQL contract {kind}.");
            }
        }
    }
    [SqlServerConfiguredFact]
    public async Task DurableDeadline_BlocksOnlyNewPhysicalDispatchAndAllowsObservationAndFinalization()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            repository,
            "worker-deadline-action",
            112);
        var denied = await PrepareOperationAsync(
            repository,
            foundation,
            "command/deadline-denied");
        var inFlight = await PrepareOperationAsync(
            repository,
            foundation,
            "command/deadline-observation");
        var dispatched = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            inFlight.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Dispatched,
                ExternalIdentity = "process:deadline-observation"
            });
        Assert.Equal(ActionOperationStatus.Dispatched, dispatched.Status);

        await ExpireRunAttemptAsync(connectionString, foundation.RunAttemptId);

        var reauthorizationDeadline = await Assert.ThrowsAsync<ActionJournalDeadlineExceededException>(() =>
            repository.TransitionActionOperationAsync(
                foundation.Lease,
                inFlight.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Dispatched,
                    ExternalIdentity = "process:deadline-observation"
                }));
        Assert.Equal(51046, Assert.IsType<SqlException>(reauthorizationDeadline.InnerException).Number);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperations WHERE OperationId='{inFlight.OperationId}' AND Status=1 AND DispatchCount=1 AND EventSequence=2;"));
        Assert.Equal(2, (await repository.GetEventsAsync(inFlight.OperationId)).Count);

        var deadline = await Assert.ThrowsAsync<ActionJournalDeadlineExceededException>(() =>
            repository.TransitionActionOperationAsync(
                foundation.Lease,
                denied.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Dispatched,
                    ExternalIdentity = "process:must-not-dispatch"
                }));
        Assert.Equal(51046, Assert.IsType<SqlException>(deadline.InnerException).Number);
        Assert.DoesNotContain("lease", deadline.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperations WHERE OperationId='{denied.OperationId}' AND Status=0 AND DispatchCount=0 AND EventSequence=1;"));
        Assert.Single(await repository.GetEventsAsync(denied.OperationId));

        var failed = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            denied.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Failed,
                FailureClass = "deadline",
                RetryDisposition = "do-not-retry",
                ErrorCode = "run_attempt_deadline_elapsed"
            });
        Assert.Equal(ActionOperationStatus.Failed, failed.Status);
        Assert.Equal(0, failed.DispatchCount);

        var outputHash = Hash("deadline-observed-output");
        var observed = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            inFlight.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Observed,
                OutputHash = outputHash,
                OutputRef = "sqlpayload://deadline-observation"
            });
        Assert.Equal(ActionOperationStatus.Observed, observed.Status);
        var verificationHash = Hash("deadline-observed-verification");
        var verified = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            inFlight.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Verified,
                VerificationHash = verificationHash,
                VerificationRef = "contract://deadline-observation/v1"
            });
        Assert.Equal(ActionOperationStatus.Verified, verified.Status);
        Assert.Equal(1, verified.DispatchCount);

        await repository.BeginRunAttemptFinalizationAsync(
            foundation.Lease,
            foundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));
        var convergence = await repository.ConvergeRunAttemptActionsAsync(
            foundation.Lease,
            foundation.RunAttemptId);
        Assert.Equal(0, convergence.NewlyTerminalizedCount);
        Assert.False(convergence.RequiresManualRecovery(RunAttemptStatus.Failed));
        var terminal = await repository.TransitionRunAttemptAsync(
            foundation.Lease,
            foundation.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Failed));
        Assert.Equal(RunAttemptStatus.Failed, terminal.Status);
    }

    [SqlServerConfiguredFact]
    public async Task TwoRepositories_ConcurrentPrepareIsIdempotent_AndInputMismatchIsRejected()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var first = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        var second = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await first.InitializeAsync();
        await second.InitializeAsync();

        var foundation = await CreateFoundationAsync(connectionString, first, "worker-a", 1);
        var operation = new ActionOperationDefinition(
            Guid.NewGuid(), foundation.NodeExecutionId, "llm/complete", "llm.complete",
            ActionReplayClass.VerifyThenRetry, Hash("operation-input"), "llm.complete/v1");

        var tasks = Enumerable.Range(0, 32)
            .Select(index => (index & 1) == 0
                ? first.PrepareActionOperationAsync(foundation.Lease, operation)
                : second.PrepareActionOperationAsync(foundation.Lease, operation))
            .ToArray();
        var handles = await Task.WhenAll(tasks);

        Assert.All(handles, handle =>
        {
            Assert.Equal(operation.OperationId, handle.OperationId);
            Assert.Equal(ActionOperationStatus.Prepared, handle.Status);
            Assert.Equal(1, handle.EventSequence);
        });
        Assert.Equal(1, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperations;"));
        Assert.Equal(1, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperationEvents;"));

        var mismatch = operation with { OperationId = Guid.NewGuid(), InputHash = Hash("different-input") };
        await Assert.ThrowsAsync<ActionJournalDeterminismException>(
            () => second.PrepareActionOperationAsync(foundation.Lease, mismatch));
        Assert.Equal(1, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperations;"));
        Assert.Equal(1, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperationEvents;"));
    }

    [SqlServerConfiguredFact]
    public async Task LeaseTakeover_RejectsOldFence_AndUsesDatabaseLeaseExpiry()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var oldRepository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        var newRepository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await oldRepository.InitializeAsync();
        await newRepository.InitializeAsync();

        var foundation = await CreateFoundationAsync(connectionString, oldRepository, "worker-old", 7);
        var operation = await PrepareOperationAsync(oldRepository, foundation, "command/dotnet-build");
        var newLease = new ActionJournalLease(foundation.Lease.JobId, "worker-new", 8, "worker/v2", "orchestrator/v1");
        await TakeOverLeaseAsync(connectionString, newLease, TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            oldRepository.PrepareRunAttemptAsync(
                foundation.Lease,
                new RunAttemptDefinition(
                    Guid.NewGuid(), 2, Guid.NewGuid(), Hash("old-fence-run"),
                    "orchestrator/v1", "worker/v1",
                    WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
                    WriterArtifactSha256: TestWriterArtifactIdentity.Sha256)));
        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            oldRepository.PrepareNodeExecutionAsync(
                foundation.Lease,
                new NodeExecutionDefinition(
                    Guid.NewGuid(), foundation.RunAttemptId, "workflow/old-fence-node", "command",
                    Hash("old-fence-node"), "command-handler/v1")));
        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            oldRepository.PrepareActionOperationAsync(
                foundation.Lease,
                new ActionOperationDefinition(
                    Guid.NewGuid(), foundation.NodeExecutionId, "command/old-fence-action", "command.dotnet",
                    ActionReplayClass.VerifyThenRetry, Hash("old-fence-action"), "action-handler/v1")));
        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            oldRepository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition { TargetStatus = ActionOperationStatus.Dispatched }));

        var dispatched = await newRepository.TransitionActionOperationAsync(
            newLease,
            operation.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Dispatched,
                ExternalIdentity = "container:stable-operation"
            });
        Assert.Equal(ActionOperationStatus.Dispatched, dispatched.Status);
        Assert.Equal(1, dispatched.DispatchCount);
        Assert.Equal(2, dispatched.EventSequence);

        await TakeOverLeaseAsync(connectionString, newLease, TimeSpan.FromSeconds(-1));
        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            newRepository.TransitionActionOperationAsync(
                newLease,
                operation.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Observed,
                    OutputHash = Hash("build-output")
                }));

        var events = await newRepository.GetEventsAsync(operation.OperationId);
        Assert.Equal([1, 2], events.Select(item => item.OperationSequence));
        Assert.Equal([7L, 8L], events.Select(item => item.FencingToken));
        Assert.Equal(["worker-old", "worker-new"], events.Select(item => item.WorkerId));
    }

    [SqlServerConfiguredFact]
    public async Task PrepareRunAttempt_FreezesDurableContract_AndRejectsIdCollisions()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var lease = new ActionJournalLease(Guid.NewGuid(), "worker-run-contract", 21, "worker/v1", "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, lease, TimeSpan.FromMinutes(5));
        var definition = new RunAttemptDefinition(
            Guid.NewGuid(), 1, Guid.NewGuid(), Hash("run-contract-input"),
            "orchestrator/v1", "worker/v1", 1,
        WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
        WriterArtifactSha256: TestWriterArtifactIdentity.Sha256);
        var prepared = await repository.PrepareRunAttemptAsync(lease, definition);
        var attached = await repository.PrepareRunAttemptAsync(lease, definition);
        Assert.Equal(prepared with { ServerNow = attached.ServerNow }, attached);
        Assert.NotNull(prepared.ServerNow);
        Assert.NotNull(attached.ServerNow);
        Assert.True(attached.ServerNow.Value >= prepared.ServerNow.Value);
        Assert.Equal(TestWriterArtifactIdentity.SchemaVersion, await ScalarAsync<short>(
            connectionString,
            $"SELECT WriterArtifactSchemaVersion FROM agent.AgentRunAttempts WHERE RunAttemptId = '{definition.RunAttemptId}';"));
        Assert.Equal(TestWriterArtifactIdentity.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT WriterArtifactSha256 FROM agent.AgentRunAttempts WHERE RunAttemptId = '{definition.RunAttemptId}';"));

        var deterministicDrifts = new (string Field, RunAttemptDefinition Definition)[]
        {
            (nameof(definition.RunAttemptId), definition with { RunAttemptId = Guid.NewGuid() }),
            (nameof(definition.RunId), definition with { RunId = Guid.NewGuid() }),
            (nameof(definition.InputHash), definition with { InputHash = Hash("run-contract-drift") })
        };
        foreach (var drift in deterministicDrifts)
        {
            var exception = await Assert.ThrowsAsync<ActionJournalDeterminismException>(
                () => repository.PrepareRunAttemptAsync(lease, drift.Definition));
            Assert.Contains(drift.Field, exception.Message, StringComparison.Ordinal);
        }

        var compatibleLease = lease with
        {
            WorkerVersion = "worker/v3",
            OrchestratorVersion = "orchestrator/v3"
        };
        var compatibilityDrifts = new (string Field, RunAttemptDefinition Definition)[]
        {
            (nameof(definition.OrchestratorVersion), definition with { OrchestratorVersion = "orchestrator/v2" }),
            (nameof(definition.MinimumWorkerVersion), definition with { MinimumWorkerVersion = "worker/v2" }),
            (nameof(definition.JournalSchemaVersion), definition with { JournalSchemaVersion = 2 })
        };
        foreach (var drift in compatibilityDrifts)
        {
            var exception = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(
                () => repository.PrepareRunAttemptAsync(compatibleLease, drift.Definition));
            Assert.Contains(drift.Field, exception.Message, StringComparison.Ordinal);
        }

        var foreignWriterDefinition = definition with { WriterArtifactSha256 = new string('b', 64) };
        var foreignWriterException = await Assert.ThrowsAsync<ArgumentException>(() =>
            repository.PrepareRunAttemptAsync(compatibleLease, foreignWriterDefinition));
        Assert.Equal(nameof(definition), foreignWriterException.ParamName);
        Assert.Contains("current physical writer artifact", foreignWriterException.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.PrepareRunAttemptAsync(
                lease,
                definition with { AttemptNo = 2, RunId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.PrepareRunAttemptAsync(
                lease,
                definition with { RunAttemptId = Guid.NewGuid(), AttemptNo = 2 }));
        Assert.Equal(1, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentRunAttempts;"));

        await ExecuteAsync(
            connectionString,
            "UPDATE agent.AgentRunAttempts SET WriterArtifactSchemaVersion = NULL, WriterArtifactSha256 = NULL WHERE RunAttemptId = @RunAttemptId;",
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = definition.RunAttemptId });
        var legacyException = await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.PrepareRunAttemptAsync(lease, definition));
        Assert.Contains("invalid immutable writer-artifact provenance", legacyException.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task PrepareRunAttempt_AttachesTerminalWholeSecondDeadlineBackfill()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(
            connectionString,
            TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        var lease = new ActionJournalLease(
            Guid.NewGuid(),
            "worker-terminal-deadline-backfill",
            22,
            "worker/v1",
            "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, lease, TimeSpan.FromMinutes(5));
        var definition = new RunAttemptDefinition(
            Guid.NewGuid(),
            1,
            Guid.NewGuid(),
            Hash("terminal-deadline-backfill"),
            "orchestrator/v1",
            "worker/v1",
            1,
            WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
            WriterArtifactSha256: TestWriterArtifactIdentity.Sha256)
        {
            MaxRunDurationSeconds = 60
        };

        await repository.PrepareRunAttemptAsync(lease, definition);
        await repository.TransitionRunAttemptAsync(
            lease,
            definition.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Failed));
        await ExecuteAsync(
            connectionString,
            "UPDATE agent.AgentRunAttempts SET DeadlineAt = DATEADD(SECOND, 1, StartedAt) WHERE RunAttemptId = @RunAttemptId;",
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = definition.RunAttemptId });

        var attached = await repository.PrepareRunAttemptAsync(
            lease,
            definition with { MaxRunDurationSeconds = 3600 });

        Assert.Equal(RunAttemptStatus.Failed, attached.Status);
        Assert.NotNull(attached.StartedAt);
        Assert.NotNull(attached.DeadlineAt);
        Assert.Equal(TimeSpan.FromSeconds(1), attached.DeadlineAt.Value - attached.StartedAt.Value);
        Assert.Equal(1, attached.MaxRunDurationSeconds);
        Assert.NotNull(attached.ServerNow);
    }

    [SqlServerConfiguredFact]
    public async Task WriterArtifactIdentityConstraint_AllowsLegacyNullPairButRejectsPartialOrInvalidValues()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "writer-identity-constraint", 29);

        Assert.Equal(2, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM sys.columns
            WHERE object_id = OBJECT_ID(N'agent.AgentRunAttempts')
              AND name IN (N'WriterArtifactSchemaVersion', N'WriterArtifactSha256')
              AND is_nullable = 1;
            """));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM sys.default_constraints AS value
            INNER JOIN sys.columns AS column_value
                ON column_value.object_id = value.parent_object_id
               AND column_value.column_id = value.parent_column_id
            WHERE value.parent_object_id = OBJECT_ID(N'agent.AgentRunAttempts')
              AND column_value.name IN (N'WriterArtifactSchemaVersion', N'WriterArtifactSha256');
            """));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM sys.check_constraints
            WHERE parent_object_id = OBJECT_ID(N'agent.AgentRunAttempts')
              AND name = N'CK_AgentRunAttempts_WriterArtifactIdentity'
              AND is_disabled = 0 AND is_not_trusted = 0;
            """));

        async Task RejectAsync(short? schemaVersion, string? sha256) =>
            await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
                connectionString,
                """
                UPDATE agent.AgentRunAttempts
                SET WriterArtifactSchemaVersion = @SchemaVersion,
                    WriterArtifactSha256 = @Sha256
                WHERE RunAttemptId = @RunAttemptId;
                """,
                new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = (object?)schemaVersion ?? DBNull.Value },
                new SqlParameter("@Sha256", SqlDbType.Char, 64) { Value = (object?)sha256 ?? DBNull.Value },
                new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = foundation.RunAttemptId }));

        await RejectAsync(null, TestWriterArtifactIdentity.Sha256);
        await RejectAsync(TestWriterArtifactIdentity.SchemaVersion, null);
        await RejectAsync(2, TestWriterArtifactIdentity.Sha256);
        await RejectAsync(TestWriterArtifactIdentity.SchemaVersion, TestWriterArtifactIdentity.Sha256.ToUpperInvariant());
        await RejectAsync(TestWriterArtifactIdentity.SchemaVersion, "abc");

        await ExecuteAsync(
            connectionString,
            "UPDATE agent.AgentRunAttempts SET WriterArtifactSchemaVersion = NULL, WriterArtifactSha256 = NULL WHERE RunAttemptId = @RunAttemptId;",
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = foundation.RunAttemptId });
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentRunAttempts WHERE WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NULL;"));

        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentRunAttempts
            SET WriterArtifactSchemaVersion = @SchemaVersion,
                WriterArtifactSha256 = @Sha256
            WHERE RunAttemptId = @RunAttemptId;
            """,
            new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = TestWriterArtifactIdentity.SchemaVersion },
            new SqlParameter("@Sha256", SqlDbType.Char, 64) { Value = TestWriterArtifactIdentity.Sha256 },
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = foundation.RunAttemptId });
    }

    [SqlServerConfiguredFact]
    public async Task RunAttemptTerminalTransitions_AreFencedIdempotentAndFinal()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        foreach (var target in new[]
                 {
                     RunAttemptStatus.Succeeded,
                     RunAttemptStatus.Failed,
                     RunAttemptStatus.ManualRecovery,
                     RunAttemptStatus.Cancelled
                 })
        {
            var lease = new ActionJournalLease(
                Guid.NewGuid(),
                $"worker-terminal-{target}",
                30 + (long)target,
                "worker/v2",
                "orchestrator/v2");
            await InsertLeasedJobAsync(connectionString, lease, TimeSpan.FromMinutes(5));
            var definition = new RunAttemptDefinition(
                Guid.NewGuid(),
                1,
                Guid.NewGuid(),
                Hash("terminal:" + target),
                "orchestrator/v1",
                "worker/v1",
            WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
            WriterArtifactSha256: TestWriterArtifactIdentity.Sha256);
            await repository.PrepareRunAttemptAsync(lease, definition);

            var transitioned = await repository.TransitionRunAttemptAsync(
                lease,
                definition.RunAttemptId,
                new RunAttemptTransition(target));
            var repeated = await repository.TransitionRunAttemptAsync(
                lease,
                definition.RunAttemptId,
                new RunAttemptTransition(target));

            Assert.Equal(target, transitioned.Status);
            Assert.Equal(transitioned, repeated);
            var otherTerminal = target == RunAttemptStatus.Succeeded
                ? RunAttemptStatus.Failed
                : RunAttemptStatus.Succeeded;
            await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
                repository.TransitionRunAttemptAsync(
                    lease,
                    definition.RunAttemptId,
                    new RunAttemptTransition(otherTerminal)));
            Assert.Equal((int)target, await ScalarAsync<int>(
                connectionString,
                $"SELECT CONVERT(int, Status) FROM agent.AgentRunAttempts WHERE RunAttemptId = '{definition.RunAttemptId}';"));
            Assert.Equal(1, await ScalarAsync<int>(
                connectionString,
                $"SELECT COUNT(*) FROM agent.AgentRunAttempts WHERE RunAttemptId = '{definition.RunAttemptId}' " +
                $"AND CompletedAt IS NOT NULL AND FencingToken = {lease.FencingToken} AND WorkerVersion = N'{lease.WorkerVersion}';"));
        }
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalizationActionConvergence_PreparedActionsFailAtomicallyAndIdempotently()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        foreach (var target in new[] { RunAttemptStatus.Failed, RunAttemptStatus.Cancelled })
        {
            var foundation = await CreateFoundationAsync(
                connectionString,
                repository,
                $"worker-finalize-prepared-{target}",
                100 + (long)target);
            var operation = await PrepareOperationAsync(
                repository,
                foundation,
                $"command/finalize-prepared-{target}");

            await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
                repository.ConvergeRunAttemptActionsAsync(foundation.Lease, foundation.RunAttemptId));
            Assert.Equal((int)ActionOperationStatus.Prepared, await ScalarAsync<int>(
                connectionString,
                $"SELECT CONVERT(int, Status) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
            Assert.Single(await repository.GetEventsAsync(operation.OperationId));

            await repository.BeginRunAttemptFinalizationAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptFinalization(target));
            var converged = await repository.ConvergeRunAttemptActionsAsync(
                foundation.Lease,
                foundation.RunAttemptId);

            Assert.Equal(1, converged.PreparedFailedCount);
            Assert.Equal(0, converged.ManualRecoveryCount);
            Assert.False(converged.RequiresManualRecovery(target));
            Assert.Equal(1, await ScalarAsync<int>(
                connectionString,
                $"""
                SELECT COUNT(*)
                FROM agent.AgentActionOperations
                WHERE OperationId = '{operation.OperationId}'
                  AND Status = {(byte)ActionOperationStatus.Failed}
                  AND EventSequence = 2
                  AND FailureClass = N'run_finalization'
                  AND RetryDisposition = N'not_dispatched'
                  AND ErrorCode = N'run_attempt_finalized_before_dispatch'
                  AND ExternalIdentity IS NULL
                  AND OutputHash IS NULL
                  AND VerificationHash IS NULL
                  AND FailedAt IS NOT NULL;
                """));
            var events = await repository.GetEventsAsync(operation.OperationId);
            Assert.Equal(2, events.Count);
            Assert.Equal([1, 2], events.Select(item => item.OperationSequence));
            Assert.Equal(
                [ActionOperationStatus.Prepared, ActionOperationStatus.Failed],
                events.Select(item => item.ToStatus));
            Assert.Equal("RunFinalizationFailed", events[1].EventType);

            var repeated = await repository.ConvergeRunAttemptActionsAsync(
                foundation.Lease,
                foundation.RunAttemptId);
            Assert.Equal(0, repeated.NewlyTerminalizedCount);
            Assert.Equal(1, repeated.ExistingFinalizationFailureCount);
            Assert.Equal(2, (await repository.GetEventsAsync(operation.OperationId)).Count);

            var terminal = await repository.TransitionRunAttemptAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptTransition(target));
            Assert.Equal(target, terminal.Status);
            Assert.Equal(terminal, await repository.TransitionRunAttemptAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptTransition(target)));
            var terminalRead = await repository.ConvergeRunAttemptActionsAsync(
                foundation.Lease,
                foundation.RunAttemptId);
            Assert.Equal(0, terminalRead.NewlyTerminalizedCount);
            Assert.Equal(1, terminalRead.ExistingFinalizationFailureCount);
        }

        var successFoundation = await CreateFoundationAsync(
            connectionString,
            repository,
            "worker-finalize-prepared-success",
            109);
        var successOperation = await PrepareOperationAsync(
            repository,
            successFoundation,
            "command/finalize-prepared-success");
        await repository.BeginRunAttemptFinalizationAsync(
            successFoundation.Lease,
            successFoundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Succeeded));
        var successConvergence = await repository.ConvergeRunAttemptActionsAsync(
            successFoundation.Lease,
            successFoundation.RunAttemptId);
        Assert.True(successConvergence.RequiresManualRecovery(RunAttemptStatus.Succeeded));
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionRunAttemptAsync(
                successFoundation.Lease,
                successFoundation.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Succeeded)));

        await repository.BeginRunAttemptFinalizationAsync(
            successFoundation.Lease,
            successFoundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.ManualRecovery));
        var quarantined = await repository.TransitionRunAttemptAsync(
            successFoundation.Lease,
            successFoundation.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        Assert.Equal(RunAttemptStatus.ManualRecovery, quarantined.Status);
        Assert.Equal(2, (await repository.GetEventsAsync(successOperation.OperationId)).Count);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalizationActionConvergence_QuarantinesDispatchedAndObservedReceiptsWithoutFabrication()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        var dispatchedFoundation = await CreateFoundationAsync(
            connectionString,
            repository,
            "worker-finalize-dispatched",
            110);
        var dispatched = await PrepareOperationAsync(
            repository,
            dispatchedFoundation,
            "command/finalize-dispatched");
        await repository.TransitionActionOperationAsync(
            dispatchedFoundation.Lease,
            dispatched.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Dispatched,
                ExternalIdentity = "container:finalize-dispatched"
            });
        await repository.BeginRunAttemptFinalizationAsync(
            dispatchedFoundation.Lease,
            dispatchedFoundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));

        var dispatchedConvergence = await repository.ConvergeRunAttemptActionsAsync(
            dispatchedFoundation.Lease,
            dispatchedFoundation.RunAttemptId);
        Assert.Equal(1, dispatchedConvergence.DispatchedManualRecoveryCount);
        Assert.True(dispatchedConvergence.RequiresManualRecovery(RunAttemptStatus.Failed));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{dispatched.OperationId}'
              AND Status = {(byte)ActionOperationStatus.ManualRecovery}
              AND EventSequence = 3
              AND DispatchCount = 1
              AND ExternalIdentity = N'container:finalize-dispatched'
              AND OutputHash IS NULL
              AND OutputRef IS NULL
              AND VerificationHash IS NULL
              AND FailureClass = N'unknown_dispatch'
              AND RetryDisposition = N'manual_recovery'
              AND ErrorCode = N'run_finalization_missing_observation';
            """));
        var dispatchedEvents = await repository.GetEventsAsync(dispatched.OperationId);
        Assert.Equal(
            [ActionOperationStatus.Prepared, ActionOperationStatus.Dispatched, ActionOperationStatus.ManualRecovery],
            dispatchedEvents.Select(item => item.ToStatus));
        Assert.DoesNotContain(dispatchedEvents, item => item.ToStatus == ActionOperationStatus.Observed);
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionActionOperationAsync(
                dispatchedFoundation.Lease,
                dispatched.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Observed,
                    OutputHash = Hash("late-dispatched-output")
                }));
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionRunAttemptAsync(
                dispatchedFoundation.Lease,
                dispatchedFoundation.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Failed)));
        await repository.BeginRunAttemptFinalizationAsync(
            dispatchedFoundation.Lease,
            dispatchedFoundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.ManualRecovery));
        await repository.TransitionRunAttemptAsync(
            dispatchedFoundation.Lease,
            dispatchedFoundation.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            repository.TransitionActionOperationAsync(
                dispatchedFoundation.Lease,
                dispatched.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Observed,
                    OutputHash = Hash("too-late-dispatched-output")
                }));

        var observedFoundation = await CreateFoundationAsync(
            connectionString,
            repository,
            "worker-finalize-observed",
            111);
        var observed = await PrepareOperationAsync(
            repository,
            observedFoundation,
            "command/finalize-observed");
        var observedOutputHash = Hash("finalize-observed-output");
        await repository.TransitionActionOperationAsync(
            observedFoundation.Lease,
            observed.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Dispatched,
                ExternalIdentity = "container:finalize-observed"
            });
        await repository.TransitionActionOperationAsync(
            observedFoundation.Lease,
            observed.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Observed,
                OutputHash = observedOutputHash,
                OutputRef = "sqlpayload://finalize-observed"
            });
        await repository.BeginRunAttemptFinalizationAsync(
            observedFoundation.Lease,
            observedFoundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Cancelled));

        var observedConvergence = await repository.ConvergeRunAttemptActionsAsync(
            observedFoundation.Lease,
            observedFoundation.RunAttemptId);
        Assert.Equal(1, observedConvergence.ObservedManualRecoveryCount);
        Assert.True(observedConvergence.RequiresManualRecovery(RunAttemptStatus.Cancelled));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{observed.OperationId}'
              AND Status = {(byte)ActionOperationStatus.ManualRecovery}
              AND EventSequence = 4
              AND DispatchCount = 1
              AND ExternalIdentity = N'container:finalize-observed'
              AND OutputHash = '{observedOutputHash}'
              AND OutputRef = N'sqlpayload://finalize-observed'
              AND VerificationHash IS NULL
              AND VerificationRef IS NULL
              AND FailureClass = N'unverified_observation'
              AND RetryDisposition = N'manual_recovery'
              AND ErrorCode = N'run_finalization_observation_unverified';
            """));
        Assert.Null(await repository.GetVerifiedOutputAsync(observed.OperationId));
        var observedEvents = await repository.GetEventsAsync(observed.OperationId);
        Assert.Equal(
            [ActionOperationStatus.Prepared, ActionOperationStatus.Dispatched, ActionOperationStatus.Observed, ActionOperationStatus.ManualRecovery],
            observedEvents.Select(item => item.ToStatus));
        Assert.DoesNotContain(observedEvents, item => item.ToStatus == ActionOperationStatus.Verified);
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionRunAttemptAsync(
                observedFoundation.Lease,
                observedFoundation.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Cancelled)));
        await repository.BeginRunAttemptFinalizationAsync(
            observedFoundation.Lease,
            observedFoundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.ManualRecovery));
        var observedRun = await repository.TransitionRunAttemptAsync(
            observedFoundation.Lease,
            observedFoundation.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        Assert.Equal(RunAttemptStatus.ManualRecovery, observedRun.Status);
    }

    [SqlServerConfiguredFact]
    public async Task RunAttemptTerminalInvariant_RejectsActiveChildrenAndDetectsPersistedCorruption()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            repository,
            "worker-terminal-invariant",
            112);
        var operation = await PrepareOperationAsync(
            repository,
            foundation,
            "command/terminal-invariant");

        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionRunAttemptAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Failed)));
        Assert.Equal((int)RunAttemptStatus.Running, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentRunAttempts WHERE RunAttemptId = '{foundation.RunAttemptId}';"));

        await ExecuteAsync(
            connectionString,
            $"""
            UPDATE agent.AgentRunAttempts
            SET Status = {(byte)RunAttemptStatus.Failed},
                FinalizationTargetStatus = {(byte)RunAttemptStatus.Failed},
                FinalizationStartedAt = SYSUTCDATETIME(),
                CompletedAt = SYSUTCDATETIME(),
                UpdatedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = '{foundation.RunAttemptId}';
            """);

        await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.ConvergeRunAttemptActionsAsync(foundation.Lease, foundation.RunAttemptId));
        await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.TransitionRunAttemptAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Failed)));
        await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.BeginRunAttemptFinalizationAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptFinalization(RunAttemptStatus.Failed)));
        Assert.Equal((int)ActionOperationStatus.Prepared, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
        Assert.Single(await repository.GetEventsAsync(operation.OperationId));
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalizationActionConvergence_FencesStaleWorkersAndHasSingleConcurrentWriter()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var first = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        var second = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await first.InitializeAsync();
        await second.InitializeAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            first,
            "worker-convergence-old",
            113);
        var operation = await PrepareOperationAsync(
            first,
            foundation,
            "command/convergence-fence");
        await first.BeginRunAttemptFinalizationAsync(
            foundation.Lease,
            foundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));

        var winnerLease = foundation.Lease with
        {
            LeaseOwner = "worker-convergence-winner",
            FencingToken = 114
        };
        await TakeOverLeaseAsync(connectionString, winnerLease, TimeSpan.FromMinutes(5));
        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            first.ConvergeRunAttemptActionsAsync(foundation.Lease, foundation.RunAttemptId));
        Assert.Equal((int)ActionOperationStatus.Prepared, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
        Assert.Single(await first.GetEventsAsync(operation.OperationId));

        var results = await Task.WhenAll(
            first.ConvergeRunAttemptActionsAsync(winnerLease, foundation.RunAttemptId),
            second.ConvergeRunAttemptActionsAsync(winnerLease, foundation.RunAttemptId));
        Assert.Equal(1, results.Sum(item => item.PreparedFailedCount));
        Assert.Equal(1, results.Sum(item => item.ExistingFinalizationFailureCount));
        Assert.All(results, item => Assert.Equal(1, item.PreparedFailedCount + item.ExistingFinalizationFailureCount));
        Assert.Equal(2, (await first.GetEventsAsync(operation.OperationId)).Count);
        Assert.Equal((int)ActionOperationStatus.Failed, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));

        var terminal = await first.TransitionRunAttemptAsync(
            winnerLease,
            foundation.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Failed));
        Assert.Equal(RunAttemptStatus.Failed, terminal.Status);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalizationActionConvergence_RacesObservationVerificationWithoutDuplicateOutcome()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var finalizer = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        var observer = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await finalizer.InitializeAsync();
        await observer.InitializeAsync();

        for (var iteration = 0; iteration < 8; iteration++)
        {
            var foundation = await CreateFoundationAsync(
                connectionString,
                finalizer,
                $"worker-convergence-race-{iteration}",
                120 + iteration);
            var operation = await PrepareOperationAsync(
                finalizer,
                foundation,
                $"command/convergence-race-{iteration}");
            await finalizer.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Dispatched,
                    ExternalIdentity = $"container:convergence-race-{iteration}"
                });
            await finalizer.BeginRunAttemptFinalizationAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptFinalization(RunAttemptStatus.Failed));

            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<RunAttemptActionConvergence> ConvergeAsync()
            {
                await gate.Task;
                return await finalizer.ConvergeRunAttemptActionsAsync(
                    foundation.Lease,
                    foundation.RunAttemptId);
            }

            async Task<Exception?> ObserveAndVerifyAsync()
            {
                await gate.Task;
                try
                {
                    await observer.TransitionActionOperationAsync(
                        foundation.Lease,
                        operation.OperationId,
                        new ActionOperationTransition
                        {
                            TargetStatus = ActionOperationStatus.Observed,
                            OutputHash = Hash("convergence-race-output:" + iteration),
                            OutputRef = $"sqlpayload://convergence-race-{iteration}"
                        });
                    await observer.TransitionActionOperationAsync(
                        foundation.Lease,
                        operation.OperationId,
                        new ActionOperationTransition
                        {
                            TargetStatus = ActionOperationStatus.Verified,
                            VerificationHash = Hash("convergence-race-verification:" + iteration),
                            VerificationRef = $"sqlpayload://convergence-race-verification-{iteration}"
                        });
                    return null;
                }
                catch (Exception exception) when (
                    exception is ActionJournalTransitionException or ActionJournalLeaseRejectedException)
                {
                    return exception;
                }
            }

            var convergenceTask = ConvergeAsync();
            var observationTask = ObserveAndVerifyAsync();
            gate.SetResult(true);
            var convergence = await convergenceTask;
            var observationFailure = await observationTask;
            var status = (ActionOperationStatus)await ScalarAsync<int>(
                connectionString,
                $"SELECT CONVERT(int, Status) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';");
            var events = await finalizer.GetEventsAsync(operation.OperationId);

            Assert.Equal(events.Count, events.Select(item => item.OperationSequence).Distinct().Count());
            Assert.Equal(Enumerable.Range(1, events.Count), events.Select(item => item.OperationSequence));
            Assert.InRange(events.Count(item => item.ToStatus == ActionOperationStatus.Observed), 0, 1);
            if (status == ActionOperationStatus.Verified)
            {
                Assert.Null(observationFailure);
                Assert.Equal(0, convergence.NewlyTerminalizedCount);
                Assert.Equal(
                    [ActionOperationStatus.Prepared, ActionOperationStatus.Dispatched, ActionOperationStatus.Observed, ActionOperationStatus.Verified],
                    events.Select(item => item.ToStatus));
                var terminal = await finalizer.TransitionRunAttemptAsync(
                    foundation.Lease,
                    foundation.RunAttemptId,
                    new RunAttemptTransition(RunAttemptStatus.Failed));
                Assert.Equal(RunAttemptStatus.Failed, terminal.Status);
            }
            else
            {
                Assert.Equal(ActionOperationStatus.ManualRecovery, status);
                Assert.NotNull(observationFailure);
                Assert.True(convergence.ManualRecoveryCount > 0);
                Assert.Equal(1, events.Count(item => item.ToStatus == ActionOperationStatus.ManualRecovery));
                Assert.DoesNotContain(events, item => item.ToStatus == ActionOperationStatus.Verified);
                await finalizer.BeginRunAttemptFinalizationAsync(
                    foundation.Lease,
                    foundation.RunAttemptId,
                    new RunAttemptFinalization(RunAttemptStatus.ManualRecovery));
                var terminal = await finalizer.TransitionRunAttemptAsync(
                    foundation.Lease,
                    foundation.RunAttemptId,
                    new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
                Assert.Equal(RunAttemptStatus.ManualRecovery, terminal.Status);
            }
        }
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalizationActionConvergence_EventAppendFailureRollsBackStateMutation()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            repository,
            "worker-convergence-event-rollback",
            130);
        var operation = await PrepareOperationAsync(
            repository,
            foundation,
            "command/convergence-event-rollback");
        await repository.BeginRunAttemptFinalizationAsync(
            foundation.Lease,
            foundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentActionOperationEvents WITH CHECK
            ADD CONSTRAINT CK_Test_AgentActionOperationEvents_RejectRunFinalizationFailed
                CHECK (EventType <> N'RunFinalizationFailed');
            """);

        await Assert.ThrowsAsync<SqlException>(() =>
            repository.ConvergeRunAttemptActionsAsync(foundation.Lease, foundation.RunAttemptId));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{operation.OperationId}'
              AND Status = {(byte)ActionOperationStatus.Prepared}
              AND EventSequence = 1
              AND FailureClass IS NULL
              AND RetryDisposition IS NULL
              AND ErrorCode IS NULL
              AND FailedAt IS NULL;
            """));
        Assert.Single(await repository.GetEventsAsync(operation.OperationId));

        await ExecuteAsync(
            connectionString,
            "ALTER TABLE agent.AgentActionOperationEvents DROP CONSTRAINT CK_Test_AgentActionOperationEvents_RejectRunFinalizationFailed;");
        var converged = await repository.ConvergeRunAttemptActionsAsync(
            foundation.Lease,
            foundation.RunAttemptId);
        Assert.Equal(1, converged.PreparedFailedCount);
        Assert.Equal(2, (await repository.GetEventsAsync(operation.OperationId)).Count);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalizationActionConvergence_IncompatibleWriterCanOnlyFailClosedToManualRecovery()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var source = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await source.InitializeAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            source,
            "worker-convergence-incompatible-writer",
            131);
        var operation = await PrepareOperationAsync(
            source,
            foundation,
            "command/convergence-incompatible-writer");
        var incompatibleIdentity = new AgentWriterArtifactIdentity(
            TestWriterArtifactIdentity.SchemaVersion,
            new string('e', 64));
        var incompatible = new SqlServerActionJournalRepository(connectionString, incompatibleIdentity);

        var normalFinalization = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            incompatible.BeginRunAttemptFinalizationAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptFinalization(RunAttemptStatus.Succeeded)));
        AssertWriterDigestIsPrivate(normalFinalization, incompatibleIdentity.Sha256);
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            incompatible.TransitionRunAttemptAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Succeeded)));

        await incompatible.BeginRunAttemptFinalizationAsync(
            foundation.Lease,
            foundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.ManualRecovery));
        var convergence = await incompatible.ConvergeRunAttemptActionsAsync(
            foundation.Lease,
            foundation.RunAttemptId);
        Assert.Equal(1, convergence.PreparedFailedCount);
        var terminal = await incompatible.TransitionRunAttemptAsync(
            foundation.Lease,
            foundation.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        Assert.Equal(RunAttemptStatus.ManualRecovery, terminal.Status);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{operation.OperationId}'
              AND Status = {(byte)ActionOperationStatus.Failed}
              AND FailureClass = N'run_finalization'
              AND ErrorCode = N'run_attempt_finalized_before_dispatch'
              AND LastLeaseOwner = N'{foundation.Lease.LeaseOwner}'
              AND LastFencingToken = {foundation.Lease.FencingToken};
            """));
    }

    [SqlServerConfiguredFact]
    public async Task TerminalRunAttempt_RejectsAllChildMutationEntrypoints()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        foreach (var target in new[]
                 {
                     RunAttemptStatus.Succeeded,
                     RunAttemptStatus.Failed,
                     RunAttemptStatus.ManualRecovery,
                     RunAttemptStatus.Cancelled
                 })
        {
            var foundation = await CreateFoundationAsync(
                connectionString,
                repository,
                $"worker-terminal-child-{target}",
                80 + (long)target);
            var operation = await PrepareOperationAsync(
                repository,
                foundation,
                $"command/terminal-child-{target}");
            await repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Dispatched,
                    ExternalIdentity = $"container:terminal-child-{target}"
                });
            await repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Observed,
                    OutputHash = Hash("terminal-child-output:" + target)
                });
            await repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Verified,
                    VerificationHash = Hash("terminal-child-verification:" + target)
                });
            var operationCount = await ScalarAsync<int>(
                connectionString,
                $"SELECT COUNT(*) FROM agent.AgentActionOperations WHERE NodeExecutionId = '{foundation.NodeExecutionId}';");
            var eventCount = await ScalarAsync<int>(
                connectionString,
                $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{operation.OperationId}';");

            await repository.TransitionRunAttemptAsync(
                foundation.Lease,
                foundation.RunAttemptId,
                new RunAttemptTransition(target));

            await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
                repository.PrepareNodeExecutionAsync(
                    foundation.Lease,
                    new NodeExecutionDefinition(
                        Guid.NewGuid(),
                        foundation.RunAttemptId,
                        $"workflow/terminal-child-{target}",
                        "command",
                        Hash("terminal-node:" + target),
                        "command-handler/v1")));
            await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
                repository.PrepareActionOperationAsync(
                    foundation.Lease,
                    new ActionOperationDefinition(
                        Guid.NewGuid(),
                        foundation.NodeExecutionId,
                        $"command/terminal-new-action-{target}",
                        "command.dotnet",
                        ActionReplayClass.VerifyThenRetry,
                        Hash("terminal-action:" + target),
                        "action-handler/v1")));
            await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
                repository.TransitionActionOperationAsync(
                    foundation.Lease,
                    operation.OperationId,
                    new ActionOperationTransition
                    {
                        TargetStatus = ActionOperationStatus.Dispatched,
                        ExternalIdentity = $"container:must-not-dispatch-{target}"
                    }));

            Assert.Equal(operationCount, await ScalarAsync<int>(
                connectionString,
                $"SELECT COUNT(*) FROM agent.AgentActionOperations WHERE NodeExecutionId = '{foundation.NodeExecutionId}';"));
            Assert.Equal(eventCount, await ScalarAsync<int>(
                connectionString,
                $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{operation.OperationId}';"));
            Assert.Equal((int)ActionOperationStatus.Verified, await ScalarAsync<int>(
                connectionString,
                $"SELECT CONVERT(int, Status) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
        }
    }

    [SqlServerConfiguredFact]
    public async Task RunAttemptTransition_RejectsOldFenceAndPersistsTakeoverWinner()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var oldLease = new ActionJournalLease(Guid.NewGuid(), "run-old", 41, "worker/v1", "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, oldLease, TimeSpan.FromMinutes(5));
        var definition = new RunAttemptDefinition(
            Guid.NewGuid(), 1, Guid.NewGuid(), Hash("takeover-run"), "orchestrator/v1", "worker/v1",
        WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
        WriterArtifactSha256: TestWriterArtifactIdentity.Sha256);
        await repository.PrepareRunAttemptAsync(oldLease, definition);

        var newLease = oldLease with
        {
            LeaseOwner = "run-new",
            FencingToken = 42,
            WorkerVersion = "worker/v2",
            OrchestratorVersion = "orchestrator/v2"
        };
        await TakeOverLeaseAsync(connectionString, newLease, TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            repository.TransitionRunAttemptAsync(
                oldLease,
                definition.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Succeeded)));
        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            repository.TransitionRunAttemptAsync(
                oldLease,
                definition.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.ManualRecovery)));

        var winner = await repository.TransitionRunAttemptAsync(
            newLease,
            definition.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Succeeded));
        Assert.Equal(RunAttemptStatus.Succeeded, winner.Status);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentRunAttempts WHERE RunAttemptId = '{definition.RunAttemptId}' " +
            $"AND Status = {(byte)RunAttemptStatus.Succeeded} AND FencingToken = 42 " +
            "AND LeaseOwner = N'run-new' AND WorkerVersion = N'worker/v2';"));
    }

    [SqlServerConfiguredFact]
    public async Task MixedVersions_EnforceMinimumsButAllowFencedManualRecoveryQuarantine()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var lease = new ActionJournalLease(Guid.NewGuid(), "mixed-version", 51, "worker/v2", "orchestrator/v2");
        await InsertLeasedJobAsync(connectionString, lease, TimeSpan.FromMinutes(5));
        var definition = new RunAttemptDefinition(
            Guid.NewGuid(), 1, Guid.NewGuid(), Hash("mixed-version-run"), "orchestrator/v2", "worker/v2",
        WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
        WriterArtifactSha256: TestWriterArtifactIdentity.Sha256);
        await repository.PrepareRunAttemptAsync(lease, definition);

        var oldWorker = lease with { WorkerVersion = "worker/v1" };
        var oldOrchestrator = lease with { OrchestratorVersion = "orchestrator/v1" };
        var wrongWorkerFamily = lease with { WorkerVersion = "other-worker/v9" };
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            repository.PrepareRunAttemptAsync(oldWorker, definition));
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            repository.PrepareRunAttemptAsync(oldOrchestrator, definition));
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            repository.PrepareRunAttemptAsync(wrongWorkerFamily, definition));
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            repository.TransitionRunAttemptAsync(
                oldWorker,
                definition.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Succeeded)));

        var newer = lease with { WorkerVersion = "worker/v3.1", OrchestratorVersion = "orchestrator/v4" };
        var attached = await repository.PrepareRunAttemptAsync(newer, definition);
        Assert.Equal(RunAttemptStatus.Running, attached.Status);

        var quarantined = await repository.TransitionRunAttemptAsync(
            oldWorker,
            definition.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        Assert.Equal(RunAttemptStatus.ManualRecovery, quarantined.Status);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(1, null)]
    [InlineData(null, TestWriterArtifactIdentity.Sha256)]
    [InlineData(2, TestWriterArtifactIdentity.Sha256)]
    [InlineData(1, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(1, "gaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task PrepareRunAttempt_RejectsInvalidWriterArtifactIdentityBeforeOpeningDatabase(
        int? schemaVersion,
        string? sha256)
    {
        var repository = new SqlServerActionJournalRepository(
            "Server=127.0.0.1,1;Database=does-not-exist;User ID=none;Password=none;Encrypt=False;Connect Timeout=1",
            TestWriterArtifactIdentity.Identity);
        var lease = new ActionJournalLease(
            Guid.NewGuid(), "writer-identity-preflight", 1, "worker/v1", "orchestrator/v1");
        var definition = new RunAttemptDefinition(
            Guid.NewGuid(),
            1,
            Guid.NewGuid(),
            Hash("writer-identity-preflight"),
            "orchestrator/v1",
            "worker/v1",
            WriterArtifactSchemaVersion: schemaVersion is null ? null : checked((short)schemaVersion.Value),
            WriterArtifactSha256: sha256);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            repository.PrepareRunAttemptAsync(lease, definition));
    }

    [Fact]
    public async Task PrepareRunAttempt_RejectsCallerSuppliedArtifactDifferentFromPhysicalWriterBeforeOpeningDatabase()
    {
        var repository = new SqlServerActionJournalRepository(
            "Server=127.0.0.1,1;Database=does-not-exist;User ID=none;Password=none;Encrypt=False;Connect Timeout=1",
            TestWriterArtifactIdentity.Identity);
        var suppliedSha256 = new string('b', 64);
        var lease = new ActionJournalLease(
            Guid.NewGuid(), "writer-identity-binding", 1, "worker/v1", "orchestrator/v1");
        var definition = new RunAttemptDefinition(
            Guid.NewGuid(),
            1,
            Guid.NewGuid(),
            Hash("writer-identity-binding"),
            "orchestrator/v1",
            "worker/v1",
            WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
            WriterArtifactSha256: suppliedSha256);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            repository.PrepareRunAttemptAsync(lease, definition));

        Assert.Contains("current physical writer artifact", exception.Message, StringComparison.Ordinal);
        AssertWriterDigestIsPrivate(exception, suppliedSha256);
    }

    [Theory]
    [InlineData("worker/v1", "worker/v2", "orchestrator/v2", "orchestrator/v2")]
    [InlineData("worker/v2", "worker/v2", "orchestrator/v1", "orchestrator/v2")]
    [InlineData("other-worker/v9", "worker/v2", "orchestrator/v2", "orchestrator/v2")]
    [InlineData("worker/not-a-version", "worker/v2", "orchestrator/v2", "orchestrator/v2")]
    public async Task PrepareRunAttempt_RejectsIncompatibleProtocolsBeforeOpeningDatabase(
        string currentWorker,
        string minimumWorker,
        string currentOrchestrator,
        string minimumOrchestrator)
    {
        var repository = new SqlServerActionJournalRepository(
            "Server=127.0.0.1,1;Database=does-not-exist;User ID=none;Password=none;Encrypt=False;Connect Timeout=1",
            TestWriterArtifactIdentity.Identity);
        var lease = new ActionJournalLease(
            Guid.NewGuid(), "preflight", 1, currentWorker, currentOrchestrator);
        var definition = new RunAttemptDefinition(
            Guid.NewGuid(), 1, Guid.NewGuid(), Hash("preflight"), minimumOrchestrator, minimumWorker,
        WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
        WriterArtifactSha256: TestWriterArtifactIdentity.Sha256);
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            repository.PrepareRunAttemptAsync(lease, definition));
    }

    [Theory]
    [InlineData("lease-owner", 0xd800)]
    [InlineData("lease-owner", 0xdc00)]
    [InlineData("lease-worker", 0xd800)]
    [InlineData("lease-worker", 0xdc00)]
    [InlineData("lease-orchestrator", 0xd800)]
    [InlineData("lease-orchestrator", 0xdc00)]
    [InlineData("run-orchestrator", 0xd800)]
    [InlineData("run-orchestrator", 0xdc00)]
    [InlineData("run-minimum-worker", 0xd800)]
    [InlineData("run-minimum-worker", 0xdc00)]
    [InlineData("node-key", 0xd800)]
    [InlineData("node-key", 0xdc00)]
    [InlineData("node-type", 0xd800)]
    [InlineData("node-type", 0xdc00)]
    [InlineData("node-handler", 0xd800)]
    [InlineData("node-handler", 0xdc00)]
    [InlineData("action-key", 0xd800)]
    [InlineData("action-key", 0xdc00)]
    [InlineData("action-type", 0xd800)]
    [InlineData("action-type", 0xdc00)]
    [InlineData("action-input-ref", 0xd800)]
    [InlineData("action-input-ref", 0xdc00)]
    [InlineData("action-handler", 0xd800)]
    [InlineData("action-handler", 0xdc00)]
    [InlineData("transition-external-identity", 0xd800)]
    [InlineData("transition-external-identity", 0xdc00)]
    [InlineData("transition-output-ref", 0xd800)]
    [InlineData("transition-output-ref", 0xdc00)]
    [InlineData("transition-verification-ref", 0xd800)]
    [InlineData("transition-verification-ref", 0xdc00)]
    [InlineData("transition-failure-class", 0xd800)]
    [InlineData("transition-failure-class", 0xdc00)]
    [InlineData("transition-retry-disposition", 0xd800)]
    [InlineData("transition-retry-disposition", 0xdc00)]
    [InlineData("transition-error-code", 0xd800)]
    [InlineData("transition-error-code", 0xdc00)]
    [InlineData("transition-error-ref", 0xd800)]
    [InlineData("transition-error-ref", 0xdc00)]
    [InlineData("transition-public-summary", 0xd800)]
    [InlineData("transition-public-summary", 0xdc00)]
    [InlineData("transition-payload-ref", 0xd800)]
    [InlineData("transition-payload-ref", 0xdc00)]
    public async Task DurableControlTextBoundary_RejectsMalformedTextBeforeOpeningSqlConnection(
        string field, int malformedCodeUnit)
    {
        var repository = new SqlServerActionJournalRepository(
            "Server=127.0.0.1,1;Database=does-not-exist;User ID=none;Password=none;Encrypt=False;Connect Timeout=1",
            TestWriterArtifactIdentity.Identity);
        var malformed = new string((char)malformedCodeUnit, 1);
        var lease = new ActionJournalLease(
            Guid.NewGuid(),
            field == "lease-owner" ? malformed : "control-text-preflight",
            1,
            field == "lease-worker" ? malformed : "worker/v1",
            field == "lease-orchestrator" ? malformed : "orchestrator/v1");
        var run = new RunAttemptDefinition(
            Guid.NewGuid(),
            1,
            Guid.NewGuid(),
            Hash("control-text-run"),
            field == "run-orchestrator" ? malformed : "orchestrator/v1",
            field == "run-minimum-worker" ? malformed : "worker/v1",
            WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
            WriterArtifactSha256: TestWriterArtifactIdentity.Sha256);
        var node = new NodeExecutionDefinition(
            Guid.NewGuid(),
            run.RunAttemptId,
            field == "node-key" ? malformed : "node/control-text",
            field == "node-type" ? malformed : "control-text",
            Hash("control-text-node"),
            field == "node-handler" ? malformed : "node-handler/v1");
        var action = new ActionOperationDefinition(
            Guid.NewGuid(),
            node.NodeExecutionId,
            field == "action-key" ? malformed : "action/control-text",
            field == "action-type" ? malformed : "control-text",
            ActionReplayClass.Never,
            Hash("control-text-action"),
            field == "action-handler" ? malformed : "action-handler/v1",
            InputRef: field == "action-input-ref" ? malformed : null);
        var transition = new ActionOperationTransition
        {
            TargetStatus = field == "transition-external-identity"
                ? ActionOperationStatus.Dispatched
                : ActionOperationStatus.Failed,
            ExternalIdentity = field == "transition-external-identity" ? malformed : null,
            OutputRef = field == "transition-output-ref" ? malformed : null,
            VerificationRef = field == "transition-verification-ref" ? malformed : null,
            FailureClass = field == "transition-failure-class" ? malformed : null,
            RetryDisposition = field == "transition-retry-disposition" ? malformed : null,
            ErrorCode = field == "transition-error-code" ? malformed : null,
            ErrorRef = field == "transition-error-ref" ? malformed : null,
            PublicSummary = field == "transition-public-summary" ? malformed : null,
            PayloadRef = field == "transition-payload-ref" ? malformed : null
        };

        Func<Task> invoke = field switch
        {
            "lease-owner" or "lease-worker" or "lease-orchestrator" =>
                () => repository.PrepareNodeExecutionAsync(lease, node),
            "run-orchestrator" or "run-minimum-worker" =>
                () => repository.PrepareRunAttemptAsync(lease, run),
            "node-key" or "node-type" or "node-handler" =>
                () => repository.PrepareNodeExecutionAsync(lease, node),
            "action-key" or "action-type" or "action-input-ref" or "action-handler" =>
                () => repository.PrepareActionOperationAsync(lease, action),
            _ when field.StartsWith("transition-", StringComparison.Ordinal) =>
                () => repository.TransitionActionOperationAsync(lease, action.OperationId, transition),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        var exception = await Assert.ThrowsAsync<ArgumentException>(invoke);

        Assert.Contains("malformed UTF-16", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableControlTextBoundary_AllowsValidReplacementAndAstralScalars(bool astral)
    {
        var repository = new SqlServerActionJournalRepository(
            "Server=127.0.0.1,1;Database=does-not-exist;User ID=none;Password=none;Encrypt=False;Connect Timeout=1",
            TestWriterArtifactIdentity.Identity);
        var text = astral ? char.ConvertFromUtf32(0x1f680) : "\uFFFD";
        var lease = new ActionJournalLease(
            Guid.NewGuid(), "valid-scalar-preflight", 1, "worker/v1", "orchestrator/v1");
        var node = new NodeExecutionDefinition(
            Guid.NewGuid(), Guid.NewGuid(), $"node/{text}", "control-text",
            Hash("valid-scalar-node"), "node-handler/v1");

        await Assert.ThrowsAsync<SqlException>(() =>
            repository.PrepareNodeExecutionAsync(lease, node));
    }

    [Theory]
    [InlineData(0xd800)]
    [InlineData(0xdc00)]
    public void PersistedControlTextBoundary_RejectsMalformedRequiredAndOptionalTextWithoutDisclosure(
        int malformedCodeUnit)
    {
        var malformed = new string((char)malformedCodeUnit, 1);
        var operationId = Guid.Parse("6e94f7f1-2ec4-4613-9478-4d6910d747f7");
        var entity = $"action operation {operationId}";
        var field = nameof(ActionOperationDefinition.HandlerVersion);

        var required = Assert.Throws<ActionJournalIntegrityException>(() =>
            SqlServerActionJournalRepository.ValidatePersistedRequiredText(
                malformed, 64, entity, field));
        var optional = Assert.Throws<ActionJournalIntegrityException>(() =>
            SqlServerActionJournalRepository.ValidatePersistedOptionalText(
                malformed, 64, entity, field));

        foreach (var exception in new[] { required, optional })
        {
            Assert.Contains(operationId.ToString(), exception.Message, StringComparison.Ordinal);
            Assert.Contains(field, exception.Message, StringComparison.Ordinal);
            Assert.IsAssignableFrom<ArgumentException>(exception.InnerException);
            Assert.DoesNotContain(malformed, exception.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PersistedControlTextBoundary_PreservesNullAndLegalUnicodeScalars()
    {
        const string entity = "action operation 8ef887cd-67d7-427f-b67a-f3db0363f75d";
        const string field = nameof(ActionOperationDefinition.HandlerVersion);
        const string replacement = "\uFFFD";
        var astral = char.ConvertFromUtf32(0x1f680);

        Assert.Null(SqlServerActionJournalRepository.ValidatePersistedOptionalText(
            null, 64, entity, field));
        Assert.Same(replacement, SqlServerActionJournalRepository.ValidatePersistedRequiredText(
            replacement, 64, entity, field));
        Assert.Same(astral, SqlServerActionJournalRepository.ValidatePersistedOptionalText(
            astral, 64, entity, field));
    }

    [Fact]
    public void PersistedHashBoundary_RejectsMalformedAndNonCanonicalValuesWithoutDisclosure()
    {
        const string entity = "action operation a3e873bf-4f31-4694-80c0-433c30a096cb";
        const string field = nameof(ActionOperationDefinition.InputHash);
        var malformed = new string('\ud800', 1) + new string('a', 63);
        var invalidValues = new[]
        {
            malformed,
            new string('A', 64),
            new string('a', 63),
            new string('g', 64)
        };

        foreach (var value in invalidValues)
        {
            var exception = Assert.Throws<ActionJournalIntegrityException>(() =>
                SqlServerActionJournalRepository.ValidatePersistedHash(value, entity, field));

            Assert.Contains(entity, exception.Message, StringComparison.Ordinal);
            Assert.Contains(field, exception.Message, StringComparison.Ordinal);
            Assert.IsAssignableFrom<ArgumentException>(exception.InnerException);
            Assert.DoesNotContain(value, exception.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PersistedHashBoundary_PreservesNullAndCanonicalLowercaseHash()
    {
        const string entity = "action operation 0a743902-a681-4399-b61a-3dc83abc6e94";
        const string field = nameof(ActionOperationDefinition.InputHash);
        const string canonical = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        Assert.Null(SqlServerActionJournalRepository.ValidatePersistedOptionalHash(
            null, entity, field));
        Assert.Same(canonical, SqlServerActionJournalRepository.ValidatePersistedHash(
            canonical, entity, field));
        Assert.Same(canonical, SqlServerActionJournalRepository.ValidatePersistedOptionalHash(
            canonical, entity, field));
    }

    [Fact]
    public void PersistedEnumBoundary_RejectsUnknownValuesWithoutDisclosure()
    {
        const string entity = "action operation 12c34e7a-2105-4db0-9018-66af05dd3661";
        const string rejectedValue = "255";

        var exceptions = new[]
        {
            Assert.Throws<ActionJournalIntegrityException>(() =>
                SqlServerActionJournalRepository.ValidatePersistedEnum(
                    (RunAttemptStatus)byte.MaxValue, entity, nameof(RunAttemptStatus))),
            Assert.Throws<ActionJournalIntegrityException>(() =>
                SqlServerActionJournalRepository.ValidatePersistedEnum(
                    (NodeExecutionStatus)byte.MaxValue, entity, nameof(NodeExecutionStatus))),
            Assert.Throws<ActionJournalIntegrityException>(() =>
                SqlServerActionJournalRepository.ValidatePersistedEnum(
                    (ActionOperationStatus)byte.MaxValue, entity, nameof(ActionOperationStatus))),
            Assert.Throws<ActionJournalIntegrityException>(() =>
                SqlServerActionJournalRepository.ValidatePersistedEnum(
                    (ActionReplayClass)byte.MaxValue, entity, nameof(ActionReplayClass)))
        };

        foreach (var exception in exceptions)
        {
            Assert.Contains(entity, exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(rejectedValue, exception.ToString(), StringComparison.Ordinal);
            Assert.Null(exception.InnerException);
        }
    }

    [Fact]
    public void PersistedEnumBoundary_PreservesEveryDefinedValue()
    {
        AssertDefinedValuesPreserved<RunAttemptStatus>();
        AssertDefinedValuesPreserved<NodeExecutionStatus>();
        AssertDefinedValuesPreserved<ActionOperationStatus>();
        AssertDefinedValuesPreserved<ActionReplayClass>();

        static void AssertDefinedValuesPreserved<TEnum>() where TEnum : struct, Enum
        {
            foreach (var value in Enum.GetValues<TEnum>())
            {
                Assert.Equal(value, SqlServerActionJournalRepository.ValidatePersistedEnum(
                    value, "defined enum fixture", typeof(TEnum).Name));
            }
        }
    }

    [Theory]
    [InlineData(-1, 0, 1, "DispatchCount")]
    [InlineData(2, 0, 1, "DispatchCount")]
    [InlineData(0, 1, int.MaxValue, "EventSequence")]
    public void PersistedActionCounterBoundary_RejectsOutOfRangeValuesWithoutDisclosure(
        int value,
        int minimum,
        int maximum,
        string field)
    {
        const string entity = "action operation counter-fixture";

        var exception = Assert.Throws<ActionJournalIntegrityException>(() =>
            SqlServerActionJournalRepository.ValidatePersistedInt32Range(
                value, minimum, maximum, entity, field));

        Assert.Contains(entity, exception.Message, StringComparison.Ordinal);
        Assert.Contains(field, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(value.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public void PersistedActionCounterBoundary_PreservesLegalBoundaries()
    {
        const string entity = "action operation counter-fixture";

        Assert.Equal(0, SqlServerActionJournalRepository.ValidatePersistedInt32Range(
            0, 0, 1, entity, "DispatchCount"));
        Assert.Equal(1, SqlServerActionJournalRepository.ValidatePersistedInt32Range(
            1, 0, 1, entity, "DispatchCount"));
        Assert.Equal(1, SqlServerActionJournalRepository.ValidatePersistedInt32Range(
            1, 1, int.MaxValue, entity, "EventSequence"));
        Assert.Equal(int.MaxValue, SqlServerActionJournalRepository.ValidatePersistedInt32Range(
            int.MaxValue, 1, int.MaxValue, entity, "OperationSequence"));
    }

    [Fact]
    public void PersistedEventSequenceAdvanceBoundary_PreservesLastValueAndRejectsExhaustionWithoutDisclosure()
    {
        var operationId = Guid.Parse("0aee0499-5fd8-428b-90ec-707bdf8d7622");
        var entity = $"action operation {operationId}";

        Assert.Equal(
            int.MaxValue,
            SqlServerActionJournalRepository.AdvancePersistedEventSequence(int.MaxValue - 1, entity));

        var exception = Assert.Throws<ActionJournalIntegrityException>(() =>
            SqlServerActionJournalRepository.AdvancePersistedEventSequence(int.MaxValue, entity));

        Assert.Contains(operationId.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ActionOperationHandle.EventSequence), exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(int.MaxValue.ToString(), exception.ToString(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public void PersistedRunFinalizationTextBoundary_RejectsOversizedFieldsWithoutDisclosure()
    {
        const string entity = "action operation 24b5ba9f-15f5-4d20-a1f4-dd0920bd9dd0";
        var oversizedFailureClass = new string('f', 65);
        var oversizedErrorCode = new string('e', 129);

        var failureClassException = Assert.Throws<ActionJournalIntegrityException>(() =>
            SqlServerActionJournalRepository.ValidatePersistedOptionalText(
                oversizedFailureClass, 64, entity, "FailureClass"));
        var errorCodeException = Assert.Throws<ActionJournalIntegrityException>(() =>
            SqlServerActionJournalRepository.ValidatePersistedOptionalText(
                oversizedErrorCode, 128, entity, "ErrorCode"));

        Assert.Contains("FailureClass", failureClassException.Message, StringComparison.Ordinal);
        Assert.Contains("ErrorCode", errorCodeException.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(oversizedFailureClass, failureClassException.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(oversizedErrorCode, errorCodeException.ToString(), StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task RunAttemptWriterCompatibility_IsDirectionalPhaseScopedAndExpiresAtRuntime()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var source = TestWriterArtifactIdentity.Identity;
        var target = new AgentWriterArtifactIdentity(
            TestWriterArtifactIdentity.SchemaVersion,
            new string('b', 64));
        var now = new DateTimeOffset(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
        var sourceRepository = new SqlServerActionJournalRepository(connectionString, source);
        await sourceRepository.InitializeAsync();
        var lease = new ActionJournalLease(
            Guid.NewGuid(), "run-writer-handoff", 91, "worker/v1", "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, lease, TimeSpan.FromMinutes(5));
        var sourceDefinition = new RunAttemptDefinition(
            Guid.NewGuid(),
            1,
            Guid.NewGuid(),
            Hash("run-writer-handoff"),
            "orchestrator/v1",
            "worker/v1",
            WriterArtifactSchemaVersion: source.SchemaVersion,
            WriterArtifactSha256: source.Sha256);
        await sourceRepository.PrepareRunAttemptAsync(lease, sourceDefinition);
        var targetDefinition = sourceDefinition with
        {
            WriterArtifactSchemaVersion = target.SchemaVersion,
            WriterArtifactSha256 = target.Sha256
        };

        var exactTarget = new SqlServerActionJournalRepository(connectionString, target);
        var exactException = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            exactTarget.PrepareRunAttemptAsync(lease, targetDefinition));
        AssertWriterDigestIsPrivate(exactException, target.Sha256);

        var wrongPhasePolicy = WriterCompatibilityPolicy(source, target, now, "prepare");
        var wrongPhaseTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            wrongPhasePolicy,
            new FixedTimeProvider(now));
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            wrongPhaseTarget.PrepareRunAttemptAsync(lease, targetDefinition));

        var wrongSourcePolicy = WriterCompatibilityPolicy(
            new AgentWriterArtifactIdentity(source.SchemaVersion, new string('c', 64)),
            target,
            now,
            "run-attempt");
        var wrongSourceTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            wrongSourcePolicy,
            new FixedTimeProvider(now));
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            wrongSourceTarget.PrepareRunAttemptAsync(lease, targetDefinition));

        var reviewedPolicy = WriterCompatibilityPolicy(source, target, now, "run-attempt");
        var reviewedTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            reviewedPolicy,
            new FixedTimeProvider(now));
        var attached = await reviewedTarget.PrepareRunAttemptAsync(lease, targetDefinition);
        Assert.Equal(sourceDefinition.RunAttemptId, attached.RunAttemptId);
        Assert.Equal(source.SchemaVersion, await ScalarAsync<short>(
            connectionString,
            $"SELECT WriterArtifactSchemaVersion FROM agent.AgentRunAttempts WHERE RunAttemptId = '{sourceDefinition.RunAttemptId}';"));
        Assert.Equal(source.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT WriterArtifactSha256 FROM agent.AgentRunAttempts WHERE RunAttemptId = '{sourceDefinition.RunAttemptId}';"));

        var expiredTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            reviewedPolicy,
            new FixedTimeProvider(now.AddDays(2)));
        var expiredException = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            expiredTarget.BeginRunAttemptFinalizationAsync(
                lease,
                sourceDefinition.RunAttemptId,
                new RunAttemptFinalization(RunAttemptStatus.Succeeded)));
        AssertWriterDigestIsPrivate(expiredException, target.Sha256);

        await reviewedTarget.BeginRunAttemptFinalizationAsync(
            lease,
            sourceDefinition.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Succeeded));
        var completed = await reviewedTarget.TransitionRunAttemptAsync(
            lease,
            sourceDefinition.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Succeeded));
        Assert.Equal(RunAttemptStatus.Succeeded, completed.Status);

        var quarantineDefinition = sourceDefinition with
        {
            RunAttemptId = Guid.NewGuid(),
            AttemptNo = 2,
            RunId = Guid.NewGuid(),
            InputHash = Hash("run-writer-handoff-quarantine")
        };
        await sourceRepository.PrepareRunAttemptAsync(lease, quarantineDefinition);
        var quarantined = await expiredTarget.TransitionRunAttemptAsync(
            lease,
            quarantineDefinition.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        Assert.Equal(RunAttemptStatus.ManualRecovery, quarantined.Status);
    }

    [SqlServerConfiguredFact]
    public async Task PrepareNodeExecution_FreezesDurableContract_AndRejectsIdCollisions()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "worker-node-contract", 22);
        var definition = new NodeExecutionDefinition(
            Guid.NewGuid(), foundation.RunAttemptId, "workflow/contract-node", "command",
            Hash("node-contract-input"), "node-handler/v1", 1, 1);

        var prepared = await repository.PrepareNodeExecutionAsync(foundation.Lease, definition);
        Assert.Equal(prepared, await repository.PrepareNodeExecutionAsync(foundation.Lease, definition));

        var drifts = new (string Field, NodeExecutionDefinition Definition)[]
        {
            (nameof(definition.NodeExecutionId), definition with { NodeExecutionId = Guid.NewGuid() }),
            (nameof(definition.InputHash), definition with { InputHash = Hash("node-contract-drift") }),
            (nameof(definition.NodeType), definition with { NodeType = "llm" }),
            (nameof(definition.HandlerVersion), definition with { HandlerVersion = "node-handler/v2" }),
            (nameof(definition.SchemaVersion), definition with { SchemaVersion = 2 }),
            (nameof(definition.NodeAttemptNo), definition with { NodeAttemptNo = 2 })
        };
        foreach (var drift in drifts)
        {
            var exception = await Assert.ThrowsAsync<ActionJournalDeterminismException>(
                () => repository.PrepareNodeExecutionAsync(foundation.Lease, drift.Definition));
            Assert.Contains(drift.Field, exception.Message, StringComparison.Ordinal);
        }

        await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.PrepareNodeExecutionAsync(
                foundation.Lease,
                definition with { NodeKey = "workflow/different-node-key" }));
        Assert.Equal(2, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentNodeExecutions;"));
    }

    [SqlServerConfiguredFact]
    public async Task PrepareActionOperation_FreezesDurableContract_AndRejectsIdCollisions()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "worker-action-contract", 23);
        var definition = new ActionOperationDefinition(
            Guid.NewGuid(), foundation.NodeExecutionId, "action/contract", "command.dotnet",
            ActionReplayClass.VerifyThenRetry, Hash("action-contract-input"),
            "action-handler/v1", 1, "sqlpayload://input-1");

        var prepared = await repository.PrepareActionOperationAsync(foundation.Lease, definition);
        Assert.Equal(prepared, await repository.PrepareActionOperationAsync(foundation.Lease, definition));

        var drifts = new (string Field, ActionOperationDefinition Definition)[]
        {
            (nameof(definition.OperationId), definition with { OperationId = Guid.NewGuid() }),
            (nameof(definition.InputHash), definition with { InputHash = Hash("action-contract-drift") }),
            (nameof(definition.ActionType), definition with { ActionType = "llm.complete" }),
            (nameof(definition.ReplayClass), definition with { ReplayClass = ActionReplayClass.Never }),
            (nameof(definition.HandlerVersion), definition with { HandlerVersion = "action-handler/v2" }),
            (nameof(definition.SchemaVersion), definition with { SchemaVersion = 2 }),
            (nameof(definition.InputRef), definition with { InputRef = "sqlpayload://input-2" })
        };
        foreach (var drift in drifts)
        {
            var exception = await Assert.ThrowsAsync<ActionJournalDeterminismException>(
                () => repository.PrepareActionOperationAsync(foundation.Lease, drift.Definition));
            Assert.Contains(drift.Field, exception.Message, StringComparison.Ordinal);
        }

        await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.PrepareActionOperationAsync(
                foundation.Lease,
                definition with { ActionKey = "action/different-stable-key" }));
        Assert.Equal(1, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperations;"));
        Assert.Equal(1, await ScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM agent.AgentActionOperationEvents;"));
    }

    [SqlServerConfiguredFact]
    public async Task ActionOperationWriterArtifactProvenance_IsImmutableAndFailsClosedAcrossBuilds()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var current = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await current.InitializeAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            current,
            "writer-operation-provenance",
            79);
        var incompatibleSha256 = new string('b', 64);
        var incompatible = new SqlServerActionJournalRepository(
            connectionString,
            new AgentWriterArtifactIdentity(TestWriterArtifactIdentity.SchemaVersion, incompatibleSha256));
        var definition = new ActionOperationDefinition(
            Guid.NewGuid(),
            foundation.NodeExecutionId,
            "command/writer-operation-provenance",
            "command.dotnet",
            ActionReplayClass.VerifyThenRetry,
            Hash("writer-operation-provenance-input"),
            "action-handler/v1");

        var prepared = await current.PrepareActionOperationAsync(foundation.Lease, definition);
        Assert.Equal(ActionOperationStatus.Prepared, prepared.Status);
        await AssertActionOperationWriterIdentityAsync(
            connectionString,
            definition.OperationId,
            dispatchExpected: false);
        Assert.Equal(prepared, await current.PrepareActionOperationAsync(foundation.Lease, definition));

        var incompatiblePrepare = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            incompatible.PrepareActionOperationAsync(foundation.Lease, definition));
        AssertWriterDigestIsPrivate(incompatiblePrepare, incompatibleSha256);
        var dispatchTransition = new ActionOperationTransition
        {
            TargetStatus = ActionOperationStatus.Dispatched,
            ExternalIdentity = "process:writer-operation-provenance"
        };
        var incompatibleDispatchBeforeAuthorization = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            incompatible.TransitionActionOperationAsync(
                foundation.Lease,
                definition.OperationId,
                dispatchTransition));
        AssertWriterDigestIsPrivate(incompatibleDispatchBeforeAuthorization, incompatibleSha256);

        var dispatched = await current.TransitionActionOperationAsync(
            foundation.Lease,
            definition.OperationId,
            dispatchTransition);
        Assert.Equal(ActionOperationStatus.Dispatched, dispatched.Status);
        await AssertActionOperationWriterIdentityAsync(
            connectionString,
            definition.OperationId,
            dispatchExpected: true);
        Assert.Equal(dispatched, await current.TransitionActionOperationAsync(
            foundation.Lease,
            definition.OperationId,
            dispatchTransition));
        await AssertActionOperationWriterIdentityAsync(
            connectionString,
            definition.OperationId,
            dispatchExpected: true);

        var incompatibleDispatch = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            incompatible.TransitionActionOperationAsync(
                foundation.Lease,
                definition.OperationId,
                dispatchTransition));
        AssertWriterDigestIsPrivate(incompatibleDispatch, incompatibleSha256);

        var legacyDefinition = definition with
        {
            OperationId = Guid.NewGuid(),
            ActionKey = "command/legacy-writer-operation-provenance",
            InputHash = Hash("legacy-writer-operation-provenance-input")
        };
        await current.PrepareActionOperationAsync(foundation.Lease, legacyDefinition);
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentActionOperations
            SET PreparedWriterArtifactSchemaVersion = NULL,
                PreparedWriterArtifactSha256 = NULL
            WHERE OperationId = @OperationId;
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = legacyDefinition.OperationId });
        var legacyException = await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            current.PrepareActionOperationAsync(foundation.Lease, legacyDefinition));
        Assert.Contains("does not contain immutable prepare writer-artifact provenance", legacyException.Message, StringComparison.Ordinal);
        AssertWriterDigestIsPrivate(legacyException, incompatibleSha256);
    }

    [SqlServerConfiguredFact]
    public async Task ReviewedActionWriterHandoff_IsDirectionalPhaseScopedImmutableAndRuntimeBounded()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var source = TestWriterArtifactIdentity.Identity;
        var target = new AgentWriterArtifactIdentity(
            TestWriterArtifactIdentity.SchemaVersion,
            new string('b', 64));
        var now = new DateTimeOffset(2026, 8, 21, 12, 0, 0, TimeSpan.Zero);
        var sourceRepository = new SqlServerActionJournalRepository(connectionString, source);
        await sourceRepository.InitializeAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            sourceRepository,
            "reviewed-action-writer-handoff",
            92);
        var fullyWrittenDefinition = new ActionOperationDefinition(
            Guid.NewGuid(),
            foundation.NodeExecutionId,
            "command/reviewed-action-fully-written",
            "command.dotnet",
            ActionReplayClass.VerifyThenRetry,
            Hash("reviewed-action-fully-written"),
            "action-handler/v1");
        await sourceRepository.PrepareActionOperationAsync(foundation.Lease, fullyWrittenDefinition);
        var fullyWrittenTransition = new ActionOperationTransition
        {
            TargetStatus = ActionOperationStatus.Dispatched,
            ExternalIdentity = "process:reviewed-action-fully-written"
        };
        await sourceRepository.TransitionActionOperationAsync(
            foundation.Lease,
            fullyWrittenDefinition.OperationId,
            fullyWrittenTransition);

        var missingRunAttemptPolicy = WriterCompatibilityPolicy(
            source,
            target,
            now,
            "prepare",
            "dispatch");
        var missingRunAttemptTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            missingRunAttemptPolicy,
            new FixedTimeProvider(now));
        var missingRunAttemptException = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            missingRunAttemptTarget.PrepareActionOperationAsync(foundation.Lease, fullyWrittenDefinition));
        AssertWriterDigestIsPrivate(missingRunAttemptException, target.Sha256);

        var missingDispatchPolicy = WriterCompatibilityPolicy(
            source,
            target,
            now,
            "run-attempt",
            "prepare");
        var missingDispatchTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            missingDispatchPolicy,
            new FixedTimeProvider(now));
        var missingDispatchException = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            missingDispatchTarget.PrepareActionOperationAsync(foundation.Lease, fullyWrittenDefinition));
        AssertWriterDigestIsPrivate(missingDispatchException, target.Sha256);

        var fullPolicy = WriterCompatibilityPolicy(
            source,
            target,
            now,
            "run-attempt",
            "prepare",
            "dispatch");
        var fullTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            fullPolicy,
            new FixedTimeProvider(now));
        var recovered = await fullTarget.PrepareActionOperationAsync(
            foundation.Lease,
            fullyWrittenDefinition);
        Assert.Equal(ActionOperationStatus.Dispatched, recovered.Status);

        var targetNode = await fullTarget.PrepareNodeExecutionAsync(
            foundation.Lease,
            new NodeExecutionDefinition(
                Guid.NewGuid(),
                foundation.RunAttemptId,
                "workflow/reviewed-target-node",
                "command",
                Hash("reviewed-target-node"),
                "command-handler/v1"));
        Assert.Equal(NodeExecutionStatus.Prepared, targetNode.Status);

        Assert.Equal(source.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT PreparedWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{fullyWrittenDefinition.OperationId}';"));
        Assert.Equal(source.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT DispatchWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{fullyWrittenDefinition.OperationId}';"));

        var expiredTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            fullPolicy,
            new FixedTimeProvider(now.AddDays(2)));
        var expiredException = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            expiredTarget.PrepareActionOperationAsync(foundation.Lease, fullyWrittenDefinition));
        AssertWriterDigestIsPrivate(expiredException, target.Sha256);

        var dispatchDefinition = new ActionOperationDefinition(
            Guid.NewGuid(),
            foundation.NodeExecutionId,
            "command/reviewed-action-dispatch-handoff",
            "command.dotnet",
            ActionReplayClass.VerifyThenRetry,
            Hash("reviewed-action-dispatch-handoff"),
            "action-handler/v1");
        await sourceRepository.PrepareActionOperationAsync(foundation.Lease, dispatchDefinition);
        var dispatchPolicy = WriterCompatibilityPolicy(
            source,
            target,
            now,
            "run-attempt",
            "prepare");
        var dispatchTarget = new SqlServerActionJournalRepository(
            connectionString,
            target,
            dispatchPolicy,
            new FixedTimeProvider(now));
        var dispatchTransition = new ActionOperationTransition
        {
            TargetStatus = ActionOperationStatus.Dispatched,
            ExternalIdentity = "process:reviewed-action-dispatch-handoff"
        };
        var dispatched = await dispatchTarget.TransitionActionOperationAsync(
            foundation.Lease,
            dispatchDefinition.OperationId,
            dispatchTransition);
        Assert.Equal(ActionOperationStatus.Dispatched, dispatched.Status);
        Assert.Equal(source.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT PreparedWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{dispatchDefinition.OperationId}';"));
        Assert.Equal(target.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT DispatchWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{dispatchDefinition.OperationId}';"));

        var reverseException = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            sourceRepository.TransitionActionOperationAsync(
                foundation.Lease,
                dispatchDefinition.OperationId,
                dispatchTransition));
        AssertWriterDigestIsPrivate(reverseException, target.Sha256);
    }

    [SqlServerConfiguredFact]
    public async Task ExternalIdentity_MustBeFrozenByDispatched_AndCannotFirstAppearAtObserved()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "worker-external-id", 24);
        var operation = await PrepareOperationAsync(repository, foundation, "command/dotnet-quality-gate");

        await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            new ActionOperationTransition { TargetStatus = ActionOperationStatus.Dispatched });

        await Assert.ThrowsAsync<ArgumentException>(() =>
            repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Observed,
                    ExternalIdentity = "container:late-identity",
                    OutputHash = Hash("quality-gate-output")
                }));

        var observed = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Observed,
                OutputHash = Hash("quality-gate-output")
            });
        Assert.Equal(ActionOperationStatus.Observed, observed.Status);
        Assert.Equal([1, 2, 3], (await repository.GetEventsAsync(operation.OperationId)).Select(item => item.OperationSequence));
    }

    [SqlServerConfiguredFact]
    public async Task StateMachine_AppendsEventsTransactionally_AndOnlyVerifiedOutputIsReadable()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "worker-state", 11);
        var operation = await PrepareOperationAsync(repository, foundation, "command/dotnet-test");

        Assert.Null(await repository.GetVerifiedOutputAsync(operation.OperationId));
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition
                {
                    TargetStatus = ActionOperationStatus.Observed,
                    OutputHash = Hash("test-output")
                }));

        var dispatchedTransition = new ActionOperationTransition
        {
            TargetStatus = ActionOperationStatus.Dispatched,
            ExternalIdentity = "container:test-operation"
        };
        var dispatched = await repository.TransitionActionOperationAsync(
            foundation.Lease, operation.OperationId, dispatchedTransition);
        var dispatchedAgain = await repository.TransitionActionOperationAsync(
            foundation.Lease, operation.OperationId, dispatchedTransition);
        Assert.Equal(dispatched, dispatchedAgain);

        var outputHash = Hash("test-output");
        var observed = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Observed,
                OutputHash = outputHash,
                OutputRef = "sqlpayload://output-1"
            });
        Assert.Equal(ActionOperationStatus.Observed, observed.Status);
        Assert.Null(await repository.GetVerifiedOutputAsync(operation.OperationId));

        var verificationHash = Hash("verification-evidence");
        var verifiedTransition = new ActionOperationTransition
        {
            TargetStatus = ActionOperationStatus.Verified,
            VerificationHash = verificationHash,
            VerificationRef = "sqlpayload://verification-1"
        };
        var verified = await repository.TransitionActionOperationAsync(
            foundation.Lease, operation.OperationId, verifiedTransition);
        var verifiedAgain = await repository.TransitionActionOperationAsync(
            foundation.Lease, operation.OperationId, verifiedTransition);
        Assert.Equal(verified, verifiedAgain);

        var output = await repository.GetVerifiedOutputAsync(operation.OperationId);
        Assert.NotNull(output);
        Assert.Equal(outputHash, output.OutputHash);
        Assert.Equal("sqlpayload://output-1", output.OutputRef);
        Assert.Equal(verificationHash, output.VerificationHash);
        Assert.Equal("sqlpayload://verification-1", output.VerificationRef);

        var events = await repository.GetEventsAsync(operation.OperationId);
        Assert.Equal(4, events.Count);
        Assert.Equal([1, 2, 3, 4], events.Select(item => item.OperationSequence));
        Assert.Equal(
            [ActionOperationStatus.Prepared, ActionOperationStatus.Dispatched, ActionOperationStatus.Observed, ActionOperationStatus.Verified],
            events.Select(item => item.ToStatus));
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition { TargetStatus = ActionOperationStatus.Failed }));

        var failed = await PrepareOperationAsync(repository, foundation, "command/dotnet-restore");
        var failedResult = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            failed.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Failed,
                FailureClass = "PreDispatch",
                RetryDisposition = "RetryNewActionAttempt",
                ErrorCode = "restore-configuration-invalid"
            });
        Assert.Equal(ActionOperationStatus.Failed, failedResult.Status);
        Assert.Null(await repository.GetVerifiedOutputAsync(failed.OperationId));

        var manual = await PrepareOperationAsync(repository, foundation, "llm/complete/recovery-check");
        await repository.TransitionActionOperationAsync(
            foundation.Lease,
            manual.OperationId,
            new ActionOperationTransition { TargetStatus = ActionOperationStatus.Dispatched });
        var incompatibleIdentity = new AgentWriterArtifactIdentity(
            TestWriterArtifactIdentity.SchemaVersion,
            new string('b', 64));
        var quarantineRepository = new SqlServerActionJournalRepository(connectionString, incompatibleIdentity);
        var normalMutationException = await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            quarantineRepository.TransitionActionOperationAsync(
                foundation.Lease,
                manual.OperationId,
                new ActionOperationTransition { TargetStatus = ActionOperationStatus.Dispatched }));
        AssertWriterDigestIsPrivate(normalMutationException, incompatibleIdentity.Sha256);

        var manualResult = await quarantineRepository.TransitionActionOperationAsync(
            foundation.Lease,
            manual.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.ManualRecovery,
                FailureClass = "Indeterminate",
                RetryDisposition = "ManualRecovery"
            });
        Assert.Equal(ActionOperationStatus.ManualRecovery, manualResult.Status);
        Assert.Null(await repository.GetVerifiedOutputAsync(manual.OperationId));
    }

    [SqlServerConfiguredFact]
    public async Task VerifiedEvidenceInvalidation_EscalatesToManualRecovery_WithoutRedispatch()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "worker-post-verify-recovery", 26);
        var operation = await PrepareOperationAsync(repository, foundation, "command/git-cherry-pick");
        var outputHash = Hash("verified-git-output");
        var verificationHash = Hash("verified-git-evidence");

        await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Dispatched,
                ExternalIdentity = "git-cherry-pick://approval-operation"
            });
        await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Observed,
                OutputHash = outputHash,
                OutputRef = "git://commit/integration-head"
            });
        await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            new ActionOperationTransition
            {
                TargetStatus = ActionOperationStatus.Verified,
                VerificationHash = verificationHash,
                VerificationRef = "contract://approval-git-verification/v1"
            });

        var manualTransition = new ActionOperationTransition
        {
            TargetStatus = ActionOperationStatus.ManualRecovery,
            FailureClass = "approval-git",
            RetryDisposition = "operator-required",
            ErrorCode = "post-verification-evidence-invalid",
            PublicSummary = "Verified Git evidence no longer matches the external repository."
        };
        var manual = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            manualTransition);
        var manualAgain = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            manualTransition);

        Assert.Equal(manual, manualAgain);
        Assert.Equal(ActionOperationStatus.ManualRecovery, manual.Status);
        Assert.Equal(1, manual.DispatchCount);
        Assert.Equal(5, manual.EventSequence);
        Assert.Null(await repository.GetVerifiedOutputAsync(operation.OperationId));
        Assert.Equal(outputHash, await ScalarAsync<string>(
            connectionString,
            $"SELECT OutputHash FROM agent.AgentActionOperations WHERE OperationId='{operation.OperationId}';"));
        Assert.Equal(verificationHash, await ScalarAsync<string>(
            connectionString,
            $"SELECT VerificationHash FROM agent.AgentActionOperations WHERE OperationId='{operation.OperationId}';"));

        var events = await repository.GetEventsAsync(operation.OperationId);
        Assert.Equal(
            [
                ActionOperationStatus.Prepared,
                ActionOperationStatus.Dispatched,
                ActionOperationStatus.Observed,
                ActionOperationStatus.Verified,
                ActionOperationStatus.ManualRecovery
            ],
            events.Select(item => item.ToStatus));
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition { TargetStatus = ActionOperationStatus.Dispatched }));
    }

    [SqlServerConfiguredFact]
    public async Task EventSequenceExhaustion_RejectsTransitionBeforeMutation()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "worker-sequence-transition", 27);
        var operation = await PrepareOperationAsync(repository, foundation, "command/dotnet-sequence-transition");
        await ExecuteAsync(
            connectionString,
            $"UPDATE agent.AgentActionOperations SET EventSequence = {int.MaxValue} WHERE OperationId = '{operation.OperationId}';");

        var exception = await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition { TargetStatus = ActionOperationStatus.Dispatched }));

        Assert.Contains(operation.OperationId.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ActionOperationHandle.EventSequence), exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(int.MaxValue.ToString(), exception.ToString(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        Assert.Equal((int)ActionOperationStatus.Prepared, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT DispatchCount FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
        Assert.Equal(int.MaxValue, await ScalarAsync<int>(
            connectionString,
            $"SELECT EventSequence FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{operation.OperationId}';"));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}' AND DispatchWriterArtifactSha256 IS NOT NULL;"));
    }

    [SqlServerConfiguredFact]
    public async Task EventSequenceExhaustion_RejectsFinalizationBeforeMutation()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "worker-sequence-finalization", 28);
        var operation = await PrepareOperationAsync(repository, foundation, "command/dotnet-sequence-finalization");
        await repository.BeginRunAttemptFinalizationAsync(
            foundation.Lease,
            foundation.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));
        await ExecuteAsync(
            connectionString,
            $"UPDATE agent.AgentActionOperations SET EventSequence = {int.MaxValue} WHERE OperationId = '{operation.OperationId}';");

        var exception = await Assert.ThrowsAsync<ActionJournalIntegrityException>(() =>
            repository.ConvergeRunAttemptActionsAsync(foundation.Lease, foundation.RunAttemptId));

        Assert.Contains(operation.OperationId.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ActionOperationHandle.EventSequence), exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(int.MaxValue.ToString(), exception.ToString(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        Assert.Equal((int)ActionOperationStatus.Prepared, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
        Assert.Equal(int.MaxValue, await ScalarAsync<int>(
            connectionString,
            $"SELECT EventSequence FROM agent.AgentActionOperations WHERE OperationId = '{operation.OperationId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperationEvents WHERE OperationId = '{operation.OperationId}';"));
        Assert.Equal((int)RunAttemptStatus.Running, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentRunAttempts WHERE RunAttemptId = '{foundation.RunAttemptId}';"));
    }

    [SqlServerConfiguredFact]
    public async Task EventAppendFailure_RollsBackCurrentOperationMutation()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var foundation = await CreateFoundationAsync(connectionString, repository, "worker-event-rollback", 25);
        var operation = await PrepareOperationAsync(repository, foundation, "command/dotnet-event-rollback");
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentActionOperationEvents WITH CHECK
            ADD CONSTRAINT CK_Test_AgentActionOperationEvents_RejectDispatched
                CHECK (EventType <> N'Dispatched');
            """);

        await Assert.ThrowsAsync<SqlException>(() =>
            repository.TransitionActionOperationAsync(
                foundation.Lease,
                operation.OperationId,
                new ActionOperationTransition { TargetStatus = ActionOperationStatus.Dispatched }));

        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentActionOperations WHERE OperationId='{operation.OperationId}' AND Status=1;"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT EventSequence FROM agent.AgentActionOperations WHERE OperationId='{operation.OperationId}';"));
        Assert.Single(await repository.GetEventsAsync(operation.OperationId));

        await ExecuteAsync(
            connectionString,
            "ALTER TABLE agent.AgentActionOperationEvents DROP CONSTRAINT CK_Test_AgentActionOperationEvents_RejectDispatched;");
        var dispatched = await repository.TransitionActionOperationAsync(
            foundation.Lease,
            operation.OperationId,
            new ActionOperationTransition { TargetStatus = ActionOperationStatus.Dispatched });
        Assert.Equal(ActionOperationStatus.Dispatched, dispatched.Status);
        Assert.Equal(2, dispatched.EventSequence);
    }

    [SqlServerConfiguredFact]
    public async Task Schema_GrantsOnlyRequiredJournalObjectPermissionsToRuntimeRole()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));

        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            """
            WITH Expected(ObjectName, PermissionName) AS
            (
                SELECT * FROM (VALUES
                    (N'AgentRunAttempts', N'SELECT'),
                    (N'AgentRunAttempts', N'INSERT'),
                    (N'AgentRunAttempts', N'UPDATE'),
                    (N'AgentNodeExecutions', N'SELECT'),
                    (N'AgentNodeExecutions', N'INSERT'),
                    (N'AgentNodeExecutions', N'UPDATE'),
                    (N'AgentActionOperations', N'SELECT'),
                    (N'AgentActionOperations', N'INSERT'),
                    (N'AgentActionOperations', N'UPDATE'),
                    (N'AgentActionOperationEvents', N'SELECT'),
                    (N'AgentActionOperationEvents', N'INSERT')
                ) AS permissions(ObjectName, PermissionName)
            ),
            Actual(ObjectName, PermissionName) AS
            (
                SELECT o.name, dp.permission_name
                FROM sys.database_permissions AS dp
                INNER JOIN sys.database_principals AS principal
                    ON principal.principal_id = dp.grantee_principal_id
                INNER JOIN sys.objects AS o ON o.object_id = dp.major_id
                INNER JOIN sys.schemas AS s ON s.schema_id = o.schema_id
                WHERE principal.name = N'coding_agent_runtime'
                  AND s.name = N'agent'
                  AND o.name IN
                  (
                      N'AgentRunAttempts', N'AgentNodeExecutions',
                      N'AgentActionOperations', N'AgentActionOperationEvents'
                  )
                  AND dp.state IN (N'G', N'W')
            )
            SELECT COUNT(*)
            FROM Expected AS expected
            FULL OUTER JOIN Actual AS actual
              ON actual.ObjectName = expected.ObjectName
             AND actual.PermissionName = expected.PermissionName
            WHERE expected.ObjectName IS NULL OR actual.ObjectName IS NULL;
            """));
    }

    [SqlServerConfiguredTheory]
    [InlineData("column", "agent.AgentActionOperations.ErrorCode")]
    [InlineData("primary-key", "INDEX:AgentActionOperationEvents:PK_AgentActionOperationEvents")]
    [InlineData("unique-index", "INDEX:AgentActionOperations:UQ_AgentActionOperations_ActionKey")]
    [InlineData("check-constraint", "CHECK_CONSTRAINT:AgentActionOperations:CK_AgentActionOperations_Status")]
    [InlineData("parsed-response-size-check", "CHECK_CONSTRAINT:AgentLlmOperations:CK_AgentLlmOperations_ParsedResponseSize")]
    [InlineData("raw-response-size-check", "CHECK_CONSTRAINT:AgentLlmDispatchAttempts:CK_AgentLlmDispatchAttempts_RawResponseSize")]
    [InlineData("filtered-logical-key-index", "INDEX:AgentLlmOperations:UQ_AgentLlmOperations_LogicalKey")]
    [InlineData("filtered-hash-integrity-index", "INDEX:AgentLlmOperations:IX_AgentLlmOperations_HashIntegrity")]
    [InlineData("foreign-key-referenced-schema", "FOREIGN_KEY:AgentRunAttempts:FK_AgentRunAttempts_AgentJobs")]
    public async Task Initialize_RejectsSameNamedButIncompatibleSchemaObjects(
        string corruption,
        string expectedObject)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await ExecuteAsync(connectionString, corruption switch
        {
            "column" => "ALTER TABLE agent.AgentActionOperations ALTER COLUMN ErrorCode nvarchar(127) NULL;",
            "primary-key" => """
                ALTER TABLE agent.AgentActionOperationEvents DROP CONSTRAINT PK_AgentActionOperationEvents;
                ALTER TABLE agent.AgentActionOperationEvents ADD CONSTRAINT PK_AgentActionOperationEvents
                    PRIMARY KEY CLUSTERED (OperationId, JournalEventId);
                """,
            "unique-index" => """
                ALTER TABLE agent.AgentActionOperations DROP CONSTRAINT UQ_AgentActionOperations_ActionKey;
                CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentActionOperations_ActionKey
                    ON agent.AgentActionOperations(NodeExecutionId, InputHash);
                """,
            "check-constraint" => """
                ALTER TABLE agent.AgentActionOperations DROP CONSTRAINT CK_AgentActionOperations_Status;
                ALTER TABLE agent.AgentActionOperations WITH CHECK ADD CONSTRAINT CK_AgentActionOperations_Status
                    CHECK (Status >= 0 AND Status <= 4);
                """,
            "parsed-response-size-check" => """
                ALTER TABLE agent.AgentLlmOperations DROP CONSTRAINT CK_AgentLlmOperations_ParsedResponseSize;
                ALTER TABLE agent.AgentLlmOperations WITH CHECK
                    ADD CONSTRAINT CK_AgentLlmOperations_ParsedResponseSize
                    CHECK (ParsedResponse IS NULL OR DATALENGTH(ParsedResponse) <= 3999998);
                """,
            "raw-response-size-check" => """
                ALTER TABLE agent.AgentLlmDispatchAttempts DROP CONSTRAINT CK_AgentLlmDispatchAttempts_RawResponseSize;
                ALTER TABLE agent.AgentLlmDispatchAttempts WITH CHECK
                    ADD CONSTRAINT CK_AgentLlmDispatchAttempts_RawResponseSize
                    CHECK (RawResponse IS NULL OR DATALENGTH(RawResponse) <= 3999998);
                """,
            "filtered-logical-key-index" => """
                SET ANSI_NULLS ON;
                SET ANSI_PADDING ON;
                SET ANSI_WARNINGS ON;
                SET ARITHABORT ON;
                SET CONCAT_NULL_YIELDS_NULL ON;
                SET QUOTED_IDENTIFIER ON;
                SET NUMERIC_ROUNDABORT OFF;
                ALTER TABLE agent.AgentLlmOperations DROP CONSTRAINT UQ_AgentLlmOperations_LogicalKey;
                CREATE UNIQUE NONCLUSTERED INDEX UQ_AgentLlmOperations_LogicalKey
                    ON agent.AgentLlmOperations(RunAttemptId, NodeKey, ActionKey)
                    WHERE Status = 0;
                """,
            "filtered-hash-integrity-index" => """
                SET ANSI_NULLS ON;
                SET ANSI_PADDING ON;
                SET ANSI_WARNINGS ON;
                SET ARITHABORT ON;
                SET CONCAT_NULL_YIELDS_NULL ON;
                SET QUOTED_IDENTIFIER ON;
                SET NUMERIC_ROUNDABORT OFF;
                DROP INDEX IX_AgentLlmOperations_HashIntegrity ON agent.AgentLlmOperations;
                CREATE NONCLUSTERED INDEX IX_AgentLlmOperations_HashIntegrity
                    ON agent.AgentLlmOperations(RunAttemptId, NodeKeyHash, ActionKeyHash)
                    WHERE Status = 0;
                """,
            "foreign-key-referenced-schema" => """
                CREATE TABLE dbo.AgentJobs
                (
                    JobId uniqueidentifier NOT NULL
                        CONSTRAINT PK_Test_DboAgentJobs PRIMARY KEY
                );
                ALTER TABLE agent.AgentRunAttempts DROP CONSTRAINT FK_AgentRunAttempts_AgentJobs;
                ALTER TABLE agent.AgentRunAttempts WITH CHECK ADD CONSTRAINT FK_AgentRunAttempts_AgentJobs
                    FOREIGN KEY (JobId) REFERENCES dbo.AgentJobs(JobId);
                ALTER TABLE agent.AgentRunAttempts CHECK CONSTRAINT FK_AgentRunAttempts_AgentJobs;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(corruption))
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity).InitializeAsync());
        Assert.Contains("SQL Server action journal schema is incompatible", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedObject, exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task Initialize_MissingSchemaFailsWithoutCreatingTables()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(string.Empty);
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => repository.InitializeAsync());
        Assert.Contains("Apply docs/sql-server-schema.sql", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM sys.tables AS t JOIN sys.schemas AS s ON s.schema_id=t.schema_id WHERE s.name=N'agent' AND t.name=N'AgentActionOperations';"));
    }

    private static async Task<Foundation> CreateFoundationAsync(
        string connectionString,
        IActionJournalRepository repository,
        string leaseOwner,
        long fencingToken)
    {
        var lease = new ActionJournalLease(Guid.NewGuid(), leaseOwner, fencingToken, "worker/v1", "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, lease, TimeSpan.FromMinutes(5));

        var runAttemptId = Guid.NewGuid();
        var run = await repository.PrepareRunAttemptAsync(
            lease,
            new RunAttemptDefinition(
                runAttemptId,
                1,
                Guid.NewGuid(),
                Hash("run-input"),
                "orchestrator/v1",
                "worker/v1",
                WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
                WriterArtifactSha256: TestWriterArtifactIdentity.Sha256));

        var nodeExecutionId = Guid.NewGuid();
        var node = await repository.PrepareNodeExecutionAsync(
            lease,
            new NodeExecutionDefinition(
                nodeExecutionId,
                run.RunAttemptId,
                "workflow/node-1",
                "command",
                Hash("node-input"),
                "command-handler/v1"));

        return new Foundation(lease, run.RunAttemptId, node.NodeExecutionId, new RunAttemptDefinition(
            runAttemptId,
            1,
            run.RunId,
            Hash("run-input"),
            "orchestrator/v1",
            "worker/v1",
            WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
            WriterArtifactSha256: TestWriterArtifactIdentity.Sha256));
    }

    private static Task<ActionOperationHandle> PrepareOperationAsync(
        IActionJournalRepository repository,
        Foundation foundation,
        string actionKey) =>
        repository.PrepareActionOperationAsync(
            foundation.Lease,
            new ActionOperationDefinition(
                Guid.NewGuid(),
                foundation.NodeExecutionId,
                actionKey,
                actionKey.StartsWith("llm/", StringComparison.Ordinal) ? "llm.complete" : "command.dotnet",
                ActionReplayClass.VerifyThenRetry,
                Hash("input:" + actionKey),
                "action-handler/v1"));

    private static Task InsertLeasedJobAsync(
        string connectionString,
        ActionJournalLease lease,
        TimeSpan leaseDuration) =>
        SqlServerOwnedJobSeed.InsertLeasedJobAsync(connectionString, lease, AgentResourceOwner.LocalDevelopment, 60, leaseDuration);

    private static Task ExpireRunAttemptAsync(string connectionString, Guid runAttemptId) =>
        ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentRunAttempts
            SET StartedAt = DATEADD(SECOND, -2, SYSUTCDATETIME()),
                DeadlineAt = DATEADD(SECOND, -1, SYSUTCDATETIME()),
                UpdatedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = @RunAttemptId;
            """,
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });

    private static Task TakeOverLeaseAsync(
        string connectionString,
        ActionJournalLease lease,
        TimeSpan leaseDuration) =>
        ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentJobs
            SET LeaseOwner = @LeaseOwner,
                LeaseExpiresAt = DATEADD(millisecond, @LeaseMilliseconds, SYSUTCDATETIME()),
                FencingToken = @FencingToken,
                UpdatedAt = SYSUTCDATETIME()
            WHERE JobId = @JobId;
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = lease.LeaseOwner },
            new SqlParameter("@LeaseMilliseconds", SqlDbType.Int) { Value = checked((int)leaseDuration.TotalMilliseconds) },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });

    private static async Task ExecuteAsync(
        string connectionString,
        string commandText,
        params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 60;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertActionOperationWriterIdentityAsync(
        string connectionString,
        Guid operationId,
        bool dispatchExpected)
    {
        Assert.Equal(TestWriterArtifactIdentity.SchemaVersion, await ScalarAsync<short>(
            connectionString,
            $"SELECT PreparedWriterArtifactSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
        Assert.Equal(TestWriterArtifactIdentity.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT PreparedWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
        Assert.Equal(dispatchExpected ? 0 : 1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentActionOperations
            WHERE OperationId = '{operationId}'
              AND DispatchWriterArtifactSchemaVersion IS NULL
              AND DispatchWriterArtifactSha256 IS NULL;
            """));
        if (!dispatchExpected) return;

        Assert.Equal(TestWriterArtifactIdentity.SchemaVersion, await ScalarAsync<short>(
            connectionString,
            $"SELECT DispatchWriterArtifactSchemaVersion FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
        Assert.Equal(TestWriterArtifactIdentity.Sha256, await ScalarAsync<string>(
            connectionString,
            $"SELECT DispatchWriterArtifactSha256 FROM agent.AgentActionOperations WHERE OperationId = '{operationId}';"));
    }

    private static void AssertWriterDigestIsPrivate(Exception exception, string incompatibleSha256)
    {
        Assert.DoesNotContain(TestWriterArtifactIdentity.Sha256, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(incompatibleSha256, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string commandText)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 60;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? throw new InvalidOperationException("Scalar query returned NULL.")
            : (T)Convert.ChangeType(value, typeof(T));
    }

    private static AgentWriterArtifactCompatibilityPolicy WriterCompatibilityPolicy(
        AgentWriterArtifactIdentity source,
        AgentWriterArtifactIdentity target,
        DateTimeOffset now,
        params string[] phases)
    {
        var phaseJson = string.Join(',', phases.Select(phase => $"\"{phase}\""));
        var json = $$"""
            {
              "schemaVersion":"{{AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion}}",
              "policyId":"00000000-0000-0000-0000-000000000091",
              "policySequence":1,
              "validFromUtc":"{{now.AddDays(-1):O}}",
              "validUntilUtc":"{{now.AddDays(1):O}}",
              "grants":[
                {
                  "source":{"schemaVersion":{{source.SchemaVersion}},"sha256":"{{source.Sha256}}"},
                  "target":{"schemaVersion":{{target.SchemaVersion}},"sha256":"{{target.Sha256}}"},
                  "phases":[{{phaseJson}}]
                }
              ],
              "limitations":[]
            }
            """;
        return WriterArtifactCompatibilityTrustTestFixture.Verify(json, target, now);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record Foundation(
        ActionJournalLease Lease,
        Guid RunAttemptId,
        Guid NodeExecutionId,
        RunAttemptDefinition RunDefinition);
}



