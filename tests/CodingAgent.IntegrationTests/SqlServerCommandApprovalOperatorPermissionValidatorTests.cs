using System.Collections;
using System.Data;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerCommandApprovalOperatorPermissionValidatorTests(
    SqlServerAgentJobStoreDatabase database)
{
    private const string OperatorRole = "coding_agent_command_approval_operator";
    private const string RuntimeRole = "coding_agent_runtime";
    private const string SecurityAdminRole = "coding_agent_command_approval_security_admin";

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
        "VIEW CRYPTOGRAPHICALLY SECURED DEFINITION"
    ];

    private static readonly string[] ForbiddenServerMetadataVisibilityPermissions =
    [
        "VIEW ANY DEFINITION",
        "VIEW ANY SECURITY DEFINITION",
        "VIEW ANY PERFORMANCE DEFINITION",
        "VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION"
    ];

    private static readonly string[] ForbiddenDatabasePermissions =
    [
        "CONTROL",
        "ALTER",
        "TAKE OWNERSHIP",
        "ALTER ANY USER",
        "ALTER ANY ROLE",
        "CREATE USER",
        "CREATE ROLE"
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
        "EXECUTE",
        "ALTER",
        "CONTROL",
        "TAKE OWNERSHIP"
    ];
    private static readonly string[] RequiredProcedures =
    [
        "ListPendingAgentCommandApprovalsForOperator",
        "GetAgentCommandApprovalForOperator",
        "GetAgentCommandApprovalOperatorCredentialRevocations",
        "DecideAgentCommandApprovalAndRequeueJob"
    ];

    private static readonly string[] ForbiddenProcedures =
    [
        "DecideAgentCommandApprovalRequest",
        "CreateAgentCommandApprovalRequest",
        "SuspendAgentJobForCommandApproval",
        "ListExpiredAgentCommandApprovalsForReaper",
        "ExpireAgentCommandApprovalAndRequeueJob",
        "ExpireAgentCommandApprovalRequest",
        "RequestAgentJobCancellation",
        "AssertAgentJobCancellationAcknowledgement",
        "ResolveAgentCommandApproval",
        "LoadAgentCommandApprovalForDispatch",
        "AssertNoAgentCommandApprovalForDispatch",
        "ConsumeAgentCommandApprovalForDispatch",
        "RevokeAgentCommandApprovalOperatorCredential"
    ];

    private static readonly string[] ProtectedTables =
    [
        "AgentCommandApprovalRequests",
        "AgentCommandApprovalEvents",
        "AgentCommandApprovalOperatorCredentialRevocations",
        "AgentJobCancellationRequests",
        "AgentJobCancellationIdempotency",
        "AgentJobs",
        "AgentJobEvents"
    ];

    private static readonly string[] ForbiddenTablePermissions =
    [
        "SELECT",
        "INSERT",
        "UPDATE",
        "DELETE",
        "ALTER",
        "CONTROL",
        "TAKE OWNERSHIP"
    ];

    [Fact]
    public void PermissionRules_EncodeExactLeastPrivilegeContract()
    {
        Assert.Equal(AllowedDatabaseRoleTokens, GetPrivateStringCollection("AllowedDatabaseRoleTokens"));
        Assert.Equal(AllowedServerRoleTokens, GetPrivateStringCollection("AllowedServerRoleTokens"));
        Assert.Equal(
            ForbiddenDatabaseMetadataVisibilityPermissions,
            GetPrivateStringCollection("ForbiddenDatabaseMetadataVisibilityPermissions"));
        Assert.Equal(
            ForbiddenServerMetadataVisibilityPermissions,
            GetPrivateStringCollection("ForbiddenServerMetadataVisibilityPermissions"));
        Assert.Equal(RequiredProcedures, GetPrivateStringCollection("RequiredOperatorProcedures"));
        Assert.Equal(ForbiddenProcedures, GetPrivateStringCollection("ForbiddenOperatorProcedures"));
        Assert.Equal(ProtectedTables, GetPrivateStringCollection("ProtectedTables"));
        Assert.Equal(ForbiddenTablePermissions, GetPrivateStringCollection("ForbiddenTablePermissions"));

        var rules = GetRules();
        Assert.Equal(
            ForbiddenDatabasePermissions.Length +
            ForbiddenServerPermissions.Length +
            ForbiddenSchemaPermissions.Length +
            RequiredProcedures.Length +
            ForbiddenProcedures.Length +
            (ProtectedTables.Length * ForbiddenTablePermissions.Length),
            rules.Count);
        Assert.Equal(rules.Count, rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count());

        foreach (var permission in ForbiddenDatabasePermissions)
        {
            AssertRule(
                rules,
                "<current-database>",
                "DATABASE",
                permission,
                "Securable",
                expectedGranted: false);
        }

        foreach (var permission in ForbiddenServerPermissions)
        {
            AssertRule(
                rules,
                "<server>",
                "SERVER",
                permission,
                "Securable",
                expectedGranted: false);
        }

        foreach (var permission in ForbiddenSchemaPermissions)
        {
            AssertRule(
                rules,
                "agent",
                "SCHEMA",
                permission,
                "Securable",
                expectedGranted: false);
        }

        foreach (var procedure in RequiredProcedures)
        {
            AssertRule(
                rules,
                $"agent.{procedure}",
                "OBJECT",
                "EXECUTE",
                "Securable",
                expectedGranted: true);
        }

        foreach (var procedure in ForbiddenProcedures)
        {
            AssertRule(
                rules,
                $"agent.{procedure}",
                "OBJECT",
                "EXECUTE",
                "Securable",
                expectedGranted: false);
        }

        foreach (var table in ProtectedTables)
        {
            foreach (var permission in ForbiddenTablePermissions)
            {
                AssertRule(
                    rules,
                    $"agent.{table}",
                    "OBJECT",
                    permission,
                    permission is "SELECT" or "INSERT" or "UPDATE" ? "AnyColumn" : "Securable",
                    expectedGranted: false);
            }
        }
    }

    [Fact]
    public void ValidationCommand_UsesStrictEngineAwareEffectivePermissionProtocol()
    {
        using var connection = new SqlConnection();
        using var command = CreateValidationCommand(connection);
        var normalizedCommandText = NormalizeWhitespace(command.CommandText);

        Assert.Equal(60, command.CommandTimeout);
        Assert.Contains("SERVERPROPERTY(N'EngineEdition')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("@EngineEdition IN (1, 2, 3, 4, 8)", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("@EngineEdition = 5", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("ORIGINAL_LOGIN() = SUSER_SNAME()", normalizedCommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.user_token AS tokens", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("tokens.[type] = N'DATABASE ROLE'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.login_token AS tokens", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("tokens.[type] = N''SERVER ROLE''", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("EXEC sys.sp_executesql", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("OPENJSON(@PermissionRulesJson)", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("checks.SecurableClass <> N'SERVER'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("HAS_PERMS_BY_NAME", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.columns AS columns", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("columns.name, N'COLUMN'", normalizedCommandText, StringComparison.Ordinal);
        Assert.Contains("OBJECT_ID(checks.SecurableName, N'U')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.database_principals AS target_principal", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.server_principals AS target_principal", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.fn_my_permissions(NULL, N'DATABASE')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.fn_my_permissions(NULL, N'SERVER')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'ALTER%'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'CREATE%'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'EXECUTE%'", command.CommandText, StringComparison.Ordinal);

        Assert.Single(command.Parameters.Cast<SqlParameter>());
        var rulesParameter = Assert.Single(
            command.Parameters.Cast<SqlParameter>(),
            parameter => parameter.ParameterName == "@PermissionRulesJson");
        Assert.Equal(SqlDbType.NVarChar, rulesParameter.SqlDbType);
        Assert.Equal(-1, rulesParameter.Size);
        using var rulesJson = JsonDocument.Parse(Assert.IsType<string>(rulesParameter.Value));
        var payload = rulesJson.RootElement.EnumerateArray().ToArray();
        Assert.Equal(GetRules().Count, payload.Length);
        Assert.Equal(0, payload[0].GetProperty("Ordinal").GetInt32());
        Assert.Equal(payload.Length - 1, payload[^1].GetProperty("Ordinal").GetInt32());

        var payloadSecurables = payload
            .Select(item => item.GetProperty("SecurableName").GetString())
            .ToHashSet(StringComparer.Ordinal);
        foreach (var securable in RequiredProcedures
                     .Concat(ForbiddenProcedures)
                     .Select(procedure => $"agent.{procedure}")
                     .Concat(ProtectedTables.Select(table => $"agent.{table}"))
                     .Concat(["<current-database>", "<server>", "agent"]))
        {
            Assert.Contains(securable, payloadSecurables);
        }

        foreach (var objectSecurable in RequiredProcedures
                     .Concat(ForbiddenProcedures)
                     .Select(procedure => $"agent.{procedure}")
                     .Concat(ProtectedTables.Select(table => $"agent.{table}")))
        {
            Assert.DoesNotContain(objectSecurable, command.CommandText, StringComparison.Ordinal);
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
    public void EffectiveRoleTokens_MissingDuplicateMalformedOutOfOrderAndWrongCountRowsFailClosed()
    {
        var violations = ValidateRoleTokens(
            "database",
            [
                new(101, "public", "DENY ONLY"),
                new(101, "public", "GRANT OR DENY"),
                new(100, null, null),
                new(null, "custom_database_role", "GRANT OR DENY")
            ],
            AllowedDatabaseRoleTokens);

        Assert.Contains(violations, violation => violation.Contains("duplicate database effective-role token principal id", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("duplicate database effective-role token 'public'", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("not in strictly increasing principal-id order", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("invalid database effective-role token principal id", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("invalid database effective-role token usage", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("invalid database effective-role token name", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("additional database effective-role token 'custom_database_role'", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains($"missing database effective-role token '{OperatorRole}'", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("returned 4 rows; expected 2", StringComparison.Ordinal));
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
            SqlServerCommandApprovalOperatorPermissionValidator.HasExpectedEngineEditionCapabilities(
                engineEdition,
                supportsLoginSecurablePermissionScan));
    }

    [Fact]
    public void PermissionRuleResults_ExactSqlServerAndAzureManifestsPass()
    {
        Assert.Empty(ValidatePermissionRules(CreateMatchingPermissionRuleResults(includeServerRules: true), true));
        Assert.Empty(ValidatePermissionRules(CreateMatchingPermissionRuleResults(includeServerRules: false), false));
    }

    [Fact]
    public void PermissionRuleResults_DuplicateReorderedTamperedAndWrongCountManifestsFailClosed()
    {
        var baseline = CreateMatchingPermissionRuleResults(includeServerRules: true);

        var duplicate = baseline.ToArray();
        duplicate[1] = duplicate[0];
        var duplicateViolations = ValidatePermissionRules(duplicate, includeServerRules: true);
        Assert.Contains(duplicateViolations, violation => violation.Contains("duplicate permission rule", StringComparison.Ordinal));
        Assert.Contains(duplicateViolations, violation => violation.Contains("did not match expected ordinal 1", StringComparison.Ordinal));

        var reordered = baseline.ToArray();
        (reordered[0], reordered[1]) = (reordered[1], reordered[0]);
        var reorderedViolations = ValidatePermissionRules(reordered, includeServerRules: true);
        Assert.Contains(reorderedViolations, violation => violation.Contains("did not match expected ordinal 0", StringComparison.Ordinal));
        Assert.Contains(reorderedViolations, violation => violation.Contains("did not match expected ordinal 1", StringComparison.Ordinal));

        var tampered = baseline.ToArray();
        tampered[0] = tampered[0] with { SecurableName = "tampered-securable" };
        Assert.Contains(
            ValidatePermissionRules(tampered, includeServerRules: true),
            violation => violation.Contains("did not match expected ordinal 0", StringComparison.Ordinal));

        var invalidScope = baseline.ToArray();
        invalidScope[0] = invalidScope[0] with { PermissionScope = byte.MaxValue };
        Assert.Contains(
            ValidatePermissionRules(invalidScope, includeServerRules: true),
            violation => violation.Contains("invalid permission scope 255", StringComparison.Ordinal));

        var truncated = baseline.Take(baseline.Count - 1).ToArray();
        Assert.Contains(
            ValidatePermissionRules(truncated, includeServerRules: true),
            violation => violation.Contains(
                $"permission validation returned {truncated.Length} rules; expected {baseline.Count}",
                StringComparison.Ordinal));
    }

    [Fact]
    public void PermissionRuleResults_NullInvalidMissingAndForbiddenEffectiveValuesFailClosed()
    {
        var baseline = CreateMatchingPermissionRuleResults(includeServerRules: true);
        var requiredOrdinal = baseline.FindIndex(result => result.ExpectedGranted);
        var forbiddenOrdinal = baseline.FindIndex(result => !result.ExpectedGranted);
        Assert.True(requiredOrdinal >= 0);
        Assert.True(forbiddenOrdinal >= 0);

        var missingRequired = baseline.ToArray();
        missingRequired[requiredOrdinal] = missingRequired[requiredOrdinal] with { EffectiveGranted = 0 };
        Assert.Contains(
            ValidatePermissionRules(missingRequired, includeServerRules: true),
            violation => violation.Contains("missing required EXECUTE", StringComparison.Ordinal));

        var forbiddenEffective = baseline.ToArray();
        forbiddenEffective[forbiddenOrdinal] = forbiddenEffective[forbiddenOrdinal] with { EffectiveGranted = 1 };
        Assert.Contains(
            ValidatePermissionRules(forbiddenEffective, includeServerRules: true),
            violation => violation.Contains("forbidden", StringComparison.Ordinal));

        var indeterminate = baseline.ToArray();
        indeterminate[forbiddenOrdinal] = indeterminate[forbiddenOrdinal] with { EffectiveGranted = null };
        Assert.Contains(
            ValidatePermissionRules(indeterminate, includeServerRules: true),
            violation => violation.Contains("HAS_PERMS_BY_NAME returned NULL", StringComparison.Ordinal));

        var invalid = baseline.ToArray();
        invalid[forbiddenOrdinal] = invalid[forbiddenOrdinal] with { EffectiveGranted = 2 };
        Assert.Contains(
            ValidatePermissionRules(invalid, includeServerRules: true),
            violation => violation.Contains("invalid effective-permission result", StringComparison.Ordinal));
    }
    [Fact]
    public void SchemaScript_DefinesExecuteOnlyOperatorRoleAndProtectedTableDenies()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalizedScript = NormalizeWhitespace(script);

        Assert.Contains(
            "CREATE ROLE coding_agent_command_approval_operator AUTHORIZATION dbo",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);

        var grantedProcedures = Regex.Matches(
                normalizedScript,
                @"GRANT EXECUTE ON OBJECT::agent\.(?<procedure>[A-Za-z0-9_]+) TO coding_agent_command_approval_operator;",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(match => match.Groups["procedure"].Value)
            .ToArray();
        Assert.Equal(RequiredProcedures.Order(StringComparer.Ordinal), grantedProcedures.Order(StringComparer.Ordinal));

        var deniedProcedures = Regex.Matches(
                normalizedScript,
                @"DENY EXECUTE ON OBJECT::agent\.(?<procedure>[A-Za-z0-9_]+) TO coding_agent_command_approval_operator;",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(match => match.Groups["procedure"].Value)
            .ToArray();
        foreach (var procedure in ForbiddenProcedures)
        {
            Assert.Contains(procedure, deniedProcedures, StringComparer.OrdinalIgnoreCase);
        }

        foreach (var table in ProtectedTables)
        {
            Assert.Contains(
                $"DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP ON OBJECT::agent.{table} TO {OperatorRole}",
                normalizedScript,
                StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotMatch(
            new Regex(
                @"GRANT\s+(?:SELECT|INSERT|UPDATE|DELETE|ALTER|CONTROL|TAKE OWNERSHIP)[^;]*?\s+TO\s+coding_agent_command_approval_operator",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            normalizedScript);
        Assert.DoesNotContain(
            $"GRANT EXECUTE ON SCHEMA::agent TO {OperatorRole}",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartupValidator_WhenDisabled_DoesNotReadConfigurationOrTouchDatabase()
    {
        var configuration = new ThrowingConfiguration();
        var validator = new CommandApprovalOperatorStartupValidator(
            new AgentCommandApprovalOperatorOptions { Enabled = false },
            configuration);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await validator.StartAsync(cancellation.Token);

        Assert.Equal(0, configuration.AccessCount);
    }

    [Fact]
    public async Task StartupValidator_WhenConnectionStringIsInvalid_RedactsConnectionDetails()
    {
        const string secretUser = "operator-user-must-not-leak";
        const string secretPassword = "operator-password-must-not-leak";
        const string secretHost = "operator-host-must-not-leak";
        var connectionString =
            $"Server={secretHost};User ID={secretUser};Password={secretPassword};Unsupported Operator Setting=true";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgentCommandApprovalOperator"] = connectionString
            })
            .Build();
        var validator = new CommandApprovalOperatorStartupValidator(
            new AgentCommandApprovalOperatorOptions { Enabled = true },
            configuration);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => validator.StartAsync(CancellationToken.None));
        var diagnostic = exception.ToString();

        Assert.Contains("could not open its isolated SQL connection", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ArgumentException", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretUser, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(secretPassword, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(secretHost, diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(connectionString, diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateAsync_HonorsPreCanceledTokenBeforeInspectingConnection()
    {
        await using var connection = new SqlConnection();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SqlServerCommandApprovalOperatorPermissionValidator.ValidateAsync(
                connection,
                cancellation.Token));
    }

    [Fact]
    public async Task ValidateAsync_ClosedConnectionFailsAsIndeterminate()
    {
        await using var connection = new SqlConnection();

        var exception = await Assert.ThrowsAsync<CommandApprovalOperatorPermissionValidationException>(
            () => SqlServerCommandApprovalOperatorPermissionValidator.ValidateAsync(connection));

        Assert.Equal(
            CommandApprovalOperatorPermissionValidationFailureKind.Indeterminate,
            exception.FailureKind);
        Assert.Contains("requires an open connection", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task CredentialRevocationRoles_EnforceSeparatedProcedureAndTablePermissions()
    {
        var connectionString = await CreateSchemaDatabaseAsync();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var operatorUser = NewPrincipalName("revocation_operator");
        var runtimeUser = NewPrincipalName("revocation_runtime");
        var securityAdminUser = NewPrincipalName("revocation_security_admin");
        await CreateRoleUserAsync(connection, operatorUser, OperatorRole);
        await CreateRoleUserAsync(connection, runtimeUser, RuntimeRole);
        await CreateRoleUserAsync(connection, securityAdminUser, SecurityAdminRole);

        await AssertObjectPermissionAsync(
            connection,
            operatorUser,
            "GetAgentCommandApprovalOperatorCredentialRevocations",
            "EXECUTE",
            expected: 1);
        await AssertObjectPermissionAsync(
            connection,
            operatorUser,
            "RevokeAgentCommandApprovalOperatorCredential",
            "EXECUTE",
            expected: 0);

        await AssertObjectPermissionAsync(
            connection,
            runtimeUser,
            "GetAgentCommandApprovalOperatorCredentialRevocations",
            "EXECUTE",
            expected: 0);
        await AssertObjectPermissionAsync(
            connection,
            runtimeUser,
            "RevokeAgentCommandApprovalOperatorCredential",
            "EXECUTE",
            expected: 0);

        await AssertObjectPermissionAsync(
            connection,
            securityAdminUser,
            "RevokeAgentCommandApprovalOperatorCredential",
            "EXECUTE",
            expected: 1);
        await AssertObjectPermissionAsync(
            connection,
            securityAdminUser,
            "GetAgentCommandApprovalOperatorCredentialRevocations",
            "EXECUTE",
            expected: 0);

        foreach (var user in new[] { operatorUser, runtimeUser, securityAdminUser })
        {
            foreach (var permission in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
            {
                await AssertObjectPermissionAsync(
                    connection,
                    user,
                    "AgentCommandApprovalOperatorCredentialRevocations",
                    permission,
                    expected: 0);
            }
        }
    }

    private async Task<string> CreateSchemaDatabaseAsync()
    {
        database.RequireAvailable();
        return await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
    }


    private static async Task CreateRoleUserAsync(
        SqlConnection connection,
        string userName,
        string roleName)
    {
        var quotedUser = QuoteIdentifier(userName);
        var quotedRole = QuoteIdentifier(roleName);
        await ExecuteAsync(
            connection,
            $"""
            CREATE USER {quotedUser} WITHOUT LOGIN;
            ALTER ROLE {quotedRole} ADD MEMBER {quotedUser};
            """);
    }

    private static async Task AssertObjectPermissionAsync(
        SqlConnection connection,
        string userName,
        string objectName,
        string permissionName,
        int expected)
    {
        var actual = await ReadEffectivePermissionAsUserAsync(
            connection,
            userName,
            $"SELECT CONVERT(int, HAS_PERMS_BY_NAME(N'agent.{objectName}', N'OBJECT', N'{permissionName}'));");
        Assert.Equal(expected, actual);
    }




    private static async Task<int> ReadEffectivePermissionAsUserAsync(
        SqlConnection connection,
        string userName,
        string sql)
    {
        var impersonating = false;
        try
        {
            await ExecuteAsync(
                connection,
                $"EXECUTE AS USER = N'{EscapeSqlLiteral(userName)}';");
            impersonating = true;
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt32(
                await command.ExecuteScalarAsync(),
                System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
        }
    }


    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 30;
        await command.ExecuteNonQueryAsync();
    }

    private static string[] GetPrivateStringCollection(string fieldName)
    {
        var field = typeof(SqlServerCommandApprovalOperatorPermissionValidator).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        return Assert.IsType<string[]>(field.GetValue(null));
    }

    private static IReadOnlyList<PermissionRuleView> GetRules()
    {
        var field = typeof(SqlServerCommandApprovalOperatorPermissionValidator).GetField(
            "PermissionRules",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);

        var values = Assert.IsAssignableFrom<IEnumerable>(field.GetValue(null));
        return values.Cast<object>().Select(value => new PermissionRuleView(
            GetProperty<string>(value, "Id"),
            GetProperty<string>(value, "SecurableName"),
            GetProperty<string>(value, "SecurableClass"),
            GetProperty<string>(value, "PermissionName"),
            GetPropertyValue(value, "Scope").ToString()!,
            GetProperty<bool>(value, "ExpectedGranted"))).ToArray();
    }

    private static SqlCommand CreateValidationCommand(SqlConnection connection)
    {
        var method = typeof(SqlServerCommandApprovalOperatorPermissionValidator).GetMethod(
            "CreateValidationCommand",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<SqlCommand>(method.Invoke(null, [connection]));
    }

    private static T GetProperty<T>(object value, string name) =>
        Assert.IsType<T>(GetPropertyValue(value, name));

    private static object GetPropertyValue(object value, string name)
    {
        var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        return Assert.IsAssignableFrom<object>(property.GetValue(value));
    }

    private static IReadOnlyList<string> ValidateRoleTokens(
        string scope,
        IReadOnlyList<SqlServerCommandApprovalOperatorPermissionValidator.EffectiveRoleToken> roleTokens,
        IReadOnlyCollection<string> expectedRoleNames) =>
        SqlServerCommandApprovalOperatorPermissionValidator.ValidateEffectiveRoleTokens(
            scope,
            roleTokens,
            expectedRoleNames);

    private static IReadOnlyList<string> ValidatePermissionRules(
        IReadOnlyList<SqlServerCommandApprovalOperatorPermissionValidator.EffectivePermissionRuleResult> results,
        bool includeServerRules) =>
        SqlServerCommandApprovalOperatorPermissionValidator.ValidatePermissionRuleResults(
            results,
            includeServerRules);

    private static List<SqlServerCommandApprovalOperatorPermissionValidator.EffectivePermissionRuleResult>
        CreateMatchingPermissionRuleResults(bool includeServerRules)
    {
        using var connection = new SqlConnection();
        using var command = CreateValidationCommand(connection);
        var parameter = Assert.Single(
            command.Parameters.Cast<SqlParameter>(),
            candidate => string.Equals(
                candidate.ParameterName,
                "@PermissionRulesJson",
                StringComparison.Ordinal));
        using var payload = JsonDocument.Parse(Assert.IsType<string>(parameter.Value));

        return payload.RootElement
            .EnumerateArray()
            .Where(rule =>
                includeServerRules ||
                !string.Equals(
                    rule.GetProperty("SecurableClass").GetString(),
                    "SERVER",
                    StringComparison.Ordinal))
            .Select(rule =>
            {
                var expectedGranted = rule.GetProperty("ExpectedGranted").GetBoolean();
                return new SqlServerCommandApprovalOperatorPermissionValidator.EffectivePermissionRuleResult(
                    rule.GetProperty("RuleId").GetString(),
                    rule.GetProperty("SecurableName").GetString(),
                    rule.GetProperty("SecurableClass").GetString(),
                    rule.GetProperty("PermissionName").GetString(),
                    rule.GetProperty("PermissionScope").GetByte(),
                    expectedGranted,
                    expectedGranted ? 1 : 0);
            })
            .ToList();
    }
    private static void AssertRule(
        IEnumerable<PermissionRuleView> rules,
        string securableName,
        string securableClass,
        string permissionName,
        string scope,
        bool expectedGranted)
    {
        var rule = Assert.Single(
            rules,
            candidate =>
                candidate.SecurableName == securableName &&
                candidate.SecurableClass == securableClass &&
                candidate.PermissionName == permissionName);
        Assert.Equal(scope, rule.Scope);
        Assert.Equal(expectedGranted, rule.ExpectedGranted);
    }

    private static string NormalizeWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string NewPrincipalName(string prefix) =>
        $"coding_agent_{prefix}_{Guid.NewGuid():N}";

    private static string QuoteIdentifier(string value) =>
        new SqlCommandBuilder().QuoteIdentifier(value);

    private static string EscapeSqlLiteral(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private sealed record PermissionRuleView(
        string Id,
        string SecurableName,
        string SecurableClass,
        string PermissionName,
        string Scope,
        bool ExpectedGranted);

    private sealed class ThrowingConfiguration : IConfiguration
    {
        public int AccessCount { get; private set; }

        public string? this[string key]
        {
            get => Throw<string?>();
            set => Throw();
        }

        public IEnumerable<IConfigurationSection> GetChildren() =>
            Throw<IEnumerable<IConfigurationSection>>();

        public IChangeToken GetReloadToken() => Throw<IChangeToken>();

        public IConfigurationSection GetSection(string key) => Throw<IConfigurationSection>();

        private T Throw<T>()
        {
            AccessCount++;
            throw new InvalidOperationException("Configuration must not be accessed while the operator is disabled.");
        }

        private void Throw()
        {
            AccessCount++;
            throw new InvalidOperationException("Configuration must not be accessed while the operator is disabled.");
        }
    }
}
