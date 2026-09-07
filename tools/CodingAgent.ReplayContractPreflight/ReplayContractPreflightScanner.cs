using CodingAgent.Application.ActionJournal;

namespace CodingAgent.ReplayContractPreflight;

public static class ReplayContractPreflightScanner
{
    public static async Task<ReplayContractPreflightReport> ScanAsync(
        IReplayContractRecordSource source,
        ReplayContractManifestEnvelope manifest,
        AgentWriterArtifactCompatibilityPolicy compatibilityPolicy,
        AgentWriterArtifactIdentity targetWriterArtifact,
        AgentDeploymentRouteIdentity targetDeploymentRoute,
        CommandTargetEnvironmentFingerprint targetEnvironment,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(compatibilityPolicy);
        ArgumentNullException.ThrowIfNull(targetWriterArtifact);
        ArgumentNullException.ThrowIfNull(targetDeploymentRoute);
        ArgumentNullException.ThrowIfNull(targetEnvironment);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var evaluationTimeUtc = timeProvider.GetUtcNow();
        var accumulator = new ScanAccumulator(
            manifest,
            compatibilityPolicy,
            targetWriterArtifact,
            targetDeploymentRoute,
            evaluationTimeUtc);
        ReplayContractScanFailureCode? failureCode = null;
        try
        {
            if (!AgentDeploymentRouteIdentityProtocol.IsValid(targetDeploymentRoute) ||
                !CommandTargetEnvironmentContractProtocol.IsCurrent(targetEnvironment))
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.SourceConfigurationInvalid);
            }

            var snapshot = await source.ReadAsync(targetEnvironment, cancellationToken);
            if (snapshot is null || snapshot.Runs is null || snapshot.Nodes is null || snapshot.Actions is null ||
                snapshot.DeveloperToolSessions is null || snapshot.LlmOperations is null)
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.InvalidSourceShape);
            }
            if (snapshot.Runs.Count > ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet ||
                snapshot.Nodes.Count > ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet ||
                snapshot.Actions.Count > ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet ||
                snapshot.LlmOperations.Count > ReplayContractPreflightLimits.MaximumAggregateGroupsPerResultSet)
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.ResultLimitExceeded);
            }

            foreach (var run in snapshot.Runs)
                accumulator.Inspect(run);
            foreach (var node in snapshot.Nodes)
                accumulator.Inspect(node);
            foreach (var action in snapshot.Actions)
                accumulator.Inspect(action);
            foreach (var llmOperation in snapshot.LlmOperations)
                accumulator.Inspect(llmOperation);
            accumulator.Inspect(snapshot.DeveloperToolSessions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            failureCode = ReplayContractScanFailureCode.Cancelled;
        }
        catch (ReplayContractScanException exception)
        {
            failureCode = exception.FailureCode;
        }
        catch (OverflowException)
        {
            failureCode = ReplayContractScanFailureCode.InvalidSourceShape;
        }

        return accumulator.CreateReport(timeProvider.GetUtcNow(), failureCode);
    }

    private sealed class ScanAccumulator
    {
        private readonly ReplayContractManifestEnvelope _manifestEnvelope;
        private readonly AgentWriterArtifactCompatibilityPolicy _compatibilityPolicy;
        private readonly AgentWriterArtifactIdentity _targetWriterArtifact;
        private readonly AgentDeploymentRouteIdentity _targetDeploymentRoute;
        private readonly DateTimeOffset _evaluationTimeUtc;
        private readonly HashSet<short> _journalSchemas;
        private readonly HashSet<string> _orchestratorVersions;
        private readonly HashSet<string> _minimumWorkerVersions;
        private readonly HashSet<string> _sourceWorkerVersions;
        private readonly HashSet<NodeContractKey> _nodeContracts;
        private readonly Dictionary<ActionContractKey, CompiledActionContract> _actionContracts;
        private readonly HashSet<LlmContractKey> _llmContracts;
        private readonly Dictionary<ReplayContractPreflightIssueCode, long> _issues = [];
        private long _runGroups;
        private long _runRecords;
        private long _compatibleRunRecords;
        private long _nodeGroups;
        private long _nodeRecords;
        private long _compatibleNodeRecords;
        private long _actionGroups;
        private long _actionRecords;
        private long _compatibleActionRecords;
        private long _llmOperationGroups;
        private long _llmOperationRecords;
        private long _compatibleLlmOperationRecords;
        private long _developerToolSessionRecords;
        private long _compatibleDeveloperToolSessionRecords;

        public ScanAccumulator(
            ReplayContractManifestEnvelope manifestEnvelope,
            AgentWriterArtifactCompatibilityPolicy compatibilityPolicy,
            AgentWriterArtifactIdentity targetWriterArtifact,
            AgentDeploymentRouteIdentity targetDeploymentRoute,
            DateTimeOffset evaluationTimeUtc)
        {
            _manifestEnvelope = manifestEnvelope;
            _compatibilityPolicy = compatibilityPolicy;
            _targetWriterArtifact = targetWriterArtifact;
            _targetDeploymentRoute = targetDeploymentRoute;
            _evaluationTimeUtc = evaluationTimeUtc;
            var manifest = manifestEnvelope.Manifest;
            _journalSchemas = manifest.SupportedJournalSchemaVersions.ToHashSet();
            _orchestratorVersions = manifest.CompatibleOrchestratorVersions.ToHashSet(StringComparer.Ordinal);
            _minimumWorkerVersions = manifest.CompatibleMinimumWorkerVersions.ToHashSet(StringComparer.Ordinal);
            _sourceWorkerVersions = manifest.CompatibleSourceWorkerVersions.ToHashSet(StringComparer.Ordinal);
            _nodeContracts = manifest.Contracts
                .Select(contract => new NodeContractKey(
                    contract.NodeType,
                    contract.NodeHandlerVersion,
                    contract.NodeSchemaVersion))
                .ToHashSet();
            _actionContracts = manifest.Contracts.ToDictionary(
                contract => new ActionContractKey(
                    contract.NodeType,
                    contract.NodeHandlerVersion,
                    contract.NodeSchemaVersion,
                    contract.ActionType,
                    contract.ActionHandlerVersion,
                    contract.ActionSchemaVersion),
                contract => new CompiledActionContract(
                    contract.AllowedReplayClasses
                        .Select(ReplayContractManifestLoader.ParseReplayClass)
                        .ToHashSet(),
                    contract.ObservationType,
                    contract.ReceiptSchemaVersion,
                    contract.CommandExecutionContract));
            _llmContracts = manifest.LlmContracts
                .Select(contract => new LlmContractKey(
                    contract.ActionType,
                    contract.HandlerVersion,
                    contract.ResponseContractId,
                    contract.ResponseContractVersion,
                    contract.ParserVersion,
                    contract.ValidatorVersion))
                .ToHashSet();
        }

        public void Inspect(ReplayRunAggregateRecord? record)
        {
            _runGroups = checked(_runGroups + 1);
            var rowIssues = new HashSet<ReplayContractPreflightIssueCode>();
            if (record is null || record.Count <= 0)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidRunAggregate);
                AddIssues(rowIssues, 1);
                return;
            }

            _runRecords = checked(_runRecords + record.Count);
            ValidateRunContract(
                record.RunStatus,
                record.OrchestratorVersion,
                record.MinimumWorkerVersion,
                record.RunWorkerVersion,
                record.JournalSchemaVersion,
                record.WriterArtifactSchemaVersion,
                record.WriterArtifactSha256,
                rowIssues,
                ReplayContractPreflightIssueCode.InvalidRunAggregate);
            ValidateDeploymentRouteIdentity(
                record.DeploymentRouteSchemaVersion,
                record.DeploymentRouteSha256,
                rowIssues);

            if (rowIssues.Count == 0)
                _compatibleRunRecords = checked(_compatibleRunRecords + record.Count);
            AddIssues(rowIssues, record.Count);
        }
        public void Inspect(ReplayNodeAggregateRecord? record)
        {
            _nodeGroups = checked(_nodeGroups + 1);
            var rowIssues = new HashSet<ReplayContractPreflightIssueCode>();
            if (record is null || record.Count <= 0)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidNodeAggregate);
                AddIssues(rowIssues, 1);
                return;
            }

            _nodeRecords = checked(_nodeRecords + record.Count);
            ValidateRunContract(
                record.RunStatus,
                record.OrchestratorVersion,
                record.MinimumWorkerVersion,
                record.RunWorkerVersion,
                record.JournalSchemaVersion,
                record.WriterArtifactSchemaVersion,
                record.WriterArtifactSha256,
                rowIssues,
                ReplayContractPreflightIssueCode.InvalidNodeAggregate);

            if (record.NodeStatus is not (0 or 1) ||
                string.IsNullOrWhiteSpace(record.NodeType) ||
                string.IsNullOrWhiteSpace(record.NodeHandlerVersion) ||
                record.NodeSchemaVersion is null or <= 0)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidNodeAggregate);
            }
            else if (!_nodeContracts.Contains(new NodeContractKey(
                         record.NodeType,
                         record.NodeHandlerVersion,
                         record.NodeSchemaVersion.Value)))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedNodeContract);
            }

            if (rowIssues.Count == 0)
                _compatibleNodeRecords = checked(_compatibleNodeRecords + record.Count);
            AddIssues(rowIssues, record.Count);
        }

        public void Inspect(ReplayActionAggregateRecord? record)
        {
            _actionGroups = checked(_actionGroups + 1);
            var rowIssues = new HashSet<ReplayContractPreflightIssueCode>();
            var aggregateIssueCounts = new Dictionary<ReplayContractPreflightIssueCode, long>();
            if (record is null || record.Count <= 0)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
                AddIssues(rowIssues, 1);
                return;
            }

            _actionRecords = checked(_actionRecords + record.Count);
            ValidateRunContract(
                record.RunStatus,
                record.OrchestratorVersion,
                record.MinimumWorkerVersion,
                record.RunWorkerVersion,
                record.JournalSchemaVersion,
                record.WriterArtifactSchemaVersion,
                record.WriterArtifactSha256,
                rowIssues,
                ReplayContractPreflightIssueCode.InvalidActionAggregate);

            var nodeShapeValid = record.NodeStatus is >= 0 and <= 5 &&
                !string.IsNullOrWhiteSpace(record.NodeType) &&
                !string.IsNullOrWhiteSpace(record.NodeHandlerVersion) &&
                record.NodeSchemaVersion is > 0;
            if (!nodeShapeValid)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
            }
            else
            {
                if (record.NodeStatus is not (0 or 1))
                    Add(rowIssues, ReplayContractPreflightIssueCode.ActionParentNodeNotActive);
                if (!_nodeContracts.Contains(new NodeContractKey(
                        record.NodeType!,
                        record.NodeHandlerVersion!,
                        record.NodeSchemaVersion!.Value)))
                {
                    Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedNodeContract);
                }
            }

            var actionShapeValid = record.ActionStatus is >= 0 and <= 2 &&
                record.ReplayClass is >= 0 and <= 2 &&
                record.DispatchCount is >= 0 &&
                !string.IsNullOrWhiteSpace(record.ActionType) &&
                !string.IsNullOrWhiteSpace(record.ActionWorkerVersion) &&
                !string.IsNullOrWhiteSpace(record.ActionHandlerVersion) &&
                record.ActionSchemaVersion is > 0 &&
                record.HasExternalIdentity is not null &&
                record.ObservationCount is >= 0;
            if (!actionShapeValid)
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);

            if (!string.IsNullOrWhiteSpace(record.ActionWorkerVersion) &&
                !_sourceWorkerVersions.Contains(record.ActionWorkerVersion))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedSourceWorkerVersion);
            }

            CompiledActionContract? contract = null;
            if (nodeShapeValid && actionShapeValid)
            {
                _actionContracts.TryGetValue(
                    new ActionContractKey(
                        record.NodeType!,
                        record.NodeHandlerVersion!,
                        record.NodeSchemaVersion!.Value,
                        record.ActionType!,
                        record.ActionHandlerVersion!,
                        record.ActionSchemaVersion!.Value),
                    out contract);
                if (contract is null)
                {
                    Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedActionContract);
                }
                else
                {
                    if (!contract.AllowedReplayClasses.Contains(record.ReplayClass!.Value))
                        Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedReplayClass);
                    if (record.ExpectedReceiptSchemaVersion is > 0 &&
                        record.ExpectedReceiptSchemaVersion != contract.ReceiptSchemaVersion)
                    {
                        Add(rowIssues, ReplayContractPreflightIssueCode.ExpectedReceiptContractMismatch);
                    }
                }
            }

            if (record.ExpectedReceiptSchemaVersion is null or <= 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.MissingExpectedReceiptContract);

            ValidateCommandExecutionContract(record, contract, rowIssues, aggregateIssueCounts);
            ValidateActionWriterArtifactProvenance(record, rowIssues);
            if (actionShapeValid)
                ValidateActionLifecycle(record, contract, rowIssues);

            if (rowIssues.Count == 0 && aggregateIssueCounts.Count == 0)
                _compatibleActionRecords = checked(_compatibleActionRecords + record.Count);
            AddIssues(rowIssues, record.Count);
            foreach (var (issueCode, count) in aggregateIssueCounts)
                AddIssue(issueCode, count);
        }

        public void Inspect(ReplayLlmOperationAggregateRecord? record)
        {
            _llmOperationGroups = checked(_llmOperationGroups + 1);
            var rowIssues = new HashSet<ReplayContractPreflightIssueCode>();
            if (record is null || record.Count <= 0)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidLlmOperationAggregate);
                AddIssues(rowIssues, 1);
                return;
            }

            _llmOperationRecords = checked(_llmOperationRecords + record.Count);
            ValidateRunContract(
                record.RunStatus,
                record.OrchestratorVersion,
                record.MinimumWorkerVersion,
                record.RunWorkerVersion,
                record.JournalSchemaVersion,
                record.WriterArtifactSchemaVersion,
                record.WriterArtifactSha256,
                rowIssues,
                ReplayContractPreflightIssueCode.InvalidLlmOperationAggregate);

            var shapeValid = record.OperationStatus is >= 0 and <= 3 &&
                !string.IsNullOrWhiteSpace(record.ActionType) &&
                !string.IsNullOrWhiteSpace(record.HandlerVersion) &&
                !string.IsNullOrWhiteSpace(record.ResponseContractId) &&
                record.ResponseContractVersion is > 0 &&
                !string.IsNullOrWhiteSpace(record.ParserVersion) &&
                !string.IsNullOrWhiteSpace(record.ValidatorVersion);
            if (!shapeValid)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidLlmOperationAggregate);
            }
            else if (!_llmContracts.Contains(new LlmContractKey(
                         record.ActionType!,
                         record.HandlerVersion!,
                         record.ResponseContractId!,
                         record.ResponseContractVersion!.Value,
                         record.ParserVersion!,
                         record.ValidatorVersion!)))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract);
            }

            if (rowIssues.Count == 0)
            {
                _compatibleLlmOperationRecords = checked(
                    _compatibleLlmOperationRecords + record.Count);
            }
            AddIssues(rowIssues, record.Count);
        }

        public void Inspect(ReplayDeveloperToolSessionAggregateRecord? record)
        {
            if (record is null ||
                record.RecordCount < 0 ||
                record.MissingContractCount < 0 ||
                record.PartialContractCount < 0 ||
                record.InvalidContractCount < 0 ||
                record.UnsupportedContractCount < 0 ||
                (decimal)record.MissingContractCount +
                    record.PartialContractCount +
                    record.InvalidContractCount +
                    record.UnsupportedContractCount > record.RecordCount)
            {
                throw new ReplayContractScanException(
                    ReplayContractScanFailureCode.InvalidSourceShape);
            }

            _developerToolSessionRecords = record.RecordCount;
            _compatibleDeveloperToolSessionRecords = checked(
                record.RecordCount -
                record.MissingContractCount -
                record.PartialContractCount -
                record.InvalidContractCount -
                record.UnsupportedContractCount);

            if (record.MissingContractCount > 0)
            {
                AddIssue(
                    ReplayContractPreflightIssueCode.MissingDeveloperToolSessionContract,
                    record.MissingContractCount);
            }
            if (record.PartialContractCount > 0)
            {
                AddIssue(
                    ReplayContractPreflightIssueCode.PartialDeveloperToolSessionContract,
                    record.PartialContractCount);
            }
            if (record.InvalidContractCount > 0)
            {
                AddIssue(
                    ReplayContractPreflightIssueCode.InvalidDeveloperToolSessionContract,
                    record.InvalidContractCount);
            }
            if (record.UnsupportedContractCount > 0)
            {
                AddIssue(
                    ReplayContractPreflightIssueCode.UnsupportedDeveloperToolSessionContract,
                    record.UnsupportedContractCount);
            }
        }

        public ReplayContractPreflightReport CreateReport(
            DateTimeOffset generatedAtUtc,
            ReplayContractScanFailureCode? failureCode) =>
            new(
                ReplayContractPreflightReportProtocol.CurrentSchemaVersion,
                generatedAtUtc,
                _manifestEnvelope.Manifest.ManifestId,
                _manifestEnvelope.Sha256,
                _manifestEnvelope.Manifest.TargetOrchestratorVersion,
                _manifestEnvelope.Manifest.TargetWorkerVersion,
                failureCode is null,
                failureCode?.ToString(),
                _runGroups,
                _runRecords,
                _compatibleRunRecords,
                _nodeGroups,
                _nodeRecords,
                _compatibleNodeRecords,
                _actionGroups,
                _actionRecords,
                _compatibleActionRecords,
                _llmOperationGroups,
                _llmOperationRecords,
                _compatibleLlmOperationRecords,
                _developerToolSessionRecords,
                _compatibleDeveloperToolSessionRecords,
                _issues
                    .OrderBy(pair => pair.Key)
                    .Select(pair => CreateIssue(pair.Key, pair.Value))
                    .ToArray());

        private void ValidateDeploymentRouteIdentity(
            short? schemaVersion,
            string? sha256,
            ISet<ReplayContractPreflightIssueCode> rowIssues)
        {
            if (schemaVersion is null && sha256 is null)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.MissingDeploymentRouteIdentity);
                return;
            }
            if (schemaVersion is null || sha256 is null)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.PartialDeploymentRouteIdentity);
                return;
            }

            var identity = new AgentDeploymentRouteIdentity(schemaVersion.Value, sha256);
            if (!AgentDeploymentRouteIdentityProtocol.IsValid(identity))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity);
                return;
            }
            if (identity.SchemaVersion != _targetDeploymentRoute.SchemaVersion ||
                !string.Equals(identity.Sha256, _targetDeploymentRoute.Sha256, StringComparison.Ordinal))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.DeploymentRouteMismatch);
            }
        }

        private void ValidateRunContract(
            byte? runStatus,
            string? orchestratorVersion,
            string? minimumWorkerVersion,
            string? runWorkerVersion,
            short? journalSchemaVersion,
            short? writerArtifactSchemaVersion,
            string? writerArtifactSha256,
            HashSet<ReplayContractPreflightIssueCode> rowIssues,
            ReplayContractPreflightIssueCode invalidShapeCode)
        {
            if (runStatus is null or > 4)
                Add(rowIssues, invalidShapeCode);
            else if (runStatus != 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.RunAttemptNotRunning);
            else
            {
                // Persisted run/operation/observation provenance is necessary evidence, but is not
                // sufficient to prove target/source artifact compatibility, deployment routing, or the
                // exact environment contract required for safe active cross-build handoff.
                Add(rowIssues, ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable);
            }

            if (string.IsNullOrWhiteSpace(orchestratorVersion))
                Add(rowIssues, invalidShapeCode);
            else if (!_orchestratorVersions.Contains(orchestratorVersion))
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedOrchestratorVersion);

            if (string.IsNullOrWhiteSpace(minimumWorkerVersion))
                Add(rowIssues, invalidShapeCode);
            else if (!_minimumWorkerVersions.Contains(minimumWorkerVersion))
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedMinimumWorkerVersion);

            if (string.IsNullOrWhiteSpace(runWorkerVersion))
                Add(rowIssues, invalidShapeCode);
            else if (!_sourceWorkerVersions.Contains(runWorkerVersion))
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedSourceWorkerVersion);

            if (journalSchemaVersion is null or <= 0)
                Add(rowIssues, invalidShapeCode);
            else if (!_journalSchemas.Contains(journalSchemaVersion.Value))
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedJournalSchemaVersion);

            ValidateWriterArtifactIdentity(
                writerArtifactSchemaVersion,
                writerArtifactSha256,
                rowIssues);
            if (TryCreateWriterArtifactIdentity(
                    writerArtifactSchemaVersion,
                    writerArtifactSha256,
                    out var writerArtifact))
            {
                EvaluateWriterArtifactCompatibility(
                    writerArtifact,
                    AgentWriterArtifactPhase.RunAttempt,
                    rowIssues);
            }
        }

        private static void ValidateWriterArtifactIdentity(
            short? schemaVersion,
            string? sha256,
            HashSet<ReplayContractPreflightIssueCode> rowIssues) =>
            ValidateRequiredWriterArtifactIdentity(
                schemaVersion,
                sha256,
                ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity,
                ReplayContractPreflightIssueCode.UnsupportedWriterArtifactIdentitySchema,
                ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity,
                rowIssues);

        private void ValidateActionWriterArtifactProvenance(
            ReplayActionAggregateRecord record,
            HashSet<ReplayContractPreflightIssueCode> rowIssues)
        {
            ValidateRequiredWriterArtifactIdentity(
                record.PreparedWriterArtifactSchemaVersion,
                record.PreparedWriterArtifactSha256,
                ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity,
                ReplayContractPreflightIssueCode.UnsupportedOperationPrepareWriterArtifactIdentitySchema,
                ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity,
                rowIssues);
            if (TryCreateWriterArtifactIdentity(
                    record.PreparedWriterArtifactSchemaVersion,
                    record.PreparedWriterArtifactSha256,
                    out var preparedWriterArtifact))
            {
                EvaluateWriterArtifactCompatibility(
                    preparedWriterArtifact,
                    AgentWriterArtifactPhase.Prepare,
                    rowIssues);
            }

            if (record.ActionStatus is 1 or 2)
            {
                ValidateRequiredWriterArtifactIdentity(
                    record.DispatchWriterArtifactSchemaVersion,
                    record.DispatchWriterArtifactSha256,
                    ReplayContractPreflightIssueCode.MissingOperationDispatchWriterArtifactIdentity,
                    ReplayContractPreflightIssueCode.UnsupportedOperationDispatchWriterArtifactIdentitySchema,
                    ReplayContractPreflightIssueCode.InvalidOperationDispatchWriterArtifactIdentity,
                    rowIssues);
            }
            else
            {
                ValidatePresentWriterArtifactIdentity(
                    record.DispatchWriterArtifactSchemaVersion,
                    record.DispatchWriterArtifactSha256,
                    ReplayContractPreflightIssueCode.UnsupportedOperationDispatchWriterArtifactIdentitySchema,
                    ReplayContractPreflightIssueCode.InvalidOperationDispatchWriterArtifactIdentity,
                    rowIssues);
            }
            if (TryCreateWriterArtifactIdentity(
                    record.DispatchWriterArtifactSchemaVersion,
                    record.DispatchWriterArtifactSha256,
                    out var dispatchWriterArtifact))
            {
                EvaluateWriterArtifactCompatibility(
                    dispatchWriterArtifact,
                    AgentWriterArtifactPhase.Dispatch,
                    rowIssues);
            }

            ValidateObservationWriterArtifactProvenance(record, rowIssues);
        }

        private void ValidateCommandExecutionContract(
            ReplayActionAggregateRecord record,
            CompiledActionContract? reviewedActionContract,
            HashSet<ReplayContractPreflightIssueCode> rowIssues,
            Dictionary<ReplayContractPreflightIssueCode, long> aggregateIssueCounts)
        {
            var executionCounts = new long?[]
            {
                record.MissingCommandExecutionContractCount,
                record.PartialCommandExecutionContractCount,
                record.InvalidCommandEnvironmentDigestCount
            };
            var targetCounts = new long?[]
            {
                record.MissingCommandTargetEnvironmentContractCount,
                record.PartialCommandTargetEnvironmentContractCount,
                record.InvalidCommandTargetEnvironmentContractCount,
                record.CommandTargetEnvironmentMismatchCount
            };
            if (executionCounts.Any(value => value is null or < 0 || value > record.Count) ||
                targetCounts.Any(value => value is null or < 0 || value > record.Count) ||
                (decimal)record.MissingCommandExecutionContractCount!.Value +
                    record.PartialCommandExecutionContractCount!.Value > record.Count ||
                targetCounts.Sum(value => (decimal)value!.Value) > record.Count)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
                return;
            }

            var anyExecutionMetadata =
                record.CommandExecutionContractSchemaVersion is not null ||
                record.CommandEnvironmentSchemaVersion is not null ||
                record.CommandExecutionBackend is not null ||
                record.CommandEnvironmentDescriptorContractId is not null ||
                record.CommandBackendContractId is not null ||
                record.CommandLifecycleContractId is not null ||
                record.CommandCaptureContractId is not null ||
                record.CommandRoutingContractId is not null ||
                record.CommandToolContractId is not null;
            var anyToolArtifactMetadata =
                record.CommandToolArtifactSchemaVersion is not null ||
                record.CommandToolArtifactSha256 is not null;
            var anyMetadata = anyExecutionMetadata || anyToolArtifactMetadata;
            var allExecutionMetadata =
                record.CommandExecutionContractSchemaVersion is not null &&
                record.CommandEnvironmentSchemaVersion is not null &&
                record.CommandExecutionBackend is not null &&
                record.CommandEnvironmentDescriptorContractId is not null &&
                record.CommandBackendContractId is not null &&
                record.CommandLifecycleContractId is not null &&
                record.CommandCaptureContractId is not null &&
                record.CommandRoutingContractId is not null &&
                record.CommandToolContractId is not null;

            if (!string.Equals(record.ActionType, "process/command", StringComparison.Ordinal))
            {
                if (anyMetadata ||
                    record.MissingCommandExecutionContractCount > 0 ||
                    record.PartialCommandExecutionContractCount > 0 ||
                    record.InvalidCommandEnvironmentDigestCount > 0)
                {
                    Add(rowIssues, ReplayContractPreflightIssueCode.UnexpectedCommandExecutionContract);
                }
                else
                {
                    var unexpectedTargetCount = checked((long)targetCounts.Sum(
                        value => (decimal)value!.Value));
                    if (unexpectedTargetCount > 0)
                    {
                        AddAggregateIssue(
                            aggregateIssueCounts,
                            ReplayContractPreflightIssueCode.UnexpectedCommandExecutionContract,
                            unexpectedTargetCount);
                    }
                }
                return;
            }

            if (anyMetadata && record.MissingCommandExecutionContractCount > 0 ||
                !anyMetadata &&
                    record.MissingCommandExecutionContractCount +
                        record.PartialCommandExecutionContractCount != record.Count ||
                anyExecutionMetadata && !allExecutionMetadata &&
                    record.PartialCommandExecutionContractCount != record.Count)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
            }

            if (record.MissingCommandExecutionContractCount > 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.MissingCommandExecutionContract);
            if (record.PartialCommandExecutionContractCount > 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.PartialCommandExecutionContract);
            if (record.InvalidCommandEnvironmentDigestCount > 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);
            if (record.MissingCommandTargetEnvironmentContractCount > 0)
            {
                AddAggregateIssue(
                    aggregateIssueCounts,
                    ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract,
                    record.MissingCommandTargetEnvironmentContractCount.Value);
            }
            if (record.PartialCommandTargetEnvironmentContractCount > 0)
            {
                AddAggregateIssue(
                    aggregateIssueCounts,
                    ReplayContractPreflightIssueCode.PartialCommandTargetEnvironmentContract,
                    record.PartialCommandTargetEnvironmentContractCount.Value);
            }
            if (record.InvalidCommandTargetEnvironmentContractCount > 0)
            {
                AddAggregateIssue(
                    aggregateIssueCounts,
                    ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract,
                    record.InvalidCommandTargetEnvironmentContractCount.Value);
            }
            if (record.CommandTargetEnvironmentMismatchCount > 0)
            {
                AddAggregateIssue(
                    aggregateIssueCounts,
                    ReplayContractPreflightIssueCode.CommandTargetEnvironmentMismatch,
                    record.CommandTargetEnvironmentMismatchCount.Value);
            }

            ValidateCommandToolArtifactIdentity(record, rowIssues);

            if (!anyExecutionMetadata)
            {
                if (record.MissingCommandExecutionContractCount == 0 &&
                    record.PartialCommandExecutionContractCount == 0)
                {
                    Add(rowIssues, ReplayContractPreflightIssueCode.MissingCommandExecutionContract);
                }
                return;
            }

            if (!allExecutionMetadata)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);
                return;
            }

            if (!IsStructurallyValidCommandExecutionContract(record))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);
                return;
            }

            if (reviewedActionContract?.CommandExecutionContract is not { } reviewed ||
                !MatchesReviewedCommandExecutionContract(record, reviewed))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract);
            }
        }

        private void ValidateCommandToolArtifactIdentity(
            ReplayActionAggregateRecord record,
            HashSet<ReplayContractPreflightIssueCode> rowIssues)
        {
            if (record.CommandToolArtifactSchemaVersion is null &&
                record.CommandToolArtifactSha256 is null)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.MissingCommandToolArtifactIdentity);
                return;
            }

            if (record.CommandToolArtifactSchemaVersion is null ||
                record.CommandToolArtifactSha256 is null)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.PartialCommandToolArtifactIdentity);
                return;
            }

            if (!TryCreateWriterArtifactIdentity(
                    record.CommandToolArtifactSchemaVersion,
                    record.CommandToolArtifactSha256,
                    out var toolArtifact))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidCommandToolArtifactIdentity);
                return;
            }

            if (!Equals(toolArtifact, _targetWriterArtifact))
                Add(rowIssues, ReplayContractPreflightIssueCode.CommandToolArtifactMismatch);
        }

        private static bool IsStructurallyValidCommandExecutionContract(
            ReplayActionAggregateRecord record)
        {
            if (record.CommandExecutionContractSchemaVersion is not { } schemaVersion)
                return false;

            (short? SchemaVersion, string? ContractId, string? Sha256) targetContract =
                schemaVersion switch
                {
                    DurableCommandExecutionContractProtocol.LegacySchemaVersion =>
                        ((short?)null, (string?)null, (string?)null),
                    DurableCommandExecutionContractProtocol.TargetEnvironmentSchemaVersion or
                    DurableCommandExecutionContractProtocol.PreviousSchemaVersion =>
                        ((short?)CommandTargetEnvironmentContractProtocol.LegacySchemaVersion,
                         CommandTargetEnvironmentContractProtocol.LegacyDescriptorContractId,
                         new string('0', 64)),
                    DurableCommandExecutionContractProtocol.PreviousCurrentSchemaVersion =>
                        ((short?)CommandTargetEnvironmentContractProtocol.PreviousSchemaVersion,
                         CommandTargetEnvironmentContractProtocol.PreviousDescriptorContractId,
                         new string('0', 64)),
                    DurableCommandExecutionContractProtocol.PreviousDockerExecutableIdentitySchemaVersion =>
                        ((short?)CommandTargetEnvironmentContractProtocol.PreviousCurrentSchemaVersion,
                         CommandTargetEnvironmentContractProtocol.PreviousCurrentDescriptorContractId,
                         new string('0', 64)),
                    DurableCommandExecutionContractProtocol.PreviousDockerClientProfileIdentitySchemaVersion =>
                        ((short?)CommandTargetEnvironmentContractProtocol.PreviousDockerExecutableIdentitySchemaVersion,
                         CommandTargetEnvironmentContractProtocol.PreviousDockerExecutableIdentityDescriptorContractId,
                         new string('0', 64)),
                    DurableCommandExecutionContractProtocol.CurrentSchemaVersion =>
                        ((short?)CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
                         CommandTargetEnvironmentContractProtocol.DescriptorContractId,
                         new string('0', 64)),
                    _ => ((short?)null, (string?)null, (string?)null)
                };

            var contract = new DurableCommandExecutionContract(
                schemaVersion,
                record.CommandEnvironmentSchemaVersion ?? 0,
                new string('0', 64),
                record.CommandExecutionBackend ?? string.Empty,
                record.CommandEnvironmentDescriptorContractId ?? string.Empty,
                record.CommandBackendContractId ?? string.Empty,
                record.CommandLifecycleContractId ?? string.Empty,
                record.CommandCaptureContractId ?? string.Empty,
                record.CommandRoutingContractId ?? string.Empty,
                record.CommandToolContractId ?? string.Empty,
                targetContract.SchemaVersion,
                targetContract.ContractId,
                targetContract.Sha256,
                record.CommandToolArtifactSchemaVersion,
                record.CommandToolArtifactSha256);

            return DurableCommandExecutionContractProtocol.IsStructurallyValid(
                contract,
                record.ActionHandlerVersion ?? string.Empty);
        }

        private static bool MatchesReviewedCommandExecutionContract(
            ReplayActionAggregateRecord record,
            ReplayCommandExecutionContract reviewed) =>
            record.CommandExecutionContractSchemaVersion == reviewed.SchemaVersion &&
            record.CommandEnvironmentSchemaVersion == reviewed.EnvironmentSchemaVersion &&
            string.Equals(record.CommandExecutionBackend, reviewed.Backend, StringComparison.Ordinal) &&
            string.Equals(
                record.CommandEnvironmentDescriptorContractId,
                reviewed.EnvironmentDescriptorContractId,
                StringComparison.Ordinal) &&
            string.Equals(
                record.CommandBackendContractId,
                reviewed.BackendContractId,
                StringComparison.Ordinal) &&
            string.Equals(
                record.CommandLifecycleContractId,
                reviewed.LifecycleContractId,
                StringComparison.Ordinal) &&
            string.Equals(
                record.CommandCaptureContractId,
                reviewed.CaptureContractId,
                StringComparison.Ordinal) &&
            string.Equals(
                record.CommandRoutingContractId,
                reviewed.RoutingContractId,
                StringComparison.Ordinal) &&
            string.Equals(
                record.CommandToolContractId,
                reviewed.ToolContractId,
                StringComparison.Ordinal) &&
            record.CommandToolArtifactSchemaVersion == reviewed.ToolArtifactSchemaVersion &&
            string.Equals(
                reviewed.ToolArtifactBinding,
                DurableCommandExecutionContractProtocol.TargetWriterArtifactBinding,
                StringComparison.Ordinal);
        private void ValidateObservationWriterArtifactProvenance(
            ReplayActionAggregateRecord record,
            HashSet<ReplayContractPreflightIssueCode> rowIssues)
        {
            if (record.ObservationCount is null or < 0)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
                return;
            }

            var counts = new long?[]
            {
                record.MissingObservationWriterArtifactIdentityCount,
                record.PartialObservationWriterArtifactIdentityCount,
                record.UnsupportedObservationWriterArtifactIdentitySchemaCount,
                record.InvalidObservationWriterArtifactIdentityDigestCount
            };
            if (counts.Any(value => value is null or < 0 || value > record.ObservationCount))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
                return;
            }

            var classifiedCount = counts.Sum(value => (decimal)value!.Value);
            if (classifiedCount > record.ObservationCount.Value)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
                return;
            }

            if (record.ObservationCount == 0)
            {
                if (record.MinimumObservationWriterArtifactSchemaVersion is not null ||
                    record.MaximumObservationWriterArtifactSchemaVersion is not null ||
                    record.MinimumObservationWriterArtifactSha256 is not null ||
                    record.MaximumObservationWriterArtifactSha256 is not null ||
                    classifiedCount != 0)
                {
                    Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
                }
                return;
            }

            if (record.MissingObservationWriterArtifactIdentityCount > 0)
                Add(rowIssues, ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity);
            if (record.PartialObservationWriterArtifactIdentityCount > 0 ||
                record.InvalidObservationWriterArtifactIdentityDigestCount > 0)
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity);
            }
            if (record.UnsupportedObservationWriterArtifactIdentitySchemaCount > 0)
            {
                Add(
                    rowIssues,
                    ReplayContractPreflightIssueCode.UnsupportedObservationWriterArtifactIdentitySchema);
            }

            ValidateRequiredWriterArtifactIdentity(
                record.MinimumObservationWriterArtifactSchemaVersion,
                record.MinimumObservationWriterArtifactSha256,
                ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity,
                ReplayContractPreflightIssueCode.UnsupportedObservationWriterArtifactIdentitySchema,
                ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity,
                rowIssues);
            ValidateRequiredWriterArtifactIdentity(
                record.MaximumObservationWriterArtifactSchemaVersion,
                record.MaximumObservationWriterArtifactSha256,
                ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity,
                ReplayContractPreflightIssueCode.UnsupportedObservationWriterArtifactIdentitySchema,
                ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity,
                rowIssues);

            if (record.MinimumObservationWriterArtifactSchemaVersion !=
                    record.MaximumObservationWriterArtifactSchemaVersion ||
                !string.Equals(
                    record.MinimumObservationWriterArtifactSha256,
                    record.MaximumObservationWriterArtifactSha256,
                    StringComparison.Ordinal))
            {
                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity);
            }
            else if (TryCreateWriterArtifactIdentity(
                         record.MinimumObservationWriterArtifactSchemaVersion,
                         record.MinimumObservationWriterArtifactSha256,
                         out var observationWriterArtifact))
            {
                EvaluateWriterArtifactCompatibility(
                    observationWriterArtifact,
                    AgentWriterArtifactPhase.Observation,
                    rowIssues);
            }
        }

        private void EvaluateWriterArtifactCompatibility(
            AgentWriterArtifactIdentity source,
            AgentWriterArtifactPhase phase,
            HashSet<ReplayContractPreflightIssueCode> rowIssues)
        {
            var decision = _compatibilityPolicy.Evaluate(
                new CompatibilityEvaluationContext(
                    source,
                    _targetWriterArtifact,
                    phase,
                    _evaluationTimeUtc));
            if (decision.IsCompatible)
                return;

            Add(rowIssues, decision.Code switch
            {
                CompatibilityDecisionCode.InvalidSourceIdentity =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityInvalidSourceIdentity,
                CompatibilityDecisionCode.InvalidTargetIdentity =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityInvalidTargetIdentity,
                CompatibilityDecisionCode.InvalidPhase =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityInvalidPhase,
                CompatibilityDecisionCode.EvaluationTimeNotUtc =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityEvaluationTimeNotUtc,
                CompatibilityDecisionCode.ReviewedPolicyRequired =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityReviewedPolicyRequired,
                CompatibilityDecisionCode.PolicyTargetMismatch =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityPolicyTargetMismatch,
                CompatibilityDecisionCode.PolicyNotYetValid =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityPolicyNotYetValid,
                CompatibilityDecisionCode.PolicyExpired =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityPolicyExpired,
                CompatibilityDecisionCode.GrantNotFound =>
                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityGrantNotFound,
                _ => throw new InvalidOperationException(
                    "A compatible writer-artifact decision was returned as a denial.")
            });
        }

        private static bool TryCreateWriterArtifactIdentity(
            short? schemaVersion,
            string? sha256,
            out AgentWriterArtifactIdentity identity)
        {
            identity = new AgentWriterArtifactIdentity(schemaVersion ?? 0, sha256 ?? string.Empty);
            return AgentWriterArtifactIdentityProtocol.IsValid(identity);
        }

        private static void ValidateRequiredWriterArtifactIdentity(
            short? schemaVersion,
            string? sha256,
            ReplayContractPreflightIssueCode missingCode,
            ReplayContractPreflightIssueCode unsupportedSchemaCode,
            ReplayContractPreflightIssueCode invalidCode,
            HashSet<ReplayContractPreflightIssueCode> rowIssues)
        {
            if (schemaVersion is null && sha256 is null)
            {
                Add(rowIssues, missingCode);
                return;
            }

            ValidatePresentWriterArtifactIdentity(
                schemaVersion,
                sha256,
                unsupportedSchemaCode,
                invalidCode,
                rowIssues);
        }

        private static void ValidatePresentWriterArtifactIdentity(
            short? schemaVersion,
            string? sha256,
            ReplayContractPreflightIssueCode unsupportedSchemaCode,
            ReplayContractPreflightIssueCode invalidCode,
            HashSet<ReplayContractPreflightIssueCode> rowIssues)
        {
            if (schemaVersion is null && sha256 is null)
                return;
            if (schemaVersion is null || sha256 is null)
            {
                Add(rowIssues, invalidCode);
                return;
            }
            if (schemaVersion != ReplayWriterArtifactIdentityProtocol.CurrentSchemaVersion)
                Add(rowIssues, unsupportedSchemaCode);
            if (!IsCanonicalLowercaseSha256(sha256))
                Add(rowIssues, invalidCode);
        }

        private static bool IsCanonicalLowercaseSha256(string value) =>
            value.Length == ReplayWriterArtifactIdentityProtocol.Sha256HexLength &&
            value.All(character =>
                character is >= '0' and <= '9' or >= 'a' and <= 'f');

        private void ValidateActionLifecycle(
            ReplayActionAggregateRecord record,
            CompiledActionContract? contract,
            HashSet<ReplayContractPreflightIssueCode> rowIssues)
        {
            var noObservationMetadata = record.ObservationCount == 0 &&
                record.MinimumObservationSequence is null &&
                record.MaximumObservationSequence is null &&
                record.MinimumObservationType is null &&
                record.MaximumObservationType is null &&
                record.MinimumReceiptSchemaVersion is null &&
                record.MaximumReceiptSchemaVersion is null &&
                record.MinimumObservationWorkerVersion is null &&
                record.MaximumObservationWorkerVersion is null &&
                record.MinimumObservationWriterArtifactSchemaVersion is null &&
                record.MaximumObservationWriterArtifactSchemaVersion is null &&
                record.MinimumObservationWriterArtifactSha256 is null &&
                record.MaximumObservationWriterArtifactSha256 is null &&
                record.MissingObservationWriterArtifactIdentityCount == 0 &&
                record.PartialObservationWriterArtifactIdentityCount == 0 &&
                record.UnsupportedObservationWriterArtifactIdentitySchemaCount == 0 &&
                record.InvalidObservationWriterArtifactIdentityDigestCount == 0;

            switch (record.ActionStatus)
            {
                case 0:
                    if (record.DispatchCount != 0 ||
                        record.HasExternalIdentity != false ||
                        !noObservationMetadata)
                    {
                        Add(rowIssues, ReplayContractPreflightIssueCode.PreparedActionLifecycleInvalid);
                    }
                    break;
                case 1:
                    if (record.DispatchCount != 1 ||
                        record.HasExternalIdentity != true ||
                        !noObservationMetadata)
                    {
                        Add(rowIssues, ReplayContractPreflightIssueCode.DispatchedActionLifecycleInvalid);
                    }
                    break;
                case 2:
                    if (record.DispatchCount != 1 ||
                        record.HasExternalIdentity != true ||
                        record.ObservationCount != 1)
                    {
                        Add(rowIssues, ReplayContractPreflightIssueCode.ObservedActionLifecycleInvalid);
                    }

                    var observationContractMismatch =
                        record.ExpectedReceiptSchemaVersion is > 0 &&
                        (record.MinimumReceiptSchemaVersion != record.ExpectedReceiptSchemaVersion ||
                         record.MaximumReceiptSchemaVersion != record.ExpectedReceiptSchemaVersion);
                    if (contract is not null)
                    {
                        observationContractMismatch |=
                            record.ObservationCount != 1 ||
                            record.MinimumObservationSequence != 1 ||
                            record.MaximumObservationSequence != 1 ||
                            !string.Equals(
                                record.MinimumObservationType,
                                contract.ObservationType,
                                StringComparison.Ordinal) ||
                            !string.Equals(
                                record.MaximumObservationType,
                                contract.ObservationType,
                                StringComparison.Ordinal) ||
                            record.MinimumReceiptSchemaVersion != contract.ReceiptSchemaVersion ||
                            record.MaximumReceiptSchemaVersion != contract.ReceiptSchemaVersion ||
                            string.IsNullOrWhiteSpace(record.MinimumObservationWorkerVersion) ||
                            string.IsNullOrWhiteSpace(record.MaximumObservationWorkerVersion) ||
                            !string.Equals(
                                record.MinimumObservationWorkerVersion,
                                record.MaximumObservationWorkerVersion,
                                StringComparison.Ordinal) ||
                            !_sourceWorkerVersions.Contains(record.MinimumObservationWorkerVersion);
                    }

                    if (observationContractMismatch)
                        Add(rowIssues, ReplayContractPreflightIssueCode.ObservationContractMismatch);
                    break;
                default:
                    Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);
                    break;
            }
        }

        private void AddIssue(ReplayContractPreflightIssueCode issueCode, long count) =>
            _issues[issueCode] = checked(_issues.GetValueOrDefault(issueCode) + count);

        private void AddIssues(
            IEnumerable<ReplayContractPreflightIssueCode> issueCodes,
            long count)
        {
            foreach (var issueCode in issueCodes)
            {
                _issues[issueCode] = checked(_issues.GetValueOrDefault(issueCode) + count);
            }
        }

        private static void AddAggregateIssue(
            IDictionary<ReplayContractPreflightIssueCode, long> issueCounts,
            ReplayContractPreflightIssueCode code,
            long count)
        {
            issueCounts.TryGetValue(code, out var current);
            issueCounts[code] = checked(current + count);
        }

        private static void Add(
            ISet<ReplayContractPreflightIssueCode> issues,
            ReplayContractPreflightIssueCode code) => issues.Add(code);

        private static ReplayContractPreflightIssue CreateIssue(
            ReplayContractPreflightIssueCode code,
            long count) => code switch
            {
                ReplayContractPreflightIssueCode.InvalidRunAggregate => new(
                    code, count,
                    "One or more active-run aggregate rows have an impossible or incomplete metadata shape.",
                    "Freeze the rollout, repair the run lifecycle/schema under an approved recovery procedure, then rerun the preflight."),
                ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable => new(
                    code, count,
                    "A running attempt remains unprovable for active cross-build handoff even when its writer and deployment-route provenance are present.",
                    "Drain all running attempts before rollout until per-instance workload identity, runtime capture, remote-provider identity, and independent anti-rollback evidence are durably persisted and compared."),
                ReplayContractPreflightIssueCode.MissingDeploymentRouteIdentity => new(
                    code, count,
                    "An active run belongs to a Job with no frozen deployment-route identity.",
                    "Do not backfill or infer a route; drain the run or recover it under fencing on its verified originating deployment."),
                ReplayContractPreflightIssueCode.PartialDeploymentRouteIdentity => new(
                    code, count,
                    "An active run belongs to a Job with a partial deployment-route identity.",
                    "Treat the Job route as integrity-invalid and require fenced manual recovery without completing fields by inference."),
                ReplayContractPreflightIssueCode.InvalidDeploymentRouteIdentity => new(
                    code, count,
                    "An active run belongs to a Job with a malformed or unsupported deployment-route identity.",
                    "Freeze handoff, preserve the stored values, and recover only through an approved fenced procedure."),
                ReplayContractPreflightIssueCode.DeploymentRouteMismatch => new(
                    code, count,
                    "An active run is frozen to a deployment route different from the exact reviewed target evidence.",
                    "Do not hand it to this deployment; drain it or use the matching immutable route under fencing."),
                ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity => new(
                    code, count,
                    "An active journal row belongs to a run attempt without a persisted writer artifact identity.",
                    "Do not invent or backfill a historical digest; drain the attempt or route it to fenced manual recovery."),
                ReplayContractPreflightIssueCode.UnsupportedWriterArtifactIdentitySchema => new(
                    code, count,
                    "An active journal row uses a writer artifact identity schema that this preflight does not support.",
                    "Use a preflight that explicitly supports the exact identity schema, or drain the attempt before rollout."),
                ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity => new(
                    code, count,
                    "An active journal row has a partial or non-canonical writer artifact identity.",
                    "Treat the writer artifact as unverified; drain the attempt or use fenced manual recovery without fabricating identity evidence."),
                ReplayContractPreflightIssueCode.InvalidNodeAggregate => new(
                    code, count,
                    "One or more active-node aggregate rows have an impossible or incomplete metadata shape.",
                    "Freeze the rollout, repair the journal lifecycle/schema under an approved recovery procedure, then rerun the preflight."),
                ReplayContractPreflightIssueCode.InvalidActionAggregate => new(
                    code, count,
                    "One or more active-action aggregate rows have an impossible or incomplete metadata shape.",
                    "Freeze the rollout, repair the journal lifecycle/schema under an approved recovery procedure, then rerun the preflight."),
                ReplayContractPreflightIssueCode.InvalidLlmOperationAggregate => new(
                    code, count,
                    "One or more resumable durable LLM aggregate rows have an impossible or incomplete replay identity.",
                    "Freeze the rollout; repair only through an audited migration or fenced recovery, then rerun the preflight."),
                ReplayContractPreflightIssueCode.RunAttemptNotRunning => new(
                    code, count,
                    "An active node or action belongs to a non-running run attempt.",
                    "Resolve the lifecycle corruption or move the operation to manual recovery before upgrading Workers."),
                ReplayContractPreflightIssueCode.UnsupportedOrchestratorVersion => new(
                    code, count,
                    "A persisted orchestrator protocol is not explicitly allowed by the reviewed manifest.",
                    "Drain the operation or review and sign a manifest that explicitly supports the persisted protocol."),
                ReplayContractPreflightIssueCode.UnsupportedMinimumWorkerVersion => new(
                    code, count,
                    "A persisted minimum Worker protocol is not explicitly allowed by the reviewed manifest.",
                    "Use a compatible target Worker or drain the operation before rollout."),
                ReplayContractPreflightIssueCode.UnsupportedSourceWorkerVersion => new(
                    code, count,
                    "Persisted run, action, or observation metadata names a source Worker protocol not explicitly allowed by the manifest.",
                    "Drain the operation or add the exact source protocol only after replay-compatibility review."),
                ReplayContractPreflightIssueCode.UnsupportedJournalSchemaVersion => new(
                    code, count,
                    "A persisted journal schema version is not explicitly supported by the reviewed manifest.",
                    "Apply an approved migration or use a target Worker that supports the exact schema."),
                ReplayContractPreflightIssueCode.UnsupportedNodeContract => new(
                    code, count,
                    "An active node type/handler/schema tuple is absent from the reviewed manifest.",
                    "Drain it, move it to manual recovery, or add the exact tuple after replay review."),
                ReplayContractPreflightIssueCode.UnsupportedActionContract => new(
                    code, count,
                    "An active action type/handler/schema tuple is absent from the reviewed manifest.",
                    "Drain it, move it to manual recovery, or add the exact tuple after replay review."),
                ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract => new(
                    code, count,
                    "A resumable durable LLM handler/response/parser/validator tuple is absent from the reviewed manifest.",
                    "Drain the run or add the exact tuple after replay review; never relabel persisted operations."),
                ReplayContractPreflightIssueCode.UnsupportedReplayClass => new(
                    code, count,
                    "An active action replay class is not allowed for its exact manifest tuple.",
                    "Do not auto-resume it; drain or recover it manually, or review the exact replay policy."),
                ReplayContractPreflightIssueCode.MissingExpectedReceiptContract => new(
                    code, count,
                    "An active action does not persist a positive expected receipt schema version.",
                    "Do not invent a historical backfill; drain it or route it to fenced manual recovery."),
                ReplayContractPreflightIssueCode.ExpectedReceiptContractMismatch => new(
                    code, count,
                    "An active action's frozen expected receipt schema differs from the reviewed manifest.",
                    "Use the exact compatible Worker or drain/recover the action after an explicit contract review."),
                ReplayContractPreflightIssueCode.MissingCommandExecutionContract => new(
                    code, count,
                    "An active command has no independently persisted command-execution contract evidence.",
                    "Do not infer or backfill legacy evidence; drain the command or route it to fenced manual recovery."),
                ReplayContractPreflightIssueCode.PartialCommandExecutionContract => new(
                    code, count,
                    "An active command has a partial command-execution contract envelope.",
                    "Treat the execution environment as unverified and use fenced recovery rather than completing fields by inference."),
                ReplayContractPreflightIssueCode.InvalidCommandExecutionContract => new(
                    code, count,
                    "An active command has non-current, non-canonical, or internally inconsistent execution-contract evidence.",
                    "Reject active handoff; drain or recover the command with the exact worker and environment that prepared it."),
                ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract => new(
                    code, count,
                    "An active command uses a current execution contract that is not the exact reviewed production descriptor.",
                    "Use the reviewed backend contract or drain the command before changing execution environments."),
                ReplayContractPreflightIssueCode.UnexpectedCommandExecutionContract => new(
                    code, count,
                    "A non-command action carries command-execution contract evidence.",
                    "Treat the journal row as corrupt and require approved fenced recovery before rollout."),
                ReplayContractPreflightIssueCode.MissingCommandTargetEnvironmentContract => new(
                    code, count,
                    "An active command has no deployment-level target-environment digest contract.",
                    "Reject cross-build handoff; drain the legacy command or resume it only under fenced recovery on its original deployment."),
                ReplayContractPreflightIssueCode.PartialCommandTargetEnvironmentContract => new(
                    code, count,
                    "An active command has a partial deployment-level target-environment contract.",
                    "Treat the target environment as unverified and require approved fenced recovery without completing fields by inference."),
                ReplayContractPreflightIssueCode.InvalidCommandTargetEnvironmentContract => new(
                    code, count,
                    "An active command has a malformed, non-current, or non-canonical target-environment contract.",
                    "Freeze handoff, preserve the original evidence, and use the exact originating deployment or fenced manual recovery."),
                ReplayContractPreflightIssueCode.CommandTargetEnvironmentMismatch => new(
                    code, count,
                    "An active command's frozen target-environment digest differs from the exact reviewed deployment evidence.",
                    "Do not route it to this deployment; use the matching immutable target environment or drain/recover the command."),
                ReplayContractPreflightIssueCode.MissingCommandToolArtifactIdentity => new(
                    code, count,
                    "An active command lacks exact tool-implementation artifact provenance.",
                    "Do not infer implementation identity from a protocol label; drain it or use fenced recovery on the originating artifact."),
                ReplayContractPreflightIssueCode.PartialCommandToolArtifactIdentity => new(
                    code, count,
                    "An active command has a partial tool-implementation artifact identity.",
                    "Preserve the incomplete evidence and require fenced recovery; never complete the digest by inference."),
                ReplayContractPreflightIssueCode.InvalidCommandToolArtifactIdentity => new(
                    code, count,
                    "An active command has a malformed or unsupported tool-implementation artifact identity.",
                    "Reject handoff and recover with verified immutable tooling without rewriting the historical evidence."),
                ReplayContractPreflightIssueCode.CommandToolArtifactMismatch => new(
                    code, count,
                    "An active command was prepared for a different exact tool-implementation artifact.",
                    "Do not execute it with this deployment; use the attested matching artifact or drain and recover the command."),
                ReplayContractPreflightIssueCode.MissingDeveloperToolSessionContract => new(
                    code, count,
                    "An active Developer session has no persisted tool-session contract.",
                    "Do not invent a historical tool catalog; drain the session or route it to fenced manual recovery."),
                ReplayContractPreflightIssueCode.PartialDeveloperToolSessionContract => new(
                    code, count,
                    "An active Developer session has a partial tool-session contract envelope.",
                    "Treat the checkpoint as integrity-invalid and require approved fenced recovery before rollout."),
                ReplayContractPreflightIssueCode.InvalidDeveloperToolSessionContract => new(
                    code, count,
                    "An active Developer session has a malformed tool-session contract envelope.",
                    "Repair only through an approved recovery procedure; do not normalize or infer persisted identity evidence."),
                ReplayContractPreflightIssueCode.UnsupportedDeveloperToolSessionContract => new(
                    code, count,
                    "An active Developer session does not exactly match the target artifact tool-session contract.",
                    "Drain the session or resume it with the exact artifact that owns its persisted tool catalog."),
                ReplayContractPreflightIssueCode.ActionParentNodeNotActive => new(
                    code, count,
                    "An active action has a terminal or missing parent node.",
                    "Resolve the lifecycle corruption and require manual recovery before rollout."),
                ReplayContractPreflightIssueCode.PreparedActionLifecycleInvalid => new(
                    code, count,
                    "A Prepared action contains dispatch identity, dispatch count, or observation metadata.",
                    "Treat the side-effect state as ambiguous and route the operation to manual recovery."),
                ReplayContractPreflightIssueCode.DispatchedActionLifecycleInvalid => new(
                    code, count,
                    "A Dispatched action lacks its single dispatch identity/count or already contains observation metadata.",
                    "Verify the external side effect and route ambiguous state to manual recovery."),
                ReplayContractPreflightIssueCode.ObservedActionLifecycleInvalid => new(
                    code, count,
                    "An Observed action lacks a single dispatch identity or exactly one immutable observation.",
                    "Verify the side effect and immutable receipt before allowing replay."),
                ReplayContractPreflightIssueCode.ObservationContractMismatch => new(
                    code, count,
                    "Observation sequence/type/receipt schema/source Worker metadata does not match the exact reviewed action contract.",
                    "Use manual recovery or explicitly review and add the exact observation contract."),
                ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity => new(
                    code, count,
                    "An active action lacks immutable prepare writer-artifact provenance.",
                    "Do not fabricate historical provenance; drain the action or route it to fenced manual recovery."),
                ReplayContractPreflightIssueCode.UnsupportedOperationPrepareWriterArtifactIdentitySchema => new(
                    code, count,
                    "An active action uses an unsupported prepare writer-artifact identity schema.",
                    "Use a preflight that explicitly supports the schema, or drain the action before rollout."),
                ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity => new(
                    code, count,
                    "An active action has partial or non-canonical prepare writer-artifact provenance.",
                    "Treat the prepare writer as unverified and use fenced recovery without inventing identity evidence."),
                ReplayContractPreflightIssueCode.MissingOperationDispatchWriterArtifactIdentity => new(
                    code, count,
                    "A dispatched active action lacks immutable dispatch writer-artifact provenance.",
                    "Verify the side effect, then drain or route the action to fenced manual recovery."),
                ReplayContractPreflightIssueCode.UnsupportedOperationDispatchWriterArtifactIdentitySchema => new(
                    code, count,
                    "An active action uses an unsupported dispatch writer-artifact identity schema.",
                    "Use a preflight that explicitly supports the schema, or drain the action before rollout."),
                ReplayContractPreflightIssueCode.InvalidOperationDispatchWriterArtifactIdentity => new(
                    code, count,
                    "An active action has partial or non-canonical dispatch writer-artifact provenance.",
                    "Treat dispatch ownership as unverified and use fenced recovery before rollout."),
                ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity => new(
                    code, count,
                    "An immutable observation lacks writer-artifact provenance.",
                    "Do not backfill an invented digest; verify the receipt and use fenced manual recovery."),
                ReplayContractPreflightIssueCode.UnsupportedObservationWriterArtifactIdentitySchema => new(
                    code, count,
                    "An immutable observation uses an unsupported writer-artifact identity schema.",
                    "Use a preflight that explicitly supports the schema, or drain the action before rollout."),
                ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity => new(
                    code, count,
                    "Immutable observation writer-artifact provenance is partial, non-canonical, or inconsistent.",
                    "Treat the receipt writer as unverified and require fenced manual recovery."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityInvalidSourceIdentity => new(
                    code, count,
                    "The shared compatibility evaluator rejected an invalid source writer-artifact identity.",
                    "Treat the source provenance as corrupt and use fenced manual recovery without inventing a digest."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityInvalidTargetIdentity => new(
                    code, count,
                    "The shared compatibility evaluator rejected the target writer-artifact identity.",
                    "Recompute the target identity from the immutable production artifact tree and rerun admission."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityInvalidPhase => new(
                    code, count,
                    "The shared compatibility evaluator rejected an unknown writer-artifact phase.",
                    "Reject this preflight build and deploy only a tool that recognizes the persisted mutation phase."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityEvaluationTimeNotUtc => new(
                    code, count,
                    "The shared compatibility evaluator did not receive a canonical UTC evaluation time.",
                    "Fix the admission clock provider; do not reinterpret a policy window using local time."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityReviewedPolicyRequired => new(
                    code, count,
                    "A cross-artifact handoff requires a reviewed compatibility policy, but none was loaded.",
                    "Drain the active records or provide a pinned, target-bound, phase-scoped reviewed policy."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityPolicyTargetMismatch => new(
                    code, count,
                    "The reviewed compatibility policy is bound to a different target artifact.",
                    "Reject the rollout and review a new policy for the exact target production artifact."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityPolicyNotYetValid => new(
                    code, count,
                    "The reviewed compatibility policy is not yet valid at the admission evaluation time.",
                    "Wait for the reviewed UTC activation time or issue a new correctly bounded policy."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityPolicyExpired => new(
                    code, count,
                    "The reviewed compatibility policy expired before admission evaluation.",
                    "Drain the active records or complete a new compatibility review; never extend the old file in place."),
                ReplayContractPreflightIssueCode.WriterArtifactCompatibilityGrantNotFound => new(
                    code, count,
                    "The reviewed policy has no directional grant for the exact source, target, and mutation phase.",
                    "Drain or quarantine the record, or review a narrowly scoped grant for the missing phase."),
                _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
            };

        private sealed record NodeContractKey(
            string NodeType,
            string NodeHandlerVersion,
            short NodeSchemaVersion);

        private sealed record ActionContractKey(
            string NodeType,
            string NodeHandlerVersion,
            short NodeSchemaVersion,
            string ActionType,
            string ActionHandlerVersion,
            short ActionSchemaVersion);

        private sealed record LlmContractKey(
            string ActionType,
            string HandlerVersion,
            string ResponseContractId,
            int ResponseContractVersion,
            string ParserVersion,
            string ValidatorVersion);

        private sealed record CompiledActionContract(
            HashSet<byte> AllowedReplayClasses,
            string ObservationType,
            short ReceiptSchemaVersion,
            ReplayCommandExecutionContract? CommandExecutionContract);
    }
}
