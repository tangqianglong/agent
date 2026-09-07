using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerDeveloperSessionCheckpointStoreTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void SchemaScript_DefinesDeveloperSessionCheckpointContractAndMinimalPermissions()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalized = Regex.Replace(script, @"\s+", " ");

        Assert.Contains(
            "CREATE TABLE agent.AgentDeveloperSessionCheckpoints",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SessionId uniqueidentifier NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RunAttemptId uniqueidentifier NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SessionGeneration uniqueidentifier NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ParentWorkspaceId uniqueidentifier NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ParentWorkspaceGeneration uniqueidentifier NOT NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NodeKeyHash char(64)", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ParentBaselineFingerprint char(64)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "FingerprintSchemaVersion smallint NOT NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ToolSessionContractSchemaVersion smallint NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ToolSessionProtocolId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ToolSessionProviderId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ToolCatalogSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("State tinyint NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FailureClass nvarchar(64)", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ErrorCode nvarchar(128)", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TerminationCode nvarchar(128)", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LastLeaseOwner nvarchar(200)", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LastFencingToken bigint NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MaterializedAt datetimeoffset(7) NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CompletedAt datetimeoffset(7) NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ManualRecoveryAt datetimeoffset(7) NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AbortedAt datetimeoffset(7) NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT PK_AgentDeveloperSessionCheckpoints PRIMARY KEY CLUSTERED (SessionId)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Matches(
            @"(?i)CONSTRAINT\s+\S+\s+UNIQUE\s+NONCLUSTERED\s+\(RunAttemptId,\s*NodeKeyHash\)",
            normalized);
        Assert.Contains(
            "FOREIGN KEY (RunAttemptId) REFERENCES agent.AgentRunAttempts(RunAttemptId)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "FOREIGN KEY (ParentWorkspaceId) REFERENCES agent.AgentWorkspaceCheckpoints(WorkspaceId)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_AttemptNo CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_FingerprintSchema CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_State CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_Fencing CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_HashFormat CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_RecoveryState CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_TerminationState CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "State = 4 AND TerminationCode IS NOT NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_Lifecycle CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ToolSessionContractSchemaVersion = 1",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ToolSessionProtocolId = N'codingagent-tool-session/v1'",
            normalized,
            StringComparison.Ordinal);
        Assert.Contains(
            "ToolSessionProviderId = N'codingagent-developer-tools/in-process/v1'",
            normalized,
            StringComparison.Ordinal);
        Assert.Contains(
            "ToolCatalogSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK ADD CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK CHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(
            @"(?i)ADD\s+(?:ToolSessionContractSchemaVersion|ToolSessionProtocolId|ToolSessionProviderId|ToolCatalogSha256)\b[^;]*\bDEFAULT\b",
            normalized);
        Assert.DoesNotMatch(
            @"(?is)UPDATE\s+agent\.AgentDeveloperSessionCheckpoints\s+SET[^;]*(?:ToolSession|ToolCatalogSha256)",
            script);
        Assert.Contains(
            "IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'ToolSessionContractSchemaVersion') IS NULL ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD ToolSessionContractSchemaVersion smallint NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'ToolSessionProtocolId') IS NULL ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD ToolSessionProtocolId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'ToolSessionProviderId') IS NULL ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD ToolSessionProviderId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "IF COL_LENGTH(N'agent.AgentDeveloperSessionCheckpoints', N'ToolCatalogSha256') IS NULL ALTER TABLE agent.AgentDeveloperSessionCheckpoints ADD ToolCatalogSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "FailureClass = N'developer-session-checkpoint'",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CREATE NONCLUSTERED INDEX IX_AgentDeveloperSessionCheckpoints_Resume ON agent.AgentDeveloperSessionCheckpoints(JobId, State, UpdatedAt) INCLUDE (RunAttemptId, SessionGeneration, LastFencingToken)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT SELECT, INSERT ON OBJECT::agent.AgentDeveloperSessionCheckpoints TO coding_agent_runtime",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT UPDATE ( State, FailureClass, ErrorCode, TerminationCode, LastLeaseOwner, LastFencingToken, UpdatedAt, MaterializedAt, CompletedAt, ManualRecoveryAt, AbortedAt ) ON OBJECT::agent.AgentDeveloperSessionCheckpoints TO coding_agent_runtime",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentDeveloperSessionCheckpoints",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT DELETE ON OBJECT::agent.AgentDeveloperSessionCheckpoints",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT ALTER ON OBJECT::agent.AgentDeveloperSessionCheckpoints",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT CONTROL ON OBJECT::agent.AgentDeveloperSessionCheckpoints",
            normalized,
            StringComparison.OrdinalIgnoreCase);

        Assert.Contains(
            "CREATE TABLE agent.AgentDeveloperSessionResults",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT UQ_AgentDeveloperSessionCheckpoints_Generation UNIQUE NONCLUSTERED (SessionId, SessionGeneration)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PatchPayload nvarchar(max) NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "PatchHash char(64) COLLATE Latin1_General_100_BIN2 NOT NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "LastLeaseOwner nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT PK_AgentDeveloperSessionResults PRIMARY KEY CLUSTERED (SessionId)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT FK_AgentDeveloperSessionResults_CheckpointGeneration FOREIGN KEY (SessionId, SessionGeneration) REFERENCES agent.AgentDeveloperSessionCheckpoints(SessionId, SessionGeneration)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionResults_SchemaVersion CHECK (SchemaVersion > 0)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionResults_HashFormat CHECK",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionResults_PayloadLimit CHECK ( DATALENGTH(PatchPayload) <= 4000000 )",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentDeveloperSessionResults_Fencing CHECK (LastFencingToken > 0)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT SELECT, INSERT ON OBJECT::agent.AgentDeveloperSessionResults TO coding_agent_runtime",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT UPDATE ON OBJECT::agent.AgentDeveloperSessionResults",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT DELETE ON OBJECT::agent.AgentDeveloperSessionResults",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT ALTER ON OBJECT::agent.AgentDeveloperSessionResults",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "GRANT CONTROL ON OBJECT::agent.AgentDeveloperSessionResults",
            normalized,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MarkCompleted_SemanticallyInvalidArtifactFailsBeforeOpeningSqlConnection()
    {
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        var lease = new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            1,
            "developer-worker-a",
            11,
            "worker/v1",
            "orchestrator/v1",
            8);
        var store = new SqlServerDeveloperSessionCheckpointStore(
            "Server=127.0.0.1,1;Database=unreachable;User ID=invalid;Password=invalid;" +
            "Encrypt=False;Connect Timeout=1");

        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.MarkCompletedAsync(
                lease,
                Guid.NewGuid(),
                Guid.NewGuid(),
                CreateSemanticallyInvalidLegacyCompletionArtifact()));
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_CreatesAndIdempotentlyAcquiresAcrossStoreInstances()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var firstStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var secondStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);

        var created = await firstStore.GetOrCreateAsync(foundation.Lease, definition);
        var acquired = await secondStore.GetOrCreateAsync(foundation.Lease, definition);

        Assert.True(firstStore.IsDurabilityEnabled);
        Assert.Equal(DeveloperSessionCheckpointState.Prepared, created.State);
        Assert.Equal(definition, created.Definition);
        Assert.Equal(DeveloperToolSessionContractProtocol.Current, created.Definition.ToolSessionContract);
        Assert.Equal(foundation.Lease.LeaseOwner, created.LastLeaseOwner);
        Assert.Equal(foundation.Lease.FencingToken, created.LastFencingToken);
        Assert.Equal(created, acquired);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentDeveloperSessionCheckpoints;"));
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_PersistedToolSessionContractMustExactlyMatchProposedCurrentContract()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        var driftedCatalog = Hash("drifted-tool-catalog");
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentDeveloperSessionCheckpoints
            SET ToolCatalogSha256 = @ToolCatalogSha256
            WHERE SessionId = @SessionId;
            """,
            new SqlParameter("@ToolCatalogSha256", SqlDbType.Char, 64) { Value = driftedCatalog },
            new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = definition.SessionId });

        await Assert.ThrowsAsync<DeveloperToolSessionContractCompatibilityException>(() =>
            store.GetOrCreateAsync(foundation.Lease, definition));

        Assert.Equal(
            driftedCatalog,
            await ScalarAsync<string>(
                connectionString,
                $"SELECT ToolCatalogSha256 FROM agent.AgentDeveloperSessionCheckpoints WHERE SessionId = '{definition.SessionId:D}';"));
    }

    [SqlServerConfiguredFact]
    public async Task GetExisting_LegacyAllNullToolSessionContractRemainsUnknownAndCannotBeBackfilled()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentDeveloperSessionCheckpoints
            SET ToolSessionContractSchemaVersion = NULL,
                ToolSessionProtocolId = NULL,
                ToolSessionProviderId = NULL,
                ToolCatalogSha256 = NULL
            WHERE SessionId = @SessionId;
            """,
            new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = definition.SessionId });

        var legacy = await store.GetExistingAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);

        Assert.NotNull(legacy);
        Assert.Null(legacy.Definition.ToolSessionContract);
        await Assert.ThrowsAsync<DeveloperToolSessionContractCompatibilityException>(() =>
            store.GetOrCreateAsync(foundation.Lease, definition));
        Assert.Equal(
            1,
            await ScalarAsync<int>(
                connectionString,
                """
                SELECT COUNT(*)
                FROM agent.AgentDeveloperSessionCheckpoints
                WHERE ToolSessionContractSchemaVersion IS NULL
                  AND ToolSessionProtocolId IS NULL
                  AND ToolSessionProviderId IS NULL
                  AND ToolCatalogSha256 IS NULL;
                """));
    }

    [SqlServerConfiguredFact]
    public async Task GetExisting_PartialToolSessionContractFailsClosedWhenConstraintWasBypassed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints
                NOCHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;
            UPDATE agent.AgentDeveloperSessionCheckpoints
            SET ToolSessionProviderId = NULL
            WHERE SessionId = @SessionId;
            """,
            new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = definition.SessionId });

        await Assert.ThrowsAsync<DeveloperToolSessionContractIntegrityException>(() =>
            store.GetExistingAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration));
    }

    [SqlServerConfiguredFact]
    public async Task GetExisting_InvalidCompleteToolSessionContractFailsClosedWhenConstraintWasBypassed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints
                NOCHECK CONSTRAINT CK_AgentDeveloperSessionCheckpoints_ToolSessionContract;
            UPDATE agent.AgentDeveloperSessionCheckpoints
            SET ToolSessionProtocolId = N'codingagent-tool-session/v2'
            WHERE SessionId = @SessionId;
            """,
            new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = definition.SessionId });

        await Assert.ThrowsAsync<DeveloperToolSessionContractIntegrityException>(() =>
            store.GetExistingAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration));
    }

    [SqlServerConfiguredFact]
    public async Task ToolSessionContractConstraint_RejectsPartialEnvelope()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);

        var exception = await Assert.ThrowsAsync<SqlException>(() =>
            ExecuteAsync(
                connectionString,
                """
                UPDATE agent.AgentDeveloperSessionCheckpoints
                SET ToolSessionProviderId = NULL
                WHERE SessionId = @SessionId;
                """,
                new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = definition.SessionId }));

        Assert.Equal(547, exception.Number);
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_HigherFenceTakesOverExistingLogicalSession()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var firstStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var secondStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await firstStore.GetOrCreateAsync(foundation.Lease, definition);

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

        var acquired = await secondStore.GetOrCreateAsync(takeover, definition);
        var duplicateAcquire = await firstStore.GetOrCreateAsync(takeover, definition);

        Assert.Equal(DeveloperSessionCheckpointState.Prepared, acquired.State);
        Assert.Equal(definition, acquired.Definition);
        Assert.Equal(takeover.LeaseOwner, acquired.LastLeaseOwner);
        Assert.Equal(takeover.FencingToken, acquired.LastFencingToken);
        Assert.Equal(acquired, duplicateAcquire);
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_RejectsParentBaselineDriftWithoutChangingFrozenBaseline()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var created = await store.GetOrCreateAsync(foundation.Lease, definition);
        var drifted = definition with
        {
            ParentBaselineFingerprint = Hash("changed-parent-baseline")
        };

        var exception = await Assert.ThrowsAsync<DeveloperSessionBaselineDriftException>(() =>
            store.GetOrCreateAsync(foundation.Lease, drifted));

        Assert.Equal(definition.ParentBaselineFingerprint, exception.ExpectedFingerprint);
        Assert.Equal(drifted.ParentBaselineFingerprint, exception.ActualFingerprint);
        Assert.Equal(created, await store.GetOrCreateAsync(foundation.Lease, definition));
        Assert.Equal(definition.ParentBaselineFingerprint, await ScalarAsync<string>(
            connectionString,
            "SELECT ParentBaselineFingerprint FROM agent.AgentDeveloperSessionCheckpoints;"));
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_RejectsStaleFenceAndSameFenceDifferentOwner()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);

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
        await store.GetOrCreateAsync(takeover, definition);

        await SetJobLeaseAsync(
            connectionString,
            foundation.Lease.JobId,
            foundation.Lease.LeaseOwner,
            foundation.Lease.FencingToken,
            expiresInMinutes: 5);
        await Assert.ThrowsAsync<DeveloperSessionCheckpointConcurrencyException>(() =>
            store.GetOrCreateAsync(foundation.Lease, definition));

        var sameFenceDifferentOwner = takeover with { LeaseOwner = "developer-worker-3" };
        await SetJobLeaseAsync(
            connectionString,
            sameFenceDifferentOwner.JobId,
            sameFenceDifferentOwner.LeaseOwner,
            sameFenceDifferentOwner.FencingToken,
            expiresInMinutes: 5);
        await Assert.ThrowsAsync<DeveloperSessionCheckpointConcurrencyException>(() =>
            store.GetOrCreateAsync(sameFenceDifferentOwner, definition));
    }

    [SqlServerConfiguredFact]
    public async Task Lifecycle_TransitionsPreparedToMaterializedToCompletedIdempotently()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var firstStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var secondStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var prepared = await firstStore.GetOrCreateAsync(foundation.Lease, definition);

        var materialized = await firstStore.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);
        var duplicateMaterialized = await secondStore.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);
        var completed = await secondStore.MarkCompletedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
                CreateCompletionArtifact());
        var duplicateCompleted = await firstStore.MarkCompletedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
                CreateCompletionArtifact());
        var completedAfterLateMaterialize = await firstStore.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);

        Assert.Equal(DeveloperSessionCheckpointState.Prepared, prepared.State);
        Assert.Equal(DeveloperSessionCheckpointState.Materialized, materialized.State);
        Assert.Equal(materialized, duplicateMaterialized);
        Assert.Equal(DeveloperSessionCheckpointState.Completed, completed.State);
        Assert.Equal(completed, duplicateCompleted);
        Assert.Equal(completed, completedAfterLateMaterialize);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentDeveloperSessionCheckpoints
            WHERE State = 2
              AND MaterializedAt IS NOT NULL
              AND CompletedAt IS NOT NULL
              AND ManualRecoveryAt IS NULL
              AND FailureClass IS NULL
              AND ErrorCode IS NULL;
            """));
    }

    [SqlServerConfiguredFact]
    public async Task PreparedAbort_IsTerminalIdempotentAndRetainsLowSensitivityReason()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);

        var aborted = await store.MarkAbortedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            "agent-abort");
        var duplicate = await store.MarkAbortedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            "different-retry-reason");
        var changedBaseline = definition with
        {
            ParentBaselineFingerprint = Hash("changed-after-terminal-abort")
        };
        var reacquired = await store.GetOrCreateAsync(foundation.Lease, changedBaseline);

        Assert.Equal(DeveloperSessionCheckpointState.Aborted, aborted.State);
        Assert.Equal("agent-abort", aborted.TerminationReason);
        Assert.Equal(aborted, duplicate);
        Assert.Equal(aborted, reacquired);
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkCompletedAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration,
                CreateCompletionArtifact()));
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkManualRecoveryAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration,
                "operator-override"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentDeveloperSessionCheckpoints
            WHERE State = 4
              AND TerminationCode = N'agent-abort'
              AND AbortedAt IS NOT NULL
              AND MaterializedAt IS NULL
              AND CompletedAt IS NULL
              AND FailureClass IS NULL
              AND ErrorCode IS NULL;
            """));
    }

    [SqlServerConfiguredFact]
    public async Task MaterializedAbort_RetainsMaterializationEvidence()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);

        var aborted = await store.MarkAbortedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            "agent-abort-after-materialization");

        Assert.Equal(DeveloperSessionCheckpointState.Aborted, aborted.State);
        Assert.Equal("agent-abort-after-materialization", aborted.TerminationReason);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentDeveloperSessionCheckpoints
            WHERE State = 4
              AND TerminationCode = N'agent-abort-after-materialization'
              AND AbortedAt IS NOT NULL
              AND MaterializedAt IS NOT NULL
              AND CompletedAt IS NULL
              AND FailureClass IS NULL
              AND ErrorCode IS NULL;
            """));
    }
    [SqlServerConfiguredFact]
    public async Task ManualRecovery_IsFrozenAndCannotReturnToAutomaticLifecycle()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);

        var manual = await store.MarkManualRecoveryAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            "materialized-baseline-mismatch");
        var duplicateWithDifferentReason = await store.MarkManualRecoveryAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            "different-reason-must-not-replace-frozen-evidence");
        var reacquired = await store.GetOrCreateAsync(foundation.Lease, definition);

        Assert.Equal(DeveloperSessionCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("materialized-baseline-mismatch", manual.ManualRecoveryReason);
        Assert.Equal(manual, duplicateWithDifferentReason);
        Assert.Equal(manual, reacquired);
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkMaterializedAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration));
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkCompletedAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration,
                CreateCompletionArtifact()));
        Assert.Equal("developer-session-checkpoint", await ScalarAsync<string>(
            connectionString,
            "SELECT FailureClass FROM agent.AgentDeveloperSessionCheckpoints;"));
        Assert.Equal("materialized-baseline-mismatch", await ScalarAsync<string>(
            connectionString,
            "SELECT ErrorCode FROM agent.AgentDeveloperSessionCheckpoints;"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentDeveloperSessionCheckpoints
            WHERE State = 3
              AND MaterializedAt IS NOT NULL
              AND CompletedAt IS NULL
              AND ManualRecoveryAt IS NOT NULL;
            """));
    }

    [SqlServerConfiguredFact]
    public async Task CompletionArtifact_FirstWriteWinsAndConflictingRetryFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var artifact = CreateCompletionArtifact("first-committed-patch");
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);

        var completed = await store.MarkCompletedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            artifact);
        var duplicate = await store.MarkCompletedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            artifact);
        var conflict = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.MarkCompletedAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration,
                CreateCompletionArtifact("conflicting-patch")));

        Assert.Equal(DeveloperSessionCheckpointState.Completed, completed.State);
        Assert.Equal(artifact, completed.CompletionArtifact);
        Assert.Equal(completed, duplicate);
        Assert.Contains("first committed", conflict.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentDeveloperSessionResults;"));
        Assert.Equal(artifact.PatchPayload, await ScalarAsync<string>(
            connectionString,
            "SELECT PatchPayload FROM agent.AgentDeveloperSessionResults;"));
        Assert.Equal(artifact.PatchHash, await ScalarAsync<string>(
            connectionString,
            "SELECT PatchHash FROM agent.AgentDeveloperSessionResults;"));
    }

    [SqlServerConfiguredFact]
    public async Task CompletionArtifact_HigherFenceTakeoverReplaysFirstWriteWithoutMutatingResultEvidence()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var firstStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var secondStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var artifact = CreateCompletionArtifact("persisted-before-takeover");
        await firstStore.GetOrCreateAsync(foundation.Lease, definition);
        await firstStore.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);
        await firstStore.MarkCompletedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            artifact);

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

        var recovered = await secondStore.GetExistingAsync(
            takeover,
            definition.SessionId,
            definition.SessionGeneration);
        var duplicate = await secondStore.MarkCompletedAsync(
            takeover,
            definition.SessionId,
            definition.SessionGeneration,
            artifact);

        Assert.NotNull(recovered);
        Assert.Equal(DeveloperSessionCheckpointState.Completed, recovered.State);
        Assert.Equal(artifact, recovered.CompletionArtifact);
        Assert.Equal(takeover.LeaseOwner, recovered.LastLeaseOwner);
        Assert.Equal(takeover.FencingToken, recovered.LastFencingToken);
        Assert.Equal(recovered, duplicate);
        Assert.Equal(foundation.Lease.LeaseOwner, await ScalarAsync<string>(
            connectionString,
            "SELECT LastLeaseOwner FROM agent.AgentDeveloperSessionResults;"));
        Assert.Equal(foundation.Lease.FencingToken, await ScalarAsync<long>(
            connectionString,
            "SELECT LastFencingToken FROM agent.AgentDeveloperSessionResults;"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentDeveloperSessionResults;"));
    }

    [SqlServerConfiguredFact]
    public async Task GetExisting_CompletedCheckpointMissingArtifactFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);
        await ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentDeveloperSessionCheckpoints
            SET State = 2, CompletedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
            WHERE SessionId = @SessionId;
            """,
            new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = definition.SessionId });

        var exception = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.GetExistingAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration));

        Assert.Contains("missing", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task GetExisting_NonCompletedCheckpointWithArtifactFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var artifact = CreateCompletionArtifact("unexpected-before-completed");
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);
        await InsertCompletionArtifactRowAsync(
            connectionString,
            foundation.Lease,
            definition,
            artifact);

        var exception = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.GetExistingAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration));

        Assert.Contains("non-completed", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task GetExisting_ArtifactGenerationMismatchFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);
        await store.MarkCompletedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            CreateCompletionArtifact());
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentDeveloperSessionResults
                NOCHECK CONSTRAINT FK_AgentDeveloperSessionResults_CheckpointGeneration;
            UPDATE agent.AgentDeveloperSessionResults
            SET SessionGeneration = @CorruptGeneration
            WHERE SessionId = @SessionId;
            """,
            new SqlParameter("@CorruptGeneration", SqlDbType.UniqueIdentifier) { Value = Guid.NewGuid() },
            new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = definition.SessionId });

        var exception = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.GetExistingAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration));

        Assert.Contains("generation", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task MarkCompleted_ConcurrentSameArtifactCommitsExactlyOneResultRow()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var firstStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var secondStore = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var artifact = CreateCompletionArtifact("concurrent-completion");
        await firstStore.GetOrCreateAsync(foundation.Lease, definition);
        await firstStore.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);

        var completions = await Task.WhenAll(
            firstStore.MarkCompletedAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration,
                artifact),
            secondStore.MarkCompletedAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration,
                artifact));

        Assert.All(completions, completion =>
        {
            Assert.Equal(DeveloperSessionCheckpointState.Completed, completion.State);
            Assert.Equal(artifact, completion.CompletionArtifact);
        });
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentDeveloperSessionResults;"));
    }

    [SqlServerConfiguredFact]
    public async Task MarkCompleted_CheckpointUpdateFailureRollsBackInsertedArtifact()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentDeveloperSessionCheckpoints WITH CHECK ADD
                CONSTRAINT CK_Test_RejectCompleted CHECK (State <> 2);
            """);

        await Assert.ThrowsAsync<SqlException>(() =>
            store.MarkCompletedAsync(
                foundation.Lease,
                definition.SessionId,
                definition.SessionGeneration,
                CreateCompletionArtifact("must-roll-back")));

        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentDeveloperSessionResults;"));
        Assert.Equal((int)DeveloperSessionCheckpointState.Materialized, await ScalarAsync<int>(
            connectionString,
            "SELECT State FROM agent.AgentDeveloperSessionCheckpoints;"));
    }

    [SqlServerConfiguredFact]
    public async Task GetOrCreate_RejectsDuplicateNodeAndSessionIdentityConflicts()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var definition = CreateDefinition(foundation);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        await store.GetOrCreateAsync(foundation.Lease, definition);

        var duplicateNode = definition with
        {
            SessionId = Guid.NewGuid(),
            SessionGeneration = Guid.NewGuid()
        };
        var duplicateNodeException = await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.GetOrCreateAsync(foundation.Lease, duplicateNode));
        Assert.Contains(
            "already assigned",
            duplicateNodeException.Message,
            StringComparison.OrdinalIgnoreCase);

        var conflictingSession = definition with { NodeKeyHash = Hash("different-developer-node") };
        var conflictingSessionException = await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.GetOrCreateAsync(foundation.Lease, conflictingSession));
        Assert.Contains(
            "conflicts with the durable checkpoint",
            conflictingSessionException.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentDeveloperSessionCheckpoints;"));
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_ConvergesPreparedAndMaterializedSessionsBeforeManualRecoveryTerminalCommit()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var journalLease = CreateJournalLease(foundation.Lease);
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var preparedDefinition = CreateDefinition(foundation);
        var materializedDefinition = CreateDefinition(foundation) with
        {
            SessionId = Guid.NewGuid(),
            SessionGeneration = Guid.NewGuid(),
            NodeKeyHash = Hash("materialized-finalization:" + foundation.Lease.RunAttemptId)
        };
        await store.GetOrCreateAsync(foundation.Lease, preparedDefinition);
        await store.GetOrCreateAsync(foundation.Lease, materializedDefinition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            materializedDefinition.SessionId,
            materializedDefinition.SessionGeneration);
        await repository.BeginRunAttemptFinalizationAsync(
            journalLease,
            foundation.Lease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Succeeded));

        var convergence = await store.ConvergeRunAttemptDeveloperSessionsAsync(
            journalLease,
            foundation.Lease.RunAttemptId);

        Assert.Equal(1, convergence.PreparedAbortedCount);
        Assert.Equal(1, convergence.MaterializedManualRecoveryCount);
        Assert.Equal(0, convergence.ExistingFinalizationAbortCount);
        Assert.Equal(0, convergence.ExistingManualRecoveryCount);
        Assert.True(convergence.RequiresManualRecovery(RunAttemptStatus.Succeeded));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentDeveloperSessionCheckpoints
            WHERE State = 4
              AND TerminationCode = N'run_finalization_not_materialized'
              AND MaterializedAt IS NULL
              AND CompletedAt IS NULL
              AND AbortedAt IS NOT NULL;
            """));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            """
            SELECT COUNT(*)
            FROM agent.AgentDeveloperSessionCheckpoints
            WHERE State = 3
              AND FailureClass = N'developer-session-checkpoint'
              AND ErrorCode = N'materialized_session_unfinished'
              AND MaterializedAt IS NOT NULL
              AND CompletedAt IS NULL
              AND ManualRecoveryAt IS NOT NULL;
            """));
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkCompletedAsync(
                foundation.Lease,
                materializedDefinition.SessionId,
                materializedDefinition.SessionGeneration,
                CreateCompletionArtifact()));
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionRunAttemptAsync(
                journalLease,
                foundation.Lease.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Succeeded)));

        await repository.BeginRunAttemptFinalizationAsync(
            journalLease,
            foundation.Lease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.ManualRecovery));
        var terminal = await repository.TransitionRunAttemptAsync(
            journalLease,
            foundation.Lease.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        var replayed = await store.ConvergeRunAttemptDeveloperSessionsAsync(
            journalLease,
            foundation.Lease.RunAttemptId);

        Assert.Equal(RunAttemptStatus.ManualRecovery, terminal.Status);
        Assert.Equal(0, replayed.PreparedAbortedCount);
        Assert.Equal(0, replayed.MaterializedManualRecoveryCount);
        Assert.Equal(1, replayed.ExistingFinalizationAbortCount);
        Assert.Equal(1, replayed.ExistingManualRecoveryCount);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_RejectsTerminalCommitUntilPreparedSessionIsDeterministicallyAborted()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var journalLease = CreateJournalLease(foundation.Lease);
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await repository.BeginRunAttemptFinalizationAsync(
            journalLease,
            foundation.Lease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));

        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            repository.TransitionRunAttemptAsync(
                journalLease,
                foundation.Lease.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Failed)));

        var convergence = await store.ConvergeRunAttemptDeveloperSessionsAsync(
            journalLease,
            foundation.Lease.RunAttemptId);
        var terminal = await repository.TransitionRunAttemptAsync(
            journalLease,
            foundation.Lease.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Failed));

        Assert.Equal(1, convergence.PreparedAbortedCount);
        Assert.False(convergence.RequiresManualRecovery(RunAttemptStatus.Failed));
        Assert.Equal(RunAttemptStatus.Failed, terminal.Status);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_AllowsSucceededTerminalCommitForCompletedSessionWithCompletedStepsAndArtifact()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString);
        var journalLease = CreateJournalLease(foundation.Lease);
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        var store = new SqlServerDeveloperSessionCheckpointStore(connectionString);
        var definition = CreateDefinition(foundation);
        await store.GetOrCreateAsync(foundation.Lease, definition);
        await store.MarkMaterializedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration);
        await store.MarkCompletedAsync(
            foundation.Lease,
            definition.SessionId,
            definition.SessionGeneration,
            CreateCompletionArtifact());
        await repository.BeginRunAttemptFinalizationAsync(
            journalLease,
            foundation.Lease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Succeeded));

        var convergence = await store.ConvergeRunAttemptDeveloperSessionsAsync(
            journalLease,
            foundation.Lease.RunAttemptId);
        var terminal = await repository.TransitionRunAttemptAsync(
            journalLease,
            foundation.Lease.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Succeeded));

        Assert.Equal(new RunAttemptDeveloperSessionConvergence(0, 0, 0, 0), convergence);
        Assert.Equal(RunAttemptStatus.Succeeded, terminal.Status);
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

        var lease = new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            1,
            journalLease.LeaseOwner,
            journalLease.FencingToken,
            journalLease.WorkerVersion,
            journalLease.OrchestratorVersion,
            1);
        var parentWorkspace = CreateParentWorkspaceDefinition(lease);
        await new SqlServerWorkspaceCheckpointStore(connectionString).GetOrCreateAsync(lease, parentWorkspace);
        return new Foundation(lease, parentWorkspace);
    }

    private static ActionJournalLease CreateJournalLease(AgentJournalExecutionLease lease) =>
        new(
            lease.JobId,
            lease.LeaseOwner,
            lease.FencingToken,
            lease.WorkerVersion,
            lease.OrchestratorVersion);

    private static DeveloperSessionCheckpointDefinition CreateDefinition(Foundation foundation) =>
        new()
        {
            JobId = foundation.Lease.JobId,
            RunId = foundation.Lease.RunId,
            RunAttemptId = foundation.Lease.RunAttemptId,
            AttemptNo = foundation.Lease.AttemptNo,
            SessionId = Guid.NewGuid(),
            SessionGeneration = Guid.NewGuid(),
            ParentWorkspaceId = foundation.ParentWorkspace.WorkspaceId,
            ParentWorkspaceGeneration = foundation.ParentWorkspace.Generation,
            NodeKeyHash = Hash("developer-node:" + foundation.Lease.RunAttemptId),
            ParentBaselineFingerprint = Hash("parent-baseline:" + foundation.Lease.RunAttemptId),
            FingerprintSchemaVersion = 1,
            ToolSessionContract = DeveloperToolSessionContractProtocol.Current
        };

    private static WorkspaceCheckpointDefinition CreateParentWorkspaceDefinition(
        AgentJournalExecutionLease lease)
    {
        var identity = lease.RunAttemptId.ToString("N");
        return new WorkspaceCheckpointDefinition
        {
            JobId = lease.JobId,
            RunId = lease.RunId,
            RunAttemptId = lease.RunAttemptId,
            AttemptNo = lease.AttemptNo,
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid(),
            CanonicalRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "developer-parent", identity)),
            CanonicalSourcePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "developer-source", identity)),
            SourceIdentity = Hash("developer-source:" + lease.RunAttemptId),
            Kind = WorkspaceIsolationKind.RestrictedCopy,
            ProjectRelativePath = ".",
            SourceStatus = string.Empty
        };
    }

    private static Task InsertCompletionArtifactRowAsync(
        string connectionString,
        AgentJournalExecutionLease lease,
        DeveloperSessionCheckpointDefinition definition,
        DeveloperSessionCompletionArtifact artifact) =>
        ExecuteAsync(
            connectionString,
            """
            INSERT agent.AgentDeveloperSessionResults
            (
                SessionId, SessionGeneration, SchemaVersion, PatchPayload, PatchHash,
                LastLeaseOwner, LastFencingToken, CreatedAt
            )
            VALUES
            (
                @SessionId, @SessionGeneration, @SchemaVersion, @PatchPayload, @PatchHash,
                @LeaseOwner, @FencingToken, SYSUTCDATETIME()
            );
            """,
            new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier) { Value = definition.SessionId },
            new SqlParameter("@SessionGeneration", SqlDbType.UniqueIdentifier)
            {
                Value = definition.SessionGeneration
            },
            new SqlParameter("@SchemaVersion", SqlDbType.SmallInt) { Value = artifact.SchemaVersion },
            new SqlParameter("@PatchPayload", SqlDbType.NVarChar, -1) { Value = artifact.PatchPayload },
            new SqlParameter("@PatchHash", SqlDbType.Char, 64) { Value = artifact.PatchHash },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = lease.LeaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });

    private static Task InsertLeasedJobAsync(string connectionString, ActionJournalLease lease) =>
        ExecuteAsync(
            connectionString,
            """
            INSERT agent.AgentJobs
            (
                JobId, Status, Payload, CreatedAt, UpdatedAt, CancellationRequested,
                LeaseOwner, LeaseExpiresAt, FencingToken, IdempotencyKeyHash, IdempotencyRequestHash
            )
            VALUES
            (
                @JobId, 1, N'{}', SYSUTCDATETIME(), SYSUTCDATETIME(), 0,
                @LeaseOwner, DATEADD(minute, 5, SYSUTCDATETIME()), @FencingToken, NULL, NULL
            );
            """,
            new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = lease.JobId },
            new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = lease.LeaseOwner },
            new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = lease.FencingToken });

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

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record Foundation(
        AgentJournalExecutionLease Lease,
        WorkspaceCheckpointDefinition ParentWorkspace);
    private static DeveloperSessionCompletionArtifact CreateCompletionArtifact(string summary = "completed") =>
        DeveloperSessionCompletionArtifactProtocol.Create(new CodePatch
        {
            WorkItemId = "work-item",
            AuthorRole = "developer",
            Summary = summary
        });

    private static DeveloperSessionCompletionArtifact CreateSemanticallyInvalidLegacyCompletionArtifact()
    {
        var payload = CanonicalJsonV1.Serialize(new CodePatch
        {
            WorkItemId = "work-item",
            AuthorRole = "developer",
            Summary = "canonical envelope with unsafe path",
            Changes =
            [
                new FilePatch
                {
                    FilePath = "src/file.cs:stream",
                    Operation = PatchOperation.Create,
                    NewContent = "content"
                }
            ]
        });
        return new DeveloperSessionCompletionArtifact
        {
            SchemaVersion = DeveloperSessionCompletionArtifactProtocol.LegacyNormalizedSchemaVersion,
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };
    }

}

