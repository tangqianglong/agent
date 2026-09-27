extern alias CommitRetentionRecovery;
extern alias LlmTokenReservationRecovery;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Journal;
using Microsoft.Data.SqlClient;
using CommitValidator = CommitRetentionRecovery::CodingAgent.CommitRetentionRecovery.SqlServerCommitRetentionRecoveryPermissionValidator;
using TokenValidator = LlmTokenReservationRecovery::CodingAgent.LlmTokenReservationRecovery.SqlServerLlmTokenReservationRecoveryPermissionValidator;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerDatabaseRoleTokenContractTests
{
    [Theory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public void Command_ProjectsBothDocumentedRoleTypesWithoutDiscardingSecurityEvidence(string validator)
    {
        using var connection = new SqlConnection();
        using var command = SqlServerPermissionFunctionContractTests.CreateCommand(validator, connection);
        var projection = Normalize(GetProjection(command));
        // Both are documented sys.user_token values. Keep raw role identity/usage,
        // including duplicates and malformed rows, for strict downstream rejection.
        Assert.Equal(
            "SELECT CONVERT(int, tokens.principal_id) AS PrincipalId, " +
            "CONVERT(nvarchar(128), tokens.name) AS RoleName, " +
            "CONVERT(nvarchar(60), tokens.[usage]) AS TokenUsage " +
            "FROM sys.user_token AS tokens " +
            "WHERE tokens.[type] = N'DATABASE ROLE' OR tokens.[type] = N'ROLE' " +
            "ORDER BY tokens.principal_id, tokens.name, tokens.[usage];", projection);
    }

    [Theory]
    [InlineData("Runtime", "61e5596efb5b8721e9bb9baa1a863f0d377059e8d00629702f4db1f4c61cc400")]
    [InlineData("CommandApproval", "0f70e26df796b25331a159e98c224533a262d67441c8463ebbe6196731ea1b88")]
    [InlineData("CommitRecovery", "0f70e26df796b25331a159e98c224533a262d67441c8463ebbe6196731ea1b88")]
    [InlineData("TokenRecovery", "67669a89c7e9f3ec428d1e7edcfa3aac5d407da161ad289d31084dd8dd9a9da4")]
    public void Command_OnlyDocumentedRolePredicateDiffersFromReviewedSql(string validator, string expectedHash)
    {
        using var connection = new SqlConnection();
        using var command = SqlServerPermissionFunctionContractTests.CreateCommand(validator, connection);
        var reviewed = Normalize(command.CommandText).Replace(
            "WHERE tokens.[type] = N'DATABASE ROLE' OR tokens.[type] = N'ROLE'",
            "WHERE tokens.[type] = N'DATABASE ROLE'", StringComparison.Ordinal);
        Assert.Equal(expectedHash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reviewed))));
    }

    [Theory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public void RolePolicy_AdditionalDuplicateNullAndNonGrantOrDenyRowsRemainRejected(string validator)
    {
        var allowed = new RoleRow[]
        {
            new(0, "public", "GRANT OR DENY"),
            new(101, RoleName(validator), "GRANT OR DENY")
        };
        Assert.Empty(Evaluate(validator, allowed));
        Assert.NotEmpty(Evaluate(validator, allowed.Append(new(102, "extra-role", "GRANT OR DENY")).ToArray()));
        Assert.NotEmpty(Evaluate(validator, allowed.Append(allowed[1]).ToArray()));
        Assert.NotEmpty(Evaluate(validator, [allowed[0], allowed[1] with { PrincipalId = null }]));
        Assert.NotEmpty(Evaluate(validator, [allowed[0], allowed[1] with { RoleName = null }]));
        foreach (var usage in new string?[] { null, "DENY ONLY", "AUTHENTICATOR", "GRANT OR DENY ", "grant or deny" })
            Assert.NotEmpty(Evaluate(validator, [allowed[0], allowed[1] with { Usage = usage }]));
    }

    [Theory]
    [InlineData("Runtime")]
    [InlineData("CommandApproval")]
    [InlineData("CommitRecovery")]
    [InlineData("TokenRecovery")]
    public void RolePolicy_EmptyOrMissingRequiredRoleRowsRemainRejected(string validator)
    {
        // An empty dbo/bootstrap token must never be made acceptable to repair a
        // projection fixture. Both public and the exact application role are required.
        Assert.NotEmpty(Evaluate(validator, []));
        Assert.NotEmpty(Evaluate(validator, [new(0, "public", "GRANT OR DENY")]));
        Assert.NotEmpty(Evaluate(validator, [new(101, RoleName(validator), "GRANT OR DENY")]));
    }

    internal static string GetProjection(SqlCommand command)
    {
        var match = Regex.Match(command.CommandText,
            @"SELECT CONVERT\(int, tokens\.principal_id\).*?FROM sys\.user_token AS tokens.*?;",
            RegexOptions.Singleline);
        Assert.True(match.Success);
        return match.Value;
    }

    internal static string RoleName(string validator) => validator switch
    {
        "Runtime" => "coding_agent_runtime",
        "CommandApproval" => "coding_agent_command_approval_operator",
        "CommitRecovery" => "coding_agent_commit_retention_operator",
        "TokenRecovery" => "coding_agent_llm_token_reservation_operator",
        _ => throw new ArgumentOutOfRangeException(nameof(validator))
    };

    internal static IReadOnlyList<string> Evaluate(string validator, IReadOnlyList<RoleRow> rows)
    {
        var expected = new[] { "public", RoleName(validator) };
        return validator switch
        {
            "Runtime" => SqlServerRuntimePermissionValidator.ValidateEffectiveRoleTokens("database",
                rows.Select(r => new SqlServerRuntimePermissionValidator.EffectiveRoleToken(r.PrincipalId, r.RoleName, r.Usage)).ToArray(), expected),
            "CommandApproval" => SqlServerCommandApprovalOperatorPermissionValidator.ValidateEffectiveRoleTokens("database",
                rows.Select(r => new SqlServerCommandApprovalOperatorPermissionValidator.EffectiveRoleToken(r.PrincipalId, r.RoleName, r.Usage)).ToArray(), expected),
            "CommitRecovery" => CommitValidator.ValidateEffectiveRoleTokens("database",
                rows.Select(r => new CommitValidator.EffectiveRoleToken(r.PrincipalId, r.RoleName, r.Usage)).ToArray(), expected),
            "TokenRecovery" => TokenValidator.ValidateEffectiveRoleTokens("database",
                rows.Select(r => new TokenValidator.EffectiveRoleToken(r.PrincipalId, r.RoleName, r.Usage)).ToArray(), expected),
            _ => throw new ArgumentOutOfRangeException(nameof(validator))
        };
    }

    internal sealed record RoleRow(int? PrincipalId, string? RoleName, string? Usage);

    private static string Normalize(string value) => Regex.Replace(value, @"\s+", " ").Trim();
}
