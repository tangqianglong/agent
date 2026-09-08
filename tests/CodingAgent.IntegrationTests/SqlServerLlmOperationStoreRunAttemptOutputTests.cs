using System.Data;
using CodingAgent.Api.Journal;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

public sealed partial class SqlServerLlmOperationStoreTests
{
    [SqlServerConfiguredFact]
    public async Task RunAttemptOutput_DispatchAndFinalizationSucceedWithDeadlineTriggerStillEnabled()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        await AssertRunAttemptOutputTriggerEnabledAsync(connectionString);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "trigger-compatible-output");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        var authorized = await store.AuthorizeDispatchAsync(foundation.LlmLease, definition.OperationId, CreateDispatchAttempt());
        Assert.True(authorized.Authorized);
        Assert.Equal(1, authorized.AuthorizedDispatches);
        Assert.Equal(1, authorized.DispatchNo);
        await store.RecordDefinitiveFailureAsync(foundation.LlmLease, definition.OperationId,
            authorized.DispatchNo, "provider", "provider_rejected");

        var finalizing = await foundation.Repository.BeginRunAttemptFinalizationAsync(foundation.JournalLease,
            foundation.LlmLease.RunAttemptId, new RunAttemptFinalization(RunAttemptStatus.Failed));
        Assert.Equal(RunAttemptStatus.Running, finalizing.Status);
        Assert.Equal(RunAttemptStatus.Failed, finalizing.FinalizationTargetStatus);
        var terminal = await foundation.Repository.TransitionRunAttemptAsync(foundation.JournalLease,
            foundation.LlmLease.RunAttemptId, new RunAttemptTransition(RunAttemptStatus.Failed));
        Assert.Equal(RunAttemptStatus.Failed, terminal.Status);
        Assert.Equal(foundation.LlmLease.RunAttemptId, terminal.RunAttemptId);
        Assert.Equal(foundation.LlmLease.JobId, terminal.JobId);
        Assert.Equal(foundation.LlmLease.RunId, terminal.RunId);
        Assert.Equal(1, terminal.AttemptNo);
        Assert.Equal(RunAttemptStatus.Failed, terminal.FinalizationTargetStatus);
        Assert.Equal(terminal, await foundation.Repository.TransitionRunAttemptAsync(foundation.JournalLease,
            foundation.LlmLease.RunAttemptId, new RunAttemptTransition(RunAttemptStatus.Failed)));
        await AssertRunAttemptOutputTriggerEnabledAsync(connectionString);
    }

    [SqlServerConfiguredTheory]
    [InlineData("BeginRunAttemptFinalizationAsync")]
    [InlineData("TransitionRunAttemptAsync")]
    [InlineData("AuthorizeDispatchAsync")]
    public async Task RunAttemptOutput_NonmatchingFenceOrBudgetReturnsEmptyCaptureAndChangesNothing(string method)
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        await store.GetOrPrepareAsync(foundation.LlmLease, CreateDefinition(foundation.LlmLease.RunAttemptId, "output-no-match"));
        var before = await ReadRunTokenAccountingAsync(connectionString, foundation.LlmLease.RunAttemptId);
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = SqlServerRunAttemptOutputContractTests.GetSql(method);
            AddRunAttemptOutputParameters(command, foundation, matching: false);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.Equal(method == "AuthorizeDispatchAsync" ? 1 : 6, reader.FieldCount);
            Assert.False(await reader.ReadAsync());
            Assert.False(await reader.NextResultAsync());
        }
        Assert.Equal(before, await ReadRunTokenAccountingAsync(connectionString, foundation.LlmLease.RunAttemptId));
        Assert.Equal(1, await ScalarAsync<int>(connectionString,
            $"SELECT COUNT(*) FROM agent.AgentRunAttempts WHERE RunAttemptId='{foundation.LlmLease.RunAttemptId}' AND Status=0 AND FinalizationTargetStatus IS NULL;"));
        await AssertRunAttemptOutputTriggerEnabledAsync(connectionString);
    }

    [SqlServerConfiguredFact]
    public async Task RunAttemptOutput_DeadlineTriggerRejectsActualCapturedIncrementAndRollsBackAllAccounting()
    {
        database.RequireAvailable();
        var connectionString = await CreateSchemaDatabaseAsync();
        var foundation = await CreateFoundationAsync(connectionString, maxLlmDispatches: 1);
        var store = new SqlServerLlmOperationStore(connectionString);
        var definition = CreateDefinition(foundation.LlmLease.RunAttemptId, "output-deadline-rejection");
        await store.GetOrPrepareAsync(foundation.LlmLease, definition);
        await ExpireRunAttemptAsync(connectionString, foundation.LlmLease.RunAttemptId);
        var before = await ReadRunTokenAccountingAsync(connectionString, foundation.LlmLease.RunAttemptId);
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = SqlServerRunAttemptOutputContractTests.GetSql("AuthorizeDispatchAsync");
            AddRunAttemptOutputParameters(command, foundation, matching: true);
            var error = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteScalarAsync());
            Assert.Equal(51045, error.Number);
            if (transaction.Connection is not null) await transaction.RollbackAsync();
        }
        Assert.Equal(before, await ReadRunTokenAccountingAsync(connectionString, foundation.LlmLease.RunAttemptId));
        Assert.Equal(0, await ScalarAsync<int>(connectionString,
            $"SELECT COUNT(*) FROM agent.AgentLlmDispatchAttempts WHERE OperationId='{definition.OperationId}';"));
        await AssertRunAttemptOutputTriggerEnabledAsync(connectionString);
    }

    private static void AddRunAttemptOutputParameters(SqlCommand command, Foundation foundation, bool matching)
    {
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = foundation.LlmLease.RunAttemptId });
        command.Parameters.Add(new SqlParameter("@JobId", SqlDbType.UniqueIdentifier) { Value = foundation.LlmLease.JobId });
        command.Parameters.Add(new SqlParameter("@LeaseOwner", SqlDbType.NVarChar, 200) { Value = matching ? foundation.JournalLease.LeaseOwner : "nonmatching-output-worker" });
        command.Parameters.Add(new SqlParameter("@FencingToken", SqlDbType.BigInt) { Value = foundation.JournalLease.FencingToken });
        command.Parameters.Add(new SqlParameter("@WorkerVersion", SqlDbType.NVarChar, 100) { Value = foundation.JournalLease.WorkerVersion });
        command.Parameters.Add(new SqlParameter("@Running", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
        command.Parameters.Add(new SqlParameter("@ExpectedStatus", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Running });
        command.Parameters.Add(new SqlParameter("@TargetStatus", SqlDbType.TinyInt) { Value = (byte)RunAttemptStatus.Failed });
        command.Parameters.Add(new SqlParameter("@ExistingTargetStatus", SqlDbType.TinyInt) { Value = DBNull.Value });
        command.Parameters.Add(new SqlParameter("@MaxLlmDispatches", SqlDbType.Int) { Value = matching ? 1 : 2 });
        command.Parameters.Add(new SqlParameter("@MaxLlmInputTokens", SqlDbType.BigInt) { Value = 1_000L });
        command.Parameters.Add(new SqlParameter("@MaxLlmOutputTokens", SqlDbType.BigInt) { Value = 400L });
        command.Parameters.Add(new SqlParameter("@MaxLlmTotalTokens", SqlDbType.BigInt) { Value = 1_200L });
        command.Parameters.Add(new SqlParameter("@ReservedInputTokens", SqlDbType.BigInt) { Value = 100L });
        command.Parameters.Add(new SqlParameter("@ReservedOutputTokens", SqlDbType.BigInt) { Value = 40L });
        command.Parameters.Add(new SqlParameter("@ReservedTotalTokens", SqlDbType.BigInt) { Value = 140L });
    }

    private static async Task AssertRunAttemptOutputTriggerEnabledAsync(string connectionString) =>
        Assert.Equal(1, await ScalarAsync<int>(connectionString,
            "SELECT COUNT(*) FROM sys.triggers WHERE object_id=OBJECT_ID(N'agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline') AND parent_id=OBJECT_ID(N'agent.AgentRunAttempts') AND is_disabled=0;"));
}
