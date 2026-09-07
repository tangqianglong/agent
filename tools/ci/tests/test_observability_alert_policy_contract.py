from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_observability_alert_policy.py"
SPEC = importlib.util.spec_from_file_location("observability_alert_policy_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)


class ObservabilityAlertPolicyContractTests(unittest.TestCase):
    files = (
        "deploy/observability/sql-cleanup-dispatch-alert-policy.json",
        "deploy/observability/README.md",
        "docs/operations-runbook.md",
        "docs/production-deployment.md",
        "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
        "src/CodingAgent.Api/Coordination/SqlServerProjectLockProvider.cs",
        "deploy/kubernetes/configmap.yaml",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
    )

    def create_fixture(self, root: Path) -> None:
        for relative in self.files:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)

    @staticmethod
    def load_policy(root: Path) -> dict:
        return json.loads(
            (root / "deploy/observability/sql-cleanup-dispatch-alert-policy.json").read_text(
                encoding="utf-8"
            )
        )

    @staticmethod
    def save_policy(root: Path, policy: dict) -> None:
        (root / "deploy/observability/sql-cleanup-dispatch-alert-policy.json").write_text(
            json.dumps(policy, indent=2, ensure_ascii=False) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected one {old!r}, "
                f"observed {text.count(old)}"
            )
        path.write_text(text.replace(old, new), encoding="utf-8", newline="\n")

    def mutate_policy(self, root: Path, mutation) -> None:
        policy = self.load_policy(root)
        mutation(policy)
        self.save_policy(root, policy)

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    def test_accepts_repository_contract(self) -> None:
        contract.validate(REPOSITORY_ROOT)

    def test_rejects_metric_identity_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root,
                lambda policy: policy["instruments"][0].update(
                    name="coding_agent.sql_project_lock.cleanup_dispatch.active"
                ),
            ),
            "instrument identities",
        )

    def test_rejects_synchronous_rejection_counter_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root, lambda policy: policy["instruments"][1].update(kind="counter")
            ),
            "rejection instrument kind",
        )

    def test_rejects_synchronous_rejection_counter_source(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
                "ObservableCounter<long> SqlProjectLockCleanupDispatchRejections",
                "Counter<long> SqlProjectLockCleanupDispatchRejections",
            ),
            "rejection observable counter",
        )

    def test_rejects_rejection_collection_callback_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
                "            ObserveSqlProjectLockCleanupDispatchRejections,",
                "            ObserveSqlProjectLockCleanupDispatchInUse,",
            ),
            "rejection collection callback",
        )

    def test_rejects_release_rejection_total_reset(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
                "Volatile.Read(ref _sqlProjectLockCleanupDispatchRejectionsRelease)",
                "Interlocked.Exchange(ref _sqlProjectLockCleanupDispatchRejectionsRelease, 0)",
            ),
            "rejection release total observation",
        )

    def test_rejects_session_dispose_rejection_total_reset(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
                "Volatile.Read(ref _sqlProjectLockCleanupDispatchRejectionsSessionDispose)",
                "Interlocked.Exchange(ref _sqlProjectLockCleanupDispatchRejectionsSessionDispose, 0)",
            ),
            "rejection session-dispose total observation",
        )

    def test_rejects_rejection_recorder_phase_misrouting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
                '"release" => TryAdjustNonNegative(ref _sqlProjectLockCleanupDispatchRejectionsRelease, 1)',
                '"release" => TryAdjustNonNegative(ref _sqlProjectLockCleanupDispatchRejectionsSessionDispose, 1)',
            ),
            "rejection cleanup-path atomic recorder",
        )

    def test_rejects_capacity_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root, lambda policy: policy["scope"].update(dispatcherCapacity=65)
            ),
            "dispatcher capacity",
        )

    def test_rejects_high_cardinality_attribute(self) -> None:
        def mutation(policy: dict) -> None:
            policy["instruments"][1]["allowedAttributes"].append("jobId")

        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "rejection allowed attributes|high-cardinality",
        )

    def test_rejects_missing_release_phase(self) -> None:
        def mutation(policy: dict) -> None:
            policy["instruments"][1]["attributeValues"]["phase"] = ["session-dispose"]

        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "rejection phase values",
        )

    def test_rejects_rejection_alert_phase_coverage_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["alerts"][0]["requiredAttributeCoverage"]["phase"] = ["release"]

        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "rejection alert requiredAttributeCoverage",
        )

    def test_rejects_warning_threshold_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root, lambda policy: policy["alerts"][1].update(threshold=51)
            ),
            "warning alert threshold",
        )

    def test_rejects_critical_threshold_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root, lambda policy: policy["alerts"][2].update(threshold=63)
            ),
            "critical alert threshold",
        )

    def test_rejects_window_shorter_than_export_evaluations(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root,
                lambda policy: policy["alerts"][1].update(evaluationWindowSeconds=240),
            ),
            "warning alert evaluationWindowSeconds|cannot contain",
        )

    def test_rejects_missing_telemetry_treated_as_healthy(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root, lambda policy: policy["pipeline"].update(silenceDisposition="healthy")
            ),
            "telemetry silence disposition",
        )

    def test_rejects_excessive_telemetry_silence(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root,
                lambda policy: policy["pipeline"].update(maximumTelemetrySilenceSeconds=600),
            ),
            "maximum telemetry silence",
        )

    def test_rejects_backend_mapping_requirement_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(
                root,
                lambda policy: policy["pipeline"].update(
                    backendMetricNameMappingRequired=False
                ),
            ),
            "backend name mapping requirement",
        )

    def test_rejects_release_receipt_warning_removal(self) -> None:
        def mutation(policy: dict) -> None:
            policy["interpretationConstraints"] = [
                value
                for value in policy["interpretationConstraints"]
                if value != "The metric is not a SQL release receipt."
            ]

        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "SQL release receipt",
        )

    def test_rejects_source_capacity_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "src/CodingAgent.Api/Coordination/SqlServerProjectLockProvider.cs",
                "DefaultMaximumConcurrentOperations = 64",
                "DefaultMaximumConcurrentOperations = 65",
            ),
            "cleanup dispatcher",
        )

    def test_rejects_export_interval_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "60000"',
                'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "120000"',
            ),
            "Kubernetes telemetry configuration",
        )

    def test_rejects_runbook_release_receipt_warning_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "docs/operations-runbook.md",
                "The metric is not a SQL release receipt.",
                "The metric is advisory.",
            ),
            "operations runbook",
        )

    def test_rejects_observability_readme_prometheus_assumption_guard_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/observability/README.md",
                "does not require Prometheus",
                "requires Prometheus",
            ),
            "does not require Prometheus",
        )

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "python3 tools/ci/validate_observability_alert_policy.py .",
                "python3 -c \"print('skip observability policy')\"",
            ),
            "workflow .github/workflows/production-ci.yml",
        )

    def test_rejects_release_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/release-image.yml",
                "python3 tools/ci/validate_observability_alert_policy.py .",
                "python3 -c \"print('skip observability policy')\"",
            ),
            "workflow .github/workflows/release-image.yml",
        )


if __name__ == "__main__":
    unittest.main()
