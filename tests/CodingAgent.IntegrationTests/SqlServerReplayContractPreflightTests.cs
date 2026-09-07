using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using System.Data;
using System.Text.Json;
using CodingAgent.ReplayContractPreflight;
using Microsoft.Data.SqlClient;

namespace CodingAgent.IntegrationTests;

[Collection(SqlServerAgentJobStoreCollection.Name)]
public sealed class SqlServerReplayContractPreflightTests(SqlServerAgentJobStoreDatabase database)
{
    private static readonly string WriterArtifactSha256 = new('a', 64);
    private static readonly string TargetDeploymentRouteSha256 = new('d', 64);
    private static readonly string TargetEnvironmentSha256 = new('c', 64);
    private static readonly CommandTargetEnvironmentFingerprint TargetEnvironment = new(
        CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
        CommandTargetEnvironmentContractProtocol.DescriptorContractId,
        TargetEnvironmentSha256);

    private const string MinimalSchema = """
        CREATE SCHEMA agent AUTHORIZATION dbo;
        GO

        CREATE TABLE agent.AgentJobs
        (
            JobId uniqueidentifier NOT NULL PRIMARY KEY,
            DeploymentRouteSchemaVersion smallint NULL,
            DeploymentRouteSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL
        );

        CREATE TABLE agent.AgentRunAttempts
        (
            RunAttemptId uniqueidentifier NOT NULL PRIMARY KEY,
            JobId uniqueidentifier NOT NULL,
            Status tinyint NOT NULL,
            OrchestratorVersion nvarchar(64) NOT NULL,
            MinimumWorkerVersion nvarchar(64) NOT NULL,
            WorkerVersion nvarchar(64) NOT NULL,
            JournalSchemaVersion smallint NOT NULL,
            WriterArtifactSchemaVersion smallint NULL,
            WriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
            CONSTRAINT FK_AgentRunAttempts_AgentJobs
                FOREIGN KEY (JobId) REFERENCES agent.AgentJobs(JobId)
        );

        CREATE TABLE agent.AgentNodeExecutions
        (
            NodeExecutionId uniqueidentifier NOT NULL PRIMARY KEY,
            RunAttemptId uniqueidentifier NOT NULL,
            NodeType nvarchar(100) NOT NULL,
            Status tinyint NOT NULL,
            HandlerVersion nvarchar(64) NOT NULL,
            SchemaVersion smallint NOT NULL
        );

        CREATE TABLE agent.AgentActionOperations
        (
            OperationId uniqueidentifier NOT NULL PRIMARY KEY,
            NodeExecutionId uniqueidentifier NOT NULL,
            ActionType nvarchar(100) NOT NULL,
            Status tinyint NOT NULL,
            ReplayClass tinyint NOT NULL,
            DispatchCount int NOT NULL,
            ExternalIdentity nvarchar(512) NULL,
            WorkerVersion nvarchar(64) NOT NULL,
            HandlerVersion nvarchar(64) NOT NULL,
            SchemaVersion smallint NOT NULL,
            ExpectedReceiptSchemaVersion smallint NULL,
            PreparedWriterArtifactSchemaVersion smallint NULL,
            PreparedWriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
            DispatchWriterArtifactSchemaVersion smallint NULL,
            DispatchWriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
            CommandExecutionContractSchemaVersion smallint NULL,
            CommandEnvironmentSchemaVersion smallint NULL,
            CommandEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
            CommandTargetEnvironmentSchemaVersion smallint NULL,
            CommandTargetEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            CommandTargetEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,
            CommandExecutionBackend nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
            CommandEnvironmentDescriptorContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            CommandBackendContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            CommandLifecycleContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            CommandCaptureContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            CommandRoutingContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            CommandToolContractId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            CommandToolArtifactSchemaVersion smallint NULL,
            CommandToolArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL
        );

        CREATE TABLE agent.AgentLlmOperations
        (
            OperationId uniqueidentifier NOT NULL PRIMARY KEY,
            RunAttemptId uniqueidentifier NOT NULL,
            ActionType nvarchar(128) NOT NULL,
            HandlerVersion nvarchar(128) NOT NULL,
            ResponseContractId nvarchar(256) NOT NULL,
            ResponseContractVersion int NOT NULL,
            ParserVersion nvarchar(128) NOT NULL,
            ValidatorVersion nvarchar(128) NOT NULL,
            Status tinyint NOT NULL,
            CONSTRAINT FK_AgentLlmOperations_RunAttempts
                FOREIGN KEY (RunAttemptId) REFERENCES agent.AgentRunAttempts(RunAttemptId)
        );

        CREATE TABLE agent.AgentActionObservations
        (
            ObservationId bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
            OperationId uniqueidentifier NOT NULL,
            ObservationSequence int NOT NULL,
            ObservationType nvarchar(100) NOT NULL,
            ReceiptSchemaVersion smallint NOT NULL,
            WorkerVersion nvarchar(64) NOT NULL,
            WriterArtifactSchemaVersion smallint NULL,
            WriterArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL
        );

        CREATE TABLE agent.AgentDeveloperSessionCheckpoints
        (
            SessionId uniqueidentifier NOT NULL PRIMARY KEY,
            RunAttemptId uniqueidentifier NOT NULL,
            State tinyint NOT NULL,
            ToolSessionContractSchemaVersion smallint NULL,
            ToolSessionProtocolId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            ToolSessionProviderId nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
            ToolCatalogSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL
        );
        """;

    [SqlServerConfiguredFact]
    public async Task SqlSource_EmptyJournalCompletesAllFiveResultSets()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Null(report.ScanFailureCode);
        Assert.Empty(report.Issues);
        Assert.Equal(0, report.RunRecordsScanned);
        Assert.Equal(0, report.NodeRecordsScanned);
        Assert.Equal(0, report.ActionRecordsScanned);
        Assert.Equal(0, report.LlmOperationGroupsScanned);
        Assert.Equal(0, report.LlmOperationRecordsScanned);
        Assert.Equal(0, report.CompatibleLlmOperationRecords);
        Assert.Equal(0, report.DeveloperToolSessionRecordsScanned);
        Assert.Equal(0, report.CompatibleDeveloperToolSessionRecords);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_ActiveExactRunNodeAndActionAreDetectedAndBlockedAsUnprovable()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(connectionString, Guid.NewGuid(), nodeId, 0, 1, 0, null);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(1, report.RunRecordsScanned);
        Assert.Equal(1, report.NodeRecordsScanned);
        Assert.Equal(1, report.ActionRecordsScanned);
        Assert.Equal(
            3,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable).Count);
        Assert.DoesNotContain(
            report.Issues,
            issue => issue.Code is ReplayContractPreflightIssueCode.UnsupportedNodeContract or
                ReplayContractPreflightIssueCode.UnsupportedActionContract or
                ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.UnsupportedWriterArtifactIdentitySchema or
                ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.MissingDeploymentRouteIdentity or
                ReplayContractPreflightIssueCode.PartialDeploymentRouteIdentity or
                ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity or
                ReplayContractPreflightIssueCode.DeploymentRouteMismatch or
                ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract or
                ReplayContractPreflightIssueCode.PartialCommandTargetEnvironmentContract or
                ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract or
                ReplayContractPreflightIssueCode.CommandTargetEnvironmentMismatch);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_LlmReplayContractsScanStatusesZeroThroughThreeAndRejectLegacyParserPrivately()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);

        for (byte status = 0; status <= 5; status++)
        {
            await InsertLlmOperationAsync(
                connectionString,
                Guid.NewGuid(),
                runId,
                status,
                "strict-json-single-object/v1");
        }

        await InsertLlmOperationAsync(
            connectionString,
            Guid.NewGuid(),
            runId,
            3,
            "semantic-kernel-json/v2");

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(5, report.LlmOperationGroupsScanned);
        Assert.Equal(5, report.LlmOperationRecordsScanned);
        Assert.Equal(0, report.CompatibleLlmOperationRecords);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract).Count);
        Assert.Equal(
            5,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable).Count);

        var reportJson = JsonSerializer.Serialize(report);
        foreach (var replayIdentityValue in new[]
                 {
                     "semantic-kernel-json/v2",
                     "semantic-kernel-json/v10",
                     "strict-json-single-object/v1",
                     "task-plan",
                     "task-plan-validator/v1",
                     "llm/json-completion"
                 })
        {
            Assert.DoesNotContain(replayIdentityValue, reportJson, StringComparison.Ordinal);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_DeploymentRouteClassifiesExactMissingPartialInvalidAndMismatchPrivately()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var mismatchedSha256 = new string('e', 64);

        await InsertRunAsync(connectionString, Guid.NewGuid(), 0);
        await InsertRunAsync(
            connectionString,
            Guid.NewGuid(),
            0,
            ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            WriterArtifactSha256,
            null,
            null);
        await InsertRunAsync(
            connectionString,
            Guid.NewGuid(),
            0,
            ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            WriterArtifactSha256,
            AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
            null);
        await InsertRunAsync(
            connectionString,
            Guid.NewGuid(),
            0,
            ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            WriterArtifactSha256,
            2,
            mismatchedSha256);
        await InsertRunAsync(
            connectionString,
            Guid.NewGuid(),
            0,
            ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            WriterArtifactSha256,
            AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
            mismatchedSha256);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(5, report.RunRecordsScanned);
        Assert.Equal(
            5,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.MissingDeploymentRouteIdentity).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.PartialDeploymentRouteIdentity).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.DeploymentRouteMismatch).Count);

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(TargetDeploymentRouteSha256, json, StringComparison.Ordinal);
        Assert.DoesNotContain(mismatchedSha256, json, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_ActiveDeveloperToolSessionContractsAreMutuallyExclusiveAndPrivate()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var activeRunId = Guid.NewGuid();
        var unknownRunId = Guid.NewGuid();
        var terminalRunId = Guid.NewGuid();
        var current = DeveloperToolSessionContractProtocol.Current;
        var exactSessionId = Guid.NewGuid();
        var unsupportedSessionId = Guid.NewGuid();
        var invalidCatalog = new string('A', 64);
        const string unsupportedProtocol = "codingagent-tool-session/v2";
        const string providerEndpoint = "https://provider.example.invalid/private";
        await InsertRunAsync(connectionString, activeRunId, 0);
        await InsertRunAsync(connectionString, unknownRunId, 99);
        await InsertRunAsync(connectionString, terminalRunId, 1);
        await InsertDeveloperSessionCheckpointAsync(
            connectionString,
            exactSessionId,
            activeRunId,
            0,
            current.SchemaVersion,
            current.ProtocolId,
            current.ProviderId,
            current.ToolCatalogSha256);
        await InsertDeveloperSessionCheckpointAsync(
            connectionString,
            Guid.NewGuid(),
            unknownRunId,
            1,
            current.SchemaVersion,
            current.ProtocolId,
            current.ProviderId,
            current.ToolCatalogSha256);
        await InsertDeveloperSessionCheckpointAsync(
            connectionString,
            Guid.NewGuid(),
            activeRunId,
            0,
            null,
            null,
            null,
            null);
        await InsertDeveloperSessionCheckpointAsync(
            connectionString,
            Guid.NewGuid(),
            activeRunId,
            1,
            current.SchemaVersion,
            null,
            null,
            null);
        await InsertDeveloperSessionCheckpointAsync(
            connectionString,
            Guid.NewGuid(),
            activeRunId,
            0,
            0,
            current.ProtocolId,
            current.ProviderId,
            invalidCatalog);
        await InsertDeveloperSessionCheckpointAsync(
            connectionString,
            unsupportedSessionId,
            activeRunId,
            0,
            current.SchemaVersion,
            unsupportedProtocol,
            current.ProviderId,
            current.ToolCatalogSha256);
        await InsertDeveloperSessionCheckpointAsync(
            connectionString,
            Guid.NewGuid(),
            activeRunId,
            2,
            null,
            null,
            null,
            null);
        await InsertDeveloperSessionCheckpointAsync(
            connectionString,
            Guid.NewGuid(),
            terminalRunId,
            0,
            null,
            null,
            null,
            null);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(6, report.DeveloperToolSessionRecordsScanned);
        Assert.Equal(2, report.CompatibleDeveloperToolSessionRecords);
        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.MissingDeveloperToolSessionContract &&
            issue.Count == 1);
        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.PartialDeveloperToolSessionContract &&
            issue.Count == 1);
        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.InvalidDeveloperToolSessionContract &&
            issue.Count == 1);
        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.UnsupportedDeveloperToolSessionContract &&
            issue.Count == 1);
        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable);

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(current.ToolCatalogSha256, json, StringComparison.Ordinal);
        Assert.DoesNotContain(invalidCatalog, json, StringComparison.Ordinal);
        Assert.DoesNotContain(exactSessionId.ToString("D"), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(unsupportedSessionId.ToString("D"), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(unsupportedProtocol, json, StringComparison.Ordinal);
        Assert.DoesNotContain(providerEndpoint, json, StringComparison.Ordinal);
        Assert.DoesNotContain("ToolCatalogSha256", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ToolSessionProtocolId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ToolSessionProviderId", json, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_WriterArtifactIdentityShapesFailClosedWithoutLeakingDigests()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var uppercaseSha256 = new string('A', 64);
        var shortSha256 = new string('b', 63);
        var nonHexSha256 = new string('g', 64);

        await InsertRunAsync(connectionString, Guid.NewGuid(), 0);
        await InsertRunAsync(connectionString, Guid.NewGuid(), 0, null, null);
        await InsertRunAsync(connectionString, Guid.NewGuid(), 0, 1, null);
        await InsertRunAsync(connectionString, Guid.NewGuid(), 0, null, WriterArtifactSha256);
        await InsertRunAsync(connectionString, Guid.NewGuid(), 0, 2, WriterArtifactSha256);
        await InsertRunAsync(connectionString, Guid.NewGuid(), 0, 1, uppercaseSha256);
        await InsertRunAsync(connectionString, Guid.NewGuid(), 0, 1, shortSha256);
        await InsertRunAsync(connectionString, Guid.NewGuid(), 0, 1, nonHexSha256);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(8, report.RunRecordsScanned);
        Assert.Equal(
            8,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.UnsupportedWriterArtifactIdentitySchema).Count);
        Assert.Equal(
            5,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity).Count);
        Assert.Equal(0, report.CompatibleRunRecords);
        foreach (var digest in new[] { WriterArtifactSha256, uppercaseSha256, shortSha256, nonHexSha256 })
        {
            Assert.All(
                report.Issues,
                issue =>
                {
                    Assert.DoesNotContain(digest, issue.Description, StringComparison.Ordinal);
                    Assert.DoesNotContain(digest, issue.Remediation, StringComparison.Ordinal);
                });
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_LegacyMissingCommandExecutionContractFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(connectionString, operationId, nodeId, 0, 1, 0, null);
        await ExecuteRestrictedAsync(connectionString, $"""
            UPDATE agent.AgentActionOperations
            SET CommandExecutionContractSchemaVersion = NULL,
                CommandEnvironmentSchemaVersion = NULL,
                CommandEnvironmentSha256 = NULL,
                CommandExecutionBackend = NULL,
                CommandEnvironmentDescriptorContractId = NULL,
                CommandBackendContractId = NULL,
                CommandLifecycleContractId = NULL,
                CommandCaptureContractId = NULL,
                CommandRoutingContractId = NULL,
                CommandToolContractId = NULL,
                CommandToolArtifactSchemaVersion = NULL,
                CommandToolArtifactSha256 = NULL,
                CommandTargetEnvironmentSchemaVersion = NULL,
                CommandTargetEnvironmentDescriptorContractId = NULL,
                CommandTargetEnvironmentSha256 = NULL
            WHERE OperationId = '{operationId:D}';
            """);

        var report = await ScanAsync(connectionString);

        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.MissingCommandExecutionContract);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_PartialCommandExecutionContractFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(connectionString, operationId, nodeId, 0, 1, 0, null);
        await ExecuteRestrictedAsync(connectionString, $"""
            UPDATE agent.AgentActionOperations
            SET CommandCaptureContractId = NULL
            WHERE OperationId = '{operationId:D}';
            """);

        var report = await ScanAsync(connectionString);

        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.PartialCommandExecutionContract);
        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_CommandTargetEnvironmentClassifiesExactMissingPartialInvalidAndMismatchPrivately()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var exactOperationId = Guid.NewGuid();
        var missingOperationId = Guid.NewGuid();
        var partialOperationId = Guid.NewGuid();
        var invalidOperationId = Guid.NewGuid();
        var mismatchOperationId = Guid.NewGuid();
        var mismatchedDigest = new string('d', 64);
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        foreach (var operationId in new[]
                 {
                     exactOperationId,
                     missingOperationId,
                     partialOperationId,
                     invalidOperationId,
                     mismatchOperationId
                 })
        {
            await InsertActionAsync(connectionString, operationId, nodeId, 0, 1, 0, null);
        }

        await ExecuteRestrictedAsync(connectionString, $"""
            UPDATE agent.AgentActionOperations
            SET CommandTargetEnvironmentSchemaVersion = NULL,
                CommandTargetEnvironmentDescriptorContractId = NULL,
                CommandTargetEnvironmentSha256 = NULL
            WHERE OperationId = '{missingOperationId:D}';

            UPDATE agent.AgentActionOperations
            SET CommandTargetEnvironmentSha256 = NULL
            WHERE OperationId = '{partialOperationId:D}';

            UPDATE agent.AgentActionOperations
            SET CommandTargetEnvironmentSchemaVersion = 1
            WHERE OperationId = '{invalidOperationId:D}';

            UPDATE agent.AgentActionOperations
            SET CommandTargetEnvironmentSha256 = '{mismatchedDigest}'
            WHERE OperationId = '{mismatchOperationId:D}';
            """);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(5, report.ActionRecordsScanned);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.PartialCommandTargetEnvironmentContract).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.CommandTargetEnvironmentMismatch).Count);

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(TargetEnvironmentSha256, json, StringComparison.Ordinal);
        Assert.DoesNotContain(mismatchedDigest, json, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandTargetEnvironmentSha256", json, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_CommandToolArtifactClassifiesExactMissingPartialInvalidAndMismatchPrivately()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var exactOperationId = Guid.NewGuid();
        var missingOperationId = Guid.NewGuid();
        var partialOperationId = Guid.NewGuid();
        var invalidSchemaOperationId = Guid.NewGuid();
        var uppercaseOperationId = Guid.NewGuid();
        var nonHexOperationId = Guid.NewGuid();
        var mismatchOperationId = Guid.NewGuid();
        var uppercaseDigest = new string('A', 64);
        var nonHexDigest = new string('g', 64);
        var mismatchedDigest = new string('d', 64);
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        foreach (var operationId in new[]
                 {
                     exactOperationId,
                     missingOperationId,
                     partialOperationId,
                     invalidSchemaOperationId,
                     uppercaseOperationId,
                     nonHexOperationId,
                     mismatchOperationId
                 })
        {
            await InsertActionAsync(connectionString, operationId, nodeId, 0, 1, 0, null);
        }

        await ExecuteRestrictedAsync(connectionString, $"""
            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSchemaVersion = NULL,
                CommandToolArtifactSha256 = NULL
            WHERE OperationId = '{missingOperationId:D}';

            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSha256 = NULL
            WHERE OperationId = '{partialOperationId:D}';

            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSchemaVersion = 2
            WHERE OperationId = '{invalidSchemaOperationId:D}';

            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSha256 = '{uppercaseDigest}'
            WHERE OperationId = '{uppercaseOperationId:D}';

            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSha256 = '{nonHexDigest}'
            WHERE OperationId = '{nonHexOperationId:D}';

            UPDATE agent.AgentActionOperations
            SET CommandToolArtifactSha256 = '{mismatchedDigest}'
            WHERE OperationId = '{mismatchOperationId:D}';
            """);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(7, report.ActionRecordsScanned);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.MissingCommandToolArtifactIdentity).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.PartialCommandToolArtifactIdentity).Count);
        Assert.Equal(
            3,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.InvalidCommandToolArtifactIdentity).Count);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.CommandToolArtifactMismatch).Count);

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(WriterArtifactSha256, json, StringComparison.Ordinal);
        Assert.DoesNotContain(uppercaseDigest, json, StringComparison.Ordinal);
        Assert.DoesNotContain(nonHexDigest, json, StringComparison.Ordinal);
        Assert.DoesNotContain(mismatchedDigest, json, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandToolArtifactSha256", json, StringComparison.OrdinalIgnoreCase);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_NonCommandTargetEnvironmentEvidenceIsDetectedWithoutProjectingDigest()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(connectionString, operationId, nodeId, 0, 1, 0, null);
        await ExecuteRestrictedAsync(connectionString, $"""
            UPDATE agent.AgentActionOperations
            SET ActionType = N'file/create',
                HandlerVersion = N'developer-text-edit/v1',
                SchemaVersion = 1,
                ExpectedReceiptSchemaVersion = 1,
                CommandExecutionContractSchemaVersion = NULL,
                CommandEnvironmentSchemaVersion = NULL,
                CommandEnvironmentSha256 = NULL,
                CommandExecutionBackend = NULL,
                CommandEnvironmentDescriptorContractId = NULL,
                CommandBackendContractId = NULL,
                CommandLifecycleContractId = NULL,
                CommandCaptureContractId = NULL,
                CommandRoutingContractId = NULL,
                CommandToolContractId = NULL
            WHERE OperationId = '{operationId:D}';
            """);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(
            1,
            Assert.Single(
                report.Issues,
                issue => issue.Code ==
                    ReplayContractPreflightIssueCode.UnexpectedCommandExecutionContract).Count);
        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(TargetEnvironmentSha256, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlSource_InvalidTargetEnvironmentIsRejectedBeforeConnectionLookup()
    {
        var environmentVariable = "CODING_AGENT_TEST_REPLAY_PREFLIGHT_MISSING_" +
            Guid.NewGuid().ToString("N").ToUpperInvariant();
        Environment.SetEnvironmentVariable(environmentVariable, null);
        var source = new SqlServerReplayContractRecordSource(environmentVariable, 30);
        var invalidTarget = TargetEnvironment with
        {
            Sha256 = TargetEnvironmentSha256.ToUpperInvariant()
        };

        var exception = await Assert.ThrowsAsync<ReplayContractScanException>(
            () => source.ReadAsync(invalidTarget));

        Assert.Equal(ReplayContractScanFailureCode.SourceConfigurationInvalid, exception.FailureCode);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_HistoricalHostV3ContractIsUnsupportedByDockerProductionManifest()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(connectionString, operationId, nodeId, 0, 1, 0, null);
        await ExecuteRestrictedAsync(connectionString, $"""
            UPDATE agent.AgentActionOperations
            SET CommandExecutionContractSchemaVersion = 3,
                CommandExecutionBackend = N'host',
                CommandEnvironmentDescriptorContractId = N'command-execution-environment/host/v3',
                CommandBackendContractId = N'command-execution/host/v1',
                CommandLifecycleContractId = N'command-execution-lifecycle/host-process/v1',
                CommandCaptureContractId = N'command-capture/host-process/v1',
                CommandTargetEnvironmentSchemaVersion = 1,
                CommandTargetEnvironmentDescriptorContractId = N'command-target-environment/v1'
            WHERE OperationId = '{operationId:D}';
            """);

        var report = await ScanAsync(connectionString);

        Assert.Contains(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract);
        Assert.DoesNotContain(report.Issues, issue =>
            issue.Code == ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_ActiveActionUnderTerminalParentIsNotHiddenByRunFilter()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 1);
        await InsertNodeAsync(connectionString, nodeId, runId, 2);
        await InsertActionAsync(connectionString, Guid.NewGuid(), nodeId, 0, 1, 0, null);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(0, report.RunRecordsScanned);
        Assert.Equal(0, report.NodeRecordsScanned);
        Assert.Equal(1, report.ActionRecordsScanned);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.RunAttemptNotRunning);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.ActionParentNodeNotActive);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_MissingOrMismatchedExpectedReceiptContractFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(
            connectionString, Guid.NewGuid(), nodeId, 0, 1, 0, null,
            expectedReceiptSchemaVersion: null);
        await InsertActionAsync(
            connectionString, Guid.NewGuid(), nodeId, 0, 1, 0, null,
            expectedReceiptSchemaVersion: 1);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.MissingExpectedReceiptContract &&
                issue.Count == 1);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.ExpectedReceiptContractMismatch &&
                issue.Count == 1);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_ObservedReceiptMustMatchFrozenExpectedReceiptContract()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(
            connectionString, operationId, nodeId, 2, 1, 1,
            "opaque-external-identity", expectedReceiptSchemaVersion: 2);
        await InsertObservationAsync(connectionString, operationId, 1, "command.result", 1);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.ObservationContractMismatch);
        Assert.DoesNotContain(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.ExpectedReceiptContractMismatch);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_DuplicateObservationIsAggregatedAndFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(
            connectionString,
            operationId,
            nodeId,
            2,
            1,
            1,
            "opaque-external-identity");
        await InsertObservationAsync(connectionString, operationId, 1, "command.result", 2);
        await InsertObservationAsync(connectionString, operationId, 2, "command.result", 2);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.ObservedActionLifecycleInvalid);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.ObservationContractMismatch);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_UnknownStatusesAreNotSilentlyFilteredOut()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 99);
        await InsertNodeAsync(connectionString, nodeId, runId, 99);
        await InsertActionAsync(connectionString, Guid.NewGuid(), nodeId, 99, 99, 0, null);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Equal(1, report.RunRecordsScanned);
        Assert.Equal(1, report.NodeRecordsScanned);
        Assert.Equal(1, report.ActionRecordsScanned);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.InvalidRunAggregate);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.InvalidNodeAggregate);
        Assert.Contains(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.InvalidActionAggregate);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_PreparedActionWithoutPrepareWriterArtifactIdentityFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(
            connectionString,
            Guid.NewGuid(),
            nodeId,
            0,
            1,
            0,
            null,
            includePreparedWriterArtifactIdentity: false);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Contains(
            report.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity &&
                issue.Count == 1);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_DispatchedActionWithoutDispatchWriterArtifactIdentityFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(
            connectionString,
            Guid.NewGuid(),
            nodeId,
            1,
            1,
            1,
            "opaque-external-identity",
            includeDispatchWriterArtifactIdentity: false);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Contains(
            report.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.MissingOperationDispatchWriterArtifactIdentity &&
                issue.Count == 1);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_UnsupportedDispatchWriterArtifactIdentitySchemaFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(
            connectionString,
            Guid.NewGuid(),
            nodeId,
            1,
            1,
            1,
            "opaque-external-identity",
            dispatchWriterArtifactSchemaVersion: 2);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Contains(
            report.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.UnsupportedOperationDispatchWriterArtifactIdentitySchema &&
                issue.Count == 1);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_InvalidObservationWriterArtifactIdentityFailsClosedWithoutLeakingDigest()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var sentinelDigest = new string('G', 64);
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(
            connectionString,
            operationId,
            nodeId,
            2,
            1,
            1,
            "opaque-external-identity");
        await InsertObservationAsync(
            connectionString,
            operationId,
            1,
            "command.result",
            2,
            writerArtifactSha256: sentinelDigest);

        var report = await ScanAsync(connectionString);
        var reportJson = JsonSerializer.Serialize(report);

        Assert.True(report.ScanCompleted);
        Assert.Contains(
            report.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity &&
                issue.Count == 1);
        Assert.DoesNotContain(sentinelDigest, reportJson, StringComparison.Ordinal);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_MissingObservationWriterArtifactIdentityFailsClosed()
    {
        database.RequireAvailable();
        var connectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await InsertRunAsync(connectionString, runId, 0);
        await InsertNodeAsync(connectionString, nodeId, runId, 0);
        await InsertActionAsync(
            connectionString,
            operationId,
            nodeId,
            2,
            1,
            1,
            "opaque-external-identity");
        await InsertObservationAsync(
            connectionString,
            operationId,
            1,
            "command.result",
            2,
            includeWriterArtifactIdentity: false);

        var report = await ScanAsync(connectionString);

        Assert.True(report.ScanCompleted);
        Assert.Contains(
            report.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity &&
                issue.Count == 1);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_MissingObservationTableReturnsIncompleteScan()
    {
        database.RequireAvailable();
        var schema = MinimalSchema.Replace(
            "CREATE TABLE agent.AgentActionObservations",
            "CREATE TABLE agent.AgentActionObservations_Missing",
            StringComparison.Ordinal);
        var connectionString = await database.CreateDatabaseAsync(schema);

        var report = await ScanAsync(connectionString);

        Assert.False(report.ScanCompleted);
        Assert.Equal(ReplayContractScanFailureCode.QueryFailed.ToString(), report.ScanFailureCode);
        Assert.Equal(0, report.RunRecordsScanned);
        Assert.Equal(0, report.NodeRecordsScanned);
        Assert.Equal(0, report.ActionRecordsScanned);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_MissingDeveloperSessionCheckpointTableReturnsIncompleteScan()
    {
        database.RequireAvailable();
        var schema = MinimalSchema.Replace(
            "CREATE TABLE agent.AgentDeveloperSessionCheckpoints",
            "CREATE TABLE agent.AgentDeveloperSessionCheckpoints_Missing",
            StringComparison.Ordinal);
        var connectionString = await database.CreateDatabaseAsync(schema);

        var report = await ScanAsync(connectionString);

        Assert.False(report.ScanCompleted);
        Assert.Equal(ReplayContractScanFailureCode.QueryFailed.ToString(), report.ScanFailureCode);
        Assert.Equal(0, report.DeveloperToolSessionRecordsScanned);
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_SelectOnlyIdentityCanScanButCannotMutateJournalTables()
    {
        database.RequireAvailable();
        var adminConnectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var runId = Guid.NewGuid();
        await InsertRunAsync(adminConnectionString, runId, 0);
        var identity = await CreateSelectOnlyIdentityAsync(adminConnectionString, includeObservations: true);

        try
        {
            var report = await ScanAsync(identity.ConnectionString);

            Assert.True(report.ScanCompleted);
            Assert.Equal(1, report.RunRecordsScanned);
            Assert.Contains(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable);

            await Assert.ThrowsAsync<SqlException>(
                () => ExecuteRestrictedAsync(
                    identity.ConnectionString,
                    "INSERT agent.AgentRunAttempts DEFAULT VALUES;"));
            await Assert.ThrowsAsync<SqlException>(
                () => ExecuteRestrictedAsync(
                    identity.ConnectionString,
                    "UPDATE agent.AgentRunAttempts SET Status = Status WHERE 1 = 0;"));
            await Assert.ThrowsAsync<SqlException>(
                () => ExecuteRestrictedAsync(
                    identity.ConnectionString,
                    "DELETE FROM agent.AgentRunAttempts WHERE 1 = 0;"));
        }
        finally
        {
            await DropLoginAsync(adminConnectionString, identity.LoginName);
        }
    }

    [SqlServerConfiguredFact]
    public async Task SqlSource_MissingSelectGrantReturnsIncompleteScan()
    {
        database.RequireAvailable();
        var adminConnectionString = await database.CreateDatabaseAsync(MinimalSchema);
        var identity = await CreateSelectOnlyIdentityAsync(adminConnectionString, includeObservations: false);

        try
        {
            var report = await ScanAsync(identity.ConnectionString);

            Assert.False(report.ScanCompleted);
            Assert.Equal(ReplayContractScanFailureCode.QueryFailed.ToString(), report.ScanFailureCode);
            Assert.Empty(report.Issues);
        }
        finally
        {
            await DropLoginAsync(adminConnectionString, identity.LoginName);
        }
    }

    private static async Task<ReplayContractPreflightReport> ScanAsync(string connectionString)
    {
        var environmentVariable = "CODING_AGENT_TEST_REPLAY_PREFLIGHT_" +
            Guid.NewGuid().ToString("N").ToUpperInvariant();
        Environment.SetEnvironmentVariable(environmentVariable, connectionString);
        try
        {
            var manifest = await ReplayContractManifestLoader.LoadAsync(RepositoryTestPaths.GetReviewedReplayContractManifest());
            return await ReplayContractPreflightScanner.ScanAsync(
                new SqlServerReplayContractRecordSource(environmentVariable, 30),
                manifest,
                AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
                new AgentWriterArtifactIdentity(
                    AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
                    WriterArtifactSha256),
                new AgentDeploymentRouteIdentity(
                    AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
                    TargetDeploymentRouteSha256),
                TargetEnvironment,
                TimeProvider.System);
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentVariable, null);
        }
    }

    private static Task InsertRunAsync(
        string connectionString,
        Guid runAttemptId,
        byte status) =>
        InsertRunAsync(
            connectionString,
            runAttemptId,
            status,
            ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            WriterArtifactSha256);

    private static Task InsertRunAsync(
        string connectionString,
        Guid runAttemptId,
        byte status,
        short? writerArtifactSchemaVersion,
        string? writerArtifactSha256) =>
        InsertRunAsync(
            connectionString,
            runAttemptId,
            status,
            writerArtifactSchemaVersion,
            writerArtifactSha256,
            AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
            TargetDeploymentRouteSha256);

    private static async Task InsertRunAsync(
        string connectionString,
        Guid runAttemptId,
        byte status,
        short? writerArtifactSchemaVersion,
        string? writerArtifactSha256,
        short? deploymentRouteSchemaVersion,
        string? deploymentRouteSha256)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.AgentJobs
                (JobId, DeploymentRouteSchemaVersion, DeploymentRouteSha256)
            VALUES
                (@RunAttemptId, @DeploymentRouteSchemaVersion, @DeploymentRouteSha256);

            INSERT agent.AgentRunAttempts
                (RunAttemptId, JobId, Status, OrchestratorVersion, MinimumWorkerVersion,
                 WorkerVersion, JournalSchemaVersion, WriterArtifactSchemaVersion,
                 WriterArtifactSha256)
            VALUES
                (@RunAttemptId, @RunAttemptId, @Status, N'agent-orchestrator/v1',
                 N'coding-agent-worker/v1', N'coding-agent-worker/v1', 1,
                 @WriterArtifactSchemaVersion, @WriterArtifactSha256);
            """;
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
        command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt) { Value = status });
        command.Parameters.Add(new SqlParameter("@WriterArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = (object?)writerArtifactSchemaVersion ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@WriterArtifactSha256", SqlDbType.Char, 64)
        {
            Value = (object?)writerArtifactSha256 ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@DeploymentRouteSchemaVersion", SqlDbType.SmallInt)
        {
            Value = (object?)deploymentRouteSchemaVersion ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@DeploymentRouteSha256", SqlDbType.Char, 64)
        {
            Value = (object?)deploymentRouteSha256 ?? DBNull.Value
        });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertLlmOperationAsync(
        string connectionString,
        Guid operationId,
        Guid runAttemptId,
        byte status,
        string parserVersion)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.AgentLlmOperations
                (OperationId, RunAttemptId, ActionType, HandlerVersion, ResponseContractId,
                 ResponseContractVersion, ParserVersion, ValidatorVersion, Status)
            VALUES
                (@OperationId, @RunAttemptId, N'llm/json-completion',
                 N'semantic-kernel-json/v10', N'task-plan', 1, @ParserVersion,
                 N'task-plan-validator/v1', @Status);
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier)
        {
            Value = operationId
        });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        command.Parameters.Add(new SqlParameter("@ParserVersion", SqlDbType.NVarChar, 128)
        {
            Value = parserVersion
        });
        command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt) { Value = status });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertNodeAsync(
        string connectionString,
        Guid nodeExecutionId,
        Guid runAttemptId,
        byte status)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.AgentNodeExecutions
                (NodeExecutionId, RunAttemptId, NodeType, Status, HandlerVersion, SchemaVersion)
            VALUES
                (@NodeExecutionId, @RunAttemptId, N'validation/command-sequence', @Status,
                 N'durable-command-node/v5', 5);
            """;
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = nodeExecutionId });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier) { Value = runAttemptId });
        command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt) { Value = status });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertActionAsync(
        string connectionString,
        Guid operationId,
        Guid nodeExecutionId,
        byte status,
        byte replayClass,
        int dispatchCount,
        string? externalIdentity,
        short? expectedReceiptSchemaVersion = 2,
        bool includePreparedWriterArtifactIdentity = true,
        bool includeDispatchWriterArtifactIdentity = true,
        short preparedWriterArtifactSchemaVersion = ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        string? preparedWriterArtifactSha256 = null,
        short dispatchWriterArtifactSchemaVersion = ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        string? dispatchWriterArtifactSha256 = null,
        short commandToolArtifactSchemaVersion = AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        string? commandToolArtifactSha256 = null)
    {
        var persistDispatchWriterArtifactIdentity = dispatchCount == 1 &&
            includeDispatchWriterArtifactIdentity;
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.AgentActionOperations
                (OperationId, NodeExecutionId, ActionType, Status, ReplayClass, DispatchCount,
                 ExternalIdentity, WorkerVersion, HandlerVersion, SchemaVersion,
                 ExpectedReceiptSchemaVersion, PreparedWriterArtifactSchemaVersion,
                 PreparedWriterArtifactSha256, DispatchWriterArtifactSchemaVersion,
                 DispatchWriterArtifactSha256, CommandExecutionContractSchemaVersion,
                 CommandEnvironmentSchemaVersion, CommandEnvironmentSha256,
                 CommandTargetEnvironmentSchemaVersion,
                 CommandTargetEnvironmentDescriptorContractId, CommandTargetEnvironmentSha256,
                 CommandExecutionBackend, CommandEnvironmentDescriptorContractId,
                 CommandBackendContractId, CommandLifecycleContractId,
                 CommandCaptureContractId, CommandRoutingContractId, CommandToolContractId,
                 CommandToolArtifactSchemaVersion, CommandToolArtifactSha256)
            VALUES
                (@OperationId, @NodeExecutionId, N'process/command', @Status, @ReplayClass,
                 @DispatchCount, @ExternalIdentity, N'coding-agent-worker/v1',
                 N'dotnet-tool-command/v3', 2, @ExpectedReceiptSchemaVersion,
                 @PreparedWriterArtifactSchemaVersion, @PreparedWriterArtifactSha256,
                 @DispatchWriterArtifactSchemaVersion, @DispatchWriterArtifactSha256,
                 8, 2, REPLICATE('b', 64), 6, N'command-target-environment/v6',
                 REPLICATE('c', 64), N'docker',
                 N'command-execution-environment/docker/v11', N'command-execution/docker/v5',
                 N'command-execution-lifecycle/docker-durable-container/v5',
                 N'codingagent-command-capture/v1',
                 N'command-execution-routing/dotnet-docker-otherwise-host/v1',
                 N'dotnet-tool-command/v3', @CommandToolArtifactSchemaVersion,
                 @CommandToolArtifactSha256);
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@NodeExecutionId", SqlDbType.UniqueIdentifier) { Value = nodeExecutionId });
        command.Parameters.Add(new SqlParameter("@Status", SqlDbType.TinyInt) { Value = status });
        command.Parameters.Add(new SqlParameter("@ReplayClass", SqlDbType.TinyInt) { Value = replayClass });
        command.Parameters.Add(new SqlParameter("@DispatchCount", SqlDbType.Int) { Value = dispatchCount });
        command.Parameters.Add(new SqlParameter("@ExternalIdentity", SqlDbType.NVarChar, 512)
        {
            Value = (object?)externalIdentity ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@ExpectedReceiptSchemaVersion", SqlDbType.SmallInt)
        {
            Value = (object?)expectedReceiptSchemaVersion ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@PreparedWriterArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = includePreparedWriterArtifactIdentity
                ? preparedWriterArtifactSchemaVersion
                : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@PreparedWriterArtifactSha256", SqlDbType.Char, 64)
        {
            Value = includePreparedWriterArtifactIdentity
                ? preparedWriterArtifactSha256 ?? WriterArtifactSha256
                : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@DispatchWriterArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = persistDispatchWriterArtifactIdentity
                ? dispatchWriterArtifactSchemaVersion
                : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@DispatchWriterArtifactSha256", SqlDbType.Char, 64)
        {
            Value = persistDispatchWriterArtifactIdentity
                ? dispatchWriterArtifactSha256 ?? WriterArtifactSha256
                : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@CommandToolArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = commandToolArtifactSchemaVersion
        });
        command.Parameters.Add(new SqlParameter("@CommandToolArtifactSha256", SqlDbType.Char, 64)
        {
            Value = commandToolArtifactSha256 ?? WriterArtifactSha256
        });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertDeveloperSessionCheckpointAsync(
        string connectionString,
        Guid sessionId,
        Guid runAttemptId,
        byte state,
        short? schemaVersion,
        string? protocolId,
        string? providerId,
        string? toolCatalogSha256)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.AgentDeveloperSessionCheckpoints
                (SessionId, RunAttemptId, State, ToolSessionContractSchemaVersion,
                 ToolSessionProtocolId, ToolSessionProviderId, ToolCatalogSha256)
            VALUES
                (@SessionId, @RunAttemptId, @State, @SchemaVersion,
                 @ProtocolId, @ProviderId, @ToolCatalogSha256);
            """;
        command.Parameters.Add(new SqlParameter("@SessionId", SqlDbType.UniqueIdentifier)
        {
            Value = sessionId
        });
        command.Parameters.Add(new SqlParameter("@RunAttemptId", SqlDbType.UniqueIdentifier)
        {
            Value = runAttemptId
        });
        command.Parameters.Add(new SqlParameter("@State", SqlDbType.TinyInt) { Value = state });
        command.Parameters.Add(new SqlParameter("@SchemaVersion", SqlDbType.SmallInt)
        {
            Value = (object?)schemaVersion ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@ProtocolId", SqlDbType.NVarChar, 128)
        {
            Value = (object?)protocolId ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@ProviderId", SqlDbType.NVarChar, 128)
        {
            Value = (object?)providerId ?? DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@ToolCatalogSha256", SqlDbType.Char, 64)
        {
            Value = (object?)toolCatalogSha256 ?? DBNull.Value
        });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertObservationAsync(
        string connectionString,
        Guid operationId,
        int sequence,
        string observationType,
        short receiptSchemaVersion,
        bool includeWriterArtifactIdentity = true,
        short writerArtifactSchemaVersion = ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        string? writerArtifactSha256 = null)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT agent.AgentActionObservations
                (OperationId, ObservationSequence, ObservationType, ReceiptSchemaVersion, WorkerVersion,
                 WriterArtifactSchemaVersion, WriterArtifactSha256)
            VALUES
                (@OperationId, @Sequence, @ObservationType, @ReceiptSchemaVersion,
                 N'coding-agent-worker/v1', @WriterArtifactSchemaVersion, @WriterArtifactSha256);
            """;
        command.Parameters.Add(new SqlParameter("@OperationId", SqlDbType.UniqueIdentifier) { Value = operationId });
        command.Parameters.Add(new SqlParameter("@Sequence", SqlDbType.Int) { Value = sequence });
        command.Parameters.Add(new SqlParameter("@ObservationType", SqlDbType.NVarChar, 100) { Value = observationType });
        command.Parameters.Add(new SqlParameter("@ReceiptSchemaVersion", SqlDbType.SmallInt) { Value = receiptSchemaVersion });
        command.Parameters.Add(new SqlParameter("@WriterArtifactSchemaVersion", SqlDbType.SmallInt)
        {
            Value = includeWriterArtifactIdentity
                ? writerArtifactSchemaVersion
                : DBNull.Value
        });
        command.Parameters.Add(new SqlParameter("@WriterArtifactSha256", SqlDbType.Char, 64)
        {
            Value = includeWriterArtifactIdentity
                ? writerArtifactSha256 ?? WriterArtifactSha256
                : DBNull.Value
        });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<RestrictedSqlIdentity> CreateSelectOnlyIdentityAsync(
        string adminConnectionString,
        bool includeObservations)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var loginName = "CodingAgentReplay_" + suffix;
        var userName = "CodingAgentReplay_" + suffix;
        var password = "Replay!" + Guid.NewGuid().ToString("N") + "aA1";
        var escapedPassword = password.Replace("'", "''", StringComparison.Ordinal);
        var masterBuilder = new SqlConnectionStringBuilder(adminConnectionString)
        {
            InitialCatalog = "master",
            Pooling = false
        };

        await using (var master = new SqlConnection(masterBuilder.ConnectionString))
        {
            await master.OpenAsync();
            await using var command = master.CreateCommand();
            command.CommandText = $"""
                CREATE LOGIN [{loginName}]
                    WITH PASSWORD = N'{escapedPassword}', CHECK_POLICY = OFF, CHECK_EXPIRATION = OFF;
                """;
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            await using var databaseConnection = new SqlConnection(adminConnectionString);
            await databaseConnection.OpenAsync();
            await using var command = databaseConnection.CreateCommand();
            command.CommandText = $"""
                CREATE USER [{userName}] FOR LOGIN [{loginName}];
                GRANT SELECT ON OBJECT::agent.AgentJobs TO [{userName}];
                GRANT SELECT ON OBJECT::agent.AgentRunAttempts TO [{userName}];
                GRANT SELECT ON OBJECT::agent.AgentNodeExecutions TO [{userName}];
                GRANT SELECT ON OBJECT::agent.AgentActionOperations TO [{userName}];
                GRANT SELECT ON OBJECT::agent.AgentLlmOperations TO [{userName}];
                GRANT SELECT ON OBJECT::agent.AgentDeveloperSessionCheckpoints TO [{userName}];
                {(includeObservations
                        ? $"GRANT SELECT ON OBJECT::agent.AgentActionObservations TO [{userName}];"
                        : string.Empty)}
                """;
            await command.ExecuteNonQueryAsync();
        }
        catch
        {
            await DropLoginAsync(adminConnectionString, loginName);
            throw;
        }

        var restrictedBuilder = new SqlConnectionStringBuilder(adminConnectionString)
        {
            IntegratedSecurity = false,
            UserID = loginName,
            Password = password,
            Pooling = false
        };
        return new RestrictedSqlIdentity(restrictedBuilder.ConnectionString, loginName);
    }

    private static async Task ExecuteRestrictedAsync(string connectionString, string commandText)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropLoginAsync(string adminConnectionString, string loginName)
    {
        var masterBuilder = new SqlConnectionStringBuilder(adminConnectionString)
        {
            InitialCatalog = "master",
            Pooling = false
        };
        await using var connection = new SqlConnection(masterBuilder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"IF SUSER_ID(N'{loginName}') IS NOT NULL DROP LOGIN [{loginName}];";
        await command.ExecuteNonQueryAsync();
    }

    private sealed record RestrictedSqlIdentity(string ConnectionString, string LoginName);

}
