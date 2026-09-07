using System.Data;
using System.Data.Common;
using System.Security;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using Microsoft.Data.SqlClient;

namespace CodingAgent.ReplayContractPreflight;

public sealed class SqlServerReplayContractRecordSource(
    string connectionStringEnvironmentVariable,
    int commandTimeoutSeconds) : IReplayContractRecordSource
{
    public const string DefaultConnectionStringEnvironmentVariable =
        "CODING_AGENT_REPLAY_PREFLIGHT_CONNECTION";

    internal const string Query = """
        SELECT
            run_record.Status AS RunStatus,
            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2 AS OrchestratorVersion,
            run_record.MinimumWorkerVersion COLLATE Latin1_General_100_BIN2 AS MinimumWorkerVersion,
            run_record.WorkerVersion COLLATE Latin1_General_100_BIN2 AS RunWorkerVersion,
            run_record.JournalSchemaVersion,
            run_record.WriterArtifactSchemaVersion,
            run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2 AS WriterArtifactSha256,
            job_record.DeploymentRouteSchemaVersion,
            job_record.DeploymentRouteSha256 COLLATE Latin1_General_100_BIN2 AS DeploymentRouteSha256,
            COUNT_BIG(*) AS RecordCount
        FROM agent.AgentRunAttempts AS run_record
        LEFT JOIN agent.AgentJobs AS job_record
            ON job_record.JobId = run_record.JobId
        WHERE run_record.Status = 0
           OR run_record.Status NOT BETWEEN 0 AND 4
        GROUP BY
            run_record.Status,
            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2,
            run_record.MinimumWorkerVersion COLLATE Latin1_General_100_BIN2,
            run_record.WorkerVersion COLLATE Latin1_General_100_BIN2,
            run_record.JournalSchemaVersion,
            run_record.WriterArtifactSchemaVersion,
            run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2,
            job_record.DeploymentRouteSchemaVersion,
            job_record.DeploymentRouteSha256 COLLATE Latin1_General_100_BIN2;
        SELECT
            run_record.Status AS RunStatus,
            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2 AS OrchestratorVersion,
            run_record.MinimumWorkerVersion COLLATE Latin1_General_100_BIN2 AS MinimumWorkerVersion,
            run_record.WorkerVersion COLLATE Latin1_General_100_BIN2 AS RunWorkerVersion,
            run_record.JournalSchemaVersion,
            run_record.WriterArtifactSchemaVersion,
            run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2 AS WriterArtifactSha256,
            node_record.NodeType COLLATE Latin1_General_100_BIN2 AS NodeType,
            node_record.Status AS NodeStatus,
            node_record.HandlerVersion COLLATE Latin1_General_100_BIN2 AS NodeHandlerVersion,
            node_record.SchemaVersion AS NodeSchemaVersion,
            COUNT_BIG(*) AS RecordCount
        FROM agent.AgentNodeExecutions AS node_record
        LEFT JOIN agent.AgentRunAttempts AS run_record
            ON run_record.RunAttemptId = node_record.RunAttemptId
        WHERE node_record.Status IN (0, 1)
           OR node_record.Status NOT BETWEEN 0 AND 5
        GROUP BY
            run_record.Status,
            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2,
            run_record.MinimumWorkerVersion COLLATE Latin1_General_100_BIN2,
            run_record.WorkerVersion COLLATE Latin1_General_100_BIN2,
            run_record.JournalSchemaVersion,
            run_record.WriterArtifactSchemaVersion,
            run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2,
            node_record.NodeType COLLATE Latin1_General_100_BIN2,
            node_record.Status,
            node_record.HandlerVersion COLLATE Latin1_General_100_BIN2,
            node_record.SchemaVersion;

        SELECT
            run_record.Status AS RunStatus,
            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2 AS OrchestratorVersion,
            run_record.MinimumWorkerVersion COLLATE Latin1_General_100_BIN2 AS MinimumWorkerVersion,
            run_record.WorkerVersion COLLATE Latin1_General_100_BIN2 AS RunWorkerVersion,
            run_record.JournalSchemaVersion,
            run_record.WriterArtifactSchemaVersion,
            run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2 AS WriterArtifactSha256,
            node_record.NodeType COLLATE Latin1_General_100_BIN2 AS NodeType,
            node_record.Status AS NodeStatus,
            node_record.HandlerVersion COLLATE Latin1_General_100_BIN2 AS NodeHandlerVersion,
            node_record.SchemaVersion AS NodeSchemaVersion,
            operation_record.ActionType COLLATE Latin1_General_100_BIN2 AS ActionType,
            operation_record.Status AS ActionStatus,
            operation_record.ReplayClass,
            operation_record.DispatchCount,
            operation_record.WorkerVersion COLLATE Latin1_General_100_BIN2 AS ActionWorkerVersion,
            operation_record.HandlerVersion COLLATE Latin1_General_100_BIN2 AS ActionHandlerVersion,
            operation_record.SchemaVersion AS ActionSchemaVersion,
            operation_record.ExpectedReceiptSchemaVersion,
            CONVERT(bit, CASE WHEN operation_record.ExternalIdentity IS NULL THEN 0 ELSE 1 END)
                AS HasExternalIdentity,
            observation.ObservationCount,
            observation.MinimumObservationSequence,
            observation.MaximumObservationSequence,
            observation.MinimumObservationType,
            observation.MaximumObservationType,
            observation.MinimumReceiptSchemaVersion,
            observation.MaximumReceiptSchemaVersion,
            observation.MinimumObservationWorkerVersion,
            observation.MaximumObservationWorkerVersion,
            operation_record.PreparedWriterArtifactSchemaVersion,
            operation_record.PreparedWriterArtifactSha256 COLLATE Latin1_General_100_BIN2
                AS PreparedWriterArtifactSha256,
            operation_record.DispatchWriterArtifactSchemaVersion,
            operation_record.DispatchWriterArtifactSha256 COLLATE Latin1_General_100_BIN2
                AS DispatchWriterArtifactSha256,
            observation.MinimumObservationWriterArtifactSchemaVersion,
            observation.MaximumObservationWriterArtifactSchemaVersion,
            observation.MinimumObservationWriterArtifactSha256,
            observation.MaximumObservationWriterArtifactSha256,
            observation.MissingObservationWriterArtifactIdentityCount,
            observation.PartialObservationWriterArtifactIdentityCount,
            observation.UnsupportedObservationWriterArtifactIdentitySchemaCount,
            observation.InvalidObservationWriterArtifactIdentityDigestCount,
            operation_record.CommandExecutionContractSchemaVersion,
            operation_record.CommandEnvironmentSchemaVersion,
            operation_record.CommandExecutionBackend COLLATE Latin1_General_100_BIN2
                AS CommandExecutionBackend,
            operation_record.CommandEnvironmentDescriptorContractId COLLATE Latin1_General_100_BIN2
                AS CommandEnvironmentDescriptorContractId,
            operation_record.CommandBackendContractId COLLATE Latin1_General_100_BIN2
                AS CommandBackendContractId,
            operation_record.CommandLifecycleContractId COLLATE Latin1_General_100_BIN2
                AS CommandLifecycleContractId,
            operation_record.CommandCaptureContractId COLLATE Latin1_General_100_BIN2
                AS CommandCaptureContractId,
            operation_record.CommandRoutingContractId COLLATE Latin1_General_100_BIN2
                AS CommandRoutingContractId,
            operation_record.CommandToolContractId COLLATE Latin1_General_100_BIN2
                AS CommandToolContractId,
            operation_record.CommandToolArtifactSchemaVersion,
            operation_record.CommandToolArtifactSha256 COLLATE Latin1_General_100_BIN2
                AS CommandToolArtifactSha256,
            COUNT_BIG(CASE
                WHEN operation_record.ActionType COLLATE Latin1_General_100_BIN2 = 'process/command'
                 AND operation_record.CommandExecutionContractSchemaVersion IS NULL
                 AND operation_record.CommandEnvironmentSchemaVersion IS NULL
                 AND operation_record.CommandEnvironmentSha256 IS NULL
                 AND operation_record.CommandExecutionBackend IS NULL
                 AND operation_record.CommandEnvironmentDescriptorContractId IS NULL
                 AND operation_record.CommandBackendContractId IS NULL
                 AND operation_record.CommandLifecycleContractId IS NULL
                 AND operation_record.CommandCaptureContractId IS NULL
                 AND operation_record.CommandRoutingContractId IS NULL
                 AND operation_record.CommandToolContractId IS NULL THEN 1 END)
                AS MissingCommandExecutionContractCount,
            COUNT_BIG(CASE
                WHEN (
                    operation_record.CommandExecutionContractSchemaVersion IS NOT NULL OR
                    operation_record.CommandEnvironmentSchemaVersion IS NOT NULL OR
                    operation_record.CommandEnvironmentSha256 IS NOT NULL OR
                    operation_record.CommandExecutionBackend IS NOT NULL OR
                    operation_record.CommandEnvironmentDescriptorContractId IS NOT NULL OR
                    operation_record.CommandBackendContractId IS NOT NULL OR
                    operation_record.CommandLifecycleContractId IS NOT NULL OR
                    operation_record.CommandCaptureContractId IS NOT NULL OR
                    operation_record.CommandRoutingContractId IS NOT NULL OR
                    operation_record.CommandToolContractId IS NOT NULL
                )
                AND (
                    operation_record.CommandExecutionContractSchemaVersion IS NULL OR
                    operation_record.CommandEnvironmentSchemaVersion IS NULL OR
                    operation_record.CommandEnvironmentSha256 IS NULL OR
                    operation_record.CommandExecutionBackend IS NULL OR
                    operation_record.CommandEnvironmentDescriptorContractId IS NULL OR
                    operation_record.CommandBackendContractId IS NULL OR
                    operation_record.CommandLifecycleContractId IS NULL OR
                    operation_record.CommandCaptureContractId IS NULL OR
                    operation_record.CommandRoutingContractId IS NULL OR
                    operation_record.CommandToolContractId IS NULL
                ) THEN 1 END)
                AS PartialCommandExecutionContractCount,
            COUNT_BIG(CASE
                WHEN operation_record.CommandEnvironmentSha256 IS NOT NULL
                 AND (
                     DATALENGTH(operation_record.CommandEnvironmentSha256) <> 64 OR
                     operation_record.CommandEnvironmentSha256 COLLATE Latin1_General_100_BIN2
                         LIKE '%[^0-9a-f]%'
                 ) THEN 1 END)
                AS InvalidCommandEnvironmentDigestCount,
            COUNT_BIG(CASE
                WHEN operation_record.ActionType COLLATE Latin1_General_100_BIN2 = 'process/command'
                 AND operation_record.CommandTargetEnvironmentSchemaVersion IS NULL
                 AND operation_record.CommandTargetEnvironmentDescriptorContractId IS NULL
                 AND operation_record.CommandTargetEnvironmentSha256 IS NULL THEN 1 END)
                AS MissingCommandTargetEnvironmentContractCount,
            COUNT_BIG(CASE
                WHEN operation_record.ActionType COLLATE Latin1_General_100_BIN2 = 'process/command'
                 AND (
                     operation_record.CommandTargetEnvironmentSchemaVersion IS NOT NULL OR
                     operation_record.CommandTargetEnvironmentDescriptorContractId IS NOT NULL OR
                     operation_record.CommandTargetEnvironmentSha256 IS NOT NULL
                 )
                 AND (
                     operation_record.CommandTargetEnvironmentSchemaVersion IS NULL OR
                     operation_record.CommandTargetEnvironmentDescriptorContractId IS NULL OR
                     operation_record.CommandTargetEnvironmentSha256 IS NULL
                 ) THEN 1 END)
                AS PartialCommandTargetEnvironmentContractCount,
            COUNT_BIG(CASE
                WHEN (
                    operation_record.ActionType COLLATE Latin1_General_100_BIN2 = 'process/command'
                    AND operation_record.CommandTargetEnvironmentSchemaVersion IS NOT NULL
                    AND operation_record.CommandTargetEnvironmentDescriptorContractId IS NOT NULL
                    AND operation_record.CommandTargetEnvironmentSha256 IS NOT NULL
                    AND (
                        operation_record.CommandExecutionContractSchemaVersion IS NULL OR
                        operation_record.CommandExecutionContractSchemaVersion <>
                            @TargetCommandExecutionContractSchemaVersion OR
                        operation_record.CommandTargetEnvironmentSchemaVersion <>
                            @TargetCommandEnvironmentSchemaVersion OR
                        operation_record.CommandTargetEnvironmentDescriptorContractId
                            COLLATE Latin1_General_100_BIN2 <>
                            @TargetCommandEnvironmentDescriptorContractId OR
                        DATALENGTH(operation_record.CommandTargetEnvironmentSha256) <> 64 OR
                        operation_record.CommandTargetEnvironmentSha256 COLLATE Latin1_General_100_BIN2
                            LIKE '%[^0-9a-f]%'
                    )
                ) OR (
                    operation_record.ActionType COLLATE Latin1_General_100_BIN2 <> 'process/command'
                    AND (
                        operation_record.CommandTargetEnvironmentSchemaVersion IS NOT NULL OR
                        operation_record.CommandTargetEnvironmentDescriptorContractId IS NOT NULL OR
                        operation_record.CommandTargetEnvironmentSha256 IS NOT NULL
                    )
                ) THEN 1 END)
                AS InvalidCommandTargetEnvironmentContractCount,
            COUNT_BIG(CASE
                WHEN operation_record.ActionType COLLATE Latin1_General_100_BIN2 = 'process/command'
                 AND operation_record.CommandExecutionContractSchemaVersion =
                     @TargetCommandExecutionContractSchemaVersion
                 AND operation_record.CommandTargetEnvironmentSchemaVersion =
                     @TargetCommandEnvironmentSchemaVersion
                 AND operation_record.CommandTargetEnvironmentDescriptorContractId
                     COLLATE Latin1_General_100_BIN2 =
                     @TargetCommandEnvironmentDescriptorContractId
                 AND operation_record.CommandTargetEnvironmentSha256 IS NOT NULL
                 AND DATALENGTH(operation_record.CommandTargetEnvironmentSha256) = 64
                 AND operation_record.CommandTargetEnvironmentSha256 COLLATE Latin1_General_100_BIN2
                     NOT LIKE '%[^0-9a-f]%'
                 AND (
                     operation_record.CommandTargetEnvironmentSchemaVersion <>
                         @TargetCommandEnvironmentSchemaVersion OR
                     operation_record.CommandTargetEnvironmentDescriptorContractId
                         COLLATE Latin1_General_100_BIN2 <>
                         @TargetCommandEnvironmentDescriptorContractId OR
                     operation_record.CommandTargetEnvironmentSha256 COLLATE Latin1_General_100_BIN2 <>
                         @TargetCommandEnvironmentSha256
                 ) THEN 1 END)
                AS CommandTargetEnvironmentMismatchCount,
            COUNT_BIG(*) AS RecordCount
        FROM agent.AgentActionOperations AS operation_record
        LEFT JOIN agent.AgentNodeExecutions AS node_record
            ON node_record.NodeExecutionId = operation_record.NodeExecutionId
        LEFT JOIN agent.AgentRunAttempts AS run_record
            ON run_record.RunAttemptId = node_record.RunAttemptId
        OUTER APPLY
        (
            SELECT
                COUNT_BIG(*) AS ObservationCount,
                MIN(observation_row.ObservationSequence) AS MinimumObservationSequence,
                MAX(observation_row.ObservationSequence) AS MaximumObservationSequence,
                MIN(observation_row.ObservationType COLLATE Latin1_General_100_BIN2)
                    AS MinimumObservationType,
                MAX(observation_row.ObservationType COLLATE Latin1_General_100_BIN2)
                    AS MaximumObservationType,
                MIN(observation_row.ReceiptSchemaVersion) AS MinimumReceiptSchemaVersion,
                MAX(observation_row.ReceiptSchemaVersion) AS MaximumReceiptSchemaVersion,
                MIN(observation_row.WorkerVersion COLLATE Latin1_General_100_BIN2)
                    AS MinimumObservationWorkerVersion,
                MAX(observation_row.WorkerVersion COLLATE Latin1_General_100_BIN2)
                    AS MaximumObservationWorkerVersion,
                MIN(observation_row.WriterArtifactSchemaVersion)
                    AS MinimumObservationWriterArtifactSchemaVersion,
                MAX(observation_row.WriterArtifactSchemaVersion)
                    AS MaximumObservationWriterArtifactSchemaVersion,
                MIN(observation_row.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2)
                    AS MinimumObservationWriterArtifactSha256,
                MAX(observation_row.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2)
                    AS MaximumObservationWriterArtifactSha256,
                COUNT_BIG(CASE
                    WHEN observation_row.WriterArtifactSchemaVersion IS NULL
                     AND observation_row.WriterArtifactSha256 IS NULL THEN 1 END)
                    AS MissingObservationWriterArtifactIdentityCount,
                COUNT_BIG(CASE
                    WHEN (observation_row.WriterArtifactSchemaVersion IS NULL AND observation_row.WriterArtifactSha256 IS NOT NULL)
                      OR (observation_row.WriterArtifactSchemaVersion IS NOT NULL AND observation_row.WriterArtifactSha256 IS NULL)
                    THEN 1 END)
                    AS PartialObservationWriterArtifactIdentityCount,
                COUNT_BIG(CASE
                    WHEN observation_row.WriterArtifactSchemaVersion IS NOT NULL
                     AND observation_row.WriterArtifactSha256 IS NOT NULL
                     AND observation_row.WriterArtifactSchemaVersion <> 1 THEN 1 END)
                    AS UnsupportedObservationWriterArtifactIdentitySchemaCount,
                COUNT_BIG(CASE
                    WHEN observation_row.WriterArtifactSchemaVersion IS NOT NULL
                     AND observation_row.WriterArtifactSha256 IS NOT NULL
                     AND (
                         DATALENGTH(observation_row.WriterArtifactSha256) <> 64 OR
                         observation_row.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9a-f]%'
                     ) THEN 1 END)
                    AS InvalidObservationWriterArtifactIdentityDigestCount
            FROM agent.AgentActionObservations AS observation_row
            WHERE observation_row.OperationId = operation_record.OperationId
        ) AS observation
        WHERE operation_record.Status IN (0, 1, 2)
           OR operation_record.Status NOT BETWEEN 0 AND 5
        GROUP BY
            run_record.Status,
            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2,
            run_record.MinimumWorkerVersion COLLATE Latin1_General_100_BIN2,
            run_record.WorkerVersion COLLATE Latin1_General_100_BIN2,
            run_record.JournalSchemaVersion,
            run_record.WriterArtifactSchemaVersion,
            run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2,
            node_record.NodeType COLLATE Latin1_General_100_BIN2,
            node_record.Status,
            node_record.HandlerVersion COLLATE Latin1_General_100_BIN2,
            node_record.SchemaVersion,
            operation_record.ActionType COLLATE Latin1_General_100_BIN2,
            operation_record.Status,
            operation_record.ReplayClass,
            operation_record.DispatchCount,
            operation_record.WorkerVersion COLLATE Latin1_General_100_BIN2,
            operation_record.HandlerVersion COLLATE Latin1_General_100_BIN2,
            operation_record.SchemaVersion,
            operation_record.ExpectedReceiptSchemaVersion,
            CONVERT(bit, CASE WHEN operation_record.ExternalIdentity IS NULL THEN 0 ELSE 1 END),
            observation.ObservationCount,
            observation.MinimumObservationSequence,
            observation.MaximumObservationSequence,
            observation.MinimumObservationType,
            observation.MaximumObservationType,
            observation.MinimumReceiptSchemaVersion,
            observation.MaximumReceiptSchemaVersion,
            observation.MinimumObservationWorkerVersion,
            observation.MaximumObservationWorkerVersion,
            operation_record.PreparedWriterArtifactSchemaVersion,
            operation_record.PreparedWriterArtifactSha256 COLLATE Latin1_General_100_BIN2,
            operation_record.DispatchWriterArtifactSchemaVersion,
            operation_record.DispatchWriterArtifactSha256 COLLATE Latin1_General_100_BIN2,
            observation.MinimumObservationWriterArtifactSchemaVersion,
            observation.MaximumObservationWriterArtifactSchemaVersion,
            observation.MinimumObservationWriterArtifactSha256,
            observation.MaximumObservationWriterArtifactSha256,
            observation.MissingObservationWriterArtifactIdentityCount,
            observation.PartialObservationWriterArtifactIdentityCount,
            observation.UnsupportedObservationWriterArtifactIdentitySchemaCount,
            observation.InvalidObservationWriterArtifactIdentityDigestCount,
            operation_record.CommandExecutionContractSchemaVersion,
            operation_record.CommandEnvironmentSchemaVersion,
            operation_record.CommandExecutionBackend COLLATE Latin1_General_100_BIN2,
            operation_record.CommandEnvironmentDescriptorContractId COLLATE Latin1_General_100_BIN2,
            operation_record.CommandBackendContractId COLLATE Latin1_General_100_BIN2,
            operation_record.CommandLifecycleContractId COLLATE Latin1_General_100_BIN2,
            operation_record.CommandCaptureContractId COLLATE Latin1_General_100_BIN2,
            operation_record.CommandRoutingContractId COLLATE Latin1_General_100_BIN2,
            operation_record.CommandToolContractId COLLATE Latin1_General_100_BIN2,
            operation_record.CommandToolArtifactSchemaVersion,
            operation_record.CommandToolArtifactSha256 COLLATE Latin1_General_100_BIN2;

        SELECT
            run_record.Status AS RunStatus,
            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2 AS OrchestratorVersion,
            run_record.MinimumWorkerVersion COLLATE Latin1_General_100_BIN2 AS MinimumWorkerVersion,
            run_record.WorkerVersion COLLATE Latin1_General_100_BIN2 AS RunWorkerVersion,
            run_record.JournalSchemaVersion,
            run_record.WriterArtifactSchemaVersion,
            run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2 AS WriterArtifactSha256,
            llm_record.Status AS OperationStatus,
            llm_record.ActionType COLLATE Latin1_General_100_BIN2 AS ActionType,
            llm_record.HandlerVersion COLLATE Latin1_General_100_BIN2 AS HandlerVersion,
            llm_record.ResponseContractId COLLATE Latin1_General_100_BIN2 AS ResponseContractId,
            llm_record.ResponseContractVersion,
            llm_record.ParserVersion COLLATE Latin1_General_100_BIN2 AS ParserVersion,
            llm_record.ValidatorVersion COLLATE Latin1_General_100_BIN2 AS ValidatorVersion,
            COUNT_BIG(*) AS RecordCount
        FROM agent.AgentLlmOperations AS llm_record
        LEFT JOIN agent.AgentRunAttempts AS run_record
            ON run_record.RunAttemptId = llm_record.RunAttemptId
        WHERE llm_record.Status IN (0, 1, 2, 3)
           OR llm_record.Status NOT BETWEEN 0 AND 5
        GROUP BY
            run_record.Status,
            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2,
            run_record.MinimumWorkerVersion COLLATE Latin1_General_100_BIN2,
            run_record.WorkerVersion COLLATE Latin1_General_100_BIN2,
            run_record.JournalSchemaVersion,
            run_record.WriterArtifactSchemaVersion,
            run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2,
            llm_record.Status,
            llm_record.ActionType COLLATE Latin1_General_100_BIN2,
            llm_record.HandlerVersion COLLATE Latin1_General_100_BIN2,
            llm_record.ResponseContractId COLLATE Latin1_General_100_BIN2,
            llm_record.ResponseContractVersion,
            llm_record.ParserVersion COLLATE Latin1_General_100_BIN2,
            llm_record.ValidatorVersion COLLATE Latin1_General_100_BIN2;

        SELECT
            COUNT_BIG(*) AS RecordCount,
            COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 0 THEN 1 END)
                AS MissingDeveloperToolSessionContractCount,
            COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 1 THEN 1 END)
                AS PartialDeveloperToolSessionContractCount,
            COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 2 THEN 1 END)
                AS InvalidDeveloperToolSessionContractCount,
            COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 3 THEN 1 END)
                AS UnsupportedDeveloperToolSessionContractCount
        FROM agent.AgentDeveloperSessionCheckpoints AS session_checkpoint
        INNER JOIN agent.AgentRunAttempts AS run_record
            ON run_record.RunAttemptId = session_checkpoint.RunAttemptId
        CROSS APPLY
        (
            SELECT CASE
                WHEN session_checkpoint.ToolSessionContractSchemaVersion IS NULL
                 AND session_checkpoint.ToolSessionProtocolId IS NULL
                 AND session_checkpoint.ToolSessionProviderId IS NULL
                 AND session_checkpoint.ToolCatalogSha256 IS NULL THEN 0
                WHEN session_checkpoint.ToolSessionContractSchemaVersion IS NULL
                  OR session_checkpoint.ToolSessionProtocolId IS NULL
                  OR session_checkpoint.ToolSessionProviderId IS NULL
                  OR session_checkpoint.ToolCatalogSha256 IS NULL THEN 1
                WHEN session_checkpoint.ToolSessionContractSchemaVersion <= 0
                  OR DATALENGTH(session_checkpoint.ToolSessionProtocolId) = 0
                  OR session_checkpoint.ToolSessionProtocolId COLLATE Latin1_General_100_BIN2
                        LIKE '%[^-a-z0-9._/]%'
                  OR DATALENGTH(session_checkpoint.ToolSessionProviderId) = 0
                  OR session_checkpoint.ToolSessionProviderId COLLATE Latin1_General_100_BIN2
                        LIKE '%[^-a-z0-9._/]%'
                  OR DATALENGTH(session_checkpoint.ToolCatalogSha256) <> 64
                  OR session_checkpoint.ToolCatalogSha256 COLLATE Latin1_General_100_BIN2
                        LIKE '%[^0-9a-f]%' THEN 2
                WHEN session_checkpoint.ToolSessionContractSchemaVersion <>
                        @TargetToolSessionContractSchemaVersion
                  OR session_checkpoint.ToolSessionProtocolId COLLATE Latin1_General_100_BIN2 <>
                        @TargetToolSessionProtocolId
                  OR session_checkpoint.ToolSessionProviderId COLLATE Latin1_General_100_BIN2 <>
                        @TargetToolSessionProviderId
                  OR session_checkpoint.ToolCatalogSha256 COLLATE Latin1_General_100_BIN2 <>
                        @TargetToolCatalogSha256 THEN 3
                ELSE 4
            END AS ContractClassification
        ) AS toolSessionContract
        WHERE session_checkpoint.State IN (0, 1)
          AND (run_record.Status = 0 OR run_record.Status NOT BETWEEN 0 AND 4);
        """;

    public async Task<ReplayContractScanSnapshot> ReadAsync(
        CommandTargetEnvironmentFingerprint targetEnvironment,
        CancellationToken cancellationToken = default)
    {
        if (!CommandTargetEnvironmentContractProtocol.IsCurrent(targetEnvironment))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.SourceConfigurationInvalid);
        }

        await using var connection = CreateConnection();
        try
        {
            await connection.OpenAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsSqlReadFailure(exception))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.ConnectionFailed,
                exception);
        }

        SqlTransaction transaction;
        try
        {
            transaction = (SqlTransaction)await connection.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsSqlReadFailure(exception))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.TransactionFailed,
                exception);
        }

        await using (transaction)
        {
            var runs = new List<ReplayRunAggregateRecord>();
            var nodes = new List<ReplayNodeAggregateRecord>();
            var actions = new List<ReplayActionAggregateRecord>();
            var llmOperations = new List<ReplayLlmOperationAggregateRecord>();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = commandTimeoutSeconds;
            command.CommandText = Query;
            var targetToolSessionContract = DeveloperToolSessionContractProtocol.Current;
            command.Parameters.Add(new SqlParameter(
                "@TargetToolSessionContractSchemaVersion",
                SqlDbType.SmallInt)
            {
                Value = targetToolSessionContract.SchemaVersion
            });
            command.Parameters.Add(new SqlParameter(
                "@TargetToolSessionProtocolId",
                SqlDbType.NVarChar,
                128)
            {
                Value = targetToolSessionContract.ProtocolId
            });
            command.Parameters.Add(new SqlParameter(
                "@TargetToolSessionProviderId",
                SqlDbType.NVarChar,
                128)
            {
                Value = targetToolSessionContract.ProviderId
            });
            command.Parameters.Add(new SqlParameter(
                "@TargetToolCatalogSha256",
                SqlDbType.Char,
                64)
            {
                Value = targetToolSessionContract.ToolCatalogSha256
            });
            command.Parameters.Add(new SqlParameter(
                "@TargetCommandExecutionContractSchemaVersion",
                SqlDbType.SmallInt)
            {
                Value = DurableCommandExecutionContractProtocol.CurrentSchemaVersion
            });
            command.Parameters.Add(new SqlParameter(
                "@TargetCommandEnvironmentSchemaVersion",
                SqlDbType.SmallInt)
            {
                Value = targetEnvironment.SchemaVersion
            });
            command.Parameters.Add(new SqlParameter(
                "@TargetCommandEnvironmentDescriptorContractId",
                SqlDbType.NVarChar,
                DurableCommandExecutionContractProtocol.MaximumContractIdCharacters)
            {
                Value = targetEnvironment.DescriptorContractId
            });
            command.Parameters.Add(new SqlParameter(
                "@TargetCommandEnvironmentSha256",
                SqlDbType.Char,
                64)
            {
                Value = targetEnvironment.Sha256
            });

            ReplayDeveloperToolSessionAggregateRecord developerToolSessions;
            DbDataReader reader;
            try
            {
                // The aggregate projections are schema-bounded and group-limited, while the
                // record constructors intentionally consume a few ordinals out of order.
                // Default behavior still streams rows without buffering the full result set.
                reader = await command.ExecuteReaderAsync(
                    CommandBehavior.Default,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsSqlReadFailure(exception))
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.QueryFailed,
                    exception);
            }

            await using (reader)
            {
                await ReadRunsAsync(reader, runs, cancellationToken);
                if (!await NextResultAsync(reader, cancellationToken))
                {
                    throw new ReplayContractScanException(
                        ReplayContractScanFailureCode.InvalidSourceShape);
                }

                await ReadNodesAsync(reader, nodes, cancellationToken);
                if (!await NextResultAsync(reader, cancellationToken))
                {
                    throw new ReplayContractScanException(
                        ReplayContractScanFailureCode.InvalidSourceShape);
                }

                await ReadActionsAsync(reader, actions, cancellationToken);
                if (!await NextResultAsync(reader, cancellationToken))
                {
                    throw new ReplayContractScanException(
                        ReplayContractScanFailureCode.InvalidSourceShape);
                }

                await ReadLlmOperationsAsync(reader, llmOperations, cancellationToken);
                if (!await NextResultAsync(reader, cancellationToken))
                {
                    throw new ReplayContractScanException(
                        ReplayContractScanFailureCode.InvalidSourceShape);
                }

                developerToolSessions = await ReadDeveloperToolSessionsAsync(
                    reader,
                    cancellationToken);
                if (await NextResultAsync(reader, cancellationToken))
                {
                    throw new ReplayContractScanException(
                        ReplayContractScanFailureCode.InvalidSourceShape);
                }
            }

            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsSqlReadFailure(exception))
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.TransactionFailed,
                    exception);
            }

            return new ReplayContractScanSnapshot(
                runs,
                nodes,
                actions,
                developerToolSessions,
                llmOperations);
        }
    }

    internal SqlConnection CreateConnection()
    {
        var rawConnectionString = Environment.GetEnvironmentVariable(
            connectionStringEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(rawConnectionString))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.SourceConfigurationInvalid);
        }

        try
        {
            var builder = new SqlConnectionStringBuilder(rawConnectionString)
            {
                ApplicationIntent = ApplicationIntent.ReadOnly,
                Pooling = false,
                ConnectRetryCount = 0,
                Enlist = false,
                MultipleActiveResultSets = false
            };
            return new SqlConnection(builder.ConnectionString);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.SourceConfigurationInvalid,
                exception);
        }
    }

    private static async Task ReadRunsAsync(
        DbDataReader reader,
        List<ReplayRunAggregateRecord> records,
        CancellationToken cancellationToken)
    {
        while (await ReadAsync(reader, cancellationToken))
        {
            if (records.Count >= ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet)
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.ResultLimitExceeded);
            }

            try
            {
                records.Add(new ReplayRunAggregateRecord(
                    GetNullableByte(reader, 0),
                    GetNullableString(reader, 1),
                    GetNullableString(reader, 2),
                    GetNullableString(reader, 3),
                    GetNullableInt16(reader, 4),
                    reader.GetInt64(9),
                    WriterArtifactSchemaVersion: GetNullableInt16(reader, 5),
                    WriterArtifactSha256: GetNullableString(reader, 6),
                    DeploymentRouteSchemaVersion: GetNullableInt16(reader, 7),
                    DeploymentRouteSha256: GetNullableString(reader, 8)));
            }
            catch (Exception exception) when (IsReaderShapeFailure(exception))
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.InvalidSourceShape,
                    exception);
            }
        }
    }
    private static async Task ReadNodesAsync(
        DbDataReader reader,
        List<ReplayNodeAggregateRecord> records,
        CancellationToken cancellationToken)
    {
        while (await ReadAsync(reader, cancellationToken))
        {
            if (records.Count >= ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet)
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.ResultLimitExceeded);
            }

            try
            {
                records.Add(new ReplayNodeAggregateRecord(
                    GetNullableByte(reader, 0),
                    GetNullableString(reader, 1),
                    GetNullableString(reader, 2),
                    GetNullableString(reader, 3),
                    GetNullableInt16(reader, 4),
                    GetNullableString(reader, 7),
                    GetNullableByte(reader, 8),
                    GetNullableString(reader, 9),
                    GetNullableInt16(reader, 10),
                    reader.GetInt64(11),
                    WriterArtifactSchemaVersion: GetNullableInt16(reader, 5),
                    WriterArtifactSha256: GetNullableString(reader, 6)));
            }
            catch (Exception exception) when (IsReaderShapeFailure(exception))
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.InvalidSourceShape,
                    exception);
            }
        }
    }

    private static async Task ReadActionsAsync(
        DbDataReader reader,
        List<ReplayActionAggregateRecord> records,
        CancellationToken cancellationToken)
    {
        while (await ReadAsync(reader, cancellationToken))
        {
            if (records.Count >= ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet)
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.ResultLimitExceeded);
            }

            try
            {
                records.Add(new ReplayActionAggregateRecord(
                    GetNullableByte(reader, 0),
                    GetNullableString(reader, 1),
                    GetNullableString(reader, 2),
                    GetNullableString(reader, 3),
                    GetNullableInt16(reader, 4),
                    GetNullableString(reader, 7),
                    GetNullableByte(reader, 8),
                    GetNullableString(reader, 9),
                    GetNullableInt16(reader, 10),
                    GetNullableString(reader, 11),
                    GetNullableByte(reader, 12),
                    GetNullableByte(reader, 13),
                    GetNullableInt32(reader, 14),
                    GetNullableString(reader, 15),
                    GetNullableString(reader, 16),
                    GetNullableInt16(reader, 17),
                    GetNullableInt16(reader, 18),
                    GetNullableBoolean(reader, 19),
                    GetNullableInt64(reader, 20),
                    GetNullableInt32(reader, 21),
                    GetNullableInt32(reader, 22),
                    GetNullableString(reader, 23),
                    GetNullableString(reader, 24),
                    GetNullableInt16(reader, 25),
                    GetNullableInt16(reader, 26),
                    GetNullableString(reader, 27),
                    GetNullableString(reader, 28),
                    reader.GetInt64(59),
                    WriterArtifactSchemaVersion: GetNullableInt16(reader, 5),
                    WriterArtifactSha256: GetNullableString(reader, 6),
                    PreparedWriterArtifactSchemaVersion: GetNullableInt16(reader, 29),
                    PreparedWriterArtifactSha256: GetNullableString(reader, 30),
                    DispatchWriterArtifactSchemaVersion: GetNullableInt16(reader, 31),
                    DispatchWriterArtifactSha256: GetNullableString(reader, 32),
                    MinimumObservationWriterArtifactSchemaVersion: GetNullableInt16(reader, 33),
                    MaximumObservationWriterArtifactSchemaVersion: GetNullableInt16(reader, 34),
                    MinimumObservationWriterArtifactSha256: GetNullableString(reader, 35),
                    MaximumObservationWriterArtifactSha256: GetNullableString(reader, 36),
                    MissingObservationWriterArtifactIdentityCount: GetNullableInt64(reader, 37),
                    PartialObservationWriterArtifactIdentityCount: GetNullableInt64(reader, 38),
                    UnsupportedObservationWriterArtifactIdentitySchemaCount: GetNullableInt64(reader, 39),
                    InvalidObservationWriterArtifactIdentityDigestCount: GetNullableInt64(reader, 40),
                    CommandExecutionContractSchemaVersion: GetNullableInt16(reader, 41),
                    CommandEnvironmentSchemaVersion: GetNullableInt16(reader, 42),
                    CommandExecutionBackend: GetNullableString(reader, 43),
                    CommandEnvironmentDescriptorContractId: GetNullableString(reader, 44),
                    CommandBackendContractId: GetNullableString(reader, 45),
                    CommandLifecycleContractId: GetNullableString(reader, 46),
                    CommandCaptureContractId: GetNullableString(reader, 47),
                    CommandRoutingContractId: GetNullableString(reader, 48),
                    CommandToolContractId: GetNullableString(reader, 49),
                    CommandToolArtifactSchemaVersion: GetNullableInt16(reader, 50),
                    CommandToolArtifactSha256: GetNullableString(reader, 51),
                    MissingCommandExecutionContractCount: GetNullableInt64(reader, 52),
                    PartialCommandExecutionContractCount: GetNullableInt64(reader, 53),
                    InvalidCommandEnvironmentDigestCount: GetNullableInt64(reader, 54),
                    MissingCommandTargetEnvironmentContractCount: GetNullableInt64(reader, 55),
                    PartialCommandTargetEnvironmentContractCount: GetNullableInt64(reader, 56),
                    InvalidCommandTargetEnvironmentContractCount: GetNullableInt64(reader, 57),
                    CommandTargetEnvironmentMismatchCount: GetNullableInt64(reader, 58)));
            }
            catch (Exception exception) when (IsReaderShapeFailure(exception))
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.InvalidSourceShape,
                    exception);
            }
        }
    }

    private static async Task ReadLlmOperationsAsync(
        DbDataReader reader,
        ICollection<ReplayLlmOperationAggregateRecord> records,
        CancellationToken cancellationToken)
    {
        while (await ReadAsync(reader, cancellationToken))
        {
            if (records.Count >= ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet)
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.ResultLimitExceeded);
            }

            try
            {
                records.Add(new ReplayLlmOperationAggregateRecord(
                    RunStatus: GetNullableByte(reader, 0),
                    OrchestratorVersion: GetNullableString(reader, 1),
                    MinimumWorkerVersion: GetNullableString(reader, 2),
                    RunWorkerVersion: GetNullableString(reader, 3),
                    JournalSchemaVersion: GetNullableInt16(reader, 4),
                    OperationStatus: GetNullableByte(reader, 7),
                    ActionType: GetNullableString(reader, 8),
                    HandlerVersion: GetNullableString(reader, 9),
                    ResponseContractId: GetNullableString(reader, 10),
                    ResponseContractVersion: GetNullableInt32(reader, 11),
                    ParserVersion: GetNullableString(reader, 12),
                    ValidatorVersion: GetNullableString(reader, 13),
                    Count: reader.GetInt64(14),
                    WriterArtifactSchemaVersion: GetNullableInt16(reader, 5),
                    WriterArtifactSha256: GetNullableString(reader, 6)));
            }
            catch (Exception exception) when (IsReaderShapeFailure(exception))
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.InvalidSourceShape,
                    exception);
            }
        }
    }

    private static async Task<ReplayDeveloperToolSessionAggregateRecord> ReadDeveloperToolSessionsAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        if (!await ReadAsync(reader, cancellationToken))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.InvalidSourceShape);
        }

        ReplayDeveloperToolSessionAggregateRecord record;
        try
        {
            record = new ReplayDeveloperToolSessionAggregateRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4));
        }
        catch (Exception exception) when (IsReaderShapeFailure(exception))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.InvalidSourceShape,
                exception);
        }

        if (await ReadAsync(reader, cancellationToken))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.InvalidSourceShape);
        }

        return record;
    }

    private static async Task<bool> ReadAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsSqlReadFailure(exception))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.QueryFailed,
                exception);
        }
    }

    private static async Task<bool> NextResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.NextResultAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsSqlReadFailure(exception))
        {
            throw new ReplayContractScanException(
                ReplayContractScanFailureCode.QueryFailed,
                exception);
        }
    }

    private static byte? GetNullableByte(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetByte(ordinal);

    private static short? GetNullableInt16(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt16(ordinal);

    private static int? GetNullableInt32(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static long? GetNullableInt64(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static bool? GetNullableBoolean(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetBoolean(ordinal);

    private static string? GetNullableString(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static bool IsSqlReadFailure(Exception exception) =>
        exception is SqlException or InvalidOperationException or TimeoutException or SecurityException;

    private static bool IsReaderShapeFailure(Exception exception) =>
        exception is InvalidCastException or IndexOutOfRangeException or OverflowException;
}
