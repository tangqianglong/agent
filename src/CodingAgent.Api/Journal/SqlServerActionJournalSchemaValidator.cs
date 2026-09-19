using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace CodingAgent.Api.Journal;

internal static class SqlServerActionJournalSchemaValidator
{
    private const char SqlModuleTokenSeparator = '\u001f';

    private static readonly string[] RequiredTables =
    [
        "AgentJobs",
        "AgentJobDecisionIdempotencyLedger",
        "AgentRunAttempts",
        "AgentWorkspaceCheckpoints",
        "AgentDeveloperSessionCheckpoints",
        "AgentDeveloperSessionResults",
        "AgentDeveloperSessionSteps",
        "AgentSourceIntegrations",
        "AgentNodeExecutions",
        "AgentActionOperations",
        "AgentJobCancellationRequests",
        "AgentJobCancellationIdempotency",
        "AgentCommandApprovalOperatorCredentialRevocations",
        "AgentCommandApprovalRequests",
        "AgentCommandApprovalEvents",
        "AgentActionOperationEvents",
        "AgentActionObservations",
        "AgentLlmOperations",
        "AgentLlmDispatchAttempts",
        "AgentLlmTokenReservationRecoveries"
    ];

    private static readonly string[] RequiredProcedures =
    [
        "SubmitAgentJobDecision",
        "CreateAgentCommandApprovalRequest",
        "SuspendAgentJobForCommandApproval",
        "DecideAgentCommandApprovalRequest",
        "DecideAgentCommandApprovalAndRequeueJob",
        "ListPendingAgentCommandApprovalsForOperator",
        "GetAgentCommandApprovalForOperator",
        "ExpireAgentCommandApprovalRequest",
        "ListExpiredAgentCommandApprovalsForReaper",
        "ExpireAgentCommandApprovalAndRequeueJob",
        "RequestAgentJobCancellation",
        "AssertAgentJobCancellationAcknowledgement",
        "ResolveAgentCommandApproval",
        "LoadAgentCommandApprovalForDispatch",
        "AssertNoAgentCommandApprovalForDispatch",
        "ConsumeAgentCommandApprovalForDispatch",
        "GetAgentCommandApprovalOperatorCredentialRevocations",
        "RevokeAgentCommandApprovalOperatorCredential",
        "FreezeAgentRunAttemptLlmBudget",
        "ReleaseAgentLlmPreDispatchTokenReservation"
    ];

    private const string LlmDispatchDeadlineTriggerDefinition = """
        CREATE OR ALTER TRIGGER agent.TR_AgentRunAttempts_EnforceLlmDispatchDeadline
        ON agent.AgentRunAttempts
        AFTER UPDATE
        AS
        BEGIN
            SET NOCOUNT ON;

            IF EXISTS
            (
                SELECT 1
                FROM inserted AS i
                INNER JOIN deleted AS d ON d.RunAttemptId = i.RunAttemptId
                WHERE i.AuthorizedLlmDispatches > d.AuthorizedLlmDispatches
                  AND i.DeadlineAt <= SYSUTCDATETIME()
            )
                THROW 51045, 'Cannot authorize an LLM dispatch after the durable run-attempt deadline.', 1;
        END;
        """;


    private const string LlmDispatchReleasedAccountingTriggerDefinition = """
        CREATE OR ALTER TRIGGER agent.TR_AgentLlmDispatchAttempts_GuardReleasedAccounting
        ON agent.AgentLlmDispatchAttempts
        AFTER INSERT, UPDATE
        AS
        BEGIN
            SET NOCOUNT ON;
        
            /* Released rows are append-only accounting tombstones. Even a no-op UPDATE is rejected. */
            IF EXISTS
            (
                SELECT 1
                FROM deleted AS d
                INNER JOIN inserted AS i
                    ON i.OperationId = d.OperationId AND i.DispatchNo = d.DispatchNo
                WHERE d.TokenAccountingState = 2
            )
                THROW 51350, 'Released LLM token reservations are immutable.', 1;
        
            /* A release is valid only as a Held-to-Released transition on an existing dispatch. */
            IF EXISTS
            (
                SELECT 1
                FROM inserted AS i
                LEFT JOIN deleted AS d
                    ON d.OperationId = i.OperationId AND d.DispatchNo = i.DispatchNo
                WHERE i.TokenAccountingState = 2
                  AND (d.OperationId IS NULL OR d.TokenAccountingState <> 0)
            )
                THROW 51351, 'LLM token reservations may only transition from Held to Released.', 1;
        
            IF EXISTS
            (
                SELECT 1
                FROM inserted AS i
                INNER JOIN deleted AS d
                    ON d.OperationId = i.OperationId AND d.DispatchNo = i.DispatchNo
                WHERE i.TokenAccountingState = 2 AND d.TokenAccountingState = 0
            )
            BEGIN
                IF COALESCE(IS_ROLEMEMBER(N'coding_agent_llm_token_reservation_operator'), 0) <> 1
                   AND COALESCE(IS_ROLEMEMBER(N'db_owner'), 0) <> 1
                   AND COALESCE(IS_SRVROLEMEMBER(N'sysadmin'), 0) <> 1
                    THROW 51352, 'The current identity is not authorized to release LLM token reservations.', 1;
        
                /* The operator may change only the accounting state; every approved fact stays frozen. */
                IF UPDATE(OperationId) OR UPDATE(DispatchNo) OR UPDATE(Status) OR UPDATE(ModelId) OR
                   UPDATE(RouteFingerprint) OR UPDATE(StructuredOutput) OR UPDATE(RequestHash) OR
                   UPDATE(LlmTokenAccountingVersion) OR UPDATE(ReservedInputTokens) OR
                   UPDATE(ReservedOutputTokens) OR UPDATE(ReservedTotalTokens) OR UPDATE(InputTokens) OR
                   UPDATE(OutputTokens) OR UPDATE(TotalTokens) OR UPDATE(TokenUsageSettledAt) OR
                   UPDATE(RawResponse) OR UPDATE(RawResponseHash) OR UPDATE(FailureClass) OR
                   UPDATE(ErrorCode) OR UPDATE(LastLeaseOwner) OR UPDATE(LastFencingToken) OR
                   UPDATE(AuthorizedAt) OR UPDATE(ObservedAt) OR UPDATE(CompletedAt)
                    THROW 51353, 'A release transition may change only TokenAccountingState.', 1;
            END;
        END;
        """;

    private const string LlmOperationReleasedAccountingTriggerDefinition = """
        CREATE OR ALTER TRIGGER agent.TR_AgentLlmOperations_GuardReleasedReservationEvidence
        ON agent.AgentLlmOperations
        AFTER UPDATE
        AS
        BEGIN
            SET NOCOUNT ON;
        
            IF EXISTS
            (
                SELECT 1
                FROM inserted AS i
                INNER JOIN deleted AS d ON d.OperationId = i.OperationId
                WHERE EXISTS
                (
                    SELECT 1
                    FROM agent.AgentLlmDispatchAttempts AS dispatch
                    WHERE dispatch.OperationId = i.OperationId
                      AND dispatch.TokenAccountingState = 2
                )
            )
                THROW 51354, 'LLM operations with released reservations are immutable.', 1;
        END;
        """;

    private const string LlmTokenReservationRecoveryImmutableTriggerDefinition = """
        CREATE OR ALTER TRIGGER agent.TR_AgentLlmTokenReservationRecoveries_Immutable
        ON agent.AgentLlmTokenReservationRecoveries
        AFTER UPDATE, DELETE
        AS
        BEGIN
            SET NOCOUNT ON;
        
            IF EXISTS (SELECT 1 FROM deleted)
                THROW 51355, 'LLM token reservation recovery evidence is immutable.', 1;
        END;
        """;

    private static readonly TriggerSpecification[] RequiredTriggers =
    [
        new(
            "AgentRunAttempts",
            "TR_AgentRunAttempts_EnforceLlmDispatchDeadline",
            ["UPDATE"],
            LlmDispatchDeadlineTriggerDefinition,
            [
                "AFTER UPDATE",
                "FROM inserted AS i",
                "INNER JOIN deleted AS d ON d.RunAttemptId = i.RunAttemptId",
                "i.AuthorizedLlmDispatches > d.AuthorizedLlmDispatches",
                "i.DeadlineAt <= SYSUTCDATETIME()",
                "THROW 51045"
            ]),
        new(
            "AgentLlmDispatchAttempts",
            "TR_AgentLlmDispatchAttempts_GuardReleasedAccounting",
            ["INSERT", "UPDATE"],
            LlmDispatchReleasedAccountingTriggerDefinition,
            [
                "d.TokenAccountingState = 2",
                "THROW 51350",
                "d.OperationId IS NULL OR d.TokenAccountingState <> 0",
                "THROW 51351",
                "IS_ROLEMEMBER(N'coding_agent_llm_token_reservation_operator')",
                "IS_ROLEMEMBER(N'db_owner')",
                "IS_SRVROLEMEMBER(N'sysadmin')",
                "THROW 51352",
                "IF UPDATE(OperationId) OR UPDATE(DispatchNo) OR UPDATE(Status)",
                "THROW 51353"
            ]),
        new(
            "AgentLlmOperations",
            "TR_AgentLlmOperations_GuardReleasedReservationEvidence",
            ["UPDATE"],
            LlmOperationReleasedAccountingTriggerDefinition,
            [
                "dispatch.TokenAccountingState = 2",
                "THROW 51354"
            ]),
        new(
            "AgentLlmTokenReservationRecoveries",
            "TR_AgentLlmTokenReservationRecoveries_Immutable",
            ["UPDATE", "DELETE"],
            LlmTokenReservationRecoveryImmutableTriggerDefinition,
            [
                "IF EXISTS (SELECT 1 FROM deleted)",
                "THROW 51355"
            ])
    ];

    private static readonly IReadOnlyDictionary<string, string[]> RequiredProcedureDefinitionFragments =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["SubmitAgentJobDecision"] =
            [
                "SET XACT_ABORT ON",
                "@TenantIdSha256 char(64)",
                "@PrincipalIdSha256 char(64)",
                "@DecisionIdempotencyKeyHash char(64)",
                "@DecisionIdempotencyRequestHash char(64)",
                "@DecisionRetryGeneration int = NULL",
                "@DecisionOperationId uniqueidentifier = NULL",
                "THROW 51311",
                "FROM agent.AgentJobDecisionIdempotencyLedger WITH " +
                    "(UPDLOCK, HOLDLOCK, INDEX(PK_AgentJobDecisionIdempotencyLedger))",
                "WHERE DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash",
                "@ExistingRequestHash = DecisionIdempotencyRequestHash",
                "@ExistingJobId = @JobId",
                "@ExistingTenantIdSha256 = @TenantIdSha256",
                "@ExistingPrincipalIdSha256 = @PrincipalIdSha256",
                "@ExistingRequestHash = @DecisionIdempotencyRequestHash",
                "FROM agent.AgentJobs WITH (UPDLOCK, HOLDLOCK, ROWLOCK)",
                "WHERE JobId = @JobId",
                "AND TenantIdSha256 = @TenantIdSha256",
                "AND PrincipalIdSha256 = @PrincipalIdSha256",
                "@CurrentStatus <> @AwaitingApprovalStatus",
                "FROM agent.AgentJobDecisionIdempotencyLedger WITH " +
                    "(UPDLOCK, HOLDLOCK, INDEX(UX_AgentJobDecisionIdempotencyLedger_JobGeneration))",
                "FROM OPENJSON(@CurrentPayload, N'$.result.approval.decisionIdempotencyHistory')",
                "@LedgerCount <> @LatestRetryGeneration + 1",
                "@LatestDecisionOperationId IS NULL",
                "@Status NOT IN (@ApprovalIntegratingStatus, @RejectingStatus)",
                "@DecisionRetryGeneration <> @LedgerCount",
                "FROM OPENJSON(@Payload, N'$.result.approval.decisionIdempotencyHistory')",
                "WHERE RetryGeneration = @DecisionRetryGeneration",
                "AND DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash",
                "AND DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash",
                "AND DecisionOperationId = @DecisionOperationId",
                "THROW 51312",
                "UPDATE agent.AgentJobs",
                "DecisionIdempotencyKeyHash = @DecisionIdempotencyKeyHash",
                "DecisionIdempotencyRequestHash = @DecisionIdempotencyRequestHash",
                "AND Status = @AwaitingApprovalStatus",
                "@LedgerCount = 0 AND",
                "@LedgerCount > 0 AND",
                "THROW 51313",
                "INSERT INTO agent.AgentJobDecisionIdempotencyLedger",
                "DecisionIdempotencyRequestHash, RetryGeneration, DecisionOperationId, CreatedAt",
                "@DecisionIdempotencyRequestHash, @DecisionRetryGeneration, @DecisionOperationId, @Now",
                "SELECT @Disposition AS Disposition",
                "SELECT CAST(2 AS int) AS Disposition",
                "SELECT CAST(3 AS int) AS Disposition",
                "SELECT CAST(0 AS int) AS Disposition",
                "IF XACT_STATE() <> 0",
                "ROLLBACK TRANSACTION"
            ],
            ["ReleaseAgentLlmPreDispatchTokenReservation"] =
            [
                "SET XACT_ABORT ON",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "@HandlerVersion nvarchar(256)",
                "@OperationInputHash varchar(128)",
                "@RequestHash varchar(128)",
                "@FailureClass nvarchar(256)",
                "@ErrorCode nvarchar(512)",
                "@ApprovalEvidenceSha256 varchar(128)",
                "@ChangeTicketSha256 varchar(128)",
                "@ActorSha256 varchar(128)",
                "@RecoveryId = '00000000-0000-0000-0000-000000000000'",
                "@RecoveryContractVersion <> 1",
                "@HandlerVersion COLLATE Latin1_General_100_BIN2 <> N'semantic-kernel-json/v10'",
                "THROW 51357",
                "THROW 51359",
                "@ApprovalExpiresAt > DATEADD(SECOND, 86400, @ApprovalIssuedAt)",
                "FROM agent.AgentRunAttempts WITH (UPDLOCK, HOLDLOCK)",
                "WHERE RecoveryId = @RecoveryId",
                "THROW 51362",
                "WHERE OperationId = @OperationId AND DispatchNo = @DispatchNo",
                "THROW 51363",
                "@RunStatus = 0",
                "@RunFencingToken <> @ExpectedRunAttemptFencingToken",
                "@CurrentRunReservedInput <> @RunReservedInputTokensBefore",
                "FROM agent.AgentLlmOperations WITH (UPDLOCK, HOLDLOCK)",
                "@OperationStatus IS NULL OR @OperationStatus <> 4",
                "@OperationHandlerVersion IS NULL",
                "@PersistedOperationInputHash COLLATE Latin1_General_100_BIN2 <> @OperationInputHash",
                "@OperationHandlerVersion COLLATE Latin1_General_100_BIN2 <> @HandlerVersion",
                "FROM agent.AgentLlmDispatchAttempts WITH (UPDLOCK, HOLDLOCK)",
                "@DispatchStatus <> 4",
                "@DispatchAccountingVersion IS NULL OR @DispatchAccountingVersion <> 1",
                "@DispatchAccountingState <> 0",
                "@DispatchRequestHash COLLATE Latin1_General_100_BIN2 <> @RequestHash",
                "@DispatchRawResponse IS NOT NULL",
                "SET @Now = SYSUTCDATETIME()",
                "@ApprovalIssuedAt > @Now OR @Now >= @ApprovalExpiresAt",
                "SET ReservedLlmInputTokens = @RunReservedInputTokensAfter",
                "SET TokenAccountingState = 2",
                "INSERT agent.AgentLlmTokenReservationRecoveries",
                "SELECT CAST(1 AS bit) AS WasApplied",
                "IF XACT_STATE() <> 0 ROLLBACK TRANSACTION"
            ],
            ["FreezeAgentRunAttemptLlmBudget"] =
            [
                "@MaxLlmInputTokens bigint",
                "@MaxLlmOutputTokens bigint",
                "@MaxLlmTotalTokens bigint",
                "@MaxLlmDispatches <= 0",
                "@MaxLlmInputTokens <= 0",
                "@MaxLlmOutputTokens <= 0",
                "@MaxLlmTotalTokens <= 0",
                "@MaxLlmTotalTokens - @MaxLlmInputTokens > @MaxLlmOutputTokens",
                "THROW 51049",
                "SET LlmTokenAccountingVersion = 1",
                "MaxLlmDispatches = @MaxLlmDispatches",
                "MaxLlmInputTokens = @MaxLlmInputTokens",
                "MaxLlmOutputTokens = @MaxLlmOutputTokens",
                "MaxLlmTotalTokens = @MaxLlmTotalTokens",
                "j.LeaseOwner = @LeaseOwner",
                "j.FencingToken = @FencingToken",
                "r.LlmTokenAccountingVersion = 0",
                "r.MaxLlmDispatches = 0",
                "r.AuthorizedLlmDispatches = 0",
                "r.MaxLlmInputTokens = 0 AND r.MaxLlmOutputTokens = 0 AND r.MaxLlmTotalTokens = 0",
                "r.ReservedLlmInputTokens = 0 AND r.ReservedLlmOutputTokens = 0 AND r.ReservedLlmTotalTokens = 0",
                "r.ConsumedLlmInputTokens = 0 AND r.ConsumedLlmOutputTokens = 0 AND r.ConsumedLlmTotalTokens = 0",
                "NOT EXISTS",
                "FROM agent.AgentLlmOperations AS o",
                "INNER JOIN agent.AgentLlmDispatchAttempts AS d",
                "THROW 51047"
            ],
            ["CreateAgentCommandApprovalRequest"] =
            [
                "@ProjectScopeSchemaVersion smallint",
                "@ProjectScopeSha256 varchar(128)",
                "@ProjectScopeSchemaVersion <> 1",
                "DATALENGTH(@ProjectScopeSha256) <> 64",
                "ProjectScopeSchemaVersion, ProjectScopeSha256",
                "@ProjectScopeSchemaVersion, @ProjectScopeSha256"
            ],
            ["SuspendAgentJobForCommandApproval"] =
            [
                "@ProjectScopeSchemaVersion smallint",
                "@ProjectScopeSha256 varchar(128)",
                "EXEC agent.CreateAgentCommandApprovalRequest",
                "@ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion",
                "@ProjectScopeSha256 = @ProjectScopeSha256",
                "approval.ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion",
                "approval.ProjectScopeSha256 = @ProjectScopeSha256",
                "@ApprovalId uniqueidentifier",
                "@OperationId uniqueidentifier",
                "DECLARE @RequestedAt datetimeoffset(7)",
                "DECLARE @ExpiresAt datetimeoffset(7)",
                "DECLARE @IdempotentReplay bit",
                "@ApprovalId AS ApprovalId",
                "@OperationId AS OperationId",
                "@RequestedAt AS RequestedAt",
                "@ExpiresAt AS ExpiresAt",
                "@IdempotentReplay AS IdempotentReplay"
            ],
            ["DecideAgentCommandApprovalRequest"] =
            [
                "@ProjectScopeSchemaVersion smallint",
                "@ProjectScopeSha256 varchar(128)",
                "@DecisionAuthorizationSha256 varchar(128)",
                "DecisionAuthorizationSha256",
                "ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion",
                "ProjectScopeSha256 = @ProjectScopeSha256",
                "DecisionAuthorizationSha256 = @DecisionAuthorizationSha256"
            ],
            ["DecideAgentCommandApprovalAndRequeueJob"] =
            [
                "SET XACT_ABORT ON",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "@ProjectScopeSchemaVersion smallint",
                "@ProjectScopeSha256 varchar(128)",
                "@AuthorizationContractVersion smallint",
                "@AuthorizationRole tinyint",
                "@DecisionAuthorizationSha256 varchar(128)",
                "@AuthorizationContractVersion <> 1",
                "@AuthorizationRole NOT IN (1, 2, 3)",
                "@DecisionStatus = 1 AND @AuthorizationRole <> 3",
                "@DecisionStatus = 2 AND @AuthorizationRole NOT IN (2, 3)",
                "'command-approval-operator-authorization/v1'",
                "CHAR(0) + CONVERT(varchar(3), @AuthorizationRole)",
                "CHAR(0) + @ProjectScopeSha256",
                "@DecisionAuthorizationSha256 <> @ExpectedAuthorizationSha256",
                "EXEC agent.DecideAgentCommandApprovalRequest",
                "@ProjectScopeSchemaVersion = @ProjectScopeSchemaVersion",
                "@ProjectScopeSha256 = @ProjectScopeSha256",
                "@DecisionAuthorizationSha256 = @DecisionAuthorizationSha256",
                "INSERT agent.AgentJobEvents",
                "UPDATE agent.AgentJobs",
                "JSON_VALUE(@JobPayload, N'$.lastEventSequence')",
                "THROW 51216",
                "THROW 51217",
                "THROW 51218"
            ],
            ["ExpireAgentCommandApprovalAndRequeueJob"] =
            [
                "SET XACT_ABORT ON",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "EXEC agent.ExpireAgentCommandApprovalRequest",
                "INSERT agent.AgentJobEvents",
                "UPDATE agent.AgentJobs",
                "N'job.command-approval-expired'",
                "JSON_VALUE(@JobPayload, N'$.lastEventSequence')",
                "THROW 51225",
                "THROW 51226",
                "THROW 51227"
            ],
            ["RequestAgentJobCancellation"] =
            [
                "SET XACT_ABORT ON",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "N'job.cancellation-requested'",
                "INSERT agent.AgentJobCancellationRequests",
                "HASHBYTES('SHA2_256'",
                "AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)",
                "@TenantIdSha256 char(64)",
                "@PrincipalIdSha256 char(64)",
                "@IdempotencyKeySha256 char(64) = NULL",
                "@RequestSha256 char(64) = NULL",
                "job.TenantIdSha256 = @TenantIdSha256",
                "job.PrincipalIdSha256 = @PrincipalIdSha256",
                "AgentJobCancellationIdempotency AS ledger WITH (UPDLOCK, HOLDLOCK)",
                "INSERT agent.AgentJobCancellationIdempotency",
                "DECLARE @ResultAccepted bit",
                "DECLARE @ResultDisposition tinyint",
                "DECLARE @ResultRequestId uniqueidentifier",
                "DECLARE @ResultJobStatus tinyint",
                "DECLARE @ResultJobUpdatedAt datetimeoffset(7)",
                "@ResultAccepted AS Accepted",
                "@ResultDisposition AS Disposition",
                "@ResultRequestId AS RequestId",
                "@ResultJobStatus AS JobStatus",
                "@ResultJobUpdatedAt AS JobUpdatedAt",
                "THROW 51280",
                "THROW 51281",
                "N'approval.job-cancelled'",
                "N'job.cancelled'",
                "@ExactCancelledFinalizationEventCount",
                "N'$.result.status'",
                "N'job.run-finalization-started'",
                "N'job.run-finalization-recovery-scheduled'",
                "INSERT agent.AgentCommandApprovalEvents",
                "INSERT agent.AgentJobEvents",
                "UPDATE agent.AgentJobs",
                "THROW 51270",
                "THROW 51271",
                "THROW 51272",
                "THROW 51273",
                "THROW 51274",
                "THROW 51277",
                "THROW 51278",
                "THROW 51279",
                "@JobStatus IN (6, 7)",
                "N'$.result.approval.decisionOperationId'",
                "@JobStatus IN (3, 4)",
                "@JobStatus = 5 AND @JobCancellationRequested = 0",
                "ORDER BY event.Sequence DESC",
                "@TerminalEventCreatedAt < @TerminalCompletedAt",
                "N'approval.rejected'",
                "N'job.run-attempt-reconciled'"
            ],
            ["AssertAgentJobCancellationAcknowledgement"] =
            [
                "SET XACT_ABORT ON",
                "@@TRANCOUNT = 0",
                "AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)",
                "AgentJobCancellationRequests WITH (UPDLOCK, HOLDLOCK)",
                "AgentJobEvents WITH (UPDLOCK, HOLDLOCK)",
                "N'job.cancellation-requested'",
                "HASHBYTES('SHA2_256'",
                "@CancellationRequestFromStatus <> 1",
                "@CancellationRequestLeaseOwner",
                "@CancellationRequestFencingToken",
                "@TerminalEventCreatedAt < @CancellationRequestRequestedAt",
                "SELECT CAST(0 AS bit) AS CanAcknowledge",
                "SELECT CAST(1 AS bit) AS CanAcknowledge",
                "THROW 51274",
                "THROW 51275",
                "THROW 51276"
            ],
            ["ListExpiredAgentCommandApprovalsForReaper"] =
            [
                "@AfterExpiresAt datetimeoffset(7)",
                "@AfterApprovalId uniqueidentifier",
                "@PageSize int = 100",
                "@PageSize < 1",
                "@PageSize > 500",
                "@AfterExpiresAt IS NULL AND @AfterApprovalId IS NOT NULL",
                "@AfterExpiresAt IS NOT NULL AND @AfterApprovalId IS NULL",
                "SELECT TOP (@PageSize)",
                "approval.Status = 0",
                "approval.ExpiresAt <= @Now",
                "job.Status = 2",
                "operation.Status = 0",
                "operation.DispatchCount = 0",
                "approval.ExpiresAt > @AfterExpiresAt",
                "approval.ExpiresAt = @AfterExpiresAt",
                "approval.ApprovalId > @AfterApprovalId",
                "ORDER BY approval.ExpiresAt, approval.ApprovalId"
            ],
            ["ListPendingAgentCommandApprovalsForOperator"] =
            [
                "@ProjectScopeSha256 varchar(128)",
                "DATALENGTH(@ProjectScopeSha256) <> 64",
                "approval.ProjectScopeSha256 = @ProjectScopeSha256",
                "@AfterRequestedAt datetimeoffset(7)",
                "@AfterApprovalId uniqueidentifier",
                "@PageSize int = 50",
                "@PageSize < 1",
                "@PageSize > 100",
                "@AfterRequestedAt IS NULL AND @AfterApprovalId IS NOT NULL",
                "@AfterRequestedAt IS NOT NULL AND @AfterApprovalId IS NULL",
                "SELECT TOP (@PageSize + 1)",
                "approval.Status = 0",
                "approval.RequestedAt > @AfterRequestedAt",
                "approval.RequestedAt = @AfterRequestedAt",
                "approval.ApprovalId > @AfterApprovalId",
                "ORDER BY approval.RequestedAt, approval.ApprovalId",
                "AS IsExpired"
            ],
            ["ExpireAgentCommandApprovalRequest"] =
            [
                "SET XACT_ABORT ON",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "operation.Status = 0",
                "operation.DispatchCount = 0",
                "AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)",
                "@CurrentStatus <> @ExpectedStatus OR @CurrentUpdatedAt <> @ExpectedUpdatedAt",
                "@Now < @CurrentExpiresAt",
                "UPDATE agent.AgentCommandApprovalRequests",
                "AND ExpiresAt <= @Now",
                "@NextApprovalSequence <> 2",
                "INSERT agent.AgentCommandApprovalEvents",
                "N'Expired', @ExpectedStatus, 3, N'approval.expired', N'system'",
                "THROW 51220",
                "THROW 51221",
                "THROW 51222",
                "THROW 51223",
                "THROW 51224"
            ],
            ["ResolveAgentCommandApproval"] =
            [
                "SET XACT_ABORT ON",
                "BEGIN TRANSACTION",
                "AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)",
                "AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)",
                "job.LeaseOwner = @LeaseOwner",
                "job.FencingToken = @FencingToken",
                "job.LeaseExpiresAt > @Now",
                "operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'",
                "@OperationStatus = 0 AND @OperationDispatchCount = 0",
                "@OperationStatus BETWEEN 1 AND 5 AND @OperationDispatchCount = 1",
                "INSERT @Result",
                "AgentCommandApprovalRequests AS approval WITH",
                "INDEX(UQ_AgentCommandApprovalRequests_Operation)",
                "approval.Status IN (0, 1) AND approval.ExpiresAt <= @Now",
                "PersistedStatus = 4",
                "ApprovalSequence = 3",
                "EventType COLLATE Latin1_General_100_BIN2 = N'Consumed'",
                "OperationSequence = 2",
                "EventType COLLATE Latin1_General_100_BIN2 = N'Dispatched'",
                "@ConsumedLeaseOwner <> @DispatchLeaseOwner",
                "@ConsumedFencingToken <> @DispatchFencingToken",
                "THROW 51247",
                "THROW 51248",
                "THROW 51249"
            ],
            ["LoadAgentCommandApprovalForDispatch"] =
            [
                "@@TRANCOUNT = 0",
                "THROW 51240",
                "THROW 51241",
                "AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)",
                "AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)",
                "job.LeaseOwner = @LeaseOwner",
                "job.FencingToken = @FencingToken",
                "job.LeaseExpiresAt > @Now",
                "operation.Status = 0",
                "operation.DispatchCount = 0",
                "operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'",
                "THROW 51242",
                "CommandFingerprintSchemaVersion, CommandFingerprintSha256",
                "ExecutionEnvironmentSchemaVersion, ExecutionEnvironmentSha256",
                "ToolArtifactSchemaVersion, ToolArtifactSha256",
                "AgentCommandApprovalRequests WITH",
                "INDEX(UQ_AgentCommandApprovalRequests_Operation)"
            ],
            ["AssertNoAgentCommandApprovalForDispatch"] =
            [
                "@@TRANCOUNT = 0",
                "THROW 51243",
                "THROW 51244",
                "AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)",
                "AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)",
                "job.LeaseOwner = @LeaseOwner",
                "job.FencingToken = @FencingToken",
                "job.LeaseExpiresAt > @Now",
                "operation.Status = 0",
                "operation.DispatchCount = 0",
                "operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'",
                "THROW 51245",
                "IF EXISTS",
                "AgentCommandApprovalRequests WITH",
                "INDEX(UQ_AgentCommandApprovalRequests_Operation)",
                "WHERE OperationId = @OperationId",
                "THROW 51246"
            ],
            ["ConsumeAgentCommandApprovalForDispatch"] =
            [
                "@@TRANCOUNT = 0",
                "THROW 51230",
                "THROW 51231",
                "AgentJobs AS job WITH (UPDLOCK, HOLDLOCK)",
                "AgentActionOperations AS operation WITH (UPDLOCK, HOLDLOCK)",
                "job.LeaseOwner = @LeaseOwner",
                "job.FencingToken = @FencingToken",
                "job.LeaseExpiresAt > @Now",
                "operation.Status = 0",
                "operation.DispatchCount = 0",
                "operation.ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'",
                "AgentCommandApprovalRequests WITH (UPDLOCK, HOLDLOCK)",
                "@CurrentStatus <> @ExpectedStatus OR @CurrentUpdatedAt <> @ExpectedUpdatedAt",
                "@Now >= @CurrentExpiresAt",
                "UPDATE agent.AgentCommandApprovalRequests",
                "ConsumedLeaseOwner = @LeaseOwner",
                "ConsumedFencingToken = @FencingToken",
                "ConsumedDispatchCount = 1",
                "@NextApprovalSequence <> 3",
                "INSERT agent.AgentCommandApprovalEvents",
                "N'Consumed', @ExpectedStatus, 4, N'approval.consumed', @DecisionActor",
                "THROW 51232",
                "THROW 51233",
                "THROW 51234",
                "THROW 51235"
            ],
            ["GetAgentCommandApprovalOperatorCredentialRevocations"] =
            [
                "@CredentialIdsJson nvarchar(max)",
                "ISJSON(@CredentialIdsJson)",
                "OPENJSON(@CredentialIdsJson)",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "WITH (HOLDLOCK)",
                "RequestedCredentialCount",
                "RevokedCredentialCount",
                "HighWatermark",
                "TODATETIMEOFFSET",
                "ORDER BY revocation.RevocationSequence"
            ],
            ["RevokeAgentCommandApprovalOperatorCredential"] =
            [
                "@CredentialIdSha256 varchar(128)",
                "@ReasonCode varchar(128)",
                "@RevokedByActorSha256 varchar(128)",
                "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE",
                "WITH (UPDLOCK, HOLDLOCK)",
                "INSERT agent.AgentCommandApprovalOperatorCredentialRevocations",
                "(CredentialIdSha256, ReasonCode, RevokedByActorSha256)",
                "SCOPE_IDENTITY",
                "SELECT @RevokedAtUtc = RevokedAtUtc",
                "TODATETIMEOFFSET(@RevokedAtUtc, '+00:00') AS RevokedAtUtc",
                "AlreadyRevoked",
                "THROW 51302"
            ],
            ["GetAgentCommandApprovalForOperator"] =
            [
                "@ApprovalId uniqueidentifier",
                "@ProjectScopeSha256 varchar(128)",
                "@ApprovalId IS NULL",
                "DATALENGTH(@ProjectScopeSha256) <> 64",
                "approval.ProjectScopeSchemaVersion",
                "approval.ProjectScopeSha256",
                "approval.DecisionAuthorizationSha256",
                "approval.ApprovalId",
                "approval.JobId",
                "approval.RunId",
                "approval.RunAttemptId",
                "approval.NodeExecutionId",
                "approval.OperationId",
                "approval.RequestSchemaVersion",
                "approval.CommandFingerprintSchemaVersion",
                "approval.CommandFingerprintSha256",
                "approval.WorkspaceFingerprintSchemaVersion",
                "approval.WorkspaceFingerprintSha256",
                "approval.HardPolicySchemaVersion",
                "approval.HardPolicySha256",
                "approval.AuthorizationPolicySchemaVersion",
                "approval.AuthorizationPolicySha256",
                "approval.ExecutionEnvironmentSchemaVersion",
                "approval.ExecutionEnvironmentSha256",
                "approval.TargetEnvironmentSchemaVersion",
                "approval.TargetEnvironmentSha256",
                "approval.ToolArtifactSchemaVersion",
                "approval.ToolArtifactSha256",
                "approval.OperationInputHash",
                "approval.UpdatedAt",
                "INNER JOIN agent.AgentJobs AS job",
                "ON job.JobId = approval.JobId",
                "job.Status AS JobStatus",
                "WHERE approval.ApprovalId = @ApprovalId",
                "approval.ProjectScopeSha256 = @ProjectScopeSha256"
            ]
        };
    private static readonly IReadOnlyDictionary<string, string[]> ForbiddenProcedureDefinitionFragments =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["GetAgentCommandApprovalForOperator"] =
            [
                "Payload",
                "ConsumedLeaseOwner"
            ],
            ["ListExpiredAgentCommandApprovalsForReaper"] =
            [
                "Payload",
                "CommandFingerprintSha256",
                "WorkspaceFingerprintSha256",
                "DecisionTicketHash",
                "DecisionIdempotencyKeyHash",
                "ConsumedLeaseOwner"
            ]
        };

    private static readonly ColumnSpecification[] RequiredColumns =
    [
        new("AgentJobs", "DecisionIdempotencyKeyHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentJobs", "DecisionIdempotencyRequestHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "DecisionIdempotencyKeyHash", "char", 64, 0, false, false,
            "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentJobDecisionIdempotencyLedger", "TenantIdSha256", "char", 64, 0, false, false,
            "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "PrincipalIdSha256", "char", 64, 0, false, false,
            "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "DecisionIdempotencyRequestHash", "char", 64, 0, false, false,
            "Latin1_General_100_BIN2"),
        new("AgentJobDecisionIdempotencyLedger", "RetryGeneration", "int", 4, 0, false),
        new("AgentJobDecisionIdempotencyLedger", "DecisionOperationId", "uniqueidentifier", 16, 0, true),
        new("AgentJobDecisionIdempotencyLedger", "CreatedAt", "datetimeoffset", 10, 7, false),

        new("AgentRunAttempts", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentRunAttempts", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentRunAttempts", "AttemptNo", "int", 4, 0, false),
        new("AgentRunAttempts", "RunId", "uniqueidentifier", 16, 0, false),
        new("AgentRunAttempts", "InputHash", "char", 64, 0, false),
        new("AgentRunAttempts", "JournalMode", "tinyint", 1, 0, false),
        new("AgentRunAttempts", "Status", "tinyint", 1, 0, false),
        new("AgentRunAttempts", "FinalizationTargetStatus", "tinyint", 1, 0, true),
        new("AgentRunAttempts", "FinalizationStartedAt", "datetimeoffset", 10, 7, true),
        new("AgentRunAttempts", "OrchestratorVersion", "nvarchar", 128, 0, false),
        new("AgentRunAttempts", "MinimumWorkerVersion", "nvarchar", 128, 0, false),
        new("AgentRunAttempts", "WorkerVersion", "nvarchar", 128, 0, false),
        new("AgentRunAttempts", "JournalSchemaVersion", "smallint", 2, 0, false),
        new("AgentRunAttempts", "WriterArtifactSchemaVersion", "smallint", 2, 0, true),
        new("AgentRunAttempts", "WriterArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentRunAttempts", "LeaseOwner", "nvarchar", 400, 0, true),
        new("AgentRunAttempts", "LeaseExpiresAt", "datetimeoffset", 10, 7, true),
        new("AgentRunAttempts", "FencingToken", "bigint", 8, 0, false),
        new("AgentRunAttempts", "MaxLlmDispatches", "int", 4, 0, false),
        new("AgentRunAttempts", "AuthorizedLlmDispatches", "int", 4, 0, false),
        new("AgentRunAttempts", "LlmTokenAccountingVersion", "smallint", 2, 0, false),
        new("AgentRunAttempts", "MaxLlmInputTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "MaxLlmOutputTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "MaxLlmTotalTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "ReservedLlmInputTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "ReservedLlmOutputTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "ReservedLlmTotalTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "ConsumedLlmInputTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "ConsumedLlmOutputTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "ConsumedLlmTotalTokens", "bigint", 8, 0, false),
        new("AgentRunAttempts", "StartedAt", "datetimeoffset", 10, 7, false),
        new("AgentRunAttempts", "DeadlineAt", "datetimeoffset", 10, 7, false),
        new("AgentRunAttempts", "UpdatedAt", "datetimeoffset", 10, 7, false),
        new("AgentRunAttempts", "CompletedAt", "datetimeoffset", 10, 7, true),

        new("AgentWorkspaceCheckpoints", "WorkspaceId", "uniqueidentifier", 16, 0, false),
        new("AgentWorkspaceCheckpoints", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentWorkspaceCheckpoints", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentWorkspaceCheckpoints", "RunId", "uniqueidentifier", 16, 0, false),
        new("AgentWorkspaceCheckpoints", "AttemptNo", "int", 4, 0, false),
        new("AgentWorkspaceCheckpoints", "Generation", "uniqueidentifier", 16, 0, false),
        new("AgentWorkspaceCheckpoints", "CanonicalRoot", "nvarchar", 4096, 0, false),
        new("AgentWorkspaceCheckpoints", "CanonicalSourcePath", "nvarchar", 4096, 0, false),
        new("AgentWorkspaceCheckpoints", "SourceIdentity", "char", 64, 0, false),
        new("AgentWorkspaceCheckpoints", "Kind", "tinyint", 1, 0, false),
        new("AgentWorkspaceCheckpoints", "ProjectRelativePath", "nvarchar", 2048, 0, false),
        new("AgentWorkspaceCheckpoints", "RepositoryRoot", "nvarchar", 4096, 0, true),
        new("AgentWorkspaceCheckpoints", "RepositoryIdentity", "char", 64, 0, true),
        new("AgentWorkspaceCheckpoints", "WorktreeRoot", "nvarchar", 4096, 0, true),
        new("AgentWorkspaceCheckpoints", "TemporaryBranch", "nvarchar", 1024, 0, true),
        new("AgentWorkspaceCheckpoints", "BaseHeadSha", "nvarchar", 256, 0, true),
        new("AgentWorkspaceCheckpoints", "SourceBranch", "nvarchar", 1024, 0, true),
        new("AgentWorkspaceCheckpoints", "SourceStatus", "nvarchar", -1, 0, true),
        new("AgentWorkspaceCheckpoints", "State", "tinyint", 1, 0, false),
        new("AgentWorkspaceCheckpoints", "MarkerHash", "char", 64, 0, true),
        new("AgentWorkspaceCheckpoints", "CleanupMode", "tinyint", 1, 0, true),
        new("AgentWorkspaceCheckpoints", "CleanupBranchHeadObjectId", "nvarchar", 256, 0, true),
        new("AgentWorkspaceCheckpoints", "FailureClass", "nvarchar", 128, 0, true),
        new("AgentWorkspaceCheckpoints", "ErrorCode", "nvarchar", 256, 0, true),
        new("AgentWorkspaceCheckpoints", "LastLeaseOwner", "nvarchar", 400, 0, false),
        new("AgentWorkspaceCheckpoints", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentWorkspaceCheckpoints", "CreatedAt", "datetimeoffset", 10, 7, false),
        new("AgentWorkspaceCheckpoints", "UpdatedAt", "datetimeoffset", 10, 7, false),
        new("AgentWorkspaceCheckpoints", "ActivatedAt", "datetimeoffset", 10, 7, true),
        new("AgentWorkspaceCheckpoints", "CleanupStartedAt", "datetimeoffset", 10, 7, true),
        new("AgentWorkspaceCheckpoints", "CleanedAt", "datetimeoffset", 10, 7, true),
        new("AgentWorkspaceCheckpoints", "ManualRecoveryAt", "datetimeoffset", 10, 7, true),

        new("AgentDeveloperSessionCheckpoints", "SessionId", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionCheckpoints", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionCheckpoints", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionCheckpoints", "RunId", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionCheckpoints", "AttemptNo", "int", 4, 0, false),
        new("AgentDeveloperSessionCheckpoints", "SessionGeneration", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionCheckpoints", "ParentWorkspaceId", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionCheckpoints", "ParentWorkspaceGeneration", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionCheckpoints", "NodeKeyHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "ParentBaselineFingerprint", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "FingerprintSchemaVersion", "smallint", 2, 0, false),
        new("AgentDeveloperSessionCheckpoints", "ToolSessionContractSchemaVersion", "smallint", 2, 0, true),
        new("AgentDeveloperSessionCheckpoints", "ToolSessionProtocolId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "ToolSessionProviderId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "ToolCatalogSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "State", "tinyint", 1, 0, false),
        new("AgentDeveloperSessionCheckpoints", "FailureClass", "nvarchar", 128, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "ErrorCode", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "LastLeaseOwner", "nvarchar", 400, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentDeveloperSessionCheckpoints", "CreatedAt", "datetimeoffset", 10, 7, false),
        new("AgentDeveloperSessionCheckpoints", "UpdatedAt", "datetimeoffset", 10, 7, false),
        new("AgentDeveloperSessionCheckpoints", "MaterializedAt", "datetimeoffset", 10, 7, true),
        new("AgentDeveloperSessionCheckpoints", "CompletedAt", "datetimeoffset", 10, 7, true),
        new("AgentDeveloperSessionCheckpoints", "ManualRecoveryAt", "datetimeoffset", 10, 7, true),
        new("AgentDeveloperSessionCheckpoints", "TerminationCode", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionCheckpoints", "AbortedAt", "datetimeoffset", 10, 7, true),

        new("AgentDeveloperSessionResults", "SessionId", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionResults", "SessionGeneration", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionResults", "SchemaVersion", "smallint", 2, 0, false),
        new("AgentDeveloperSessionResults", "PatchPayload", "nvarchar", -1, 0, false),
        new("AgentDeveloperSessionResults", "PatchHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionResults", "LastLeaseOwner", "nvarchar", 400, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionResults", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentDeveloperSessionResults", "CreatedAt", "datetimeoffset", 10, 7, false),

        new("AgentDeveloperSessionSteps", "SessionId", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionSteps", "SessionGeneration", "uniqueidentifier", 16, 0, false),
        new("AgentDeveloperSessionSteps", "RoundNo", "int", 4, 0, false),
        new("AgentDeveloperSessionSteps", "SchemaVersion", "smallint", 2, 0, false),
        new("AgentDeveloperSessionSteps", "State", "tinyint", 1, 0, false),
        new("AgentDeveloperSessionSteps", "PromptPayload", "nvarchar", -1, 0, false),
        new("AgentDeveloperSessionSteps", "PromptHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionSteps", "ActionType", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionSteps", "ActionPayload", "nvarchar", -1, 0, true),
        new("AgentDeveloperSessionSteps", "ActionHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionSteps", "ObservationPayload", "nvarchar", -1, 0, true),
        new("AgentDeveloperSessionSteps", "ObservationHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionSteps", "ActionCounted", "bit", 1, 0, true),
        new("AgentDeveloperSessionSteps", "LlmCalls", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "ReadFiles", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "Searches", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "Writes", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "Builds", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "Tests", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "TeamMessages", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "RepeatedActionCount", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "NoProgressCount", "int", 4, 0, true),
        new("AgentDeveloperSessionSteps", "DiffInspected", "bit", 1, 0, true),
        new("AgentDeveloperSessionSteps", "HasChanges", "bit", 1, 0, true),
        new("AgentDeveloperSessionSteps", "LastLeaseOwner", "nvarchar", 400, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentDeveloperSessionSteps", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentDeveloperSessionSteps", "CreatedAt", "datetimeoffset", 10, 7, false),
        new("AgentDeveloperSessionSteps", "UpdatedAt", "datetimeoffset", 10, 7, false),
        new("AgentDeveloperSessionSteps", "CompletedAt", "datetimeoffset", 10, 7, true),

        new("AgentSourceIntegrations", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentSourceIntegrations", "SourceId", "uniqueidentifier", 16, 0, false),
        new("AgentSourceIntegrations", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentSourceIntegrations", "RunId", "uniqueidentifier", 16, 0, false),
        new("AgentSourceIntegrations", "AttemptNo", "int", 4, 0, false),
        new("AgentSourceIntegrations", "SourceGeneration", "uniqueidentifier", 16, 0, false),
        new("AgentSourceIntegrations", "PreTreeHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "PostTreeHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "PatchSetHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "CommitRequested", "bit", 1, 0, false),
        new("AgentSourceIntegrations", "BaseCommitSha", "varchar", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "TargetReferenceName", "nvarchar", 2048, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "State", "tinyint", 1, 0, false),
        new("AgentSourceIntegrations", "Revision", "bigint", 8, 0, false),
        new("AgentSourceIntegrations", "LastLeaseOwner", "nvarchar", 400, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentSourceIntegrations", "LastWorkerVersion", "nvarchar", 128, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastOrchestratorVersion", "nvarchar", 128, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastMaxLlmDispatches", "int", 4, 0, false),
        new("AgentSourceIntegrations", "LastExpectedState", "tinyint", 1, 0, true),
        new("AgentSourceIntegrations", "LastTargetState", "tinyint", 1, 0, true),
        new("AgentSourceIntegrations", "LastTransitionLeaseOwner", "nvarchar", 400, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastTransitionFencingToken", "bigint", 8, 0, true),
        new("AgentSourceIntegrations", "LastTransitionWorkerVersion", "nvarchar", 128, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastTransitionOrchestratorVersion", "nvarchar", 128, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastTransitionMaxLlmDispatches", "int", 4, 0, true),
        new("AgentSourceIntegrations", "LastObservedTreeHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastValidationHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastCommitSha", "varchar", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "LastReasonCode", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "PatchAppliedTreeHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "ValidationHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "CommitSha", "varchar", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "RollbackTreeHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "CompletionTreeHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "ManualRecoveryReason", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "ManualRecoveryObservedTreeHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentSourceIntegrations", "CreatedAt", "datetimeoffset", 10, 7, false),
        new("AgentSourceIntegrations", "UpdatedAt", "datetimeoffset", 10, 7, false),

        new("AgentNodeExecutions", "NodeExecutionId", "uniqueidentifier", 16, 0, false),
        new("AgentNodeExecutions", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentNodeExecutions", "NodeKey", "nvarchar", 2048, 0, false),
        new("AgentNodeExecutions", "NodeKeyHash", "char", 64, 0, false),
        new("AgentNodeExecutions", "NodeType", "nvarchar", 200, 0, false),
        new("AgentNodeExecutions", "NodeAttemptNo", "int", 4, 0, false),
        new("AgentNodeExecutions", "Status", "tinyint", 1, 0, false),
        new("AgentNodeExecutions", "InputHash", "char", 64, 0, false),
        new("AgentNodeExecutions", "InputRef", "nvarchar", 2048, 0, true),
        new("AgentNodeExecutions", "OutputHash", "char", 64, 0, true),
        new("AgentNodeExecutions", "OutputRef", "nvarchar", 2048, 0, true),
        new("AgentNodeExecutions", "HandlerVersion", "nvarchar", 128, 0, false),
        new("AgentNodeExecutions", "SchemaVersion", "smallint", 2, 0, false),
        new("AgentNodeExecutions", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentNodeExecutions", "PreparedAt", "datetimeoffset", 10, 7, false),
        new("AgentNodeExecutions", "StartedAt", "datetimeoffset", 10, 7, true),
        new("AgentNodeExecutions", "VerifiedAt", "datetimeoffset", 10, 7, true),
        new("AgentNodeExecutions", "FailedAt", "datetimeoffset", 10, 7, true),

        new("AgentActionOperations", "OperationId", "uniqueidentifier", 16, 0, false),
        new("AgentActionOperations", "NodeExecutionId", "uniqueidentifier", 16, 0, false),
        new("AgentActionOperations", "ActionKey", "nvarchar", 2048, 0, false),
        new("AgentActionOperations", "ActionKeyHash", "char", 64, 0, false),
        new("AgentActionOperations", "ActionType", "nvarchar", 200, 0, false),
        new("AgentActionOperations", "Status", "tinyint", 1, 0, false),
        new("AgentActionOperations", "ReplayClass", "tinyint", 1, 0, false),
        new("AgentActionOperations", "InputHash", "char", 64, 0, false),
        new("AgentActionOperations", "InputRef", "nvarchar", 2048, 0, true),
        new("AgentActionOperations", "DispatchCount", "int", 4, 0, false),
        new("AgentActionOperations", "EventSequence", "int", 4, 0, false),
        new("AgentActionOperations", "ExternalIdentity", "nvarchar", 1024, 0, true),
        new("AgentActionOperations", "OutputHash", "char", 64, 0, true),
        new("AgentActionOperations", "OutputRef", "nvarchar", 2048, 0, true),
        new("AgentActionOperations", "VerificationHash", "char", 64, 0, true),
        new("AgentActionOperations", "VerificationRef", "nvarchar", 2048, 0, true),
        new("AgentActionOperations", "FailureClass", "nvarchar", 128, 0, true),
        new("AgentActionOperations", "RetryDisposition", "nvarchar", 128, 0, true),
        new("AgentActionOperations", "ErrorCode", "nvarchar", 256, 0, true),
        new("AgentActionOperations", "ErrorRef", "nvarchar", 2048, 0, true),
        new("AgentActionOperations", "WorkerVersion", "nvarchar", 128, 0, false),
        new("AgentActionOperations", "HandlerVersion", "nvarchar", 128, 0, false),
        new("AgentActionOperations", "SchemaVersion", "smallint", 2, 0, false),
        new("AgentActionOperations", "ExpectedReceiptSchemaVersion", "smallint", 2, 0, true),
        new("AgentActionOperations", "PreparedWriterArtifactSchemaVersion", "smallint", 2, 0, true),
        new("AgentActionOperations", "PreparedWriterArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "DispatchWriterArtifactSchemaVersion", "smallint", 2, 0, true),
        new("AgentActionOperations", "DispatchWriterArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandExecutionContractSchemaVersion", "smallint", 2, 0, true),
        new("AgentActionOperations", "CommandEnvironmentSchemaVersion", "smallint", 2, 0, true),
        new("AgentActionOperations", "CommandEnvironmentSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandExecutionBackend", "nvarchar", 32, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandEnvironmentDescriptorContractId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandBackendContractId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandLifecycleContractId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandCaptureContractId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandRoutingContractId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandToolContractId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandTargetEnvironmentSchemaVersion", "smallint", 2, 0, true),
        new("AgentActionOperations", "CommandTargetEnvironmentDescriptorContractId", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandTargetEnvironmentSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "CommandToolArtifactSchemaVersion", "smallint", 2, 0, true),
        new("AgentActionOperations", "CommandToolArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionOperations", "LastLeaseOwner", "nvarchar", 400, 0, false),
        new("AgentActionOperations", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentActionOperations", "PreparedAt", "datetimeoffset", 10, 7, false),
        new("AgentActionOperations", "DispatchedAt", "datetimeoffset", 10, 7, true),
        new("AgentActionOperations", "ObservedAt", "datetimeoffset", 10, 7, true),
        new("AgentActionOperations", "VerifiedAt", "datetimeoffset", 10, 7, true),
        new("AgentActionOperations", "FailedAt", "datetimeoffset", 10, 7, true),

        new("AgentJobCancellationRequests", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentJobCancellationRequests", "RequestId", "uniqueidentifier", 16, 0, false),
        new("AgentJobCancellationRequests", "SchemaVersion", "smallint", 2, 0, false),
        new("AgentJobCancellationRequests", "FromStatus", "tinyint", 1, 0, false),
        new("AgentJobCancellationRequests", "ReasonCode", "nvarchar", 256, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentJobCancellationRequests", "Actor", "nvarchar", 512, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentJobCancellationRequests", "RequestedAt", "datetimeoffset", 10, 7, false),
        new("AgentJobCancellationRequests", "JobUpdatedAtBefore", "datetimeoffset", 10, 7, false),
        new("AgentJobCancellationRequests", "LeaseOwner", "nvarchar", 400, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentJobCancellationRequests", "FencingToken", "bigint", 8, 0, false),
        new("AgentJobCancellationRequests", "RequestFingerprintSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),

        new("AgentJobCancellationIdempotency", "IdempotencyKeySha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentJobCancellationIdempotency", "RequestSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentJobCancellationIdempotency", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentJobCancellationIdempotency", "SchemaVersion", "smallint", 2, 0, false),
        new("AgentJobCancellationIdempotency", "InitialDisposition", "tinyint", 1, 0, false),
        new("AgentJobCancellationIdempotency", "CancellationRequestId", "uniqueidentifier", 16, 0, true),
        new("AgentJobCancellationIdempotency", "CreatedAt", "datetimeoffset", 10, 7, false),
        new("AgentJobCancellationIdempotency", "RecordFingerprintSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),

        new("AgentCommandApprovalOperatorCredentialRevocations", "RevocationSequence", "bigint", 8, 0, false, Identity: true),
        new("AgentCommandApprovalOperatorCredentialRevocations", "CredentialIdSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalOperatorCredentialRevocations", "RevokedAtUtc", "datetime2", 8, 7, false),
        new("AgentCommandApprovalOperatorCredentialRevocations", "ReasonCode", "varchar", 128, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalOperatorCredentialRevocations", "RevokedByActorSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),

        new("AgentCommandApprovalRequests", "ApprovalId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalRequests", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalRequests", "RunId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalRequests", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalRequests", "OperationId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalRequests", "NodeExecutionId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalRequests", "Status", "tinyint", 1, 0, false),
        new("AgentCommandApprovalRequests", "ProjectScopeSchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "ProjectScopeSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "RequestSchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "CommandFingerprintSchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "CommandFingerprintSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "WorkspaceFingerprintSchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "WorkspaceFingerprintSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "HardPolicySchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "HardPolicySha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "AuthorizationPolicySchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "AuthorizationPolicySha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "ExecutionEnvironmentSchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "ExecutionEnvironmentSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "TargetEnvironmentSchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "TargetEnvironmentSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "ToolArtifactSchemaVersion", "smallint", 2, 0, false),
        new("AgentCommandApprovalRequests", "ToolArtifactSha256", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "OperationInputHash", "char", 64, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "RequestReasonCode", "nvarchar", 256, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "RequestedAt", "datetimeoffset", 10, 7, false),
        new("AgentCommandApprovalRequests", "ExpiresAt", "datetimeoffset", 10, 7, false),
        new("AgentCommandApprovalRequests", "DecisionAt", "datetimeoffset", 10, 7, true),
        new("AgentCommandApprovalRequests", "DecisionActor", "nvarchar", 512, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "DecisionReasonCode", "nvarchar", 256, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "DecisionTicketHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "DecisionIdempotencyKeyHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "DecisionAuthorizationSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "ConsumedAt", "datetimeoffset", 10, 7, true),
        new("AgentCommandApprovalRequests", "ConsumedLeaseOwner", "nvarchar", 400, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalRequests", "ConsumedFencingToken", "bigint", 8, 0, true),
        new("AgentCommandApprovalRequests", "ConsumedDispatchCount", "int", 4, 0, true),
        new("AgentCommandApprovalRequests", "UpdatedAt", "datetimeoffset", 10, 7, false),

        new("AgentCommandApprovalEvents", "ApprovalEventId", "bigint", 8, 0, false, Identity: true),
        new("AgentCommandApprovalEvents", "ApprovalId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalEvents", "ApprovalSequence", "int", 4, 0, false),
        new("AgentCommandApprovalEvents", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalEvents", "RunId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalEvents", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalEvents", "NodeExecutionId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalEvents", "OperationId", "uniqueidentifier", 16, 0, false),
        new("AgentCommandApprovalEvents", "EventType", "nvarchar", 128, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalEvents", "FromStatus", "tinyint", 1, 0, true),
        new("AgentCommandApprovalEvents", "ToStatus", "tinyint", 1, 0, false),
        new("AgentCommandApprovalEvents", "ReasonCode", "nvarchar", 256, 0, false, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalEvents", "Actor", "nvarchar", 512, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalEvents", "DecisionTicketHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalEvents", "DecisionIdempotencyKeyHash", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalEvents", "LeaseOwner", "nvarchar", 400, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalEvents", "FencingToken", "bigint", 8, 0, true),
        new("AgentCommandApprovalEvents", "WorkerVersion", "nvarchar", 128, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentCommandApprovalEvents", "CreatedAt", "datetimeoffset", 10, 7, false),

        new("AgentActionObservations", "ObservationId", "bigint", 8, 0, false, Identity: true),
        new("AgentActionObservations", "OperationId", "uniqueidentifier", 16, 0, false),
        new("AgentActionObservations", "ObservationSequence", "int", 4, 0, false),
        new("AgentActionObservations", "ObservationType", "nvarchar", 200, 0, false),
        new("AgentActionObservations", "ReceiptSchemaVersion", "smallint", 2, 0, false),
        new("AgentActionObservations", "ReceiptHash", "char", 64, 0, false),
        new("AgentActionObservations", "ReceiptJson", "nvarchar", -1, 0, false),
        new("AgentActionObservations", "LeaseOwner", "nvarchar", 400, 0, false),
        new("AgentActionObservations", "FencingToken", "bigint", 8, 0, false),
        new("AgentActionObservations", "WorkerVersion", "nvarchar", 128, 0, false),
        new("AgentActionObservations", "WriterArtifactSchemaVersion", "smallint", 2, 0, true),
        new("AgentActionObservations", "WriterArtifactSha256", "char", 64, 0, true, false, "Latin1_General_100_BIN2"),
        new("AgentActionObservations", "CapturedAt", "datetimeoffset", 10, 7, false),

        new("AgentLlmOperations", "OperationId", "uniqueidentifier", 16, 0, false),
        new("AgentLlmOperations", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentLlmOperations", "NodeKey", "nvarchar", 800, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmOperations", "NodeKeyHash", "char", 64, 0, false),
        new("AgentLlmOperations", "ActionKey", "nvarchar", 800, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmOperations", "ActionKeyHash", "char", 64, 0, false),
        new("AgentLlmOperations", "InputHash", "char", 64, 0, false),
        new("AgentLlmOperations", "ActionType", "nvarchar", 256, 0, false),
        new("AgentLlmOperations", "HandlerVersion", "nvarchar", 256, 0, false),
        new("AgentLlmOperations", "ResponseContractId", "nvarchar", 512, 0, false),
        new("AgentLlmOperations", "ResponseContractVersion", "int", 4, 0, false),
        new("AgentLlmOperations", "ParserVersion", "nvarchar", 256, 0, false),
        new("AgentLlmOperations", "ValidatorVersion", "nvarchar", 256, 0, false),
        new("AgentLlmOperations", "RouteModelId", "nvarchar", 512, 0, false),
        new("AgentLlmOperations", "RouteFingerprint", "char", 64, 0, false),
        new("AgentLlmOperations", "StructuredOutput", "bit", 1, 0, false),
        new("AgentLlmOperations", "SystemPromptHash", "char", 64, 0, false),
        new("AgentLlmOperations", "UserPromptHash", "char", 64, 0, false),
        new("AgentLlmOperations", "Status", "tinyint", 1, 0, false),
        new("AgentLlmOperations", "AuthorizedDispatches", "int", 4, 0, false),
        new("AgentLlmOperations", "WinnerDispatchNo", "int", 4, 0, true),
        new("AgentLlmOperations", "ParsedResponse", "nvarchar", -1, 0, true),
        new("AgentLlmOperations", "ParsedResponseHash", "char", 64, 0, true),
        new("AgentLlmOperations", "FailureClass", "nvarchar", 256, 0, true),
        new("AgentLlmOperations", "ErrorCode", "nvarchar", 512, 0, true),
        new("AgentLlmOperations", "ManualRecoveryReasonCode", "nvarchar", 512, 0, true),
        new("AgentLlmOperations", "LastLeaseOwner", "nvarchar", 400, 0, false),
        new("AgentLlmOperations", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentLlmOperations", "PreparedAt", "datetimeoffset", 10, 7, false),
        new("AgentLlmOperations", "UpdatedAt", "datetimeoffset", 10, 7, false),
        new("AgentLlmOperations", "VerifiedAt", "datetimeoffset", 10, 7, true),
        new("AgentLlmOperations", "FailedAt", "datetimeoffset", 10, 7, true),
        new("AgentLlmOperations", "ManualRecoveryAt", "datetimeoffset", 10, 7, true),

        new("AgentLlmTokenReservationRecoveries", "RecoveryId", "uniqueidentifier", 16, 0, false),
        new("AgentLlmTokenReservationRecoveries", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentLlmTokenReservationRecoveries", "OperationId", "uniqueidentifier", 16, 0, false),
        new("AgentLlmTokenReservationRecoveries", "DispatchNo", "int", 4, 0, false),
        new("AgentLlmTokenReservationRecoveries", "RecoveryContractVersion", "smallint", 2, 0, false),
        new("AgentLlmTokenReservationRecoveries", "HandlerVersion", "nvarchar", 256, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmTokenReservationRecoveries", "OperationInputHash", "char", 64, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmTokenReservationRecoveries", "RequestHash", "char", 64, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmTokenReservationRecoveries", "ExpectedRunAttemptFencingToken", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "ExpectedDispatchFencingToken", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "ReservedInputTokens", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "ReservedOutputTokens", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "ReservedTotalTokens", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "RunReservedInputTokensBefore", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "RunReservedOutputTokensBefore", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "RunReservedTotalTokensBefore", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "RunReservedInputTokensAfter", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "RunReservedOutputTokensAfter", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "RunReservedTotalTokensAfter", "bigint", 8, 0, false),
        new("AgentLlmTokenReservationRecoveries", "FailureClass", "nvarchar", 256, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmTokenReservationRecoveries", "ErrorCode", "nvarchar", 512, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmTokenReservationRecoveries", "ApprovalEvidenceSha256", "char", 64, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmTokenReservationRecoveries", "ChangeTicketSha256", "char", 64, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmTokenReservationRecoveries", "ActorSha256", "char", 64, 0, false, Collation: "Latin1_General_100_BIN2"),
        new("AgentLlmTokenReservationRecoveries", "ApprovalIssuedAt", "datetimeoffset", 10, 7, false),
        new("AgentLlmTokenReservationRecoveries", "ApprovalExpiresAt", "datetimeoffset", 10, 7, false),
        new("AgentLlmTokenReservationRecoveries", "AppliedAt", "datetimeoffset", 10, 7, false),

        new("AgentLlmDispatchAttempts", "OperationId", "uniqueidentifier", 16, 0, false),
        new("AgentLlmDispatchAttempts", "DispatchNo", "int", 4, 0, false),
        new("AgentLlmDispatchAttempts", "Status", "tinyint", 1, 0, false),
        new("AgentLlmDispatchAttempts", "ModelId", "nvarchar", 512, 0, false),
        new("AgentLlmDispatchAttempts", "RouteFingerprint", "char", 64, 0, false),
        new("AgentLlmDispatchAttempts", "StructuredOutput", "bit", 1, 0, false),
        new("AgentLlmDispatchAttempts", "RequestHash", "char", 64, 0, false),
        new("AgentLlmDispatchAttempts", "LlmTokenAccountingVersion", "smallint", 2, 0, false),
        new("AgentLlmDispatchAttempts", "TokenAccountingState", "tinyint", 1, 0, true),
        new("AgentLlmDispatchAttempts", "ReservedInputTokens", "bigint", 8, 0, true),
        new("AgentLlmDispatchAttempts", "ReservedOutputTokens", "bigint", 8, 0, true),
        new("AgentLlmDispatchAttempts", "ReservedTotalTokens", "bigint", 8, 0, true),
        new("AgentLlmDispatchAttempts", "InputTokens", "bigint", 8, 0, true),
        new("AgentLlmDispatchAttempts", "OutputTokens", "bigint", 8, 0, true),
        new("AgentLlmDispatchAttempts", "TotalTokens", "bigint", 8, 0, true),
        new("AgentLlmDispatchAttempts", "TokenUsageSettledAt", "datetimeoffset", 10, 7, true),
        new("AgentLlmDispatchAttempts", "RawResponse", "nvarchar", -1, 0, true),
        new("AgentLlmDispatchAttempts", "RawResponseHash", "char", 64, 0, true),
        new("AgentLlmDispatchAttempts", "FailureClass", "nvarchar", 256, 0, true),
        new("AgentLlmDispatchAttempts", "ErrorCode", "nvarchar", 512, 0, true),
        new("AgentLlmDispatchAttempts", "LastLeaseOwner", "nvarchar", 400, 0, false),
        new("AgentLlmDispatchAttempts", "LastFencingToken", "bigint", 8, 0, false),
        new("AgentLlmDispatchAttempts", "AuthorizedAt", "datetimeoffset", 10, 7, false),
        new("AgentLlmDispatchAttempts", "ObservedAt", "datetimeoffset", 10, 7, true),
        new("AgentLlmDispatchAttempts", "CompletedAt", "datetimeoffset", 10, 7, true),
        new("AgentActionOperationEvents", "JournalEventId", "bigint", 8, 0, false, true),
        new("AgentActionOperationEvents", "JobId", "uniqueidentifier", 16, 0, false),
        new("AgentActionOperationEvents", "RunAttemptId", "uniqueidentifier", 16, 0, false),
        new("AgentActionOperationEvents", "NodeExecutionId", "uniqueidentifier", 16, 0, false),
        new("AgentActionOperationEvents", "OperationId", "uniqueidentifier", 16, 0, false),
        new("AgentActionOperationEvents", "OperationSequence", "int", 4, 0, false),
        new("AgentActionOperationEvents", "EventType", "nvarchar", 200, 0, false),
        new("AgentActionOperationEvents", "FromStatus", "tinyint", 1, 0, true),
        new("AgentActionOperationEvents", "ToStatus", "tinyint", 1, 0, false),
        new("AgentActionOperationEvents", "PublicSummary", "nvarchar", 2000, 0, true),
        new("AgentActionOperationEvents", "PayloadHash", "char", 64, 0, true),
        new("AgentActionOperationEvents", "PayloadRef", "nvarchar", 2048, 0, true),
        new("AgentActionOperationEvents", "WorkerId", "nvarchar", 400, 0, false),
        new("AgentActionOperationEvents", "WorkerVersion", "nvarchar", 128, 0, false),
        new("AgentActionOperationEvents", "FencingToken", "bigint", 8, 0, false),
        new("AgentActionOperationEvents", "CreatedAt", "datetimeoffset", 10, 7, false)
    ];

    private static readonly IndexSpecification[] RequiredIndexes =
    [
        IndexSpecification.CreateUniqueFiltered(
            "AgentJobs",
            "UX_AgentJobs_DecisionIdempotencyKeyHash",
            ["DecisionIdempotencyKeyHash"],
            ["DecisionIdempotencyRequestHash", "JobId", "TenantIdSha256", "PrincipalIdSha256"],
            "DecisionIdempotencyKeyHash IS NOT NULL"),
        IndexSpecification.CreatePrimaryKey(
            "AgentJobDecisionIdempotencyLedger", "PK_AgentJobDecisionIdempotencyLedger", true,
            "DecisionIdempotencyKeyHash"),
        IndexSpecification.CreateUnique(
            "AgentJobDecisionIdempotencyLedger", "UX_AgentJobDecisionIdempotencyLedger_JobGeneration",
            "JobId", "RetryGeneration"),
        IndexSpecification.CreateUniqueFiltered(
            "AgentJobDecisionIdempotencyLedger",
            "UX_AgentJobDecisionIdempotencyLedger_JobOperation",
            ["JobId", "DecisionOperationId"],
            [],
            "DecisionOperationId IS NOT NULL"),
        IndexSpecification.CreatePrimaryKey("AgentRunAttempts", "PK_AgentRunAttempts", true, "RunAttemptId"),
        IndexSpecification.CreateUnique("AgentRunAttempts", "UQ_AgentRunAttempts_JobAttempt", "JobId", "AttemptNo"),
        IndexSpecification.CreateUnique("AgentRunAttempts", "UQ_AgentRunAttempts_JobRun", "JobId", "RunId"),
        IndexSpecification.CreateUnique(
            "AgentRunAttempts", "UQ_AgentRunAttempts_ExecutionChain", "RunAttemptId", "JobId", "RunId"),
        IndexSpecification.CreatePrimaryKey(
            "AgentWorkspaceCheckpoints", "PK_AgentWorkspaceCheckpoints", true, "WorkspaceId"),
        IndexSpecification.CreateUnique(
            "AgentWorkspaceCheckpoints", "UQ_AgentWorkspaceCheckpoints_RunAttempt", "RunAttemptId"),
        IndexSpecification.CreateIndex(
            "AgentWorkspaceCheckpoints", "IX_AgentWorkspaceCheckpoints_Resume",
            ["JobId", "State", "UpdatedAt"], ["RunAttemptId", "Generation", "LastFencingToken"]),
        IndexSpecification.CreatePrimaryKey(
            "AgentDeveloperSessionCheckpoints", "PK_AgentDeveloperSessionCheckpoints", true, "SessionId"),
        IndexSpecification.CreateUnique(
            "AgentDeveloperSessionCheckpoints", "UQ_AgentDeveloperSessionCheckpoints_Node",
            "RunAttemptId", "NodeKeyHash"),
        IndexSpecification.CreateUnique(
            "AgentDeveloperSessionCheckpoints", "UQ_AgentDeveloperSessionCheckpoints_Generation",
            "SessionId", "SessionGeneration"),
        IndexSpecification.CreateIndex(
            "AgentDeveloperSessionCheckpoints", "IX_AgentDeveloperSessionCheckpoints_Resume",
            ["JobId", "State", "UpdatedAt"],
            ["RunAttemptId", "SessionGeneration", "LastFencingToken"]),
        IndexSpecification.CreatePrimaryKey(
            "AgentDeveloperSessionResults", "PK_AgentDeveloperSessionResults", true, "SessionId"),
        IndexSpecification.CreatePrimaryKey(
            "AgentDeveloperSessionSteps", "PK_AgentDeveloperSessionSteps", true, "SessionId", "RoundNo"),
        IndexSpecification.CreatePrimaryKey(
            "AgentSourceIntegrations", "PK_AgentSourceIntegrations", true, "RunAttemptId", "SourceId"),
        IndexSpecification.CreateIndex(
            "AgentSourceIntegrations", "IX_AgentSourceIntegrations_Resume",
            ["JobId", "State", "UpdatedAt"],
            ["RunAttemptId", "SourceId", "SourceGeneration", "LastFencingToken"]),
        IndexSpecification.CreatePrimaryKey("AgentNodeExecutions", "PK_AgentNodeExecutions", true, "NodeExecutionId"),
        IndexSpecification.CreateUnique("AgentNodeExecutions", "UQ_AgentNodeExecutions_KeyHash", "RunAttemptId", "NodeKeyHash"),
        IndexSpecification.CreateUnique(
            "AgentNodeExecutions", "UQ_AgentNodeExecutions_ExecutionChain", "NodeExecutionId", "RunAttemptId"),
        IndexSpecification.CreatePrimaryKey("AgentActionOperations", "PK_AgentActionOperations", true, "OperationId"),
        IndexSpecification.CreateUnique("AgentActionOperations", "UQ_AgentActionOperations_ActionKey", "NodeExecutionId", "ActionKeyHash"),
        IndexSpecification.CreateUnique(
            "AgentActionOperations", "UQ_AgentActionOperations_ExecutionChain", "OperationId", "NodeExecutionId"),
        IndexSpecification.CreatePrimaryKey(
            "AgentJobCancellationRequests", "PK_AgentJobCancellationRequests", true, "JobId"),
        IndexSpecification.CreateUnique(
            "AgentJobCancellationRequests", "UQ_AgentJobCancellationRequests_RequestId", "RequestId"),
        IndexSpecification.CreatePrimaryKey(
            "AgentJobCancellationIdempotency", "PK_AgentJobCancellationIdempotency", true, "IdempotencyKeySha256"),
        IndexSpecification.CreatePrimaryKey(
            "AgentCommandApprovalOperatorCredentialRevocations",
            "PK_AgentCommandApprovalOperatorCredentialRevocations",
            true,
            "RevocationSequence"),
        IndexSpecification.CreateUnique(
            "AgentCommandApprovalOperatorCredentialRevocations",
            "UQ_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256",
            "CredentialIdSha256"),
        IndexSpecification.CreatePrimaryKey(
            "AgentCommandApprovalRequests", "PK_AgentCommandApprovalRequests", true, "ApprovalId"),
        IndexSpecification.CreateUnique(
            "AgentCommandApprovalRequests", "UQ_AgentCommandApprovalRequests_Operation", "OperationId"),
        IndexSpecification.CreateUnique(
            "AgentCommandApprovalRequests", "UQ_AgentCommandApprovalRequests_EventScope",
            "ApprovalId", "JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId"),
        IndexSpecification.CreateIndex(
            "AgentCommandApprovalRequests", "IX_AgentCommandApprovalRequests_JobStatus",
            ["JobId", "Status", "RequestedAt"], ["RunAttemptId", "OperationId", "ExpiresAt"]),
        IndexSpecification.CreateIndex(
            "AgentCommandApprovalRequests", "IX_AgentCommandApprovalRequests_StatusExpiry",
            ["Status", "ExpiresAt", "RequestedAt"], ["JobId", "OperationId"]),
        IndexSpecification.CreateIndex(
            "AgentCommandApprovalRequests", "IX_AgentCommandApprovalRequests_OperatorPending",
            ["ProjectScopeSha256", "Status", "RequestedAt", "ApprovalId"],
            ["JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId", "RequestReasonCode", "ExpiresAt", "UpdatedAt"]),
        IndexSpecification.CreateIndex(
            "AgentCommandApprovalRequests", "IX_AgentCommandApprovalRequests_ExpiryReaper",
            ["Status", "ExpiresAt", "ApprovalId"],
            ["JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId", "UpdatedAt"]),
        IndexSpecification.CreatePrimaryKey(
            "AgentCommandApprovalEvents", "PK_AgentCommandApprovalEvents", true, "ApprovalEventId"),
        IndexSpecification.CreateUnique(
            "AgentCommandApprovalEvents", "UQ_AgentCommandApprovalEvents_ApprovalSequence",
            "ApprovalId", "ApprovalSequence"),
        IndexSpecification.CreateIndex(
            "AgentCommandApprovalEvents", "IX_AgentCommandApprovalEvents_OperationTime",
            ["OperationId", "CreatedAt"],
            ["ApprovalId", "ApprovalSequence", "EventType", "ToStatus", "ReasonCode"]),
        IndexSpecification.CreatePrimaryKey("AgentActionOperationEvents", "PK_AgentActionOperationEvents", true, "JournalEventId"),
        IndexSpecification.CreateUnique("AgentActionOperationEvents", "UQ_AgentActionOperationEvents_OperationSequence", "OperationId", "OperationSequence"),
        IndexSpecification.CreatePrimaryKey("AgentActionObservations", "PK_AgentActionObservations", true, "ObservationId"),
        IndexSpecification.CreateUnique("AgentActionObservations", "UQ_AgentActionObservations_OperationSequence", "OperationId", "ObservationSequence"),
        IndexSpecification.CreateIndex(
            "AgentRunAttempts", "IX_AgentRunAttempts_JobStatus",
            ["JobId", "Status", "AttemptNo"], [], 2),
        IndexSpecification.CreateIndex(
            "AgentNodeExecutions", "IX_AgentNodeExecutions_Resume",
            ["RunAttemptId", "Status", "PreparedAt"],
            ["NodeKeyHash", "NodeType", "OutputHash", "OutputRef"]),
        IndexSpecification.CreateIndex(
            "AgentActionOperations", "IX_AgentActionOperations_Resume",
            ["Status", "DispatchedAt", "PreparedAt"],
            ["NodeExecutionId", "ActionType", "ReplayClass", "InputHash", "ExternalIdentity", "LastFencingToken"]),
        IndexSpecification.CreateIndex(
            "AgentActionOperationEvents", "IX_AgentActionOperationEvents_JobResume",
            ["JobId", "JournalEventId"], ["OperationId", "EventType", "ToStatus", "CreatedAt"]),
        IndexSpecification.CreatePrimaryKey("AgentLlmOperations", "PK_AgentLlmOperations", true, "OperationId"),
        IndexSpecification.CreateUnique("AgentLlmOperations", "UQ_AgentLlmOperations_LogicalKey", "RunAttemptId", "NodeKey", "ActionKey"),
        IndexSpecification.CreateIndex("AgentLlmOperations", "IX_AgentLlmOperations_HashIntegrity", "RunAttemptId", "NodeKeyHash", "ActionKeyHash"),
        IndexSpecification.CreateIndex("AgentLlmOperations", "IX_AgentLlmOperations_Resume", "RunAttemptId", "Status", "UpdatedAt"),
        IndexSpecification.CreatePrimaryKey("AgentLlmDispatchAttempts", "PK_AgentLlmDispatchAttempts", true, "OperationId", "DispatchNo"),
        IndexSpecification.CreateIndex("AgentLlmDispatchAttempts", "IX_AgentLlmDispatchAttempts_Resume", "OperationId", "Status", "DispatchNo"),
        IndexSpecification.CreatePrimaryKey(
            "AgentLlmTokenReservationRecoveries", "PK_AgentLlmTokenReservationRecoveries", true, "RecoveryId"),
        IndexSpecification.CreateUnique(
            "AgentLlmTokenReservationRecoveries", "UQ_AgentLlmTokenReservationRecoveries_Dispatch",
            "OperationId", "DispatchNo")
    ];

    private static readonly CheckConstraintSpecification[] RequiredChecks =
    [
        new("AgentJobs", "CK_AgentJobs_DecisionIdempotencyPair", NormalizePredicate("""
            DecisionIdempotencyKeyHash IS NULL AND DecisionIdempotencyRequestHash IS NULL OR
            DecisionIdempotencyKeyHash IS NOT NULL AND
            DecisionIdempotencyRequestHash IS NOT NULL AND
            LEN(DecisionIdempotencyKeyHash) = (64) AND
            NOT DecisionIdempotencyKeyHash LIKE ('%[^0-9a-f]%') COLLATE Latin1_General_100_BIN2 AND
            LEN(DecisionIdempotencyRequestHash) = (64) AND
            NOT DecisionIdempotencyRequestHash LIKE ('%[^0-9a-f]%') COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentJobDecisionIdempotencyLedger", "CK_AgentJobDecisionIdempotencyLedger_Identity",
            NormalizePredicate("""
                JobId <> '00000000-0000-0000-0000-000000000000' AND
                RetryGeneration >= 0 AND
                LEN(DecisionIdempotencyKeyHash) = 64 AND
                DecisionIdempotencyKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
                LEN(DecisionIdempotencyRequestHash) = 64 AND
                DecisionIdempotencyRequestHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
                LEN(TenantIdSha256) = 64 AND
                TenantIdSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
                LEN(PrincipalIdSha256) = 64 AND
                PrincipalIdSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                """)),
        new("AgentJobDecisionIdempotencyLedger", "CK_AgentJobDecisionIdempotencyLedger_Operation",
            NormalizePredicate("""
                (RetryGeneration = 0 AND DecisionOperationId IS NULL) OR
                (DecisionOperationId IS NOT NULL AND
                 DecisionOperationId <> '00000000-0000-0000-0000-000000000000')
                """)),
        new("AgentRunAttempts", "CK_AgentRunAttempts_AttemptNo", "attemptno>0"),
        new("AgentRunAttempts", "CK_AgentRunAttempts_JournalMode", "journalmode=1"),
        new("AgentRunAttempts", "CK_AgentRunAttempts_Status", "status>=0andstatus<=4"),
        new("AgentRunAttempts", "CK_AgentRunAttempts_Finalization", NormalizePredicate("""
            (Status = 0 AND FinalizationTargetStatus IS NULL AND FinalizationStartedAt IS NULL) OR
            (FinalizationTargetStatus BETWEEN 1 AND 4 AND FinalizationStartedAt IS NOT NULL AND
                (Status = 0 OR Status = FinalizationTargetStatus))
            """)),
        new("AgentRunAttempts", "CK_AgentRunAttempts_Fencing", "fencingtoken>=0"),
        new("AgentRunAttempts", "CK_AgentRunAttempts_Deadline", "deadlineat>startedat"),
        new("AgentRunAttempts", "CK_AgentRunAttempts_WriterArtifactIdentity", NormalizePredicate("""
            (WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NULL) OR
            (WriterArtifactSchemaVersion IS NOT NULL AND WriterArtifactSha256 IS NOT NULL AND
                WriterArtifactSchemaVersion = 1 AND
                WriterArtifactSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
            """)),
        new("AgentRunAttempts", "CK_AgentRunAttempts_LlmBudget", NormalizePredicate("""
            MaxLlmDispatches >= 0 AND
            AuthorizedLlmDispatches >= 0 AND
            AuthorizedLlmDispatches <= MaxLlmDispatches AND
            LlmTokenAccountingVersion IN (0, 1) AND
            MaxLlmInputTokens >= 0 AND MaxLlmOutputTokens >= 0 AND MaxLlmTotalTokens >= 0 AND
            MaxLlmTotalTokens - MaxLlmInputTokens <= MaxLlmOutputTokens AND
            ReservedLlmInputTokens >= 0 AND ReservedLlmOutputTokens >= 0 AND ReservedLlmTotalTokens >= 0 AND
            ReservedLlmInputTokens <= ReservedLlmTotalTokens AND
            ReservedLlmOutputTokens = ReservedLlmTotalTokens - ReservedLlmInputTokens AND
            ConsumedLlmInputTokens >= 0 AND ConsumedLlmOutputTokens >= 0 AND ConsumedLlmTotalTokens >= 0 AND
            ConsumedLlmInputTokens <= ConsumedLlmTotalTokens AND
            ConsumedLlmOutputTokens = ConsumedLlmTotalTokens - ConsumedLlmInputTokens AND
            ConsumedLlmInputTokens <= MaxLlmInputTokens AND
            ReservedLlmInputTokens <= MaxLlmInputTokens - ConsumedLlmInputTokens AND
            ConsumedLlmOutputTokens <= MaxLlmOutputTokens AND
            ReservedLlmOutputTokens <= MaxLlmOutputTokens - ConsumedLlmOutputTokens AND
            ConsumedLlmTotalTokens <= MaxLlmTotalTokens AND
            ReservedLlmTotalTokens <= MaxLlmTotalTokens - ConsumedLlmTotalTokens AND
            (
                (LlmTokenAccountingVersion = 0 AND
                    MaxLlmInputTokens = 0 AND MaxLlmOutputTokens = 0 AND MaxLlmTotalTokens = 0 AND
                    ReservedLlmInputTokens = 0 AND ReservedLlmOutputTokens = 0 AND ReservedLlmTotalTokens = 0 AND
                    ConsumedLlmInputTokens = 0 AND ConsumedLlmOutputTokens = 0 AND ConsumedLlmTotalTokens = 0) OR
                (LlmTokenAccountingVersion = 1 AND MaxLlmDispatches > 0 AND
                    MaxLlmInputTokens > 0 AND MaxLlmOutputTokens > 0 AND MaxLlmTotalTokens > 0)
            )
            """)),
        new("AgentRunAttempts", "CK_AgentRunAttempts_LeasePair", "leaseownerisnullandleaseexpiresatisnullorleaseownerisnotnullandleaseexpiresatisnotnull"),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_AttemptNo", "attemptno>0"),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_Kind", "kind>=0andkind<=1"),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_State", "state>=0andstate<=8"),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_Fencing", "lastfencingtoken>0"),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_KindMetadata", "kind=0andrepositoryrootisnullandrepositoryidentityisnullandworktreerootisnullandtemporarybranchisnullandbaseheadshaisnullorkind=1andrepositoryrootisnotnullandrepositoryidentityisnotnullandworktreerootisnotnullandtemporarybranchisnotnullandbaseheadshaisnotnull"),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_MarkerState", NormalizePredicate("""
            (State NOT IN (0, 5) OR MarkerHash IS NULL) AND
            (State IN (0, 4, 5) OR MarkerHash IS NOT NULL)
            """)),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_RecoveryState", "state=4andfailureclass=n'workspace-checkpoint'anderrorcodeisnotnullandmanualrecoveryatisnotnullorstate<>4andfailureclassisnullanderrorcodeisnullandmanualrecoveryatisnull"),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_CleanupIntent", NormalizePredicate("""
            (CleanupStartedAt IS NULL AND CleanupMode IS NULL AND CleanupBranchHeadObjectId IS NULL) OR
            (
                CleanupStartedAt IS NOT NULL AND
                (
                    (Kind = 0 AND CleanupMode = 0 AND CleanupBranchHeadObjectId IS NULL) OR
                    (Kind = 1 AND CleanupMode IN (0, 1) AND CleanupBranchHeadObjectId IS NOT NULL AND
                        LEN(CleanupBranchHeadObjectId) IN (40, 64) AND
                        CleanupBranchHeadObjectId NOT LIKE N'%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
                )
            )
            """)),
        new("AgentWorkspaceCheckpoints", "CK_AgentWorkspaceCheckpoints_Lifecycle", NormalizePredicate("""
            (State NOT IN (0, 5) OR (ActivatedAt IS NULL AND CleanupStartedAt IS NULL AND CleanedAt IS NULL)) AND
            (State IN (0, 4, 5) OR ActivatedAt IS NOT NULL) AND
            (State NOT IN (2, 3, 6, 7, 8) OR CleanupStartedAt IS NOT NULL) AND
            (State <> 3 OR CleanedAt IS NOT NULL) AND
            (State NOT IN (5, 6, 7, 8) OR Kind = 1) AND
            (State <> 8 OR CleanupMode = 0) AND
            (CleanupStartedAt IS NULL OR ActivatedAt IS NOT NULL) AND
            (CleanedAt IS NULL OR CleanupStartedAt IS NOT NULL) AND
            UpdatedAt >= CreatedAt
            """)),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_AttemptNo", "attemptno>0"),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_FingerprintSchema", "fingerprintschemaversion>0"),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_State", "state>=0andstate<=4"),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_Fencing", "lastfencingtoken>0"),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_HashFormat", NormalizePredicate("""
            NodeKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ParentBaselineFingerprint NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_ToolSessionContract", NormalizePredicate("""
            (
                ToolSessionContractSchemaVersion IS NULL AND
                ToolSessionProtocolId IS NULL AND
                ToolSessionProviderId IS NULL AND
                ToolCatalogSha256 IS NULL
            ) OR (
                ToolSessionContractSchemaVersion IS NOT NULL AND
                ToolSessionProtocolId IS NOT NULL AND
                ToolSessionProviderId IS NOT NULL AND
                ToolCatalogSha256 IS NOT NULL AND
                ToolSessionContractSchemaVersion = 1 AND
                ToolSessionProtocolId = N'codingagent-tool-session/v1' AND
                ToolSessionProviderId = N'codingagent-developer-tools/in-process/v1' AND
                LEN(ToolCatalogSha256) = 64 AND
                ToolCatalogSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            )
            """)),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_RecoveryState", NormalizePredicate("""
            (State = 3 AND FailureClass = N'developer-session-checkpoint'
                       AND ErrorCode IS NOT NULL AND ManualRecoveryAt IS NOT NULL) OR
            (State <> 3 AND FailureClass IS NULL AND ErrorCode IS NULL AND ManualRecoveryAt IS NULL)
            """)),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_TerminationState", NormalizePredicate("""
            (State = 4 AND TerminationCode IS NOT NULL AND LEN(TerminationCode) > 0 AND AbortedAt IS NOT NULL) OR
            (State <> 4 AND TerminationCode IS NULL AND AbortedAt IS NULL)
            """)),
        new("AgentDeveloperSessionCheckpoints", "CK_AgentDeveloperSessionCheckpoints_Lifecycle", NormalizePredicate("""
            (
                (State = 0 AND MaterializedAt IS NULL AND CompletedAt IS NULL) OR
                (State = 1 AND MaterializedAt IS NOT NULL AND CompletedAt IS NULL) OR
                (State = 2 AND MaterializedAt IS NOT NULL AND CompletedAt IS NOT NULL) OR
                (State = 3 AND (CompletedAt IS NULL OR MaterializedAt IS NOT NULL)) OR
                (State = 4 AND CompletedAt IS NULL)
            ) AND
            (MaterializedAt IS NULL OR MaterializedAt >= CreatedAt) AND
            (CompletedAt IS NULL OR CompletedAt >= COALESCE(MaterializedAt, CreatedAt)) AND
            (ManualRecoveryAt IS NULL OR ManualRecoveryAt >= CreatedAt) AND
            (AbortedAt IS NULL OR AbortedAt >= COALESCE(MaterializedAt, CreatedAt)) AND
            UpdatedAt >= CreatedAt
            """)),
        new("AgentDeveloperSessionResults", "CK_AgentDeveloperSessionResults_SchemaVersion", "schemaversion>0"),
        new("AgentDeveloperSessionResults", "CK_AgentDeveloperSessionResults_HashFormat",
            "patchhashnotlike'%[^0-9a-f]%'collatelatin1_general_100_bin2"),
        new("AgentDeveloperSessionResults", "CK_AgentDeveloperSessionResults_PayloadLimit",
            "datalengthpatchpayload<=4000000"),
        new("AgentDeveloperSessionResults", "CK_AgentDeveloperSessionResults_Fencing", "lastfencingtoken>0"),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_RoundNo", "roundno>0"),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_SchemaVersion", "schemaversion>0"),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_State", "state>=0andstate<=1"),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_Fencing", "lastfencingtoken>0"),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_HashFormat", NormalizePredicate("""
            PromptHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ((ActionHash IS NULL AND ObservationHash IS NULL) OR
             (ActionHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
              ObservationHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2))
            """)),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_PayloadLimits", NormalizePredicate("""
            DATALENGTH(PromptPayload) <= 2000000 AND
            (ActionPayload IS NULL OR DATALENGTH(ActionPayload) <= 1000000) AND
            (ObservationPayload IS NULL OR DATALENGTH(ObservationPayload) <= 1000000)
            """)),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_CompletionState", NormalizePredicate("""
            (State = 0 AND ActionType IS NULL AND ActionPayload IS NULL AND ActionHash IS NULL
             AND ObservationPayload IS NULL AND ObservationHash IS NULL
             AND ActionCounted IS NULL AND LlmCalls IS NULL AND ReadFiles IS NULL
             AND Searches IS NULL AND Writes IS NULL AND Builds IS NULL AND Tests IS NULL
             AND TeamMessages IS NULL AND RepeatedActionCount IS NULL AND NoProgressCount IS NULL
             AND DiffInspected IS NULL AND HasChanges IS NULL AND CompletedAt IS NULL) OR
            (State = 1 AND ActionType IS NOT NULL AND LEN(ActionType) > 0
             AND ActionPayload IS NOT NULL AND ActionHash IS NOT NULL
             AND ObservationPayload IS NOT NULL AND ObservationHash IS NOT NULL
             AND ActionCounted IS NOT NULL AND LlmCalls IS NOT NULL AND ReadFiles IS NOT NULL
             AND Searches IS NOT NULL AND Writes IS NOT NULL AND Builds IS NOT NULL AND Tests IS NOT NULL
             AND TeamMessages IS NOT NULL AND RepeatedActionCount IS NOT NULL AND NoProgressCount IS NOT NULL
             AND DiffInspected IS NOT NULL AND HasChanges IS NOT NULL AND CompletedAt IS NOT NULL)
            """)),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_Counters", NormalizePredicate("""
            State = 0 OR
            (LlmCalls = RoundNo AND ReadFiles >= 0 AND Searches >= 0 AND Writes >= 0
             AND Builds >= 0 AND Tests >= 0 AND TeamMessages >= 0
             AND RepeatedActionCount >= 0 AND NoProgressCount >= 0)
            """)),
        new("AgentDeveloperSessionSteps", "CK_AgentDeveloperSessionSteps_Lifecycle", NormalizePredicate("""
            UpdatedAt >= CreatedAt AND (CompletedAt IS NULL OR CompletedAt >= CreatedAt)
            """)),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_AttemptNo", "attemptno>0"),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_State", "state>=0andstate<=12"),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_CommitDefinition", NormalizePredicate("""
            (CommitRequested = 0 AND BaseCommitSha IS NULL AND TargetReferenceName IS NULL) OR
            (CommitRequested = 1 AND BaseCommitSha IS NOT NULL AND LEN(BaseCommitSha) IN (40, 64)
                AND BaseCommitSha NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                AND
                (
                    TargetReferenceName IS NULL OR
                    TargetReferenceName = N'HEAD' OR
                    (
                        TargetReferenceName LIKE N'refs/heads/%' COLLATE Latin1_General_100_BIN2 AND
                        LEN(TargetReferenceName) BETWEEN 12 AND 1024 AND
                        TargetReferenceName NOT LIKE N'%..%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%@{%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%//%' COLLATE Latin1_General_100_BIN2 AND
                        TargetReferenceName NOT LIKE N'%/.%' COLLATE Latin1_General_100_BIN2 AND
                        LOWER(TargetReferenceName) NOT LIKE N'%.lock/%' COLLATE Latin1_General_100_BIN2 AND
                        LOWER(TargetReferenceName) NOT LIKE N'%.lock' COLLATE Latin1_General_100_BIN2 AND
                        RIGHT(TargetReferenceName, 1) NOT IN (N'.', N'/') AND
                        PATINDEX(N'%[' + NCHAR(1) + N'-' + NCHAR(32) + N']%',
                            TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(NCHAR(127), TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'~', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'^', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N':', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'?', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'*', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'[', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0 AND
                        CHARINDEX(N'\', TargetReferenceName COLLATE Latin1_General_100_BIN2) = 0
                    )
                ))
            """)),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_Revision", "revision>0"),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_Fencing", "lastfencingtoken>0"),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_Budget", "lastmaxllmdispatches>0"),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_HashFormat", NormalizePredicate("""
            PreTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            PostTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            PatchSetHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            (LastObservedTreeHash IS NULL OR LastObservedTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (LastValidationHash IS NULL OR LastValidationHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (PatchAppliedTreeHash IS NULL OR PatchAppliedTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (ValidationHash IS NULL OR ValidationHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (RollbackTreeHash IS NULL OR RollbackTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (CompletionTreeHash IS NULL OR CompletionTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (ManualRecoveryObservedTreeHash IS NULL OR ManualRecoveryObservedTreeHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (LastCommitSha IS NULL OR (LEN(LastCommitSha) IN (40, 64) AND LastCommitSha NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)) AND
            (CommitSha IS NULL OR (LEN(CommitSha) IN (40, 64) AND CommitSha NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2))
            """)),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_TransitionShape", NormalizePredicate("""
            (LastTargetState IS NULL AND State = 0 AND LastExpectedState IS NULL
                AND LastTransitionLeaseOwner IS NULL AND LastTransitionFencingToken IS NULL
                AND LastTransitionWorkerVersion IS NULL AND LastTransitionOrchestratorVersion IS NULL
                AND LastTransitionMaxLlmDispatches IS NULL)
            OR
            (LastTargetState IS NOT NULL AND LastTargetState = State AND LastExpectedState IS NOT NULL
                AND LastTransitionLeaseOwner IS NOT NULL AND LastTransitionFencingToken > 0
                AND LastTransitionWorkerVersion IS NOT NULL AND LastTransitionOrchestratorVersion IS NOT NULL
                AND LastTransitionMaxLlmDispatches > 0)
            """)),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_TransitionEdge", NormalizePredicate("""
            LastTargetState IS NULL OR
            (LastExpectedState = 0 AND LastTargetState = 1) OR
            (LastExpectedState = 1 AND LastTargetState IN (2, 7)) OR
            (LastExpectedState = 2 AND LastTargetState IN (3, 7)) OR
            (LastExpectedState = 3 AND LastTargetState IN (4, 7)) OR
            (LastExpectedState = 4 AND
                ((LastTargetState = 5 AND CommitRequested = 1 AND TargetReferenceName IS NULL) OR
                 (LastTargetState = 11 AND CommitRequested = 1 AND TargetReferenceName IS NOT NULL) OR
                 (LastTargetState = 10 AND CommitRequested = 0) OR
                 LastTargetState = 7)) OR
            (LastExpectedState = 5 AND LastTargetState = 6 AND TargetReferenceName IS NULL) OR
            (LastExpectedState = 11 AND LastTargetState = 12 AND TargetReferenceName IS NOT NULL) OR
            (LastExpectedState = 12 AND LastTargetState = 6 AND TargetReferenceName IS NOT NULL) OR
            (LastExpectedState = 7 AND LastTargetState = 8) OR
            (LastExpectedState IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12) AND LastTargetState = 9)
            """)),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_TransitionEvidence", NormalizePredicate("""
            (LastTargetState IS NULL AND LastObservedTreeHash IS NULL AND LastValidationHash IS NULL
                AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState IN (1, 3, 5, 7, 11) AND LastObservedTreeHash IS NULL
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 2 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 4 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NOT NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 12 AND LastObservedTreeHash IS NULL
                AND LastValidationHash IS NULL AND LastCommitSha IS NOT NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 6 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NOT NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 8 AND LastObservedTreeHash = PreTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 10 AND LastObservedTreeHash = PostTreeHash
                AND LastValidationHash IS NULL AND LastCommitSha IS NULL AND LastReasonCode IS NULL)
            OR
            (LastTargetState = 9 AND LastValidationHash IS NULL AND LastCommitSha IS NULL
                AND LastReasonCode IS NOT NULL AND LEN(LastReasonCode) > 0)
            """)),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_AggregateEvidence", NormalizePredicate("""
            (PatchAppliedTreeHash IS NULL OR PatchAppliedTreeHash = PostTreeHash) AND
            (RollbackTreeHash IS NULL OR RollbackTreeHash = PreTreeHash) AND
            (CompletionTreeHash IS NULL OR CompletionTreeHash = PostTreeHash) AND
            (State NOT IN (2, 3, 4, 5, 6, 10, 11, 12) OR PatchAppliedTreeHash IS NOT NULL) AND
            (State NOT IN (4, 5, 6, 10, 11, 12) OR ValidationHash IS NOT NULL) AND
            (State NOT IN (5, 6, 11, 12) OR CommitRequested = 1) AND
            (State NOT IN (11, 12) OR TargetReferenceName IS NOT NULL) AND
            (State <> 10 OR CommitRequested = 0) AND
            (((State IN (6, 12) OR (State = 9 AND LastExpectedState IN (6, 12))) AND CommitSha IS NOT NULL) OR
             ((State NOT IN (6, 12) AND (State <> 9 OR LastExpectedState NOT IN (6, 12))) AND CommitSha IS NULL)) AND
            (((State = 8 OR (State = 9 AND LastExpectedState = 8)) AND RollbackTreeHash IS NOT NULL) OR
             ((State <> 8 AND (State <> 9 OR LastExpectedState <> 8)) AND RollbackTreeHash IS NULL)) AND
            (((State = 10 OR (State = 9 AND LastExpectedState = 10)) AND CompletionTreeHash IS NOT NULL) OR
             ((State <> 10 AND (State <> 9 OR LastExpectedState <> 10)) AND CompletionTreeHash IS NULL)) AND
            ((State = 9 AND ManualRecoveryReason IS NOT NULL AND LEN(ManualRecoveryReason) > 0)
                OR (State <> 9 AND ManualRecoveryReason IS NULL AND ManualRecoveryObservedTreeHash IS NULL))
            """)),
        new("AgentSourceIntegrations", "CK_AgentSourceIntegrations_Timestamps", "updatedat>=createdat"),
        new("AgentNodeExecutions", "CK_AgentNodeExecutions_Status", "status>=0andstatus<=5"),
        new("AgentNodeExecutions", "CK_AgentNodeExecutions_Attempt", "nodeattemptno>0"),
        new("AgentNodeExecutions", "CK_AgentNodeExecutions_Fencing", "lastfencingtoken>=0"),
        new("AgentNodeExecutions", "CK_AgentNodeExecutions_Output", "status<>2oroutputhashisnotnull"),
        new("AgentActionOperations", "CK_AgentActionOperations_Status", "status>=0andstatus<=5"),
        new("AgentActionOperations", "CK_AgentActionOperations_ReplayClass", "replayclass>=0andreplayclass<=2"),
        new("AgentActionOperations", "CK_AgentActionOperations_DispatchCount", "dispatchcount>=0"),
        new("AgentActionOperations", "CK_AgentActionOperations_EventSequence", "eventsequence>0"),
        new("AgentActionOperations", "CK_AgentActionOperations_Fencing", "lastfencingtoken>=0"),
        new(
            "AgentActionOperations",
            "CK_AgentActionOperations_ExpectedReceiptSchemaVersion",
            "expectedreceiptschemaversionisnullorexpectedreceiptschemaversion>0"),
        new("AgentActionOperations", "CK_AgentActionOperations_PreparedWriterArtifactIdentity", NormalizePredicate("""
            (PreparedWriterArtifactSchemaVersion IS NULL AND PreparedWriterArtifactSha256 IS NULL) OR
            (PreparedWriterArtifactSchemaVersion IS NOT NULL AND PreparedWriterArtifactSha256 IS NOT NULL AND
                PreparedWriterArtifactSchemaVersion = 1 AND
                PreparedWriterArtifactSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
            """)),
        new("AgentActionOperations", "CK_AgentActionOperations_DispatchWriterArtifactIdentity", NormalizePredicate("""
            (DispatchWriterArtifactSchemaVersion IS NULL AND DispatchWriterArtifactSha256 IS NULL) OR
            (DispatchWriterArtifactSchemaVersion IS NOT NULL AND DispatchWriterArtifactSha256 IS NOT NULL AND
                DispatchWriterArtifactSchemaVersion = 1 AND
                DispatchWriterArtifactSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
            """)),
        new("AgentActionOperations", "CK_AgentActionOperations_CommandExecutionContract", NormalizePredicate("""
            (
                ActionType COLLATE Latin1_General_100_BIN2 <> N'process/command'
                AND CommandExecutionContractSchemaVersion IS NULL
                AND CommandEnvironmentSchemaVersion IS NULL
                AND CommandEnvironmentSha256 IS NULL
                AND CommandExecutionBackend IS NULL
                AND CommandEnvironmentDescriptorContractId IS NULL
                AND CommandBackendContractId IS NULL
                AND CommandLifecycleContractId IS NULL
                AND CommandCaptureContractId IS NULL
                AND CommandRoutingContractId IS NULL
                AND CommandToolContractId IS NULL
                AND CommandTargetEnvironmentSchemaVersion IS NULL
                AND CommandTargetEnvironmentDescriptorContractId IS NULL
                AND CommandTargetEnvironmentSha256 IS NULL
                AND CommandToolArtifactSchemaVersion IS NULL
                AND CommandToolArtifactSha256 IS NULL
            )
            OR
            (
                ActionType COLLATE Latin1_General_100_BIN2 = N'process/command'
                AND
                (
                    (
                        CommandExecutionContractSchemaVersion IS NULL
                        AND CommandEnvironmentSchemaVersion IS NULL
                        AND CommandEnvironmentSha256 IS NULL
                        AND CommandExecutionBackend IS NULL
                        AND CommandEnvironmentDescriptorContractId IS NULL
                        AND CommandBackendContractId IS NULL
                        AND CommandLifecycleContractId IS NULL
                        AND CommandCaptureContractId IS NULL
                        AND CommandRoutingContractId IS NULL
                        AND CommandToolContractId IS NULL
                        AND CommandTargetEnvironmentSchemaVersion IS NULL
                        AND CommandTargetEnvironmentDescriptorContractId IS NULL
                        AND CommandTargetEnvironmentSha256 IS NULL
                        AND CommandToolArtifactSchemaVersion IS NULL
                        AND CommandToolArtifactSha256 IS NULL
                    )
                    OR
                    (
                        CommandExecutionContractSchemaVersion IS NOT NULL
                        AND CommandEnvironmentSchemaVersion IS NOT NULL
                        AND CommandEnvironmentSha256 IS NOT NULL
                        AND CommandExecutionBackend IS NOT NULL
                        AND CommandEnvironmentDescriptorContractId IS NOT NULL
                        AND CommandBackendContractId IS NOT NULL
                        AND CommandLifecycleContractId IS NOT NULL
                        AND CommandCaptureContractId IS NOT NULL
                        AND CommandRoutingContractId IS NOT NULL
                        AND CommandToolContractId IS NOT NULL
                        AND CommandEnvironmentSchemaVersion = 2
                        AND CommandEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                            COLLATE Latin1_General_100_BIN2
                        AND
                        (
                            (
                                CommandExecutionBackend = N'host'
                                AND
                                (
                                    (
                                        CommandExecutionContractSchemaVersion IN (1, 2, 3)
                                        AND CommandEnvironmentDescriptorContractId IN (
                                            N'command-execution-environment/host/v3',
                                            N'command-execution-environment/host/v4',
                                            N'command-execution-environment/host/v5')
                                    )
                                    OR
                                    (
                                        CommandExecutionContractSchemaVersion IN (4, 5, 6, 7, 8)
                                        AND CommandEnvironmentDescriptorContractId =
                                            N'command-execution-environment/host/v5'
                                    )
                                )
                                AND CommandBackendContractId = N'command-execution/host/v1'
                                AND CommandLifecycleContractId = N'command-execution-lifecycle/host-process/v1'
                                AND CommandCaptureContractId = N'command-capture/host-process/v1'
                            )
                            OR
                            (
                                CommandExecutionBackend = N'docker'
                                AND
                                (
                                    (
                                        CommandExecutionContractSchemaVersion IN (1, 2, 3)
                                        AND CommandEnvironmentDescriptorContractId IN (
                                            N'command-execution-environment/docker/v7',
                                            N'command-execution-environment/docker/v8',
                                            N'command-execution-environment/docker/v9',
                                            N'command-execution-environment/docker/v10')
                                    )
                                    OR
                                    (
                                        CommandExecutionContractSchemaVersion = 4
                                        AND CommandEnvironmentDescriptorContractId =
                                            N'command-execution-environment/docker/v7'
                                    )
                                    OR
                                    (
                                        CommandExecutionContractSchemaVersion = 5
                                        AND CommandEnvironmentDescriptorContractId =
                                            N'command-execution-environment/docker/v8'
                                    )
                                    OR
                                    (
                                        CommandExecutionContractSchemaVersion = 6
                                        AND CommandEnvironmentDescriptorContractId =
                                            N'command-execution-environment/docker/v9'
                                    )
                                    OR
                                    (
                                        CommandExecutionContractSchemaVersion = 7
                                        AND CommandEnvironmentDescriptorContractId =
                                            N'command-execution-environment/docker/v10'
                                    )
                                    OR
                                    (
                                        CommandExecutionContractSchemaVersion = 8
                                        AND CommandEnvironmentDescriptorContractId =
                                            N'command-execution-environment/docker/v11'
                                    )
                                )
                                AND CommandBackendContractId = N'command-execution/docker/v5'
                                AND CommandLifecycleContractId = N'command-execution-lifecycle/docker-durable-container/v5'
                                AND CommandCaptureContractId = N'codingagent-command-capture/v1'
                            )
                        )
                        AND CommandRoutingContractId = N'command-execution-routing/dotnet-docker-otherwise-host/v1'
                        AND LEN(CommandToolContractId) > 0
                        AND CommandToolContractId NOT LIKE '%[^-0-9A-Za-z/._]%'
                            COLLATE Latin1_General_100_BIN2
                        AND
                        (
                            (
                                CommandExecutionContractSchemaVersion = 1
                                AND CommandTargetEnvironmentSchemaVersion IS NULL
                                AND CommandTargetEnvironmentDescriptorContractId IS NULL
                                AND CommandTargetEnvironmentSha256 IS NULL
                                AND CommandToolArtifactSchemaVersion IS NULL
                                AND CommandToolArtifactSha256 IS NULL
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 2
                                AND CommandTargetEnvironmentSchemaVersion = 1
                                AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'
                                AND CommandTargetEnvironmentSha256 IS NOT NULL
                                AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                                AND CommandToolArtifactSchemaVersion IS NULL
                                AND CommandToolArtifactSha256 IS NULL
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 3
                                AND CommandTargetEnvironmentSchemaVersion = 1
                                AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'
                                AND CommandTargetEnvironmentSha256 IS NOT NULL
                                AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                                AND CommandToolArtifactSchemaVersion = 1
                                AND CommandToolArtifactSha256 IS NOT NULL
                                AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 4
                                AND CommandTargetEnvironmentSchemaVersion = 2
                                AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v2'
                                AND CommandTargetEnvironmentSha256 IS NOT NULL
                                AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                                AND CommandToolArtifactSchemaVersion = 1
                                AND CommandToolArtifactSha256 IS NOT NULL
                                AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 5
                                AND CommandTargetEnvironmentSchemaVersion = 3
                                AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v3'
                                AND CommandTargetEnvironmentSha256 IS NOT NULL
                                AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                                AND CommandToolArtifactSchemaVersion = 1
                                AND CommandToolArtifactSha256 IS NOT NULL
                                AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 6
                                AND CommandTargetEnvironmentSchemaVersion = 4
                                AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v4'
                                AND CommandTargetEnvironmentSha256 IS NOT NULL
                                AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                                AND CommandToolArtifactSchemaVersion = 1
                                AND CommandToolArtifactSha256 IS NOT NULL
                                AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 7
                                AND CommandTargetEnvironmentSchemaVersion = 5
                                AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v5'
                                AND CommandTargetEnvironmentSha256 IS NOT NULL
                                AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                                AND CommandToolArtifactSchemaVersion = 1
                                AND CommandToolArtifactSha256 IS NOT NULL
                                AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                            )
                            OR
                            (
                                CommandExecutionContractSchemaVersion = 8
                                AND CommandTargetEnvironmentSchemaVersion = 6
                                AND CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v6'
                                AND CommandTargetEnvironmentSha256 IS NOT NULL
                                AND CommandTargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                                AND CommandToolArtifactSchemaVersion = 1
                                AND CommandToolArtifactSha256 IS NOT NULL
                                AND CommandToolArtifactSha256 NOT LIKE '%[^0-9a-f]%'
                                    COLLATE Latin1_General_100_BIN2
                            )
                        )
                    )
                )
            )
            """)),
        new("AgentActionOperations", "CK_AgentActionOperations_VerifiedOutput", "status<>3oroutputhashisnotnullandverificationhashisnotnull"),
        new("AgentJobCancellationRequests", "CK_AgentJobCancellationRequests_Identity", NormalizePredicate("""
            RequestId <> '00000000-0000-0000-0000-000000000000'
            AND SchemaVersion = 1
            AND FromStatus IN (0, 1, 2)
            """)),
        new("AgentJobCancellationRequests", "CK_AgentJobCancellationRequests_ReasonActor", NormalizePredicate("""
            ReasonCode = N'job.cancellation-requested'
            AND Actor = N'system'
            """)),
        new("AgentJobCancellationRequests", "CK_AgentJobCancellationRequests_Timeline", NormalizePredicate("""
            RequestedAt > JobUpdatedAtBefore
            """)),
        new("AgentJobCancellationRequests", "CK_AgentJobCancellationRequests_LeaseSnapshot", NormalizePredicate("""
            FencingToken >= 0
            AND (FromStatus = 1 OR LeaseOwner IS NULL)
            """)),
        new("AgentJobCancellationRequests", "CK_AgentJobCancellationRequests_Fingerprint", NormalizePredicate("""
            LEN(RequestFingerprintSha256) = 64
            AND RequestFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentJobCancellationIdempotency", "CK_AgentJobCancellationIdempotency_Identity", NormalizePredicate("""
            JobId <> '00000000-0000-0000-0000-000000000000'
            AND SchemaVersion = 1
            AND InitialDisposition IN (0, 2, 3)
            """)),
        new("AgentJobCancellationIdempotency", "CK_AgentJobCancellationIdempotency_RequestBinding", NormalizePredicate("""
            (InitialDisposition = 0 AND CancellationRequestId IS NOT NULL
             AND CancellationRequestId <> '00000000-0000-0000-0000-000000000000')
            OR (InitialDisposition = 2 AND CancellationRequestId IS NULL)
            OR (InitialDisposition = 3 AND
                (CancellationRequestId IS NULL
                 OR CancellationRequestId <> '00000000-0000-0000-0000-000000000000'))
            """)),
        new("AgentJobCancellationIdempotency", "CK_AgentJobCancellationIdempotency_HashFormats", NormalizePredicate("""
            LEN(IdempotencyKeySha256) = 64
            AND IdempotencyKeySha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            AND LEN(RequestSha256) = 64
            AND RequestSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            AND LEN(RecordFingerprintSha256) = 64
            AND RecordFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            """)),

        new(
            "AgentCommandApprovalOperatorCredentialRevocations",
            "CK_AgentCommandApprovalOperatorCredentialRevocations_CredentialIdSha256",
            NormalizePredicate("""
                DATALENGTH(CredentialIdSha256) = 64
                AND CredentialIdSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                """)),
        new(
            "AgentCommandApprovalOperatorCredentialRevocations",
            "CK_AgentCommandApprovalOperatorCredentialRevocations_ReasonCode",
            NormalizePredicate("""
                DATALENGTH(ReasonCode) BETWEEN 1 AND 128
                AND ReasonCode = LTRIM(RTRIM(ReasonCode))
                AND ReasonCode NOT LIKE '%[^a-z0-9._-]%' COLLATE Latin1_General_100_BIN2
                """)),
        new(
            "AgentCommandApprovalOperatorCredentialRevocations",
            "CK_AgentCommandApprovalOperatorCredentialRevocations_RevokedByActorSha256",
            NormalizePredicate("""
                DATALENGTH(RevokedByActorSha256) = 64
                AND RevokedByActorSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                """)),

        new("AgentCommandApprovalRequests", "CK_AgentCommandApprovalRequests_Status", "status>=0andstatus<=5"),
        new("AgentCommandApprovalRequests", "CK_AgentCommandApprovalRequests_SchemaVersions", NormalizePredicate("""
            ProjectScopeSchemaVersion = 1 AND
            RequestSchemaVersion = 1 AND
            CommandFingerprintSchemaVersion > 0 AND
            WorkspaceFingerprintSchemaVersion > 0 AND
            HardPolicySchemaVersion > 0 AND
            AuthorizationPolicySchemaVersion > 0 AND
            ExecutionEnvironmentSchemaVersion > 0 AND
            TargetEnvironmentSchemaVersion > 0 AND
            ToolArtifactSchemaVersion > 0
            """)),
        new("AgentCommandApprovalRequests", "CK_AgentCommandApprovalRequests_HashFormats", NormalizePredicate("""
            CommandFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            WorkspaceFingerprintSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            HardPolicySha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            AuthorizationPolicySha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ExecutionEnvironmentSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            TargetEnvironmentSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            ToolArtifactSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            OperationInputHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            (DecisionTicketHash IS NULL OR
                DecisionTicketHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2) AND
            (DecisionIdempotencyKeyHash IS NULL OR
                DecisionIdempotencyKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
            """)),
        new("AgentCommandApprovalRequests", "CK_AgentCommandApprovalRequests_OperatorScope", NormalizePredicate("""
            ProjectScopeSchemaVersion = 1 AND
            ProjectScopeSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2 AND
            (DecisionAuthorizationSha256 IS NULL OR
                DecisionAuthorizationSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
            """)),
        new("AgentCommandApprovalRequests", "CK_AgentCommandApprovalRequests_ReasonCodes", NormalizePredicate("""
            LEN(RequestReasonCode) > 0 AND
            RequestReasonCode NOT LIKE '%[^-a-z0-9._:]%' COLLATE Latin1_General_100_BIN2 AND
            (
                DecisionReasonCode IS NULL OR
                (
                    LEN(DecisionReasonCode) > 0 AND
                    DecisionReasonCode NOT LIKE '%[^-a-z0-9._:]%' COLLATE Latin1_General_100_BIN2
                )
            )
            """)),
        new("AgentCommandApprovalRequests", "CK_AgentCommandApprovalRequests_RequestWindow", NormalizePredicate("""
            RequestedAt < ExpiresAt AND UpdatedAt >= RequestedAt
            """)),
        new("AgentCommandApprovalRequests", "CK_AgentCommandApprovalRequests_Lifecycle", NormalizePredicate("""
            (
                Status = 0 AND
                DecisionAt IS NULL AND DecisionActor IS NULL AND DecisionReasonCode IS NULL AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                DecisionAuthorizationSha256 IS NULL AND
                ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
                ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL
            )
            OR
            (
                Status IN (1, 2) AND
                DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND DecisionAt <= ExpiresAt AND
                DecisionActor IS NOT NULL AND LEN(DecisionActor) > 0 AND DecisionReasonCode IS NOT NULL AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                DecisionAuthorizationSha256 IS NOT NULL AND
                ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
                ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
                UpdatedAt >= DecisionAt
            )
            OR
            (
                Status = 3 AND
                DecisionAt IS NOT NULL AND DecisionAt >= ExpiresAt AND
                DecisionActor IS NOT NULL AND DecisionActor = N'system' AND
                DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.expired' AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                DecisionAuthorizationSha256 IS NULL AND
                ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
                ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
                UpdatedAt >= DecisionAt
            )
            OR
            (
                Status = 4 AND
                DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND
                DecisionActor IS NOT NULL AND LEN(DecisionActor) > 0 AND DecisionReasonCode IS NOT NULL AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                DecisionAuthorizationSha256 IS NOT NULL AND
                ConsumedAt IS NOT NULL AND ConsumedAt >= DecisionAt AND ConsumedAt <= ExpiresAt AND
                ConsumedLeaseOwner IS NOT NULL AND LEN(ConsumedLeaseOwner) > 0 AND
                ConsumedFencingToken IS NOT NULL AND ConsumedFencingToken > 0 AND
                ConsumedDispatchCount IS NOT NULL AND ConsumedDispatchCount = 1 AND UpdatedAt >= ConsumedAt
            )
            OR
            (
                Status = 5 AND
                DecisionAt IS NOT NULL AND DecisionAt >= RequestedAt AND
                DecisionActor IS NOT NULL AND DecisionActor = N'system' AND
                DecisionReasonCode IS NOT NULL AND DecisionReasonCode = N'approval.job-cancelled' AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                DecisionAuthorizationSha256 IS NULL AND
                ConsumedAt IS NULL AND ConsumedLeaseOwner IS NULL AND
                ConsumedFencingToken IS NULL AND ConsumedDispatchCount IS NULL AND
                UpdatedAt >= DecisionAt
            )
            """)),
        new("AgentCommandApprovalEvents", "CK_AgentCommandApprovalEvents_Sequence", "approvalsequence>0"),
        new("AgentCommandApprovalEvents", "CK_AgentCommandApprovalEvents_Lifecycle", NormalizePredicate("""
            (
                EventType = N'Created' AND ApprovalSequence = 1 AND
                FromStatus IS NULL AND ToStatus = 0 AND
                Actor IS NOT NULL AND LEN(Actor) > 0 AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                LeaseOwner IS NOT NULL AND LEN(LeaseOwner) > 0 AND
                FencingToken IS NOT NULL AND FencingToken > 0 AND
                WorkerVersion IS NOT NULL AND LEN(WorkerVersion) > 0
            )
            OR
            (
                EventType = N'Granted' AND ApprovalSequence = 2 AND
                FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 1 AND
                Actor IS NOT NULL AND LEN(Actor) > 0 AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
            )
            OR
            (
                EventType = N'Denied' AND ApprovalSequence = 2 AND
                FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 2 AND
                Actor IS NOT NULL AND LEN(Actor) > 0 AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
            )
            OR
            (
                EventType = N'Expired' AND ApprovalSequence = 2 AND
                FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 3 AND
                ReasonCode = N'approval.expired' AND Actor IS NOT NULL AND Actor = N'system' AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
            )
            OR
            (
                EventType = N'Cancelled' AND ApprovalSequence = 2 AND
                FromStatus IS NOT NULL AND FromStatus = 0 AND ToStatus = 5 AND
                ReasonCode = N'approval.job-cancelled' AND Actor IS NOT NULL AND Actor = N'system' AND
                DecisionTicketHash IS NULL AND DecisionIdempotencyKeyHash IS NULL AND
                LeaseOwner IS NULL AND FencingToken IS NULL AND WorkerVersion IS NULL
            )
            OR
            (
                EventType = N'Consumed' AND ApprovalSequence = 3 AND
                FromStatus IS NOT NULL AND FromStatus = 1 AND ToStatus = 4 AND
                ReasonCode = N'approval.consumed' AND
                Actor IS NOT NULL AND LEN(Actor) > 0 AND
                DecisionIdempotencyKeyHash IS NOT NULL AND
                LeaseOwner IS NOT NULL AND LEN(LeaseOwner) > 0 AND
                FencingToken IS NOT NULL AND FencingToken > 0 AND
                WorkerVersion IS NOT NULL AND LEN(WorkerVersion) > 0
            )
            """)),
        new("AgentCommandApprovalEvents", "CK_AgentCommandApprovalEvents_ReasonCode", NormalizePredicate("""
            LEN(ReasonCode) > 0 AND
            ReasonCode NOT LIKE '%[^-a-z0-9._:]%' COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentCommandApprovalEvents", "CK_AgentCommandApprovalEvents_Digests", NormalizePredicate("""
            (
                Actor IS NULL OR Actor = N'system' OR
                (
                    DATALENGTH(Actor) = 128 AND
                    Actor NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
                )
            ) AND
            (
                DecisionTicketHash IS NULL OR
                DecisionTicketHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            ) AND
            (
                DecisionIdempotencyKeyHash IS NULL OR
                DecisionIdempotencyKeyHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            )
            """)),
        new("AgentActionOperationEvents", "CK_AgentActionOperationEvents_Sequence", "operationsequence>0"),
        new("AgentActionOperationEvents", "CK_AgentActionOperationEvents_Fencing", "fencingtoken>=0"),
        new("AgentActionObservations", "CK_AgentActionObservations_Sequence", "observationsequence=1"),
        new("AgentActionObservations", "CK_AgentActionObservations_ReceiptSchemaVersion", "receiptschemaversion>0"),
        new("AgentActionObservations", "CK_AgentActionObservations_Fencing", "fencingtoken>0"),
        new("AgentActionObservations", "CK_AgentActionObservations_ReceiptSize", "datalengthreceiptjson<=4000000"),
        new("AgentActionObservations", "CK_AgentActionObservations_WriterArtifactIdentity", NormalizePredicate("""
            (WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NULL) OR
            (WriterArtifactSchemaVersion IS NOT NULL AND WriterArtifactSha256 IS NOT NULL AND
                WriterArtifactSchemaVersion = 1 AND
                WriterArtifactSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2)
            """)),
        new("AgentLlmOperations", "CK_AgentLlmOperations_Status", "status>=0andstatus<=5"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_ResponseContractVersion", "responsecontractversion>0"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_AuthorizedDispatches", "authorizeddispatches>=0"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_WinnerRange", "winnerdispatchnoisnullorwinnerdispatchno>0andwinnerdispatchno<=authorizeddispatches"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_Fencing", "lastfencingtoken>0"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_PreparedCount", "status<>0orauthorizeddispatches=0"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_ParsedResponseSize", "parsedresponseisnullordatalengthparsedresponse<=4000000"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_VerifiedPayload", "status=3andwinnerdispatchnoisnotnullandparsedresponseisnotnullandparsedresponsehashisnotnullandverifiedatisnotnullorstatus<>3andwinnerdispatchnoisnullandparsedresponseisnullandparsedresponsehashisnullandverifiedatisnull"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_FailedState", "status=4andfailureclassisnotnullanderrorcodeisnotnullandfailedatisnotnullorstatus<>4andfailureclassisnullanderrorcodeisnullandfailedatisnull"),
        new("AgentLlmOperations", "CK_AgentLlmOperations_ManualRecoveryState", "status=5andmanualrecoveryreasoncodeisnotnullandmanualrecoveryatisnotnullorstatus<>5andmanualrecoveryreasoncodeisnullandmanualrecoveryatisnull"),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_DispatchNo", "dispatchno>0"),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_Status", "status>=0andstatus<=5"),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_Fencing", "lastfencingtoken>0"),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_RawResponseSize", "rawresponseisnullordatalengthrawresponse<=4000000"),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_RawState", NormalizePredicate("""
            (Status IN (1, 2, 3) AND RawResponse IS NOT NULL AND RawResponseHash IS NOT NULL) OR
            (Status IN (0, 4, 5) AND RawResponse IS NULL AND RawResponseHash IS NULL)
            """)),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_FailureState", NormalizePredicate("""
            (Status IN (3, 4, 5) AND FailureClass IS NOT NULL AND ErrorCode IS NOT NULL) OR
            (Status IN (0, 1, 2) AND FailureClass IS NULL AND ErrorCode IS NULL)
            """)),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_ObservedState", "status=0andobservedatisnullorstatus<>0andobservedatisnotnull"),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_CompletedState", NormalizePredicate("""
            (Status IN (0, 1) AND CompletedAt IS NULL) OR
            (Status IN (2, 3, 4, 5) AND CompletedAt IS NOT NULL)
            """)),
        new("AgentLlmDispatchAttempts", "CK_AgentLlmDispatchAttempts_TokenAccounting", NormalizePredicate("""
            (LlmTokenAccountingVersion = 0 AND
                TokenAccountingState IS NULL AND
                ReservedInputTokens IS NULL AND ReservedOutputTokens IS NULL AND ReservedTotalTokens IS NULL AND
                InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                TokenUsageSettledAt IS NULL) OR
            (LlmTokenAccountingVersion = 1 AND
                TokenAccountingState IN (0, 1, 2) AND
                ReservedInputTokens >= 0 AND ReservedOutputTokens >= 0 AND ReservedTotalTokens > 0 AND
                ReservedInputTokens <= ReservedTotalTokens AND
                ReservedOutputTokens = ReservedTotalTokens - ReservedInputTokens AND
                (
                    (TokenAccountingState = 0 AND Status IN (0, 4, 5) AND
                        InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                        TokenUsageSettledAt IS NULL) OR
                    (TokenAccountingState = 1 AND Status IN (1, 2, 3, 4) AND
                        InputTokens IS NOT NULL AND OutputTokens IS NOT NULL AND TotalTokens IS NOT NULL AND
                        InputTokens >= 0 AND OutputTokens >= 0 AND TotalTokens >= 0 AND
                        InputTokens <= TotalTokens AND OutputTokens = TotalTokens - InputTokens AND
                        InputTokens <= ReservedInputTokens AND OutputTokens <= ReservedOutputTokens AND
                        TotalTokens <= ReservedTotalTokens AND TokenUsageSettledAt IS NOT NULL) OR
                    (TokenAccountingState = 2 AND Status = 4 AND
                        InputTokens IS NULL AND OutputTokens IS NULL AND TotalTokens IS NULL AND
                        TokenUsageSettledAt IS NULL AND
                        ((FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_buffer_admission' AND
                          ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_buffer_unavailable') OR
                         (FailureClass COLLATE Latin1_General_100_BIN2 = N'local_request_body_limit' AND
                          ErrorCode COLLATE Latin1_General_100_BIN2 = N'request_body_too_large')))
                ))
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_Contract", NormalizePredicate("""
            RecoveryContractVersion = 1 AND HandlerVersion = N'semantic-kernel-json/v10'
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_OperationInputHash", NormalizePredicate("""
            DATALENGTH(OperationInputHash) = 64 AND
            OperationInputHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_RequestHash", NormalizePredicate("""
            DATALENGTH(RequestHash) = 64 AND
            RequestHash NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_DispatchNo", "dispatchno>0"),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_Fencing", NormalizePredicate("""
            ExpectedRunAttemptFencingToken > 0 AND ExpectedDispatchFencingToken > 0
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_Reservation", NormalizePredicate("""
            ReservedInputTokens >= 0 AND ReservedOutputTokens >= 0 AND ReservedTotalTokens > 0 AND
            ReservedInputTokens <= ReservedTotalTokens AND
            ReservedOutputTokens = ReservedTotalTokens - ReservedInputTokens AND
            RunReservedInputTokensBefore >= ReservedInputTokens AND
            RunReservedOutputTokensBefore >= ReservedOutputTokens AND
            RunReservedTotalTokensBefore >= ReservedTotalTokens AND
            RunReservedInputTokensAfter = RunReservedInputTokensBefore - ReservedInputTokens AND
            RunReservedOutputTokensAfter = RunReservedOutputTokensBefore - ReservedOutputTokens AND
            RunReservedTotalTokensAfter = RunReservedTotalTokensBefore - ReservedTotalTokens AND
            RunReservedInputTokensBefore <= RunReservedTotalTokensBefore AND
            RunReservedOutputTokensBefore = RunReservedTotalTokensBefore - RunReservedInputTokensBefore AND
            RunReservedInputTokensAfter <= RunReservedTotalTokensAfter AND
            RunReservedOutputTokensAfter = RunReservedTotalTokensAfter - RunReservedInputTokensAfter
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_Failure", NormalizePredicate("""
            (FailureClass = N'local_request_buffer_admission' AND ErrorCode = N'request_buffer_unavailable') OR
            (FailureClass = N'local_request_body_limit' AND ErrorCode = N'request_body_too_large')
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_ApprovalEvidenceSha256", NormalizePredicate("""
            DATALENGTH(ApprovalEvidenceSha256) = 64 AND
            ApprovalEvidenceSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_ChangeTicketSha256", NormalizePredicate("""
            DATALENGTH(ChangeTicketSha256) = 64 AND
            ChangeTicketSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_ActorSha256", NormalizePredicate("""
            DATALENGTH(ActorSha256) = 64 AND
            ActorSha256 NOT LIKE '%[^0-9a-f]%' COLLATE Latin1_General_100_BIN2
            """)),
        new("AgentLlmTokenReservationRecoveries", "CK_AgentLlmTokenReservationRecoveries_ApprovalWindow", NormalizePredicate("""
            ApprovalIssuedAt <= AppliedAt AND
            AppliedAt < ApprovalExpiresAt AND
            ApprovalExpiresAt <= DATEADD(SECOND, 86400, ApprovalIssuedAt)
            """))
    ];

    private static readonly DefaultConstraintSpecification[] RequiredDefaults =
    [
        new("AgentRunAttempts", "DF_AgentRunAttempts_MaxLlmDispatches", "MaxLlmDispatches", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_AuthorizedLlmDispatches", "AuthorizedLlmDispatches", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_LlmTokenAccountingVersion", "LlmTokenAccountingVersion", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_MaxLlmInputTokens", "MaxLlmInputTokens", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_MaxLlmOutputTokens", "MaxLlmOutputTokens", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_MaxLlmTotalTokens", "MaxLlmTotalTokens", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_ReservedLlmInputTokens", "ReservedLlmInputTokens", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_ReservedLlmOutputTokens", "ReservedLlmOutputTokens", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_ReservedLlmTotalTokens", "ReservedLlmTotalTokens", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_ConsumedLlmInputTokens", "ConsumedLlmInputTokens", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_ConsumedLlmOutputTokens", "ConsumedLlmOutputTokens", "0"),
        new("AgentRunAttempts", "DF_AgentRunAttempts_ConsumedLlmTotalTokens", "ConsumedLlmTotalTokens", "0"),
        new("AgentLlmDispatchAttempts", "DF_AgentLlmDispatchAttempts_LlmTokenAccountingVersion", "LlmTokenAccountingVersion", "0"),
        new(
            "AgentCommandApprovalOperatorCredentialRevocations",
            "DF_AgentCommandApprovalOperatorCredentialRevocations_RevokedAtUtc",
            "RevokedAtUtc",
            NormalizePredicate("SYSUTCDATETIME()"))
    ];
    private static readonly ForeignKeySpecification[] RequiredForeignKeys =
    [
        new(
            "AgentJobDecisionIdempotencyLedger", "FK_AgentJobDecisionIdempotencyLedger_AgentJobs",
            ["JobId"], "agent", "AgentJobs", ["JobId"], DeleteAction: 1),
        new("AgentRunAttempts", "FK_AgentRunAttempts_AgentJobs", "JobId", "agent", "AgentJobs", "JobId"),
        new("AgentWorkspaceCheckpoints", "FK_AgentWorkspaceCheckpoints_RunAttempt", "RunAttemptId", "agent", "AgentRunAttempts", "RunAttemptId"),
        new("AgentWorkspaceCheckpoints", "FK_AgentWorkspaceCheckpoints_Job", "JobId", "agent", "AgentJobs", "JobId"),
        new("AgentDeveloperSessionCheckpoints", "FK_AgentDeveloperSessionCheckpoints_RunAttempt", "RunAttemptId", "agent", "AgentRunAttempts", "RunAttemptId"),
        new("AgentDeveloperSessionCheckpoints", "FK_AgentDeveloperSessionCheckpoints_Job", "JobId", "agent", "AgentJobs", "JobId"),
        new("AgentDeveloperSessionCheckpoints", "FK_AgentDeveloperSessionCheckpoints_ParentWorkspace", "ParentWorkspaceId", "agent", "AgentWorkspaceCheckpoints", "WorkspaceId"),
        new(
            "AgentDeveloperSessionResults", "FK_AgentDeveloperSessionResults_CheckpointGeneration",
            ["SessionId", "SessionGeneration"], "agent", "AgentDeveloperSessionCheckpoints",
            ["SessionId", "SessionGeneration"]),
        new("AgentDeveloperSessionSteps", "FK_AgentDeveloperSessionSteps_Session", "SessionId", "agent", "AgentDeveloperSessionCheckpoints", "SessionId"),
        new("AgentSourceIntegrations", "FK_AgentSourceIntegrations_RunAttempt", "RunAttemptId", "agent", "AgentRunAttempts", "RunAttemptId"),
        new("AgentSourceIntegrations", "FK_AgentSourceIntegrations_Job", "JobId", "agent", "AgentJobs", "JobId"),
        new("AgentNodeExecutions", "FK_AgentNodeExecutions_RunAttempt", "RunAttemptId", "agent", "AgentRunAttempts", "RunAttemptId"),
        new("AgentActionOperations", "FK_AgentActionOperations_NodeExecution", "NodeExecutionId", "agent", "AgentNodeExecutions", "NodeExecutionId"),
        new(
            "AgentJobCancellationRequests", "FK_AgentJobCancellationRequests_AgentJobs",
            ["JobId"], "agent", "AgentJobs", ["JobId"], DeleteAction: 1),
        new("AgentCommandApprovalRequests", "FK_AgentCommandApprovalRequests_Job", "JobId", "agent", "AgentJobs", "JobId"),
        new("AgentCommandApprovalRequests", "FK_AgentCommandApprovalRequests_RunAttempt", "RunAttemptId", "agent", "AgentRunAttempts", "RunAttemptId"),
        new("AgentCommandApprovalRequests", "FK_AgentCommandApprovalRequests_Operation", "OperationId", "agent", "AgentActionOperations", "OperationId"),
        new(
            "AgentCommandApprovalRequests", "FK_AgentCommandApprovalRequests_RunScope",
            ["RunAttemptId", "JobId", "RunId"], "agent", "AgentRunAttempts",
            ["RunAttemptId", "JobId", "RunId"]),
        new(
            "AgentCommandApprovalRequests", "FK_AgentCommandApprovalRequests_NodeScope",
            ["NodeExecutionId", "RunAttemptId"], "agent", "AgentNodeExecutions",
            ["NodeExecutionId", "RunAttemptId"]),
        new(
            "AgentCommandApprovalRequests", "FK_AgentCommandApprovalRequests_OperationScope",
            ["OperationId", "NodeExecutionId"], "agent", "AgentActionOperations",
            ["OperationId", "NodeExecutionId"]),
        new(
            "AgentCommandApprovalEvents", "FK_AgentCommandApprovalEvents_RequestScope",
            ["ApprovalId", "JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId"],
            "agent", "AgentCommandApprovalRequests",
            ["ApprovalId", "JobId", "RunId", "RunAttemptId", "NodeExecutionId", "OperationId"]),
        new("AgentActionOperationEvents", "FK_AgentActionOperationEvents_Operation", "OperationId", "agent", "AgentActionOperations", "OperationId"),
        new("AgentActionObservations", "FK_AgentActionObservations_Operation", "OperationId", "agent", "AgentActionOperations", "OperationId"),
        new("AgentLlmOperations", "FK_AgentLlmOperations_RunAttempt", "RunAttemptId", "agent", "AgentRunAttempts", "RunAttemptId"),
        new("AgentLlmDispatchAttempts", "FK_AgentLlmDispatchAttempts_Operation", "OperationId", "agent", "AgentLlmOperations", "OperationId"),
        new("AgentLlmTokenReservationRecoveries", "FK_AgentLlmTokenReservationRecoveries_RunAttempt",
            "RunAttemptId", "agent", "AgentRunAttempts", "RunAttemptId"),
        new("AgentLlmTokenReservationRecoveries", "FK_AgentLlmTokenReservationRecoveries_Dispatch",
            ["OperationId", "DispatchNo"], "agent", "AgentLlmDispatchAttempts", ["OperationId", "DispatchNo"])
    ];

    public static async Task ValidateAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        await ValidateTablesAsync(connection, errors, cancellationToken);
        await ValidateProceduresAsync(connection, errors, cancellationToken);
        await ValidateTriggersAsync(connection, errors, cancellationToken);
        await ValidateColumnsAsync(connection, errors, cancellationToken);
        await ValidateIndexesAsync(connection, errors, cancellationToken);
        await ValidateChecksAsync(connection, errors, cancellationToken);
        await ValidateDefaultsAsync(connection, errors, cancellationToken);
        await ValidateForeignKeysAsync(connection, errors, cancellationToken);

        if (errors.Count == 0) return;
        throw new InvalidOperationException(
            "SQL Server action journal schema is incompatible. Apply docs/sql-server-schema.sql before startup. " +
            string.Join("; ", errors));
    }

    private static async Task ValidateTablesAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.name
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            WHERE s.name = N'agent';
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) actual.Add(reader.GetString(0));

        foreach (var table in RequiredTables)
        {
            if (!actual.Contains(table)) errors.Add($"missing TABLE:agent.{table}");
        }
    }

    private static void ValidateRequiredProcedureDefinitionContracts(ICollection<string> errors)
    {
        var requiredProcedures = RequiredProcedures.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requiredProcedures.Count != RequiredProcedures.Length)
            errors.Add("required PROCEDURE contract contains duplicate procedure names");

        foreach (var procedure in RequiredProcedures)
        {
            if (!RequiredProcedureDefinitionFragments.TryGetValue(procedure, out var fragments) ||
                fragments.Length == 0)
            {
                errors.Add($"PROCEDURE:agent.{procedure} has no required definition contract");
            }
        }

        foreach (var procedure in RequiredProcedureDefinitionFragments.Keys)
        {
            if (!requiredProcedures.Contains(procedure))
                errors.Add($"unexpected PROCEDURE definition contract:agent.{procedure}");
        }
    }

    private static async Task ValidateProceduresAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        ValidateRequiredProcedureDefinitionContracts(errors);

        var actual = new Dictionary<string, ProcedureDefinition>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.name, module.definition, module.execute_as_principal_id
            FROM sys.schemas AS s
            INNER JOIN sys.procedures AS p ON p.schema_id = s.schema_id
            LEFT JOIN sys.sql_modules AS module ON module.object_id = p.object_id
            WHERE s.name = N'agent';
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual[reader.GetString(0)] = new(
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2));
        }

        foreach (var procedure in RequiredProcedures)
        {
            if (!actual.TryGetValue(procedure, out var found))
            {
                errors.Add($"missing PROCEDURE:agent.{procedure}");
                continue;
            }

            if (found.ExecuteAsPrincipalId is not null)
                errors.Add($"PROCEDURE:agent.{procedure} must execute as CALLER");

            var fragments = RequiredProcedureDefinitionFragments.TryGetValue(procedure, out var configuredFragments)
                ? configuredFragments
                : [];
            if (fragments.Length == 0)
                errors.Add($"PROCEDURE:agent.{procedure} has no required definition fragments");

            if (string.IsNullOrWhiteSpace(found.Definition))
            {
                errors.Add($"PROCEDURE:agent.{procedure} definition is unavailable");
                continue;
            }

            var normalizedDefinition = NormalizeSqlModuleDefinition(found.Definition);
            foreach (var fragment in fragments)
            {
                var normalizedFragment = NormalizeSqlModuleDefinition(fragment);
                if (!ContainsNormalizedSqlFragment(normalizedDefinition, normalizedFragment))
                    errors.Add($"PROCEDURE:agent.{procedure} definition is missing required fragment: {fragment}");
            }

            if (ForbiddenProcedureDefinitionFragments.TryGetValue(procedure, out var forbiddenFragments))
            {
                foreach (var fragment in forbiddenFragments)
                {
                    var normalizedFragment = NormalizeSqlModuleDefinition(fragment);
                    if (ContainsNormalizedSqlFragment(normalizedDefinition, normalizedFragment))
                        errors.Add($"PROCEDURE:agent.{procedure} definition contains forbidden fragment: {fragment}");
                }
            }

            if (ContainsExecuteAs(normalizedDefinition))
                errors.Add($"PROCEDURE:agent.{procedure} must not use EXECUTE AS");
            if (ContainsDynamicSql(normalizedDefinition))
                errors.Add($"PROCEDURE:agent.{procedure} must not use dynamic SQL");
        }
    }

    private static async Task ValidateTriggersAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, TriggerDefinition>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT table_value.name, trigger_value.name,
                   trigger_value.is_disabled, trigger_value.is_not_for_replication,
                   trigger_value.is_instead_of_trigger, module.definition,
                   module.execute_as_principal_id
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.triggers AS trigger_value ON trigger_value.parent_id = table_value.object_id
            LEFT JOIN sys.sql_modules AS module ON module.object_id = trigger_value.object_id
            WHERE schema_value.name = N'agent'
              AND trigger_value.parent_class = 1;

            SELECT table_value.name, trigger_value.name, trigger_event.type_desc
            FROM sys.schemas AS schema_value
            INNER JOIN sys.tables AS table_value ON table_value.schema_id = schema_value.schema_id
            INNER JOIN sys.triggers AS trigger_value ON trigger_value.parent_id = table_value.object_id
            INNER JOIN sys.trigger_events AS trigger_event
                ON trigger_event.object_id = trigger_value.object_id
            WHERE schema_value.name = N'agent'
              AND trigger_value.parent_class = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual[$"{reader.GetString(0)}.{reader.GetString(1)}"] = new(
                reader.GetBoolean(2),
                reader.GetBoolean(3),
                reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6));
        }

        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = $"{reader.GetString(0)}.{reader.GetString(1)}";
                if (actual.TryGetValue(key, out var trigger))
                    trigger.Events.Add(reader.GetString(2));
            }
        }

        foreach (var expected in RequiredTriggers)
        {
            var key = $"{expected.Table}.{expected.Name}";
            if (!actual.TryGetValue(key, out var found))
            {
                errors.Add($"missing TRIGGER:agent.{expected.Name} on agent.{expected.Table}");
                continue;
            }

            if (found.Disabled || found.NotForReplication || found.InsteadOf)
                errors.Add($"TRIGGER:agent.{expected.Name} has an incompatible execution state");
            if (found.ExecuteAsPrincipalId is not null)
                errors.Add($"TRIGGER:agent.{expected.Name} must execute as CALLER");
            if (!found.Events.SetEquals(expected.RequiredEvents))
            {
                errors.Add(
                    $"TRIGGER:agent.{expected.Name} has an incompatible event set: expected " +
                    $"[{string.Join(", ", expected.RequiredEvents)}], actual " +
                    $"[{string.Join(", ", found.Events.Order(StringComparer.OrdinalIgnoreCase))}]");
            }
            if (string.IsNullOrWhiteSpace(found.Definition))
            {
                errors.Add($"TRIGGER:agent.{expected.Name} definition is unavailable");
                continue;
            }

            var normalizedDefinition = NormalizeSqlModuleDefinition(found.Definition);
            foreach (var fragment in expected.RequiredDefinitionFragments)
            {
                var normalizedFragment = NormalizeSqlModuleDefinition(fragment);
                if (!ContainsNormalizedSqlFragment(normalizedDefinition, normalizedFragment))
                    errors.Add($"TRIGGER:agent.{expected.Name} definition is missing required fragment: {fragment}");
            }

            if (!MatchesReviewedTriggerDefinition(
                    normalizedDefinition,
                    NormalizeSqlModuleDefinition(expected.ReviewedDefinition)))
            {
                errors.Add(CreateTriggerDefinitionMismatchMessage(
                    expected.Name,
                    NormalizeSqlModuleDefinition(expected.ReviewedDefinition),
                    normalizedDefinition));
            }

            if (ContainsExecuteAs(normalizedDefinition))
                errors.Add($"TRIGGER:agent.{expected.Name} must not use EXECUTE AS");
            if (ContainsDynamicSql(normalizedDefinition))
                errors.Add($"TRIGGER:agent.{expected.Name} must not use dynamic SQL");
        }
    }

    private static bool MatchesReviewedTriggerDefinition(string actual, string reviewed)
    {
        if (string.Equals(actual, reviewed, StringComparison.Ordinal)) return true;

        // SQL Server stores the applied CREATE/ALTER form of CREATE OR ALTER TRIGGER.
        // Only that leading declaration may differ; every remaining token must match exactly.
        const string reviewedPrefix = "create\u001for\u001falter\u001ftrigger\u001f";
        const string createPrefix = "create\u001ftrigger\u001f";
        const string alterPrefix = "alter\u001ftrigger\u001f";
        if (!reviewed.StartsWith(reviewedPrefix, StringComparison.Ordinal) || reviewed.Length <= reviewedPrefix.Length)
            return false;
        var actualPrefixLength = actual.StartsWith(createPrefix, StringComparison.Ordinal) ? createPrefix.Length :
            actual.StartsWith(alterPrefix, StringComparison.Ordinal) ? alterPrefix.Length : 0;
        return actualPrefixLength != 0 &&
            actual.AsSpan(actualPrefixLength).SequenceEqual(reviewed.AsSpan(reviewedPrefix.Length));
    }

    private static string CreateTriggerDefinitionMismatchMessage(
        string triggerName,
        string normalizedReviewedDefinition,
        string normalizedActualDefinition)
    {
        // Diagnostic metadata only: never echo SQL tokens, literals or comments from the database.
        // The caller retains the exact ordinal canonical comparison and every other trigger check.
        var reviewed = normalizedReviewedDefinition.AsSpan();
        var actual = normalizedActualDefinition.AsSpan();
        var reviewedTokens = reviewed.Split(SqlModuleTokenSeparator);
        var actualTokens = actual.Split(SqlModuleTokenSeparator);
        var reviewedCount = 0;
        var actualCount = 0;
        var firstDifference = 0;
        var tokenIndex = 0;
        while (true)
        {
            var hasReviewed = reviewedTokens.MoveNext() && !reviewed.IsEmpty;
            var hasActual = actualTokens.MoveNext() && !actual.IsEmpty;
            if (!hasReviewed && !hasActual) break;
            tokenIndex++;
            if (hasReviewed) reviewedCount++;
            if (hasActual) actualCount++;
            if (firstDifference == 0 &&
                (!hasReviewed || !hasActual || !reviewed[reviewedTokens.Current].SequenceEqual(actual[actualTokens.Current])))
                firstDifference = tokenIndex;
        }

        var reviewedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedReviewedDefinition)));
        var actualHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedActualDefinition)));
        var counts = FormattableString.Invariant(
            $"reviewed_tokens={reviewedCount}; actual_tokens={actualCount}; first_difference_token={firstDifference}");
        return $"TRIGGER:agent.{triggerName} definition does not match the reviewed canonical definition; " +
            $"diagnostic[v1 reviewed_sha256={reviewedHash}; actual_sha256={actualHash}; " +
            $"reviewed_declaration={DescribeSqlTriggerDeclaration(normalizedReviewedDefinition)}; " +
            $"actual_declaration={DescribeSqlTriggerDeclaration(normalizedActualDefinition)}; {counts}]";
    }

    private static string DescribeSqlTriggerDeclaration(string normalizedDefinition)
    {
        if (normalizedDefinition.StartsWith("create\u001for\u001falter\u001ftrigger\u001f", StringComparison.Ordinal))
            return "create-or-alter";
        if (normalizedDefinition.StartsWith("create\u001ftrigger\u001f", StringComparison.Ordinal))
            return "create";
        if (normalizedDefinition.StartsWith("alter\u001ftrigger\u001f", StringComparison.Ordinal))
            return "alter";
        return "other";
    }

    private static string NormalizeSqlModuleDefinition(string definition)
    {
        var normalized = new StringBuilder(definition.Length);
        var blockCommentDepth = 0;
        var inLineComment = false;

        for (var index = 0; index < definition.Length; index++)
        {
            var character = definition[index];
            var next = index + 1 < definition.Length ? definition[index + 1] : '\0';

            if (inLineComment)
            {
                if (character is '\r' or '\n') inLineComment = false;
                continue;
            }

            if (blockCommentDepth > 0)
            {
                if (character == '/' && next == '*')
                {
                    blockCommentDepth++;
                    index++;
                }
                else if (character == '*' && next == '/')
                {
                    blockCommentDepth--;
                    index++;
                }
                continue;
            }

            if (character == '-' && next == '-')
            {
                inLineComment = true;
                index++;
                continue;
            }
            if (character == '/' && next == '*')
            {
                blockCommentDepth = 1;
                index++;
                continue;
            }
            if (char.IsWhiteSpace(character)) continue;

            if ((character is 'n' or 'N') && next == '\'')
            {
                var token = new StringBuilder();
                token.Append('n');
                index = AppendSqlStringToken(definition, index + 1, token);
                AppendSqlModuleToken(normalized, token.ToString());
                continue;
            }
            if (character == '\'')
            {
                var token = new StringBuilder();
                index = AppendSqlStringToken(definition, index, token);
                AppendSqlModuleToken(normalized, token.ToString());
                continue;
            }
            if (IsSqlIdentifierCharacter(character))
            {
                var token = new StringBuilder();
                do
                {
                    token.Append(char.ToLowerInvariant(definition[index]));
                    index++;
                }
                while (index < definition.Length && IsSqlIdentifierCharacter(definition[index]));
                index--;
                AppendSqlModuleToken(normalized, token.ToString());
                continue;
            }
            if (character == '[')
            {
                var token = new StringBuilder();
                for (; index < definition.Length; index++)
                {
                    character = definition[index];
                    token.Append(char.ToLowerInvariant(character));
                    if (character != ']') continue;
                    if (index + 1 < definition.Length && definition[index + 1] == ']')
                    {
                        token.Append(']');
                        index++;
                        continue;
                    }
                    break;
                }
                AppendSqlModuleToken(normalized, token.ToString());
                continue;
            }

            var operatorLength = GetSqlOperatorLength(definition, index);
            AppendSqlModuleToken(normalized, definition.Substring(index, operatorLength).ToLowerInvariant());
            index += operatorLength - 1;
        }

        return normalized.ToString();
    }

    private static int AppendSqlStringToken(string definition, int start, StringBuilder token)
    {
        token.Append(definition[start]);
        for (var index = start + 1; index < definition.Length; index++)
        {
            var character = definition[index];
            token.Append(character);
            if (character != '\'') continue;
            if (index + 1 < definition.Length && definition[index + 1] == '\'')
            {
                token.Append(definition[++index]);
                continue;
            }
            return index;
        }

        return definition.Length - 1;
    }

    private static void AppendSqlModuleToken(StringBuilder normalized, string token)
    {
        if (normalized.Length > 0) normalized.Append(SqlModuleTokenSeparator);
        normalized.Append(token);
    }

    private static bool IsSqlIdentifierCharacter(char character) =>
        char.IsLetterOrDigit(character) || character is '_' or '@' or '#' or '$';

    private static int GetSqlOperatorLength(string definition, int index)
    {
        if (index + 1 >= definition.Length) return 1;
        return (definition[index], definition[index + 1]) switch
        {
            ('<', '=') or ('>', '=') or ('<', '>') or ('!', '=') or ('!', '<') or ('!', '>') or
            ('+', '=') or ('-', '=') or ('*', '=') or ('/', '=') or ('%', '=') or ('&', '=') or
            ('^', '=') or ('|', '=') or ('|', '|') or (':', ':') => 2,
            _ => 1
        };
    }

    private static bool ContainsNormalizedSqlFragment(
        string normalizedDefinition,
        string normalizedFragment)
    {
        if (string.IsNullOrEmpty(normalizedDefinition) || string.IsNullOrEmpty(normalizedFragment))
            return false;

        var boundedDefinition = $"{SqlModuleTokenSeparator}{normalizedDefinition}{SqlModuleTokenSeparator}";
        var boundedFragment = $"{SqlModuleTokenSeparator}{normalizedFragment}{SqlModuleTokenSeparator}";
        return boundedDefinition.Contains(boundedFragment, StringComparison.Ordinal);
    }

    private static bool ContainsExecuteAs(string normalizedDefinition)
    {
        var tokens = normalizedDefinition.Split(
            SqlModuleTokenSeparator,
            StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index + 1 < tokens.Length; index++)
        {
            if (tokens[index] == "execute" && tokens[index + 1] == "as")
                return true;
        }

        return false;
    }

    private static bool ContainsDynamicSql(string normalizedDefinition)
    {
        var tokens = normalizedDefinition.Split(
            SqlModuleTokenSeparator,
            StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < tokens.Length; index++)
        {
            if (IsSqlIdentifierToken(tokens[index], "sp_executesql"))
                return true;

            if (tokens[index] is not ("exec" or "execute") || index + 1 >= tokens.Length)
                continue;

            var next = tokens[index + 1];
            if (next == "(" || next.StartsWith('@'))
                return true;
        }

        return false;
    }

    private static bool IsSqlIdentifierToken(string token, string expected)
    {
        if (string.Equals(token, expected, StringComparison.Ordinal))
            return true;
        if (token.Length < 2 || token[0] != '[' || token[^1] != ']')
            return false;

        var unescaped = token[1..^1].Replace("]]", "]", StringComparison.Ordinal);
        return string.Equals(unescaped, expected, StringComparison.Ordinal);
    }

    private static async Task ValidateColumnsAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, ColumnSpecification>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.name, c.name, ty.name, c.max_length, c.scale, c.is_nullable, c.is_identity, c.collation_name
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.columns AS c ON c.object_id = t.object_id
            INNER JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
            WHERE s.name = N'agent';
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var specification = new ColumnSpecification(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt16(3),
                reader.GetByte(4),
                reader.GetBoolean(5),
                reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetString(7));
            actual[$"{specification.Table}.{specification.Column}"] = specification;
        }

        foreach (var expected in RequiredColumns)
        {
            if (!actual.TryGetValue($"{expected.Table}.{expected.Column}", out var found))
            {
                errors.Add($"missing agent.{expected.Table}.{expected.Column}");
                continue;
            }

            if (!expected.Matches(found))
                errors.Add($"agent.{expected.Table}.{expected.Column} expected {expected.Description}, actual {found.Description}");
        }
    }

    private static async Task ValidateIndexesAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, MutableIndex>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.name, i.name, i.is_unique, i.is_primary_key, i.type,
                   i.is_disabled, i.is_hypothetical, i.ignore_dup_key,
                   ic.key_ordinal, ic.is_descending_key, ic.is_included_column, c.name,
                   i.has_filter, i.filter_definition
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.indexes AS i ON i.object_id = t.object_id
            INNER JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE s.name = N'agent'
              AND i.name IS NOT NULL
            ORDER BY t.name, i.name, ic.key_ordinal, ic.index_column_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = $"{reader.GetString(0)}.{reader.GetString(1)}";
            if (!actual.TryGetValue(key, out var index))
            {
                index = new MutableIndex(
                    reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                    reader.GetByte(4), reader.GetBoolean(5), reader.GetBoolean(6), reader.GetBoolean(7),
                    reader.GetBoolean(12), reader.IsDBNull(13) ? null : reader.GetString(13));
                actual.Add(key, index);
            }

            var column = new IndexColumn(
                reader.GetString(11), reader.GetByte(8), reader.GetBoolean(9), reader.GetBoolean(10));
            index.Columns.Add(column);
        }

        foreach (var expected in RequiredIndexes)
        {
            if (!actual.TryGetValue($"{expected.Table}.{expected.Name}", out var found))
            {
                errors.Add($"missing INDEX:{expected.Table}:{expected.Name}");
                continue;
            }

            var keyColumns = found.Columns.Where(column => !column.Included).OrderBy(column => column.Ordinal).ToArray();
            var included = found.Columns.Where(column => column.Included).Select(column => column.Name)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            var expectedIncluded = expected.IncludedColumns.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            var normalizedFilterDefinition = found.FilterDefinition is null
                ? null
                : NormalizePredicate(found.FilterDefinition);
            if (found.Unique != expected.Unique || found.PrimaryKey != expected.PrimaryKey ||
                found.Type != expected.Type || found.Disabled || found.Hypothetical || found.IgnoreDuplicateKey ||
                found.HasFilter != expected.HasFilter ||
                (expected.NormalizedFilterDefinition is not null &&
                    !string.Equals(
                        normalizedFilterDefinition,
                        expected.NormalizedFilterDefinition,
                        StringComparison.Ordinal)) ||
                !keyColumns.Select(column => column.Name).SequenceEqual(expected.KeyColumns, StringComparer.OrdinalIgnoreCase) ||
                !keyColumns.Select(column => column.Descending).SequenceEqual(expected.DescendingKeys) ||
                !included.SequenceEqual(expectedIncluded, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add(
                    $"INDEX:{expected.Table}:{expected.Name} has an incompatible definition " +
                    $"(expected keys {string.Join(",", expected.KeyColumns)} and includes " +
                    $"{string.Join(",", expected.IncludedColumns)})");
            }
        }
    }

    private static async Task ValidateChecksAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, CheckConstraint>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.name, cc.name, cc.definition, cc.is_disabled, cc.is_not_trusted, cc.is_not_for_replication
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.check_constraints AS cc ON cc.parent_object_id = t.object_id
            WHERE s.name = N'agent';
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            actual[$"{reader.GetString(0)}.{reader.GetString(1)}"] = new(
                NormalizePredicate(reader.GetString(2)), reader.GetBoolean(3), reader.GetBoolean(4), reader.GetBoolean(5));

        foreach (var expected in RequiredChecks)
        {
            if (!actual.TryGetValue($"{expected.Table}.{expected.Name}", out var found))
            {
                errors.Add($"missing CHECK_CONSTRAINT:{expected.Table}:{expected.Name}");
                continue;
            }

            if (found.Disabled || found.NotTrusted || found.NotForReplication ||
                !string.Equals(found.NormalizedDefinition, expected.NormalizedDefinition, StringComparison.Ordinal))
                errors.Add($"CHECK_CONSTRAINT:{expected.Table}:{expected.Name} has an incompatible definition or trust state");
        }
    }

    private static async Task ValidateDefaultsAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, DefaultConstraint>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.name, dc.name, c.name, dc.definition
            FROM sys.schemas AS s
            INNER JOIN sys.tables AS t ON t.schema_id = s.schema_id
            INNER JOIN sys.default_constraints AS dc ON dc.parent_object_id = t.object_id
            INNER JOIN sys.columns AS c
                ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
            WHERE s.name = N'agent';
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual[$"{reader.GetString(0)}.{reader.GetString(1)}"] = new(
                reader.GetString(2), NormalizePredicate(reader.GetString(3)));
        }

        foreach (var expected in RequiredDefaults)
        {
            if (!actual.TryGetValue($"{expected.Table}.{expected.Name}", out var found))
            {
                errors.Add($"missing DEFAULT_CONSTRAINT:{expected.Table}:{expected.Name}");
                continue;
            }

            if (!string.Equals(found.Column, expected.Column, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(found.NormalizedDefinition, expected.NormalizedDefinition, StringComparison.Ordinal))
            {
                errors.Add($"DEFAULT_CONSTRAINT:{expected.Table}:{expected.Name} has an incompatible column or definition");
            }
        }
    }
    private static async Task ValidateForeignKeysAsync(
        SqlConnection connection,
        ICollection<string> errors,
        CancellationToken cancellationToken)
    {
        var actual = new Dictionary<string, MutableForeignKey>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT pt.name, fk.name, pc.name, rs.name, rt.name, rc.name,
                   fk.is_disabled, fk.is_not_trusted, fk.is_not_for_replication,
                   fk.delete_referential_action, fk.update_referential_action, fkc.constraint_column_id
            FROM sys.schemas AS ps
            INNER JOIN sys.tables AS pt ON pt.schema_id = ps.schema_id
            INNER JOIN sys.foreign_keys AS fk ON fk.parent_object_id = pt.object_id
            INNER JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
            INNER JOIN sys.columns AS pc ON pc.object_id = pt.object_id AND pc.column_id = fkc.parent_column_id
            INNER JOIN sys.tables AS rt ON rt.object_id = fk.referenced_object_id
            INNER JOIN sys.schemas AS rs ON rs.schema_id = rt.schema_id
            INNER JOIN sys.columns AS rc ON rc.object_id = rt.object_id AND rc.column_id = fkc.referenced_column_id
            WHERE ps.name = N'agent'
            ORDER BY pt.name, fk.name, fkc.constraint_column_id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = $"{reader.GetString(0)}.{reader.GetString(1)}";
            if (!actual.TryGetValue(key, out var foreignKey))
            {
                foreignKey = new MutableForeignKey(
                    reader.GetString(3), reader.GetString(4), reader.GetBoolean(6), reader.GetBoolean(7),
                    reader.GetBoolean(8), reader.GetByte(9), reader.GetByte(10));
                actual.Add(key, foreignKey);
            }
            foreignKey.Columns.Add(new ForeignKeyColumn(
                reader.GetString(2), reader.GetString(5), reader.GetInt32(11)));
        }

        foreach (var expected in RequiredForeignKeys)
        {
            if (!actual.TryGetValue($"{expected.Table}.{expected.Name}", out var found))
            {
                errors.Add($"missing FOREIGN_KEY:{expected.Table}:{expected.Name}");
                continue;
            }

            var orderedColumns = found.Columns.OrderBy(column => column.Ordinal).ToArray();
            var parentColumns = orderedColumns.Select(column => column.ParentColumn);
            var referencedColumns = orderedColumns.Select(column => column.ReferencedColumn);
            if (!parentColumns.SequenceEqual(expected.ParentColumns, StringComparer.OrdinalIgnoreCase) ||
                !string.Equals(found.ReferencedSchema, expected.ReferencedSchema, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(found.ReferencedTable, expected.ReferencedTable, StringComparison.OrdinalIgnoreCase) ||
                !referencedColumns.SequenceEqual(expected.ReferencedColumns, StringComparer.OrdinalIgnoreCase) ||
                found.Disabled || found.NotTrusted || found.NotForReplication ||
                found.DeleteAction != expected.DeleteAction || found.UpdateAction != expected.UpdateAction)
                errors.Add($"FOREIGN_KEY:{expected.Table}:{expected.Name} has an incompatible definition or trust state");
        }
    }

    private static string NormalizePredicate(string value) => ParsePredicate(value).Render(parentPrecedence: 0);

    private static PredicateExpression ParsePredicate(string value)
    {
        value = StripOuterGroups(value);
        var alternatives = SplitTopLevel(value, "or");
        if (alternatives.Count > 1)
            return PredicateExpression.Logical(
                PredicateExpressionKind.Or,
                alternatives.Select(ParsePredicate));

        var conjunctions = SplitTopLevel(value, "and");
        if (conjunctions.Count > 1)
            return PredicateExpression.Logical(
                PredicateExpressionKind.And,
                conjunctions.Select(ParsePredicate));

        if (TryParsePrefixNotGroup(value, out var negatedExpression)) return negatedExpression;
        if (TryExpandBetween(value, out var betweenExpression)) return betweenExpression;
        if (TryExpandIn(value, out var inExpression)) return inExpression;

        value = NormalizePrefixNotLike(value);
        var builder = new StringBuilder(value.Length);
        var inString = false;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '\'')
            {
                builder.Append(character);
                if (inString && index + 1 < value.Length && value[index + 1] == '\'')
                {
                    builder.Append(value[++index]);
                    continue;
                }
                inString = !inString;
                continue;
            }

            if (inString)
            {
                builder.Append(character);
                continue;
            }
            if (char.IsWhiteSpace(character) || character is '[' or ']' or '(' or ')')
                continue;
            builder.Append(char.ToLowerInvariant(character));
        }
        return PredicateExpression.Atom(builder.ToString());
    }

    private static bool TryParsePrefixNotGroup(string value, out PredicateExpression expression)
    {
        var trimmed = value.Trim();
        if (!IsKeywordAt(trimmed, 0, "not"))
        {
            expression = null!;
            return false;
        }

        var remainder = trimmed["not".Length..].Trim();
        if (remainder.Length < 3 || remainder[0] != '(' ||
            FindMatchingParenthesis(remainder, 0) != remainder.Length - 1)
        {
            expression = null!;
            return false;
        }

        expression = PredicateExpression.Not(ParsePredicate(remainder[1..^1]));
        return true;
    }
    private static bool TryExpandBetween(string value, out PredicateExpression expression)
    {
        var betweenIndex = FindTopLevelKeyword(value, "between");
        if (betweenIndex <= 0)
        {
            expression = null!;
            return false;
        }

        var separatorIndex = FindTopLevelKeyword(value, "and", betweenIndex + "between".Length);
        if (separatorIndex < 0)
        {
            expression = null!;
            return false;
        }

        var operand = value[..betweenIndex].Trim();
        var lowerBound = value[(betweenIndex + "between".Length)..separatorIndex].Trim();
        var upperBound = value[(separatorIndex + "and".Length)..].Trim();
        if (operand.Length == 0 || lowerBound.Length == 0 || upperBound.Length == 0)
        {
            expression = null!;
            return false;
        }

        expression = PredicateExpression.Logical(
            PredicateExpressionKind.And,
            [
                ParsePredicate($"{operand} >= {lowerBound}"),
                ParsePredicate($"{operand} <= {upperBound}")
            ]);
        return true;
    }

    private static bool TryExpandIn(string value, out PredicateExpression expression)
    {
        var inIndex = FindTopLevelKeyword(value, "in");
        if (inIndex <= 0)
        {
            expression = null!;
            return false;
        }

        var operand = value[..inIndex].Trim();
        var negated = TryTrimTrailingKeyword(ref operand, "not");
        var list = value[(inIndex + "in".Length)..].Trim();
        if (operand.Length == 0 || list.Length < 3 || list[0] != '(' ||
            FindMatchingParenthesis(list, 0) != list.Length - 1)
        {
            expression = null!;
            return false;
        }

        var members = SplitTopLevelList(list[1..^1]);
        if (members.Count == 0 || members.Any(string.IsNullOrWhiteSpace))
        {
            expression = null!;
            return false;
        }

        // SQL Server 2022 persists IN-list equality branches in reverse declaration order.
        // Match that stable catalog representation without reordering unrelated AND/OR terms.
        var comparisons = members
            .AsEnumerable()
            .Reverse()
            .Select(member => ParsePredicate($"{operand} = {member}"))
            .ToArray();
        var expanded = comparisons.Length == 1
            ? comparisons[0]
            : PredicateExpression.Logical(PredicateExpressionKind.Or, comparisons);
        expression = negated ? PredicateExpression.Not(expanded) : expanded;
        return true;
    }

    private static bool TryTrimTrailingKeyword(ref string value, string keyword)
    {
        var keywordIndex = FindTopLevelKeyword(value, keyword);
        if (keywordIndex < 0 || value[(keywordIndex + keyword.Length)..].Trim().Length != 0)
            return false;

        value = value[..keywordIndex].Trim();
        return value.Length > 0;
    }

    private static string NormalizePrefixNotLike(string value)
    {
        var trimmed = value.Trim();
        if (!IsKeywordAt(trimmed, 0, "not")) return value;

        var likeIndex = FindTopLevelKeyword(trimmed, "like", "not".Length);
        if (likeIndex < 0) return value;

        var operand = trimmed["not".Length..likeIndex].Trim();
        var comparison = trimmed[(likeIndex + "like".Length)..].Trim();
        return operand.Length == 0 || comparison.Length == 0
            ? value
            : $"{operand} NOT LIKE {comparison}";
    }

    private static int FindTopLevelKeyword(string value, string keyword, int startIndex = 0)
    {
        var depth = 0;
        var inString = false;
        var inBracketIdentifier = false;
        for (var index = Math.Max(0, startIndex); index < value.Length; index++)
        {
            var character = value[index];
            if (inString)
            {
                if (character == '\'' && index + 1 < value.Length && value[index + 1] == '\'')
                {
                    index++;
                    continue;
                }
                if (character == '\'') inString = false;
                continue;
            }
            if (inBracketIdentifier)
            {
                if (character == ']' && index + 1 < value.Length && value[index + 1] == ']')
                {
                    index++;
                    continue;
                }
                if (character == ']') inBracketIdentifier = false;
                continue;
            }

            if (character == '\'')
            {
                inString = true;
                continue;
            }
            if (character == '[')
            {
                inBracketIdentifier = true;
                continue;
            }
            if (character == '(')
            {
                depth++;
                continue;
            }
            if (character == ')')
            {
                depth--;
                continue;
            }
            if (depth == 0 && IsKeywordAt(value, index, keyword)) return index;
        }
        return -1;
    }

    private static List<string> SplitTopLevelList(string value)
    {
        var result = new List<string>();
        var depth = 0;
        var segmentStart = 0;
        var inString = false;
        var inBracketIdentifier = false;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (inString)
            {
                if (character == '\'' && index + 1 < value.Length && value[index + 1] == '\'')
                {
                    index++;
                    continue;
                }
                if (character == '\'') inString = false;
                continue;
            }
            if (inBracketIdentifier)
            {
                if (character == ']' && index + 1 < value.Length && value[index + 1] == ']')
                {
                    index++;
                    continue;
                }
                if (character == ']') inBracketIdentifier = false;
                continue;
            }

            if (character == '\'')
            {
                inString = true;
                continue;
            }
            if (character == '[')
            {
                inBracketIdentifier = true;
                continue;
            }
            if (character == '(')
            {
                depth++;
                continue;
            }
            if (character == ')')
            {
                depth--;
                continue;
            }
            if (depth != 0 || character != ',') continue;

            result.Add(value[segmentStart..index].Trim());
            segmentStart = index + 1;
        }

        result.Add(value[segmentStart..].Trim());
        return result;
    }

    private static string StripOuterGroups(string value)
    {
        value = value.Trim();
        while (value.Length >= 2 && value[0] == '(' && FindMatchingParenthesis(value, 0) == value.Length - 1)
            value = value[1..^1].Trim();
        return value;
    }

    private static List<string> SplitTopLevel(string value, string keyword)
    {
        var result = new List<string>();
        var depth = 0;
        var segmentStart = 0;
        var inString = false;
        var inBracketIdentifier = false;
        var betweenSeparatorPending = false;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (inString)
            {
                if (character == '\'' && index + 1 < value.Length && value[index + 1] == '\'')
                {
                    index++;
                    continue;
                }
                if (character == '\'') inString = false;
                continue;
            }
            if (inBracketIdentifier)
            {
                if (character == ']') inBracketIdentifier = false;
                continue;
            }

            if (character == '\'')
            {
                inString = true;
                continue;
            }
            if (character == '[')
            {
                inBracketIdentifier = true;
                continue;
            }
            if (character == '(')
            {
                depth++;
                continue;
            }
            if (character == ')')
            {
                depth--;
                continue;
            }
            if (depth != 0) continue;
            if (keyword.Equals("and", StringComparison.OrdinalIgnoreCase) &&
                IsKeywordAt(value, index, "between"))
            {
                betweenSeparatorPending = true;
                index += "between".Length - 1;
                continue;
            }
            if (!IsKeywordAt(value, index, keyword)) continue;
            if (betweenSeparatorPending)
            {
                betweenSeparatorPending = false;
                index += keyword.Length - 1;
                continue;
            }

            result.Add(value[segmentStart..index]);
            index += keyword.Length - 1;
            segmentStart = index + 1;
        }

        if (result.Count == 0) return [value];
        result.Add(value[segmentStart..]);
        return result;
    }

    private static bool IsKeywordAt(string value, int index, string keyword)
    {
        if (index + keyword.Length > value.Length ||
            !value.AsSpan(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
            return false;

        var previousIsWord = index > 0 && IsSqlWordCharacter(value[index - 1]);
        var nextIndex = index + keyword.Length;
        var nextIsWord = nextIndex < value.Length && IsSqlWordCharacter(value[nextIndex]);
        return !previousIsWord && !nextIsWord;
    }

    private static bool IsSqlWordCharacter(char value) => char.IsLetterOrDigit(value) || value is '_' or '$' or '#';

    private static int FindMatchingParenthesis(string value, int openingIndex)
    {
        var depth = 0;
        var inString = false;
        var inBracketIdentifier = false;
        for (var index = openingIndex; index < value.Length; index++)
        {
            var character = value[index];
            if (inString)
            {
                if (character == '\'' && index + 1 < value.Length && value[index + 1] == '\'')
                {
                    index++;
                    continue;
                }
                if (character == '\'') inString = false;
                continue;
            }
            if (inBracketIdentifier)
            {
                if (character == ']') inBracketIdentifier = false;
                continue;
            }
            if (character == '\'')
            {
                inString = true;
                continue;
            }
            if (character == '[')
            {
                inBracketIdentifier = true;
                continue;
            }
            if (character == '(') depth++;
            else if (character == ')' && --depth == 0) return index;
        }
        return -1;
    }

    private enum PredicateExpressionKind { Atom, Or, And, Not }

    private sealed record PredicateExpression(
        PredicateExpressionKind Kind,
        string? Value,
        IReadOnlyList<PredicateExpression> Children)
    {
        public static PredicateExpression Atom(string value) => new(PredicateExpressionKind.Atom, value, []);

        public static PredicateExpression Not(PredicateExpression child) =>
            new(PredicateExpressionKind.Not, null, [child]);

        public static PredicateExpression Logical(
            PredicateExpressionKind kind,
            IEnumerable<PredicateExpression> children)
        {
            var flattened = children
                .SelectMany(child => child.Kind == kind ? child.Children : [child])
                .ToArray();
            return new PredicateExpression(kind, null, flattened);
        }

        public string Render(int parentPrecedence)
        {
            var precedence = Kind switch
            {
                PredicateExpressionKind.Or => 1,
                PredicateExpressionKind.And => 2,
                PredicateExpressionKind.Not => 3,
                _ => 4
            };
            var rendered = Kind switch
            {
                PredicateExpressionKind.Atom => Value ?? string.Empty,
                PredicateExpressionKind.Or => string.Join("or", Children.Select(child => child.Render(precedence))),
                PredicateExpressionKind.And => string.Join("and", Children.Select(child => child.Render(precedence))),
                PredicateExpressionKind.Not => $"not({Children[0].Render(parentPrecedence: 0)})",
                _ => throw new InvalidOperationException($"Unsupported predicate expression kind {Kind}.")
            };
            return precedence < parentPrecedence ? $"({rendered})" : rendered;
        }
    }

    private sealed record ColumnSpecification(
        string Table,
        string Column,
        string Type,
        short MaxLength,
        byte Scale,
        bool Nullable,
        bool Identity = false,
        string? Collation = null)
    {
        public string Description =>
            $"{Type}{(Type is "nvarchar" or "char" ? $"({(MaxLength == -1 ? "max" : Type == "nvarchar" ? MaxLength / 2 : MaxLength)})" : string.Empty)}" +
            $"{(Type is "datetimeoffset" or "datetime2" ? $"({Scale})" : string.Empty)} " +
            (Nullable ? "NULL" : "NOT NULL") + (Identity ? " IDENTITY" : string.Empty) +
            (Collation is null ? string.Empty : $" COLLATE {Collation}");

        public bool Matches(ColumnSpecification actual) =>
            Type.Equals(actual.Type, StringComparison.OrdinalIgnoreCase) &&
            MaxLength == actual.MaxLength &&
            (!(Type.Equals("datetimeoffset", StringComparison.OrdinalIgnoreCase) ||
               Type.Equals("datetime2", StringComparison.OrdinalIgnoreCase)) || Scale == actual.Scale) &&
            Nullable == actual.Nullable && Identity == actual.Identity &&
            (Collation is null || string.Equals(Collation, actual.Collation, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record IndexSpecification(
        string Table,
        string Name,
        bool Unique,
        bool PrimaryKey,
        byte Type,
        bool HasFilter,
        string[] KeyColumns,
        bool[] DescendingKeys,
        string[] IncludedColumns)
    {
        public string? NormalizedFilterDefinition { get; init; }

        public static IndexSpecification CreatePrimaryKey(string table, string name, bool clustered, params string[] columns) =>
            new(table, name, true, true, clustered ? (byte)1 : (byte)2, false, columns, Ascending(columns), []);

        public static IndexSpecification CreateUnique(string table, string name, params string[] columns) =>
            new(table, name, true, false, 2, false, columns, Ascending(columns), []);

        public static IndexSpecification CreateUniqueFiltered(
            string table,
            string name,
            string[] columns,
            string[] includedColumns,
            string filterDefinition) =>
            new(table, name, true, false, 2, true, columns, Ascending(columns), includedColumns)
            {
                NormalizedFilterDefinition = NormalizePredicate(filterDefinition)
            };

        public static IndexSpecification CreateIndex(string table, string name, params string[] columns) =>
            new(table, name, false, false, 2, false, columns, Ascending(columns), []);

        public static IndexSpecification CreateIndex(
            string table,
            string name,
            string[] columns,
            string[] includedColumns,
            params int[] descendingOrdinals)
        {
            var descending = Ascending(columns);
            foreach (var ordinal in descendingOrdinals)
            {
                if (ordinal < 0 || ordinal >= descending.Length)
                    throw new ArgumentOutOfRangeException(nameof(descendingOrdinals));
                descending[ordinal] = true;
            }
            return new(table, name, false, false, 2, false, columns, descending, includedColumns);
        }

        private static bool[] Ascending(string[] columns) => new bool[columns.Length];
    }

    private sealed class MutableIndex(
        string table,
        string name,
        bool unique,
        bool primaryKey,
        byte type,
        bool disabled,
        bool hypothetical,
        bool ignoreDuplicateKey,
        bool hasFilter,
        string? filterDefinition)
    {
        public string Table { get; } = table;
        public string Name { get; } = name;
        public bool Unique { get; } = unique;
        public bool PrimaryKey { get; } = primaryKey;
        public byte Type { get; } = type;
        public bool Disabled { get; } = disabled;
        public bool Hypothetical { get; } = hypothetical;
        public bool IgnoreDuplicateKey { get; } = ignoreDuplicateKey;
        public bool HasFilter { get; } = hasFilter;
        public string? FilterDefinition { get; } = filterDefinition;
        public List<IndexColumn> Columns { get; } = [];
    }

    private sealed record IndexColumn(string Name, int Ordinal, bool Descending, bool Included);
    private sealed record ProcedureDefinition(
        string? Definition,
        int? ExecuteAsPrincipalId);
    private sealed record TriggerSpecification(
        string Table,
        string Name,
        string[] RequiredEvents,
        string ReviewedDefinition,
        string[] RequiredDefinitionFragments);
    private sealed record TriggerDefinition(
        bool Disabled,
        bool NotForReplication,
        bool InsteadOf,
        string? Definition,
        int? ExecuteAsPrincipalId)
    {
        public HashSet<string> Events { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed record CheckConstraintSpecification(string Table, string Name, string NormalizedDefinition);
    private sealed record CheckConstraint(
        string NormalizedDefinition,
        bool Disabled,
        bool NotTrusted,
        bool NotForReplication);
    private sealed record DefaultConstraintSpecification(string Table, string Name, string Column, string NormalizedDefinition);
    private sealed record DefaultConstraint(string Column, string NormalizedDefinition);
    private sealed record ForeignKeySpecification(
        string Table,
        string Name,
        string[] ParentColumns,
        string ReferencedSchema,
        string ReferencedTable,
        string[] ReferencedColumns,
        byte DeleteAction = 0,
        byte UpdateAction = 0)
    {
        public ForeignKeySpecification(
            string table,
            string name,
            string parentColumn,
            string referencedSchema,
            string referencedTable,
            string referencedColumn)
            : this(
                table,
                name,
                [parentColumn],
                referencedSchema,
                referencedTable,
                [referencedColumn])
        {
        }
    }

    private sealed class MutableForeignKey(
        string referencedSchema,
        string referencedTable,
        bool disabled,
        bool notTrusted,
        bool notForReplication,
        byte deleteAction,
        byte updateAction)
    {
        public string ReferencedSchema { get; } = referencedSchema;
        public string ReferencedTable { get; } = referencedTable;
        public bool Disabled { get; } = disabled;
        public bool NotTrusted { get; } = notTrusted;
        public bool NotForReplication { get; } = notForReplication;
        public byte DeleteAction { get; } = deleteAction;
        public byte UpdateAction { get; } = updateAction;
        public List<ForeignKeyColumn> Columns { get; } = [];
    }

    private sealed record ForeignKeyColumn(string ParentColumn, string ReferencedColumn, int Ordinal);
}









