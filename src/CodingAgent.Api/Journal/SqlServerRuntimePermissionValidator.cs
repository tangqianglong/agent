using System.Data;
using System.Data.SqlTypes;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

internal enum RuntimePermissionValidationFailureKind
{
    Contract,
    Indeterminate
}

internal sealed class RuntimePermissionValidationException(
    RuntimePermissionValidationFailureKind failureKind,
    string message) : InvalidOperationException(message)
{
    internal RuntimePermissionValidationFailureKind FailureKind { get; } = failureKind;
}

/// <summary>
/// Validates the effective permissions of the database identity used by the coding-agent runtime.
/// This validator intentionally inspects the current SQL Server execution context rather than
/// trusting deployment-time role grants alone.
/// </summary>
public static class SqlServerRuntimePermissionValidator
{
    private const int CommandTimeoutSeconds = 60;
    private const string RuntimeRole = "coding_agent_runtime";
    private const string GrantOrDenyTokenUsage = "GRANT OR DENY";
    private const string CurrentDatabaseSecurable = "<current-database>";
    private const string ServerSecurable = "<server>";

    private static readonly string[] AllowedDatabaseRoleTokens =
    [
        "public",
        RuntimeRole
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
    private static readonly string[] RuntimeTables =
    [
        "AgentJobs",
        "AgentJobEvents",
        "AgentConversationEntries",
        "AgentRunAttempts",
        "AgentWorkspaceCheckpoints",
        "AgentDeveloperSessionCheckpoints",
        "AgentDeveloperSessionResults",
        "AgentDeveloperSessionSteps",
        "AgentSourceIntegrations",
        "AgentNodeExecutions",
        "AgentActionOperations",
        "AgentActionOperationEvents",
        "AgentActionObservations",
        "AgentLlmOperations",
        "AgentLlmDispatchAttempts"
    ];

    private static readonly string[] ReadOnlyRuntimeTables =
    [
        "AgentSubmissionAdmissionControl"
    ];

    private static readonly string[] ForbiddenRuntimeTables =
    [
        "AgentSubmissionAdmissionEvents",
        "AgentJobCancellationRequests",
        "AgentJobCancellationIdempotency",
        "AgentCommandApprovalRequests",
        "AgentCommandApprovalEvents",
        "AgentLlmTokenReservationRecoveries",
        "AgentRetainedGitReferenceRecoveries"
    ];

    private static readonly string[] RequiredRuntimeProcedures =
    [
        "SubmitAgentJobDecision",
        "SuspendAgentJobForCommandApproval",
        "ListExpiredAgentCommandApprovalsForReaper",
        "ExpireAgentCommandApprovalAndRequeueJob",
        "RequestAgentJobCancellation",
        "AssertAgentJobCancellationAcknowledgement",
        "ResolveAgentCommandApproval",
        "LoadAgentCommandApprovalForDispatch",
        "AssertNoAgentCommandApprovalForDispatch",
        "ConsumeAgentCommandApprovalForDispatch",
        "FreezeAgentRunAttemptLlmBudget"
    ];

    private static readonly string[] ForbiddenRuntimeProcedures =
    [
        "SetAgentSubmissionAdmissionMode",
        "CreateAgentCommandApprovalRequest",
        "DecideAgentCommandApprovalRequest",
        "DecideAgentCommandApprovalAndRequeueJob",
        "ExpireAgentCommandApprovalRequest",
        "ReleaseAgentLlmPreDispatchTokenReservation",
        "GetRetainedGitReferenceForRecovery",
        "RecordRetainedGitReferenceRecovery"
    ];

    private static readonly HashSet<string> UpdatableTables =
    [
        "AgentWorkspaceCheckpoints",
        "AgentNodeExecutions",
        "AgentActionOperations",
        "AgentLlmOperations"
    ];


    private static readonly string[] AgentJobMutableColumns =
    [
        "Status",
        "Payload",
        "UpdatedAt",
        "CancellationRequested",
        "LeaseOwner",
        "LeaseExpiresAt",
        "FencingToken"
    ];

    private static readonly string[] AgentJobImmutableColumns =
    [
        "JobId",
        "CreatedAt",
        "IdempotencyKeyHash",
        "IdempotencyRequestHash",
        "DecisionIdempotencyKeyHash",
        "DecisionIdempotencyRequestHash",
        "DeploymentRouteSchemaVersion",
        "DeploymentRouteSha256"
    ];

    private static readonly string[] AgentRunAttemptMutableColumns =
    [
        "Status",
        "FinalizationTargetStatus",
        "FinalizationStartedAt",
        "WorkerVersion",
        "LeaseOwner",
        "LeaseExpiresAt",
        "FencingToken",
        "AuthorizedLlmDispatches",
        "ReservedLlmInputTokens",
        "ReservedLlmOutputTokens",
        "ReservedLlmTotalTokens",
        "ConsumedLlmInputTokens",
        "ConsumedLlmOutputTokens",
        "ConsumedLlmTotalTokens",
        "UpdatedAt",
        "CompletedAt"
    ];

    private static readonly string[] AgentRunAttemptImmutableColumns =
    [
        "RunAttemptId",
        "JobId",
        "AttemptNo",
        "RunId",
        "InputHash",
        "JournalMode",
        "OrchestratorVersion",
        "MinimumWorkerVersion",
        "JournalSchemaVersion",
        "WriterArtifactSchemaVersion",
        "WriterArtifactSha256",
        "MaxLlmDispatches",
        "LlmTokenAccountingVersion",
        "MaxLlmInputTokens",
        "MaxLlmOutputTokens",
        "MaxLlmTotalTokens",
        "StartedAt",
        "DeadlineAt"
    ];

    private static readonly string[] LlmDispatchAttemptMutableColumns =
    [
        "Status",
        "TokenAccountingState",
        "InputTokens",
        "OutputTokens",
        "TotalTokens",
        "TokenUsageSettledAt",
        "RawResponse",
        "RawResponseHash",
        "FailureClass",
        "ErrorCode",
        "LastLeaseOwner",
        "LastFencingToken",
        "ObservedAt",
        "CompletedAt"
    ];

    private static readonly string[] LlmDispatchAttemptImmutableColumns =
    [
        "OperationId",
        "DispatchNo",
        "ModelId",
        "RouteFingerprint",
        "StructuredOutput",
        "RequestHash",
        "LlmTokenAccountingVersion",
        "ReservedInputTokens",
        "ReservedOutputTokens",
        "ReservedTotalTokens",
        "AuthorizedAt"
    ];

    private static readonly string[] DeveloperSessionCheckpointMutableColumns =
    [
        "State",
        "FailureClass",
        "ErrorCode",
        "TerminationCode",
        "LastLeaseOwner",
        "LastFencingToken",
        "UpdatedAt",
        "MaterializedAt",
        "CompletedAt",
        "ManualRecoveryAt",
        "AbortedAt"
    ];

    private static readonly string[] DeveloperSessionCheckpointImmutableColumns =
    [
        "SessionId",
        "RunAttemptId",
        "JobId",
        "RunId",
        "AttemptNo",
        "SessionGeneration",
        "ParentWorkspaceId",
        "ParentWorkspaceGeneration",
        "NodeKeyHash",
        "ParentBaselineFingerprint",
        "FingerprintSchemaVersion",
        "ToolSessionContractSchemaVersion",
        "ToolSessionProtocolId",
        "ToolSessionProviderId",
        "ToolCatalogSha256",
        "CreatedAt"
    ];

    private static readonly string[] DeveloperSessionStepMutableColumns =
    [
        "State",
        "ActionType",
        "ActionPayload",
        "ActionHash",
        "ObservationPayload",
        "ObservationHash",
        "ActionCounted",
        "LlmCalls",
        "ReadFiles",
        "Searches",
        "Writes",
        "Builds",
        "Tests",
        "TeamMessages",
        "RepeatedActionCount",
        "NoProgressCount",
        "DiffInspected",
        "HasChanges",
        "LastLeaseOwner",
        "LastFencingToken",
        "UpdatedAt",
        "CompletedAt"
    ];

    private static readonly string[] DeveloperSessionStepImmutableColumns =
    [
        "SessionId",
        "SessionGeneration",
        "RoundNo",
        "SchemaVersion",
        "PromptPayload",
        "PromptHash",
        "CreatedAt"
    ];

    private static readonly string[] SourceIntegrationMutableColumns =
    [
        "State",
        "Revision",
        "LastLeaseOwner",
        "LastFencingToken",
        "LastWorkerVersion",
        "LastOrchestratorVersion",
        "LastMaxLlmDispatches",
        "LastExpectedState",
        "LastTargetState",
        "LastTransitionLeaseOwner",
        "LastTransitionFencingToken",
        "LastTransitionWorkerVersion",
        "LastTransitionOrchestratorVersion",
        "LastTransitionMaxLlmDispatches",
        "LastObservedTreeHash",
        "LastValidationHash",
        "LastCommitSha",
        "LastReasonCode",
        "PatchAppliedTreeHash",
        "ValidationHash",
        "CommitSha",
        "RollbackTreeHash",
        "CompletionTreeHash",
        "ManualRecoveryReason",
        "ManualRecoveryObservedTreeHash",
        "UpdatedAt"
    ];

    private static readonly string[] SourceIntegrationImmutableColumns =
    [
        "RunAttemptId",
        "SourceId",
        "JobId",
        "RunId",
        "AttemptNo",
        "SourceGeneration",
        "PreTreeHash",
        "PostTreeHash",
        "PatchSetHash",
        "CommitRequested",
        "BaseCommitSha",
        "TargetReferenceName",
        "CreatedAt"
    ];

    private static readonly PermissionRule[] PermissionRules = CreatePermissionRules();

    /// <summary>
    /// Verifies role membership and required/forbidden effective permissions for an open connection.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the current database identity is not the runtime role or its effective permissions
    /// do not match the production least-privilege contract.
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
                "SQL Server runtime permission validation requires an open connection.");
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
                "SQL Server runtime permission validation was canceled.",
                cancellationToken);
        }
        catch (SqlException exception)
        {
            throw Indeterminate(
                $"SQL Server runtime permission validation could not be completed " +
                $"(SQL Server error {exception.Number}).");
        }
        catch (Exception exception) when (
            exception is not RuntimePermissionValidationException &&
            exception is InvalidCastException or InvalidOperationException or
            IndexOutOfRangeException or SqlNullValueException)
        {
            throw Indeterminate(
                "SQL Server runtime permission validation returned an unreadable " +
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
                "SQL Server runtime permission validation returned no identity row.");
        }

        var identity = new RuntimeIdentity(
            GetNullableString(reader, 0),
            GetNullableString(reader, 1),
            GetNullableString(reader, 2),
            GetNullableString(reader, 3),
            GetNullableInt32(reader, 4),
            GetNullableInt32(reader, 5),
            GetNullableInt32(reader, 6));
        var violations = new List<string>();

        if (await reader.ReadAsync(cancellationToken))
        {
            throw Indeterminate(
                "SQL Server runtime permission validation returned multiple identity rows.");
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
                "SQL Server runtime permission validation returned no database-role token result set.");
        }

        EnsureResultShape(reader, "database-role token", "PrincipalId", "RoleName", "TokenUsage");
        var databaseRoleTokens = await ReadEffectiveRoleTokensAsync(reader, cancellationToken);
        violations.AddRange(ValidateEffectiveRoleTokens(
            "database",
            databaseRoleTokens,
            AllowedDatabaseRoleTokens));

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "SQL Server runtime permission validation returned no server-role token result set.");
        }

        EnsureResultShape(reader, "server-role token", "PrincipalId", "RoleName", "TokenUsage");
        var serverRoleTokens = await ReadEffectiveRoleTokensAsync(reader, cancellationToken);
        var expectedServerRoleTokens = identity.SupportsLoginSecurablePermissionScan == 1
            ? AllowedServerRoleTokens
            : [];
        violations.AddRange(ValidateEffectiveRoleTokens(
            "server",
            serverRoleTokens,
            expectedServerRoleTokens));

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "SQL Server runtime permission validation returned no permission result set.");
        }

        EnsureResultShape(
            reader,
            "permission",
            "Ordinal",
            "RuleId",
            "SecurableName",
            "SecurableClass",
            "PermissionName",
            "PermissionScope",
            "ExpectedGranted",
            "EffectiveGranted",
            "ColumnName");
        var permissionResults = new List<EffectivePermissionRuleResult>();
        while (await reader.ReadAsync(cancellationToken))
        {
            permissionResults.Add(new EffectivePermissionRuleResult(
                GetNullableInt32(reader, 0),
                GetNullableString(reader, 1),
                GetNullableString(reader, 2),
                GetNullableString(reader, 3),
                GetNullableString(reader, 4),
                reader.GetByte(5),
                reader.GetBoolean(6),
                GetNullableInt32(reader, 7),
                GetNullableString(reader, 8)));
        }

        violations.AddRange(ValidatePermissionRuleResults(
            permissionResults,
            identity.SupportsLoginSecurablePermissionScan == 1));

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "SQL Server runtime permission validation returned no database impersonation result set.");
        }

        EnsureResultShape(reader, "database impersonation", "PrincipalName", "EffectiveGranted");
        while (await reader.ReadAsync(cancellationToken))
            AddImpersonationViolation(violations, "USER", reader);

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "SQL Server runtime permission validation returned no login impersonation result set.");
        }

        EnsureResultShape(reader, "login impersonation", "PrincipalName", "EffectiveGranted");
        while (await reader.ReadAsync(cancellationToken))
            AddImpersonationViolation(violations, "LOGIN", reader);

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw Indeterminate(
                "SQL Server runtime permission validation returned no metadata visibility result set.");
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
                "SQL Server runtime permission validation returned no elevated server permission result set.");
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
                "SQL Server runtime permission validation returned an unexpected result set.");
        }

        if (violations.Count == 0)
            return;

        throw Contract(
            "SQL Server runtime effective-permission validation failed. " +
            $"Identity: original login={Quote(identity.OriginalLogin)}, " +
            $"session login={Quote(identity.SessionLogin)}, " +
            $"database user={Quote(identity.DatabaseUser)}, current user={Quote(identity.CurrentUser)}, " +
            $"engine edition={identity.EngineEdition?.ToString() ?? "<null>"}, " +
            $"LOGIN-securable scan capability={identity.SupportsLoginSecurablePermissionScan?.ToString() ?? "<null>"}. " +
            $"The database effective role token must contain exactly {Quote("public")} and {Quote(RuntimeRole)}, " +
            $"the server effective role token must contain exactly {Quote("public")} where server-token scanning is supported, " +
            "the execution context must not be impersonated, and the identity must retain only the documented runtime " +
            "data and procedure grants without control-plane or recovery authority. Violations: " +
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

        var applicablePermissionRules = includeServerPermissionRules
            ? PermissionRules
            : PermissionRules.Where(rule =>
                !string.Equals(rule.SecurableClass, "SERVER", StringComparison.Ordinal)).ToArray();
        var violations = new List<string>();
        var seenOrdinals = new HashSet<int>();
        var seenRuleIds = new HashSet<string>(StringComparer.Ordinal);

        for (var ordinal = 0; ordinal < permissionResults.Count; ordinal++)
        {
            var result = permissionResults[ordinal];
            if (result.Ordinal is null || result.Ordinal < 0)
            {
                violations.Add(
                    $"invalid permission manifest ordinal at result ordinal {ordinal}: " +
                    $"{result.Ordinal?.ToString() ?? "<null>"}");
            }
            else
            {
                if (!seenOrdinals.Add(result.Ordinal.Value))
                    violations.Add($"duplicate permission manifest ordinal {result.Ordinal.Value}");
                if (result.Ordinal.Value != ordinal)
                {
                    violations.Add(
                        $"permission manifest ordinal {result.Ordinal.Value} did not match result ordinal {ordinal}");
                }
            }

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
            if (result.Ordinal != ordinal ||
                !string.Equals(result.RuleId, expectedRule.Id, StringComparison.Ordinal) ||
                !string.Equals(result.SecurableName, expectedRule.SecurableName, StringComparison.Ordinal) ||
                !string.Equals(result.SecurableClass, expectedRule.SecurableClass, StringComparison.Ordinal) ||
                !string.Equals(result.PermissionName, expectedRule.PermissionName, StringComparison.Ordinal) ||
                scope != expectedRule.Scope ||
                result.ExpectedGranted != expectedRule.ExpectedGranted ||
                !string.Equals(result.ColumnName, expectedRule.ColumnName, StringComparison.Ordinal))
            {
                violations.Add($"permission rule result did not match expected ordinal {ordinal}");
                continue;
            }

            if (result.EffectiveGranted is null)
            {
                violations.Add(
                    $"indeterminate {expectedRule.PermissionName} on " +
                    $"{DescribeSecurable(expectedRule.SecurableClass, expectedRule.SecurableName, scope, expectedRule.ColumnName)} " +
                    $"(rule {expectedRule.Id}; HAS_PERMS_BY_NAME returned NULL)");
                continue;
            }

            if (result.EffectiveGranted is not 0 and not 1)
            {
                violations.Add(
                    $"invalid effective-permission result for {expectedRule.PermissionName} on " +
                    $"{DescribeSecurable(expectedRule.SecurableClass, expectedRule.SecurableName, scope, expectedRule.ColumnName)} " +
                    $"(rule {expectedRule.Id})");
                continue;
            }

            var isGranted = result.EffectiveGranted == 1;
            if (isGranted == expectedRule.ExpectedGranted)
                continue;

            violations.Add(expectedRule.ExpectedGranted
                ? $"missing required {expectedRule.PermissionName} on " +
                  $"{DescribeSecurable(expectedRule.SecurableClass, expectedRule.SecurableName, scope, expectedRule.ColumnName)} " +
                  $"(rule {expectedRule.Id})"
                : $"forbidden {expectedRule.PermissionName} is effective on " +
                  $"{DescribeSecurable(expectedRule.SecurableClass, expectedRule.SecurableName, scope, expectedRule.ColumnName)} " +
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
                $"SQL Server runtime permission validation returned an unexpected " +
                $"{resultSet} result-set column count {reader.FieldCount}; expected {expectedColumns.Length}.");
        }

        for (var ordinal = 0; ordinal < expectedColumns.Length; ordinal++)
        {
            if (string.Equals(reader.GetName(ordinal), expectedColumns[ordinal], StringComparison.Ordinal))
                continue;

            throw Indeterminate(
                $"SQL Server runtime permission validation returned unexpected " +
                $"{resultSet} column {ordinal}: {Quote(reader.GetName(ordinal))}; " +
                $"expected {Quote(expectedColumns[ordinal])}.");
        }
    }

    private static async Task<IReadOnlyList<EffectiveRoleToken>> ReadEffectiveRoleTokensAsync(
        SqlDataReader reader,
        CancellationToken cancellationToken)
    {
        var tokens = new List<EffectiveRoleToken>();
        while (await reader.ReadAsync(cancellationToken))
        {
            tokens.Add(new EffectiveRoleToken(
                GetNullableInt32(reader, 0),
                GetNullableString(reader, 1),
                GetNullableString(reader, 2)));
        }

        return tokens;
    }

    internal static IReadOnlyList<string> ValidateEffectiveRoleTokens(
        string scope,
        IReadOnlyList<EffectiveRoleToken> roleTokens,
        IReadOnlyCollection<string> expectedRoleNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(roleTokens);
        ArgumentNullException.ThrowIfNull(expectedRoleNames);

        var violations = new List<string>();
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
        ICollection<string> violations,
        string securableClass,
        SqlDataReader reader)
    {
        var principal = GetNullableString(reader, 0);
        var effective = GetNullableInt32(reader, 1);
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
            rule.ExpectedGranted,
            rule.ColumnName));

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
                ExpectedGranted,
                ColumnName
            )
            AS
            (
                SELECT checks.Ordinal,
                       checks.RuleId,
                       checks.SecurableName,
                       checks.SecurableClass,
                       checks.PermissionName,
                       checks.PermissionScope,
                       checks.ExpectedGranted,
                       checks.ColumnName
                FROM OPENJSON(@PermissionRulesJson)
                WITH
                (
                    Ordinal int '$.Ordinal',
                    RuleId nvarchar(256) '$.RuleId',
                    SecurableName nvarchar(776) '$.SecurableName',
                    SecurableClass nvarchar(60) '$.SecurableClass',
                    PermissionName nvarchar(60) '$.PermissionName',
                    PermissionScope tinyint '$.PermissionScope',
                    ExpectedGranted bit '$.ExpectedGranted',
                    ColumnName nvarchar(128) '$.ColumnName'
                ) AS checks
                WHERE checks.SecurableClass <> N'SERVER'
                   OR @SupportsLoginSecurablePermissionScan = 1
            )
            SELECT checks.Ordinal AS Ordinal,
                   checks.RuleId,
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
                           WHEN checks.PermissionScope = 2 THEN
                               CASE
                                   WHEN OBJECT_ID(checks.SecurableName, N'U') IS NULL
                                        OR checks.ColumnName IS NULL
                                        OR COL_LENGTH(checks.SecurableName, checks.ColumnName) IS NULL
                                   THEN NULL
                                   ELSE HAS_PERMS_BY_NAME
                                       (
                                           checks.SecurableName,
                                           checks.SecurableClass,
                                           checks.PermissionName,
                                           checks.ColumnName,
                                           N'COLUMN'
                                       )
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
                       END) AS EffectiveGranted,
                   checks.ColumnName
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
        var rules = new List<PermissionRule>
        {
            Forbidden("database-control", CurrentDatabaseSecurable, "DATABASE", "CONTROL"),
            Forbidden("database-alter", CurrentDatabaseSecurable, "DATABASE", "ALTER"),
            Forbidden("database-take-ownership", CurrentDatabaseSecurable, "DATABASE", "TAKE OWNERSHIP"),
            Forbidden("database-alter-any-user", CurrentDatabaseSecurable, "DATABASE", "ALTER ANY USER"),
            Forbidden("database-alter-any-role", CurrentDatabaseSecurable, "DATABASE", "ALTER ANY ROLE"),
            Forbidden("database-create-user", CurrentDatabaseSecurable, "DATABASE", "CREATE USER"),
            Forbidden("database-create-role", CurrentDatabaseSecurable, "DATABASE", "CREATE ROLE"),
            Forbidden("server-control", ServerSecurable, "SERVER", "CONTROL SERVER"),
            Forbidden("server-alter-any-login", ServerSecurable, "SERVER", "ALTER ANY LOGIN"),
            Forbidden("server-impersonate-any-login", ServerSecurable, "SERVER", "IMPERSONATE ANY LOGIN"),
            Required("schema-agent-view-definition", "agent", "SCHEMA", "VIEW DEFINITION"),
            Forbidden("schema-agent-alter", "agent", "SCHEMA", "ALTER"),
            Forbidden("schema-agent-control", "agent", "SCHEMA", "CONTROL"),
            Forbidden("schema-agent-take-ownership", "agent", "SCHEMA", "TAKE OWNERSHIP")
        };

        foreach (var table in ReadOnlyRuntimeTables)
        {
            var securable = $"agent.{table}";
            var slug = table.ToLowerInvariant();
            rules.Add(Required($"table-{slug}-select", securable, "OBJECT", "SELECT"));
            rules.Add(Forbidden(
                $"table-{slug}-insert-any-column",
                securable,
                "OBJECT",
                "INSERT",
                PermissionScope.AnyColumn));
            rules.Add(Forbidden(
                $"table-{slug}-update-any-column",
                securable,
                "OBJECT",
                "UPDATE",
                PermissionScope.AnyColumn));
            rules.Add(Forbidden($"table-{slug}-delete", securable, "OBJECT", "DELETE"));
            rules.Add(Forbidden($"table-{slug}-alter", securable, "OBJECT", "ALTER"));
            rules.Add(Forbidden($"table-{slug}-control", securable, "OBJECT", "CONTROL"));
            rules.Add(Forbidden($"table-{slug}-take-ownership", securable, "OBJECT", "TAKE OWNERSHIP"));
        }

        foreach (var table in ForbiddenRuntimeTables)
        {
            var securable = $"agent.{table}";
            var slug = table.ToLowerInvariant();
            rules.Add(Forbidden(
                $"table-{slug}-select-any-column",
                securable,
                "OBJECT",
                "SELECT",
                PermissionScope.AnyColumn));
            rules.Add(Forbidden(
                $"table-{slug}-insert-any-column",
                securable,
                "OBJECT",
                "INSERT",
                PermissionScope.AnyColumn));
            rules.Add(Forbidden(
                $"table-{slug}-update-any-column",
                securable,
                "OBJECT",
                "UPDATE",
                PermissionScope.AnyColumn));
            rules.Add(Forbidden($"table-{slug}-delete", securable, "OBJECT", "DELETE"));
            rules.Add(Forbidden($"table-{slug}-alter", securable, "OBJECT", "ALTER"));
            rules.Add(Forbidden($"table-{slug}-control", securable, "OBJECT", "CONTROL"));
            rules.Add(Forbidden($"table-{slug}-take-ownership", securable, "OBJECT", "TAKE OWNERSHIP"));
        }

        foreach (var procedure in RequiredRuntimeProcedures)
        {
            var securable = $"agent.{procedure}";
            var slug = procedure.ToLowerInvariant();
            rules.Add(Required($"procedure-{slug}-execute", securable, "OBJECT", "EXECUTE"));
            rules.Add(Forbidden($"procedure-{slug}-alter", securable, "OBJECT", "ALTER"));
            rules.Add(Forbidden($"procedure-{slug}-control", securable, "OBJECT", "CONTROL"));
            rules.Add(Forbidden($"procedure-{slug}-take-ownership", securable, "OBJECT", "TAKE OWNERSHIP"));
        }

        foreach (var procedure in ForbiddenRuntimeProcedures)
        {
            var securable = $"agent.{procedure}";
            var slug = procedure.ToLowerInvariant();
            rules.Add(Forbidden($"procedure-{slug}-execute", securable, "OBJECT", "EXECUTE"));
            rules.Add(Forbidden($"procedure-{slug}-alter", securable, "OBJECT", "ALTER"));
            rules.Add(Forbidden($"procedure-{slug}-control", securable, "OBJECT", "CONTROL"));
            rules.Add(Forbidden($"procedure-{slug}-take-ownership", securable, "OBJECT", "TAKE OWNERSHIP"));
        }

        foreach (var table in RuntimeTables)
        {
            var securable = $"agent.{table}";
            var slug = table.ToLowerInvariant();
            rules.Add(Required($"table-{slug}-select", securable, "OBJECT", "SELECT"));
            rules.Add(Required($"table-{slug}-insert", securable, "OBJECT", "INSERT"));

            if (string.Equals(table, "AgentJobs", StringComparison.Ordinal))
            {
                AddColumnScopedUpdateRules(
                    rules,
                    slug,
                    securable,
                    AgentJobMutableColumns,
                    AgentJobImmutableColumns);
            }
            else if (string.Equals(table, "AgentRunAttempts", StringComparison.Ordinal))
            {
                AddColumnScopedUpdateRules(
                    rules,
                    slug,
                    securable,
                    AgentRunAttemptMutableColumns,
                    AgentRunAttemptImmutableColumns);
            }
            else if (string.Equals(table, "AgentLlmDispatchAttempts", StringComparison.Ordinal))
            {
                AddColumnScopedUpdateRules(
                    rules,
                    slug,
                    securable,
                    LlmDispatchAttemptMutableColumns,
                    LlmDispatchAttemptImmutableColumns);
            }
            else if (string.Equals(table, "AgentDeveloperSessionCheckpoints", StringComparison.Ordinal))
            {
                AddColumnScopedUpdateRules(
                    rules,
                    slug,
                    securable,
                    DeveloperSessionCheckpointMutableColumns,
                    DeveloperSessionCheckpointImmutableColumns);
            }
            else if (string.Equals(table, "AgentDeveloperSessionSteps", StringComparison.Ordinal))
            {
                AddColumnScopedUpdateRules(
                    rules,
                    slug,
                    securable,
                    DeveloperSessionStepMutableColumns,
                    DeveloperSessionStepImmutableColumns);
            }
            else if (string.Equals(table, "AgentSourceIntegrations", StringComparison.Ordinal))
            {
                AddColumnScopedUpdateRules(
                    rules,
                    slug,
                    securable,
                    SourceIntegrationMutableColumns,
                    SourceIntegrationImmutableColumns);
            }
            else if (UpdatableTables.Contains(table))
            {
                rules.Add(Required($"table-{slug}-update", securable, "OBJECT", "UPDATE"));
            }
            else
            {
                rules.Add(Forbidden(
                    $"table-{slug}-update-any-column",
                    securable,
                    "OBJECT",
                    "UPDATE",
                    PermissionScope.AnyColumn));
            }

            rules.Add(Forbidden($"table-{slug}-delete", securable, "OBJECT", "DELETE"));
            rules.Add(Forbidden($"table-{slug}-alter", securable, "OBJECT", "ALTER"));
            rules.Add(Forbidden($"table-{slug}-control", securable, "OBJECT", "CONTROL"));
            rules.Add(Forbidden($"table-{slug}-take-ownership", securable, "OBJECT", "TAKE OWNERSHIP"));
        }

        return [.. rules];
    }

    private static void AddColumnScopedUpdateRules(
        ICollection<PermissionRule> rules,
        string tableSlug,
        string securable,
        IEnumerable<string> mutableColumns,
        IEnumerable<string> immutableColumns)
    {
        foreach (var column in mutableColumns)
        {
            rules.Add(RequiredColumn(
                $"table-{tableSlug}-update-{column.ToLowerInvariant()}",
                securable,
                "UPDATE",
                column));
        }
        foreach (var column in immutableColumns)
        {
            rules.Add(ForbiddenColumn(
                $"table-{tableSlug}-update-{column.ToLowerInvariant()}",
                securable,
                "UPDATE",
                column));
        }
    }

    private static PermissionRule Required(
        string id,
        string securableName,
        string securableClass,
        string permissionName) =>
        new(id, securableName, securableClass, permissionName, PermissionScope.Securable, true, null);

    private static PermissionRule RequiredColumn(
        string id,
        string securableName,
        string permissionName,
        string columnName) =>
        new(id, securableName, "OBJECT", permissionName, PermissionScope.SpecificColumn, true, columnName);

    private static PermissionRule Forbidden(
        string id,
        string securableName,
        string securableClass,
        string permissionName,
        PermissionScope scope = PermissionScope.Securable) =>
        new(id, securableName, securableClass, permissionName, scope, false, null);

    private static PermissionRule ForbiddenColumn(
        string id,
        string securableName,
        string permissionName,
        string columnName) =>
        new(id, securableName, "OBJECT", permissionName, PermissionScope.SpecificColumn, false, columnName);

    private static RuntimePermissionValidationException Contract(string message) =>
        new(RuntimePermissionValidationFailureKind.Contract, message);

    private static RuntimePermissionValidationException Indeterminate(string message) =>
        new(RuntimePermissionValidationFailureKind.Indeterminate, message);

    private static string DescribeSecurable(
        string securableClass,
        string securableName,
        PermissionScope scope,
        string? columnName) =>
        scope switch
        {
            PermissionScope.AnyColumn => $"any column of {securableClass}::{securableName}",
            PermissionScope.SpecificColumn => $"column {columnName ?? "<null>"} of {securableClass}::{securableName}",
            _ => $"{securableClass}::{securableName}"
        };

    private static string? GetNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? GetNullableInt32(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static string Quote(string? value) => value is null ? "<null>" : $"'{value}'";

    private enum PermissionScope : byte
    {
        Securable = 0,
        AnyColumn = 1,
        SpecificColumn = 2
    }

    private sealed record PermissionRulePayload(
        int Ordinal,
        string RuleId,
        string SecurableName,
        string SecurableClass,
        string PermissionName,
        byte PermissionScope,
        bool ExpectedGranted,
        string? ColumnName);

    private sealed record PermissionRule(
        string Id,
        string SecurableName,
        string SecurableClass,
        string PermissionName,
        PermissionScope Scope,
        bool ExpectedGranted,
        string? ColumnName);

    internal sealed record EffectiveRoleToken(
        int? PrincipalId,
        string? RoleName,
        string? Usage);

    internal sealed record EffectivePermissionRuleResult(
        int? Ordinal,
        string? RuleId,
        string? SecurableName,
        string? SecurableClass,
        string? PermissionName,
        byte PermissionScope,
        bool ExpectedGranted,
        int? EffectiveGranted,
        string? ColumnName);

    private sealed record RuntimeIdentity(
        string? OriginalLogin,
        string? SessionLogin,
        string? DatabaseUser,
        string? CurrentUser,
        int? EngineEdition,
        int? SupportsLoginSecurablePermissionScan,
        int? ServerExecutionContextIsOriginal);
}

