using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed partial class SqlServerLlmOperationStoreTests(SqlServerAgentJobStoreDatabase database)
{
    [Fact]
    public void SchemaScript_DefinesLlmTablesBudgetLogicalKeyAndMinimalRuntimePermissions()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalized = Regex.Replace(script, @"\s+", " ");

        Assert.Contains("CREATE TABLE agent.AgentLlmOperations", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CREATE TABLE agent.AgentLlmDispatchAttempts", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MaxLlmDispatches int NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AuthorizedLlmDispatches int NOT NULL", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CONSTRAINT CK_AgentRunAttempts_LlmBudget CHECK", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT UQ_AgentLlmOperations_LogicalKey UNIQUE NONCLUSTERED (RunAttemptId, NodeKey, ActionKey)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT PK_AgentLlmDispatchAttempts PRIMARY KEY CLUSTERED (OperationId, DispatchNo)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentLlmOperations_ParsedResponseSize CHECK (ParsedResponse IS NULL OR DATALENGTH(ParsedResponse) <= 4000000)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CONSTRAINT CK_AgentLlmDispatchAttempts_RawResponseSize CHECK (RawResponse IS NULL OR DATALENGTH(RawResponse) <= 4000000)",
            normalized,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LEN(ParsedResponse)", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LEN(RawResponse)", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CREATE OR ALTER TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "i.AuthorizedLlmDispatches > d.AuthorizedLlmDispatches",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "i.DeadlineAt <= SYSUTCDATETIME()",
            script,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "THROW 51045, 'Cannot authorize an LLM dispatch after the durable run-attempt deadline.'",
            script,
            StringComparison.OrdinalIgnoreCase);

        var beginTransactionIndex = script.IndexOf("BEGIN TRANSACTION;", StringComparison.OrdinalIgnoreCase);
        var triggerIndex = script.IndexOf(
            "CREATE OR ALTER TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline",
            StringComparison.OrdinalIgnoreCase);
        var commitTransactionIndex = script.IndexOf("COMMIT TRANSACTION;", StringComparison.OrdinalIgnoreCase);
        Assert.True(beginTransactionIndex >= 0);
        Assert.True(triggerIndex > beginTransactionIndex);
        Assert.True(commitTransactionIndex > triggerIndex);
        Assert.Matches(
            @"(?is)GO\s+CREATE OR ALTER TRIGGER agent\.TR_AgentRunAttempts_EnforceLlmDispatchDeadline.*?END;\s+GO\s+COMMIT TRANSACTION;\s+GO",
            script);

        var grants = script
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("GRANT ", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var expectedLlmGrants = new[]
        {
            "GRANT SELECT, INSERT ON OBJECT::agent.AgentRunAttempts TO coding_agent_runtime;",
            "GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentLlmOperations TO coding_agent_runtime;",
            "GRANT SELECT, INSERT ON OBJECT::agent.AgentLlmDispatchAttempts TO coding_agent_runtime;",
            "GRANT EXECUTE ON OBJECT::agent.FreezeAgentRunAttemptLlmBudget TO coding_agent_runtime;"
        };
        foreach (var expected in expectedLlmGrants)
            Assert.Contains(grants, line => string.Equals(line, expected, StringComparison.OrdinalIgnoreCase));

        Assert.Contains("REVOKE UPDATE ON OBJECT::agent.AgentRunAttempts FROM coding_agent_runtime;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("REVOKE UPDATE ON OBJECT::agent.AgentLlmDispatchAttempts FROM coding_agent_runtime;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GRANT UPDATE ( Status, FinalizationTargetStatus, FinalizationStartedAt, WorkerVersion, LeaseOwner, LeaseExpiresAt, FencingToken, AuthorizedLlmDispatches, ReservedLlmInputTokens, ReservedLlmOutputTokens, ReservedLlmTotalTokens, ConsumedLlmInputTokens, ConsumedLlmOutputTokens, ConsumedLlmTotalTokens, UpdatedAt, CompletedAt ) ON OBJECT::agent.AgentRunAttempts TO coding_agent_runtime;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GRANT UPDATE ( Status, TokenAccountingState, InputTokens, OutputTokens, TotalTokens, TokenUsageSettledAt, RawResponse, RawResponseHash, FailureClass, ErrorCode, LastLeaseOwner, LastFencingToken, ObservedAt, CompletedAt ) ON OBJECT::agent.AgentLlmDispatchAttempts TO coding_agent_runtime;", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentRunAttempts", normalized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT SELECT, INSERT, UPDATE ON OBJECT::agent.AgentLlmDispatchAttempts", normalized, StringComparison.OrdinalIgnoreCase);

        var llmObjectGrants = grants
            .Where(line => line.EndsWith("TO coding_agent_runtime;", StringComparison.OrdinalIgnoreCase) &&
                           (line.Contains("AgentRunAttempts", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("AgentLlm", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        Assert.Equal(3, llmObjectGrants.Length);
        Assert.DoesNotContain(llmObjectGrants, line =>
            Regex.IsMatch(line, @"\b(ALTER|CONTROL|DELETE|EXECUTE)\b", RegexOptions.IgnoreCase));
        Assert.DoesNotContain(grants, line =>
            line.Contains("ON SCHEMA::agent", StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith("GRANT VIEW DEFINITION ", StringComparison.OrdinalIgnoreCase));
    }

    [SqlServerConfiguredFact]
    public async Task GetOrPrepareAndGetByLogicalKey_RoundTripAndRejectDefinitionDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 3);
        var first = new SqlServerLlmOperationStore(connectionString);
        var second = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "roundtrip");

        var prepared = await first.GetOrPrepareAsync(foundation.LlmLease, definition);
        var loaded = await second.GetByLogicalKeyAsync(
            foundation.LlmLease,
            definition.NodeKey,
            definition.ActionKey);
        var replayed = await second.GetOrPrepareAsync(foundation.LlmLease, definition);

        Assert.NotNull(loaded);
        AssertPreparedSnapshot(prepared, foundation.LlmLease, definition);
        AssertPreparedSnapshot(loaded!, foundation.LlmLease, definition);
        AssertPreparedSnapshot(replayed, foundation.LlmLease, definition);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentLlmOperations;"));

        var driftedInputHash = Hash("roundtrip-drift");
        var drifted = definition with
        {
            OperationId = OperationIdentity.CreateOperationId(
                foundation.LlmLease.RunAttemptId,
                definition.NodeKey,
                definition.ActionKey,
                definition.ActionType,
                driftedInputHash),
            InputHash = driftedInputHash
        };
        var exception = await Assert.ThrowsAsync<DurableOperationDeterminismException>(
            () => first.GetOrPrepareAsync(foundation.LlmLease, drifted));
        Assert.Contains(nameof(LlmOperationDefinition.InputHash), exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentLlmOperations;"));
    }

    [SqlServerConfiguredFact]
    public async Task DurableDeadline_RollsBackNewLlmAuthorizationButAllowsObservationAndVerification()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var store = new SqlServerLlmOperationStore(connectionString);

        var deniedFoundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var deniedDefinition = CreateDefinition(
            deniedFoundation.LlmLease.RunAttemptId,
            "deadline-denied");
        await store.GetOrPrepareAsync(deniedFoundation.LlmLease, deniedDefinition);
        await ExpireRunAttemptAsync(connectionString, deniedFoundation.LlmLease.RunAttemptId);

        var deadline = await Assert.ThrowsAsync<DurableOperationDeadlineExceededException>(() =>
            store.AuthorizeDispatchAsync(
                deniedFoundation.LlmLease,
                deniedDefinition.OperationId,
                CreateDispatchAttempt()));
        Assert.Equal(51045, Assert.IsType<SqlException>(deadline.InnerException).Number);
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT AuthorizedLlmDispatches FROM agent.AgentRunAttempts WHERE RunAttemptId='{deniedFoundation.LlmLease.RunAttemptId}';"));
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentLlmDispatchAttempts WHERE OperationId='{deniedDefinition.OperationId}';"));
        Assert.Equal((int)LlmOperationStatus.Prepared, await ScalarAsync<int>(
            connectionString,
            $"SELECT Status FROM agent.AgentLlmOperations WHERE OperationId='{deniedDefinition.OperationId}';"));

        var observedFoundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var observedDefinition = CreateDefinition(
            observedFoundation.LlmLease.RunAttemptId,
            "deadline-observed");
        await store.GetOrPrepareAsync(observedFoundation.LlmLease, observedDefinition);
        var authorization = await store.AuthorizeDispatchAsync(
            observedFoundation.LlmLease,
            observedDefinition.OperationId,
            CreateDispatchAttempt());
        Assert.True(authorization.Authorized);
        await ExpireRunAttemptAsync(connectionString, observedFoundation.LlmLease.RunAttemptId);

        const string rawResponse = """{"answer":"observed-after-deadline"}""";
        var rawHash = Hash(rawResponse);
        var observed = await store.RecordRawResponseAsync(
            observedFoundation.LlmLease,
            observedDefinition.OperationId,
            authorization.DispatchNo,
            rawResponse,
            rawHash,
            CreateUsage());
        Assert.True(observed.WasNewlySettled);
        Assert.Equal(LlmOperationStatus.RawObserved, observed.Snapshot.Status);

        const string parsedResponse = """{"answer":"verified-after-deadline"}""";
        var verified = await store.VerifyAsync(
            observedFoundation.LlmLease,
            observedDefinition.OperationId,
            authorization.DispatchNo,
            parsedResponse,
            Hash(parsedResponse));
        Assert.Equal(LlmOperationStatus.Verified, verified.Status);
        Assert.Equal(LlmDispatchStatus.Accepted, Assert.Single(verified.Dispatches).Status);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT AuthorizedLlmDispatches FROM agent.AgentRunAttempts WHERE RunAttemptId='{observedFoundation.LlmLease.RunAttemptId}';"));
    }

    [SqlServerConfiguredFact]
    public async Task DeadlineTriggerMigration_PublishesAtomicallyBeforeCommit()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "deadline-migration-atomicity");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        await ExpireRunAttemptAsync(connectionString, foundation.LlmLease.RunAttemptId);
        await ExecuteAsync(
            connectionString,
            "DROP TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline;");

        var batches = Regex
            .Split(
                File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()),
                @"^\s*GO\s*(?:--.*)?$",
                RegexOptions.Multiline | RegexOptions.IgnoreCase)
            .Where(batch => !string.IsNullOrWhiteSpace(batch))
            .ToArray();
        var triggerBatchIndex = Array.FindIndex(
            batches,
            batch => batch.Contains(
                "CREATE OR ALTER TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline",
                StringComparison.OrdinalIgnoreCase));
        // Stored-procedure bodies also contain COMMIT TRANSACTION; only the standalone
        // migration batch publishes the trigger and releases the outer schema lock.
        var commitBatchIndex = Array.FindIndex(
            batches,
            triggerBatchIndex + 1,
            batch => string.Equals(
                batch.Trim(),
                "COMMIT TRANSACTION;",
                StringComparison.OrdinalIgnoreCase));
        Assert.True(triggerBatchIndex >= 0);
        Assert.True(commitBatchIndex > triggerBatchIndex);

        await using var migrationConnection = new SqlConnection(connectionString);
        await migrationConnection.OpenAsync();
        var committed = false;
        try
        {
            for (var batchIndex = 0; batchIndex <= triggerBatchIndex; batchIndex++)
            {
                await using var migrationCommand = migrationConnection.CreateCommand();
                migrationCommand.CommandText = batches[batchIndex];
                migrationCommand.CommandTimeout = 60;
                await migrationCommand.ExecuteNonQueryAsync();
            }

            await using (var transactionCountCommand = migrationConnection.CreateCommand())
            {
                transactionCountCommand.CommandText = "SELECT @@TRANCOUNT;";
                Assert.Equal(1, Convert.ToInt32(await transactionCountCommand.ExecuteScalarAsync()));
            }

            // Establish the session timeout before compiling the blocked UPDATE. An inline SET
            // can itself wait behind the migration's schema-modification lock during compilation.
            await using var blockedConnection = new SqlConnection(connectionString);
            await blockedConnection.OpenAsync();
            await using (var lockTimeoutCommand = blockedConnection.CreateCommand())
            {
                lockTimeoutCommand.CommandText = "SET LOCK_TIMEOUT 1000;";
                await lockTimeoutCommand.ExecuteNonQueryAsync();
            }

            var blocked = await Assert.ThrowsAsync<SqlException>(async () =>
            {
                await using var blockedUpdate = blockedConnection.CreateCommand();
                blockedUpdate.CommandTimeout = 10;
                blockedUpdate.CommandText = """
                UPDATE agent.AgentRunAttempts
                SET AuthorizedLlmDispatches = AuthorizedLlmDispatches + 1
                WHERE RunAttemptId = @RunAttemptId;
                """;
                blockedUpdate.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
                {
                    Value = foundation.LlmLease.RunAttemptId
                });
                await blockedUpdate.ExecuteNonQueryAsync();
            });
            Assert.Equal(1222, blocked.Number);

            await using (var commitCommand = migrationConnection.CreateCommand())
            {
                commitCommand.CommandText = batches[commitBatchIndex];
                await commitCommand.ExecuteNonQueryAsync();
                committed = true;
            }
        }
        finally
        {
            if (!committed && migrationConnection.State == ConnectionState.Open)
            {
                await using var rollbackCommand = migrationConnection.CreateCommand();
                rollbackCommand.CommandText = "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;";
                await rollbackCommand.ExecuteNonQueryAsync();
            }
        }

        var rejected = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentRunAttempts
            SET AuthorizedLlmDispatches = AuthorizedLlmDispatches + 1
            WHERE RunAttemptId = @RunAttemptId;
            """,
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = foundation.LlmLease.RunAttemptId
            }));
        Assert.Equal(51045, rejected.Number);
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT AuthorizedLlmDispatches FROM agent.AgentRunAttempts WHERE RunAttemptId='{foundation.LlmLease.RunAttemptId}';"));
    }

    [SqlServerConfiguredFact]
    public async Task AuthorizeDispatch_EnforcesBudgetAndDoesNotRefundAfterAuthorization()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var firstOperation = CreateDefinition(foundation.LlmLease.RunAttemptId, "budget-first");
        await store.GetOrPrepareAsync(foundation.LlmLease, firstOperation);

        var authorized = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            firstOperation.OperationId,
            CreateDispatchAttempt());
        Assert.True(authorized.Authorized);
        Assert.Equal(1, authorized.DispatchNo);
        Assert.Equal(1, authorized.AuthorizedDispatches);
        Assert.Equal(1, authorized.MaxLlmDispatches);
        Assert.Equal(LlmDispatchDenialReason.None, authorized.DenialReasons);

        var failed = await store.RecordDefinitiveFailureAsync(
            foundation.LlmLease,
            firstOperation.OperationId,
            authorized.DispatchNo,
            "provider",
            "provider_rejected");
        Assert.Equal(LlmOperationStatus.Failed, failed.Status);
        Assert.Equal("provider", failed.FailureClass);
        Assert.Equal("provider_rejected", failed.ErrorCode);
        var failedDispatch = Assert.Single(failed.Dispatches);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, failedDispatch.Status);
        Assert.Equal(failed.FailureClass, failedDispatch.FailureClass);
        Assert.Equal(failed.ErrorCode, failedDispatch.ErrorCode);
        Assert.Equal<LlmTokenAccountingState?>(LlmTokenAccountingState.Held, failedDispatch.TokenAccountingState);
        Assert.Equal(100, failedDispatch.ReservedInputTokens);
        Assert.Equal(40, failedDispatch.ReservedOutputTokens);
        Assert.Equal(140, failedDispatch.ReservedTotalTokens);
        Assert.Null(failedDispatch.InputTokens);
        Assert.Null(failedDispatch.OutputTokens);
        Assert.Null(failedDispatch.TotalTokens);
        var held = await ReadRunTokenAccountingAsync(
            connectionString,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(100, held.ReservedInputTokens);
        Assert.Equal(40, held.ReservedOutputTokens);
        Assert.Equal(140, held.ReservedTotalTokens);
        Assert.Equal(0, held.ConsumedTotalTokens);

        var secondOperation = CreateDefinition(foundation.LlmLease.RunAttemptId, "budget-second");
        await store.GetOrPrepareAsync(foundation.LlmLease, secondOperation);
        var denied = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            secondOperation.OperationId,
            CreateDispatchAttempt());

        Assert.False(denied.Authorized);
        Assert.Equal(0, denied.DispatchNo);
        Assert.Equal(1, denied.AuthorizedDispatches);
        Assert.Equal(1, denied.MaxLlmDispatches);
        Assert.Equal(LlmDispatchDenialReason.DispatchLimit, denied.DenialReasons);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"SELECT AuthorizedLlmDispatches FROM agent.AgentRunAttempts WHERE RunAttemptId = '{foundation.LlmLease.RunAttemptId}';"));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentLlmDispatchAttempts;"));
    }

    [SqlServerConfiguredFact]
    public async Task AuthorizeDispatch_AnyExhaustedTokenDimensionIsZeroWrite()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var cases = new[]
        {
            (MaxInput: 99L, MaxOutput: 400L, MaxTotal: 499L, Identity: "input",
                Reason: LlmDispatchDenialReason.InputTokenBudget),
            (MaxInput: 1_000L, MaxOutput: 39L, MaxTotal: 1_039L, Identity: "output",
                Reason: LlmDispatchDenialReason.OutputTokenBudget),
            (MaxInput: 1_000L, MaxOutput: 400L, MaxTotal: 139L, Identity: "total",
                Reason: LlmDispatchDenialReason.TotalTokenBudget),
            (MaxInput: 99L, MaxOutput: 39L, MaxTotal: 138L, Identity: "all",
                Reason: LlmDispatchDenialReason.InputTokenBudget |
                    LlmDispatchDenialReason.OutputTokenBudget |
                    LlmDispatchDenialReason.TotalTokenBudget)
        };

        foreach (var item in cases)
        {
            var foundation = await CreateFoundationAsync(
                connectionString,
                maxLlmDispatches: 3,
                item.MaxInput,
                item.MaxOutput,
                item.MaxTotal);
            var store = new SqlServerLlmOperationStore(connectionString);
            var definition = CreateDefinition(
                foundation.LlmLease.RunAttemptId,
                $"token-budget-{item.Identity}");
            await store.GetOrPrepareAsync(foundation.LlmLease, definition);
            var before = await ReadRunTokenAccountingAsync(
                connectionString,
                foundation.LlmLease.RunAttemptId);

            var authorization = await store.AuthorizeDispatchAsync(
                foundation.LlmLease,
                definition.OperationId,
                CreateDispatchAttempt());

            Assert.False(authorization.Authorized);
            Assert.Equal(0, authorization.DispatchNo);
            Assert.Equal(0, authorization.AuthorizedDispatches);
            Assert.Equal(3, authorization.MaxLlmDispatches);
            Assert.Equal(item.Reason, authorization.DenialReasons);
            Assert.Equal(
                before,
                await ReadRunTokenAccountingAsync(
                    connectionString,
                    foundation.LlmLease.RunAttemptId));
            Assert.Equal(0, await ScalarAsync<int>(
                connectionString,
                $"SELECT COUNT(*) FROM agent.AgentLlmDispatchAttempts WHERE OperationId = '{definition.OperationId}';"));
        }
    }

    [SqlServerConfiguredFact]
    public async Task ConcurrentAuthorization_LastTokenReservationHasExactlyOneWinner()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            maxLlmDispatches: 2,
            maxLlmInputTokens: 100,
            maxLlmOutputTokens: 40,
            maxLlmTotalTokens: 140);
        var first = new SqlServerLlmOperationStore(connectionString);
        var second = new SqlServerLlmOperationStore(connectionString);
        var definitions = new[]
        {
            CreateDefinition(foundation.LlmLease.RunAttemptId, "last-token-first"),
            CreateDefinition(foundation.LlmLease.RunAttemptId, "last-token-second")
        };
        await first.GetOrPrepareAsync(foundation.LlmLease, definitions[0]);
        await second.GetOrPrepareAsync(foundation.LlmLease, definitions[1]);

        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new[]
        {
            AuthorizeAfterStartAsync(first, foundation.LlmLease, definitions[0].OperationId, start.Task),
            AuthorizeAfterStartAsync(second, foundation.LlmLease, definitions[1].OperationId, start.Task)
        };
        start.SetResult(true);
        var results = await Task.WhenAll(attempts);

        Assert.Single(results, result => result.Authorized);
        Assert.Single(results, result => !result.Authorized);
        var accounting = await ReadRunTokenAccountingAsync(
            connectionString,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(1, accounting.AuthorizedDispatches);
        Assert.Equal(100, accounting.ReservedInputTokens);
        Assert.Equal(40, accounting.ReservedOutputTokens);
        Assert.Equal(140, accounting.ReservedTotalTokens);
        Assert.Equal(0, accounting.ConsumedInputTokens);
        Assert.Equal(0, accounting.ConsumedOutputTokens);
        Assert.Equal(0, accounting.ConsumedTotalTokens);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentLlmDispatchAttempts;"));
    }

    [SqlServerConfiguredFact]
    public async Task RecordRawResponse_OverReservationAndStaleFenceLeaveReservationHeld()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(
            connectionString,
            maxLlmDispatches: 1,
            maxLlmInputTokens: 100,
            maxLlmOutputTokens: 40,
            maxLlmTotalTokens: 140);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "held-after-rejection");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());
        const string rawResponse = "{\"answer\":\"observed\"}";
        var rawHash = Hash(rawResponse);
        var heldBudget = await ReadRunTokenAccountingAsync(
            connectionString,
            foundation.LlmLease.RunAttemptId);

        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.RecordRawResponseAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                rawResponse,
                rawHash,
                CreateUsage(101, 39, 140)));

        Assert.Equal(
            heldBudget,
            await ReadRunTokenAccountingAsync(connectionString, foundation.LlmLease.RunAttemptId));
        var afterOverReservation = await ReadDispatchTokenAccountingAsync(
            connectionString,
            definition.OperationId,
            authorization.DispatchNo);
        Assert.Equal((byte)LlmDispatchStatus.Authorized, afterOverReservation.Status);
        Assert.Equal((short)1, afterOverReservation.Version);
        Assert.Equal((byte)LlmTokenAccountingState.Held, afterOverReservation.State);
        Assert.Equal(100, afterOverReservation.ReservedInputTokens);
        Assert.Equal(40, afterOverReservation.ReservedOutputTokens);
        Assert.Equal(140, afterOverReservation.ReservedTotalTokens);
        Assert.Null(afterOverReservation.InputTokens);
        Assert.Null(afterOverReservation.OutputTokens);
        Assert.Null(afterOverReservation.TotalTokens);
        Assert.Null(afterOverReservation.SettledAt);

        var currentJournalLease = foundation.JournalLease with
        {
            LeaseOwner = "settlement-takeover",
            FencingToken = foundation.JournalLease.FencingToken + 1
        };
        await TakeOverLeaseAsync(connectionString, currentJournalLease, TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.RecordRawResponseAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                rawResponse,
                rawHash,
                CreateUsage()));

        Assert.Equal(
            heldBudget,
            await ReadRunTokenAccountingAsync(connectionString, foundation.LlmLease.RunAttemptId));
        Assert.Equal(
            afterOverReservation,
            await ReadDispatchTokenAccountingAsync(
                connectionString,
                definition.OperationId,
                authorization.DispatchNo));
    }

    [SqlServerConfiguredFact]
    public async Task RecordIndeterminate_KeepsReservationHeld()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "indeterminate-held");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());

        var snapshot = await store.RecordIndeterminateAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            "provider",
            "transport_unknown");

        Assert.Equal(LlmOperationStatus.Dispatched, snapshot.Status);
        var dispatch = Assert.Single(snapshot.Dispatches);
        Assert.Equal(LlmDispatchStatus.Indeterminate, dispatch.Status);
        Assert.Equal<LlmTokenAccountingState?>(LlmTokenAccountingState.Held, dispatch.TokenAccountingState);
        Assert.Equal(100, dispatch.ReservedInputTokens);
        Assert.Equal(40, dispatch.ReservedOutputTokens);
        Assert.Equal(140, dispatch.ReservedTotalTokens);
        Assert.Null(dispatch.InputTokens);
        Assert.Null(dispatch.OutputTokens);
        Assert.Null(dispatch.TotalTokens);
        var accounting = await ReadRunTokenAccountingAsync(
            connectionString,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(100, accounting.ReservedInputTokens);
        Assert.Equal(40, accounting.ReservedOutputTokens);
        Assert.Equal(140, accounting.ReservedTotalTokens);
        Assert.Equal(0, accounting.ConsumedTotalTokens);
    }

    [SqlServerConfiguredFact]
    public async Task RecordDefinitiveFailureWithUsage_SettlesAtomicallyAndIsIdempotent()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "definitive-with-usage");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());
        var usage = CreateUsage();

        var failed = await store.RecordDefinitiveFailureWithUsageAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            "local_validation",
            "response_rejected",
            usage);
        var replay = await store.RecordDefinitiveFailureWithUsageAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            "local_validation",
            "response_rejected",
            usage);

        Assert.True(failed.WasNewlySettled);
        Assert.False(replay.WasNewlySettled);
        Assert.Equal(LlmOperationStatus.Failed, failed.Snapshot.Status);
        var dispatch = Assert.Single(failed.Snapshot.Dispatches);
        Assert.Equal(LlmDispatchStatus.DefinitiveFailure, dispatch.Status);
        Assert.Equal<LlmTokenAccountingState?>(LlmTokenAccountingState.Settled, dispatch.TokenAccountingState);
        Assert.Equal(80, dispatch.InputTokens);
        Assert.Equal(20, dispatch.OutputTokens);
        Assert.Equal(100, dispatch.TotalTokens);
        Assert.Equal(dispatch, Assert.Single(replay.Snapshot.Dispatches));
        var settled = await ReadRunTokenAccountingAsync(
            connectionString,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(0, settled.ReservedInputTokens);
        Assert.Equal(0, settled.ReservedOutputTokens);
        Assert.Equal(0, settled.ReservedTotalTokens);
        Assert.Equal(80, settled.ConsumedInputTokens);
        Assert.Equal(20, settled.ConsumedOutputTokens);
        Assert.Equal(100, settled.ConsumedTotalTokens);

        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.RecordDefinitiveFailureWithUsageAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                "local_validation",
                "response_rejected",
                CreateUsage(70, 30, 100)));
        Assert.Equal(
            settled,
            await ReadRunTokenAccountingAsync(connectionString, foundation.LlmLease.RunAttemptId));
    }

    [SqlServerConfiguredFact]
    public async Task GetOrPrepare_PartiallyFrozenLegacyBudgetFailsClosedWithoutWritingOperation()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        await ExecuteAsync(
            connectionString,
            "UPDATE agent.AgentRunAttempts SET MaxLlmDispatches = 1 WHERE RunAttemptId = @RunAttemptId;",
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
            {
                Value = foundation.LlmLease.RunAttemptId
            });
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "partial-freeze");

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.GetOrPrepareAsync(foundation.LlmLease, definition));

        var accounting = await ReadRunTokenAccountingAsync(
            connectionString,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal((short)0, accounting.Version);
        Assert.Equal(1, accounting.MaxDispatches);
        Assert.Equal(0, accounting.AuthorizedDispatches);
        Assert.Equal(0, accounting.MaxTotalTokens);
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT COUNT(*) FROM agent.AgentLlmOperations WHERE OperationId = '{definition.OperationId}';"));
    }

    [SqlServerConfiguredFact]
    public async Task RecordRawResponseAndVerify_AreIdempotentAndRejectPayloadOrHashDrift()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "raw-verify");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());

        const string rawResponse = "{\"answer\":\"ok\",\"provider\":true}";
        var rawHash = Hash(rawResponse);
        var observed = await store.RecordRawResponseAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            rawResponse,
            rawHash,
            CreateUsage());
        var observedReplay = await store.RecordRawResponseAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            rawResponse,
            rawHash,
            CreateUsage());

        Assert.True(observed.WasNewlySettled);
        Assert.False(observedReplay.WasNewlySettled);
        Assert.Equal(LlmOperationStatus.RawObserved, observed.Snapshot.Status);
        Assert.Equal(LlmDispatchStatus.RawObserved, Assert.Single(observed.Snapshot.Dispatches).Status);
        var settledDispatch = Assert.Single(observedReplay.Snapshot.Dispatches);
        Assert.Equal(rawResponse, settledDispatch.RawResponse);
        Assert.Equal(rawHash, settledDispatch.RawResponseHash);
        Assert.Equal(100, settledDispatch.ReservedInputTokens);
        Assert.Equal(40, settledDispatch.ReservedOutputTokens);
        Assert.Equal(140, settledDispatch.ReservedTotalTokens);
        Assert.Equal<LlmTokenAccountingState?>(LlmTokenAccountingState.Settled, settledDispatch.TokenAccountingState);
        Assert.Equal(80, settledDispatch.InputTokens);
        Assert.Equal(20, settledDispatch.OutputTokens);
        Assert.Equal(100, settledDispatch.TotalTokens);
        var settledBudget = await ReadRunTokenAccountingAsync(
            connectionString,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(0, settledBudget.ReservedInputTokens);
        Assert.Equal(0, settledBudget.ReservedOutputTokens);
        Assert.Equal(0, settledBudget.ReservedTotalTokens);
        Assert.Equal(80, settledBudget.ConsumedInputTokens);
        Assert.Equal(20, settledBudget.ConsumedOutputTokens);
        Assert.Equal(100, settledBudget.ConsumedTotalTokens);

        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.RecordRawResponseAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                rawResponse,
                rawHash,
                CreateUsage(70, 30, 100)));
        Assert.Equal(
            settledBudget,
            await ReadRunTokenAccountingAsync(connectionString, foundation.LlmLease.RunAttemptId));

        const string differentRawResponse = "{\"answer\":\"different\"}";
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.RecordRawResponseAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                differentRawResponse,
                Hash(differentRawResponse),
                CreateUsage()));
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.RecordRawResponseAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                rawResponse,
                Hash("not-the-raw-response"),
                CreateUsage()));

        const string parsedResponse = "{\"answer\":\"ok\"}";
        var parsedHash = Hash(parsedResponse);
        var verified = await store.VerifyAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            parsedResponse,
            parsedHash);
        var verifiedReplay = await store.VerifyAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            parsedResponse,
            parsedHash);

        Assert.Equal(LlmOperationStatus.Verified, verified.Status);
        Assert.Equal(authorization.DispatchNo, verified.WinnerDispatchNo);
        Assert.Equal(parsedResponse, verified.ParsedResponse);
        Assert.Equal(parsedHash, verified.ParsedResponseHash);
        Assert.Equal(LlmDispatchStatus.Accepted, Assert.Single(verified.Dispatches).Status);
        Assert.Equal(verified.OperationId, verifiedReplay.OperationId);
        Assert.Equal(parsedHash, verifiedReplay.ParsedResponseHash);

        const string differentParsedResponse = "{\"answer\":\"different\"}";
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.VerifyAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                differentParsedResponse,
                Hash(differentParsedResponse)));
        await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            store.VerifyAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                parsedResponse,
                Hash("not-the-parsed-response")));
    }

    [SqlServerConfiguredFact]
    public async Task DurablePayloadBoundary_AcceptsMaximumRawAndParsedResponses()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "payload-boundary");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());

        var rawResponse = new string('r', DurableLlmPayloadLimits.MaximumRawResponseCharacters);
        var observed = await store.RecordRawResponseAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            rawResponse,
            Hash(rawResponse),
            CreateUsage());
        Assert.True(observed.WasNewlySettled);
        Assert.Equal(DurableLlmPayloadLimits.MaximumRawResponseCharacters,
            Assert.Single(observed.Snapshot.Dispatches).RawResponse?.Length);

        var parsedResponse = "\"" +
            new string('p', DurableLlmPayloadLimits.MaximumParsedResponseCharacters - 2) +
            "\"";
        var verified = await store.VerifyAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            parsedResponse,
            Hash(parsedResponse));

        Assert.Equal(DurableLlmPayloadLimits.MaximumParsedResponseCharacters, verified.ParsedResponse?.Length);
        Assert.Equal(LlmOperationStatus.Verified, verified.Status);
    }

    [Theory]
    [InlineData(false, 0xd800)]
    [InlineData(false, 0xdc00)]
    [InlineData(true, 0xd800)]
    [InlineData(true, 0xdc00)]
    public async Task DurablePayloadBoundary_RejectsMalformedUtf16BeforeOpeningSqlConnection(
        bool parsed, int malformedCodeUnit)
    {
        var store = new SqlServerLlmOperationStore(
            "Server=127.0.0.1,1;Database=missing;Integrated Security=true;Encrypt=false;Connect Timeout=1");
        var lease = new AgentJournalExecutionLease(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1,
            "payload-encoding-worker", 1, "worker/v1", "orchestrator/v1", 1);
        var malformed = new string((char)malformedCodeUnit, 1);
        var replacementHash = Hash("\uFFFD");

        var error = parsed
            ? await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                store.VerifyAsync(lease, Guid.NewGuid(), 1, malformed, replacementHash))
            : await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                store.RecordRawResponseAsync(
                    lease, Guid.NewGuid(), 1, malformed, replacementHash, CreateUsage()));

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("node-key", 0xd800)]
    [InlineData("node-key", 0xdc00)]
    [InlineData("action-key", 0xd800)]
    [InlineData("action-key", 0xdc00)]
    [InlineData("action-type", 0xd800)]
    [InlineData("action-type", 0xdc00)]
    [InlineData("handler", 0xd800)]
    [InlineData("handler", 0xdc00)]
    [InlineData("response-contract", 0xd800)]
    [InlineData("response-contract", 0xdc00)]
    [InlineData("parser", 0xd800)]
    [InlineData("parser", 0xdc00)]
    [InlineData("validator", 0xd800)]
    [InlineData("validator", 0xdc00)]
    [InlineData("model", 0xd800)]
    [InlineData("model", 0xdc00)]
    public async Task DurableControlTextBoundary_RejectsMalformedDefinitionBeforeOpeningSqlConnection(
        string field, int malformedCodeUnit)
    {
        var store = CreateUnavailableStore();
        var lease = CreateDetachedLease();
        var malformed = new string((char)malformedCodeUnit, 1);
        var definition = CreateDefinition(lease.RunAttemptId, "control-text-definition");
        definition = field switch
        {
            "node-key" => definition with { NodeKey = malformed },
            "action-key" => definition with { ActionKey = malformed },
            "action-type" => definition with { ActionType = malformed },
            "handler" => definition with { HandlerVersion = malformed },
            "response-contract" => definition with { ResponseContractId = malformed },
            "parser" => definition with { ParserVersion = malformed },
            "validator" => definition with { ValidatorVersion = malformed },
            "model" => definition with { RouteModelId = malformed },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.GetOrPrepareAsync(lease, definition));

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("owner", 0xd800)]
    [InlineData("owner", 0xdc00)]
    [InlineData("worker", 0xd800)]
    [InlineData("worker", 0xdc00)]
    [InlineData("orchestrator", 0xd800)]
    [InlineData("orchestrator", 0xdc00)]
    public async Task DurableControlTextBoundary_RejectsMalformedLeaseBeforeOpeningSqlConnection(
        string field, int malformedCodeUnit)
    {
        var store = CreateUnavailableStore();
        var malformed = new string((char)malformedCodeUnit, 1);
        var lease = field switch
        {
            "owner" => CreateDetachedLease() with { LeaseOwner = malformed },
            "worker" => CreateDetachedLease() with { WorkerVersion = malformed },
            "orchestrator" => CreateDetachedLease() with { OrchestratorVersion = malformed },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.GetAsync(lease, Guid.NewGuid()));

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("owner", 0xd800)]
    [InlineData("owner", 0xdc00)]
    [InlineData("worker", 0xd800)]
    [InlineData("worker", 0xdc00)]
    [InlineData("orchestrator", 0xd800)]
    [InlineData("orchestrator", 0xdc00)]
    public async Task DurableControlTextBoundary_RejectsMalformedFinalizationLeaseBeforeOpeningSqlConnection(
        string field, int malformedCodeUnit)
    {
        var store = CreateUnavailableStore();
        var malformed = new string((char)malformedCodeUnit, 1);
        var lease = field switch
        {
            "owner" => CreateDetachedFinalizationLease() with { LeaseOwner = malformed },
            "worker" => CreateDetachedFinalizationLease() with { WorkerVersion = malformed },
            "orchestrator" => CreateDetachedFinalizationLease() with { OrchestratorVersion = malformed },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.ConvergeRunAttemptLlmOperationsAsync(lease, Guid.NewGuid()));

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0xd800)]
    [InlineData(0xdc00)]
    public async Task DurableControlTextBoundary_RejectsMalformedDispatchModelBeforeOpeningSqlConnection(
        int malformedCodeUnit)
    {
        var store = CreateUnavailableStore();
        var lease = CreateDetachedLease();
        var attempt = CreateDispatchAttempt() with
        {
            ModelId = new string((char)malformedCodeUnit, 1)
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.AuthorizeDispatchAsync(lease, Guid.NewGuid(), attempt));

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("failure-class", 0xd800)]
    [InlineData("failure-class", 0xdc00)]
    [InlineData("error-code", 0xd800)]
    [InlineData("error-code", 0xdc00)]
    [InlineData("recovery-reason", 0xd800)]
    [InlineData("recovery-reason", 0xdc00)]
    public async Task DurableControlTextBoundary_RejectsMalformedOutcomeBeforeOpeningSqlConnection(
        string field, int malformedCodeUnit)
    {
        var store = CreateUnavailableStore();
        var lease = CreateDetachedLease();
        var malformed = new string((char)malformedCodeUnit, 1);

        var error = field switch
        {
            "failure-class" => await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RecordDefinitiveFailureAsync(
                    lease, Guid.NewGuid(), 1, malformed, "error-code")),
            "error-code" => await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RecordDefinitiveFailureAsync(
                    lease, Guid.NewGuid(), 1, "failure-class", malformed)),
            "recovery-reason" => await Assert.ThrowsAsync<ArgumentException>(() =>
                store.MarkManualRecoveryAsync(lease, Guid.NewGuid(), malformed)),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        Assert.Contains("malformed UTF-16", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DurablePayloadBoundary_RejectsOversizedPayloadsBeforeOpeningSqlConnection()
    {
        var store = new SqlServerLlmOperationStore(
            "Server=127.0.0.1,1;Database=missing;Integrated Security=true;Encrypt=false;Connect Timeout=1");
        var lease = new AgentJournalExecutionLease(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1,
            "payload-limit-worker", 1, "worker/v1", "orchestrator/v1", 1);
        var operationId = Guid.NewGuid();
        var invalidHash = new string('0', 64);

        var oversizedRaw = new string('r', DurableLlmPayloadLimits.MaximumRawResponseCharacters + 1);
        var rawException = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.RecordRawResponseAsync(lease, operationId, 1, oversizedRaw, invalidHash, CreateUsage()));
        Assert.Equal("rawResponse", rawException.ParamName);

        var oversizedParsed = new string('1', DurableLlmPayloadLimits.MaximumParsedResponseCharacters + 1);
        var parsedException = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.VerifyAsync(lease, operationId, 1, oversizedParsed, invalidHash));
        Assert.Equal("parsedResponse", parsedException.ParamName);
    }

    [SqlServerConfiguredFact]
    public async Task SqlCheckConstraint_RejectsOversizedTrailingSpaces()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "payload-sql-check");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());
        var oversizedTrailingSpaces = new string(
            ' ',
            DurableLlmPayloadLimits.MaximumRawResponseCharacters + 1);

        var exception = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentLlmDispatchAttempts
            SET Status = 1,
                RawResponse = @RawResponse,
                RawResponseHash = @RawResponseHash,
                ObservedAt = SYSUTCDATETIME()
            WHERE OperationId = @OperationId AND DispatchNo = @DispatchNo;
            """,
            new SqlParameter("@RawResponse", SqlDbType.NVarChar, -1) { Value = oversizedTrailingSpaces },
            new SqlParameter("@RawResponseHash", SqlDbType.Char, 64) { Value = Hash(oversizedTrailingSpaces) },
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = definition.OperationId },
            new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = authorization.DispatchNo }));

        Assert.Contains(
            "CK_AgentLlmDispatchAttempts_RawResponseSize",
            exception.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            $"SELECT Status FROM agent.AgentLlmDispatchAttempts WHERE OperationId = '{definition.OperationId}' AND DispatchNo = {authorization.DispatchNo};"));
    }

    [SqlServerConfiguredFact]
    public async Task AuthorizedDispatchWithoutObservation_LoadsUnknownOutcomeSnapshot()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var writer = new SqlServerLlmOperationStore(connectionString);
        var reader = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "authorized-only");
        await writer.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await writer.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());

        var snapshot = await reader.GetByLogicalKeyAsync(
            foundation.LlmLease,
            definition.NodeKey,
            definition.ActionKey);

        Assert.NotNull(snapshot);
        Assert.Equal(LlmOperationStatus.Dispatched, snapshot!.Status);
        Assert.Equal(1, snapshot.AuthorizedDispatches);
        Assert.Null(snapshot.WinnerDispatchNo);
        Assert.Null(snapshot.ParsedResponse);
        Assert.Null(snapshot.ParsedResponseHash);
        var dispatch = Assert.Single(snapshot.Dispatches);
        Assert.Equal(authorization.DispatchNo, dispatch.DispatchNo);
        Assert.Equal(LlmDispatchStatus.Authorized, dispatch.Status);
        Assert.Null(dispatch.RawResponse);
        Assert.Null(dispatch.RawResponseHash);
        Assert.Null(dispatch.FailureClass);
        Assert.Null(dispatch.ErrorCode);
    }

    [SqlServerConfiguredFact]
    public async Task ReadsAndWrites_RejectOldFenceAndNonRunningAttempt()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 2);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "fencing");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);

        var currentJournalLease = foundation.JournalLease with
        {
            LeaseOwner = "worker-takeover",
            FencingToken = foundation.JournalLease.FencingToken + 1
        };
        await TakeOverLeaseAsync(connectionString, currentJournalLease, TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.GetByLogicalKeyAsync(
                foundation.LlmLease,
                definition.NodeKey,
                definition.ActionKey));
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.AuthorizeDispatchAsync(
                foundation.LlmLease,
                definition.OperationId,
                CreateDispatchAttempt()));

        await foundation.Repository.BeginRunAttemptFinalizationAsync(
            currentJournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));
        var convergence = await store.ConvergeRunAttemptLlmOperationsAsync(
            currentJournalLease,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(1, convergence.PreparedFailedCount);
        await foundation.Repository.TransitionRunAttemptAsync(
            currentJournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Failed));
        var currentLlmLease = foundation.LlmLease with
        {
            LeaseOwner = currentJournalLease.LeaseOwner,
            FencingToken = currentJournalLease.FencingToken
        };

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.GetAsync(currentLlmLease, definition.OperationId));
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.GetOrPrepareAsync(currentLlmLease, CreateDefinition(currentLlmLease.RunAttemptId, "non-running")));
    }

    [SqlServerConfiguredFact]
    public async Task TwoStores_ConcurrentAuthorizationSharesRunBudgetExactly()
    {
        database.RequireAvailable();
        const int budget = 4;
        const int operationCount = 12;
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: budget);
        var first = new SqlServerLlmOperationStore(connectionString);
        var second = new SqlServerLlmOperationStore(connectionString);
        var definitions = Enumerable.Range(0, operationCount)
            .Select(index => CreateDefinition(foundation.LlmLease.RunAttemptId, $"concurrent-{index}"))
            .ToArray();

        for (var index = 0; index < definitions.Length; index++)
        {
            var store = (index & 1) == 0 ? first : second;
            await store.GetOrPrepareAsync(foundation.LlmLease, definitions[index]);
        }

        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = definitions
            .Select((definition, index) => AuthorizeAfterStartAsync(
                (index & 1) == 0 ? first : second,
                foundation.LlmLease,
                definition.OperationId,
                start.Task))
            .ToArray();
        start.SetResult(true);
        var results = await Task.WhenAll(tasks);

        Assert.Equal(budget, results.Count(result => result.Authorized));
        Assert.All(results.Where(result => result.Authorized), result => Assert.Equal(1, result.DispatchNo));
        Assert.All(results.Where(result => !result.Authorized), result =>
        {
            Assert.Equal(0, result.DispatchNo);
            Assert.Equal(budget, result.AuthorizedDispatches);
            Assert.Equal(budget, result.MaxLlmDispatches);
            Assert.Equal(LlmDispatchDenialReason.DispatchLimit, result.DenialReasons);
        });
        Assert.Equal(budget, await ScalarAsync<int>(
            connectionString,
            $"SELECT AuthorizedLlmDispatches FROM agent.AgentRunAttempts WHERE RunAttemptId = '{foundation.LlmLease.RunAttemptId}';"));
        Assert.Equal(budget, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentLlmDispatchAttempts;"));
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_PreparedOperationFailsWithoutFabricatingDispatchAndIsIdempotent()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "finalize-prepared");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);

        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            store.ConvergeRunAttemptLlmOperationsAsync(
                foundation.JournalLease,
                foundation.LlmLease.RunAttemptId));
        Assert.Equal((int)LlmOperationStatus.Prepared, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentLlmOperations WHERE OperationId = '{definition.OperationId}';"));

        await foundation.Repository.BeginRunAttemptFinalizationAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));
        var converged = await store.ConvergeRunAttemptLlmOperationsAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId);

        Assert.Equal(1, converged.PreparedFailedCount);
        Assert.Equal(0, converged.ManualRecoveryCount);
        Assert.False(converged.RequiresManualRecovery(RunAttemptStatus.Failed));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentLlmOperations AS operation
            WHERE operation.OperationId = '{definition.OperationId}'
              AND operation.Status = {(byte)LlmOperationStatus.Failed}
              AND operation.AuthorizedDispatches = 0
              AND operation.WinnerDispatchNo IS NULL
              AND operation.ParsedResponse IS NULL
              AND operation.ParsedResponseHash IS NULL
              AND operation.FailureClass = N'run_finalization'
              AND operation.ErrorCode = N'run_attempt_finalized_before_llm_dispatch'
              AND operation.FailedAt IS NOT NULL
              AND NOT EXISTS
              (
                  SELECT 1
                  FROM agent.AgentLlmDispatchAttempts AS dispatch
                  WHERE dispatch.OperationId = operation.OperationId
              );
            """));

        var repeated = await store.ConvergeRunAttemptLlmOperationsAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(0, repeated.NewlyTerminalizedCount);
        Assert.Equal(1, repeated.ExistingFinalizationFailureCount);

        var terminal = await foundation.Repository.TransitionRunAttemptAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Failed));
        Assert.Equal(RunAttemptStatus.Failed, terminal.Status);
        var terminalRead = await store.ConvergeRunAttemptLlmOperationsAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(0, terminalRead.NewlyTerminalizedCount);
        Assert.Equal(1, terminalRead.ExistingFinalizationFailureCount);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_QuarantinesDispatchedAndRawObservedWithoutFabricatingEvidence()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 2);
        var store = new SqlServerLlmOperationStore(connectionString);

        var dispatchedDefinition = CreateDefinition(foundation.LlmLease.RunAttemptId, "finalize-dispatched");
        await store.GetOrPrepareAsync(foundation.LlmLease, dispatchedDefinition);
        var dispatchedAuthorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            dispatchedDefinition.OperationId,
            CreateDispatchAttempt());

        var rawDefinition = CreateDefinition(foundation.LlmLease.RunAttemptId, "finalize-raw");
        await store.GetOrPrepareAsync(foundation.LlmLease, rawDefinition);
        var rawAuthorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            rawDefinition.OperationId,
            CreateDispatchAttempt());
        const string rawResponse = "{\"provider\":\"observed\"}";
        var rawHash = Hash(rawResponse);
        await store.RecordRawResponseAsync(
            foundation.LlmLease,
            rawDefinition.OperationId,
            rawAuthorization.DispatchNo,
            rawResponse,
            rawHash,
            CreateUsage());

        await foundation.Repository.BeginRunAttemptFinalizationAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));
        var converged = await store.ConvergeRunAttemptLlmOperationsAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId);

        Assert.Equal(1, converged.DispatchedManualRecoveryCount);
        Assert.Equal(1, converged.RawObservedManualRecoveryCount);
        Assert.True(converged.RequiresManualRecovery(RunAttemptStatus.Failed));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentLlmOperations AS operation
            INNER JOIN agent.AgentLlmDispatchAttempts AS dispatch
                ON dispatch.OperationId = operation.OperationId
            WHERE operation.OperationId = '{dispatchedDefinition.OperationId}'
              AND operation.Status = {(byte)LlmOperationStatus.ManualRecovery}
              AND operation.ManualRecoveryReasonCode = N'run_attempt_finalized_with_incomplete_llm_dispatch'
              AND operation.WinnerDispatchNo IS NULL
              AND operation.ParsedResponse IS NULL
              AND operation.ParsedResponseHash IS NULL
              AND operation.FailureClass IS NULL
              AND operation.ErrorCode IS NULL
              AND dispatch.DispatchNo = {dispatchedAuthorization.DispatchNo}
              AND dispatch.Status = {(byte)LlmDispatchStatus.Indeterminate}
              AND dispatch.RawResponse IS NULL
              AND dispatch.RawResponseHash IS NULL
              AND dispatch.FailureClass = N'run_finalization'
              AND dispatch.ErrorCode = N'run_attempt_finalized_before_llm_observation';
            """));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentLlmOperations AS operation
            INNER JOIN agent.AgentLlmDispatchAttempts AS dispatch
                ON dispatch.OperationId = operation.OperationId
            WHERE operation.OperationId = '{rawDefinition.OperationId}'
              AND operation.Status = {(byte)LlmOperationStatus.ManualRecovery}
              AND operation.ManualRecoveryReasonCode = N'run_attempt_finalized_before_llm_verification'
              AND operation.WinnerDispatchNo IS NULL
              AND operation.ParsedResponse IS NULL
              AND operation.ParsedResponseHash IS NULL
              AND operation.FailureClass IS NULL
              AND operation.ErrorCode IS NULL
              AND dispatch.DispatchNo = {rawAuthorization.DispatchNo}
              AND dispatch.Status = {(byte)LlmDispatchStatus.RawObserved}
              AND dispatch.RawResponse = @RawResponse
              AND dispatch.RawResponseHash = @RawHash
              AND dispatch.FailureClass IS NULL
              AND dispatch.ErrorCode IS NULL;
            """,
            new SqlParameter("@RawResponse", SqlDbType.NVarChar, -1) { Value = rawResponse },
            new SqlParameter("@RawHash", SqlDbType.Char, 64) { Value = rawHash }));

        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.RecordRawResponseAsync(
                foundation.LlmLease,
                dispatchedDefinition.OperationId,
                dispatchedAuthorization.DispatchNo,
                rawResponse,
                rawHash,
                CreateUsage()));
        const string canonicalResponse = "{\"ok\":true}";
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            store.VerifyAsync(
                foundation.LlmLease,
                rawDefinition.OperationId,
                rawAuthorization.DispatchNo,
                canonicalResponse,
                Hash(canonicalResponse)));

        var repeated = await store.ConvergeRunAttemptLlmOperationsAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(0, repeated.NewlyTerminalizedCount);
        Assert.Equal(2, repeated.ExistingManualRecoveryCount);
        await foundation.Repository.BeginRunAttemptFinalizationAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.ManualRecovery));
        var terminal = await foundation.Repository.TransitionRunAttemptAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        Assert.Equal(RunAttemptStatus.ManualRecovery, terminal.Status);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_FencesStaleWorkersAndHasExactlyOneConcurrentWriter()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var first = new SqlServerLlmOperationStore(connectionString);
        var second = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "finalize-concurrent");
        await first.GetOrPrepareAsync(foundation.LlmLease, definition);

        var winnerLease = foundation.JournalLease with
        {
            LeaseOwner = "llm-finalizer-takeover",
            FencingToken = foundation.JournalLease.FencingToken + 1
        };
        await TakeOverLeaseAsync(connectionString, winnerLease, TimeSpan.FromMinutes(5));
        await foundation.Repository.BeginRunAttemptFinalizationAsync(
            winnerLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));

        await Assert.ThrowsAsync<ActionJournalLeaseRejectedException>(() =>
            first.ConvergeRunAttemptLlmOperationsAsync(
                foundation.JournalLease,
                foundation.LlmLease.RunAttemptId));
        Assert.Equal((int)LlmOperationStatus.Prepared, await ScalarAsync<int>(
            connectionString,
            $"SELECT CONVERT(int, Status) FROM agent.AgentLlmOperations WHERE OperationId = '{definition.OperationId}';"));

        var results = await Task.WhenAll(
            first.ConvergeRunAttemptLlmOperationsAsync(winnerLease, foundation.LlmLease.RunAttemptId),
            second.ConvergeRunAttemptLlmOperationsAsync(winnerLease, foundation.LlmLease.RunAttemptId));
        Assert.Equal(1, results.Sum(result => result.PreparedFailedCount));
        Assert.Equal(1, results.Sum(result => result.ExistingFinalizationFailureCount));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentLlmOperations
            WHERE OperationId = '{definition.OperationId}'
              AND Status = {(byte)LlmOperationStatus.Failed}
              AND FailureClass = N'run_finalization'
              AND ErrorCode = N'run_attempt_finalized_before_llm_dispatch'
              AND LastLeaseOwner = N'{winnerLease.LeaseOwner}'
              AND LastFencingToken = {winnerLease.FencingToken};
            """));
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_RacesVerificationWithoutCreatingASecondAuthoritativeOutcome()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();
        var store = new SqlServerLlmOperationStore(connectionString);
        const string rawResponse = "{\"provider\":\"response\"}";
        var rawHash = Hash(rawResponse);
        const string canonicalResponse = "{\"ok\":true}";
        var canonicalHash = Hash(canonicalResponse);

        for (var iteration = 0; iteration < 8; iteration++)
        {
            var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
            var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, $"finalize-verify-race-{iteration}");
            await store.GetOrPrepareAsync(foundation.LlmLease, definition);
            var authorization = await store.AuthorizeDispatchAsync(
                foundation.LlmLease,
                definition.OperationId,
                CreateDispatchAttempt());
            await store.RecordRawResponseAsync(
                foundation.LlmLease,
                definition.OperationId,
                authorization.DispatchNo,
                rawResponse,
                rawHash,
                CreateUsage());

            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? verificationError = null;
            async Task VerifyAsync()
            {
                await start.Task;
                try
                {
                    await store.VerifyAsync(
                        foundation.LlmLease,
                        definition.OperationId,
                        authorization.DispatchNo,
                        canonicalResponse,
                        canonicalHash);
                }
                catch (Exception exception)
                {
                    verificationError = exception;
                }
            }

            async Task FinalizeAsync()
            {
                await start.Task;
                await foundation.Repository.BeginRunAttemptFinalizationAsync(
                    foundation.JournalLease,
                    foundation.LlmLease.RunAttemptId,
                    new RunAttemptFinalization(RunAttemptStatus.Failed));
                await store.ConvergeRunAttemptLlmOperationsAsync(
                    foundation.JournalLease,
                    foundation.LlmLease.RunAttemptId);
            }

            var verificationTask = VerifyAsync();
            var finalizationTask = FinalizeAsync();
            start.SetResult(true);
            await Task.WhenAll(verificationTask, finalizationTask);

            Assert.True(
                verificationError is null or DurableOperationLeaseRejectedException,
                verificationError?.ToString());
            Assert.Equal(1, await ScalarAsync<int>(
                connectionString,
                $"""
                SELECT COUNT(*)
                FROM agent.AgentLlmOperations AS operation
                INNER JOIN agent.AgentLlmDispatchAttempts AS dispatch
                    ON dispatch.OperationId = operation.OperationId
                WHERE operation.OperationId = '{definition.OperationId}'
                  AND dispatch.DispatchNo = {authorization.DispatchNo}
                  AND
                  (
                      (
                          operation.Status = {(byte)LlmOperationStatus.Verified}
                          AND operation.WinnerDispatchNo = dispatch.DispatchNo
                          AND operation.ParsedResponse = @CanonicalResponse
                          AND operation.ParsedResponseHash = @CanonicalHash
                          AND operation.ManualRecoveryReasonCode IS NULL
                          AND dispatch.Status = {(byte)LlmDispatchStatus.Accepted}
                          AND dispatch.RawResponse = @RawResponse
                          AND dispatch.RawResponseHash = @RawHash
                      )
                      OR
                      (
                          operation.Status = {(byte)LlmOperationStatus.ManualRecovery}
                          AND operation.WinnerDispatchNo IS NULL
                          AND operation.ParsedResponse IS NULL
                          AND operation.ParsedResponseHash IS NULL
                          AND operation.ManualRecoveryReasonCode = N'run_attempt_finalized_before_llm_verification'
                          AND dispatch.Status = {(byte)LlmDispatchStatus.RawObserved}
                          AND dispatch.RawResponse = @RawResponse
                          AND dispatch.RawResponseHash = @RawHash
                      )
                  );
                """,
                new SqlParameter("@CanonicalResponse", SqlDbType.NVarChar, -1) { Value = canonicalResponse },
                new SqlParameter("@CanonicalHash", SqlDbType.Char, 64) { Value = canonicalHash },
                new SqlParameter("@RawResponse", SqlDbType.NVarChar, -1) { Value = rawResponse },
                new SqlParameter("@RawHash", SqlDbType.Char, 64) { Value = rawHash }));
        }
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_MultiStatementFailureRollsBackDispatchAndOperationTogether()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "finalize-rollback");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());
        await foundation.Repository.BeginRunAttemptFinalizationAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));
        await ExecuteAsync(
            connectionString,
            """
            ALTER TABLE agent.AgentLlmOperations WITH CHECK
            ADD CONSTRAINT CK_Test_AgentLlmOperations_RejectManualRecovery CHECK (Status <> 5);
            """);

        await Assert.ThrowsAsync<SqlException>(() =>
            store.ConvergeRunAttemptLlmOperationsAsync(
                foundation.JournalLease,
                foundation.LlmLease.RunAttemptId));
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentLlmOperations AS operation
            INNER JOIN agent.AgentLlmDispatchAttempts AS dispatch
                ON dispatch.OperationId = operation.OperationId
            WHERE operation.OperationId = '{definition.OperationId}'
              AND operation.Status = {(byte)LlmOperationStatus.Dispatched}
              AND operation.ManualRecoveryReasonCode IS NULL
              AND dispatch.DispatchNo = {authorization.DispatchNo}
              AND dispatch.Status = {(byte)LlmDispatchStatus.Authorized}
              AND dispatch.FailureClass IS NULL
              AND dispatch.ErrorCode IS NULL
              AND dispatch.ObservedAt IS NULL
              AND dispatch.CompletedAt IS NULL;
            """));

        await ExecuteAsync(
            connectionString,
            "ALTER TABLE agent.AgentLlmOperations DROP CONSTRAINT CK_Test_AgentLlmOperations_RejectManualRecovery;");
        var converged = await store.ConvergeRunAttemptLlmOperationsAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(1, converged.DispatchedManualRecoveryCount);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_DetectsTerminalCorruptionAndRejectsSucceededPreparedAbandonment()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var store = new SqlServerLlmOperationStore(connectionString);

        var activeFoundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var activeDefinition = CreateDefinition(activeFoundation.LlmLease.RunAttemptId, "terminal-active-corruption");
        await store.GetOrPrepareAsync(activeFoundation.LlmLease, activeDefinition);
        await ExecuteAsync(
            connectionString,
            $"""
            UPDATE agent.AgentRunAttempts
            SET Status = {(byte)RunAttemptStatus.Failed},
                FinalizationTargetStatus = {(byte)RunAttemptStatus.Failed},
                FinalizationStartedAt = SYSUTCDATETIME(),
                UpdatedAt = SYSUTCDATETIME(),
                CompletedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = '{activeFoundation.LlmLease.RunAttemptId}';
            """);
        var activeCorruption = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.ConvergeRunAttemptLlmOperationsAsync(
                activeFoundation.JournalLease,
                activeFoundation.LlmLease.RunAttemptId));
        Assert.Contains("active durable LLM operation", activeCorruption.Message, StringComparison.OrdinalIgnoreCase);

        var successFoundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var successDefinition = CreateDefinition(successFoundation.LlmLease.RunAttemptId, "success-finalization-abandonment");
        await store.GetOrPrepareAsync(successFoundation.LlmLease, successDefinition);
        await successFoundation.Repository.BeginRunAttemptFinalizationAsync(
            successFoundation.JournalLease,
            successFoundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Succeeded));
        var convergence = await store.ConvergeRunAttemptLlmOperationsAsync(
            successFoundation.JournalLease,
            successFoundation.LlmLease.RunAttemptId);
        Assert.True(convergence.RequiresManualRecovery(RunAttemptStatus.Succeeded));
        await Assert.ThrowsAsync<ActionJournalTransitionException>(() =>
            successFoundation.Repository.TransitionRunAttemptAsync(
                successFoundation.JournalLease,
                successFoundation.LlmLease.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Succeeded)));

        await ExecuteAsync(
            connectionString,
            $"""
            UPDATE agent.AgentRunAttempts
            SET Status = {(byte)RunAttemptStatus.Succeeded},
                UpdatedAt = SYSUTCDATETIME(),
                CompletedAt = SYSUTCDATETIME()
            WHERE RunAttemptId = '{successFoundation.LlmLease.RunAttemptId}';
            """);
        var succeededCorruption = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            store.ConvergeRunAttemptLlmOperationsAsync(
                successFoundation.JournalLease,
                successFoundation.LlmLease.RunAttemptId));
        Assert.Contains("failed by finalization", succeededCorruption.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task RunFinalization_IncompatibleWriterCanOnlyEscalateToManualRecovery()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "incompatible-finalizer");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var incompatibleIdentity = new AgentWriterArtifactIdentity(
            TestWriterArtifactIdentity.SchemaVersion,
            new string('e', 64));
        var incompatible = new SqlServerActionJournalRepository(connectionString, incompatibleIdentity);

        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            incompatible.BeginRunAttemptFinalizationAsync(
                foundation.JournalLease,
                foundation.LlmLease.RunAttemptId,
                new RunAttemptFinalization(RunAttemptStatus.Succeeded)));
        await Assert.ThrowsAsync<ActionJournalVersionIncompatibilityException>(() =>
            incompatible.TransitionRunAttemptAsync(
                foundation.JournalLease,
                foundation.LlmLease.RunAttemptId,
                new RunAttemptTransition(RunAttemptStatus.Succeeded)));

        await incompatible.BeginRunAttemptFinalizationAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.ManualRecovery));
        var converged = await store.ConvergeRunAttemptLlmOperationsAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId);
        Assert.Equal(1, converged.PreparedFailedCount);
        var terminal = await incompatible.TransitionRunAttemptAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.ManualRecovery));
        Assert.Equal(RunAttemptStatus.ManualRecovery, terminal.Status);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            $"""
            SELECT COUNT(*)
            FROM agent.AgentLlmOperations
            WHERE OperationId = '{definition.OperationId}'
              AND Status = {(byte)LlmOperationStatus.Failed}
              AND FailureClass = N'run_finalization'
              AND ErrorCode = N'run_attempt_finalized_before_llm_dispatch'
              AND LastLeaseOwner = N'{foundation.JournalLease.LeaseOwner}'
              AND LastFencingToken = {foundation.JournalLease.FencingToken};
            """));
    }

    [SqlServerConfiguredFact]
    public async Task ReleasePreDispatchReservation_AppliesExactEnvelopeOnceAndFreezesEvidence()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var scenario = await CreateRecoverableTerminalScenarioAsync(connectionString, "recovery-atomic");

        var applied = await ExecuteRecoveryAsync(connectionString, scenario.Envelope);
        Assert.True(applied.WasApplied);
        Assert.Equal(scenario.Envelope.RecoveryId, applied.RecoveryId);

        var replayed = await ExecuteRecoveryAsync(connectionString, scenario.Envelope);
        Assert.False(replayed.WasApplied);
        Assert.Equal(applied.RecoveryId, replayed.RecoveryId);
        Assert.Equal(applied.AppliedAt, replayed.AppliedAt);

        var run = await ReadRunTokenAccountingAsync(connectionString, scenario.Foundation.LlmLease.RunAttemptId);
        Assert.Equal(0, run.ReservedInputTokens);
        Assert.Equal(0, run.ReservedOutputTokens);
        Assert.Equal(0, run.ReservedTotalTokens);
        var dispatch = await ReadDispatchTokenAccountingAsync(
            connectionString,
            scenario.Definition.OperationId,
            scenario.Authorization.DispatchNo);
        Assert.Equal((byte)LlmTokenAccountingState.Released, dispatch.State);
        Assert.Null(dispatch.InputTokens);
        Assert.Null(dispatch.OutputTokens);
        Assert.Null(dispatch.TotalTokens);
        Assert.Null(dispatch.SettledAt);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentLlmTokenReservationRecoveries;"));

        var conflicting = scenario.Envelope with { RecoveryId = Guid.NewGuid() };
        var conflict = await Assert.ThrowsAsync<SqlException>(() =>
            ExecuteRecoveryAsync(connectionString, conflicting));
        Assert.Equal(51363, conflict.Number);

        var dispatchMutation = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentLlmDispatchAttempts
            SET FailureClass = FailureClass
            WHERE OperationId = @OperationId AND DispatchNo = @DispatchNo;
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
            {
                Value = scenario.Definition.OperationId
            },
            new SqlParameter("@DispatchNo", SqlDbType.Int)
            {
                Value = scenario.Authorization.DispatchNo
            }));
        Assert.Equal(51350, dispatchMutation.Number);

        var operationMutation = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentLlmOperations
            SET UpdatedAt = UpdatedAt
            WHERE OperationId = @OperationId;
            """,
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
            {
                Value = scenario.Definition.OperationId
            }));
        Assert.Equal(51354, operationMutation.Number);

        var evidenceMutation = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            connectionString,
            """
            UPDATE agent.AgentLlmTokenReservationRecoveries
            SET AppliedAt = AppliedAt
            WHERE RecoveryId = @RecoveryId;
            """,
            new SqlParameter("@RecoveryId", SqlDbType.UniqueIdentifier)
            {
                Value = scenario.Envelope.RecoveryId
            }));
        Assert.Equal(51355, evidenceMutation.Number);
    }

    [SqlServerConfiguredFact]
    public async Task ReleasePreDispatchReservation_ConcurrentExactReplayAppliesExactlyOnce()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var scenario = await CreateRecoverableTerminalScenarioAsync(connectionString, "recovery-concurrent");
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<RecoveryResult> RecoverAsync()
        {
            await start.Task;
            return await ExecuteRecoveryAsync(connectionString, scenario.Envelope);
        }

        var first = RecoverAsync();
        var second = RecoverAsync();
        start.SetResult(true);
        var results = await Task.WhenAll(first, second);

        Assert.Single(results, result => result.WasApplied);
        Assert.Single(results, result => !result.WasApplied);
        Assert.All(results, result => Assert.Equal(scenario.Envelope.RecoveryId, result.RecoveryId));
        Assert.Equal(results[0].AppliedAt, results[1].AppliedAt);
        Assert.Equal(1, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentLlmTokenReservationRecoveries;"));
        Assert.Equal(0, (await ReadRunTokenAccountingAsync(
            connectionString,
            scenario.Foundation.LlmLease.RunAttemptId)).ReservedTotalTokens);
    }

    [SqlServerConfiguredFact]
    public async Task ReleasePreDispatchReservation_EvidenceInsertFailureRollsBackLedgerMutation()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var scenario = await CreateRecoverableTerminalScenarioAsync(connectionString, "recovery-rollback");
        await ExecuteAsync(
            connectionString,
            $"""
            ALTER TABLE agent.AgentLlmTokenReservationRecoveries WITH CHECK
            ADD CONSTRAINT CK_Test_RejectRecoveryEvidence
            CHECK (RecoveryId <> '{scenario.Envelope.RecoveryId}');
            """);

        await Assert.ThrowsAsync<SqlException>(() => ExecuteRecoveryAsync(connectionString, scenario.Envelope));

        var run = await ReadRunTokenAccountingAsync(connectionString, scenario.Foundation.LlmLease.RunAttemptId);
        Assert.Equal(scenario.Envelope.RunReservedInputTokensBefore, run.ReservedInputTokens);
        Assert.Equal(scenario.Envelope.RunReservedOutputTokensBefore, run.ReservedOutputTokens);
        Assert.Equal(scenario.Envelope.RunReservedTotalTokensBefore, run.ReservedTotalTokens);
        var dispatch = await ReadDispatchTokenAccountingAsync(
            connectionString,
            scenario.Definition.OperationId,
            scenario.Authorization.DispatchNo);
        Assert.Equal((byte)LlmTokenAccountingState.Held, dispatch.State);
        Assert.Equal(0, await ScalarAsync<int>(
            connectionString,
            "SELECT COUNT(*) FROM agent.AgentLlmTokenReservationRecoveries;"));
    }

    private static async Task<RecoveryScenario> CreateRecoverableTerminalScenarioAsync(
        string connectionString,
        string identity)
    {
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateRecoveryDefinition(foundation.LlmLease.RunAttemptId, identity);
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorization = await store.AuthorizeDispatchAsync(
            foundation.LlmLease,
            definition.OperationId,
            CreateDispatchAttempt());
        Assert.True(authorization.Authorized);
        await store.RecordDefinitiveFailureAsync(
            foundation.LlmLease,
            definition.OperationId,
            authorization.DispatchNo,
            "local_request_buffer_admission",
            "request_buffer_unavailable");
        await foundation.Repository.BeginRunAttemptFinalizationAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptFinalization(RunAttemptStatus.Failed));
        var convergence = await store.ConvergeRunAttemptLlmOperationsAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId);
        Assert.False(convergence.RequiresManualRecovery(RunAttemptStatus.Failed));
        var terminal = await foundation.Repository.TransitionRunAttemptAsync(
            foundation.JournalLease,
            foundation.LlmLease.RunAttemptId,
            new RunAttemptTransition(RunAttemptStatus.Failed));
        Assert.Equal(RunAttemptStatus.Failed, terminal.Status);

        var approvalIssuedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        return new RecoveryScenario(
            foundation,
            definition,
            authorization,
            new RecoveryEnvelope(
                Guid.NewGuid(),
                foundation.LlmLease.RunAttemptId,
                definition.OperationId,
                authorization.DispatchNo,
                1,
                "semantic-kernel-json/v10",
                definition.InputHash,
                Hash("request:v1"),
                foundation.LlmLease.FencingToken,
                foundation.LlmLease.FencingToken,
                100,
                40,
                140,
                100,
                40,
                140,
                0,
                0,
                0,
                "local_request_buffer_admission",
                "request_buffer_unavailable",
                Hash("approval:" + identity),
                Hash("ticket:" + identity),
                Hash("actor:" + identity),
                approvalIssuedAt,
                approvalIssuedAt.AddMinutes(30)));
    }

    private static async Task<RecoveryResult> ExecuteRecoveryAsync(
        string connectionString,
        RecoveryEnvelope envelope)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.ReleaseAgentLlmPreDispatchTokenReservation";
        command.CommandTimeout = 60;
        command.Parameters.AddRange(
        [
            new SqlParameter("@RecoveryId", SqlDbType.UniqueIdentifier) { Value = envelope.RecoveryId },
            new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = envelope.RunAttemptId },
            new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = envelope.OperationId },
            new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = envelope.DispatchNo },
            new SqlParameter("@RecoveryContractVersion", SqlDbType.SmallInt) { Value = envelope.RecoveryContractVersion },
            new SqlParameter("@HandlerVersion", SqlDbType.NVarChar, 256) { Value = envelope.HandlerVersion },
            new SqlParameter("@OperationInputHash", SqlDbType.VarChar, 128) { Value = envelope.OperationInputHash },
            new SqlParameter("@RequestHash", SqlDbType.VarChar, 128) { Value = envelope.RequestHash },
            new SqlParameter("@ExpectedRunAttemptFencingToken", SqlDbType.BigInt) { Value = envelope.ExpectedRunAttemptFencingToken },
            new SqlParameter("@ExpectedDispatchFencingToken", SqlDbType.BigInt) { Value = envelope.ExpectedDispatchFencingToken },
            new SqlParameter("@ReservedInputTokens", SqlDbType.BigInt) { Value = envelope.ReservedInputTokens },
            new SqlParameter("@ReservedOutputTokens", SqlDbType.BigInt) { Value = envelope.ReservedOutputTokens },
            new SqlParameter("@ReservedTotalTokens", SqlDbType.BigInt) { Value = envelope.ReservedTotalTokens },
            new SqlParameter("@RunReservedInputTokensBefore", SqlDbType.BigInt) { Value = envelope.RunReservedInputTokensBefore },
            new SqlParameter("@RunReservedOutputTokensBefore", SqlDbType.BigInt) { Value = envelope.RunReservedOutputTokensBefore },
            new SqlParameter("@RunReservedTotalTokensBefore", SqlDbType.BigInt) { Value = envelope.RunReservedTotalTokensBefore },
            new SqlParameter("@RunReservedInputTokensAfter", SqlDbType.BigInt) { Value = envelope.RunReservedInputTokensAfter },
            new SqlParameter("@RunReservedOutputTokensAfter", SqlDbType.BigInt) { Value = envelope.RunReservedOutputTokensAfter },
            new SqlParameter("@RunReservedTotalTokensAfter", SqlDbType.BigInt) { Value = envelope.RunReservedTotalTokensAfter },
            new SqlParameter("@FailureClass", SqlDbType.NVarChar, 256) { Value = envelope.FailureClass },
            new SqlParameter("@ErrorCode", SqlDbType.NVarChar, 512) { Value = envelope.ErrorCode },
            new SqlParameter("@ApprovalEvidenceSha256", SqlDbType.VarChar, 128) { Value = envelope.ApprovalEvidenceSha256 },
            new SqlParameter("@ChangeTicketSha256", SqlDbType.VarChar, 128) { Value = envelope.ChangeTicketSha256 },
            new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128) { Value = envelope.ActorSha256 },
            new SqlParameter("@ApprovalIssuedAt", SqlDbType.DateTimeOffset) { Value = envelope.ApprovalIssuedAt },
            new SqlParameter("@ApprovalExpiresAt", SqlDbType.DateTimeOffset) { Value = envelope.ApprovalExpiresAt }
        ]);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new RecoveryResult(
            reader.GetBoolean(0),
            reader.GetGuid(1),
            reader.GetFieldValue<DateTimeOffset>(2));
    }

    private static LlmOperationDefinition CreateRecoveryDefinition(Guid runAttemptId, string identity) =>
        new(
            OperationIdentity.CreateOperationId(
                runAttemptId,
                "workflow/" + identity,
                "llm/complete",
                "llm.complete",
                Hash("input:" + identity)),
            "workflow/" + identity,
            "llm/complete",
            Hash("input:" + identity),
            "llm.complete",
            "semantic-kernel-json/v10",
            "task-plan",
            1,
            "canonical-json/v1",
            "task-plan-validator/v1",
            "gpt-test",
            RouteFingerprint,
            true,
            Hash("system:" + identity),
            Hash("user:" + identity));

    private static SqlServerLlmOperationStore CreateUnavailableStore() =>
        new("Server=127.0.0.1,1;Database=missing;Integrated Security=true;Encrypt=false;Connect Timeout=1");

    private static AgentJournalExecutionLease CreateDetachedLease() =>
        new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1,
            "control-text-worker", 1, "worker/v1", "orchestrator/v1", 1,
            1_000, 400, 1_200);

    private static ActionJournalLease CreateDetachedFinalizationLease() =>
        new(Guid.NewGuid(), "control-text-worker", 1, "worker/v1", "orchestrator/v1");

    private Task<string> CreateSchemaDatabaseAsync() =>
        database.CreateDatabaseAsync(File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));

    private static async Task<Foundation> CreateFoundationAsync(
        string connectionString,
        int maxLlmDispatches,
        long maxLlmInputTokens = 1_000,
        long maxLlmOutputTokens = 400,
        long maxLlmTotalTokens = 1_200)
    {
        var repository = new SqlServerActionJournalRepository(connectionString, TestWriterArtifactIdentity.Identity);
        await repository.InitializeAsync();

        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        var journalLease = new ActionJournalLease(
            jobId,
            "llm-test-worker",
            1,
            "worker/v1",
            "orchestrator/v1");
        await InsertLeasedJobAsync(connectionString, journalLease, TimeSpan.FromMinutes(5));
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

        var llmLease = new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            1,
            journalLease.LeaseOwner,
            journalLease.FencingToken,
            journalLease.WorkerVersion,
            journalLease.OrchestratorVersion,
            maxLlmDispatches,
            maxLlmInputTokens,
            maxLlmOutputTokens,
            maxLlmTotalTokens);
        return new Foundation(repository, journalLease, llmLease);
    }

    private static LlmOperationDefinition CreateDefinition(Guid runAttemptId, string identity) =>
        new(
            OperationIdentity.CreateOperationId(
                runAttemptId,
                "workflow/" + identity,
                "llm/complete",
                "llm.complete",
                Hash("input:" + identity)),
            "workflow/" + identity,
            "llm/complete",
            Hash("input:" + identity),
            "llm.complete",
            "semantic-kernel-json/v2",
            "task-plan",
            1,
            "canonical-json/v1",
            "task-plan-validator/v1",
            "gpt-test",
            RouteFingerprint,
            true,
            Hash("system:" + identity),
            Hash("user:" + identity));

    private static LlmDispatchAttemptDefinition CreateDispatchAttempt(
        long reservedInputTokens = 100,
        long reservedOutputTokens = 40,
        long reservedTotalTokens = 140) =>
        new(
            "gpt-test",
            RouteFingerprint,
            true,
            Hash("request:v1"),
            reservedInputTokens,
            reservedOutputTokens,
            reservedTotalTokens);

    private static LlmTokenUsage CreateUsage(
        long inputTokens = 80,
        long outputTokens = 20,
        long totalTokens = 100) =>
        new(inputTokens, outputTokens, totalTokens);

    private static void AssertPreparedSnapshot(
        LlmOperationSnapshot snapshot,
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition)
    {
        Assert.Equal(definition.OperationId, snapshot.OperationId);
        Assert.Equal(lease.RunAttemptId, snapshot.RunAttemptId);
        Assert.Equal(definition.NodeKey, snapshot.NodeKey);
        Assert.Equal(definition.ActionKey, snapshot.ActionKey);
        Assert.Equal(definition.InputHash, snapshot.InputHash);
        Assert.Equal(LlmOperationStatus.Prepared, snapshot.Status);
        Assert.Equal(definition.RouteModelId, snapshot.RouteModelId);
        Assert.Equal(definition.RouteFingerprint, snapshot.RouteFingerprint);
        Assert.Equal(definition.StructuredOutput, snapshot.StructuredOutput);
        Assert.Equal(0, snapshot.AuthorizedDispatches);
        Assert.Null(snapshot.WinnerDispatchNo);
        Assert.Null(snapshot.ParsedResponse);
        Assert.Null(snapshot.ParsedResponseHash);
        Assert.Empty(snapshot.Dispatches);
    }

    private static async Task<LlmDispatchAuthorization> AuthorizeAfterStartAsync(
        SqlServerLlmOperationStore store,
        AgentJournalExecutionLease lease,
        Guid operationId,
        Task start)
    {
        await start;
        return await store.AuthorizeDispatchAsync(lease, operationId, CreateDispatchAttempt());
    }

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

    private static async Task<RunTokenAccounting> ReadRunTokenAccountingAsync(
        string connectionString,
        Guid runAttemptId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT LlmTokenAccountingVersion, MaxLlmDispatches, AuthorizedLlmDispatches,
                   MaxLlmInputTokens, MaxLlmOutputTokens, MaxLlmTotalTokens,
                   ReservedLlmInputTokens, ReservedLlmOutputTokens, ReservedLlmTotalTokens,
                   ConsumedLlmInputTokens, ConsumedLlmOutputTokens, ConsumedLlmTotalTokens
            FROM agent.AgentRunAttempts
            WHERE RunAttemptId = @RunAttemptId;
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new RunTokenAccounting(
            reader.GetInt16(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            reader.GetInt64(10),
            reader.GetInt64(11));
    }

    private static async Task<DispatchTokenAccounting> ReadDispatchTokenAccountingAsync(
        string connectionString,
        Guid operationId,
        int dispatchNo)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Status, LlmTokenAccountingVersion, TokenAccountingState,
                   ReservedInputTokens, ReservedOutputTokens, ReservedTotalTokens,
                   InputTokens, OutputTokens, TotalTokens, TokenUsageSettledAt
            FROM agent.AgentLlmDispatchAttempts
            WHERE OperationId = @OperationId AND DispatchNo = @DispatchNo;
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = operationId
        });
        command.Parameters.Add(new SqlParameter("@DispatchNo", SqlDbType.Int) { Value = dispatchNo });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new DispatchTokenAccounting(
            reader.GetByte(0),
            reader.GetInt16(1),
            reader.IsDBNull(2) ? null : reader.GetByte(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetInt64(6),
            reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetInt64(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9));
    }

    private static async Task<T> ScalarAsync<T>(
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
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? throw new InvalidOperationException("Scalar query returned NULL.")
            : (T)Convert.ChangeType(value, typeof(T));
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static readonly string RouteFingerprint = Hash("route:gpt-test:v1");

    private sealed record RecoveryScenario(
        Foundation Foundation,
        LlmOperationDefinition Definition,
        LlmDispatchAuthorization Authorization,
        RecoveryEnvelope Envelope);

    private sealed record RecoveryEnvelope(
        Guid RecoveryId,
        Guid RunAttemptId,
        Guid OperationId,
        int DispatchNo,
        short RecoveryContractVersion,
        string HandlerVersion,
        string OperationInputHash,
        string RequestHash,
        long ExpectedRunAttemptFencingToken,
        long ExpectedDispatchFencingToken,
        long ReservedInputTokens,
        long ReservedOutputTokens,
        long ReservedTotalTokens,
        long RunReservedInputTokensBefore,
        long RunReservedOutputTokensBefore,
        long RunReservedTotalTokensBefore,
        long RunReservedInputTokensAfter,
        long RunReservedOutputTokensAfter,
        long RunReservedTotalTokensAfter,
        string FailureClass,
        string ErrorCode,
        string ApprovalEvidenceSha256,
        string ChangeTicketSha256,
        string ActorSha256,
        DateTimeOffset ApprovalIssuedAt,
        DateTimeOffset ApprovalExpiresAt);

    private sealed record RecoveryResult(bool WasApplied, Guid RecoveryId, DateTimeOffset AppliedAt);
    private sealed record RunTokenAccounting(
        short Version,
        int MaxDispatches,
        int AuthorizedDispatches,
        long MaxInputTokens,
        long MaxOutputTokens,
        long MaxTotalTokens,
        long ReservedInputTokens,
        long ReservedOutputTokens,
        long ReservedTotalTokens,
        long ConsumedInputTokens,
        long ConsumedOutputTokens,
        long ConsumedTotalTokens);

    private sealed record DispatchTokenAccounting(
        byte Status,
        short Version,
        byte? State,
        long? ReservedInputTokens,
        long? ReservedOutputTokens,
        long? ReservedTotalTokens,
        long? InputTokens,
        long? OutputTokens,
        long? TotalTokens,
        DateTimeOffset? SettledAt);

    private sealed record Foundation(
        SqlServerActionJournalRepository Repository,
        ActionJournalLease JournalLease,
        AgentJournalExecutionLease LlmLease);
}
