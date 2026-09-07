using System.Data;
using System.Reflection;
using System.Text.Json;
using CodingAgent.LlmTokenReservationRecovery;
using Microsoft.Data.SqlClient;

namespace CodingAgent.UnitTests;

public sealed class SqlServerLlmTokenReservationRecoveryPermissionValidatorTests
{
    private const string OperatorRole = "coding_agent_llm_token_reservation_operator";

    private static readonly string[] AllowedDatabaseRoleTokens =
    [
        "public",
        OperatorRole
    ];

    private static readonly string[] AllowedServerRoleTokens =
    [
        "public"
    ];

    private static readonly string[] ForbiddenDatabaseMetadataVisibilityPermissions =
    [
        "VIEW DEFINITION",
        "VIEW SECURITY DEFINITION",
        "VIEW PERFORMANCE DEFINITION",
        "VIEW CRYPTOGRAPHICALLY SECURED DEFINITION",
        "VIEW DATABASE STATE",
        "VIEW DATABASE PERFORMANCE STATE",
        "VIEW DATABASE SECURITY STATE"
    ];

    private static readonly string[] ForbiddenServerMetadataVisibilityPermissions =
    [
        "VIEW ANY DEFINITION",
        "VIEW ANY SECURITY DEFINITION",
        "VIEW ANY PERFORMANCE DEFINITION",
        "VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION",
        "VIEW SERVER STATE",
        "VIEW SERVER PERFORMANCE STATE",
        "VIEW SERVER SECURITY STATE"
    ];

    private static readonly string[] ForbiddenDatabasePermissions =
    [
        "CONTROL",
        "ALTER",
        "TAKE OWNERSHIP",
        "SELECT",
        "INSERT",
        "UPDATE",
        "DELETE",
        "EXECUTE",
        "ALTER ANY USER",
        "ALTER ANY ROLE",
        "ALTER ANY SCHEMA",
        "CREATE USER",
        "CREATE ROLE",
        "CREATE SCHEMA",
        "CREATE PROCEDURE",
        "CREATE TABLE",
        "CREATE VIEW",
        "CREATE FUNCTION",
        "IMPERSONATE ANY USER"
    ];

    private static readonly string[] ForbiddenServerPermissions =
    [
        "CONTROL SERVER",
        "ALTER ANY LOGIN",
        "IMPERSONATE ANY LOGIN"
    ];

    private static readonly string[] ForbiddenSchemaPermissions =
    [
        "VIEW DEFINITION",
        "ALTER",
        "CONTROL",
        "TAKE OWNERSHIP",
        "SELECT",
        "INSERT",
        "UPDATE",
        "DELETE",
        "EXECUTE"
    ];

    private static readonly string[] RequiredProcedures =
    [
        "ReleaseAgentLlmPreDispatchTokenReservation"
    ];

    private static readonly string[] ProtectedTables =
    [
        "AgentRunAttempts",
        "AgentLlmOperations",
        "AgentLlmDispatchAttempts",
        "AgentLlmTokenReservationRecoveries"
    ];

    [Fact]
    public void PermissionRules_EncodeRecoveryLeastPrivilegeContract()
    {
        Assert.Equal(
            AllowedDatabaseRoleTokens,
            ReadPrivateStringArray("AllowedDatabaseRoleTokens"));
        Assert.Equal(
            AllowedServerRoleTokens,
            ReadPrivateStringArray("AllowedServerRoleTokens"));
        Assert.Equal(
            ForbiddenDatabaseMetadataVisibilityPermissions,
            ReadPrivateStringArray("ForbiddenDatabaseMetadataVisibilityPermissions"));
        Assert.Equal(
            ForbiddenServerMetadataVisibilityPermissions,
            ReadPrivateStringArray("ForbiddenServerMetadataVisibilityPermissions"));
        Assert.Equal(RequiredProcedures, ReadPrivateStringArray("RequiredRecoveryProcedures"));
        Assert.Equal(ProtectedTables, ReadPrivateStringArray("ProtectedTables"));
        Assert.Equal(
            ["SELECT", "INSERT", "UPDATE", "DELETE", "ALTER", "CONTROL", "TAKE OWNERSHIP"],
            ReadPrivateStringArray("ForbiddenTablePermissions"));

        using var connection = new SqlConnection();
        using var command = SqlServerLlmTokenReservationRecoveryPermissionValidator
            .CreateValidationCommand(connection);
        using var payload = JsonDocument.Parse(GetStringParameter(command, "@PermissionRulesJson"));
        var rules = payload.RootElement.EnumerateArray().ToArray();

        Assert.Equal(
            ForbiddenDatabasePermissions.Length +
            ForbiddenServerPermissions.Length +
            ForbiddenSchemaPermissions.Length +
            RequiredProcedures.Length +
            (ProtectedTables.Length * 7),
            rules.Length);
        Assert.Equal(
            rules.Length,
            rules.Select(rule => rule.GetProperty("RuleId").GetString())
                .Distinct(StringComparer.Ordinal)
                .Count());

        foreach (var permission in ForbiddenDatabasePermissions)
        {
            AssertRule(
                rules,
                "<current-database>",
                "DATABASE",
                permission,
                scope: 0,
                expectedGranted: false);
        }

        foreach (var permission in ForbiddenServerPermissions)
        {
            AssertRule(
                rules,
                "<server>",
                "SERVER",
                permission,
                scope: 0,
                expectedGranted: false);
        }

        foreach (var permission in ForbiddenSchemaPermissions)
        {
            AssertRule(
                rules,
                "agent",
                "SCHEMA",
                permission,
                scope: 0,
                expectedGranted: false);
        }

        foreach (var procedure in RequiredProcedures)
            AssertRule(rules, $"agent.{procedure}", "OBJECT", "EXECUTE", scope: 0, expectedGranted: true);

        foreach (var table in ProtectedTables)
        {
            foreach (var permission in ReadPrivateStringArray("ForbiddenTablePermissions"))
            {
                AssertRule(
                    rules,
                    $"agent.{table}",
                    "OBJECT",
                    permission,
                    scope: (byte)(permission is "SELECT" or "INSERT" or "UPDATE" ? 1 : 0),
                    expectedGranted: false);
            }
        }
    }

    [Fact]
    public void ValidationCommand_EnumeratesExactEffectiveRoleTokensAndChecksImpersonation()
    {
        using var connection = new SqlConnection();
        using var command = SqlServerLlmTokenReservationRecoveryPermissionValidator
            .CreateValidationCommand(connection);

        Assert.Equal(CommandType.Text, command.CommandType);
        Assert.Equal(60, command.CommandTimeout);
        Assert.Equal(2, command.Parameters.Count);
        Assert.NotNull(GetStringParameter(command, "@PermissionRulesJson"));
        Assert.Equal(
            RequiredProcedures[0],
            GetStringParameter(command, "@RequiredProcedureName"));

        Assert.Contains("SERVERPROPERTY(N'EngineEdition')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("@EngineEdition IN (1, 2, 3, 4, 8)", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("@EngineEdition = 5", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("ORIGINAL_LOGIN() = SUSER_SNAME()", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.user_token AS tokens", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("WHERE tokens.[type] = N'DATABASE ROLE'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.login_token AS tokens", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("WHERE tokens.[type] = N''SERVER ROLE''", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("IF @SupportsLoginSecurablePermissionScan = 1", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("EXEC sys.sp_executesql", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("WHERE 1 = 0", command.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("IS_ROLEMEMBER", command.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("IS_SRVROLEMEMBER", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.database_principals AS target_principal", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.server_principals AS target_principal", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.fn_my_permissions(NULL, N'DATABASE')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.fn_my_permissions(NULL, N'SERVER')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("target_principal.name", command.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "QUOTENAME(target_principal.name)",
            command.CommandText,
            StringComparison.Ordinal);
        Assert.Contains("WHEN N'SERVER' THEN NULL", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'ALTER%'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'CREATE%'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'EXECUTE%'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("N'CONTROL SERVER'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("N'IMPERSONATE ANY LOGIN'", command.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("IMPERSONATE ANY USER", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.procedures AS procedure_value", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("schema_value.name = N'agent'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("procedure_value.name <> @RequiredProcedureName", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("N'OBJECT',", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("N'EXECUTE') = 1", command.CommandText, StringComparison.Ordinal);

        foreach (var permission in ForbiddenDatabaseMetadataVisibilityPermissions)
            Assert.Contains($"N'{permission}'", command.CommandText, StringComparison.Ordinal);
        foreach (var permission in ForbiddenServerMetadataVisibilityPermissions)
            Assert.Contains($"N'{permission}'", command.CommandText, StringComparison.Ordinal);

        foreach (var securable in RequiredProcedures
                     .Select(name => $"agent.{name}")
                     .Concat(ProtectedTables.Select(name => $"agent.{name}")))
        {
            Assert.DoesNotContain(securable, command.CommandText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EffectiveRoleTokens_ExactDatabaseAndServerAllowlistsPass()
    {
        var databaseViolations = ValidateRoleTokens(
            "database",
            [
                new(0, "public", "GRANT OR DENY"),
                new(101, OperatorRole, "GRANT OR DENY")
            ],
            AllowedDatabaseRoleTokens);
        var serverViolations = ValidateRoleTokens(
            "server",
            [new(2, "public", "GRANT OR DENY")],
            AllowedServerRoleTokens);
        var azureServerViolations = ValidateRoleTokens("server", [], []);

        Assert.Empty(databaseViolations);
        Assert.Empty(serverViolations);
        Assert.Empty(azureServerViolations);
    }

    [Theory]
    [InlineData("custom_database_role")]
    [InlineData("nested_database_role")]
    public void EffectiveRoleTokens_AdditionalDatabaseRoleFailsClosed(string roleName)
    {
        var violations = ValidateRoleTokens(
            "database",
            [
                new(0, "public", "GRANT OR DENY"),
                new(101, OperatorRole, "GRANT OR DENY"),
                new(102, roleName, "GRANT OR DENY")
            ],
            AllowedDatabaseRoleTokens);

        Assert.Contains(
            violations,
            violation => violation.Contains(
                $"additional database effective-role token '{roleName}' is not allowlisted",
                StringComparison.Ordinal));
    }

    [Fact]
    public void EffectiveRoleTokens_AdditionalServerRoleFailsClosed()
    {
        var violations = ValidateRoleTokens(
            "server",
            [
                new(2, "public", "GRANT OR DENY"),
                new(101, "custom_server_role", "GRANT OR DENY")
            ],
            AllowedServerRoleTokens);

        Assert.Contains(
            violations,
            violation => violation.Contains(
                "additional server effective-role token 'custom_server_role' is not allowlisted",
                StringComparison.Ordinal));
    }

    [Fact]
    public void EffectiveRoleTokens_MissingDuplicateMalformedAndOutOfOrderRowsFailClosed()
    {
        var violations = ValidateRoleTokens(
            "database",
            [
                new(101, "public", "DENY ONLY"),
                new(101, "public", "GRANT OR DENY"),
                new(100, null, null)
            ],
            AllowedDatabaseRoleTokens);

        Assert.Contains(violations, violation => violation.Contains("duplicate database effective-role token principal id", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("duplicate database effective-role token 'public'", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("not in strictly increasing principal-id order", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("invalid database effective-role token usage", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("invalid database effective-role token name", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains($"missing database effective-role token '{OperatorRole}'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(2, 1, true)]
    [InlineData(3, 1, true)]
    [InlineData(4, 1, true)]
    [InlineData(8, 1, true)]
    [InlineData(5, 0, true)]
    [InlineData(5, 1, false)]
    [InlineData(3, 0, false)]
    [InlineData(6, 1, false)]
    [InlineData(null, null, false)]
    public void EngineEditionCapabilityContract_IsFailClosed(
        int? engineEdition,
        int? supportsLoginSecurablePermissionScan,
        bool expected)
    {
        Assert.Equal(
            expected,
            SqlServerLlmTokenReservationRecoveryPermissionValidator.HasExpectedEngineEditionCapabilities(
                engineEdition,
                supportsLoginSecurablePermissionScan));
    }

    [Fact]
    public async Task ValidateAsync_ClosedConnectionFailsAsIndeterminate()
    {
        await using var connection = new SqlConnection();

        var exception = await Assert.ThrowsAsync<
            LlmTokenReservationRecoveryPermissionValidationException>(
            () => SqlServerLlmTokenReservationRecoveryPermissionValidator.ValidateAsync(connection));

        Assert.Equal(
            LlmTokenReservationRecoveryPermissionValidationFailureKind.Indeterminate,
            exception.FailureKind);
        Assert.Contains("requires an open connection", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0, "OperatorPermissionContractViolation")]
    [InlineData(1, 2, "OperatorPermissionValidationIndeterminate")]
    public void Database_MapsPermissionValidationFailuresWithoutDowngradingContractViolations(
        int validationFailure,
        int expectedDatabaseFailure,
        string expectedCode)
    {
        var exception = SqlServerLlmTokenReservationRecoveryDatabase
            .ClassifyPermissionValidationFailure(
                (LlmTokenReservationRecoveryPermissionValidationFailureKind)validationFailure);

        Assert.Equal((LlmTokenReservationRecoveryDatabaseFailureKind)expectedDatabaseFailure, exception.FailureKind);
        Assert.Equal(expectedCode, exception.Code);
    }

    [Fact]
    public void DatabaseApply_ValidatesPermissionBeforeCreatingMutationCommand()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryTestPaths.FindRepositoryRoot(),
            "tools",
            "CodingAgent.LlmTokenReservationRecovery",
            "SqlServerLlmTokenReservationRecoveryDatabase.cs"));
        var validationIndex = source.IndexOf(
            "SqlServerLlmTokenReservationRecoveryPermissionValidator.ValidateAsync",
            StringComparison.Ordinal);
        var mutationCommandIndex = source.IndexOf(
            "await using var command = CreateCommand(connection, approval);",
            StringComparison.Ordinal);

        Assert.True(validationIndex >= 0, "Permission validator call was not found.");
        Assert.True(mutationCommandIndex >= 0, "Mutation command creation was not found.");
        Assert.True(
            validationIndex < mutationCommandIndex,
            "Permission validation must finish before the mutation command is created.");
        Assert.Contains("Pooling = false", source, StringComparison.Ordinal);
        Assert.Contains("CommandBehavior.SequentialAccess", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandBehavior.SingleResult", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandBehavior.SingleRow", source, StringComparison.Ordinal);
    }

    private static IReadOnlyList<string> ValidateRoleTokens(
        string scope,
        IReadOnlyList<SqlServerLlmTokenReservationRecoveryPermissionValidator.EffectiveRoleToken> roleTokens,
        IReadOnlyCollection<string> expectedRoleNames) =>
        SqlServerLlmTokenReservationRecoveryPermissionValidator.ValidateEffectiveRoleTokens(
            scope,
            roleTokens,
            expectedRoleNames);

    private static void AssertRule(
        IReadOnlyCollection<JsonElement> rules,
        string securable,
        string securableClass,
        string permission,
        byte scope,
        bool expectedGranted)
    {
        var rule = Assert.Single(
            rules,
            candidate =>
                string.Equals(
                    candidate.GetProperty("SecurableName").GetString(),
                    securable,
                    StringComparison.Ordinal) &&
                string.Equals(
                    candidate.GetProperty("PermissionName").GetString(),
                    permission,
                    StringComparison.Ordinal));
        Assert.Equal(securableClass, rule.GetProperty("SecurableClass").GetString());
        Assert.Equal(scope, rule.GetProperty("PermissionScope").GetByte());
        Assert.Equal(expectedGranted, rule.GetProperty("ExpectedGranted").GetBoolean());
    }

    private static string GetStringParameter(SqlCommand command, string name)
    {
        var parameter = Assert.Single(
            command.Parameters.Cast<SqlParameter>(),
            candidate => string.Equals(candidate.ParameterName, name, StringComparison.Ordinal));
        Assert.Equal(SqlDbType.NVarChar, parameter.SqlDbType);
        return Assert.IsType<string>(parameter.Value);
    }

    private static string[] ReadPrivateStringArray(string fieldName)
    {
        var field = typeof(SqlServerLlmTokenReservationRecoveryPermissionValidator).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        return Assert.IsType<string[]>(field.GetValue(null));
    }

}
