using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using CodingAgent.Application.ActionJournal;
using CodingAgent.ReplayContractPreflight;

namespace CodingAgent.UnitTests;

public sealed class ReplayContractPreflightTests
{
    private static readonly DateTimeOffset GeneratedAt =
        new(2026, 8, 21, 3, 0, 0, TimeSpan.Zero);
    private static readonly string WriterArtifactSha256 = new('a', 64);
    private static readonly AgentWriterArtifactIdentity TargetWriterArtifact = new(
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        WriterArtifactSha256);
    private static readonly AgentDeploymentRouteIdentity TargetDeploymentRoute = new(
        AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion,
        new string('d', 64));
    private static readonly CommandTargetEnvironmentFingerprint TargetEnvironment = new(
        CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
        CommandTargetEnvironmentContractProtocol.DescriptorContractId,
        new string('c', 64));

    public static TheoryData<short?, string?, ReplayContractPreflightIssueCode>
        InvalidWriterArtifactIdentities => new()
        {
            { null, null, ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity },
            { 1, null, ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity },
            { null, WriterArtifactSha256, ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity },
            { 2, WriterArtifactSha256, ReplayContractPreflightIssueCode.UnsupportedWriterArtifactIdentitySchema },
            { 1, new string('A', 64), ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity },
            { 1, new string('a', 63), ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity },
            { 1, new string('g', 64), ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity }
        };

    public static TheoryData<short?, string?, ReplayContractPreflightIssueCode>
        InvalidDeploymentRouteIdentities => new()
        {
            { null, null, ReplayContractPreflightIssueCode.MissingDeploymentRouteIdentity },
            { 1, null, ReplayContractPreflightIssueCode.PartialDeploymentRouteIdentity },
            { null, new string('e', 64), ReplayContractPreflightIssueCode.PartialDeploymentRouteIdentity },
            { 2, new string('e', 64), ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity },
            { 1, new string('E', 64), ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity },
            { 1, new string('e', 63), ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity },
            { 1, new string('g', 64), ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity },
            { 1, new string('e', 64), ReplayContractPreflightIssueCode.DeploymentRouteMismatch }
        };

    [Fact]
    public void ManifestLoader_LoadsReviewedManifestAndHashesRawBytes()
    {
        var bytes = File.ReadAllBytes(RepositoryTestPaths.GetReviewedReplayContractManifest());

        var envelope = ReplayContractManifestLoader.Load(bytes);

        Assert.Equal(ReplayContractManifestProtocol.CurrentSchemaVersion, envelope.Manifest.SchemaVersion);
        Assert.Equal("coding-agent-worker-v1", envelope.Manifest.ManifestId);
        Assert.Equal(7, envelope.Manifest.Contracts.Count);
        Assert.Equal(5, envelope.Manifest.LlmContracts.Count);
        Assert.All(
            envelope.Manifest.LlmContracts,
            contract => Assert.Equal(
                LlmJsonParserContracts.StrictSingleObjectV1,
                contract.ParserVersion));
        Assert.Contains(
            envelope.Manifest.LlmContracts,
            contract => contract.ResponseContractId == "developer-action" &&
                contract.HandlerVersion == "semantic-kernel-json/v10" &&
                contract.ValidatorVersion == "developer-action-validator/v1");
        var commandContract = Assert.Single(
            envelope.Manifest.Contracts,
            contract => string.Equals(contract.ActionType, "process/command", StringComparison.Ordinal));
        var executionContract = Assert.IsType<ReplayCommandExecutionContract>(
            commandContract.CommandExecutionContract);
        Assert.Equal(DurableCommandExecutionContractProtocol.CurrentSchemaVersion, executionContract.SchemaVersion);
        Assert.Equal(CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
            executionContract.EnvironmentSchemaVersion);
        Assert.Equal(DurableCommandExecutionContractProtocol.DockerBackend, executionContract.Backend);
        Assert.Equal(
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            executionContract.EnvironmentDescriptorContractId);
        Assert.Equal(DurableCommandExecutionContractProtocol.DockerBackendContractId,
            executionContract.BackendContractId);
        Assert.Equal(DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
            executionContract.LifecycleContractId);
        Assert.Equal(DurableCommandExecutionContractProtocol.DockerCaptureContractId,
            executionContract.CaptureContractId);
        Assert.Equal(DurableCommandExecutionContractProtocol.RoutingContractId,
            executionContract.RoutingContractId);
        Assert.Equal(commandContract.ActionHandlerVersion, executionContract.ToolContractId);
        Assert.Equal(AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            executionContract.ToolArtifactSchemaVersion);
        Assert.Equal(DurableCommandExecutionContractProtocol.TargetWriterArtifactBinding,
            executionContract.ToolArtifactBinding);
        Assert.Equal(64, envelope.Sha256.Length);
        Assert.All(envelope.Sha256, character => Assert.True(char.IsAsciiHexDigitLower(character)));
    }

    [Fact]
    public void ManifestLoader_RejectsDuplicateRootProperty()
    {
        var json = ReadReviewedManifest().Replace(
            "{\n",
            "{\n  \"schemaVersion\": \"coding-agent-replay-contract-manifest/v1\",\n",
            StringComparison.Ordinal);

        var exception = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(ReplayContractManifestFailureCode.DuplicateJsonProperty, exception.FailureCode);
    }

    [Fact]
    public void ManifestLoader_RejectsDuplicateNestedProperty()
    {
        var json = ReadReviewedManifest().Replace(
            "      \"contractId\": \"command.process-command\",",
            "      \"contractId\": \"command.process-command\",\n" +
            "      \"contractId\": \"command.process-command\",",
            StringComparison.Ordinal);

        var exception = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(ReplayContractManifestFailureCode.DuplicateJsonProperty, exception.FailureCode);
    }

    [Fact]
    public void ManifestLoader_RejectsDuplicateCommandExecutionContractProperty()
    {
        var json = ReadReviewedManifest().Replace(
            "        \"schemaVersion\": 8,",
            "        \"schemaVersion\": 8,\n        \"schemaVersion\": 8,",
            StringComparison.Ordinal);

        var exception = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(ReplayContractManifestFailureCode.DuplicateJsonProperty, exception.FailureCode);
    }

    [Fact]
    public void ManifestLoader_RejectsUnknownCommandExecutionContractProperty()
    {
        var json = ReadReviewedManifest().Replace(
            "        \"schemaVersion\": 8,",
            "        \"unknown\": true,\n        \"schemaVersion\": 8,",
            StringComparison.Ordinal);

        var exception = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(ReplayContractManifestFailureCode.UnknownJsonProperty, exception.FailureCode);
    }

    [Fact]
    public void ManifestLoader_RequiresExactCommandToolArtifactBinding()
    {
        static JsonObject CommandExecutionContract(JsonObject manifest) =>
            manifest["contracts"]!.AsArray()
                .Select(node => node!.AsObject())
                .Single(value => (string?)value["actionType"] == "process/command")
                ["commandExecutionContract"]!.AsObject();

        var mutations = new Action<JsonObject>[]
        {
            manifest => CommandExecutionContract(manifest).Remove("toolArtifactSchemaVersion"),
            manifest => CommandExecutionContract(manifest).Remove("toolArtifactBinding"),
            manifest => CommandExecutionContract(manifest)["toolArtifactSchemaVersion"] = 2,
            manifest => CommandExecutionContract(manifest)["toolArtifactBinding"] = "manifest-label/v1"
        };

        foreach (var mutate in mutations)
        {
            var manifest = ParseReviewedManifest();
            mutate(manifest);

            var exception = Assert.Throws<ReplayContractManifestException>(() =>
                ReplayContractManifestLoader.Load(
                    Encoding.UTF8.GetBytes(manifest.ToJsonString())));

            Assert.Equal(ReplayContractManifestFailureCode.InvalidManifest, exception.FailureCode);
        }
    }

    [Fact]
    public void ManifestLoader_RequiresCommandExecutionContractOnlyForCommands()
    {
        var missing = ParseReviewedManifest();
        var contracts = missing["contracts"]!.AsArray();
        var command = contracts
            .Select(node => node!.AsObject())
            .Single(value => (string?)value["actionType"] == "process/command");
        var reviewedExecutionContract = command["commandExecutionContract"]!.DeepClone();
        command.Remove("commandExecutionContract");

        var missingException = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(missing.ToJsonString())));
        Assert.Equal(ReplayContractManifestFailureCode.InvalidManifest, missingException.FailureCode);

        var unexpected = ParseReviewedManifest();
        var file = unexpected["contracts"]!.AsArray()
            .Select(node => node!.AsObject())
            .First(value => (string?)value["actionType"] == "file/create");
        file["commandExecutionContract"] = reviewedExecutionContract;

        var unexpectedException = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(unexpected.ToJsonString())));
        Assert.Equal(ReplayContractManifestFailureCode.InvalidManifest, unexpectedException.FailureCode);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("contract")]
    public void ManifestLoader_RejectsUnknownProperties(string location)
    {
        var json = ReadReviewedManifest();
        json = location == "root"
            ? json.Replace("{\n", "{\n  \"unknown\": true,\n", StringComparison.Ordinal)
            : json.Replace(
                "      \"contractId\": \"command.process-command\",",
                "      \"unknown\": true,\n" +
                "      \"contractId\": \"command.process-command\",",
                StringComparison.Ordinal);

        var exception = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(ReplayContractManifestFailureCode.UnknownJsonProperty, exception.FailureCode);
    }

    [Fact]
    public void ManifestLoader_RejectsUnknownLlmContractProperty()
    {
        var json = ReadReviewedManifest().Replace(
            "      \"contractId\": \"llm.code-patch\",",
            "      \"unknown\": true,\n" +
            "      \"contractId\": \"llm.code-patch\",",
            StringComparison.Ordinal);

        var exception = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(ReplayContractManifestFailureCode.UnknownJsonProperty, exception.FailureCode);
    }

    [Fact]
    public void ManifestLoader_RejectsMissingOrDuplicateLlmContractTuple()
    {
        var missing = ParseReviewedManifest();
        missing.Remove("llmContracts");
        var missingException = Assert.Throws<ReplayContractManifestException>(() =>
            ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(missing.ToJsonString())));
        Assert.Equal(ReplayContractManifestFailureCode.InvalidManifest, missingException.FailureCode);

        var duplicate = ParseReviewedManifest();
        var contracts = duplicate["llmContracts"]!.AsArray();
        var first = contracts[0]!.DeepClone().AsObject();
        first["contractId"] = "llm.duplicate";
        contracts.Insert(1, first);
        var duplicateException = Assert.Throws<ReplayContractManifestException>(() =>
            ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(duplicate.ToJsonString())));
        Assert.Equal(ReplayContractManifestFailureCode.InvalidManifest, duplicateException.FailureCode);
    }

    [Fact]
    public void ManifestLoader_RejectsWildcardVersion()
    {
        var json = ReadReviewedManifest().Replace(
            "\"agent-orchestrator/v1\"",
            "\"agent-orchestrator/*\"",
            StringComparison.Ordinal);

        var exception = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(ReplayContractManifestFailureCode.InvalidManifest, exception.FailureCode);
    }

    [Fact]
    public void ManifestLoader_RejectsDuplicateExactTuple()
    {
        var json = ReadReviewedManifest().Replace(
            "\"contractId\": \"developer.file-delete\",\n" +
            "      \"nodeType\": \"developer/file-mutation-sequence\",\n" +
            "      \"nodeHandlerVersion\": \"durable-file-node/v1\",\n" +
            "      \"nodeSchemaVersion\": 1,\n" +
            "      \"actionType\": \"file/delete\"",
            "\"contractId\": \"developer.file-delete\",\n" +
            "      \"nodeType\": \"developer/file-mutation-sequence\",\n" +
            "      \"nodeHandlerVersion\": \"durable-file-node/v1\",\n" +
            "      \"nodeSchemaVersion\": 1,\n" +
            "      \"actionType\": \"file/create\"",
            StringComparison.Ordinal);

        var exception = Assert.Throws<ReplayContractManifestException>(
            () => ReplayContractManifestLoader.Load(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(ReplayContractManifestFailureCode.InvalidManifest, exception.FailureCode);
    }

    [Fact]
    public async Task Scanner_ResumableLlmOperationsRequireExactReviewedReplayTuple()
    {
        var supported = Enumerable.Range(0, 4)
            .Select(status => CurrentLlmOperation(1) with { OperationStatus = (byte)status })
            .ToArray();
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [],
            ReplayDeveloperToolSessionAggregateRecord.Empty,
            supported));

        Assert.True(report.ScanCompleted);
        Assert.Equal(4, report.LlmOperationGroupsScanned);
        Assert.Equal(4, report.LlmOperationRecordsScanned);
        Assert.Equal(0, report.CompatibleLlmOperationRecords);
        Assert.Equal(
            4,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable).Count);
        Assert.DoesNotContain(
            report.Issues,
            issue => issue.Code is ReplayContractPreflightIssueCode.InvalidLlmOperationAggregate or
                ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract);

        var staleParser = CurrentLlmOperation(2) with
        {
            ParserVersion = "semantic-kernel-json/v2"
        };
        report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [],
            ReplayDeveloperToolSessionAggregateRecord.Empty,
            [staleParser]));

        Assert.Equal(
            2,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract).Count);
        Assert.DoesNotContain("semantic-kernel-json/v2", JsonSerializer.Serialize(report), StringComparison.Ordinal);

        var staleHandler = CurrentLlmOperation(3) with
        {
            HandlerVersion = "semantic-kernel-json/v3"
        };
        report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [],
            ReplayDeveloperToolSessionAggregateRecord.Empty,
            [staleHandler]));

        Assert.Equal(
            3,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract).Count);
        Assert.DoesNotContain("semantic-kernel-json/v3", JsonSerializer.Serialize(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scanner_InvalidLlmOperationIdentityFailsClosed()
    {
        var invalid = CurrentLlmOperation(3) with
        {
            OperationStatus = 5,
            ResponseContractVersion = 0,
            ParserVersion = null
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [],
            ReplayDeveloperToolSessionAggregateRecord.Empty,
            [invalid]));

        Assert.Equal(
            3,
            Assert.Single(
                report.Issues,
                issue => issue.Code == ReplayContractPreflightIssueCode.InvalidLlmOperationAggregate).Count);
        Assert.DoesNotContain(
            report.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract);
    }

    [Fact]
    public async Task Scanner_EmptyJournalIsCompatible()
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], []));

        Assert.True(report.ScanCompleted);
        Assert.Null(report.ScanFailureCode);
        Assert.Empty(report.Issues);
        Assert.Equal(0, report.RunRecordsScanned);
        Assert.Equal(0, report.NodeRecordsScanned);
        Assert.Equal(0, report.ActionRecordsScanned);
    }

    [Fact]
    public async Task Scanner_ActiveExactContractsRemainUnprovableWithValidRunLevelWriterArtifactIdentity()
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [CurrentRun(2)],
            [CurrentCommandNode(3)],
            [CurrentPreparedCommandAction(5)]));

        Assert.True(report.ScanCompleted);
        var issue = Assert.Single(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable);
        Assert.Equal(10, issue.Count);
        Assert.Equal(2, report.RunRecordsScanned);
        Assert.Equal(3, report.NodeRecordsScanned);
        Assert.Equal(5, report.ActionRecordsScanned);
        Assert.Equal(0, report.CompatibleRunRecords);
        Assert.Equal(0, report.CompatibleNodeRecords);
        Assert.Equal(0, report.CompatibleActionRecords);
        Assert.DoesNotContain(
            report.Issues,
            value => value.Code is ReplayContractPreflightIssueCode.UnsupportedNodeContract or
                ReplayContractPreflightIssueCode.UnsupportedActionContract or
                ReplayContractPreflightIssueCode.UnsupportedReplayClass or
                ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.UnsupportedWriterArtifactIdentitySchema or
                ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.UnsupportedOperationPrepareWriterArtifactIdentitySchema or
                ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.MissingOperationDispatchWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.UnsupportedOperationDispatchWriterArtifactIdentitySchema or
                ReplayContractPreflightIssueCode.InvalidOperationDispatchWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity or
                ReplayContractPreflightIssueCode.UnsupportedObservationWriterArtifactIdentitySchema or
                ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity);
    }

    [Theory]
    [MemberData(nameof(InvalidDeploymentRouteIdentities))]
    public async Task Scanner_InvalidDeploymentRouteIdentityShapesFailClosedWithoutReportingDigests(
        short? schemaVersion,
        string? sha256,
        ReplayContractPreflightIssueCode expectedIssueCode)
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [CurrentRun(2) with
            {
                DeploymentRouteSchemaVersion = schemaVersion,
                DeploymentRouteSha256 = sha256
            }],
            [],
            []));

        Assert.Contains(
            report.Issues,
            value => value.Code == expectedIssueCode && value.Count == 2);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable &&
                value.Count == 2);
        Assert.Equal(0, report.CompatibleRunRecords);

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(TargetDeploymentRoute.Sha256, json, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(sha256))
            Assert.DoesNotContain(sha256, json, StringComparison.Ordinal);
        Assert.All(
            report.Issues,
            issue =>
            {
                Assert.DoesNotContain(
                    TargetDeploymentRoute.Sha256,
                    issue.Description,
                    StringComparison.Ordinal);
                Assert.DoesNotContain(
                    TargetDeploymentRoute.Sha256,
                    issue.Remediation,
                    StringComparison.Ordinal);
            });
    }

    [Fact]
    public async Task Scanner_ExactDeploymentRouteHasNoRouteSpecificIssue()
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot([CurrentRun(2)], [], []));

        Assert.DoesNotContain(
            report.Issues,
            value => value.Code is ReplayContractPreflightIssueCode.MissingDeploymentRouteIdentity or
                ReplayContractPreflightIssueCode.PartialDeploymentRouteIdentity or
                ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity or
                ReplayContractPreflightIssueCode.DeploymentRouteMismatch);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable &&
                value.Count == 2);
    }

    [Fact]
    public async Task Scanner_MissingWriterArtifactIdentityBlocksRunNodeAndActionAggregates()
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [CurrentRun(2) with { WriterArtifactSchemaVersion = null, WriterArtifactSha256 = null }],
            [CurrentCommandNode(3) with { WriterArtifactSchemaVersion = null, WriterArtifactSha256 = null }],
            [CurrentPreparedCommandAction(5) with
            {
                WriterArtifactSchemaVersion = null,
                WriterArtifactSha256 = null
            }]));

        Assert.Equal(
            10,
            Assert.Single(
                report.Issues,
                value => value.Code == ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity).Count);
        Assert.Equal(
            10,
            Assert.Single(
                report.Issues,
                value => value.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable).Count);
        Assert.Equal(0, report.CompatibleRunRecords);
        Assert.Equal(0, report.CompatibleNodeRecords);
        Assert.Equal(0, report.CompatibleActionRecords);
    }

    [Theory]
    [MemberData(nameof(InvalidWriterArtifactIdentities))]
    public async Task Scanner_InvalidWriterArtifactIdentityShapesFailClosedWithoutReportingDigest(
        short? schemaVersion,
        string? sha256,
        ReplayContractPreflightIssueCode expectedIssueCode)
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [CurrentRun(2) with
            {
                WriterArtifactSchemaVersion = schemaVersion,
                WriterArtifactSha256 = sha256
            }],
            [],
            []));

        Assert.Contains(
            report.Issues,
            value => value.Code == expectedIssueCode && value.Count == 2);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable &&
                value.Count == 2);
        Assert.Equal(0, report.CompatibleRunRecords);
        if (!string.IsNullOrEmpty(sha256))
        {
            Assert.DoesNotContain(
                sha256,
                JsonSerializer.Serialize(report),
                StringComparison.Ordinal);
            Assert.All(
                report.Issues,
                issue =>
                {
                    Assert.DoesNotContain(sha256, issue.Description, StringComparison.Ordinal);
                    Assert.DoesNotContain(sha256, issue.Remediation, StringComparison.Ordinal);
                });
        }
    }

    [Fact]
    public async Task Scanner_CommandExecutionContractEvidenceFailsClosedByCategory()
    {
        var missing = CurrentPreparedCommandAction(2) with
        {
            CommandExecutionContractSchemaVersion = null,
            CommandEnvironmentSchemaVersion = null,
            CommandExecutionBackend = null,
            CommandEnvironmentDescriptorContractId = null,
            CommandBackendContractId = null,
            CommandLifecycleContractId = null,
            CommandCaptureContractId = null,
            CommandRoutingContractId = null,
            CommandToolContractId = null,
            CommandToolArtifactSchemaVersion = null,
            CommandToolArtifactSha256 = null,
            MissingCommandExecutionContractCount = 2
        };
        var partial = CurrentPreparedCommandAction(3) with
        {
            CommandCaptureContractId = null,
            PartialCommandExecutionContractCount = 3
        };
        var invalid = CurrentPreparedCommandAction(5) with
        {
            CommandExecutionContractSchemaVersion = 2,
            InvalidCommandEnvironmentDigestCount = 1
        };
        var unsupported = CurrentPreparedCommandAction(7) with
        {
            CommandExecutionBackend = DurableCommandExecutionContractProtocol.HostBackend,
            CommandEnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.HostEnvironmentDescriptorContractId,
            CommandBackendContractId = DurableCommandExecutionContractProtocol.HostBackendContractId,
            CommandLifecycleContractId = DurableCommandExecutionContractProtocol.HostLifecycleContractId,
            CommandCaptureContractId = DurableCommandExecutionContractProtocol.HostCaptureContractId
        };
        var unexpected = CurrentPreparedFileAction(11) with
        {
            CommandExecutionContractSchemaVersion =
                DurableCommandExecutionContractProtocol.CurrentSchemaVersion,
            CommandEnvironmentSchemaVersion =
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
            CommandExecutionBackend = DurableCommandExecutionContractProtocol.DockerBackend,
            CommandEnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            CommandBackendContractId = DurableCommandExecutionContractProtocol.DockerBackendContractId,
            CommandLifecycleContractId = DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
            CommandCaptureContractId = DurableCommandExecutionContractProtocol.DockerCaptureContractId,
            CommandRoutingContractId = DurableCommandExecutionContractProtocol.RoutingContractId,
            CommandToolContractId = "dotnet-tool-command/v3"
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [missing, partial, invalid, unsupported, unexpected]));

        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.MissingCommandExecutionContract &&
            value.Count == 2);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.PartialCommandExecutionContract &&
            value.Count == 3);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.InvalidCommandExecutionContract &&
            value.Count == 8);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract &&
            value.Count == 7);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.UnexpectedCommandExecutionContract &&
            value.Count == 11);
    }

    [Fact]
    public async Task Scanner_CommandToolArtifactIdentityFailsClosedByExactCategory()
    {
        var missing = CurrentPreparedCommandAction(2) with
        {
            CommandToolArtifactSchemaVersion = null,
            CommandToolArtifactSha256 = null
        };
        var partial = CurrentPreparedCommandAction(3) with
        {
            CommandToolArtifactSha256 = null
        };
        var invalid = CurrentPreparedCommandAction(5) with
        {
            CommandToolArtifactSchemaVersion = 2
        };
        var mismatchSha256 = new string('b', 64);
        var mismatch = CurrentPreparedCommandAction(7) with
        {
            CommandToolArtifactSha256 = mismatchSha256
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [missing, partial, invalid, mismatch]));

        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.MissingCommandToolArtifactIdentity &&
            value.Count == 2);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.PartialCommandToolArtifactIdentity &&
            value.Count == 3);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.InvalidCommandToolArtifactIdentity &&
            value.Count == 5);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.CommandToolArtifactMismatch &&
            value.Count == 7);
        Assert.DoesNotContain(mismatchSha256, JsonSerializer.Serialize(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scanner_CommandExecutionContractReportDoesNotExposeEnvironmentIdentity()
    {
        var sentinelEnvironmentIdentity = new string('c', 64);
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [CurrentPreparedCommandAction(1) with
            {
                InvalidCommandEnvironmentDigestCount = 1
            }]));

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(sentinelEnvironmentIdentity, json, StringComparison.Ordinal);
        Assert.DoesNotContain("commandEnvironmentSha256", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("environmentSha256", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Scanner_CommandTargetEnvironmentContractEvidenceFailsClosedByExactCategoryCount()
    {
        var aggregate = CurrentPreparedCommandAction(17) with
        {
            MissingCommandTargetEnvironmentContractCount = 2,
            PartialCommandTargetEnvironmentContractCount = 3,
            InvalidCommandTargetEnvironmentContractCount = 5,
            CommandTargetEnvironmentMismatchCount = 7
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [aggregate]));

        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract &&
            value.Count == 2);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.PartialCommandTargetEnvironmentContract &&
            value.Count == 3);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract &&
            value.Count == 5);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.CommandTargetEnvironmentMismatch &&
            value.Count == 7);
    }

    [Fact]
    public async Task Scanner_CommandTargetEnvironmentCountersMustBeCompleteBoundedAndDisjoint()
    {
        var missingCounter = CurrentPreparedCommandAction(2) with
        {
            MissingCommandTargetEnvironmentContractCount = null
        };
        var negativeCounter = CurrentPreparedCommandAction(3) with
        {
            PartialCommandTargetEnvironmentContractCount = -1
        };
        var excessiveCounter = CurrentPreparedCommandAction(5) with
        {
            InvalidCommandTargetEnvironmentContractCount = 6
        };
        var overlappingCounters = CurrentPreparedCommandAction(7) with
        {
            MissingCommandTargetEnvironmentContractCount = 2,
            PartialCommandTargetEnvironmentContractCount = 2,
            InvalidCommandTargetEnvironmentContractCount = 2,
            CommandTargetEnvironmentMismatchCount = 2
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [missingCounter, negativeCounter, excessiveCounter, overlappingCounters]));

        var issue = Assert.Single(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.InvalidActionAggregate);
        Assert.Equal(17, issue.Count);
        Assert.DoesNotContain(
            report.Issues,
            value => value.Code is
                ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract or
                ReplayContractPreflightIssueCode.PartialCommandTargetEnvironmentContract or
                ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract or
                ReplayContractPreflightIssueCode.CommandTargetEnvironmentMismatch);
    }

    [Fact]
    public async Task Scanner_LegacyCommandExecutionEnvelopeRemainsReadableButUnknownArtifactAndTargetBlockHandoff()
    {
        var action = CurrentPreparedCommandAction(3) with
        {
            CommandExecutionContractSchemaVersion =
                DurableCommandExecutionContractProtocol.LegacySchemaVersion,
            CommandToolArtifactSchemaVersion = null,
            CommandToolArtifactSha256 = null,
            MissingCommandTargetEnvironmentContractCount = 3
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [action]));

        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract &&
            value.Count == 3);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.MissingCommandToolArtifactIdentity &&
            value.Count == 3);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract &&
            value.Count == 3);
        Assert.DoesNotContain(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);
    }

    [Fact]
    public async Task Scanner_PreviousDockerV8EnvelopeRemainsStructuralButBlocksActiveHandoff()
    {
        var action = CurrentPreparedCommandAction(3) with
        {
            CommandExecutionContractSchemaVersion =
                DurableCommandExecutionContractProtocol.PreviousDockerExecutableIdentitySchemaVersion,
            CommandEnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.PreviousDockerEnvironmentDescriptorContractId,
            InvalidCommandTargetEnvironmentContractCount = 3
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [action]));

        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract &&
            value.Count == 3);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract &&
            value.Count == 3);
        Assert.DoesNotContain(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);
    }

    [Fact]
    public async Task Scanner_CurrentSchemaRejectsDockerV8Masquerade()
    {
        var action = CurrentPreparedCommandAction(2) with
        {
            CommandEnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.PreviousDockerEnvironmentDescriptorContractId
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [action]));

        var issue = Assert.Single(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);
        Assert.Equal(2, issue.Count);
        Assert.DoesNotContain(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract);
    }

    [Fact]
    public async Task Scanner_PreviousSchemaRejectsDockerV9Masquerade()
    {
        var action = CurrentPreparedCommandAction(2) with
        {
            CommandExecutionContractSchemaVersion =
                DurableCommandExecutionContractProtocol.PreviousDockerExecutableIdentitySchemaVersion,
            CommandEnvironmentDescriptorContractId =
                DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
            InvalidCommandTargetEnvironmentContractCount = 2
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [action]));

        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.InvalidCommandExecutionContract &&
            value.Count == 2);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract &&
            value.Count == 2);
    }

    [Fact]
    public async Task Scanner_CommandTargetEnvironmentReportDoesNotExposeTargetDigest()
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [CurrentPreparedCommandAction(1) with
            {
                CommandTargetEnvironmentMismatchCount = 1
            }]));

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(TargetEnvironment.Sha256, json, StringComparison.Ordinal);
        Assert.DoesNotContain("commandTargetEnvironmentSha256", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("targetEnvironmentSha256", json, StringComparison.OrdinalIgnoreCase);
        Assert.All(
            report.Issues,
            issue =>
            {
                Assert.DoesNotContain(TargetEnvironment.Sha256, issue.Description, StringComparison.Ordinal);
                Assert.DoesNotContain(TargetEnvironment.Sha256, issue.Remediation, StringComparison.Ordinal);
            });
    }

    [Fact]
    public async Task Scanner_InvalidTargetDeploymentRouteFailsBeforeReadingSource()
    {
        var source = new CountingSource(new ReplayContractScanSnapshot([], [], []));
        var invalidTarget = TargetDeploymentRoute with
        {
            Sha256 = TargetDeploymentRoute.Sha256.ToUpperInvariant()
        };

        var report = await ReplayContractPreflightScanner.ScanAsync(
            source,
            LoadManifest(),
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
            TargetWriterArtifact,
            invalidTarget,
            TargetEnvironment,
            new FixedTimeProvider(GeneratedAt));

        Assert.False(report.ScanCompleted);
        Assert.Equal(
            ReplayContractScanFailureCode.SourceConfigurationInvalid.ToString(),
            report.ScanFailureCode);
        Assert.Equal(0, source.ReadCount);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public async Task Scanner_InvalidTargetEnvironmentFailsBeforeReadingSource()
    {
        var source = new CountingSource(new ReplayContractScanSnapshot([], [], []));
        var invalidTarget = TargetEnvironment with
        {
            Sha256 = TargetEnvironment.Sha256.ToUpperInvariant()
        };

        var report = await ReplayContractPreflightScanner.ScanAsync(
            source,
            LoadManifest(),
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
            TargetWriterArtifact,
            TargetDeploymentRoute,
            invalidTarget,
            new FixedTimeProvider(GeneratedAt));

        Assert.False(report.ScanCompleted);
        Assert.Equal(
            ReplayContractScanFailureCode.SourceConfigurationInvalid.ToString(),
            report.ScanFailureCode);
        Assert.Equal(0, source.ReadCount);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public async Task Scanner_DeveloperToolSessionContractCountsFailClosedByCategory()
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [],
            new ReplayDeveloperToolSessionAggregateRecord(
                RecordCount: 17,
                MissingContractCount: 2,
                PartialContractCount: 3,
                InvalidContractCount: 5,
                UnsupportedContractCount: 7)));

        Assert.Equal(17, report.DeveloperToolSessionRecordsScanned);
        Assert.Equal(0, report.CompatibleDeveloperToolSessionRecords);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.MissingDeveloperToolSessionContract &&
            value.Count == 2);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.PartialDeveloperToolSessionContract &&
            value.Count == 3);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.InvalidDeveloperToolSessionContract &&
            value.Count == 5);
        Assert.Contains(report.Issues, value =>
            value.Code == ReplayContractPreflightIssueCode.UnsupportedDeveloperToolSessionContract &&
            value.Count == 7);
    }

    [Fact]
    public async Task Scanner_ExactDeveloperToolSessionDoesNotRemoveGlobalActiveCompatibilityBlock()
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [CurrentRun(1)],
            [],
            [],
            new ReplayDeveloperToolSessionAggregateRecord(1, 0, 0, 0, 0)));

        Assert.Equal(1, report.DeveloperToolSessionRecordsScanned);
        Assert.Equal(1, report.CompatibleDeveloperToolSessionRecords);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable &&
                value.Count == 1);
        Assert.DoesNotContain(
            report.Issues,
            value => value.Code is
                ReplayContractPreflightIssueCode.MissingDeveloperToolSessionContract or
                ReplayContractPreflightIssueCode.PartialDeveloperToolSessionContract or
                ReplayContractPreflightIssueCode.InvalidDeveloperToolSessionContract or
                ReplayContractPreflightIssueCode.UnsupportedDeveloperToolSessionContract);
    }

    [Fact]
    public async Task Scanner_InvalidDeveloperToolSessionAggregateFailsScanClosed()
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [],
            new ReplayDeveloperToolSessionAggregateRecord(1, 1, 1, 0, 0)));

        Assert.False(report.ScanCompleted);
        Assert.Equal(ReplayContractScanFailureCode.InvalidSourceShape.ToString(), report.ScanFailureCode);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public async Task Scanner_DeveloperToolSessionReportContainsOnlyAggregateCountsAndIssues()
    {
        var sentinelCatalogDigest = new string('d', 64);
        var sentinelSessionId = Guid.NewGuid().ToString("D");
        var sentinelPath = Path.Combine(Path.GetTempPath(), "developer-tool-session-secret");
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [],
            new ReplayDeveloperToolSessionAggregateRecord(1, 0, 0, 0, 1)));

        var json = JsonSerializer.Serialize(
            report,
            new JsonSerializerOptions
            {
                Converters = { new JsonStringEnumConverter() }
            });
        Assert.Contains("DeveloperToolSessionRecordsScanned", json, StringComparison.Ordinal);
        Assert.Contains("UnsupportedDeveloperToolSessionContract", json, StringComparison.Ordinal);
        Assert.DoesNotContain("ToolCatalogSha256", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ToolSessionProtocolId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ToolSessionProviderId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ProviderEndpoint", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sentinelCatalogDigest, json, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelSessionId, json, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelPath, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scanner_OperationAndObservationWriterArtifactProvenanceFailsClosedWithoutDigest()
    {
        var sentinelDigest = new string('b', 64);
        var missingPrepare = CurrentPreparedCommandAction(2) with
        {
            PreparedWriterArtifactSchemaVersion = null,
            PreparedWriterArtifactSha256 = null
        };
        var missingDispatch = CurrentDispatchedCommandAction(3) with
        {
            DispatchWriterArtifactSchemaVersion = null,
            DispatchWriterArtifactSha256 = null
        };
        var unsupportedDispatch = CurrentDispatchedCommandAction(5) with
        {
            DispatchWriterArtifactSchemaVersion = 2,
            DispatchWriterArtifactSha256 = sentinelDigest
        };
        var missingObservation = CurrentObservedCommandAction(7) with
        {
            MinimumObservationWriterArtifactSchemaVersion = null,
            MaximumObservationWriterArtifactSchemaVersion = null,
            MinimumObservationWriterArtifactSha256 = null,
            MaximumObservationWriterArtifactSha256 = null,
            MissingObservationWriterArtifactIdentityCount = 1
        };
        var inconsistentObservation = CurrentObservedCommandAction(11) with
        {
            MaximumObservationWriterArtifactSha256 = sentinelDigest
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [missingPrepare, missingDispatch, unsupportedDispatch, missingObservation, inconsistentObservation]));

        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity &&
                value.Count == 2);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.MissingOperationDispatchWriterArtifactIdentity &&
                value.Count == 3);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.UnsupportedOperationDispatchWriterArtifactIdentitySchema &&
                value.Count == 5);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity &&
                value.Count == 7);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity &&
                value.Count == 11);
        Assert.DoesNotContain(sentinelDigest, JsonSerializer.Serialize(report), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity)]
    [InlineData(1, null, ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity)]
    [InlineData(null, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity)]
    [InlineData(2, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ReplayContractPreflightIssueCode.UnsupportedOperationPrepareWriterArtifactIdentitySchema)]
    [InlineData(1, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity)]
    public async Task Scanner_PrepareWriterArtifactIdentityRejectsMissingPartialUnsupportedAndNonCanonical(
        int? schemaVersion,
        string? sha256,
        ReplayContractPreflightIssueCode expectedCode)
    {
        var report = await ScanAsync(new ReplayContractScanSnapshot(
            [],
            [],
            [CurrentPreparedCommandAction(1) with
            {
                PreparedWriterArtifactSchemaVersion = schemaVersion is null
                    ? null
                    : checked((short)schemaVersion.Value),
                PreparedWriterArtifactSha256 = sha256
            }]));

        Assert.Contains(report.Issues, value => value.Code == expectedCode && value.Count == 1);
        if (sha256 is not null)
            Assert.DoesNotContain(sha256, JsonSerializer.Serialize(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scanner_ObservationProvenanceCountersMustBeCompleteAndBounded()
    {
        var missingCounter = CurrentObservedCommandAction(2) with
        {
            MissingObservationWriterArtifactIdentityCount = null
        };
        var excessiveCounter = CurrentObservedCommandAction(3) with
        {
            PartialObservationWriterArtifactIdentityCount = 2
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [missingCounter, excessiveCounter]));

        Assert.Equal(
            5,
            Assert.Single(
                report.Issues,
                value => value.Code == ReplayContractPreflightIssueCode.InvalidActionAggregate).Count);
    }

    [Fact]
    public async Task Scanner_TerminalParentAndInvalidDispatchShapeFailClosed()
    {
        var action = CurrentPreparedCommandAction(4) with
        {
            RunStatus = 1,
            NodeStatus = 2,
            ActionStatus = 1,
            DispatchCount = 0,
            HasExternalIdentity = false
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [action]));

        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.RunAttemptNotRunning &&
                value.Count == 4);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.ActionParentNodeNotActive &&
                value.Count == 4);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.DispatchedActionLifecycleInvalid &&
                value.Count == 4);
    }

    [Fact]
    public async Task Scanner_MissingOrMismatchedExpectedReceiptContractFailsClosed()
    {
        var missing = CurrentPreparedCommandAction(3) with
        {
            ExpectedReceiptSchemaVersion = null
        };
        var mismatched = CurrentPreparedCommandAction(4) with
        {
            ExpectedReceiptSchemaVersion = 1
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [missing, mismatched]));

        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.MissingExpectedReceiptContract &&
                value.Count == 3);
        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.ExpectedReceiptContractMismatch &&
                value.Count == 4);
        Assert.Equal(0, report.CompatibleActionRecords);
    }

    [Fact]
    public async Task Scanner_ObservedReceiptMetadataMustExactlyMatchManifest()
    {
        var action = CurrentPreparedCommandAction(1) with
        {
            RunStatus = 1,
            ActionStatus = 2,
            DispatchCount = 1,
            HasExternalIdentity = true,
            ObservationCount = 1,
            MinimumObservationSequence = 1,
            MaximumObservationSequence = 1,
            MinimumObservationType = "command.result",
            MaximumObservationType = "command.result",
            MinimumReceiptSchemaVersion = 1,
            MaximumReceiptSchemaVersion = 1,
            MinimumObservationWorkerVersion = "coding-agent-worker/v1",
            MaximumObservationWorkerVersion = "coding-agent-worker/v1"
        };

        var report = await ScanAsync(new ReplayContractScanSnapshot([], [], [action]));

        Assert.Contains(
            report.Issues,
            value => value.Code == ReplayContractPreflightIssueCode.ObservationContractMismatch);
    }

    [Fact]
    public async Task Scanner_UsesLongCountsWithoutIntTruncation()
    {
        var count = (long)int.MaxValue + 25;
        var report = await ScanAsync(new ReplayContractScanSnapshot([CurrentRun(count)], [], []));

        Assert.Equal(count, report.RunRecordsScanned);
        Assert.Equal(
            count,
            Assert.Single(
                report.Issues,
                value => value.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable).Count);
    }

    [Fact]
    public async Task Scanner_UsesSharedStructuredCompatibilityEvaluatorWithoutOpeningActiveHandoff()
    {
        var sourceSha256 = new string('b', 64);
        var source = new AgentWriterArtifactIdentity(
            AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            sourceSha256);
        var crossArtifactAction = CurrentPreparedCommandAction(1) with
        {
            WriterArtifactSha256 = sourceSha256,
            PreparedWriterArtifactSha256 = sourceSha256
        };
        var snapshot = new ReplayContractScanSnapshot([], [], [crossArtifactAction]);

        var noPolicy = await ScanAsync(
            snapshot,
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly);
        Assert.Contains(
            noPolicy.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityReviewedPolicyRequired);
        Assert.Contains(
            noPolicy.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable);

        var runOnlyPolicy = LoadCompatibilityPolicy(source, ["run-attempt"]);
        var missingPrepareGrant = await ScanAsync(snapshot, runOnlyPolicy);
        Assert.DoesNotContain(
            missingPrepareGrant.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityReviewedPolicyRequired);
        Assert.Contains(
            missingPrepareGrant.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityGrantNotFound);

        var fullyGrantedPolicy = LoadCompatibilityPolicy(source, ["run-attempt", "prepare"]);
        var fullyGranted = await ScanAsync(snapshot, fullyGrantedPolicy);
        Assert.DoesNotContain(
            fullyGranted.Issues,
            issue => issue.Code.ToString().StartsWith(
                "WriterArtifactCompatibility",
                StringComparison.Ordinal));
        Assert.Contains(
            fullyGranted.Issues,
            issue => issue.Code == ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable);
        Assert.Equal(0, fullyGranted.CompatibleActionRecords);

        var expired = await ScanAsync(
            snapshot,
            fullyGrantedPolicy,
            GeneratedAt.AddDays(32));
        Assert.Contains(
            expired.Issues,
            issue => issue.Code ==
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityPolicyExpired);
    }

    [Fact]
    public async Task Scanner_CancellationIsIncompleteNotCompatible()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var report = await ReplayContractPreflightScanner.ScanAsync(
            new CancellingSource(),
            LoadManifest(),
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
            TargetWriterArtifact,
            TargetDeploymentRoute,
            TargetEnvironment,
            new FixedTimeProvider(GeneratedAt),
            cancellation.Token);

        Assert.False(report.ScanCompleted);
        Assert.Equal(ReplayContractScanFailureCode.Cancelled.ToString(), report.ScanFailureCode);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void SqlQuery_IsAggregateOnlyFailClosedAndExcludesSensitiveColumns()
    {
        var query = SqlServerReplayContractRecordSource.Query;
        var normalizedQuery = string.Join(
            ' ',
            query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains(
            "WHERE run_record.Status = 0 OR run_record.Status NOT BETWEEN 0 AND 4",
            normalizedQuery,
            StringComparison.Ordinal);
        Assert.Contains(
            "WHERE node_record.Status IN (0, 1) OR node_record.Status NOT BETWEEN 0 AND 5",
            normalizedQuery,
            StringComparison.Ordinal);
        Assert.Contains(
            "WHERE operation_record.Status IN (0, 1, 2) OR operation_record.Status NOT BETWEEN 0 AND 5",
            normalizedQuery,
            StringComparison.Ordinal);
        Assert.Contains(
            "WHERE llm_record.Status IN (0, 1, 2, 3) OR llm_record.Status NOT BETWEEN 0 AND 5",
            normalizedQuery,
            StringComparison.Ordinal);
        Assert.Contains(
            "WHERE session_checkpoint.State IN (0, 1) AND (run_record.Status = 0 OR run_record.Status NOT BETWEEN 0 AND 4)",
            normalizedQuery,
            StringComparison.Ordinal);
        Assert.Equal(6, CountOccurrences(query, "COUNT_BIG(*)"));
        Assert.Equal(5, CountOccurrences(query, "LEFT JOIN"));
        Assert.Equal(1, CountOccurrences(query, "INNER JOIN"));
        Assert.Equal(1, CountOccurrences(query, "OUTER APPLY"));
        Assert.Equal(1, CountOccurrences(query, "CROSS APPLY"));
        Assert.Equal(104, CountOccurrences(query, "COLLATE Latin1_General_100_BIN2"));
        Assert.Contains("%[^-a-z0-9._/]%", query, StringComparison.Ordinal);
        Assert.DoesNotContain("%[^a-z0-9._/-]%", query, StringComparison.Ordinal);
        Assert.Equal(8, CountOccurrences(query, "run_record.WriterArtifactSchemaVersion"));
        Assert.Equal(8, CountOccurrences(query, "run_record.WriterArtifactSha256"));
        Assert.Equal(2, CountOccurrences(query, "job_record.DeploymentRouteSchemaVersion"));
        Assert.Equal(2, CountOccurrences(query, "job_record.DeploymentRouteSha256"));
        Assert.Contains(
            "LEFT JOIN agent.AgentJobs AS job_record ON job_record.JobId = run_record.JobId",
            normalizedQuery,
            StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(query, "operation_record.ExpectedReceiptSchemaVersion"));
        Assert.Equal(2, CountOccurrences(query, "operation_record.PreparedWriterArtifactSchemaVersion"));
        Assert.Equal(2, CountOccurrences(query, "operation_record.PreparedWriterArtifactSha256"));
        Assert.Equal(2, CountOccurrences(query, "operation_record.DispatchWriterArtifactSchemaVersion"));
        Assert.Equal(2, CountOccurrences(query, "operation_record.DispatchWriterArtifactSha256"));
        Assert.Contains("MissingObservationWriterArtifactIdentityCount", query, StringComparison.Ordinal);
        Assert.Contains("PartialObservationWriterArtifactIdentityCount", query, StringComparison.Ordinal);
        Assert.Contains("UnsupportedObservationWriterArtifactIdentitySchemaCount", query, StringComparison.Ordinal);
        Assert.Contains("InvalidObservationWriterArtifactIdentityDigestCount", query, StringComparison.Ordinal);
        Assert.Contains("MissingCommandExecutionContractCount", query, StringComparison.Ordinal);
        Assert.Contains("PartialCommandExecutionContractCount", query, StringComparison.Ordinal);
        Assert.Contains("InvalidCommandEnvironmentDigestCount", query, StringComparison.Ordinal);
        Assert.Contains("MissingCommandTargetEnvironmentContractCount", query, StringComparison.Ordinal);
        Assert.Contains("PartialCommandTargetEnvironmentContractCount", query, StringComparison.Ordinal);
        Assert.Contains("InvalidCommandTargetEnvironmentContractCount", query, StringComparison.Ordinal);
        Assert.Contains("CommandTargetEnvironmentMismatchCount", query, StringComparison.Ordinal);
        Assert.Contains("MissingDeveloperToolSessionContractCount", query, StringComparison.Ordinal);
        Assert.Contains("PartialDeveloperToolSessionContractCount", query, StringComparison.Ordinal);
        Assert.Contains("InvalidDeveloperToolSessionContractCount", query, StringComparison.Ordinal);
        Assert.Contains("UnsupportedDeveloperToolSessionContractCount", query, StringComparison.Ordinal);
        Assert.Equal(8, CountOccurrences(query, "operation_record.CommandExecutionContractSchemaVersion"));
        Assert.Equal(5, CountOccurrences(query, "operation_record.CommandEnvironmentSchemaVersion"));
        Assert.Equal(6, CountOccurrences(query, "operation_record.CommandEnvironmentSha256"));
        Assert.Equal(5, CountOccurrences(query, "operation_record.CommandExecutionBackend"));
        Assert.Equal(5, CountOccurrences(query, "operation_record.CommandEnvironmentDescriptorContractId"));
        Assert.Equal(5, CountOccurrences(query, "operation_record.CommandBackendContractId"));
        Assert.Equal(5, CountOccurrences(query, "operation_record.CommandLifecycleContractId"));
        Assert.Equal(5, CountOccurrences(query, "operation_record.CommandCaptureContractId"));
        Assert.Equal(5, CountOccurrences(query, "operation_record.CommandRoutingContractId"));
        Assert.Equal(5, CountOccurrences(query, "operation_record.CommandToolContractId"));
        Assert.Equal(2, CountOccurrences(query, "operation_record.CommandToolArtifactSchemaVersion"));
        Assert.Equal(2, CountOccurrences(query, "operation_record.CommandToolArtifactSha256"));
        Assert.Equal(8, CountOccurrences(query, "operation_record.CommandTargetEnvironmentSchemaVersion"));
        Assert.Equal(8, CountOccurrences(query, "operation_record.CommandTargetEnvironmentDescriptorContractId"));
        Assert.Equal(11, CountOccurrences(query, "operation_record.CommandTargetEnvironmentSha256"));
        Assert.Equal(4, CountOccurrences(query, "session_checkpoint.ToolSessionContractSchemaVersion"));
        Assert.Equal(5, CountOccurrences(query, "session_checkpoint.ToolSessionProtocolId"));
        Assert.Equal(5, CountOccurrences(query, "session_checkpoint.ToolSessionProviderId"));
        Assert.Equal(5, CountOccurrences(query, "session_checkpoint.ToolCatalogSha256"));
        Assert.DoesNotContain("AS CommandEnvironmentSha256", query, StringComparison.Ordinal);
        Assert.DoesNotContain("AS CommandTargetEnvironmentSha256", query, StringComparison.Ordinal);
        Assert.DoesNotContain("AS ToolCatalogSha256", query, StringComparison.Ordinal);
        Assert.DoesNotContain("session_checkpoint.SessionId", query, StringComparison.Ordinal);

        var resultSets = query.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(5, resultSets.Length);
        var runResultSet = resultSets[0];
        var runGroupByIndex = runResultSet.IndexOf("GROUP BY", StringComparison.Ordinal);
        Assert.True(runGroupByIndex > 0);
        var runProjection = runResultSet[..runGroupByIndex];
        var runGrouping = runResultSet[runGroupByIndex..];
        Assert.Equal(1, CountOccurrences(runProjection, "job_record.DeploymentRouteSchemaVersion"));
        Assert.Equal(1, CountOccurrences(runGrouping, "job_record.DeploymentRouteSchemaVersion"));
        Assert.Equal(1, CountOccurrences(runProjection, "job_record.DeploymentRouteSha256"));
        Assert.Equal(1, CountOccurrences(runGrouping, "job_record.DeploymentRouteSha256"));
        Assert.Contains(
            "job_record.DeploymentRouteSha256 COLLATE Latin1_General_100_BIN2 AS DeploymentRouteSha256",
            runProjection,
            StringComparison.Ordinal);

        foreach (var resultSet in resultSets.Take(4))
        {
            var groupByIndex = resultSet.IndexOf("GROUP BY", StringComparison.Ordinal);
            Assert.True(groupByIndex > 0);
            var projection = resultSet[..groupByIndex];
            var grouping = resultSet[groupByIndex..];
            Assert.Equal(1, CountOccurrences(projection, "run_record.WriterArtifactSchemaVersion"));
            Assert.Equal(1, CountOccurrences(grouping, "run_record.WriterArtifactSchemaVersion"));
            Assert.Equal(1, CountOccurrences(projection, "run_record.WriterArtifactSha256"));
            Assert.Equal(1, CountOccurrences(grouping, "run_record.WriterArtifactSha256"));
            Assert.Contains(
                "run_record.WriterArtifactSha256 COLLATE Latin1_General_100_BIN2 AS WriterArtifactSha256",
                projection,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "operation_record.CommandEnvironmentSha256",
                grouping,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "operation_record.CommandTargetEnvironmentSha256",
                grouping,
                StringComparison.Ordinal);
        }

        var llmResultSet = resultSets[3];
        Assert.Contains("FROM agent.AgentLlmOperations AS llm_record", llmResultSet, StringComparison.Ordinal);
        Assert.DoesNotContain("NodeKey", llmResultSet, StringComparison.Ordinal);
        Assert.DoesNotContain("ActionKey", llmResultSet, StringComparison.Ordinal);
        Assert.DoesNotContain("ParsedResponse", llmResultSet, StringComparison.Ordinal);
        Assert.DoesNotContain("RouteModelId", llmResultSet, StringComparison.Ordinal);
        Assert.DoesNotContain("SystemPromptHash", llmResultSet, StringComparison.Ordinal);
        Assert.DoesNotContain("UserPromptHash", llmResultSet, StringComparison.Ordinal);

        var toolSessionResultSet = resultSets[4];
        var toolSessionFromIndex = toolSessionResultSet.IndexOf("FROM", StringComparison.Ordinal);
        Assert.True(toolSessionFromIndex > 0);
        var toolSessionProjection = toolSessionResultSet[..toolSessionFromIndex];
        Assert.DoesNotContain("GROUP BY", toolSessionResultSet, StringComparison.Ordinal);
        Assert.DoesNotContain("session_checkpoint.", toolSessionProjection, StringComparison.Ordinal);
        Assert.DoesNotContain("ToolCatalogSha256", toolSessionProjection, StringComparison.Ordinal);
        Assert.Equal(5, CountOccurrences(toolSessionProjection, "COUNT_BIG"));

        foreach (var forbidden in new[]
        {
            "ReceiptJson",
            "NodeKey",
            "ActionKey",
            "InputHash",
            "OutputHash",
            "VerificationHash",
            "LeaseOwner",
            "FencingToken",
            "Payload",
            "SessionId",
            "ProviderEndpoint",
            "CommandText"
        })
        {
            Assert.DoesNotContain(forbidden, query, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var forbidden in new[] { " TOP ", " OFFSET ", " FETCH ", " LIMIT " })
        {
            Assert.DoesNotContain(
                forbidden,
                normalizedQuery,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    private static int CountOccurrences(string value, string token) =>
        value.Split(token, StringSplitOptions.None).Length - 1;

    private static Task<ReplayContractPreflightReport> ScanAsync(ReplayContractScanSnapshot snapshot) =>
        ScanAsync(
            snapshot,
            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,
            GeneratedAt);

    private static Task<ReplayContractPreflightReport> ScanAsync(
        ReplayContractScanSnapshot snapshot,
        AgentWriterArtifactCompatibilityPolicy compatibilityPolicy,
        DateTimeOffset? generatedAtUtc = null) =>
        ReplayContractPreflightScanner.ScanAsync(
            new StaticSource(snapshot),
            LoadManifest(),
            compatibilityPolicy,
            TargetWriterArtifact,
            TargetDeploymentRoute,
            TargetEnvironment,
            new FixedTimeProvider(generatedAtUtc ?? GeneratedAt));

    private static AgentWriterArtifactCompatibilityPolicy LoadCompatibilityPolicy(
        AgentWriterArtifactIdentity source,
        IReadOnlyList<string> phases)
    {
        var json = $$"""
            {
              "schemaVersion":"{{AgentWriterArtifactCompatibilityPolicy.CurrentSchemaVersion}}",
              "policyId":"00000000-0000-0000-0000-000000000002",
              "policySequence":1,
              "validFromUtc":"2026-08-20T03:00:00+00:00",
              "validUntilUtc":"2026-09-20T03:00:00+00:00",
              "grants":[
                {
                  "source":{"schemaVersion":1,"sha256":"{{source.Sha256}}"},
                  "target":{"schemaVersion":1,"sha256":"{{TargetWriterArtifact.Sha256}}"},
                  "phases":[{{string.Join(',', phases.Select(value => $"\"{value}\""))}}]
                }
              ],
              "limitations":[]
            }
            """;
        return WriterArtifactCompatibilityTrustTestFixture.Verify(
            json,
            TargetWriterArtifact,
            GeneratedAt);
    }

    private static ReplayContractManifestEnvelope LoadManifest() =>
        ReplayContractManifestLoader.Load(File.ReadAllBytes(RepositoryTestPaths.GetReviewedReplayContractManifest()));

    private static ReplayRunAggregateRecord CurrentRun(long count) => new(
        0,
        "agent-orchestrator/v1",
        "coding-agent-worker/v1",
        "coding-agent-worker/v1",
        1,
        count,
        WriterArtifactSchemaVersion: ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        WriterArtifactSha256: WriterArtifactSha256,
        DeploymentRouteSchemaVersion: TargetDeploymentRoute.SchemaVersion,
        DeploymentRouteSha256: TargetDeploymentRoute.Sha256);

    private static ReplayLlmOperationAggregateRecord CurrentLlmOperation(long count) => new(
        0,
        "agent-orchestrator/v1",
        "coding-agent-worker/v1",
        "coding-agent-worker/v1",
        1,
        (byte)LlmOperationStatus.Prepared,
        "llm/json-completion",
        "semantic-kernel-json/v10",
        "developer-action",
        1,
        LlmJsonParserContracts.StrictSingleObjectV1,
        "developer-action-validator/v1",
        count,
        ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        WriterArtifactSha256);

    private static ReplayNodeAggregateRecord CurrentCommandNode(long count) => new(
        0,
        "agent-orchestrator/v1",
        "coding-agent-worker/v1",
        "coding-agent-worker/v1",
        1,
        "validation/command-sequence",
        0,
        "durable-command-node/v5",
        5,
        count,
        WriterArtifactSchemaVersion: ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        WriterArtifactSha256: WriterArtifactSha256);

    private static ReplayActionAggregateRecord CurrentPreparedCommandAction(long count) => new(
        0,
        "agent-orchestrator/v1",
        "coding-agent-worker/v1",
        "coding-agent-worker/v1",
        1,
        "validation/command-sequence",
        0,
        "durable-command-node/v5",
        5,
        "process/command",
        0,
        1,
        0,
        "coding-agent-worker/v1",
        "dotnet-tool-command/v3",
        2,
        2,
        false,
        0,
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        count,
        WriterArtifactSchemaVersion: ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        WriterArtifactSha256: WriterArtifactSha256,
        PreparedWriterArtifactSchemaVersion: ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        PreparedWriterArtifactSha256: WriterArtifactSha256,
        MissingObservationWriterArtifactIdentityCount: 0,
        PartialObservationWriterArtifactIdentityCount: 0,
        UnsupportedObservationWriterArtifactIdentitySchemaCount: 0,
        InvalidObservationWriterArtifactIdentityDigestCount: 0,
        CommandExecutionContractSchemaVersion:
            DurableCommandExecutionContractProtocol.CurrentSchemaVersion,
        CommandEnvironmentSchemaVersion:
            CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
        CommandExecutionBackend: DurableCommandExecutionContractProtocol.DockerBackend,
        CommandEnvironmentDescriptorContractId:
            DurableCommandExecutionContractProtocol.DockerEnvironmentDescriptorContractId,
        CommandBackendContractId: DurableCommandExecutionContractProtocol.DockerBackendContractId,
        CommandLifecycleContractId: DurableCommandExecutionContractProtocol.DockerLifecycleContractId,
        CommandCaptureContractId: DurableCommandExecutionContractProtocol.DockerCaptureContractId,
        CommandRoutingContractId: DurableCommandExecutionContractProtocol.RoutingContractId,
        CommandToolContractId: "dotnet-tool-command/v3",
        CommandToolArtifactSchemaVersion: AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        CommandToolArtifactSha256: WriterArtifactSha256,
        MissingCommandExecutionContractCount: 0,
        PartialCommandExecutionContractCount: 0,
        InvalidCommandEnvironmentDigestCount: 0);

    private static ReplayActionAggregateRecord CurrentDispatchedCommandAction(long count) =>
        CurrentPreparedCommandAction(count) with
        {
            ActionStatus = 1,
            DispatchCount = 1,
            HasExternalIdentity = true,
            DispatchWriterArtifactSchemaVersion = ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            DispatchWriterArtifactSha256 = WriterArtifactSha256
        };

    private static ReplayActionAggregateRecord CurrentObservedCommandAction(long count) =>
        CurrentDispatchedCommandAction(count) with
        {
            ActionStatus = 2,
            ObservationCount = 1,
            MinimumObservationSequence = 1,
            MaximumObservationSequence = 1,
            MinimumObservationType = "command.result",
            MaximumObservationType = "command.result",
            MinimumReceiptSchemaVersion = 2,
            MaximumReceiptSchemaVersion = 2,
            MinimumObservationWorkerVersion = "coding-agent-worker/v1",
            MaximumObservationWorkerVersion = "coding-agent-worker/v1",
            MinimumObservationWriterArtifactSchemaVersion = ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            MaximumObservationWriterArtifactSchemaVersion = ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion,
            MinimumObservationWriterArtifactSha256 = WriterArtifactSha256,
            MaximumObservationWriterArtifactSha256 = WriterArtifactSha256
        };

    private static ReplayActionAggregateRecord CurrentPreparedFileAction(long count) =>
        CurrentPreparedCommandAction(count) with
        {
            NodeType = "developer/file-mutation-sequence",
            NodeHandlerVersion = "durable-file-node/v1",
            NodeSchemaVersion = 1,
            ActionType = "file/create",
            ActionHandlerVersion = "developer-text-edit/v1",
            ActionSchemaVersion = 1,
            ExpectedReceiptSchemaVersion = 1,
            CommandExecutionContractSchemaVersion = null,
            CommandEnvironmentSchemaVersion = null,
            CommandExecutionBackend = null,
            CommandEnvironmentDescriptorContractId = null,
            CommandBackendContractId = null,
            CommandLifecycleContractId = null,
            CommandCaptureContractId = null,
            CommandRoutingContractId = null,
            CommandToolContractId = null,
            CommandToolArtifactSchemaVersion = null,
            CommandToolArtifactSha256 = null
        };

    private static JsonObject ParseReviewedManifest() =>
        JsonNode.Parse(ReadReviewedManifest())!.AsObject();

    private static string ReadReviewedManifest() =>
        File.ReadAllText(RepositoryTestPaths.GetReviewedReplayContractManifest()).Replace("\r\n", "\n", StringComparison.Ordinal);

    private sealed class StaticSource(ReplayContractScanSnapshot snapshot) : IReplayContractRecordSource
    {
        public Task<ReplayContractScanSnapshot> ReadAsync(
            CommandTargetEnvironmentFingerprint targetEnvironment,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
    }

    private sealed class CountingSource(ReplayContractScanSnapshot snapshot) : IReplayContractRecordSource
    {
        public int ReadCount { get; private set; }

        public Task<ReplayContractScanSnapshot> ReadAsync(
            CommandTargetEnvironmentFingerprint targetEnvironment,
            CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return Task.FromResult(snapshot);
        }
    }

    private sealed class CancellingSource : IReplayContractRecordSource
    {
        public Task<ReplayContractScanSnapshot> ReadAsync(
            CommandTargetEnvironmentFingerprint targetEnvironment,
            CancellationToken cancellationToken = default) =>
            Task.FromCanceled<ReplayContractScanSnapshot>(cancellationToken);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
