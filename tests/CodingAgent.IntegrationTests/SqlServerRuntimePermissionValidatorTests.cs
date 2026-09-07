using System.Collections;
using System.Data;
using System.Reflection;
using System.Text.Json;
using CodingAgent.Api.Journal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerRuntimePermissionValidatorTests(SqlServerAgentJobStoreDatabase database)
{
    private const string RuntimeRole = "coding_agent_runtime";

    private static readonly string[] AllowedDatabaseRoleTokens =
    [
        "public",
        RuntimeRole
    ];

    private static readonly string[] AllowedServerRoleTokens =
    [
        "public"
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

    private static readonly string[] UpdatableTables =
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

    [Fact]
    public void AgentJobDecisionBoundary_RequiresExecuteAndKeepsDigestsImmutable()
    {
        var requiredProcedures = GetPrivateStringCollection("RequiredRuntimeProcedures");
        Assert.Contains("SubmitAgentJobDecision", RequiredRuntimeProcedures, StringComparer.Ordinal);
        Assert.Contains("SubmitAgentJobDecision", requiredProcedures, StringComparer.Ordinal);

        var rules = GetRules();
        const string procedure = "agent.SubmitAgentJobDecision";
        AssertRule(rules, procedure, "OBJECT", "EXECUTE", "Securable", true);
        foreach (var permission in new[] { "ALTER", "CONTROL", "TAKE OWNERSHIP" })
            AssertRule(rules, procedure, "OBJECT", permission, "Securable", false);

        foreach (var column in new[]
                 {
                     "DecisionIdempotencyKeyHash",
                     "DecisionIdempotencyRequestHash"
                 })
        {
            Assert.Contains(column, AgentJobImmutableColumns, StringComparer.Ordinal);
            AssertRule(
                rules,
                "agent.AgentJobs",
                "OBJECT",
                "UPDATE",
                "SpecificColumn",
                false,
                column);
        }

        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalizedScript = string.Join(
            ' ',
            script.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(
            "GRANT EXECUTE ON OBJECT::agent.SubmitAgentJobDecision TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);

        var updateGrantStart = normalizedScript.IndexOf(
            "REVOKE UPDATE ON OBJECT::agent.AgentJobs FROM coding_agent_runtime",
            StringComparison.OrdinalIgnoreCase);
        var updateGrantEnd = normalizedScript.IndexOf(
            "ON OBJECT::agent.AgentJobs TO coding_agent_runtime",
            updateGrantStart,
            StringComparison.OrdinalIgnoreCase);
        Assert.True(updateGrantStart >= 0 && updateGrantEnd > updateGrantStart);
        var updateGrant = normalizedScript[updateGrantStart..updateGrantEnd];
        Assert.DoesNotContain("DecisionIdempotencyKeyHash", updateGrant, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DecisionIdempotencyRequestHash", updateGrant, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rules_RequireExpectedDmlAndRejectExcessivePermissions()
    {
        var rules = GetRules();

        foreach (var permission in new[]
                 {
                     "CONTROL", "ALTER", "TAKE OWNERSHIP", "ALTER ANY USER", "ALTER ANY ROLE",
                     "CREATE USER", "CREATE ROLE"
                 })
            AssertRule(rules, "<current-database>", "DATABASE", permission, "Securable", false);
        foreach (var permission in new[] { "CONTROL SERVER", "ALTER ANY LOGIN", "IMPERSONATE ANY LOGIN" })
            AssertRule(rules, "<server>", "SERVER", permission, "Securable", false);

        AssertRule(rules, "agent", "SCHEMA", "VIEW DEFINITION", "Securable", true);
        AssertRule(rules, "agent", "SCHEMA", "ALTER", "Securable", false);
        AssertRule(rules, "agent", "SCHEMA", "CONTROL", "Securable", false);
        AssertRule(rules, "agent", "SCHEMA", "TAKE OWNERSHIP", "Securable", false);

        foreach (var table in RuntimeTables)
        {
            var securable = $"agent.{table}";
            AssertRule(rules, securable, "OBJECT", "SELECT", "Securable", true);
            AssertRule(rules, securable, "OBJECT", "INSERT", "Securable", true);
            AssertRule(rules, securable, "OBJECT", "DELETE", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "ALTER", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "CONTROL", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "TAKE OWNERSHIP", "Securable", false);

            var columnScoped = string.Equals(table, "AgentJobs", StringComparison.Ordinal)
                ? (AgentJobMutableColumns, AgentJobImmutableColumns)
                : string.Equals(table, "AgentRunAttempts", StringComparison.Ordinal)
                    ? (AgentRunAttemptMutableColumns, AgentRunAttemptImmutableColumns)
                    : string.Equals(table, "AgentLlmDispatchAttempts", StringComparison.Ordinal)
                        ? (LlmDispatchAttemptMutableColumns, LlmDispatchAttemptImmutableColumns)
                        : string.Equals(table, "AgentDeveloperSessionCheckpoints", StringComparison.Ordinal)
                            ? (DeveloperSessionCheckpointMutableColumns, DeveloperSessionCheckpointImmutableColumns)
                            : string.Equals(table, "AgentDeveloperSessionSteps", StringComparison.Ordinal)
                                ? (DeveloperSessionStepMutableColumns, DeveloperSessionStepImmutableColumns)
                                : string.Equals(table, "AgentSourceIntegrations", StringComparison.Ordinal)
                                    ? (SourceIntegrationMutableColumns, SourceIntegrationImmutableColumns)
                                    : default;
            if (columnScoped.Item1 is not null)
            {
                foreach (var column in columnScoped.Item1)
                    AssertRule(rules, securable, "OBJECT", "UPDATE", "SpecificColumn", true, column);
                foreach (var column in columnScoped.Item2)
                    AssertRule(rules, securable, "OBJECT", "UPDATE", "SpecificColumn", false, column);

                Assert.DoesNotContain(rules, rule =>
                    string.Equals(rule.SecurableName, securable, StringComparison.Ordinal) &&
                    string.Equals(rule.PermissionName, "UPDATE", StringComparison.Ordinal) &&
                    string.Equals(rule.Scope, "Securable", StringComparison.Ordinal));
            }
            else
            {
                AssertRule(
                    rules,
                    securable,
                    "OBJECT",
                    "UPDATE",
                    UpdatableTables.Contains(table, StringComparer.Ordinal) ? "Securable" : "AnyColumn",
                    UpdatableTables.Contains(table, StringComparer.Ordinal));
            }
        }

        AssertRule(
            rules,
            "agent.AgentActionOperationEvents",
            "OBJECT",
            "UPDATE",
            "AnyColumn",
            false);
        AssertRule(
            rules,
            "agent.AgentActionObservations",
            "OBJECT",
            "UPDATE",
            "AnyColumn",
            false);

        foreach (var table in ReadOnlyRuntimeTables)
        {
            var securable = $"agent.{table}";
            AssertRule(rules, securable, "OBJECT", "SELECT", "Securable", true);
            AssertRule(rules, securable, "OBJECT", "INSERT", "AnyColumn", false);
            AssertRule(rules, securable, "OBJECT", "UPDATE", "AnyColumn", false);
            AssertRule(rules, securable, "OBJECT", "DELETE", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "ALTER", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "CONTROL", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "TAKE OWNERSHIP", "Securable", false);
        }

        foreach (var table in ForbiddenRuntimeTables)
        {
            var securable = $"agent.{table}";
            AssertRule(rules, securable, "OBJECT", "SELECT", "AnyColumn", false);
            AssertRule(rules, securable, "OBJECT", "INSERT", "AnyColumn", false);
            AssertRule(rules, securable, "OBJECT", "UPDATE", "AnyColumn", false);
            AssertRule(rules, securable, "OBJECT", "DELETE", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "ALTER", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "CONTROL", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "TAKE OWNERSHIP", "Securable", false);
        }

        foreach (var procedure in RequiredRuntimeProcedures)
        {
            var securable = $"agent.{procedure}";
            AssertRule(rules, securable, "OBJECT", "EXECUTE", "Securable", true);
            AssertRule(rules, securable, "OBJECT", "ALTER", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "CONTROL", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "TAKE OWNERSHIP", "Securable", false);
        }

        foreach (var procedure in ForbiddenRuntimeProcedures)
        {
            var securable = $"agent.{procedure}";
            AssertRule(rules, securable, "OBJECT", "EXECUTE", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "ALTER", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "CONTROL", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "TAKE OWNERSHIP", "Securable", false);
        }
    }

    [Fact]
    public void LlmTokenReservationRecoveryBoundary_IsDarkToRuntimeAndExecuteOnlyForOperator()
    {
        var runtimeTables = GetPrivateStringCollection("RuntimeTables");
        var forbiddenTables = GetPrivateStringCollection("ForbiddenRuntimeTables");
        var requiredProcedures = GetPrivateStringCollection("RequiredRuntimeProcedures");
        var forbiddenProcedures = GetPrivateStringCollection("ForbiddenRuntimeProcedures");
        var rules = GetRules();

        Assert.DoesNotContain("AgentLlmTokenReservationRecoveries", runtimeTables, StringComparer.Ordinal);
        Assert.Contains("AgentLlmTokenReservationRecoveries", forbiddenTables, StringComparer.Ordinal);
        Assert.DoesNotContain(
            "ReleaseAgentLlmPreDispatchTokenReservation",
            requiredProcedures,
            StringComparer.Ordinal);
        Assert.Contains(
            "ReleaseAgentLlmPreDispatchTokenReservation",
            forbiddenProcedures,
            StringComparer.Ordinal);

        const string recoveryTable = "agent.AgentLlmTokenReservationRecoveries";
        AssertRule(rules, recoveryTable, "OBJECT", "SELECT", "AnyColumn", false);
        AssertRule(rules, recoveryTable, "OBJECT", "INSERT", "AnyColumn", false);
        AssertRule(rules, recoveryTable, "OBJECT", "UPDATE", "AnyColumn", false);
        AssertRule(rules, recoveryTable, "OBJECT", "DELETE", "Securable", false);
        AssertRule(rules, recoveryTable, "OBJECT", "ALTER", "Securable", false);
        AssertRule(rules, recoveryTable, "OBJECT", "CONTROL", "Securable", false);
        AssertRule(rules, recoveryTable, "OBJECT", "TAKE OWNERSHIP", "Securable", false);

        const string recoveryProcedure = "agent.ReleaseAgentLlmPreDispatchTokenReservation";
        AssertRule(rules, recoveryProcedure, "OBJECT", "EXECUTE", "Securable", false);
        AssertRule(rules, recoveryProcedure, "OBJECT", "ALTER", "Securable", false);
        AssertRule(rules, recoveryProcedure, "OBJECT", "CONTROL", "Securable", false);
        AssertRule(rules, recoveryProcedure, "OBJECT", "TAKE OWNERSHIP", "Securable", false);

        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalizedScript = string.Join(
            ' ',
            script.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(
            "CREATE ROLE coding_agent_llm_token_reservation_operator AUTHORIZATION dbo",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY EXECUTE ON OBJECT::agent.ReleaseAgentLlmPreDispatchTokenReservation TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY SELECT, INSERT, UPDATE, DELETE ON OBJECT::agent.AgentLlmTokenReservationRecoveries TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT EXECUTE ON OBJECT::agent.ReleaseAgentLlmPreDispatchTokenReservation TO coding_agent_llm_token_reservation_operator",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        foreach (var table in new[]
                 {
                     "AgentRunAttempts",
                     "AgentLlmOperations",
                     "AgentLlmDispatchAttempts",
                     "AgentLlmTokenReservationRecoveries"
                 })
        {
            Assert.Contains(
                $"DENY SELECT, INSERT, UPDATE, DELETE ON OBJECT::agent.{table} TO coding_agent_llm_token_reservation_operator",
                normalizedScript,
                StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains(
            "GRANT SELECT ON OBJECT::agent.AgentLlmTokenReservationRecoveries TO coding_agent_llm_token_ledger_auditor",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY ALTER, CONTROL, DELETE, INSERT, TAKE OWNERSHIP, UPDATE ON OBJECT::agent.AgentLlmTokenReservationRecoveries TO coding_agent_llm_token_ledger_auditor",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CommitRetentionRecoveryBoundary_IsDarkToRuntimeAndUsesDedicatedRoles()
    {
        var runtimeTables = GetPrivateStringCollection("RuntimeTables");
        var forbiddenTables = GetPrivateStringCollection("ForbiddenRuntimeTables");
        var requiredProcedures = GetPrivateStringCollection("RequiredRuntimeProcedures");
        var forbiddenProcedures = GetPrivateStringCollection("ForbiddenRuntimeProcedures");
        var rules = GetRules();

        Assert.DoesNotContain("AgentRetainedGitReferenceRecoveries", runtimeTables, StringComparer.Ordinal);
        Assert.Contains("AgentRetainedGitReferenceRecoveries", forbiddenTables, StringComparer.Ordinal);

        const string recoveryTable = "agent.AgentRetainedGitReferenceRecoveries";
        foreach (var permission in new[] { "SELECT", "INSERT", "UPDATE" })
            AssertRule(rules, recoveryTable, "OBJECT", permission, "AnyColumn", false);
        foreach (var permission in new[] { "DELETE", "ALTER", "CONTROL", "TAKE OWNERSHIP" })
            AssertRule(rules, recoveryTable, "OBJECT", permission, "Securable", false);

        foreach (var procedure in new[]
                 {
                     "GetRetainedGitReferenceForRecovery",
                     "RecordRetainedGitReferenceRecovery"
                 })
        {
            Assert.DoesNotContain(procedure, requiredProcedures, StringComparer.Ordinal);
            Assert.Contains(procedure, forbiddenProcedures, StringComparer.Ordinal);
            var securable = $"agent.{procedure}";
            AssertRule(rules, securable, "OBJECT", "EXECUTE", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "ALTER", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "CONTROL", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "TAKE OWNERSHIP", "Securable", false);
        }

        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalizedScript = string.Join(
            ' ',
            script.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(
            "CREATE ROLE coding_agent_commit_retention_operator AUTHORIZATION dbo",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "CREATE ROLE coding_agent_commit_retention_auditor AUTHORIZATION dbo",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT EXECUTE ON OBJECT::agent.GetRetainedGitReferenceForRecovery TO coding_agent_commit_retention_operator",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery TO coding_agent_commit_retention_operator",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT SELECT ON OBJECT::agent.AgentRetainedGitReferenceRecoveries TO coding_agent_commit_retention_auditor",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);

        // SQL Server exposes only USER::principal IMPERSONATE, not a database-wide
        // IMPERSONATE ANY USER permission. Keep executable DENY lists portable and let
        // identity validators enumerate effective USER permissions.
        Assert.DoesNotContain(
            script.Split('\n'),
            line => line.Contains(", IMPERSONATE ANY USER", StringComparison.OrdinalIgnoreCase) ||
                line.TrimStart().StartsWith("IMPERSONATE ANY USER", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CommandApprovalDarkTables_DenyAllDirectRuntimeDml()
    {
        var runtimeTables = GetPrivateStringCollection("RuntimeTables");
        var forbiddenTables = GetPrivateStringCollection("ForbiddenRuntimeTables");
        var rules = GetRules();

        foreach (var table in new[] { "AgentCommandApprovalRequests", "AgentCommandApprovalEvents" })
        {
            var securable = $"agent.{table}";
            Assert.DoesNotContain(table, runtimeTables, StringComparer.Ordinal);
            Assert.Contains(table, forbiddenTables, StringComparer.Ordinal);
            AssertRule(rules, securable, "OBJECT", "SELECT", "AnyColumn", false);
            AssertRule(rules, securable, "OBJECT", "INSERT", "AnyColumn", false);
            AssertRule(rules, securable, "OBJECT", "UPDATE", "AnyColumn", false);
            AssertRule(rules, securable, "OBJECT", "DELETE", "Securable", false);
            AssertRule(rules, securable, "OBJECT", "TAKE OWNERSHIP", "Securable", false);
        }
    }

    [Fact]
    public void SchemaScript_DefinesCommandApprovalDarkTableWithoutRuntimeDmlGrant()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalizedScript = string.Join(
            ' ',
            script.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("CREATE TABLE agent.AgentCommandApprovalRequests", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CREATE TABLE agent.AgentCommandApprovalEvents", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UQ_AgentCommandApprovalRequests_Operation UNIQUE NONCLUSTERED (OperationId)", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentCommandApprovalRequests_Lifecycle CHECK", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DecisionActor IS NOT NULL AND DecisionActor = N'system' AND DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.expired'", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ConsumedFencingToken IS NOT NULL AND ConsumedFencingToken > 0", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ConsumedDispatchCount IS NOT NULL AND ConsumedDispatchCount = 1", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP ON OBJECT::agent.AgentCommandApprovalRequests TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY SELECT, INSERT, UPDATE, DELETE, ALTER, CONTROL, TAKE OWNERSHIP ON OBJECT::agent.AgentCommandApprovalEvents TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY TAKE OWNERSHIP ON SCHEMA::agent TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY TAKE OWNERSHIP, ALTER ANY USER, ALTER ANY ROLE, CREATE USER, CREATE ROLE TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            script.Split('\n'),
            line => line.TrimStart().StartsWith("GRANT ", StringComparison.OrdinalIgnoreCase) &&
                (line.Contains("AgentCommandApprovalRequests", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("AgentCommandApprovalEvents", StringComparison.OrdinalIgnoreCase)));
        foreach (var procedure in RequiredRuntimeProcedures)
        {
            Assert.Contains(
                $"GRANT EXECUTE ON OBJECT::agent.{procedure} TO coding_agent_runtime",
                normalizedScript,
                StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains(
            "DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalRequest TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalAndRequeueJob TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY EXECUTE ON OBJECT::agent.ExpireAgentCommandApprovalRequest TO coding_agent_runtime",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "GRANT EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalAndRequeueJob TO coding_agent_command_approval_operator",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "DENY EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalRequest TO coding_agent_command_approval_operator",
            normalizedScript,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SchemaScript_DefinesFailClosedSubmissionAdmissionControlAndLeastPrivilegeRoles()
    {
        var script = File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript());
        var normalizedScript = string.Join(
            ' ',
            script.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("CREATE TABLE agent.AgentSubmissionAdmissionControl", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ControlId tinyint NOT NULL", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Mode tinyint NOT NULL", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Version bigint NOT NULL", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UpdatedAt datetimeoffset(7) NOT NULL", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CONSTRAINT PK_AgentSubmissionAdmissionControl PRIMARY KEY CLUSTERED (ControlId)", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentSubmissionAdmissionControl_ControlId CHECK (ControlId = 1)", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentSubmissionAdmissionControl_Mode CHECK (Mode IN (0, 1))", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CK_AgentSubmissionAdmissionControl_Version CHECK (Version >= 1)", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VALUES (1, 1, 1, @AdmissionBootstrapAt)", normalizedScript, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("CREATE TABLE agent.AgentSubmissionAdmissionEvents", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UQ_AgentSubmissionAdmissionEvents_Version UNIQUE (Version)", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ChangeTicketSha256 char(64) COLLATE Latin1_General_100_BIN2", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ActorSha256 char(64) COLLATE Latin1_General_100_BIN2", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("REPLICATE('0', 64), REPLICATE('0', 64)", normalizedScript, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("CREATE OR ALTER PROCEDURE agent.SetAgentSubmissionAdmissionMode", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("@ExpectedVersion bigint", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("@ChangeTicketSha256 varchar(128)", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("@ActorSha256 varchar(128)", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DATALENGTH(@ChangeTicketSha256) <> 64", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("@ChangeTicketSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DATALENGTH(@ActorSha256) <> 64", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WITH (UPDLOCK, HOLDLOCK, ROWLOCK)", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IF @CurrentVersion <> @ExpectedVersion", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IF @CurrentMode = @NewMode", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AND Version = @ExpectedVersion", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("INSERT agent.AgentSubmissionAdmissionEvents", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE agent.AgentSubmissionAdmissionEvents", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE FROM agent.AgentSubmissionAdmissionEvents", script, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("CREATE ROLE coding_agent_submission_operator AUTHORIZATION dbo", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GRANT SELECT ON OBJECT::agent.AgentSubmissionAdmissionControl TO coding_agent_runtime", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY INSERT, UPDATE, DELETE ON OBJECT::agent.AgentSubmissionAdmissionControl TO coding_agent_runtime", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY SELECT, INSERT, UPDATE, DELETE ON OBJECT::agent.AgentSubmissionAdmissionEvents TO coding_agent_runtime", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY EXECUTE ON OBJECT::agent.SetAgentSubmissionAdmissionMode TO coding_agent_runtime", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EXEC(N'GRANT EXECUTE ON OBJECT::agent.SetAgentSubmissionAdmissionMode TO coding_agent_submission_operator;')", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY SELECT, INSERT, UPDATE, DELETE ON OBJECT::agent.AgentSubmissionAdmissionControl TO coding_agent_submission_operator", normalizedScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DENY SELECT, INSERT, UPDATE, DELETE ON OBJECT::agent.AgentSubmissionAdmissionEvents TO coding_agent_submission_operator", normalizedScript, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidationCommand_UsesStrictEngineAwareEffectivePermissionProtocol()
    {
        using var connection = new SqlConnection();
        using var command = CreateValidationCommand(connection);
        var normalizedCommandText = NormalizeWhitespace(command.CommandText);

        Assert.Equal(60, command.CommandTimeout);
        Assert.Contains("SET NOCOUNT ON", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("SERVERPROPERTY(N'EngineEdition')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("@EngineEdition IN (1, 2, 3, 4, 8)", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("@EngineEdition = 5", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("ORIGINAL_LOGIN() = SUSER_SNAME()", normalizedCommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.user_token AS tokens", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("tokens.[type] = N'DATABASE ROLE'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.login_token AS tokens", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("tokens.[type] = N''SERVER ROLE''", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("EXEC sys.sp_executesql", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("CONVERT(int, NULL) AS PrincipalId", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("OPENJSON(@PermissionRulesJson)", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("checks.SecurableClass <> N'SERVER'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("checks.Ordinal AS Ordinal", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("ColumnName nvarchar(128) '$.ColumnName'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("HAS_PERMS_BY_NAME", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.columns AS columns", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("columns.name, N'COLUMN'", normalizedCommandText, StringComparison.Ordinal);
        Assert.Contains("WHEN checks.PermissionScope = 2 THEN", normalizedCommandText, StringComparison.Ordinal);
        Assert.Contains(
            "checks.ColumnName, N'COLUMN'",
            normalizedCommandText,
            StringComparison.Ordinal);
        Assert.Contains("OBJECT_ID(checks.SecurableName, N'U')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.database_principals AS target_principal", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("target_principal.principal_id <> DATABASE_PRINCIPAL_ID()", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("FROM sys.server_principals AS target_principal", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("target_principal.name <> SUSER_SNAME()", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.fn_my_permissions(NULL, N'DATABASE')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("sys.fn_my_permissions(NULL, N'SERVER')", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'ALTER%'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'CREATE%'", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("permission.permission_name LIKE N'EXECUTE%'", command.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("IS_ROLEMEMBER", command.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("@RuntimeRole", command.CommandText, StringComparison.Ordinal);

        Assert.Single(command.Parameters.Cast<SqlParameter>());
        var rulesParameter = Assert.Single(
            command.Parameters.Cast<SqlParameter>(),
            parameter => parameter.ParameterName == "@PermissionRulesJson");
        Assert.Equal(SqlDbType.NVarChar, rulesParameter.SqlDbType);
        Assert.Equal(-1, rulesParameter.Size);
        using var rulesJson = JsonDocument.Parse(Assert.IsType<string>(rulesParameter.Value));
        var payload = rulesJson.RootElement.EnumerateArray().ToArray();
        Assert.Equal(GetRules().Count, payload.Length);
        Assert.Equal(
            Enumerable.Range(0, payload.Length),
            payload.Select(item => item.GetProperty("Ordinal").GetInt32()));

        var expectedSpecificColumnRules =
            AgentJobMutableColumns.Length +
            AgentJobImmutableColumns.Length +
            AgentRunAttemptMutableColumns.Length +
            AgentRunAttemptImmutableColumns.Length +
            LlmDispatchAttemptMutableColumns.Length +
            LlmDispatchAttemptImmutableColumns.Length +
            DeveloperSessionCheckpointMutableColumns.Length +
            DeveloperSessionCheckpointImmutableColumns.Length +
            DeveloperSessionStepMutableColumns.Length +
            DeveloperSessionStepImmutableColumns.Length +
            SourceIntegrationMutableColumns.Length +
            SourceIntegrationImmutableColumns.Length;
        Assert.Equal(
            expectedSpecificColumnRules,
            payload.Count(item => item.GetProperty("PermissionScope").GetByte() == 2));
        Assert.All(
            payload.Where(item => item.GetProperty("PermissionScope").GetByte() == 2),
            item => Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("ColumnName").GetString())));
        Assert.All(
            payload.Where(item => item.GetProperty("PermissionScope").GetByte() != 2),
            item => Assert.Equal(JsonValueKind.Null, item.GetProperty("ColumnName").ValueKind));

        var payloadSecurables = payload
            .Select(item => item.GetProperty("SecurableName").GetString())
            .ToHashSet(StringComparer.Ordinal);
        foreach (var table in RuntimeTables
                     .Concat(ReadOnlyRuntimeTables)
                     .Concat(ForbiddenRuntimeTables))
        {
            Assert.DoesNotContain($"agent.{table}", command.CommandText, StringComparison.Ordinal);
            Assert.Contains($"agent.{table}", payloadSecurables);
        }

        foreach (var procedure in RequiredRuntimeProcedures.Concat(ForbiddenRuntimeProcedures))
        {
            Assert.DoesNotContain($"agent.{procedure}", command.CommandText, StringComparison.Ordinal);
            Assert.Contains($"agent.{procedure}", payloadSecurables);
        }
    }

    [Fact]
    public void EffectiveRoleTokens_ExactDatabaseAndServerAllowlistsPass()
    {
        var databaseViolations = ValidateRoleTokens(
            "database",
            [
                new(0, "public", "GRANT OR DENY"),
                new(101, RuntimeRole, "GRANT OR DENY")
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
                new(101, RuntimeRole, "GRANT OR DENY"),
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
    public void EffectiveRoleTokens_MissingDuplicateMalformedOutOfOrderNegativeAndWrongCountRowsFailClosed()
    {
        var violations = ValidateRoleTokens(
            "database",
            [
                new(101, "public", "DENY ONLY"),
                new(101, "public", "GRANT OR DENY"),
                new(100, null, null),
                new(-1, "negative_role", "GRANT OR DENY"),
                new(null, "custom_database_role", "GRANT OR DENY")
            ],
            AllowedDatabaseRoleTokens);

        Assert.Contains(violations, violation => violation.Contains("duplicate database effective-role token principal id", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("duplicate database effective-role token 'public'", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("not in strictly increasing principal-id order", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("invalid database effective-role token principal id", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("invalid database effective-role token usage", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("invalid database effective-role token name", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("additional database effective-role token 'negative_role'", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("additional database effective-role token 'custom_database_role'", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains($"missing database effective-role token '{RuntimeRole}'", StringComparison.Ordinal));
        Assert.Contains(violations, violation => violation.Contains("returned 5 rows; expected 2", StringComparison.Ordinal));
    }

    [Fact]
    public void PermissionRuleResults_ExactSqlServerAndAzureManifestsPass()
    {
        Assert.Empty(ValidatePermissionRules(CreateMatchingPermissionRuleResults(includeServerRules: true), true));
        Assert.Empty(ValidatePermissionRules(CreateMatchingPermissionRuleResults(includeServerRules: false), false));
    }

    [Fact]
    public void PermissionRuleResults_DuplicateReorderedTamperedOrdinalColumnAndWrongCountManifestsFailClosed()
    {
        var baseline = CreateMatchingPermissionRuleResults(includeServerRules: true);

        var duplicate = baseline.ToArray();
        duplicate[1] = duplicate[0];
        var duplicateViolations = ValidatePermissionRules(duplicate, includeServerRules: true);
        Assert.Contains(duplicateViolations, violation => violation.Contains("duplicate permission rule", StringComparison.Ordinal));
        Assert.Contains(duplicateViolations, violation => violation.Contains("duplicate permission manifest ordinal", StringComparison.Ordinal));
        Assert.Contains(duplicateViolations, violation => violation.Contains("did not match expected ordinal 1", StringComparison.Ordinal));

        var reordered = baseline.ToArray();
        (reordered[0], reordered[1]) = (reordered[1], reordered[0]);
        var reorderedViolations = ValidatePermissionRules(reordered, includeServerRules: true);
        Assert.Contains(reorderedViolations, violation => violation.Contains("did not match result ordinal 0", StringComparison.Ordinal));
        Assert.Contains(reorderedViolations, violation => violation.Contains("did not match expected ordinal 0", StringComparison.Ordinal));

        var tampered = baseline.ToArray();
        tampered[0] = tampered[0] with { SecurableName = "tampered-securable" };
        Assert.Contains(
            ValidatePermissionRules(tampered, includeServerRules: true),
            violation => violation.Contains("did not match expected ordinal 0", StringComparison.Ordinal));

        var invalidOrdinal = baseline.ToArray();
        invalidOrdinal[0] = invalidOrdinal[0] with { Ordinal = -1 };
        Assert.Contains(
            ValidatePermissionRules(invalidOrdinal, includeServerRules: true),
            violation => violation.Contains("invalid permission manifest ordinal", StringComparison.Ordinal));

        var invalidScope = baseline.ToArray();
        invalidScope[0] = invalidScope[0] with { PermissionScope = byte.MaxValue };
        Assert.Contains(
            ValidatePermissionRules(invalidScope, includeServerRules: true),
            violation => violation.Contains("invalid permission scope 255", StringComparison.Ordinal));

        var columnRuleOrdinal = baseline.FindIndex(result => result.ColumnName is not null);
        Assert.True(columnRuleOrdinal >= 0);
        var tamperedColumn = baseline.ToArray();
        tamperedColumn[columnRuleOrdinal] = tamperedColumn[columnRuleOrdinal] with { ColumnName = "TamperedColumn" };
        Assert.Contains(
            ValidatePermissionRules(tamperedColumn, includeServerRules: true),
            violation => violation.Contains($"did not match expected ordinal {columnRuleOrdinal}", StringComparison.Ordinal));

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
            violation => violation.Contains("missing required", StringComparison.Ordinal));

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

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 0)]
    [InlineData(8, 1)]
    public void EngineEditionCapabilities_AcceptsSupportedContracts(
        int engineEdition,
        int supportsLoginSecurablePermissionScan)
    {
        Assert.True(SqlServerRuntimePermissionValidator.HasExpectedEngineEditionCapabilities(
            engineEdition,
            supportsLoginSecurablePermissionScan));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, 0)]
    [InlineData(5, 1)]
    [InlineData(6, 0)]
    [InlineData(8, 0)]
    [InlineData(9, 1)]
    public void EngineEditionCapabilities_RejectsUnknownOrInconsistentContracts(
        int? engineEdition,
        int? supportsLoginSecurablePermissionScan)
    {
        Assert.False(SqlServerRuntimePermissionValidator.HasExpectedEngineEditionCapabilities(
            engineEdition,
            supportsLoginSecurablePermissionScan));
    }

    [Fact]
    public void UpdatableTables_DoesNotIncludeColumnScopedTables()
    {
        var field = typeof(SqlServerRuntimePermissionValidator).GetField(
            "UpdatableTables",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);

        var tables = Assert.IsAssignableFrom<IEnumerable<string>>(field.GetValue(null));
        Assert.DoesNotContain("AgentJobs", tables, StringComparer.Ordinal);
        Assert.DoesNotContain("AgentRunAttempts", tables, StringComparer.Ordinal);
        Assert.DoesNotContain("AgentLlmDispatchAttempts", tables, StringComparer.Ordinal);
        Assert.DoesNotContain("AgentDeveloperSessionCheckpoints", tables, StringComparer.Ordinal);
        Assert.DoesNotContain("AgentSourceIntegrations", tables, StringComparer.Ordinal);
    }

    [Fact]
    public void LlmTokenAccountingPermissions_AreColumnScopedAndRequireFreezeProcedure()
    {
        var rules = GetRules();
        var contracts = new[]
        {
            (
                Securable: "agent.AgentRunAttempts",
                Mutable: AgentRunAttemptMutableColumns,
                Immutable: AgentRunAttemptImmutableColumns),
            (
                Securable: "agent.AgentLlmDispatchAttempts",
                Mutable: LlmDispatchAttemptMutableColumns,
                Immutable: LlmDispatchAttemptImmutableColumns)
        };

        foreach (var contract in contracts)
        {
            Assert.DoesNotContain(rules, rule =>
                string.Equals(rule.SecurableName, contract.Securable, StringComparison.Ordinal) &&
                string.Equals(rule.PermissionName, "UPDATE", StringComparison.Ordinal) &&
                string.Equals(rule.Scope, "Securable", StringComparison.Ordinal));
            foreach (var column in contract.Mutable)
                AssertRule(rules, contract.Securable, "OBJECT", "UPDATE", "SpecificColumn", true, column);
            foreach (var column in contract.Immutable)
                AssertRule(rules, contract.Securable, "OBJECT", "UPDATE", "SpecificColumn", false, column);
        }

        foreach (var immutable in new[]
                 {
                     "LlmTokenAccountingVersion",
                     "MaxLlmInputTokens",
                     "MaxLlmOutputTokens",
                     "MaxLlmTotalTokens"
                 })
        {
            Assert.Contains(immutable, AgentRunAttemptImmutableColumns, StringComparer.Ordinal);
        }
        foreach (var immutable in new[]
                 {
                     "LlmTokenAccountingVersion",
                     "ReservedInputTokens",
                     "ReservedOutputTokens",
                     "ReservedTotalTokens"
                 })
        {
            Assert.Contains(immutable, LlmDispatchAttemptImmutableColumns, StringComparer.Ordinal);
        }
        Assert.Contains("ReservedLlmInputTokens", AgentRunAttemptMutableColumns, StringComparer.Ordinal);
        Assert.Contains("ConsumedLlmTotalTokens", AgentRunAttemptMutableColumns, StringComparer.Ordinal);
        Assert.Contains("TokenAccountingState", LlmDispatchAttemptMutableColumns, StringComparer.Ordinal);
        Assert.Contains("TokenUsageSettledAt", LlmDispatchAttemptMutableColumns, StringComparer.Ordinal);
        AssertRule(
            rules,
            "agent.FreezeAgentRunAttemptLlmBudget",
            "OBJECT",
            "EXECUTE",
            "Securable",
            true);
    }

    [Fact]
    public async Task ValidateAsync_HonorsPreCanceledTokenWithoutTouchingConnection()
    {
        await using var connection = new SqlConnection();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SqlServerRuntimePermissionValidator.ValidateAsync(connection, cancellation.Token));
    }

    [Fact]
    public async Task ValidateAsync_ClosedConnectionFailsAsIndeterminate()
    {
        await using var connection = new SqlConnection();

        var exception = await Assert.ThrowsAsync<RuntimePermissionValidationException>(
            () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

        Assert.Equal(RuntimePermissionValidationFailureKind.Indeterminate, exception.FailureKind);
        Assert.Contains("requires an open connection", exception.Message, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task SubmissionAdmissionProcedure_UsesCasRejectsInvalidChangesAndAppendsAudit()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        var initial = await ReadAdmissionStateAsync(connection);
        Assert.Equal((byte)1, initial.Mode);
        Assert.Equal(1, initial.Version);
        Assert.Equal(1, initial.EventCount);
        Assert.Equal(1, await CountAdmissionEventsAsync(
            connection,
            1,
            1,
            new string('0', 64),
            new string('0', 64)));

        var changed = await ExecuteAdmissionModeChangeAsync(
            connection,
            1,
            0,
            new string('a', 64),
            new string('b', 64));
        Assert.Equal((byte)0, changed.Mode);
        Assert.Equal(2, changed.Version);
        Assert.True(changed.UpdatedAt > initial.UpdatedAt);

        var persisted = await ReadAdmissionStateAsync(connection);
        Assert.Equal(changed.Mode, persisted.Mode);
        Assert.Equal(changed.Version, persisted.Version);
        Assert.Equal(changed.UpdatedAt, persisted.UpdatedAt);
        Assert.Equal(2, persisted.EventCount);
        Assert.Equal(1, await CountAdmissionEventsAsync(
            connection,
            2,
            0,
            new string('a', 64),
            new string('b', 64)));

        await AssertSqlErrorAsync(
            51125,
            () => ExecuteAdmissionModeChangeAsync(
                connection,
                1,
                1,
                new string('c', 64),
                new string('d', 64)));
        await AssertSqlErrorAsync(
            51126,
            () => ExecuteAdmissionModeChangeAsync(
                connection,
                2,
                0,
                new string('c', 64),
                new string('d', 64)));
        await AssertSqlErrorAsync(
            51121,
            () => ExecuteAdmissionModeChangeAsync(
                connection,
                2,
                2,
                new string('c', 64),
                new string('d', 64)));
        await AssertSqlErrorAsync(
            51120,
            () => ExecuteAdmissionModeChangeAsync(
                connection,
                0,
                1,
                new string('c', 64),
                new string('d', 64)));
        await AssertSqlErrorAsync(
            51122,
            () => ExecuteAdmissionModeChangeAsync(
                connection,
                2,
                1,
                new string('A', 64),
                new string('d', 64)));
        await AssertSqlErrorAsync(
            51123,
            () => ExecuteAdmissionModeChangeAsync(
                connection,
                2,
                1,
                new string('c', 64),
                new string('d', 63)));

        var unchanged = await ReadAdmissionStateAsync(connection);
        Assert.Equal((byte)0, unchanged.Mode);
        Assert.Equal(2, unchanged.Version);
        Assert.Equal(2, unchanged.EventCount);
    }

    [SqlServerConfiguredFact]
    public async Task SubmissionAdmissionRoles_EnforceRuntimeReadOnlyAndOperatorExecuteOnly()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string runtimeUser = "coding_agent_submission_runtime_test";
        const string operatorUser = "coding_agent_submission_operator_test";
        await ExecuteAsync(
            connection,
            $"""
            CREATE USER [{runtimeUser}] WITHOUT LOGIN;
            ALTER ROLE [coding_agent_runtime] ADD MEMBER [{runtimeUser}];
            CREATE USER [{operatorUser}] WITHOUT LOGIN;
            ALTER ROLE [coding_agent_submission_operator] ADD MEMBER [{operatorUser}];
            """);

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{runtimeUser}';");
            impersonating = true;

            Assert.Equal(1, await ExecuteScalarInt64Async(
                connection,
                "SELECT Version FROM agent.AgentSubmissionAdmissionControl WHERE ControlId = 1;"));
            await AssertSqlErrorAsync(
                229,
                () => ExecuteAsync(
                    connection,
                    "UPDATE agent.AgentSubmissionAdmissionControl SET Mode = 0 WHERE ControlId = 1;"));
            await AssertSqlErrorAsync(
                229,
                () => ExecuteScalarInt64Async(
                    connection,
                    "SELECT COUNT_BIG(*) FROM agent.AgentSubmissionAdmissionEvents;"));
            await AssertSqlErrorAsync(
                229,
                () => ExecuteAdmissionModeChangeAsync(
                    connection,
                    1,
                    0,
                    new string('e', 64),
                    new string('f', 64)));
        }
        finally
        {
            if (impersonating)
            {
                await ExecuteAsync(connection, "REVERT;");
                impersonating = false;
            }
        }

        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{operatorUser}';");
            impersonating = true;

            await AssertSqlErrorAsync(
                229,
                () => ExecuteScalarInt64Async(
                    connection,
                    "SELECT Version FROM agent.AgentSubmissionAdmissionControl WHERE ControlId = 1;"));
            await AssertSqlErrorAsync(
                229,
                () => ExecuteScalarInt64Async(
                    connection,
                    "SELECT COUNT_BIG(*) FROM agent.AgentSubmissionAdmissionEvents;"));

            var changed = await ExecuteAdmissionModeChangeAsync(
                connection,
                1,
                0,
                new string('e', 64),
                new string('f', 64));
            Assert.Equal(2, changed.Version);
            Assert.Equal((byte)0, changed.Mode);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
        }
    }

    [SqlServerConfiguredFact]
    public async Task CommandApprovalResolver_RuntimeExecutesWithoutTableReadAndOperatorIsDenied()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string runtimeUser = "coding_agent_command_resolver_runtime_test";
        const string operatorUser = "coding_agent_command_resolver_operator_test";
        await ExecuteAsync(
            connection,
            $"""
            CREATE USER [{runtimeUser}] WITHOUT LOGIN;
            ALTER ROLE [coding_agent_runtime] ADD MEMBER [{runtimeUser}];
            CREATE USER [{operatorUser}] WITHOUT LOGIN;
            ALTER ROLE [coding_agent_command_approval_operator] ADD MEMBER [{operatorUser}];
            """);

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{runtimeUser}';");
            impersonating = true;

            await AssertSqlErrorAsync(
                51247,
                () => ExecuteAsync(
                    connection,
                    """
                    EXEC agent.ResolveAgentCommandApproval
                        @JobId = NULL,
                        @RunId = NULL,
                        @RunAttemptId = NULL,
                        @AttemptNo = NULL,
                        @OperationId = NULL,
                        @LeaseOwner = NULL,
                        @FencingToken = NULL;
                    """));
            await AssertSqlErrorAsync(
                229,
                () => ExecuteScalarInt64Async(
                    connection,
                    "SELECT COUNT_BIG(*) FROM agent.AgentCommandApprovalRequests;"));
        }
        finally
        {
            if (impersonating)
            {
                await ExecuteAsync(connection, "REVERT;");
                impersonating = false;
            }
        }

        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{operatorUser}';");
            impersonating = true;

            await AssertSqlErrorAsync(
                229,
                () => ExecuteAsync(
                    connection,
                    """
                    EXEC agent.ResolveAgentCommandApproval
                        @JobId = NULL,
                        @RunId = NULL,
                        @RunAttemptId = NULL,
                        @AttemptNo = NULL,
                        @OperationId = NULL,
                        @LeaseOwner = NULL,
                        @FencingToken = NULL;
                    """));
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
        }
    }
    [SqlServerConfiguredFact]
    public async Task ValidateAsync_IsolatedRuntimeSqlLoginWithExactPermissionsPasses()
    {
        database.RequireAvailable();
        await using var identity = await RuntimeSqlLogin.CreateAsync(database.ConnectionString!);
        await using var connection = new SqlConnection(identity.ConnectionString);
        await connection.OpenAsync();

        await SqlServerRuntimePermissionValidator.ValidateAsync(connection);
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_CommitRetentionRecoveryTableGrantFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_retention_table";
        await ExecuteAsync(
            connection,
            "REVOKE SELECT ON OBJECT::agent.AgentRetainedGitReferenceRecoveries " +
            "FROM coding_agent_runtime; " +
            "GRANT SELECT ON OBJECT::agent.AgentRetainedGitReferenceRecoveries " +
            "TO coding_agent_runtime;");
        await CreateRuntimeUserAsync(connection, userName);

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("forbidden SELECT", exception.Message, StringComparison.Ordinal);
            Assert.Contains(
                "agent.AgentRetainedGitReferenceRecoveries",
                exception.Message,
                StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_CommitRetentionRecoveryProcedureGrantFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_retention_proc";
        await ExecuteAsync(
            connection,
            "REVOKE EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery " +
            "FROM coding_agent_runtime; " +
            "GRANT EXECUTE ON OBJECT::agent.RecordRetainedGitReferenceRecovery " +
            "TO coding_agent_runtime;");
        await CreateRuntimeUserAsync(connection, userName);

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("forbidden EXECUTE", exception.Message, StringComparison.Ordinal);
            Assert.Contains(
                "agent.RecordRetainedGitReferenceRecovery",
                exception.Message,
                StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_MissingLlmBudgetFreezeExecuteFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_missing_llm_freeze";
        await ExecuteAsync(
            connection,
            "REVOKE EXECUTE ON OBJECT::agent.FreezeAgentRunAttemptLlmBudget FROM coding_agent_runtime;");
        await CreateRuntimeUserAsync(connection, userName);

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("required EXECUTE", exception.Message, StringComparison.Ordinal);
            Assert.Contains("agent.FreezeAgentRunAttemptLlmBudget", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_MissingAgentJobDecisionExecuteFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_missing_job_decision";
        await ExecuteAsync(
            connection,
            "REVOKE EXECUTE ON OBJECT::agent.SubmitAgentJobDecision FROM coding_agent_runtime;");
        await CreateRuntimeUserAsync(connection, userName);

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("required EXECUTE", exception.Message, StringComparison.Ordinal);
            Assert.Contains("agent.SubmitAgentJobDecision", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_MissingApprovalDispatchProcedureExecuteFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_missing_approval_execute";
        await ExecuteAsync(
            connection,
            "REVOKE EXECUTE ON OBJECT::agent.ConsumeAgentCommandApprovalForDispatch FROM coding_agent_runtime;");
        await CreateRuntimeUserAsync(connection, userName);

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("required EXECUTE", exception.Message, StringComparison.Ordinal);
            Assert.Contains("agent.ConsumeAgentCommandApprovalForDispatch", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_DecisionProcedureExecuteFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_decision_execute";
        await ExecuteAsync(
            connection,
            "REVOKE EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalRequest FROM coding_agent_runtime;");
        await CreateRuntimeUserAsync(connection, userName);
        await ExecuteAsync(
            connection,
            $"GRANT EXECUTE ON OBJECT::agent.DecideAgentCommandApprovalRequest TO [{userName}];");

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("forbidden EXECUTE", exception.Message, StringComparison.Ordinal);
            Assert.Contains("agent.DecideAgentCommandApprovalRequest", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_CommandApprovalEventReadFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_approval_event_read";
        await ExecuteAsync(
            connection,
            """
            REVOKE SELECT ON OBJECT::agent.AgentCommandApprovalEvents FROM coding_agent_runtime;
            REVOKE CONTROL ON OBJECT::agent.AgentCommandApprovalEvents FROM coding_agent_runtime;
            """);
        await CreateRuntimeUserAsync(connection, userName);
        await ExecuteAsync(
            connection,
            $"GRANT SELECT ON OBJECT::agent.AgentCommandApprovalEvents TO [{userName}];");

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("forbidden SELECT", exception.Message, StringComparison.Ordinal);
            Assert.Contains("agent.AgentCommandApprovalEvents", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_ExcessiveAppendOnlyUpdateFailsWithClearIdentityAndRule()
    {
        Assert.True(database.IsAvailable, "Configured SQL fixture did not produce an available database.");
        await using var connection = new SqlConnection(database.ConnectionString!);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_excess";
        await CreateRuntimeUserAsync(connection, userName);
        await ExecuteAsync(
            connection,
            $"GRANT UPDATE ON OBJECT::agent.AgentActionObservations TO [{userName}];");

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("database user='coding_agent_permission_validator_excess'", exception.Message, StringComparison.Ordinal);
            Assert.Contains("forbidden UPDATE", exception.Message, StringComparison.Ordinal);
            Assert.Contains("agent.AgentActionObservations", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_ObjectTakeOwnershipFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_owner";
        await ExecuteAsync(
            connection,
            """
            REVOKE TAKE OWNERSHIP FROM coding_agent_runtime;
            REVOKE TAKE OWNERSHIP ON SCHEMA::agent FROM coding_agent_runtime;
            REVOKE TAKE OWNERSHIP ON OBJECT::agent.AgentCommandApprovalRequests FROM coding_agent_runtime;
            REVOKE CONTROL ON OBJECT::agent.AgentCommandApprovalRequests FROM coding_agent_runtime;
            """);
        await CreateRuntimeUserAsync(connection, userName);
        await ExecuteAsync(
            connection,
            $"GRANT TAKE OWNERSHIP ON OBJECT::agent.AgentCommandApprovalRequests TO [{userName}];");

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("forbidden TAKE OWNERSHIP", exception.Message, StringComparison.Ordinal);
            Assert.Contains("agent.AgentCommandApprovalRequests", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_DatabaseRoleEscalationPermissionFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_role";
        await ExecuteAsync(connection, "REVOKE ALTER ANY ROLE FROM coding_agent_runtime;");
        await CreateRuntimeUserAsync(connection, userName);
        await ExecuteAsync(connection, $"GRANT ALTER ANY ROLE TO [{userName}];");

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("forbidden ALTER ANY ROLE", exception.Message, StringComparison.Ordinal);
            Assert.Contains("DATABASE::<current-database>", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_DatabaseUserImpersonationPermissionFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_impersonator";
        const string targetUserName = "coding_agent_permission_validator_target";
        await ExecuteAsync(connection, $"CREATE USER [{targetUserName}] WITHOUT LOGIN;");
        await CreateRuntimeUserAsync(connection, userName);

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;
            Assert.Equal(0, await CountVisibleDatabasePrincipalAsync(connection, targetUserName));
            Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(connection));
            await ExecuteAsync(connection, "REVERT;");
            impersonating = false;

            await ExecuteAsync(
                connection,
                $"GRANT IMPERSONATE ON USER::[{targetUserName}] TO [{userName}];");
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;
            Assert.Equal(1, await CountVisibleDatabasePrincipalAsync(connection, targetUserName));
            Assert.Equal(0, await CountBroadDatabaseMetadataPermissionsAsync(connection));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("forbidden IMPERSONATE", exception.Message, StringComparison.Ordinal);
            Assert.Contains($"USER::{targetUserName}", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
            await ExecuteAsync(connection, $"DROP USER [{targetUserName}];");
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_BroadDatabaseMetadataVisibilityPermissionFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        const string userName = "coding_agent_permission_validator_database_metadata";
        await CreateRuntimeUserAsync(connection, userName);
        await ExecuteAsync(connection, $"GRANT VIEW DEFINITION TO [{userName}];");

        var impersonating = false;
        try
        {
            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{userName}';");
            impersonating = true;
            Assert.True(await CountBroadDatabaseMetadataPermissionsAsync(connection) > 0);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains("forbidden VIEW DEFINITION", exception.Message, StringComparison.Ordinal);
            Assert.Contains("DATABASE::<current-database>", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await DropRuntimeUserAsync(connection, userName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_ServerExecutionContextImpersonationFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        var databaseName = new SqlCommandBuilder().QuoteIdentifier(connection.Database);
        var suffix = Guid.NewGuid().ToString("N");
        var loginName = $"coding_agent_permission_validator_context_{suffix}";
        var impersonating = false;
        try
        {
            await ExecuteAsync(
                connection,
                $"""
                USE [master];
                CREATE LOGIN [{loginName}] WITH PASSWORD = N'CodingAgent-Test-Only!7a4E1c9B';
                USE {databaseName};
                CREATE USER [{loginName}] FOR LOGIN [{loginName}];
                ALTER ROLE [coding_agent_runtime] ADD MEMBER [{loginName}];
                """);

            await ExecuteAsync(connection, $"EXECUTE AS LOGIN = N'{loginName}';");
            impersonating = true;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => SqlServerRuntimePermissionValidator.ValidateAsync(connection));

            Assert.Contains(
                "server execution context is impersonated or indeterminate",
                exception.Message,
                StringComparison.Ordinal);
            Assert.Contains("ORIGINAL_LOGIN()", exception.Message, StringComparison.Ordinal);
            Assert.Contains("SUSER_SNAME()", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (impersonating) await ExecuteAsync(connection, "REVERT;");
            await ExecuteAsync(
                connection,
                $"""
                USE {databaseName};
                IF DATABASE_PRINCIPAL_ID(N'{loginName}') IS NOT NULL
                BEGIN
                    ALTER ROLE [coding_agent_runtime] DROP MEMBER [{loginName}];
                    DROP USER [{loginName}];
                END;
                USE [master];
                IF SUSER_ID(N'{loginName}') IS NOT NULL DROP LOGIN [{loginName}];
                """);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_ServerLoginImpersonationPermissionFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        var databaseName = new SqlCommandBuilder().QuoteIdentifier(connection.Database);
        var suffix = Guid.NewGuid().ToString("N");
        var loginName = $"coding_agent_permission_validator_login_{suffix}";
        var targetLoginName = $"coding_agent_permission_validator_target_login_{suffix}";
        const string loginPassword = "CodingAgent-Test-Only!9f2A7c4D";
        try
        {
            await ExecuteAsync(
                connection,
                $"""
                USE [master];
                CREATE LOGIN [{loginName}] WITH PASSWORD = N'{loginPassword}';
                CREATE LOGIN [{targetLoginName}] WITH PASSWORD = N'CodingAgent-Test-Only!4c8B6e1F';
                GRANT IMPERSONATE ON LOGIN::[{targetLoginName}] TO [{loginName}];
                USE {databaseName};
                CREATE USER [{loginName}] FOR LOGIN [{loginName}];
                ALTER ROLE [coding_agent_runtime] ADD MEMBER [{loginName}];
                """);

            var runtimeConnectionString = new SqlConnectionStringBuilder(connectionString)
            {
                IntegratedSecurity = false,
                UserID = loginName,
                Password = loginPassword
            }.ConnectionString;
            var runtimeConnection = new SqlConnection(runtimeConnectionString);
            try
            {
                await runtimeConnection.OpenAsync();
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => SqlServerRuntimePermissionValidator.ValidateAsync(runtimeConnection));

                Assert.Contains("forbidden IMPERSONATE", exception.Message, StringComparison.Ordinal);
                Assert.Contains($"LOGIN::{targetLoginName}", exception.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(
                    "server execution context is impersonated or indeterminate",
                    exception.Message,
                    StringComparison.Ordinal);
            }
            finally
            {
                await runtimeConnection.DisposeAsync();
                SqlConnection.ClearPool(runtimeConnection);
            }
        }
        finally
        {
            await ExecuteAsync(
                connection,
                $"""
                USE {databaseName};
                IF DATABASE_PRINCIPAL_ID(N'{loginName}') IS NOT NULL
                BEGIN
                    ALTER ROLE [coding_agent_runtime] DROP MEMBER [{loginName}];
                    DROP USER [{loginName}];
                END;
                USE [master];
                IF SUSER_ID(N'{loginName}') IS NOT NULL DROP LOGIN [{loginName}];
                IF SUSER_ID(N'{targetLoginName}') IS NOT NULL DROP LOGIN [{targetLoginName}];
                """);
        }
    }

    [SqlServerConfiguredFact]
    public async Task ValidateAsync_BroadServerMetadataVisibilityPermissionFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        var databaseName = new SqlCommandBuilder().QuoteIdentifier(connection.Database);
        var loginName = $"coding_agent_permission_validator_metadata_{Guid.NewGuid():N}";
        const string loginPassword = "CodingAgent-Test-Only!6b3A8e1F";
        try
        {
            await ExecuteAsync(
                connection,
                $"""
                USE [master];
                CREATE LOGIN [{loginName}] WITH PASSWORD = N'{loginPassword}';
                GRANT VIEW ANY DEFINITION TO [{loginName}];
                USE {databaseName};
                CREATE USER [{loginName}] FOR LOGIN [{loginName}];
                ALTER ROLE [coding_agent_runtime] ADD MEMBER [{loginName}];
                """);

            var runtimeConnectionString = new SqlConnectionStringBuilder(connectionString)
            {
                IntegratedSecurity = false,
                UserID = loginName,
                Password = loginPassword
            }.ConnectionString;
            var runtimeConnection = new SqlConnection(runtimeConnectionString);
            try
            {
                await runtimeConnection.OpenAsync();
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => SqlServerRuntimePermissionValidator.ValidateAsync(runtimeConnection));

                Assert.Contains("forbidden VIEW ANY DEFINITION", exception.Message, StringComparison.Ordinal);
                Assert.Contains("SERVER::<server>", exception.Message, StringComparison.Ordinal);
            }
            finally
            {
                await runtimeConnection.DisposeAsync();
                SqlConnection.ClearPool(runtimeConnection);
            }
        }
        finally
        {
            await ExecuteAsync(
                connection,
                $"""
                USE {databaseName};
                IF DATABASE_PRINCIPAL_ID(N'{loginName}') IS NOT NULL
                BEGIN
                    ALTER ROLE [coding_agent_runtime] DROP MEMBER [{loginName}];
                    DROP USER [{loginName}];
                END;
                USE [master];
                IF SUSER_ID(N'{loginName}') IS NOT NULL DROP LOGIN [{loginName}];
                """);
        }
    }

    [SqlServerConfiguredTheory]
    [InlineData(SqlServerLoginPrincipalMapping.Certificate)]
    [InlineData(SqlServerLoginPrincipalMapping.AsymmetricKey)]
    public async Task ValidateAsync_CryptographicServerLoginImpersonationPermissionFailsClosed(
        SqlServerLoginPrincipalMapping mapping)
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(
            File.ReadAllText(SqlServerAgentJobStoreDatabase.FindSchemaScript()));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        var databaseName = new SqlCommandBuilder().QuoteIdentifier(connection.Database);
        var suffix = Guid.NewGuid().ToString("N");
        var loginName = $"coding_agent_permission_validator_crypto_{suffix}";
        const string loginPassword = "CodingAgent-Test-Only!2a7D9f4E";
        SqlServerLoginImpersonationTarget? target = null;
        try
        {
            await ExecuteAsync(
                connection,
                $"""
                USE [master];
                CREATE LOGIN [{loginName}] WITH PASSWORD = N'{loginPassword}';
                USE {databaseName};
                CREATE USER [{loginName}] FOR LOGIN [{loginName}];
                ALTER ROLE [coding_agent_runtime] ADD MEMBER [{loginName}];
                """);
            target = await SqlServerLoginImpersonationTarget.CreateAsync(
                connectionString,
                mapping);
            await target.GrantImpersonateAsync(loginName);

            var runtimeConnectionString = new SqlConnectionStringBuilder(connectionString)
            {
                IntegratedSecurity = false,
                UserID = loginName,
                Password = loginPassword
            }.ConnectionString;
            var runtimeConnection = new SqlConnection(runtimeConnectionString);
            try
            {
                await runtimeConnection.OpenAsync();
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => SqlServerRuntimePermissionValidator.ValidateAsync(runtimeConnection));

                Assert.Contains("forbidden IMPERSONATE", exception.Message, StringComparison.Ordinal);
                Assert.Contains($"LOGIN::{target.LoginName}", exception.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(
                    "server execution context is impersonated or indeterminate",
                    exception.Message,
                    StringComparison.Ordinal);
            }
            finally
            {
                await runtimeConnection.DisposeAsync();
                SqlConnection.ClearPool(runtimeConnection);
            }
        }
        finally
        {
            if (target is not null) await target.DisposeAsync();
            await ExecuteAsync(
                connection,
                $"""
                USE {databaseName};
                IF DATABASE_PRINCIPAL_ID(N'{loginName}') IS NOT NULL
                BEGIN
                    ALTER ROLE [coding_agent_runtime] DROP MEMBER [{loginName}];
                    DROP USER [{loginName}];
                END;
                USE [master];
                IF SUSER_ID(N'{loginName}') IS NOT NULL DROP LOGIN [{loginName}];
                """);
        }
    }

    private static string[] GetPrivateStringCollection(string fieldName)
    {
        var field = typeof(SqlServerRuntimePermissionValidator).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(field);
        return Assert.IsType<string[]>(field.GetValue(null));
    }

    private static IReadOnlyList<PermissionRuleView> GetRules()
    {
        var field = typeof(SqlServerRuntimePermissionValidator).GetField(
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
            GetProperty<bool>(value, "ExpectedGranted"),
            GetNullableStringProperty(value, "ColumnName"))).ToArray();
    }

    private static SqlCommand CreateValidationCommand(SqlConnection connection)
    {
        var method = typeof(SqlServerRuntimePermissionValidator).GetMethod(
            "CreateValidationCommand",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<SqlCommand>(method.Invoke(null, [connection]));
    }

    private static IReadOnlyList<string> ValidateRoleTokens(
        string scope,
        IReadOnlyList<SqlServerRuntimePermissionValidator.EffectiveRoleToken> roleTokens,
        IReadOnlyCollection<string> expectedRoleNames) =>
        SqlServerRuntimePermissionValidator.ValidateEffectiveRoleTokens(
            scope,
            roleTokens,
            expectedRoleNames);

    private static IReadOnlyList<string> ValidatePermissionRules(
        IReadOnlyList<SqlServerRuntimePermissionValidator.EffectivePermissionRuleResult> results,
        bool includeServerRules) =>
        SqlServerRuntimePermissionValidator.ValidatePermissionRuleResults(
            results,
            includeServerRules);

    private static List<SqlServerRuntimePermissionValidator.EffectivePermissionRuleResult>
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
            .Select((rule, ordinal) =>
            {
                var expectedGranted = rule.GetProperty("ExpectedGranted").GetBoolean();
                var columnName = rule.GetProperty("ColumnName").ValueKind == JsonValueKind.Null
                    ? null
                    : rule.GetProperty("ColumnName").GetString();
                return new SqlServerRuntimePermissionValidator.EffectivePermissionRuleResult(
                    ordinal,
                    rule.GetProperty("RuleId").GetString(),
                    rule.GetProperty("SecurableName").GetString(),
                    rule.GetProperty("SecurableClass").GetString(),
                    rule.GetProperty("PermissionName").GetString(),
                    rule.GetProperty("PermissionScope").GetByte(),
                    expectedGranted,
                    expectedGranted ? 1 : 0,
                    columnName);
            })
            .ToList();
    }

    private static string NormalizeWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static T GetProperty<T>(object value, string name) =>
        Assert.IsType<T>(GetPropertyValue(value, name));

    private static object GetPropertyValue(object value, string name)
    {
        var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        return Assert.IsAssignableFrom<object>(property.GetValue(value));
    }

    private static string? GetNullableStringProperty(object value, string name)
    {
        var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        return property.GetValue(value) as string;
    }

    private static void AssertRule(
        IEnumerable<PermissionRuleView> rules,
        string securableName,
        string securableClass,
        string permissionName,
        string scope,
        bool expectedGranted,
        string? columnName = null)
    {
        Assert.Contains(rules, rule =>
            string.Equals(rule.SecurableName, securableName, StringComparison.Ordinal) &&
            string.Equals(rule.SecurableClass, securableClass, StringComparison.Ordinal) &&
            string.Equals(rule.PermissionName, permissionName, StringComparison.Ordinal) &&
            string.Equals(rule.Scope, scope, StringComparison.Ordinal) &&
            rule.ExpectedGranted == expectedGranted &&
            string.Equals(rule.ColumnName, columnName, StringComparison.Ordinal));
    }

    private static async Task<AdmissionState> ReadAdmissionStateAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Mode,
                   Version,
                   UpdatedAt,
                   (SELECT COUNT_BIG(*) FROM agent.AgentSubmissionAdmissionEvents)
            FROM agent.AgentSubmissionAdmissionControl
            WHERE ControlId = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new AdmissionState(
            reader.GetByte(0),
            reader.GetInt64(1),
            reader.GetDateTimeOffset(2),
            reader.GetInt64(3));
    }

    private static async Task<AdmissionState> ExecuteAdmissionModeChangeAsync(
        SqlConnection connection,
        long expectedVersion,
        byte newMode,
        string changeTicketSha256,
        string actorSha256)
    {
        await using var command = connection.CreateCommand();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = "agent.SetAgentSubmissionAdmissionMode";
        command.Parameters.Add(new SqlParameter("@ExpectedVersion", SqlDbType.BigInt) { Value = expectedVersion });
        command.Parameters.Add(new SqlParameter("@NewMode", SqlDbType.TinyInt) { Value = newMode });
        command.Parameters.Add(new SqlParameter("@ChangeTicketSha256", SqlDbType.VarChar, 128)
        {
            Value = changeTicketSha256
        });
        command.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 128)
        {
            Value = actorSha256
        });

        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new AdmissionState(
            reader.GetByte(1),
            reader.GetInt64(0),
            reader.GetDateTimeOffset(2),
            0);
    }

    private static async Task<long> CountAdmissionEventsAsync(
        SqlConnection connection,
        long version,
        byte mode,
        string changeTicketSha256,
        string actorSha256)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT_BIG(*)
            FROM agent.AgentSubmissionAdmissionEvents
            WHERE Version = @Version
              AND Mode = @Mode
              AND ChangeTicketSha256 = @ChangeTicketSha256
              AND ActorSha256 = @ActorSha256;
            """;
        command.Parameters.Add(new SqlParameter("@Version", SqlDbType.BigInt) { Value = version });
        command.Parameters.Add(new SqlParameter("@Mode", SqlDbType.TinyInt) { Value = mode });
        command.Parameters.Add(new SqlParameter("@ChangeTicketSha256", SqlDbType.VarChar, 64)
        {
            Value = changeTicketSha256
        });
        command.Parameters.Add(new SqlParameter("@ActorSha256", SqlDbType.VarChar, 64)
        {
            Value = actorSha256
        });
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> ExecuteScalarInt64Async(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> CountVisibleDatabasePrincipalAsync(
        SqlConnection connection,
        string principalName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.database_principals WHERE name = @PrincipalName;";
        command.Parameters.Add(new SqlParameter("@PrincipalName", SqlDbType.NVarChar, 128)
        {
            Value = principalName
        });
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> CountBroadDatabaseMetadataPermissionsAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM sys.fn_my_permissions(NULL, N'DATABASE')
            WHERE permission_name IN
            (
                N'VIEW DEFINITION',
                N'VIEW SECURITY DEFINITION',
                N'VIEW PERFORMANCE DEFINITION',
                N'VIEW CRYPTOGRAPHICALLY SECURED DEFINITION'
            );
            """;
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task AssertSqlErrorAsync(int expectedNumber, Func<Task> action)
    {
        var exception = await Assert.ThrowsAsync<SqlException>(action);
        Assert.Equal(expectedNumber, exception.Number);
    }

    private static async Task CreateRuntimeUserAsync(SqlConnection connection, string userName)
    {
        await ExecuteAsync(
            connection,
            $"""
            CREATE USER [{userName}] WITHOUT LOGIN;
            ALTER ROLE [coding_agent_runtime] ADD MEMBER [{userName}];
            """);
    }

    private static async Task DropRuntimeUserAsync(SqlConnection connection, string userName)
    {
        await ExecuteAsync(
            connection,
            $"""
            IF DATABASE_PRINCIPAL_ID(N'{userName}') IS NOT NULL
            BEGIN
                ALTER ROLE [coding_agent_runtime] DROP MEMBER [{userName}];
                DROP USER [{userName}];
            END;
            """);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record AdmissionState(
        byte Mode,
        long Version,
        DateTimeOffset UpdatedAt,
        long EventCount);

    private sealed class RuntimeSqlLogin : IAsyncDisposable
    {
        private readonly string _adminConnectionString;
        private bool _disposed;

        private RuntimeSqlLogin(
            string adminConnectionString,
            string loginName,
            string userName,
            string connectionString)
        {
            _adminConnectionString = adminConnectionString;
            LoginName = loginName;
            UserName = userName;
            ConnectionString = connectionString;
        }

        public string LoginName { get; }
        public string UserName { get; }
        public string ConnectionString { get; }

        public static async Task<RuntimeSqlLogin> CreateAsync(string adminConnectionString)
        {
            var suffix = Guid.NewGuid().ToString("N");
            var loginName = $"coding_agent_runtime_{suffix}";
            var userName = loginName;
            var password = $"Runtime_{Guid.NewGuid():N}!9aA";
            var masterConnectionString = new SqlConnectionStringBuilder(adminConnectionString)
            {
                InitialCatalog = "master",
                Pooling = false
            }.ConnectionString;

            try
            {
                await using (var master = new SqlConnection(masterConnectionString))
                {
                    await master.OpenAsync();
                    await using var command = master.CreateCommand();
                    command.CommandText = """
                        DECLARE @Sql nvarchar(max) =
                            N'CREATE LOGIN ' + QUOTENAME(@LoginName) +
                            N' WITH PASSWORD = ' + QUOTENAME(@Password, NCHAR(39)) +
                            N', CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF;';
                        EXEC sys.sp_executesql @Sql;
                        """;
                    command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
                    {
                        Value = loginName
                    });
                    command.Parameters.Add(new SqlParameter("@Password", SqlDbType.NVarChar, 128)
                    {
                        Value = password
                    });
                    await command.ExecuteNonQueryAsync();
                }

                await using (var databaseConnection = new SqlConnection(adminConnectionString))
                {
                    await databaseConnection.OpenAsync();
                    await using var command = databaseConnection.CreateCommand();
                    command.CommandText = """
                        DECLARE @Sql nvarchar(max) =
                            N'CREATE USER ' + QUOTENAME(@UserName) +
                            N' FOR LOGIN ' + QUOTENAME(@LoginName) + N';' +
                            N'ALTER ROLE [coding_agent_runtime] ADD MEMBER ' + QUOTENAME(@UserName) + N';';
                        EXEC sys.sp_executesql @Sql;
                        """;
                    command.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
                    {
                        Value = loginName
                    });
                    command.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
                    {
                        Value = userName
                    });
                    await command.ExecuteNonQueryAsync();
                }

                var connectionString = new SqlConnectionStringBuilder(adminConnectionString)
                {
                    IntegratedSecurity = false,
                    UserID = loginName,
                    Password = password,
                    Pooling = false,
                    TrustServerCertificate = true
                }.ConnectionString;
                return new RuntimeSqlLogin(
                    adminConnectionString,
                    loginName,
                    userName,
                    connectionString);
            }
            catch (Exception creationException)
            {
                try
                {
                    await DropAsync(adminConnectionString, loginName, userName);
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException(
                        "Runtime SQL login creation failed and cleanup was incomplete.",
                        creationException,
                        cleanupException);
                }

                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            _disposed = true;
            await DropAsync(_adminConnectionString, LoginName, UserName);
        }

        private static async Task DropAsync(
            string adminConnectionString,
            string loginName,
            string userName)
        {
            var failures = new List<Exception>();
            try
            {
                await using var databaseConnection = new SqlConnection(adminConnectionString);
                await databaseConnection.OpenAsync();
                await using var dropUser = databaseConnection.CreateCommand();
                dropUser.CommandText = """
                    IF DATABASE_PRINCIPAL_ID(@UserName) IS NOT NULL
                    BEGIN
                        DECLARE @Sql nvarchar(max) =
                            N'ALTER ROLE [coding_agent_runtime] DROP MEMBER ' + QUOTENAME(@UserName) + N';' +
                            N'DROP USER ' + QUOTENAME(@UserName) + N';';
                        EXEC sys.sp_executesql @Sql;
                    END;
                    """;
                dropUser.Parameters.Add(new SqlParameter("@UserName", SqlDbType.NVarChar, 128)
                {
                    Value = userName
                });
                await dropUser.ExecuteNonQueryAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            try
            {
                var masterConnectionString = new SqlConnectionStringBuilder(adminConnectionString)
                {
                    InitialCatalog = "master",
                    Pooling = false
                }.ConnectionString;
                await using var master = new SqlConnection(masterConnectionString);
                await master.OpenAsync();
                await using var dropLogin = master.CreateCommand();
                dropLogin.CommandText = """
                    IF SUSER_ID(@LoginName) IS NOT NULL
                    BEGIN
                        DECLARE @Sql nvarchar(max) = N'DROP LOGIN ' + QUOTENAME(@LoginName) + N';';
                        EXEC sys.sp_executesql @Sql;
                    END;
                    """;
                dropLogin.Parameters.Add(new SqlParameter("@LoginName", SqlDbType.NVarChar, 128)
                {
                    Value = loginName
                });
                await dropLogin.ExecuteNonQueryAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            if (failures.Count > 0)
            {
                throw new AggregateException(
                    "Runtime SQL login cleanup was incomplete.",
                    failures);
            }
        }
    }

    private sealed record PermissionRuleView(
        string Id,
        string SecurableName,
        string SecurableClass,
        string PermissionName,
        string Scope,
        bool ExpectedGranted,
        string? ColumnName);
}



