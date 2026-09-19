using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.CommandApprovals;

internal enum CommandApprovalOperatorPermissionValidationFailureKind
{
    Contract,
    Indeterminate
}

internal sealed class CommandApprovalOperatorPermissionValidationException(
    CommandApprovalOperatorPermissionValidationFailureKind failureKind,
    string message) : InvalidOperationException(message)
{
    internal CommandApprovalOperatorPermissionValidationFailureKind FailureKind { get; } = failureKind;
}

/// <summary>
/// Validates the effective SQL Server permissions of the isolated command-approval operator identity.
/// Database/schema grants and column-scoped data permissions are included in the checks.
/// </summary>
public static class SqlServerCommandApprovalOperatorPermissionValidator
{
    private const int CommandTimeoutSeconds = 60;
    // Read enough role-token rows to report the first bounded set of unexpected memberships
    // by name while still rejecting larger manifests without unbounded materialization.
    private const int MaximumEffectiveRoleTokenRows = 32;
    private const string OperatorRole = "coding_agent_command_approval_operator";
    private const string GrantOrDenyTokenUsage = "GRANT OR DENY";
    private const string CurrentDatabaseSecurable = "<current-database>";
    private const string ServerSecurable = "<server>";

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
    private static readonly string[] RequiredOperatorProcedures =
    [
        "ListPendingAgentCommandApprovalsForOperator",
        "GetAgentCommandApprovalForOperator",
        "GetAgentCommandApprovalOperatorCredentialRevocations",
        "DecideAgentCommandApprovalAndRequeueJob"
    ];

    private static readonly string[] ForbiddenOperatorProcedures =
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

    private static readonly PermissionRule[] PermissionRules = CreatePermissionRules();

    /// <summary>Validates the current execution context of an already-open SQL connection.</summary>
    /// <exception cref="CommandApprovalOperatorPermissionValidationException">
    /// Thrown when identity membership or effective permissions violate the operator contract,
    /// or when validation cannot be completed conclusively.
    /// </exception>
    public static async Task ValidateAsync(
        SqlConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();

        if (connection.State != ConnectionState.Open)
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation requires an open connection.");
        }

        try
        {
            await ValidateCoreAsync(connection, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SqlException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Command-approval operator SQL permission validation was canceled.",
                cancellationToken);
        }
        catch (SqlException exception)
        {
            throw Indeterminate(
                $"Command-approval operator SQL permission validation could not be completed " +
                $"(SQL Server error {exception.Number}).");
        }
        catch (Exception exception) when (
            exception is not CommandApprovalOperatorPermissionValidationException &&
            exception is InvalidCastException or InvalidOperationException or
            IndexOutOfRangeException or SqlNullValueException)
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned an unreadable " +
                "or invalid result protocol.");
        }
    }

    private static async Task ValidateCoreAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = CreateValidationCommand(connection);
        await using var reader = await command.ExecuteReaderAsync(
            CommandBehavior.SequentialAccess,
            cancellationToken);
        EnsureResultShape(
            reader,
            "identity",
            "OriginalLogin",
            "SessionLogin",
            "DatabaseUser",
            "CurrentUser",
            "EngineEdition",
            "SupportsLoginSecurablePermissionScan",
            "ServerExecutionContextIsOriginal");

        if (!await reader.ReadAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned no identity row.");
        }

        var identity = new OperatorIdentity(
            GetNullableString(reader, 0),
            GetNullableString(reader, 1),
            GetNullableString(reader, 2),
            GetNullableString(reader, 3),
            GetNullableInt32(reader, 4),
            GetNullableInt32(reader, 5),
            GetNullableInt32(reader, 6));
        var violations = new OperatorPermissionDiagnostics();

        if (await reader.ReadAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned multiple identity rows.");
        }

        if (!HasExpectedEngineEditionCapabilities(
                identity.EngineEdition,
                identity.SupportsLoginSecurablePermissionScan))
        {
            violations.Add(
                $"unsupported or inconsistent SQL Server engine edition " +
                $"{identity.EngineEdition?.ToString() ?? "<null>"} with LOGIN-securable scan capability " +
                $"{identity.SupportsLoginSecurablePermissionScan?.ToString() ?? "<null>"}; expected " +
                "EngineEdition 1, 2, 3, 4, or 8 with capability 1, or EngineEdition 5 with capability 0");
        }

        if (identity.ServerExecutionContextIsOriginal != 1)
        {
            violations.Add(
                "server execution context is impersonated or indeterminate " +
                "(ORIGINAL_LOGIN() and SUSER_SNAME() must be non-null and equal)");
        }

        if (string.IsNullOrWhiteSpace(identity.DatabaseUser) ||
            string.IsNullOrWhiteSpace(identity.CurrentUser) ||
            !string.Equals(identity.DatabaseUser, identity.CurrentUser, StringComparison.Ordinal))
        {
            violations.Add(
                "database execution context is null, blank, or inconsistent " +
                "(USER_NAME() and CURRENT_USER must be non-null and equal)");
        }

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned no database-role token result set.");
        }

        EnsureResultShape(reader, "database-role token", "PrincipalId", "RoleName", "TokenUsage");
        var databaseRoleTokens = await ReadEffectiveRoleTokensAsync(
            reader, MaximumEffectiveRoleTokenRows, "database-role token", cancellationToken);
        violations.AddRange(ValidateEffectiveRoleTokens(
            "database",
            databaseRoleTokens,
            AllowedDatabaseRoleTokens));

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned no server-role token result set.");
        }

        EnsureResultShape(reader, "server-role token", "PrincipalId", "RoleName", "TokenUsage");
        var expectedServerRoleTokens = identity.SupportsLoginSecurablePermissionScan == 1
            ? AllowedServerRoleTokens
            : [];
        var serverRoleTokens = await ReadEffectiveRoleTokensAsync(
            reader, MaximumEffectiveRoleTokenRows, "server-role token", cancellationToken);
        violations.AddRange(ValidateEffectiveRoleTokens(
            "server",
            serverRoleTokens,
            expectedServerRoleTokens));

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned no permission result set.");
        }

        EnsureResultShape(
            reader,
            "permission",
            "RuleId",
            "SecurableName",
            "SecurableClass",
            "PermissionName",
            "PermissionScope",
            "ExpectedGranted",
            "EffectiveGranted");
        var permissionResults = await ReadPermissionRuleResultsAsync(
            reader, identity.SupportsLoginSecurablePermissionScan == 1, cancellationToken);

        violations.AddRange(ValidatePermissionRuleResults(
            permissionResults,
            identity.SupportsLoginSecurablePermissionScan == 1));

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned no database impersonation result set.");
        }

        EnsureResultShape(reader, "database impersonation", "PrincipalName", "EffectiveGranted");
        while (await reader.ReadAsync(cancellationToken))
            AddImpersonationViolation(violations, "USER", reader);

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned no login impersonation result set.");
        }

        EnsureResultShape(reader, "login impersonation", "PrincipalName", "EffectiveGranted");
        while (await reader.ReadAsync(cancellationToken))
            AddImpersonationViolation(violations, "LOGIN", reader);

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned no metadata visibility result set.");
        }

        EnsureResultShape(reader, "metadata visibility", "PermissionScope", "PermissionName");
        while (await reader.ReadAsync(cancellationToken))
        {
            var scope = GetNullableString(reader, 0);
            var permission = GetNullableString(reader, 1);
            var expectedPermissions = scope switch
            {
                "DATABASE" => ForbiddenDatabaseMetadataVisibilityPermissions,
                "SERVER" => ForbiddenServerMetadataVisibilityPermissions,
                _ => null
            };

            if (expectedPermissions is null ||
                permission is null ||
                !expectedPermissions.Contains(permission, StringComparer.Ordinal))
            {
                violations.Add(
                    $"unexpected metadata visibility permission result " +
                    $"scope={Quote(scope)}, permission={Quote(permission)}");
                continue;
            }

            violations.Add(
                $"forbidden broad metadata visibility permission {permission} is effective at {scope} scope");
        }

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned no elevated server permission result set.");
        }

        EnsureResultShape(reader, "elevated server permission", "PermissionName");
        while (await reader.ReadAsync(cancellationToken))
        {
            var permission = GetNullableString(reader, 0);
            if (string.IsNullOrWhiteSpace(permission))
            {
                violations.Add("unexpected elevated server permission result");
                continue;
            }

            violations.Add($"forbidden elevated server permission {permission} is effective");
        }

        if (await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "Command-approval operator SQL permission validation returned an unexpected result set.");
        }

        if (violations.Count == 0)
            return;

        throw Contract(
            "Command-approval operator SQL effective-permission validation failed. " +
            $"Identity: original login={Quote(identity.OriginalLogin)}, " +
            $"session login={Quote(identity.SessionLogin)}, " +
            $"database user={Quote(identity.DatabaseUser)}, current user={Quote(identity.CurrentUser)}, " +
            $"engine edition={identity.EngineEdition?.ToString() ?? "<null>"}, " +
            $"LOGIN-securable scan capability={identity.SupportsLoginSecurablePermissionScan?.ToString() ?? "<null>"}. " +
            $"The database effective role token must contain exactly {Quote("public")} and {Quote(OperatorRole)}, " +
            $"the server effective role token must contain exactly {Quote("public")} where server-token scanning is supported, " +
            "the execution context must not be impersonated, and the identity must retain only the documented command-approval " +
            "procedure grants and no schema-wide execution authority. Violations: " +
            string.Join("; ", violations));
    }

    internal static bool HasExpectedEngineEditionCapabilities(
        int? engineEdition,
        int? supportsLoginSecurablePermissionScan) =>
        (engineEdition, supportsLoginSecurablePermissionScan) switch
        {
            (1 or 2 or 3 or 4 or 8, 1) => true,
            (5, 0) => true,
            _ => false
        };

    internal static IReadOnlyList<string> ValidatePermissionRuleResults(
        IReadOnlyList<EffectivePermissionRuleResult> permissionResults,
        bool includeServerPermissionRules)
    {
        ArgumentNullException.ThrowIfNull(permissionResults);

        var applicablePermissionRules = GetApplicablePermissionRules(includeServerPermissionRules);
        var violations = new OperatorPermissionDiagnostics();
        var seenRuleIds = new HashSet<string>(StringComparer.Ordinal);

        for (var ordinal = 0; ordinal < permissionResults.Count; ordinal++)
        {
            var result = permissionResults[ordinal];
            if (string.IsNullOrWhiteSpace(result.RuleId))
            {
                violations.Add($"invalid permission rule id at ordinal {ordinal}: {Quote(result.RuleId)}");
            }
            else if (!seenRuleIds.Add(result.RuleId))
            {
                violations.Add($"duplicate permission rule {Quote(result.RuleId)}");
            }

            if (ordinal >= applicablePermissionRules.Length)
            {
                violations.Add($"unexpected permission rule {Quote(result.RuleId)}");
                continue;
            }

            var scope = (PermissionScope)result.PermissionScope;
            if (!Enum.IsDefined(scope))
            {
                violations.Add(
                    $"invalid permission scope {result.PermissionScope} for rule {Quote(result.RuleId)}");
                continue;
            }

            var expectedRule = applicablePermissionRules[ordinal];
            if (!string.Equals(result.RuleId, expectedRule.Id, StringComparison.Ordinal) ||
                !string.Equals(result.SecurableName, expectedRule.SecurableName, StringComparison.Ordinal) ||
                !string.Equals(result.SecurableClass, expectedRule.SecurableClass, StringComparison.Ordinal) ||
                !string.Equals(result.PermissionName, expectedRule.PermissionName, StringComparison.Ordinal) ||
                scope != expectedRule.Scope ||
                result.ExpectedGranted != expectedRule.ExpectedGranted)
            {
                violations.Add($"permission rule result did not match expected ordinal {ordinal}");
                continue;
            }

            if (result.EffectiveGranted is null)
            {
                violations.Add(
                    $"indeterminate {expectedRule.PermissionName} on " +
                    $"{DescribeSecurable(expectedRule.SecurableClass, expectedRule.SecurableName, scope)} " +
                    $"(rule {expectedRule.Id}; HAS_PERMS_BY_NAME returned NULL)");
                continue;
            }

            if (result.EffectiveGranted is not 0 and not 1)
            {
                violations.Add(
                    $"invalid effective-permission result for {expectedRule.PermissionName} on " +
                    $"{DescribeSecurable(expectedRule.SecurableClass, expectedRule.SecurableName, scope)} " +
                    $"(rule {expectedRule.Id})");
                continue;
            }

            var isGranted = result.EffectiveGranted == 1;
            if (isGranted == expectedRule.ExpectedGranted)
                continue;

            violations.Add(expectedRule.ExpectedGranted
                ? $"missing required {expectedRule.PermissionName} on " +
                  $"{DescribeSecurable(expectedRule.SecurableClass, expectedRule.SecurableName, scope)} " +
                  $"(rule {expectedRule.Id})"
                : $"forbidden {expectedRule.PermissionName} is effective on " +
                  $"{DescribeSecurable(expectedRule.SecurableClass, expectedRule.SecurableName, scope)} " +
                  $"(rule {expectedRule.Id})");
        }

        if (permissionResults.Count != applicablePermissionRules.Length)
        {
            violations.Add(
                $"permission validation returned {permissionResults.Count} rules; " +
                $"expected {applicablePermissionRules.Length}");
        }

        return violations;
    }
    private static void EnsureResultShape(
        SqlDataReader reader,
        string resultSet,
        params string[] expectedColumns)
    {
        if (reader.FieldCount != expectedColumns.Length)
        {
            throw Indeterminate(
                $"Command-approval operator SQL permission validation returned an unexpected " +
                $"{resultSet} result-set column count {reader.FieldCount}; expected {expectedColumns.Length}.");
        }

        for (var ordinal = 0; ordinal < expectedColumns.Length; ordinal++)
        {
            if (string.Equals(reader.GetName(ordinal), expectedColumns[ordinal], StringComparison.Ordinal))
                continue;

            throw Indeterminate(
                $"Command-approval operator SQL permission validation returned unexpected " +
                $"{resultSet} column {ordinal}: {Quote(reader.GetName(ordinal))}; " +
                $"expected {Quote(expectedColumns[ordinal])}.");
        }
    }

    private static Task<IReadOnlyList<EffectiveRoleToken>> ReadEffectiveRoleTokensAsync(
        DbDataReader reader,
        int maximumRows,
        string resultSet,
        CancellationToken cancellationToken) =>
        ReadRowsWithMaximumAsync(
            reader, maximumRows, resultSet,
            row => new EffectiveRoleToken(
                GetNullableInt32(row, 0), GetNullableString(row, 1), GetNullableString(row, 2)),
            cancellationToken);

    private static Task<IReadOnlyList<EffectivePermissionRuleResult>> ReadPermissionRuleResultsAsync(
        DbDataReader reader,
        bool includeServerPermissionRules,
        CancellationToken cancellationToken) =>
        ReadRowsWithMaximumAsync(
            reader, GetApplicablePermissionRules(includeServerPermissionRules).Length, "permission",
            row => new EffectivePermissionRuleResult(
                row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
                row.GetByte(4), row.GetBoolean(5), GetNullableInt32(row, 6)),
            cancellationToken);

    private static async Task<IReadOnlyList<T>> ReadRowsWithMaximumAsync<T>(
        DbDataReader reader,
        int maximumRows,
        string resultSet,
        Func<DbDataReader, T> materialize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumRows);
        var rows = new List<T>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasRow = await reader.ReadAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!hasRow)
                return rows;

            // Exact-cardinality contracts cannot admit an excess row. Reject rather
            // than materialize it, drain it here, or return a truncated accepted list.
            if (rows.Count == maximumRows)
            {
                throw Contract(
                    $"Command-approval operator SQL permission validation returned more than {maximumRows} rows " +
                    $"in the {resultSet} result set; refusing to admit a truncated result.");
            }

            rows.Add(materialize(reader));
        }
    }

    private static PermissionRule[] GetApplicablePermissionRules(bool includeServerPermissionRules) =>
        includeServerPermissionRules
            ? PermissionRules
            : PermissionRules.Where(rule =>
                !string.Equals(rule.SecurableClass, "SERVER", StringComparison.Ordinal)).ToArray();

    internal static IReadOnlyList<string> ValidateEffectiveRoleTokens(
        string scope,
        IReadOnlyList<EffectiveRoleToken> roleTokens,
        IReadOnlyCollection<string> expectedRoleNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(roleTokens);
        ArgumentNullException.ThrowIfNull(expectedRoleNames);

        var violations = new OperatorPermissionDiagnostics();
        var expectedRoles = expectedRoleNames.ToHashSet(StringComparer.Ordinal);
        if (expectedRoles.Count != expectedRoleNames.Count)
            violations.Add($"{scope} effective-role token allowlist contains duplicate role names");

        var seenPrincipalIds = new HashSet<int>();
        var seenRoles = new HashSet<string>(StringComparer.Ordinal);
        int? previousPrincipalId = null;
        for (var ordinal = 0; ordinal < roleTokens.Count; ordinal++)
        {
            var token = roleTokens[ordinal];
            if (token.PrincipalId is null || token.PrincipalId < 0)
            {
                violations.Add(
                    $"invalid {scope} effective-role token principal id at ordinal {ordinal}: " +
                    $"{token.PrincipalId?.ToString() ?? "<null>"}");
            }
            else
            {
                if (previousPrincipalId is not null && token.PrincipalId <= previousPrincipalId)
                {
                    violations.Add(
                        $"{scope} effective-role tokens are not in strictly increasing principal-id order " +
                        $"at ordinal {ordinal}");
                }

                previousPrincipalId = token.PrincipalId;
                if (!seenPrincipalIds.Add(token.PrincipalId.Value))
                {
                    violations.Add(
                        $"duplicate {scope} effective-role token principal id {token.PrincipalId.Value}");
                }
            }

            if (string.IsNullOrWhiteSpace(token.RoleName))
            {
                violations.Add(
                    $"invalid {scope} effective-role token name at ordinal {ordinal}: {Quote(token.RoleName)}");
            }
            else
            {
                if (!seenRoles.Add(token.RoleName))
                    violations.Add($"duplicate {scope} effective-role token {Quote(token.RoleName)}");
                if (!expectedRoles.Contains(token.RoleName))
                    violations.Add($"additional {scope} effective-role token {Quote(token.RoleName)} is not allowlisted");
            }

            if (!string.Equals(token.Usage, GrantOrDenyTokenUsage, StringComparison.Ordinal))
            {
                violations.Add(
                    $"invalid {scope} effective-role token usage for {Quote(token.RoleName)}: " +
                    $"{Quote(token.Usage)}; expected {Quote(GrantOrDenyTokenUsage)}");
            }
        }

        if (roleTokens.Count != expectedRoles.Count)
        {
            violations.Add(
                $"{scope} effective-role token validation returned {roleTokens.Count} rows; " +
                $"expected {expectedRoles.Count}");
        }

        foreach (var missingRole in expectedRoles.Except(seenRoles, StringComparer.Ordinal))
            violations.Add($"missing {scope} effective-role token {Quote(missingRole)}");

        return violations;
    }

    private static void AddImpersonationViolation(
        OperatorPermissionDiagnostics violations,
        string securableClass,
        SqlDataReader reader) =>
        AddImpersonationViolation(
            violations, securableClass, GetNullableString(reader, 0), GetNullableInt32(reader, 1));

    internal static void AddImpersonationViolation(
        OperatorPermissionDiagnostics violations,
        string securableClass,
        string? principal,
        int? effective)
    {
        if (principal is null || effective is null)
        {
            violations.Add(
                $"indeterminate IMPERSONATE permission on {securableClass}::{Quote(principal)}");
        }
        else if (effective == 1)
        {
            violations.Add(
                $"forbidden IMPERSONATE is effective on {securableClass}::{Quote(principal)}");
        }
        else if (effective != 0)
        {
            violations.Add(
                $"invalid effective-permission result for IMPERSONATE on {securableClass}::{Quote(principal)}");
        }
    }
    internal static SqlCommand CreateValidationCommand(SqlConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var command = connection.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;
        var payload = PermissionRules.Select((rule, ordinal) => new PermissionRulePayload(
            ordinal,
            rule.Id,
            rule.SecurableName,
            rule.SecurableClass,
            rule.PermissionName,
            (byte)rule.Scope,
            rule.ExpectedGranted));

        command.Parameters.Add(new SqlParameter("@PermissionRulesJson", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(payload)
        });
        command.CommandText = """
            SET NOCOUNT ON;

            DECLARE @EngineEdition int = TRY_CONVERT(int, SERVERPROPERTY(N'EngineEdition'));
            DECLARE @SupportsLoginSecurablePermissionScan int =
                CASE
                    WHEN @EngineEdition IN (1, 2, 3, 4, 8) THEN 1
                    WHEN @EngineEdition = 5 THEN 0
                    ELSE NULL
                END;

            SELECT ORIGINAL_LOGIN() AS OriginalLogin,
                   SUSER_SNAME() AS SessionLogin,
                   USER_NAME() AS DatabaseUser,
                   CURRENT_USER AS CurrentUser,
                   @EngineEdition AS EngineEdition,
                   @SupportsLoginSecurablePermissionScan AS SupportsLoginSecurablePermissionScan,
                   CONVERT(int,
                       CASE
                           WHEN ORIGINAL_LOGIN() IS NOT NULL
                            AND SUSER_SNAME() IS NOT NULL
                            AND ORIGINAL_LOGIN() = SUSER_SNAME()
                           THEN 1
                           ELSE 0
                       END) AS ServerExecutionContextIsOriginal;

            SELECT CONVERT(int, tokens.principal_id) AS PrincipalId,
                   CONVERT(nvarchar(128), tokens.name) AS RoleName,
                   CONVERT(nvarchar(60), tokens.[usage]) AS TokenUsage
            FROM sys.user_token AS tokens
            WHERE tokens.[type] = N'DATABASE ROLE'
               OR tokens.[type] = N'ROLE'
            ORDER BY tokens.principal_id, tokens.name, tokens.[usage];

            IF @SupportsLoginSecurablePermissionScan = 1
            BEGIN
                EXEC sys.sp_executesql N'
                    SELECT CONVERT(int, tokens.principal_id) AS PrincipalId,
                           CONVERT(nvarchar(128), tokens.name) AS RoleName,
                           CONVERT(nvarchar(60), tokens.[usage]) AS TokenUsage
                    FROM sys.login_token AS tokens
                    WHERE tokens.[type] = N''SERVER ROLE''
                    ORDER BY tokens.principal_id, tokens.name, tokens.[usage];';
            END
            ELSE
            BEGIN
                SELECT CONVERT(int, NULL) AS PrincipalId,
                       CONVERT(nvarchar(128), NULL) AS RoleName,
                       CONVERT(nvarchar(60), NULL) AS TokenUsage
                WHERE 1 = 0;
            END;

            WITH PermissionChecks
            (
                Ordinal,
                RuleId,
                SecurableName,
                SecurableClass,
                PermissionName,
                PermissionScope,
                ExpectedGranted
            )
            AS
            (
                SELECT checks.Ordinal,
                       checks.RuleId,
                       checks.SecurableName,
                       checks.SecurableClass,
                       checks.PermissionName,
                       checks.PermissionScope,
                       checks.ExpectedGranted
                FROM OPENJSON(@PermissionRulesJson)
                WITH
                (
                    Ordinal int '$.Ordinal',
                    RuleId nvarchar(256) '$.RuleId',
                    SecurableName nvarchar(776) '$.SecurableName',
                    SecurableClass nvarchar(60) '$.SecurableClass',
                    PermissionName nvarchar(60) '$.PermissionName',
                    PermissionScope tinyint '$.PermissionScope',
                    ExpectedGranted bit '$.ExpectedGranted'
                ) AS checks
                WHERE checks.SecurableClass <> N'SERVER'
                   OR @SupportsLoginSecurablePermissionScan = 1
            )
            SELECT checks.RuleId,
                   checks.SecurableName,
                   checks.SecurableClass,
                   checks.PermissionName,
                   checks.PermissionScope,
                   checks.ExpectedGranted,
                   CONVERT(int,
                       CASE
                           WHEN checks.PermissionScope = 1 THEN
                               CASE
                                   /*
                                    * Explicit CONTROL DENY can intentionally hide a protected table from
                                    * OBJECT_ID even though the table exists. Check the securable-level
                                    * permission first; a deterministic zero is safe, while NULL still means
                                    * the permission contract itself could not be evaluated.
                                    */
                                   WHEN HAS_PERMS_BY_NAME
                                       (
                                           checks.SecurableName,
                                           checks.SecurableClass,
                                           checks.PermissionName
                                       ) IS NULL THEN NULL
                                   WHEN HAS_PERMS_BY_NAME
                                       (
                                           checks.SecurableName,
                                           checks.SecurableClass,
                                           checks.PermissionName
                                       ) = 1 THEN 1
                                   WHEN OBJECT_ID(checks.SecurableName, N'U') IS NULL THEN 0
                                   WHEN EXISTS
                                   (
                                       SELECT 1
                                       FROM sys.columns AS columns
                                       WHERE columns.object_id = OBJECT_ID(checks.SecurableName, N'U')
                                         AND HAS_PERMS_BY_NAME
                                             (
                                                 checks.SecurableName,
                                                 checks.SecurableClass,
                                                 checks.PermissionName,
                                                 columns.name,
                                                 N'COLUMN'
                                             ) = 1
                                   ) THEN 1
                                   ELSE 0
                               END
                           ELSE HAS_PERMS_BY_NAME
                               (
                                   CASE checks.SecurableClass
                                       WHEN N'DATABASE' THEN DB_NAME()
                                       WHEN N'SERVER' THEN NULL
                                       ELSE checks.SecurableName
                                   END,
                                   CASE checks.SecurableClass
                                       WHEN N'SERVER' THEN NULL
                                       ELSE checks.SecurableClass
                                   END,
                                   checks.PermissionName
                               )
                       END) AS EffectiveGranted
            FROM PermissionChecks AS checks
            ORDER BY checks.Ordinal;

            SELECT target_principal.name AS PrincipalName,
                   CONVERT(int, HAS_PERMS_BY_NAME(
                       target_principal.name,
                       N'USER',
                       N'IMPERSONATE')) AS EffectiveGranted
            FROM sys.database_principals AS target_principal
            WHERE target_principal.principal_id <> DATABASE_PRINCIPAL_ID()
              AND target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')
              AND target_principal.name NOT IN (N'INFORMATION_SCHEMA', N'sys')
            ORDER BY target_principal.principal_id;

            SELECT target_principal.name AS PrincipalName,
                   CONVERT(int, HAS_PERMS_BY_NAME(
                       target_principal.name,
                       N'LOGIN',
                       N'IMPERSONATE')) AS EffectiveGranted
            FROM sys.server_principals AS target_principal
            WHERE @SupportsLoginSecurablePermissionScan = 1
              AND target_principal.name <> SUSER_SNAME()
              AND target_principal.type IN (N'S', N'U', N'G', N'C', N'K', N'E', N'X')
            ORDER BY target_principal.principal_id;

            SELECT N'DATABASE' AS PermissionScope,
                   permission.permission_name AS PermissionName
            FROM sys.fn_my_permissions(NULL, N'DATABASE') AS permission
            WHERE permission.permission_name IN
                  (
                      N'VIEW DEFINITION',
                      N'VIEW SECURITY DEFINITION',
                      N'VIEW PERFORMANCE DEFINITION',
                      N'VIEW CRYPTOGRAPHICALLY SECURED DEFINITION'
                  )
            UNION ALL
            SELECT N'SERVER' AS PermissionScope,
                   permission.permission_name AS PermissionName
            FROM sys.fn_my_permissions(NULL, N'SERVER') AS permission
            WHERE @SupportsLoginSecurablePermissionScan = 1
              AND permission.permission_name IN
                  (
                      N'VIEW ANY DEFINITION',
                      N'VIEW ANY SECURITY DEFINITION',
                      N'VIEW ANY PERFORMANCE DEFINITION',
                      N'VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION'
                  )
            ORDER BY PermissionScope, PermissionName;

            SELECT permission.permission_name AS PermissionName
            FROM sys.fn_my_permissions(NULL, N'SERVER') AS permission
            WHERE @SupportsLoginSecurablePermissionScan = 1
              AND
              (
                  permission.permission_name LIKE N'ALTER%'
                  OR permission.permission_name LIKE N'CREATE%'
                  OR permission.permission_name LIKE N'EXECUTE%'
                  OR permission.permission_name IN
                     (
                         N'ADMINISTER BULK OPERATIONS',
                         N'CONTROL SERVER',
                         N'EXTERNAL ACCESS ASSEMBLY',
                         N'IMPERSONATE ANY LOGIN',
                         N'SHUTDOWN',
                         N'UNSAFE ASSEMBLY'
                     )
              )
            ORDER BY permission.permission_name;
            """;
        return command;
    }
    private static PermissionRule[] CreatePermissionRules()
    {
        var rules = new List<PermissionRule>();

        foreach (var permission in new[]
                 {
                     "CONTROL",
                     "ALTER",
                     "TAKE OWNERSHIP",
                     "ALTER ANY USER",
                     "ALTER ANY ROLE",
                     "CREATE USER",
                     "CREATE ROLE"
                 })
        {
            rules.Add(new PermissionRule(
                $"database-{permission.ToLowerInvariant().Replace(' ', '-')}",
                CurrentDatabaseSecurable,
                "DATABASE",
                permission,
                PermissionScope.Securable,
                false));
        }

        foreach (var permission in new[] { "CONTROL SERVER", "ALTER ANY LOGIN", "IMPERSONATE ANY LOGIN" })
        {
            rules.Add(new PermissionRule(
                $"server-{permission.ToLowerInvariant().Replace(' ', '-')}",
                ServerSecurable,
                "SERVER",
                permission,
                PermissionScope.Securable,
                false));
        }

        foreach (var permission in new[] { "VIEW DEFINITION", "EXECUTE", "ALTER", "CONTROL", "TAKE OWNERSHIP" })
        {
            rules.Add(new PermissionRule(
                $"schema-agent-{permission.ToLowerInvariant().Replace(' ', '-')}",
                "agent",
                "SCHEMA",
                permission,
                PermissionScope.Securable,
                false));
        }

        foreach (var procedure in RequiredOperatorProcedures)
        {
            rules.Add(new PermissionRule(
                $"procedure-{procedure.ToLowerInvariant()}-execute",
                $"agent.{procedure}",
                "OBJECT",
                "EXECUTE",
                PermissionScope.Securable,
                true));
        }

        foreach (var procedure in ForbiddenOperatorProcedures)
        {
            rules.Add(new PermissionRule(
                $"procedure-{procedure.ToLowerInvariant()}-execute",
                $"agent.{procedure}",
                "OBJECT",
                "EXECUTE",
                PermissionScope.Securable,
                false));
        }

        foreach (var table in ProtectedTables)
        {
            foreach (var permission in ForbiddenTablePermissions)
            {
                var scope = permission is "SELECT" or "INSERT" or "UPDATE"
                    ? PermissionScope.AnyColumn
                    : PermissionScope.Securable;
                rules.Add(new PermissionRule(
                    $"table-{table.ToLowerInvariant()}-{permission.ToLowerInvariant().Replace(' ', '-')}",
                    $"agent.{table}",
                    "OBJECT",
                    permission,
                    scope,
                    false));
            }
        }

        return [.. rules];
    }

    private static CommandApprovalOperatorPermissionValidationException Contract(string message) =>
        new(CommandApprovalOperatorPermissionValidationFailureKind.Contract, message);

    private static CommandApprovalOperatorPermissionValidationException Indeterminate(string message) =>
        new(CommandApprovalOperatorPermissionValidationFailureKind.Indeterminate, message);

    private static string DescribeSecurable(
        string securableClass,
        string securableName,
        PermissionScope scope) =>
        scope == PermissionScope.AnyColumn
            ? $"any column of {securableClass}::{securableName}"
            : $"{securableClass}::{securableName}";

    private static string? GetNullableString(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? GetNullableInt32(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static string Quote(string? value) => OperatorPermissionDiagnostics.Quote(value);

    private enum PermissionScope : byte
    {
        Securable = 0,
        AnyColumn = 1
    }

    private sealed record PermissionRulePayload(
        int Ordinal,
        string RuleId,
        string SecurableName,
        string SecurableClass,
        string PermissionName,
        byte PermissionScope,
        bool ExpectedGranted);

    private sealed record PermissionRule(
        string Id,
        string SecurableName,
        string SecurableClass,
        string PermissionName,
        PermissionScope Scope,
        bool ExpectedGranted);

    internal sealed record EffectiveRoleToken(
        int? PrincipalId,
        string? RoleName,
        string? Usage);

    internal sealed record EffectivePermissionRuleResult(
        string? RuleId,
        string? SecurableName,
        string? SecurableClass,
        string? PermissionName,
        byte PermissionScope,
        bool ExpectedGranted,
        int? EffectiveGranted);

    private sealed record OperatorIdentity(
        string? OriginalLogin,
        string? SessionLogin,
        string? DatabaseUser,
        string? CurrentUser,
        int? EngineEdition,
        int? SupportsLoginSecurablePermissionScan,
        int? ServerExecutionContextIsOriginal);
}
