extern alias CommitRetentionRecovery;
extern alias LlmTokenReservationRecovery;

using System.Data;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Journal;
using Microsoft.Data.SqlClient;
using CommitException = CommitRetentionRecovery::CodingAgent.CommitRetentionRecovery.CommitRetentionRecoveryPermissionValidationException;
using CommitFailureKind = CommitRetentionRecovery::CodingAgent.CommitRetentionRecovery.CommitRetentionRecoveryPermissionValidationFailureKind;
using CommitValidator = CommitRetentionRecovery::CodingAgent.CommitRetentionRecovery.SqlServerCommitRetentionRecoveryPermissionValidator;
using TokenException = LlmTokenReservationRecovery::CodingAgent.LlmTokenReservationRecovery.LlmTokenReservationRecoveryPermissionValidationException;
using TokenFailureKind = LlmTokenReservationRecovery::CodingAgent.LlmTokenReservationRecovery.LlmTokenReservationRecoveryPermissionValidationFailureKind;
using TokenValidator = LlmTokenReservationRecovery::CodingAgent.LlmTokenReservationRecovery.SqlServerLlmTokenReservationRecoveryPermissionValidator;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerStartupPermissionSqlServerTests(SqlServerAgentJobStoreDatabase database)
{
    [SqlServerConfiguredTheory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public async Task ValidateAsync_BootstrapAdministratorIsRejectedAsContractAndLeavesSessionUsable(string validator)
    {
        database.RequireAvailable();
        var settings = new SqlConnectionStringBuilder(database.ConnectionString!) { Pooling = false };
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync();

        // The existing fixture owns this database. Do not create logins, modify
        // shared-instance permissions, or mistake administrative access for a
        // successful least-privilege startup. Exercise the full production reader.
        var before = await ReadSessionAsync(connection);
        Assert.Equal(settings.InitialCatalog, before.Database);
        Assert.StartsWith("CodingAgentStoreTest_", before.Database, StringComparison.Ordinal);
        // Windows account mappings can expose different original/session names.
        // This negative fixture does not claim an admissible production identity.
        Assert.False(string.IsNullOrWhiteSpace(before.OriginalLogin));
        Assert.False(string.IsNullOrWhiteSpace(before.SessionLogin));
        Assert.Equal(0, before.TransactionCount);
        Assert.Equal(1, before.ControlServer);
        Assert.Equal(1, before.AlterAnyLogin);
        Assert.Equal(1, before.ImpersonateAnyLogin);

        string message;
        try
        {
            message = await RejectBootstrapAsync(validator, connection);
        }
        finally
        {
            // A rejected validation must dispose its result reader and leave no
            // open transaction or altered identity on the same non-pooled session.
            Assert.Equal(ConnectionState.Open, connection.State);
            Assert.Equal(before, await ReadSessionAsync(connection));
        }

        foreach (var permission in new[] { "CONTROL SERVER", "ALTER ANY LOGIN", "IMPERSONATE ANY LOGIN" })
            Assert.Contains($"forbidden {permission} is effective", message, StringComparison.Ordinal);
    }

    private static async Task<string> RejectBootstrapAsync(string validator, SqlConnection connection)
    {
        switch (validator)
        {
            case "Runtime":
            {
                var error = await Assert.ThrowsAsync<RuntimePermissionValidationException>(
                    () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));
                Assert.Equal(RuntimePermissionValidationFailureKind.Contract, error.FailureKind);
                return error.Message;
            }
            case "CommandApproval":
            {
                var error = await Assert.ThrowsAsync<CommandApprovalOperatorPermissionValidationException>(
                    () => SqlServerCommandApprovalOperatorPermissionValidator.ValidateAsync(connection));
                Assert.Equal(CommandApprovalOperatorPermissionValidationFailureKind.Contract, error.FailureKind);
                return error.Message;
            }
            case "CommitRecovery":
            {
                var error = await Assert.ThrowsAsync<CommitException>(
                    () => CommitValidator.ValidateAsync(connection));
                Assert.Equal(CommitFailureKind.Contract, error.FailureKind);
                return error.Message;
            }
            case "TokenRecovery":
            {
                var error = await Assert.ThrowsAsync<TokenException>(
                    () => TokenValidator.ValidateAsync(connection));
                Assert.Equal(TokenFailureKind.Contract, error.FailureKind);
                return error.Message;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(validator));
        }
    }

    private static async Task<SessionState> ReadSessionAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DB_NAME(), CONVERT(int, @@SPID), CONVERT(int, USER_ID()),
                   ORIGINAL_LOGIN(), SUSER_SNAME(), @@TRANCOUNT,
                   CONVERT(int, HAS_PERMS_BY_NAME(NULL, NULL, N'CONTROL SERVER')),
                   CONVERT(int, HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER ANY LOGIN')),
                   CONVERT(int, HAS_PERMS_BY_NAME(NULL, NULL, N'IMPERSONATE ANY LOGIN'));
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var state = new SessionState(
            reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.GetString(3), reader.GetString(4), reader.GetInt32(5),
            reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8));
        Assert.False(await reader.ReadAsync());
        Assert.False(await reader.NextResultAsync());
        return state;
    }

    private sealed record SessionState(
        string Database,
        int SessionId,
        int UserId,
        string OriginalLogin,
        string SessionLogin,
        int TransactionCount,
        int ControlServer,
        int AlterAnyLogin,
        int ImpersonateAnyLogin);
}
