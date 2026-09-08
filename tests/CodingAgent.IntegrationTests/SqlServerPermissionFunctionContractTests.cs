extern alias CommitRetentionRecovery;
extern alias LlmTokenReservationRecovery;

using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Journal;
using Microsoft.Data.SqlClient;
using CommitValidator = CommitRetentionRecovery::CodingAgent.CommitRetentionRecovery.SqlServerCommitRetentionRecoveryPermissionValidator;
using TokenValidator = LlmTokenReservationRecovery::CodingAgent.LlmTokenReservationRecovery.SqlServerLlmTokenReservationRecoveryPermissionValidator;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerPermissionFunctionContractTests
{
    private const string OriginalArguments =
        "END, checks.SecurableClass, checks.PermissionName )";
    private const string CorrectedArguments =
        "END, CASE checks.SecurableClass WHEN N'SERVER' THEN NULL " +
        "ELSE checks.SecurableClass END, checks.PermissionName )";

    [Theory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public void Command_ServerPermissionUsesNullSecurableAndNullClass(string validator)
    {
        using var connection = new SqlConnection();
        using var command = CreateCommand(validator, connection);
        var sql = Normalize(command.CommandText);
        var expression = "ELSE HAS_PERMS_BY_NAME ( CASE checks.SecurableClass " +
            "WHEN N'DATABASE' THEN DB_NAME() WHEN N'SERVER' THEN NULL " +
            "ELSE checks.SecurableName " + CorrectedArguments;

        Assert.Contains(expression, sql, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(sql, Regex.Escape(CorrectedArguments)).Cast<Match>());
        Assert.DoesNotContain(OriginalArguments, sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Runtime", "7b6e5b3d22ce6d881036304d519e20be23d8a075c63d8c505285024c6dfcf5cd")]
    [InlineData("CommandApproval", "de7f5826d9ae6cd3cfbc71d6dea3d35dad43487ae7adea5b435a024be2b7bfac")]
    [InlineData("CommitRecovery", "de7f5826d9ae6cd3cfbc71d6dea3d35dad43487ae7adea5b435a024be2b7bfac")]
    [InlineData("TokenRecovery", "d8a383b1f2f4a909aa2435eb435e420e588a62f084e3581becb2a333288c70dc")]
    public void Command_OnlyServerFunctionClassDiffersFromReviewedSql(string validator, string expectedHash)
    {
        using var connection = new SqlConnection();
        using var command = CreateCommand(validator, connection);
        // Revert only this function argument. All identity, token, column, metadata,
        // result-order and native permission-result expressions must remain identical.
        var reviewed = Normalize(command.CommandText)
            .Replace(CorrectedArguments, OriginalArguments, StringComparison.Ordinal);
        var actual = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reviewed)));
        Assert.Equal(expectedHash, actual);
    }

    [Theory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public void Command_ServerRuleIdentityAndForbiddenExpectationsRemainIntact(string validator)
    {
        using var connection = new SqlConnection();
        using var command = CreateCommand(validator, connection);
        var parameter = command.Parameters["@PermissionRulesJson"];
        Assert.Equal(SqlDbType.NVarChar, parameter.SqlDbType);
        Assert.Equal(-1, parameter.Size);
        using var payload = JsonDocument.Parse(Assert.IsType<string>(parameter.Value));
        var rules = payload.RootElement.EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(0, rules.Length), rules.Select(r => r.GetProperty("Ordinal").GetInt32()));
        var server = rules.Where(r => r.GetProperty("SecurableClass").GetString() == "SERVER").ToArray();
        Assert.Equal(new[] { "CONTROL SERVER", "ALTER ANY LOGIN", "IMPERSONATE ANY LOGIN" },
            server.Select(r => r.GetProperty("PermissionName").GetString()));
        Assert.All(server, rule =>
        {
            Assert.False(rule.GetProperty("ExpectedGranted").GetBoolean());
            Assert.Equal(0, rule.GetProperty("PermissionScope").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(rule.GetProperty("RuleId").GetString()));
        });
    }

    [Theory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public void Command_ServerCapabilityGateAndNonserverScopesRemainExplicit(string validator)
    {
        using var connection = new SqlConnection();
        using var command = CreateCommand(validator, connection);
        var sql = Normalize(command.CommandText);
        Assert.Equal(60, command.CommandTimeout);
        Assert.Contains("WHEN @EngineEdition IN (1, 2, 3, 4, 8) THEN 1", sql, StringComparison.Ordinal);
        Assert.Contains("WHEN @EngineEdition = 5 THEN 0 ELSE NULL", sql, StringComparison.Ordinal);
        Assert.Contains("WHERE checks.SecurableClass <> N'SERVER' OR @SupportsLoginSecurablePermissionScan = 1",
            sql, StringComparison.Ordinal);
        Assert.Contains("HAS_PERMS_BY_NAME( target_principal.name, N'USER', N'IMPERSONATE')",
            sql, StringComparison.Ordinal);
        Assert.Contains("HAS_PERMS_BY_NAME( target_principal.name, N'LOGIN', N'IMPERSONATE')",
            sql, StringComparison.Ordinal);
        Assert.Contains("checks.SecurableClass, checks.PermissionName, columns.name, N'COLUMN'",
            sql, StringComparison.Ordinal);
    }

    internal static SqlCommand CreateCommand(string validator, SqlConnection connection) => validator switch
    {
        "Runtime" => SqlServerRuntimePermissionValidator.CreateValidationCommand(connection),
        "CommandApproval" => SqlServerCommandApprovalOperatorPermissionValidator.CreateValidationCommand(connection),
        "CommitRecovery" => CommitValidator.CreateValidationCommand(connection),
        "TokenRecovery" => TokenValidator.CreateValidationCommand(connection),
        _ => throw new ArgumentOutOfRangeException(nameof(validator))
    };

    private static string Normalize(string value) => Regex.Replace(value, @"\s+", " ").Trim();
}
