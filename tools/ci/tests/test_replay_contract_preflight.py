from __future__ import annotations

import hashlib
import importlib.util
import shutil
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_replay_contract_preflight.py"
SPEC = importlib.util.spec_from_file_location("replay_contract_preflight", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
replay_contract_preflight = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(replay_contract_preflight)


class ReplayContractPreflightProductionContractTests(unittest.TestCase):
    files = (
        "CodingAgent.slnx",
        "Dockerfile",
        ".github/workflows/production-ci.yml",
        "deploy/replay-contract-manifests/coding-agent-worker-v1.json",
        "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
        "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
        "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightContracts.cs",
        "tools/CodingAgent.ReplayContractPreflight/ReplayContractManifestLoader.cs",
        "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
        "tools/CodingAgent.ReplayContractPreflight/ReplayWriterArtifactAdmissionLoader.cs",
        "tools/CodingAgent.ReplayContractPreflight/ReplayCommandTargetEnvironmentEvidenceLoader.cs",
        "tools/CodingAgent.ReplayContractPreflight/CodingAgent.ReplayContractPreflight.csproj",
        "docs/sql-server-schema.sql",
        "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
        "src/CodingAgent.Api/Journal/SqlServerActionJournalSchemaValidator.cs",
        "src/CodingAgent.Application/ActionJournal/DurableCommandExecutionContract.cs",
        "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentContract.cs",
        "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentAttestationAdmission.cs",
        "src/CodingAgent.Application/Abstractions/DeveloperToolSessionContract.cs",
        "src/CodingAgent.Application/Execution/CommandCaptureContract.cs",
        "src/CodingAgent.Infrastructure/Execution/DurableCommandExecutor.cs",
        "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactIdentity.cs",
        "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactIdentityCalculator.cs",
        "src/CodingAgent.Api/Jobs/AgentWriterArtifactIdentityProvider.cs",
        "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
        "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityEvaluation.cs",
        "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
        "src/CodingAgent.Api/Jobs/AgentWriterArtifactCompatibilityPolicyProvider.cs",
        "src/CodingAgent.Api/Jobs/AgentJobManager.cs",
        "src/CodingAgent.Api/Journal/ActionJournalModels.cs",
        "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
        "src/CodingAgent.Api/Program.cs",
    )

    def create_fixture(self, root: Path) -> None:
        for relative in self.files:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected one {old!r}, "
                f"observed {text.count(old)}"
            )
        path.write_text(text.replace(old, new, 1), encoding="utf-8", newline="\n")

    @staticmethod
    def replace_nth(
        root: Path,
        relative: str,
        old: str,
        new: str,
        occurrence: int,
    ) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        count = text.count(old)
        if occurrence < 0 or occurrence >= count:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: occurrence {occurrence} "
                f"is outside {count} match(es) for {old!r}"
            )
        start = -1
        for _ in range(occurrence + 1):
            start = text.index(old, start + 1)
        path.write_text(
            text[:start] + new + text[start + len(old) :],
            encoding="utf-8",
            newline="\n",
        )

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, message):
                replay_contract_preflight.validate(root)

    def validate_reviewed_manifest_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            manifest = root / "deploy/replay-contract-manifests/coding-agent-worker-v1.json"
            original_digest = replay_contract_preflight.EXPECTED_MANIFEST_SHA256
            try:
                replay_contract_preflight.EXPECTED_MANIFEST_SHA256 = hashlib.sha256(
                    manifest.read_bytes()
                ).hexdigest()
                with self.assertRaisesRegex(ValueError, message):
                    replay_contract_preflight.validate(root)
            finally:
                replay_contract_preflight.EXPECTED_MANIFEST_SHA256 = original_digest

    def test_repository_contract_passes(self) -> None:
        replay_contract_preflight.validate(REPOSITORY_ROOT)

    def test_rejects_missing_locked_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "    && dotnet restore tools/CodingAgent.ReplayContractPreflight/CodingAgent.ReplayContractPreflight.csproj --nologo --configfile NuGet.Config --locked-mode",
                "    && echo replay-restore-removed",
            ),
            "dotnet restore",
        )

    def test_rejects_missing_runtime_tool_copy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "COPY --from=build --chown=1654:1654 /replay-preflight/ /opt/coding-agent/tools/replay-contract-preflight/",
                "# replay preflight runtime copy removed",
            ),
            "replay-preflight",
        )

    def test_rejects_missing_image_manifest(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "COPY --chown=1654:1654 deploy/replay-contract-manifests/coding-agent-worker-v1.json /opt/coding-agent/replay-contract-manifests/coding-agent-worker-v1.json",
                "# reviewed replay manifest removed",
            ),
            "replay-contract-manifests",
        )

    def test_rejects_missing_ci_publish(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "      - name: Publish replay contract preflight tool\n",
                "      - name: Replay publish removed\n",
            ),
            "Publish replay contract preflight tool",
        )

    def test_rejects_missing_ci_artifact_upload(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "            artifacts/replay-contract-preflight/\n",
                "",
            ),
            "artifacts/replay-contract-preflight/",
        )

    def test_rejects_mandatory_sql_tests_that_allow_restore(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo",
                "dotnet test CodingAgent.slnx --configuration Release --no-build --nologo",
            ),
            "--no-restore",
        )

    def test_rejects_sql_without_unknown_status_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "        WHERE operation_record.Status IN (0, 1, 2)\n           OR operation_record.Status NOT BETWEEN 0 AND 5",
                "        WHERE operation_record.Status IN (0, 1, 2)",
            ),
            "operation_record.Status NOT BETWEEN",
        )

    def test_rejects_inner_join_that_hides_orphaned_actions(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "        LEFT JOIN agent.AgentNodeExecutions AS node_record\n            ON node_record.NodeExecutionId = operation_record.NodeExecutionId",
                "        JOIN agent.AgentNodeExecutions AS node_record\n            ON node_record.NodeExecutionId = operation_record.NodeExecutionId",
            ),
            "LEFT JOIN",
        )

    def test_rejects_sensitive_receipt_projection(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            operation_record.ActionType COLLATE Latin1_General_100_BIN2 AS ActionType,",
                "            operation_record.ReceiptJson AS ReceiptJson,\n            operation_record.ActionType COLLATE Latin1_General_100_BIN2 AS ActionType,",
            ),
            "ReceiptJson",
        )

    def test_rejects_query_truncation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                'internal const string Query = """\n        SELECT',
                'internal const string Query = """\n        SELECT TOP (1)',
            ),
            "TOP",
        )

    def test_rejects_sequential_reader_with_nonsequential_ordinal_mapping(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "CommandBehavior.Default",
                "CommandBehavior.SequentialAccess",
            ),
            "CommandBehavior.Default",
        )

    def test_rejects_binary_collation_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                'internal const string Query = """\n        SELECT\n            run_record.Status AS RunStatus,\n            run_record.OrchestratorVersion COLLATE Latin1_General_100_BIN2 AS OrchestratorVersion',
                'internal const string Query = """\n        SELECT\n            run_record.Status AS RunStatus,\n            run_record.OrchestratorVersion AS OrchestratorVersion',
            ),
            "COLLATE",
        )

    def test_rejects_missing_expected_receipt_projection(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            operation_record.SchemaVersion AS ActionSchemaVersion,\n            operation_record.ExpectedReceiptSchemaVersion,\n",
                "            operation_record.SchemaVersion AS ActionSchemaVersion,\n",
            ),
            "ExpectedReceiptSchemaVersion",
        )

    def test_rejects_missing_expected_receipt_persistence(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "                   @WorkerVersion, @HandlerVersion, @SchemaVersion, @ExpectedReceiptSchemaVersion,\n",
                "                   @WorkerVersion, @HandlerVersion, @SchemaVersion, NULL,\n",
            ),
            "runtime contract",
        )

    def test_rejects_unsafe_expected_receipt_not_null_migration(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "    ALTER TABLE agent.AgentActionOperations ADD ExpectedReceiptSchemaVersion smallint NULL;",
                "    ALTER TABLE agent.AgentActionOperations ADD ExpectedReceiptSchemaVersion smallint NOT NULL DEFAULT (1);",
            ),
            "smallint NOT NULL",
        )

    def test_rejects_missing_expected_receipt_fail_closed_issue(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                Add(rowIssues, ReplayContractPreflightIssueCode.MissingExpectedReceiptContract);\n",
                "",
            ),
            "MissingExpectedReceiptContract",
        )

    def test_rejects_missing_observed_vs_expected_receipt_check(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                        (record.MinimumReceiptSchemaVersion != record.ExpectedReceiptSchemaVersion ||\n",
                "                        (false ||\n",
            ),
            "MinimumReceiptSchemaVersion",
        )

    def test_rejects_missing_writer_artifact_schema_column(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "        JournalSchemaVersion smallint NOT NULL,\n"
                "        WriterArtifactSchemaVersion smallint NULL,\n",
                "        JournalSchemaVersion smallint NOT NULL,\n"
                "        -- writer artifact schema column removed\n",
            ),
            "AgentRunAttempts create table",
        )

    def test_rejects_writer_artifact_default_or_not_null_migration(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "    ALTER TABLE agent.AgentRunAttempts ADD WriterArtifactSchemaVersion smallint NULL;",
                "    ALTER TABLE agent.AgentRunAttempts ADD WriterArtifactSchemaVersion smallint NOT NULL DEFAULT (1);",
            ),
            "nullable migration",
        )

    def test_rejects_fake_writer_artifact_backfill(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "    a protocol version. Never invent or mass-backfill this identity.\n",
                "    a protocol version. Never invent or mass-backfill this identity.\n"
                "UPDATE agent.AgentRunAttempts SET WriterArtifactSchemaVersion = 1, "
                "WriterArtifactSha256 = REPLICATE('0', 64);\n",
            ),
            "fake-backfill.*AgentRunAttempts",
        )

    def test_rejects_fake_operation_writer_artifact_backfill(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "   writes persist the exact content-addressed artifact identity at prepare and first dispatch.\n",
                "   writes persist the exact content-addressed artifact identity at prepare and first dispatch.\n"
                "UPDATE agent.AgentActionOperations SET PreparedWriterArtifactSchemaVersion = 1, "
                "PreparedWriterArtifactSha256 = REPLICATE('0', 64);\n",
            ),
            "fake-backfill.*AgentActionOperations",
        )

    def test_rejects_fake_observation_writer_artifact_backfill(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "/* Immutable command receipts. Runtime is intentionally granted SELECT and INSERT only. */\n",
                "/* Immutable command receipts. Runtime is intentionally granted SELECT and INSERT only. */\n"
                "UPDATE agent.AgentActionObservations SET WriterArtifactSchemaVersion = 1, "
                "WriterArtifactSha256 = REPLICATE('0', 64);\n",
            ),
            "fake-backfill.*AgentActionObservations",
        )

    def test_rejects_sql_check_unknown_writer_identity_regression(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "docs/sql-server-schema.sql",
                "WriterArtifactSchemaVersion IS NOT NULL AND WriterArtifactSha256 IS NOT NULL AND",
                "WriterArtifactSchemaVersion IS NULL AND WriterArtifactSha256 IS NOT NULL AND",
                1,
            ),
            "WriterArtifactSchemaVersion IS NOT NULL",
        )

    def test_rejects_operation_prepare_check_unknown_regression(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "            PreparedWriterArtifactSchemaVersion IS NOT NULL\n"
                "            AND PreparedWriterArtifactSha256 IS NOT NULL\n",
                "            PreparedWriterArtifactSchemaVersion IS NULL\n"
                "            AND PreparedWriterArtifactSha256 IS NOT NULL\n",
            ),
            "PreparedWriterArtifactSchemaVersion IS NOT NULL",
        )

    def test_rejects_observation_check_unknown_regression(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "            WriterArtifactSchemaVersion IS NOT NULL\n"
                "            AND WriterArtifactSha256 IS NOT NULL\n",
                "            WriterArtifactSchemaVersion IS NULL\n"
                "            AND WriterArtifactSha256 IS NOT NULL\n",
            ),
            "WriterArtifactSchemaVersion IS NOT NULL",
        )

    def test_rejects_missing_writer_artifact_repository_insert(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "                   @PreparedWriterArtifactSchemaVersion, @PreparedWriterArtifactSha256, NULL, NULL,\n",
                "                   NULL, NULL, NULL, NULL,\n",
            ),
            "runtime contract",
        )

    def test_rejects_missing_writer_artifact_select_projection(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "                           r.WriterArtifactSchemaVersion, r.WriterArtifactSha256,\n",
                "",
                0,
            ),
            "must contain 9 occurrence",
        )

    def test_rejects_missing_writer_artifact_definition_binding(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "if (supplied != _writerArtifactIdentity)",
                "if (false)",
            ),
            "runtime contract",
        )

    def test_rejects_missing_store_prepare_writer_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                '        AddWriterArtifactIdentity(command, "Prepared", _writerArtifactIdentity);\n',
                "",
            ),
            "runtime contract",
        )

    def test_rejects_missing_store_dispatch_writer_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                '                AddWriterArtifactIdentity(update, "Dispatch", _writerArtifactIdentity);\n',
                "",
            ),
            "runtime contract",
        )

    def test_rejects_missing_store_observation_writer_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                '                AddWriterArtifactIdentity(command, "Observation", _writerArtifactIdentity);\n',
                "",
            ),
            "runtime contract",
        )

    def test_rejects_missing_repository_dispatch_writer_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                '                AddWriterArtifactIdentity(update, "Dispatch", _writerArtifactIdentity);\n',
                "",
            ),
            "runtime contract",
        )

    def test_rejects_missing_explicit_writer_identity_di(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Program.cs",
                "            sp.GetRequiredService<AgentWriterArtifactIdentity>(),\n",
                "            AgentWriterArtifactIdentityProvider.Shared,\n",
                0,
            ),
            "must contain 4 occurrence",
        )

    def test_rejects_missing_writer_compatibility_policy_registration(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Program.cs",
                "builder.Services.AddSingleton(sp =>\n"
                "    AgentWriterArtifactCompatibilityPolicyProvider.Load(\n"
                "        sp.GetRequiredService<IConfiguration>(),\n"
                "        sp.GetRequiredService<AgentWriterArtifactIdentity>(),\n"
                "        sp.GetRequiredService<TimeProvider>().GetUtcNow()));\n",
                "",
            ),
            "missing required fragment",
        )

    def test_rejects_missing_repository_writer_compatibility_policy_di(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Program.cs",
                "            sp.GetRequiredService<AgentWriterArtifactCompatibilityPolicy>(),\n",
                "            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,\n",
                0,
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_missing_store_writer_compatibility_policy_di(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Program.cs",
                "            sp.GetRequiredService<AgentWriterArtifactCompatibilityPolicy>(),\n",
                "            AgentWriterArtifactCompatibilityPolicy.ExactMatchOnly,\n",
                1,
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_missing_repository_runtime_compatibility_time_provider_di(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Program.cs",
                "            sp.GetRequiredService<TimeProvider>(),\n",
                "            TimeProvider.System,\n",
            ),
            "missing required fragment",
        )

    def test_rejects_missing_store_runtime_compatibility_time_provider_di(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Program.cs",
                "            sp.GetRequiredService<TimeProvider>())));\n",
                "            TimeProvider.System)));\n",
            ),
            "missing required fragment",
        )

    def test_rejects_writer_policy_exact_match_fail_open(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
                "        if (source == target)\n"
                "            return Decision(CompatibilityDecisionCode.ExactIdentity, includePolicyId: false);\n",
                "        if (source == target)\n"
                "            return Decision(CompatibilityDecisionCode.ReviewedGrant);\n",
            ),
            "missing required fragment",
        )

    def test_rejects_bidirectional_writer_policy_grant(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
                "        if (!_grants.Contains(new GrantKey(source, target, context.Phase)))\n"
                "            return Decision(CompatibilityDecisionCode.GrantNotFound);\n",
                "        if (!_grants.Contains(new GrantKey(source, target, context.Phase)) &&\n"
                "            !_grants.Contains(new GrantKey(target, source, context.Phase)))\n"
                "            return Decision(CompatibilityDecisionCode.GrantNotFound);\n",
            ),
            "forbidden fragment",
        )

    def test_rejects_writer_policy_target_binding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
                "                target != currentTarget)\n",
                "                false)\n",
            ),
            "target != currentTarget",
        )

    def test_rejects_writer_policy_runtime_expiry_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
                "        if (context.EvaluatedAtUtc > validUntilUtc)\n"
                "            return Decision(CompatibilityDecisionCode.PolicyExpired);\n",
                "        if (false)\n"
                "            return Decision(CompatibilityDecisionCode.PolicyExpired);\n",
            ),
            "context.EvaluatedAtUtc > validUntilUtc",
        )

    def test_rejects_writer_policy_non_constant_time_digest_compare(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
                "CryptographicOperations.FixedTimeEquals(expectedDigest, actualDigest)",
                "expectedDigest.SequenceEqual(actualDigest)",
            ),
            "FixedTimeEquals",
        )

    def test_rejects_writer_policy_unknown_json_fail_open(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
                "UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow",
                "UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip",
            ),
            "UnmappedMemberHandling",
        )

    def test_rejects_writer_policy_duplicate_json_fail_open(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
                "            EnsureNoDuplicateProperties(json.RootElement);\n",
                "",
            ),
            "EnsureNoDuplicateProperties",
        )

    def test_rejects_writer_policy_reparse_point_fail_open(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Jobs/AgentWriterArtifactCompatibilityPolicyProvider.cs",
                "        if ((current.Attributes & FileAttributes.ReparsePoint) != 0)\n",
                "        if (false)\n",
            ),
            "current.Attributes",
        )

    def test_rejects_writer_policy_digest_pin_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicy.cs",
                "        if (!AgentWriterArtifactIdentityProtocol.IsCanonicalSha256(expectedPolicySha256))\n",
                "        if (false)\n",
            ),
            "IsCanonicalSha256",
        )

    def test_rejects_run_attempt_phase_check_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "                AgentWriterArtifactPhase.RunAttempt,\n",
                "                AgentWriterArtifactPhase.Prepare,\n",
            ),
            "AgentWriterArtifactPhase.RunAttempt",
        )

    def test_rejects_observation_phase_check_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                '            "observation" => AgentWriterArtifactPhase.Observation,\n',
                '            "observation" => AgentWriterArtifactPhase.Dispatch,\n',
            ),
            "AgentWriterArtifactPhase.Observation",
        )

    def test_rejects_prepare_node_child_run_attempt_guard_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "            await ValidateChildMutationRunAttemptWriterArtifactAsync(\n"
                "                connection,\n"
                "                transaction,\n"
                "                lease,\n"
                "                SqlServerActionJournalChildMutationCommandKind.ValidateNodeRunAttemptWriterArtifact,\n"
                "                definition.RunAttemptId,\n"
                "                requireWriterArtifactCompatibility: true,\n"
                "                cancellationToken: cancellationToken);\n\n",
                "",
            ),
            "must contain 4 occurrence",
        )

    def test_rejects_prepare_action_child_run_attempt_guard_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "            await ValidateChildMutationRunAttemptWriterArtifactAsync(\n"
                "                connection,\n"
                "                transaction,\n"
                "                lease,\n"
                "                SqlServerActionJournalChildMutationCommandKind.ValidateActionNodeRunAttemptWriterArtifact,\n"
                "                definition.NodeExecutionId,\n"
                "                requireWriterArtifactCompatibility: true,\n"
                "                cancellationToken: cancellationToken);\n\n",
                "",
            ),
            "must contain 4 occurrence",
        )

    def test_rejects_transition_action_child_run_attempt_guard_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "            await ValidateChildMutationRunAttemptWriterArtifactAsync(\n"
                "                connection,\n"
                "                transaction,\n"
                "                lease,\n"
                "                SqlServerActionJournalChildMutationCommandKind.ValidateActionOperationRunAttemptWriterArtifact,\n"
                "                operationId,\n"
                "                requireWriterArtifactCompatibility,\n"
                "                cancellationToken);\n\n",
                "",
            ),
            "must contain 4 occurrence",
        )

    def test_rejects_action_child_guard_writer_projection_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "            SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256\n",
                "            SELECT r.RunAttemptId\n",
                0,
            ),
            "SELECT r.WriterArtifactSchemaVersion|must contain 3 occurrence",
        )

    def test_rejects_durable_child_run_attempt_guard_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "            await ValidateLeaseAndAttemptAsync(\n"
                "                connection,\n"
                "                transaction,\n"
                "                lease,\n"
                "                requireWriterArtifactCompatibility: true,\n"
                "                cancellationToken: cancellationToken);\n",
                "",
                0,
            ),
            "must contain 6 occurrence",
        )

    def test_rejects_durable_run_attempt_writer_projection_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "            SELECT r.WriterArtifactSchemaVersion, r.WriterArtifactSha256\n",
                "            SELECT r.RunAttemptId\n",
            ),
            "SELECT r.WriterArtifactSchemaVersion",
        )

    def test_rejects_durable_run_attempt_phase_check_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "                AgentWriterArtifactPhase.RunAttempt,\n",
                "                AgentWriterArtifactPhase.Prepare,\n",
            ),
            "AgentWriterArtifactPhase.RunAttempt",
        )

    def test_rejects_durable_manual_recovery_compatibility_bypass_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "requireWriterArtifactCompatibility: false",
                "requireWriterArtifactCompatibility: true",
                0,
            ),
            "must contain 7 occurrence|must contain 3 occurrence",
        )

    def test_rejects_action_manual_recovery_quarantine_branch_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "                transition.TargetStatus != ActionOperationStatus.ManualRecovery;\n",
                "                true;\n",
            ),
            "transition.TargetStatus != ActionOperationStatus.ManualRecovery",
        )

    def test_rejects_durable_writer_digest_in_runtime_error(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                '                $"Run attempt writer-artifact compatibility was denied: {decision.Code}.");\n',
                '                $"Run attempt writer-artifact compatibility was denied: {decision.Code}; {_writerArtifactIdentity.Sha256}.");\n',
            ),
            "Sha256}|missing required fragment",
        )

    def test_rejects_direct_run_attempt_artifact_equality_regression(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "        var decision = _writerArtifactCompatibilityPolicy.Evaluate(\n"
                "            new CompatibilityEvaluationContext(\n"
                "                source,\n"
                "                _writerArtifactIdentity,\n"
                "                AgentWriterArtifactPhase.RunAttempt,\n"
                "                _timeProvider.GetUtcNow()));\n"
                "        if (!decision.IsCompatible)\n",
                "        if (source != _writerArtifactIdentity)\n",
            ),
            "runtime contract",
        )

    def test_rejects_normal_terminal_transition_compatibility_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "                EnsureRunAttemptWriterArtifactCompatibility(current);\n",
                "",
                0,
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_writer_digest_in_runtime_error(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                '                $"Run attempt writer-artifact compatibility was denied: {decision.Code}.");\n',
                '                $"Run attempt writer-artifact compatibility was denied: {decision.Code}; {_writerArtifactIdentity.Sha256}.");\n',
            ),
            "Sha256}|missing required fragment",
        )

    def test_rejects_environment_supplied_writer_artifact_identity(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Jobs/AgentWriterArtifactIdentityProvider.cs",
                "() => AgentWriterArtifactIdentityCalculator.Compute(AppContext.BaseDirectory)",
                "() => AgentWriterArtifactIdentityCalculator.Compute(Environment.GetEnvironmentVariable(\"WRITER_ROOT\")!)",
            ),
            "API writer-artifact calculator binding",
        )

    def test_rejects_writer_artifact_symlink_fail_open(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactIdentityCalculator.cs",
                "if ((attributes & FileAttributes.ReparsePoint) != 0)",
                "if (false)",
            ),
            "ReparsePoint",
        )

    def test_rejects_missing_writer_identity_query_projection(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            run_record.WriterArtifactSchemaVersion,\n",
                "",
                0,
            ),
            "run_record.WriterArtifactSchemaVersion",
        )

    def test_rejects_writer_identity_reader_ordinal_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                    reader.GetInt64(59),\n",
                "                    reader.GetInt64(52),\n",
            ),
            "reader.GetInt64\\(59\\)",
        )

    def test_rejects_operation_writer_identity_reader_mapping_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                    PreparedWriterArtifactSchemaVersion: GetNullableInt16(reader, 29),\n",
                "                    PreparedWriterArtifactSchemaVersion: GetNullableInt16(reader, 28),\n",
            ),
            "PreparedWriterArtifactSchemaVersion",
        )

    def test_rejects_missing_writer_identity_missing_issue(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity,\n",
                "                ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity,\n",
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_missing_writer_identity_unsupported_schema_issue(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                ReplayContractPreflightIssueCode.UnsupportedWriterArtifactIdentitySchema,\n",
                "                ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity,\n",
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_missing_writer_identity_invalid_digest_issue(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                ReplayContractPreflightIssueCode.InvalidWriterArtifactIdentity,\n",
                "                ReplayContractPreflightIssueCode.MissingWriterArtifactIdentity,\n",
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_prepare_writer_identity_issue_code_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                ReplayContractPreflightIssueCode.MissingOperationPrepareWriterArtifactIdentity,\n",
                "                ReplayContractPreflightIssueCode.InvalidOperationPrepareWriterArtifactIdentity,\n",
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_dispatch_writer_identity_issue_code_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    ReplayContractPreflightIssueCode.MissingOperationDispatchWriterArtifactIdentity,\n",
                "                    ReplayContractPreflightIssueCode.InvalidOperationDispatchWriterArtifactIdentity,\n",
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_observation_writer_identity_issue_code_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "ReplayContractPreflightIssueCode.MissingObservationWriterArtifactIdentity",
                "ReplayContractPreflightIssueCode.InvalidObservationWriterArtifactIdentity",
                0,
            ),
            "must contain 4 occurrence",
        )

    def test_rejects_writer_digest_report_surface(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "        if (options.Json)\n",
                "        await output.WriteLineAsync(\"WriterArtifactSha256\");\n"
                "        if (options.Json)\n",
            ),
            "forbidden fragment",
        )

    def test_rejects_legacy_unproven_remediation_text(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "target/source artifact compatibility, deployment routing, or the",
                "operation/observation provenance remains unproven",
            ),
            "missing required fragment",
        )

    def test_rejects_active_run_fail_open(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                Add(rowIssues, ReplayContractPreflightIssueCode.ActiveRunCompatibilityUnprovable);\n",
                "",
            ),
            "ActiveRunCompatibilityUnprovable",
        )

    def test_rejects_incomplete_scan_exit_zero(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "        if (!report.ScanCompleted)\n            return 4;\n        return report.Issues.Count == 0 ? 0 : 3;",
                "        return report.ScanCompleted ? 0 : 4;",
            ),
            "exit-code contract",
        )

    def test_rejects_missing_structured_compatibility_context(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityEvaluation.cs",
                "public sealed record CompatibilityEvaluationContext(\n",
                "internal sealed record CompatibilityEvaluationContext(\n",
            ),
            "structured writer-artifact compatibility decision",
        )

    def test_rejects_compatibility_boolean_code_invariant_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityEvaluation.cs",
                "Code is CompatibilityDecisionCode.ExactIdentity or CompatibilityDecisionCode.ReviewedGrant;\n",
                "Code is CompatibilityDecisionCode.ReviewedGrant;\n",
            ),
            "structured writer-artifact compatibility decision",
        )

    def test_rejects_missing_replay_application_project_reference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/CodingAgent.ReplayContractPreflight.csproj",
                '<ProjectReference Include="..\\..\\src\\CodingAgent.Application\\CodingAgent.Application.csproj" />',
                '<!-- shared evaluator reference removed -->',
            ),
            "shared evaluator project reference",
        )

    def test_rejects_action_run_attempt_evaluator_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "_writerArtifactCompatibilityPolicy.Evaluate(",
                "_writerArtifactCompatibilityPolicy.Equals(",
                0,
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_action_operation_evaluator_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalRepository.cs",
                "_writerArtifactCompatibilityPolicy.Evaluate(",
                "_writerArtifactCompatibilityPolicy.Equals(",
                1,
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_durable_run_attempt_evaluator_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "_writerArtifactCompatibilityPolicy.Evaluate(",
                "_writerArtifactCompatibilityPolicy.Equals(",
                0,
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_durable_operation_evaluator_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "_writerArtifactCompatibilityPolicy.Evaluate(",
                "_writerArtifactCompatibilityPolicy.Equals(",
                1,
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_scanner_run_attempt_evaluation_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    AgentWriterArtifactPhase.RunAttempt,\n",
                "                    AgentWriterArtifactPhase.Prepare,\n",
            ),
            "AgentWriterArtifactPhase.RunAttempt",
        )

    def test_rejects_scanner_prepare_evaluation_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    AgentWriterArtifactPhase.Prepare,\n",
                "                    AgentWriterArtifactPhase.Dispatch,\n",
            ),
            "AgentWriterArtifactPhase.Prepare",
        )

    def test_rejects_scanner_dispatch_evaluation_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    AgentWriterArtifactPhase.Dispatch,\n",
                "                    AgentWriterArtifactPhase.Prepare,\n",
            ),
            "AgentWriterArtifactPhase.Dispatch",
        )

    def test_rejects_scanner_observation_evaluation_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    AgentWriterArtifactPhase.Observation,\n",
                "                    AgentWriterArtifactPhase.Dispatch,\n",
            ),
            "AgentWriterArtifactPhase.Observation",
        )

    def test_rejects_compatibility_decision_issue_mapping_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "CompatibilityDecisionCode.PolicyExpired =>\n"
                "                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityPolicyExpired",
                "CompatibilityDecisionCode.PolicyExpired =>\n"
                "                    ReplayContractPreflightIssueCode.WriterArtifactCompatibilityGrantNotFound",
            ),
            "missing required fragment",
        )

    def test_rejects_target_artifact_root_requirement_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "        if (!showHelp && (string.IsNullOrWhiteSpace(targetArtifactRoot) ||\n",
                "        if (false && (string.IsNullOrWhiteSpace(targetArtifactRoot) ||\n",
            ),
            "targetArtifactRoot|admission CLI",
        )

    def test_rejects_shared_identity_calculator_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayWriterArtifactAdmissionLoader.cs",
                "target = AgentWriterArtifactIdentityCalculator.Compute(targetArtifactRoot);",
                "target = new AgentWriterArtifactIdentity(1, new string('0', 64));",
            ),
            "deployment admission",
        )

    def test_rejects_compatibility_cli_digest_disclosure(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                '            await error.WriteLineAsync($"compatibility_error: {exception.FailureCode}");\n',
                '            await error.WriteLineAsync($"compatibility_error: {exception.FailureCode} {options.CompatibilityPolicySha256}");\n',
            ),
            "forbidden fragment",
        )

    def test_rejects_signature_domain_separation_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
                "        WriteField(writer, Domain);\n",
                "        // signature domain removed\n",
            ),
            "detached-signature trust admission",
        )

    def test_rejects_signature_raw_policy_binding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
                "        WriteField(writer, exactPolicyBytes);\n",
                "        // exact raw policy binding removed\n",
            ),
            "detached-signature trust admission",
        )

    def test_rejects_signature_p1363_verification_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
                "                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))\n",
                "                    DSASignatureFormat.Rfc3279DerSequence))\n",
            ),
            "detached-signature trust admission",
        )

    def test_rejects_runtime_private_signing_key_path(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
                "            if (!key.VerifyData(\n",
                "            _ = key.SignData(input, HashAlgorithmName.SHA256);\n"
                "            if (!key.VerifyData(\n",
            ),
            "forbidden fragment",
        )

    def test_rejects_key_revocation_enforcement_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
                "            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.KeyRevoked);\n",
                "            throw Failure(AgentWriterArtifactCompatibilityTrustFailureCode.KeyExpired);\n",
            ),
            "KeyRevoked",
        )

    def test_rejects_policy_revocation_enforcement_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
                "        if (trustBundle.RevokedPolicyIds!.Contains(policy.PolicyId!.Value))\n",
                "        if (false)\n",
            ),
            "detached-signature trust admission",
        )

    def test_rejects_policy_sequence_floor_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
                "            minimumPolicySequence,\n",
                "            1,\n",
            ),
            "minimumPolicySequence",
        )

    def test_rejects_trust_bundle_sequence_floor_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/AgentWriterArtifactCompatibilityPolicyAdmission.cs",
                "        if (bundle.BundleSequence < minimumTrustBundleSequence)\n",
                "        if (false)\n",
            ),
            "detached-signature trust admission",
        )

    def test_rejects_provider_signature_path_configuration_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Jobs/AgentWriterArtifactCompatibilityPolicyProvider.cs",
                '    public const string SignaturePathKey = SectionName + ":SignaturePath";\n',
                '    public const string SignaturePathKey = "disabled";\n',
            ),
            "compatibility policy provider",
        )

    def test_rejects_cli_trust_bundle_argument_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                '                case "--compatibility-trust-bundle":\n',
                '                case "--disabled-compatibility-trust-bundle":\n',
            ),
            "admission CLI",
        )

    def test_rejects_reviewed_manifest_host_command_descriptor(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            self.replace_once(
                root,
                "deploy/replay-contract-manifests/coding-agent-worker-v1.json",
                '"backend": "docker"',
                '"backend": "host"',
            )
            manifest = root / "deploy/replay-contract-manifests/coding-agent-worker-v1.json"
            original_digest = replay_contract_preflight.EXPECTED_MANIFEST_SHA256
            try:
                replay_contract_preflight.EXPECTED_MANIFEST_SHA256 = hashlib.sha256(
                    manifest.read_bytes()
                ).hexdigest()
                with self.assertRaisesRegex(ValueError, "exact Docker production descriptor"):
                    replay_contract_preflight.validate(root)
            finally:
                replay_contract_preflight.EXPECTED_MANIFEST_SHA256 = original_digest

    def test_rejects_reviewed_manifest_tool_artifact_schema_drift(self) -> None:
        self.validate_reviewed_manifest_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/replay-contract-manifests/coding-agent-worker-v1.json",
                '"toolArtifactSchemaVersion": 1',
                '"toolArtifactSchemaVersion": 2',
            ),
            "exact Docker production descriptor",
        )

    def test_rejects_reviewed_manifest_tool_artifact_binding_drift(self) -> None:
        self.validate_reviewed_manifest_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/replay-contract-manifests/coding-agent-worker-v1.json",
                '"toolArtifactBinding": "target-writer-artifact/v1"',
                '"toolArtifactBinding": "target-writer-artifact/v0"',
            ),
            "exact Docker production descriptor",
        )

    def test_rejects_missing_command_tool_artifact_schema_sql_column(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "        CommandToolArtifactSchemaVersion smallint NULL,\n",
                "",
            ),
            "durable command execution contract",
        )

    def test_rejects_missing_command_tool_artifact_digest_sql_column(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "        CommandToolArtifactSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,\n",
                "",
            ),
            "durable command execution contract",
        )

    def test_rejects_command_schema_three_historical_check_branch_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "                            CommandExecutionContractSchemaVersion = 3\n",
                "                            CommandExecutionContractSchemaVersion = 2\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_command_schema_eight_current_check_branch_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "                            CommandExecutionContractSchemaVersion = 8\n"
                "                            AND CommandTargetEnvironmentSchemaVersion = 6\n",
                "                            CommandExecutionContractSchemaVersion = 7\n"
                "                            AND CommandTargetEnvironmentSchemaVersion = 6\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_sql_schema_six_historical_docker_v8_masquerade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "                                    CommandExecutionContractSchemaVersion = 6\n"
                "                                    AND CommandEnvironmentDescriptorContractId =\n"
                "                                        N'command-execution-environment/docker/v9'\n",
                "                                    CommandExecutionContractSchemaVersion = 6\n"
                "                                    AND CommandEnvironmentDescriptorContractId =\n"
                "                                        N'command-execution-environment/docker/v8'\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_schema_validator_schema_six_historical_docker_v8_masquerade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalSchemaValidator.cs",
                "                                        CommandExecutionContractSchemaVersion = 6\n"
                "                                        AND CommandEnvironmentDescriptorContractId =\n"
                "                                            N'command-execution-environment/docker/v9'\n",
                "                                        CommandExecutionContractSchemaVersion = 6\n"
                "                                        AND CommandEnvironmentDescriptorContractId =\n"
                "                                            N'command-execution-environment/docker/v8'\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_sql_schema_seven_docker_v9_masquerade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "                                    CommandExecutionContractSchemaVersion = 7\n"
                "                                    AND CommandEnvironmentDescriptorContractId =\n"
                "                                        N'command-execution-environment/docker/v10'\n",
                "                                    CommandExecutionContractSchemaVersion = 7\n"
                "                                    AND CommandEnvironmentDescriptorContractId =\n"
                "                                        N'command-execution-environment/docker/v9'\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_schema_validator_schema_seven_docker_v9_masquerade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalSchemaValidator.cs",
                "                                        CommandExecutionContractSchemaVersion = 7\n"
                "                                        AND CommandEnvironmentDescriptorContractId =\n"
                "                                            N'command-execution-environment/docker/v10'\n",
                "                                        CommandExecutionContractSchemaVersion = 7\n"
                "                                        AND CommandEnvironmentDescriptorContractId =\n"
                "                                            N'command-execution-environment/docker/v9'\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_sql_schema_eight_docker_v10_masquerade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "                                    CommandExecutionContractSchemaVersion = 8\n"
                "                                    AND CommandEnvironmentDescriptorContractId =\n"
                "                                        N'command-execution-environment/docker/v11'\n",
                "                                    CommandExecutionContractSchemaVersion = 8\n"
                "                                    AND CommandEnvironmentDescriptorContractId =\n"
                "                                        N'command-execution-environment/docker/v10'\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_schema_validator_schema_eight_docker_v10_masquerade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerActionJournalSchemaValidator.cs",
                "                                        CommandExecutionContractSchemaVersion = 8\n"
                "                                        AND CommandEnvironmentDescriptorContractId =\n"
                "                                            N'command-execution-environment/docker/v11'\n",
                "                                        CommandExecutionContractSchemaVersion = 8\n"
                "                                        AND CommandEnvironmentDescriptorContractId =\n"
                "                                            N'command-execution-environment/docker/v10'\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_command_tool_artifact_schema_query_projection_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            operation_record.CommandToolArtifactSchemaVersion,\n",
                "",
                0,
            ),
            "operation_record.CommandToolArtifactSchemaVersion",
        )

    def test_rejects_command_tool_artifact_digest_query_projection_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            operation_record.CommandToolArtifactSha256 COLLATE Latin1_General_100_BIN2\n"
                "                AS CommandToolArtifactSha256,\n",
                "",
            ),
            "operation_record.CommandToolArtifactSha256",
        )

    def test_rejects_command_tool_artifact_digest_query_grouping_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            operation_record.CommandToolArtifactSchemaVersion,\n"
                "            operation_record.CommandToolArtifactSha256 COLLATE Latin1_General_100_BIN2;\n",
                "            operation_record.CommandToolArtifactSchemaVersion;\n",
            ),
            "operation_record.CommandToolArtifactSha256",
        )

    def test_rejects_command_tool_artifact_schema_reader_ordinal_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "CommandToolArtifactSchemaVersion: GetNullableInt16(reader, 50),",
                "CommandToolArtifactSchemaVersion: GetNullableInt16(reader, 49),",
            ),
            "CommandToolArtifactSchemaVersion",
        )

    def test_rejects_command_tool_artifact_digest_reader_ordinal_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "CommandToolArtifactSha256: GetNullableString(reader, 51),",
                "CommandToolArtifactSha256: GetNullableString(reader, 50),",
            ),
            "CommandToolArtifactSha256",
        )

    def test_rejects_target_writer_artifact_binding_protocol_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/DurableCommandExecutionContract.cs",
                'public const string TargetWriterArtifactBinding = "target-writer-artifact/v1";',
                'public const string RemovedTargetWriterArtifactBinding = "target-writer-artifact/v1";',
            ),
            "durable command execution contract",
        )

    def test_rejects_command_tool_artifact_store_column_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "CommandToolArtifactSchemaVersion, CommandToolArtifactSha256,",
                "CommandToolArtifactSchemaVersion,",
            ),
            "durable command execution contract",
        )

    def test_rejects_command_tool_artifact_store_parameter_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                '"@CommandToolArtifactSha256",',
                '"@RemovedCommandToolArtifactSha256",',
            ),
            "durable command execution contract",
        )

    def test_rejects_executor_tool_artifact_argument_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Infrastructure/Execution/DurableCommandExecutor.cs",
                "                request.HandlerVersion,\n"
                "                toolArtifactIdentity ?? throw new DurableOperationIntegrityException(\n"
                '                    "Durable command execution requires an exact tool artifact identity.")))',
                "                request.HandlerVersion))",
            ),
            "durable command execution contract",
        )

    def test_rejects_command_tool_artifact_issue_branch_removal(self) -> None:
        issue_codes = (
            "MissingCommandToolArtifactIdentity",
            "PartialCommandToolArtifactIdentity",
            "InvalidCommandToolArtifactIdentity",
            "CommandToolArtifactMismatch",
        )
        for issue_code in issue_codes:
            with self.subTest(issue_code=issue_code):
                self.validate_mutation(
                    lambda root, code=issue_code: self.replace_once(
                        root,
                        "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                        f"Add(rowIssues, ReplayContractPreflightIssueCode.{code});",
                        f"Add(rowIssues, ReplayContractPreflightIssueCode.Removed{code});",
                    ),
                    "durable command execution contract",
                )

    def test_rejects_command_tool_artifact_exact_target_compare_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "if (!Equals(toolArtifact, _targetWriterArtifact))",
                "if (false)",
            ),
            "durable command execution contract",
        )

    def test_rejects_reviewed_tool_artifact_binding_compare_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                reviewed.ToolArtifactBinding,\n",
                "                DurableCommandExecutionContractProtocol.TargetWriterArtifactBinding,\n",
            ),
            "durable command execution contract",
        )

    def test_rejects_missing_command_execution_contract_sql_column(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "        CommandExecutionContractSchemaVersion smallint NULL,\n",
                "",
            ),
            "durable command execution contract",
        )

    def test_rejects_untrusted_command_execution_contract_check(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "ALTER TABLE agent.AgentActionOperations WITH CHECK ADD\n"
                "    CONSTRAINT CK_AgentActionOperations_CommandExecutionContract CHECK",
                "ALTER TABLE agent.AgentActionOperations WITH NOCHECK ADD\n"
                "    CONSTRAINT CK_AgentActionOperations_CommandExecutionContract CHECK",
            ),
            "trusted upgrade predicate",
        )

    def test_rejects_runtime_command_contract_creation_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Infrastructure/Execution/DurableCommandExecutor.cs",
                "DurableCommandExecutionContractProtocol.Create(",
                "RemovedCommandExecutionContractProtocol.Create(",
            ),
            "durable command execution contract",
        )

    def test_rejects_persisted_command_contract_exact_compare_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "if (Equals(persisted, expected))\n            return true;",
                "if (false)\n            return true;",
            ),
            r"Equals\(persisted, expected\)",
        )

    def test_rejects_terminal_legacy_command_contract_fail_open(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "return isTerminal &&",
                "return true &&",
            ),
            "return isTerminal &&",
        )

    def test_rejects_terminal_legacy_command_contract_validation_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "DurableCommandExecutionContractProtocol.IsStructurallyValid(\n                persisted,\n                operation.HandlerVersion);",
                "true;",
            ),
            "IsStructurallyValid",
        )

    def test_rejects_legacy_all_null_command_contract_backfill_semantics(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                "if (!hasAnyField)\n            return null;",
                "if (!hasAnyField)\n            return new DurableCommandExecutionContract();",
            ),
            "durable command execution contract",
        )

    def test_rejects_partial_command_contract_fail_open(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Journal/SqlServerDurableOperationStore.cs",
                'throw Integrity(operation, "contains a partial command execution contract envelope");',
                "return null;",
            ),
            "durable command execution contract",
        )

    def test_rejects_command_environment_digest_projection(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            operation_record.CommandEnvironmentSchemaVersion,\n",
                "            operation_record.CommandEnvironmentSchemaVersion,\n"
                "            operation_record.CommandEnvironmentSha256 AS CommandEnvironmentSha256,\n",
                0,
            ),
            "CommandEnvironmentSha256",
        )

    def test_rejects_command_environment_digest_grouping(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            operation_record.CommandToolArtifactSha256 COLLATE Latin1_General_100_BIN2;\n",
                "            operation_record.CommandToolArtifactSha256 COLLATE Latin1_General_100_BIN2,\n"
                "            operation_record.CommandEnvironmentSha256 COLLATE Latin1_General_100_BIN2;\n",
            ),
            "CommandEnvironmentSha256",
        )

    def test_rejects_missing_command_execution_contract_aggregate_count(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS MissingCommandExecutionContractCount,\n",
                "                AS RemovedMissingCommandContractCount,\n",
            ),
            "MissingCommandExecutionContractCount",
        )

    def test_rejects_missing_partial_command_contract_aggregate_count(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS PartialCommandExecutionContractCount,\n",
                "                AS RemovedPartialCommandContractCount,\n",
            ),
            "PartialCommandExecutionContractCount",
        )

    def test_rejects_missing_invalid_command_digest_aggregate_count(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS InvalidCommandEnvironmentDigestCount,\n",
                "                AS RemovedInvalidCommandDigestCount,\n",
            ),
            "InvalidCommandEnvironmentDigestCount",
        )

    def test_rejects_missing_command_contract_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "if (record.MissingCommandExecutionContractCount > 0)\n"
                "                Add(rowIssues, ReplayContractPreflightIssueCode.MissingCommandExecutionContract);",
                "if (record.MissingCommandExecutionContractCount > 0)\n"
                "                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);",
            ),
            "MissingCommandExecutionContract",
        )

    def test_rejects_partial_command_contract_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "if (record.PartialCommandExecutionContractCount > 0)\n"
                "                Add(rowIssues, ReplayContractPreflightIssueCode.PartialCommandExecutionContract);",
                "if (record.PartialCommandExecutionContractCount > 0)\n"
                "                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);",
            ),
            "PartialCommandExecutionContract",
        )

    def test_rejects_invalid_command_contract_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "if (record.InvalidCommandEnvironmentDigestCount > 0)\n"
                "                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidCommandExecutionContract);",
                "if (record.InvalidCommandEnvironmentDigestCount > 0)\n"
                "                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);",
            ),
            "InvalidCommandExecutionContract",
        )

    def test_rejects_unexpected_command_contract_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "record.InvalidCommandEnvironmentDigestCount > 0)\n"
                "                {\n"
                "                    Add(rowIssues, ReplayContractPreflightIssueCode.UnexpectedCommandExecutionContract);\n"
                "                }",
                "record.InvalidCommandEnvironmentDigestCount > 0)\n"
                "                {\n"
                "                    Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);\n"
                "                }",
            ),
            "UnexpectedCommandExecutionContract",
        )

    def test_rejects_unsupported_command_contract_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "if (reviewedActionContract?.CommandExecutionContract is not { } reviewed ||\n"
                "                !MatchesReviewedCommandExecutionContract(record, reviewed))\n"
                "            {\n"
                "                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedCommandExecutionContract);\n"
                "            }",
                "if (reviewedActionContract?.CommandExecutionContract is not { } reviewed ||\n"
                "                !MatchesReviewedCommandExecutionContract(record, reviewed))\n"
                "            {\n"
                "                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidActionAggregate);\n"
                "            }",
            ),
            "UnsupportedCommandExecutionContract",
        )

    def test_rejects_missing_command_target_environment_sql_column(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/sql-server-schema.sql",
                "        CommandTargetEnvironmentSha256 char(64) COLLATE Latin1_General_100_BIN2 NULL,\n",
                "",
            ),
            "durable command execution contract",
        )

    def test_rejects_command_target_environment_digest_projection(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS InvalidCommandEnvironmentDigestCount,\n",
                "                AS InvalidCommandEnvironmentDigestCount,\n"
                "            operation_record.CommandTargetEnvironmentSha256 AS CommandTargetEnvironmentSha256,\n",
            ),
            "CommandTargetEnvironmentSha256",
        )

    def test_rejects_command_target_environment_digest_grouping(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            operation_record.CommandToolArtifactSha256 COLLATE Latin1_General_100_BIN2;\n",
                "            operation_record.CommandToolArtifactSha256 COLLATE Latin1_General_100_BIN2,\n"
                "            operation_record.CommandTargetEnvironmentSha256 COLLATE Latin1_General_100_BIN2;\n",
            ),
            "CommandTargetEnvironmentSha256",
        )

    def test_rejects_missing_command_target_environment_aggregate_count(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS MissingCommandTargetEnvironmentContractCount,\n",
                "                AS RemovedMissingCommandTargetEnvironmentContractCount,\n",
            ),
            "MissingCommandTargetEnvironmentContractCount",
        )

    def test_rejects_non_command_target_environment_injection_detection_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "operation_record.ActionType COLLATE Latin1_General_100_BIN2 <> 'process/command'\n"
                "                    AND (\n"
                "                        operation_record.CommandTargetEnvironmentSchemaVersion IS NOT NULL OR\n"
                "                        operation_record.CommandTargetEnvironmentDescriptorContractId IS NOT NULL OR\n"
                "                        operation_record.CommandTargetEnvironmentSha256 IS NOT NULL\n"
                "                    )",
                "operation_record.ActionType COLLATE Latin1_General_100_BIN2 = 'process/command'\n"
                "                    AND (\n"
                "                        operation_record.CommandTargetEnvironmentSchemaVersion IS NOT NULL OR\n"
                "                        operation_record.CommandTargetEnvironmentDescriptorContractId IS NOT NULL OR\n"
                "                        operation_record.CommandTargetEnvironmentSha256 IS NOT NULL\n"
                "                    )",
            ),
            "replay preflight aggregate SQL",
        )

    def test_rejects_target_environment_sql_parameter_binding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "Value = targetEnvironment.Sha256",
                "Value = string.Empty",
            ),
            "targetEnvironment.Sha256",
        )

    def test_rejects_target_environment_scanner_issue_count_downgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "record.MissingCommandTargetEnvironmentContractCount.Value",
                "record.Count",
            ),
            "MissingCommandTargetEnvironmentContractCount.Value",
        )

    def test_rejects_target_environment_cli_loader_bypass(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "ReplayCommandTargetEnvironmentEvidenceLoader.Load(",
                "BypassReplayCommandTargetEnvironmentEvidenceLoader(",
            ),
            "ReplayCommandTargetEnvironmentEvidenceLoader.Load",
        )

    def test_rejects_unsigned_target_environment_fallback(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "             string.IsNullOrWhiteSpace(targetEnvironmentAttestationSignaturePath) ||\n",
                "             false ||\n",
            ),
            "replay signed target-environment CLI admission",
        )

    def test_rejects_legacy_target_environment_loader_signature(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_nth(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayCommandTargetEnvironmentEvidenceLoader.cs",
                "        string signaturePath,\n",
                "        string legacyUnsignedPlaceholder,\n",
                0,
            ),
            "replay signed target-environment evidence loader",
        )

    def test_rejects_target_attestation_signature_forwarding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "                    options.TargetEnvironmentAttestationSignaturePath!,\n",
                "                    string.Empty,\n",
            ),
            "replay signed target-environment CLI admission",
        )

    def test_rejects_target_attestation_trust_bundle_forwarding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "                    options.TargetEnvironmentAttestationTrustBundlePath!,\n",
                "                    string.Empty,\n",
            ),
            "replay signed target-environment CLI admission",
        )

    def test_rejects_target_image_digest_forwarding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "                    options.TargetImageDigest!,\n",
                "                    string.Empty,\n",
            ),
            "replay signed target-environment CLI admission",
        )

    def test_rejects_target_attestation_floor_forwarding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "                    options.MinimumTargetEnvironmentAttestationSequence!.Value,\n",
                "                    1,\n",
            ),
            "replay signed target-environment CLI admission",
        )

    def test_rejects_target_trust_bundle_floor_forwarding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "                    options.MinimumTargetEnvironmentTrustBundleSequence!.Value,\n",
                "                    1,\n",
            ),
            "replay signed target-environment CLI admission",
        )

    def test_rejects_external_target_image_binding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentAttestationAdmission.cs",
                "        if (!FixedTimeImageDigestEquals(attestation.TargetImageDigest, expectedTargetImageDigest) ||\n",
                "        if (!FixedTimeImageDigestEquals(attestation.TargetImageDigest, attestation.TargetImageDigest) ||\n",
            ),
            "command target-environment detached-signature trust admission",
        )

    def test_rejects_descriptor_target_image_binding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentAttestationAdmission.cs",
                "            !FixedTimeImageDigestEquals(attestation.TargetImageDigest, descriptorDigest))\n",
                "            !FixedTimeImageDigestEquals(attestation.TargetImageDigest, attestation.TargetImageDigest))\n",
            ),
            "command target-environment detached-signature trust admission",
        )

    def test_rejects_exact_raw_attestation_signature_binding_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentAttestationAdmission.cs",
                "        WriteField(writer, exactAttestationBytes);\n",
                "        WriteField(writer, SHA256.HashData(exactAttestationBytes));\n",
            ),
            "command target-environment detached-signature trust admission",
        )

    def test_rejects_target_signature_domain_reuse_from_writer_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentAttestationAdmission.cs",
                '        "CODING-AGENT-COMMAND-TARGET-ENVIRONMENT-SIGNATURE-V1"u8;\n',
                '        "CODING-AGENT-WRITER-ARTIFACT-COMPATIBILITY-SIGNATURE-V1"u8;\n',
            ),
            "command target-environment detached-signature trust admission",
        )

    def test_rejects_signature_stable_read_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayCommandTargetEnvironmentEvidenceLoader.cs",
                "        var signatureBytes = ReadStableFile(\n",
                "        var signatureBytes = readOnce(\n",
            ),
            "replay signed target-environment evidence loader",
        )

    def test_rejects_trust_bundle_stable_read_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayCommandTargetEnvironmentEvidenceLoader.cs",
                "        var trustBundleBytes = ReadStableFile(\n",
                "        var trustBundleBytes = readOnce(\n",
            ),
            "replay signed target-environment evidence loader",
        )

    def test_rejects_target_attestation_admission_after_sql_source_creation(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "        ReplayCommandTargetEnvironmentEvidenceContext targetEnvironment;\n",
                "        _ =\n"
                "                sourceFactory(\n"
                "                    options.ConnectionStringEnvironmentVariable,\n"
                "                    options.TimeoutSeconds);\n"
                "        ReplayCommandTargetEnvironmentEvidenceContext targetEnvironment;\n",
            ),
            "must place",
        )

    def test_rejects_target_attestation_schema_one_unsigned_fallback(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentAttestationAdmission.cs",
                "    public const short CurrentAttestationSchemaVersion = 2;\n",
                "    public const short CurrentAttestationSchemaVersion = 1;\n",
            ),
            "command target-environment detached-signature trust admission",
        )

    def test_rejects_command_execution_schema_eight_downgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/DurableCommandExecutionContract.cs",
                "public const short CurrentSchemaVersion = 8;",
                "public const short CurrentSchemaVersion = 7;",
            ),
            "CurrentSchemaVersion = 8",
        )

    def test_rejects_command_target_environment_protocol_downgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/ActionJournal/CommandTargetEnvironmentContract.cs",
                'public const string DescriptorContractId = "command-target-environment/v6";',
                'public const string DescriptorContractId = "command-target-environment/v5";',
            ),
            "command-target-environment/v6",
        )
    def test_rejects_missing_developer_tool_session_result_set(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            llm_record.ValidatorVersion COLLATE Latin1_General_100_BIN2;\n"
                "\n"
                "        SELECT\n"
                "            COUNT_BIG(*) AS RecordCount,",
                "            llm_record.ValidatorVersion COLLATE Latin1_General_100_BIN2\n"
                "\n"
                "        SELECT\n"
                "            COUNT_BIG(*) AS RecordCount,",
            ),
            "exactly five result sets",
        )

    def test_rejects_developer_tool_session_active_scope_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "        WHERE session_checkpoint.State IN (0, 1)\n"
                "          AND (run_record.Status = 0 OR run_record.Status NOT BETWEEN 0 AND 4);",
                "        WHERE session_checkpoint.State IN (0, 1);",
            ),
            "session_checkpoint.State",
        )

    def test_rejects_developer_tool_session_catalog_projection(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            COUNT_BIG(*) AS RecordCount,\n",
                "            session_checkpoint.ToolCatalogSha256 AS ToolCatalogSha256,\n"
                "            COUNT_BIG(*) AS RecordCount,\n",
            ),
            r"checkpoint\.",
        )

    def test_rejects_developer_tool_session_catalog_grouping(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "        WHERE session_checkpoint.State IN (0, 1)\n"
                "          AND (run_record.Status = 0 OR run_record.Status NOT BETWEEN 0 AND 4);",
                "        WHERE session_checkpoint.State IN (0, 1)\n"
                "          AND (run_record.Status = 0 OR run_record.Status NOT BETWEEN 0 AND 4)\n"
                "        GROUP BY session_checkpoint.ToolCatalogSha256;",
            ),
            "GROUP BY",
        )

    def test_rejects_missing_developer_tool_session_missing_aggregate(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS MissingDeveloperToolSessionContractCount,\n",
                "                AS RemovedMissingDeveloperToolSessionContractCount,\n",
            ),
            "MissingDeveloperToolSessionContractCount",
        )

    def test_rejects_missing_developer_tool_session_partial_aggregate(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS PartialDeveloperToolSessionContractCount,\n",
                "                AS RemovedPartialDeveloperToolSessionContractCount,\n",
            ),
            "PartialDeveloperToolSessionContractCount",
        )

    def test_rejects_missing_developer_tool_session_invalid_aggregate(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS InvalidDeveloperToolSessionContractCount,\n",
                "                AS RemovedInvalidDeveloperToolSessionContractCount,\n",
            ),
            "InvalidDeveloperToolSessionContractCount",
        )

    def test_rejects_missing_developer_tool_session_unsupported_aggregate(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                AS UnsupportedDeveloperToolSessionContractCount\n",
                "                AS RemovedUnsupportedDeveloperToolSessionContractCount\n",
            ),
            "UnsupportedDeveloperToolSessionContractCount",
        )

    def test_rejects_developer_tool_session_result_ordinal_reordering(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 0 THEN 1 END)\n"
                "                AS MissingDeveloperToolSessionContractCount,\n"
                "            COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 1 THEN 1 END)\n"
                "                AS PartialDeveloperToolSessionContractCount,",
                "            COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 1 THEN 1 END)\n"
                "                AS PartialDeveloperToolSessionContractCount,\n"
                "            COUNT_BIG(CASE WHEN toolSessionContract.ContractClassification = 0 THEN 1 END)\n"
                "                AS MissingDeveloperToolSessionContractCount,",
            ),
            "must place",
        )

    def test_rejects_nonexclusive_developer_tool_session_classification(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                 AND session_checkpoint.ToolCatalogSha256 IS NULL THEN 0\n",
                "                 AND session_checkpoint.ToolCatalogSha256 IS NULL THEN 1\n",
            ),
            "THEN 0",
        )

    def test_rejects_developer_tool_session_reader_ordinal_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                reader.GetInt64(4));\n",
                "                reader.GetInt64(3));\n",
            ),
            r"reader\.GetInt64\(4\)",
        )

    def test_rejects_missing_fourth_result_set_transition(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "                await ReadActionsAsync(reader, actions, cancellationToken);\n"
                "                if (!await NextResultAsync(reader, cancellationToken))\n"
                "                {\n"
                "                    throw new ReplayContractScanException(\n"
                "                        ReplayContractScanFailureCode.InvalidSourceShape);\n"
                "                }",
                "                await ReadActionsAsync(reader, actions, cancellationToken);",
            ),
            "must contain 4 occurrence",
        )

    def test_rejects_developer_tool_session_non_singleton_source_shape(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "        if (await ReadAsync(reader, cancellationToken))\n"
                "        {\n"
                "            throw new ReplayContractScanException(\n"
                "                ReplayContractScanFailureCode.InvalidSourceShape);\n"
                "        }",
                "        if (false && await ReadAsync(reader, cancellationToken))\n"
                "        {\n"
                "            throw new ReplayContractScanException(\n"
                "                ReplayContractScanFailureCode.InvalidSourceShape);\n"
                "        }",
            ),
            "singleton result shape",
        )

    def test_rejects_static_developer_tool_session_target_contract(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "            var targetToolSessionContract = DeveloperToolSessionContractProtocol.Current;\n",
                "            var targetToolSessionContract = default(DurableToolSessionContract)!;\n",
            ),
            "DeveloperToolSessionContractProtocol.Current",
        )

    def test_rejects_missing_developer_tool_session_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    ReplayContractPreflightIssueCode.MissingDeveloperToolSessionContract,\n"
                "                    record.MissingContractCount);",
                "                    ReplayContractPreflightIssueCode.InvalidActionAggregate,\n"
                "                    record.MissingContractCount);",
            ),
            "MissingDeveloperToolSessionContract",
        )

    def test_rejects_partial_developer_tool_session_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    ReplayContractPreflightIssueCode.PartialDeveloperToolSessionContract,\n"
                "                    record.PartialContractCount);",
                "                    ReplayContractPreflightIssueCode.InvalidActionAggregate,\n"
                "                    record.PartialContractCount);",
            ),
            "PartialDeveloperToolSessionContract",
        )

    def test_rejects_invalid_developer_tool_session_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    ReplayContractPreflightIssueCode.InvalidDeveloperToolSessionContract,\n"
                "                    record.InvalidContractCount);",
                "                    ReplayContractPreflightIssueCode.InvalidActionAggregate,\n"
                "                    record.InvalidContractCount);",
            ),
            "InvalidDeveloperToolSessionContract",
        )

    def test_rejects_unsupported_developer_tool_session_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                    ReplayContractPreflightIssueCode.UnsupportedDeveloperToolSessionContract,\n"
                "                    record.UnsupportedContractCount);",
                "                    ReplayContractPreflightIssueCode.InvalidActionAggregate,\n"
                "                    record.UnsupportedContractCount);",
            ),
            "UnsupportedDeveloperToolSessionContract",
        )

    def test_rejects_developer_tool_session_catalog_hash_report_surface(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightContracts.cs",
                "    long CompatibleDeveloperToolSessionRecords,\n"
                "    IReadOnlyList<ReplayContractPreflightIssue> Issues);",
                "    long CompatibleDeveloperToolSessionRecords,\n"
                "    string ToolCatalogSha256,\n"
                "    IReadOnlyList<ReplayContractPreflightIssue> Issues);",
            ),
            "ToolCatalogSha256",
        )

    def test_rejects_missing_developer_tool_session_text_report_count(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                '            $"developer_tool_session_records_scanned: {report.DeveloperToolSessionRecordsScanned}");',
                '            $"removed_developer_session_records: {report.DeveloperToolSessionRecordsScanned}");',
            ),
            "developer_tool_session_records_scanned:",
        )

    def test_rejects_stale_four_table_help_contract(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                "seven required durable tables",
                "four durable journal tables",
            ),
            "seven required durable tables",
        )
    def test_rejects_replay_manifest_schema_v1_downgrade(self) -> None:
        self.validate_reviewed_manifest_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/replay-contract-manifests/coding-agent-worker-v1.json",
                '"schemaVersion": "coding-agent-replay-contract-manifest/v2"',
                '"schemaVersion": "coding-agent-replay-contract-manifest/v1"',
            ),
            "schemaVersion drifted",
        )

    def test_rejects_legacy_llm_parser_in_reviewed_manifest(self) -> None:
        self.validate_reviewed_manifest_mutation(
            lambda root: self.replace_nth(
                root,
                "deploy/replay-contract-manifests/coding-agent-worker-v1.json",
                '"parserVersion": "strict-json-single-object/v1"',
                '"parserVersion": "semantic-kernel-json/v2"',
                0,
            ),
            "five exact strict LLM replay contracts",
        )

    def test_rejects_missing_llm_sql_result_set(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "FROM agent.AgentLlmOperations AS llm_record",
                "FROM agent.AgentActionOperations AS llm_record",
            ),
            "AgentLlmOperations",
        )

    def test_rejects_llm_verified_status_scope_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "WHERE llm_record.Status IN (0, 1, 2, 3)",
                "WHERE llm_record.Status IN (0, 1, 2)",
            ),
            r"Status IN \(0, 1, 2, 3\)",
        )

    def test_rejects_llm_parser_projection_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "llm_record.ParserVersion COLLATE Latin1_General_100_BIN2 AS ParserVersion",
                "llm_record.ParserVersion COLLATE Latin1_General_100_BIN2 AS ReplayParser",
            ),
            "AS ParserVersion",
        )

    def test_rejects_llm_parser_reader_ordinal_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/SqlServerReplayContractRecordSource.cs",
                "ParserVersion: GetNullableString(reader, 12)",
                "ParserVersion: GetNullableString(reader, 11)",
            ),
            r"ParserVersion: GetNullableString\(reader, 12\)",
        )

    def test_rejects_llm_exact_replay_key_downgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "            string ParserVersion,\n"
                "            string ValidatorVersion);",
                "            string ParserVersion);",
            ),
            "LlmContractKey",
        )

    def test_rejects_missing_llm_unsupported_issue_branch(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightScanner.cs",
                "                Add(rowIssues, ReplayContractPreflightIssueCode.UnsupportedLlmOperationContract);",
                "                Add(rowIssues, ReplayContractPreflightIssueCode.InvalidLlmOperationAggregate);",
            ),
            "UnsupportedLlmOperationContract",
        )

    def test_rejects_missing_llm_text_report_count(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightCommand.cs",
                '        await writer.WriteLineAsync($"llm_operation_records_scanned: {report.LlmOperationRecordsScanned}");\n',
                "",
            ),
            "llm_operation_records_scanned",
        )

    def test_rejects_replay_report_schema_v1_downgrade(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.ReplayContractPreflight/ReplayContractPreflightContracts.cs",
                'public const string CurrentSchemaVersion = "coding-agent-replay-contract-preflight/v2";',
                'public const string CurrentSchemaVersion = "coding-agent-replay-contract-preflight/v1";',
            ),
            "preflight/v2",
        )

    def test_rejects_unreviewed_manifest_byte_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/replay-contract-manifests/coding-agent-worker-v1.json",
                '"manifestId": "coding-agent-worker-v1"',
                '"manifestId": "coding-agent-worker-v2"',
            ),
            "SHA-256 drifted",
        )


if __name__ == "__main__":
    unittest.main()


