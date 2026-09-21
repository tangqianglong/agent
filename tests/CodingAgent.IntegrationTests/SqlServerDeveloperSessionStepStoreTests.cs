using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerDeveloperSessionStepStoreTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void SchemaScript_DefinesPrivateFencedStepJournalAndMinimalPermissions()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalized = Regex.Replace(script, @"\s+", " ");

        Assert.Contains(
            "CREATE TABLE agent.AgentDeveloperSessionSteps",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT PK_AgentDeveloperSessionSteps PRIMARY KEY CLUSTERED (SessionId, RoundNo)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "FOREIGN KEY (SessionId) REFERENCES agent.AgentDeveloperSessionCheckpoints(SessionId)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PromptPayload nvarchar(max) NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PromptHash char(64)", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ActionPayload nvarchar(max) NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ObservationPayload nvarchar(max) NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionSteps_CompletionState CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionSteps_PayloadLimits CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT SELECT, INSERT ON OBJECT::agent.AgentDeveloperSessionSteps TO coding_agent_runtime",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ON OBJECT::agent.AgentDeveloperSessionSteps TO coding_agent_runtime",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentDeveloperSessionSteps",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "DELETE ON OBJECT::agent.AgentDeveloperSessionSteps",
            normalized,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StepJournalSummaryValidation_FailsClosedForCorruptAggregateMetadata()
    {
        ValidateStepJournalSummary(0, 0, 0, 0, null, 0, 0, 0);
        ValidateStepJournalSummary(2, 1, 2, 0, null, 0, 0, 0);
        ValidateStepJournalSummary(2, 1, 2, 1, 2, 0, 0, 0);

        var corrupt = new (long Count, int Min, int Max, long Prepared, int? PreparedRound,
            long InvalidState, long GenerationMismatch, long SchemaMismatch)[]
        {
            (2, 1, 3, 0, null, 0, 0, 0),
            (2, 1, 2, 1, 1, 0, 0, 0),
            (1, 1, 1, 0, null, 1, 0, 0),
            (1, 1, 1, 0, null, 0, 1, 0),
            (1, 1, 1, 0, null, 0, 0, 1)
        };

        foreach (var item in corrupt)
        {
            var exception = Assert.Throws<TargetInvocationException>(() =>
                ValidateStepJournalSummary(
                    item.Count,
                    item.Min,
                    item.Max,
                    item.Prepared,
                    item.PreparedRound,
                    item.InvalidState,
                    item.GenerationMismatch,
                    item.SchemaMismatch));
            Assert.IsType<DeveloperSessionStepIntegrityException>(exception.InnerException);
        }
    }

    [Fact]
    public void StepJournalSummaryQuery_UsesScopedSerializableRangeLockWithoutLoadingPrivatePayloads()
    {
        var field = typeof(SqlServerDeveloperSessionStepStore).GetField(
            "StepJournalSummarySelect",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        var query = Assert.IsType<string>(field.GetRawConstantValue());
        var normalized = Regex.Replace(query, @"\s+", " ");

        Assert.Contains("COUNT_BIG(*) AS StepCount", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "WITH (UPDLOCK, HOLDLOCK, FORCESEEK, INDEX(PK_AgentDeveloperSessionSteps))",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "WHERE SessionId = @SessionId OPTION (MAXDOP 1)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GenerationMismatchCount", normalized, StringComparison.Ordinal);
        Assert.Contains("SchemaMismatchCount", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("PromptPayload", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ActionPayload", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ObservationPayload", normalized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StoreFailureMetrics_UseOnlyStablePayloadFreeTags()
    {
        var measurements = new ConcurrentQueue<MetricMeasurement>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    "coding_agent.developer_step_store.operations" or
                    "coding_agent.developer_step_store.errors" or
                    "coding_agent.developer_step_store.duration" or
                    "coding_agent.developer_step_store.journal_rounds")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new MetricMeasurement(
                instrument.Name,
                measurement,
                tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            measurements.Enqueue(new MetricMeasurement(
                instrument.Name,
                measurement,
                tags.ToArray())));
        listener.Start();

        var jobId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var store = new SqlServerDeveloperSessionStepStore("Invalid Keyword=payload-must-not-leak");

        await Assert.ThrowsAnyAsync<Exception>(() => store.GetStepsAsync(
            CreateLease(jobId, Guid.NewGuid(), Guid.NewGuid()),
            sessionId,
            Guid.NewGuid()));

        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentDiagnostics.DeveloperStepStoreErrors.Name &&
            measurement.Value == 1 &&
            measurement.HasTag("operation", "load"));
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentDiagnostics.DeveloperStepStoreOperations.Name &&
            measurement.Value == 1 &&
            measurement.HasTag("operation", "load") &&
            measurement.HasTag("outcome", "failure"));
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentDiagnostics.DeveloperStepStoreDurationMilliseconds.Name &&
            measurement.Value >= 0 &&
            measurement.HasTag("operation", "load") &&
            measurement.HasTag("outcome", "failure"));
        Assert.DoesNotContain(measurements, measurement =>
            measurement.Name == AgentDiagnostics.DeveloperStepJournalRounds.Name);

        var allowedTagNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "operation",
            "outcome"
        };
        Assert.All(measurements, measurement =>
        {
            Assert.All(measurement.Tags, tag => Assert.Contains(tag.Key, allowedTagNames));
            Assert.DoesNotContain(measurement.Tags, tag =>
                string.Equals(tag.Value?.ToString(), jobId.ToString(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag.Value?.ToString(), sessionId.ToString(), StringComparison.OrdinalIgnoreCase) ||
                tag.Value?.ToString()?.Contains("payload-must-not-leak", StringComparison.Ordinal) == true);
        });
    }

    [Fact]
    public async Task Prepare_RejectsPayloadHashDriftBeforeOpeningSqlConnection()
    {
        var store = new SqlServerDeveloperSessionStepStore(
            "Server=localhost,1;Database=unused;User Id=unused;Password=unused;Connect Timeout=1");
        var lease = CreateLease(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var definition = new DeveloperSessionStepDefinition
        {
            SessionId = Guid.NewGuid(),
            SessionGeneration = Guid.NewGuid(),
            RoundNo = 1,
            SchemaVersion = DeveloperSessionStepPayloadLimits.CurrentSchemaVersion,
            PromptPayload = "frozen prompt",
            PromptHash = Hash("different prompt")
        };

        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            store.PrepareStepAsync(lease, definition));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task DurableText_RejectsMalformedUtf16BeforeOpeningSqlConnection(int field)
    {
        var store = new SqlServerDeveloperSessionStepStore(
            "Server=localhost,1;Database=unused;User Id=unused;Password=unused;Connect Timeout=1");
        var lease = CreateLease(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var malformed = new string((char)0xd800, 1);
        var replacementHash = DeveloperSessionStepPayloadLimits.ComputeSha256("\uFFFD");
        var step = new DeveloperSessionStepDefinition
        {
            SessionId = Guid.NewGuid(),
            SessionGeneration = Guid.NewGuid(),
            RoundNo = 1,
            SchemaVersion = DeveloperSessionStepPayloadLimits.CurrentSchemaVersion,
            PromptPayload = field == 0 ? malformed : "prompt",
            PromptHash = field == 0 ? replacementHash : Hash("prompt")
        };

        if (field == 0)
        {
            await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
                store.PrepareStepAsync(lease, step));
            return;
        }

        var completion = CreateCompletion(step, nameof(GetDiffAction), "action", actionCounted: false);
        completion = field switch
        {
            1 => completion with { ActionType = malformed },
            2 => completion with { ActionPayload = malformed, ActionHash = replacementHash },
            3 => completion with { ObservationPayload = malformed, ObservationHash = replacementHash },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            store.CompleteStepAsync(lease, completion));
    }

    [Fact]
    public void CompletionProgress_AcceptsUncountedGetDiffAndRejectsCountedGetDiff()
    {
        var step = new DeveloperSessionStepDefinition
        {
            SessionId = Guid.NewGuid(),
            SessionGeneration = Guid.NewGuid(),
            RoundNo = 1,
            SchemaVersion = DeveloperSessionStepPayloadLimits.CurrentSchemaVersion,
            PromptPayload = "prompt",
            PromptHash = Hash("prompt")
        };
        var completion = CreateCompletion(
            step,
            nameof(GetDiffAction),
            "get-diff-action",
            actionCounted: false);

        ValidateCompletionProgress(null, completion);
        var exception = Assert.Throws<TargetInvocationException>(() =>
            ValidateCompletionProgress(null, completion with { ActionCounted = true }));

        Assert.IsType<DeveloperSessionStepIntegrityException>(exception.InnerException);
        Assert.Contains("durable budget counter", exception.InnerException.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task PrepareCompleteLoad_AreContiguousAndExactlyIdempotent()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDeveloperSessionStepStore(connectionString);
        var step = CreateStep(foundation.Checkpoint, 1, "prompt-1");
        var completion = CreateCompletion(step, nameof(ReadFileAction), "action-1", actionCounted: true)
            with
        { ReadFiles = 1, DiffInspected = true };

        var prepared = await store.PrepareStepAsync(foundation.Lease, step);
        var duplicatePrepared = await store.PrepareStepAsync(foundation.Lease, step);
        var completed = await store.CompleteStepAsync(foundation.Lease, completion);
        var duplicateCompleted = await store.CompleteStepAsync(foundation.Lease, completion);
        var loaded = await store.GetStepsAsync(
            foundation.Lease,
            foundation.Checkpoint.SessionId,
            foundation.Checkpoint.SessionGeneration);

        Assert.Equal(DeveloperSessionStepState.Prepared, prepared.State);
        Assert.Equal(prepared.Definition, duplicatePrepared.Definition);
        Assert.Equal(DeveloperSessionStepState.Completed, completed.State);
        Assert.Equal(completion, completed.Completion);
        Assert.Equal(completed.Definition, duplicateCompleted.Definition);
        var only = Assert.Single(loaded);
        Assert.Equal(completion, only.Completion);
        Assert.NotNull(only.CompletedAt);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentDeveloperSessionSteps;"));
    }

    [SqlServerConfiguredFact]
    public async Task Journal_RejectsConflictsGapsAndCursorDriftWithoutOverwritingAcceptedData()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDeveloperSessionStepStore(connectionString);
        var first = CreateStep(foundation.Checkpoint, 1, "prompt-1");
        await store.PrepareStepAsync(foundation.Lease, first);

        var conflicting = CreateStep(foundation.Checkpoint, 1, "changed-prompt");
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            store.PrepareStepAsync(foundation.Lease, conflicting));
        var gap = CreateStep(foundation.Checkpoint, 3, "prompt-3");
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            store.PrepareStepAsync(foundation.Lease, gap));

        var invalidCursor = CreateCompletion(
            first,
            nameof(ReadFileAction),
            "action-1",
            actionCounted: true) with
        {
            LlmCalls = 2,
            ReadFiles = 1
        };
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            store.CompleteStepAsync(foundation.Lease, invalidCursor));

        var accepted = CreateCompletion(
            first,
            nameof(ReadFileAction),
            "action-1",
            actionCounted: true) with
        { ReadFiles = 1 };
        await store.CompleteStepAsync(foundation.Lease, accepted);
        var conflictingCompletion = accepted with
        {
            ObservationPayload = "different observation",
            ObservationHash = Hash("different observation")
        };
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            store.CompleteStepAsync(foundation.Lease, conflictingCompletion));

        var loaded = Assert.Single(await store.GetStepsAsync(
            foundation.Lease,
            foundation.Checkpoint.SessionId,
            foundation.Checkpoint.SessionGeneration));
        Assert.Equal(accepted, loaded.Completion);
    }

    [SqlServerConfiguredFact]
    public async Task Takeover_RequiresCheckpointFenceAndTerminalCheckpointRejectsFurtherStepAccess()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var store = new SqlServerDeveloperSessionStepStore(connectionString);
        var first = CreateStep(foundation.Checkpoint, 1, "prompt-1");
        var firstCompletion = CreateCompletion(first, nameof(ReadFileAction), "action-1", true)
            with
        { ReadFiles = 1 };
        await store.PrepareStepAsync(foundation.Lease, first);
        await store.CompleteStepAsync(foundation.Lease, firstCompletion);

        var takeover = foundation.Lease with
        {
            LeaseOwner = "developer-worker-2",
            FencingToken = foundation.Lease.FencingToken + 1
        };
        await SetJobLeaseAsync(
            connectionString,
            takeover.JobId,
            takeover.LeaseOwner,
            takeover.FencingToken,
            expiresInMinutes: 5);

        await Assert.ThrowsAsync<DeveloperSessionStepConcurrencyException>(() =>
            store.GetStepsAsync(
                takeover,
                foundation.Checkpoint.SessionId,
                foundation.Checkpoint.SessionGeneration));

        var checkpointStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await checkpointStore.GetOrCreateAsync(takeover, foundation.Checkpoint);
        var acquired = await store.GetStepsAsync(
            takeover,
            foundation.Checkpoint.SessionId,
            foundation.Checkpoint.SessionGeneration);
        Assert.Single(acquired);

        var second = CreateStep(foundation.Checkpoint, 2, "prompt-2");
        var preparedSecond = await store.PrepareStepAsync(takeover, second);
        Assert.Equal(takeover.LeaseOwner, preparedSecond.LastLeaseOwner);
        Assert.Equal(takeover.FencingToken, preparedSecond.LastFencingToken);

        await checkpointStore.MarkCompletedAsync(
            takeover,
            foundation.Checkpoint.SessionId,
            foundation.Checkpoint.SessionGeneration,
                CreateCompletionArtifact());
        await Assert.ThrowsAsync<DeveloperSessionStepException>(() =>
            store.GetStepsAsync(
                takeover,
                foundation.Checkpoint.SessionId,
                foundation.Checkpoint.SessionGeneration));
    }

    [SqlServerConfiguredFact]
    public async Task ManualRecoveryWinner_RejectsLateStepCompletionWithoutWritingCompletionPayload()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var stepStore = new SqlServerDeveloperSessionStepStore(connectionString);
        var checkpointStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var step = CreateStep(foundation.Checkpoint, 1, "prompt-before-manual-recovery");
        var completion = CreateCompletion(
            step,
            nameof(ReadFileAction),
            "late-action-payload",
            actionCounted: true) with
        {
            ReadFiles = 1,
            ObservationPayload = "late-observation-payload",
            ObservationHash = Hash("late-observation-payload")
        };
        await stepStore.PrepareStepAsync(foundation.Lease, step);

        var manualRecovery = await checkpointStore.MarkManualRecoveryAsync(
            foundation.Lease,
            foundation.Checkpoint.SessionId,
            foundation.Checkpoint.SessionGeneration,
            "run_finalization");

        await Assert.ThrowsAsync<DeveloperSessionStepException>(() =>
            stepStore.CompleteStepAsync(foundation.Lease, completion));

        Assert.Equal(DeveloperSessionCheckpointState.ManualRecovery, manualRecovery.State);
        Assert.Equal("run_finalization", manualRecovery.ManualRecoveryReason);
        Assert.Equal((int)DeveloperSessionCheckpointState.ManualRecovery, await ScalarAsync<int>(
            connectionString,
            $"SELECT State FROM agent.AgentDeveloperSessionCheckpoints WHERE SessionId = '{foundation.Checkpoint.SessionId}';"));
        Assert.Equal((int)DeveloperSessionStepState.Prepared, await ScalarAsync<int>(
            connectionString,
            $"SELECT State FROM agent.AgentDeveloperSessionSteps WHERE SessionId = '{foundation.Checkpoint.SessionId}' AND RoundNo = 1;"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentDeveloperSessionSteps
            WHERE SessionId = '{foundation.Checkpoint.SessionId}' AND RoundNo = 1
              AND ActionType IS NULL AND ActionPayload IS NULL AND ActionHash IS NULL
              AND ObservationPayload IS NULL AND ObservationHash IS NULL
              AND CompletedAt IS NULL;
            """));
        Assert.DoesNotContain("late-action-payload", await ScalarAsync<string>(
            connectionString,
            $"SELECT PromptPayload FROM agent.AgentDeveloperSessionSteps WHERE SessionId = '{foundation.Checkpoint.SessionId}' AND RoundNo = 1;"),
            StringComparison.Ordinal);
    }

    private Task<string> CreateSchemaDatabaseAsync() =>
        database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));

    private static async Task<Foundation> CreateFoundationAsync(string connectionString)
    {
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        var journalLease = new ActionJournalLease(
            jobId,
            "developer-worker-1",
            1,
            "worker/v1",
            "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, journalLease);
        await repository.PrepareRunAttemptAsync(
            journalLease,
            new RunAttemptDefinition(
                runAttemptId,
                1,
                runId,
                Hash("run-input:" + runId),
                journalLease.OrchestratorVersion,
                journalLease.WorkerVersion,
                WriterArtifactSchemaVersion: TestWriterArtifactIdentity.SchemaVersion,
                WriterArtifactSha256: TestWriterArtifactIdentity.Sha256));

        var lease = CreateLease(jobId, runId, runAttemptId);
        var parentWorkspace = new WorkspaceCheckpointDefinition
        {
            JobId = lease.JobId,
            RunId = lease.RunId,
            RunAttemptId = lease.RunAttemptId,
            AttemptNo = lease.AttemptNo,
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid(),
            CanonicalRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "step-parent", runAttemptId.ToString("N"))),
            CanonicalSourcePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "step-source", runAttemptId.ToString("N"))),
            SourceIdentity = Hash("source:" + runAttemptId),
            Kind = WorkspaceIsolationKind.RestrictedCopy,
            ProjectRelativePath = ".",
            SourceStatus = string.Empty
        };
        await new SqlServerWorkspaceCheckpointStore(connectionString).GetOrCreateAsync(lease, parentWorkspace);

        var checkpoint = new DeveloperSessionCheckpointDefinition
        {
            JobId = lease.JobId,
            RunId = lease.RunId,
            RunAttemptId = lease.RunAttemptId,
            AttemptNo = lease.AttemptNo,
            SessionId = Guid.NewGuid(),
            SessionGeneration = Guid.NewGuid(),
            ParentWorkspaceId = parentWorkspace.WorkspaceId,
            ParentWorkspaceGeneration = parentWorkspace.Generation,
            NodeKeyHash = Hash("developer-node:" + runAttemptId),
            ParentBaselineFingerprint = Hash("baseline:" + runAttemptId),
            FingerprintSchemaVersion = 1,
            ToolSessionContract = DeveloperToolSessionContractProtocol.Current
        };
        var checkpointStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await checkpointStore.GetOrCreateAsync(lease, checkpoint);
        await checkpointStore.MarkMaterializedAsync(
            lease,
            checkpoint.SessionId,
            checkpoint.SessionGeneration);
        return new Foundation(lease, checkpoint);
    }

    private static AgentJournalExecutionLease CreateLease(Guid jobId, Guid runId, Guid runAttemptId) =>
        new(
            jobId,
            runId,
            runAttemptId,
            1,
            "developer-worker-1",
            1,
            "worker/v1",
            "orchestrator/v1",
            4);

    private static DeveloperSessionStepDefinition CreateStep(
        DeveloperSessionCheckpointDefinition checkpoint,
        int roundNo,
        string prompt) =>
        new()
        {
            SessionId = checkpoint.SessionId,
            SessionGeneration = checkpoint.SessionGeneration,
            RoundNo = roundNo,
            SchemaVersion = DeveloperSessionStepPayloadLimits.CurrentSchemaVersion,
            PromptPayload = prompt,
            PromptHash = Hash(prompt)
        };

    private static DeveloperSessionStepCompletion CreateCompletion(
        DeveloperSessionStepDefinition step,
        string actionType,
        string actionPayload,
        bool actionCounted)
    {
        const string observation = "accepted observation";
        return new DeveloperSessionStepCompletion
        {
            SessionId = step.SessionId,
            SessionGeneration = step.SessionGeneration,
            RoundNo = step.RoundNo,
            SchemaVersion = step.SchemaVersion,
            ActionType = actionType,
            ActionPayload = actionPayload,
            ActionHash = Hash(actionPayload),
            ObservationPayload = observation,
            ObservationHash = Hash(observation),
            ActionCounted = actionCounted,
            LlmCalls = step.RoundNo,
            ReadFiles = 0,
            Searches = 0,
            Writes = 0,
            Builds = 0,
            Tests = 0,
            TeamMessages = 0,
            RepeatedActionCount = 0,
            NoProgressCount = 0,
            DiffInspected = false,
            HasChanges = false
        };
    }

    private static Task InsertLeasedJobAsync(string connectionString, ActionJournalLease lease) =>
        SqlServerOwnedJobSeed.InsertLeasedJobAsync(
            connectionString,
            lease,
            AgentResourceOwner.LocalDevelopment,
            commandTimeoutSeconds: 120);

    private static Task SetJobLeaseAsync(
        string connectionString,
        Guid jobId,
        string owner,
        long fencingToken,
        int expiresInMinutes) =>
        ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentJobs
            SET LeaseOwner = @LeaseOwner,
                LeaseExpiresAt = DATEADD(minute, @ExpiresInMinutes, SYSUTCDATETIME()),
                FencingToken = @FencingToken,
                UpdatedAt = SYSUTCDATETIME()
            WHERE JobId = @JobId;
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = jobId },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = owner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = fencingToken },
            new SqlParameter("@ExpiresInMinutes", SqlDbType.Int) { Value = expiresInMinutes });

    private static async Task ExecuteAsync(
        string connectionString,
        string commandText,
        params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 120;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string commandText)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 120;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? throw new InvalidOperationException("Scalar query returned NULL.")
            : (T)Convert.ChangeType(value, typeof(T));
    }

    private static void ValidateStepJournalSummary(
        long stepCount,
        int minimumRoundNo,
        int maximumRoundNo,
        long preparedCount,
        int? preparedRoundNo,
        long invalidStateCount,
        long generationMismatchCount,
        long schemaMismatchCount)
    {
        var storeType = typeof(SqlServerDeveloperSessionStepStore);
        var summaryType = storeType.GetNestedType("StepJournalSummary", BindingFlags.NonPublic);
        Assert.NotNull(summaryType);
        var constructor = Assert.Single(
            summaryType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            candidate => candidate.GetParameters().Length == 8);
        var summary = constructor.Invoke(
        [
            stepCount,
            minimumRoundNo,
            maximumRoundNo,
            preparedCount,
            preparedRoundNo,
            invalidStateCount,
            generationMismatchCount,
            schemaMismatchCount
        ]);
        var method = storeType.GetMethod(
            "ValidateStepJournalSummary",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        method.Invoke(null, [summary]);
    }

    private static void ValidateCompletionProgress(
        DeveloperSessionStepCompletion? previous,
        DeveloperSessionStepCompletion current)
    {
        var method = typeof(SqlServerDeveloperSessionStepStore).GetMethod(
            "ValidateCompletionProgress",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        method.Invoke(null, [previous, current]);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record MetricMeasurement(
        string Name,
        double Value,
        KeyValuePair<string, object?>[] Tags)
    {
        public bool HasTag(string name, object? value) =>
            Tags.Any(tag =>
                string.Equals(tag.Key, name, StringComparison.Ordinal) &&
                Equals(tag.Value, value));
    }

    private sealed record Foundation(
        AgentJournalExecutionLease Lease,
        DeveloperSessionCheckpointDefinition Checkpoint);
    private static DeveloperSessionCompletionArtifact CreateCompletionArtifact(string summary = "completed") =>
        DeveloperSessionCompletionArtifactProtocol.Create(new CodePatch
        {
            WorkItemId = "work-item",
            AuthorRole = "developer",
            Summary = summary
        });

}

