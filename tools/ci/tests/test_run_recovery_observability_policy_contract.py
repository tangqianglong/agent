from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location(
    "run_recovery_observability_contract",
    ROOT / "tools/ci/validate_run_recovery_observability_policy.py",
)
assert SPEC and SPEC.loader
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)


class RunRecoveryObservabilityPolicyContractTests(unittest.TestCase):
    files = (
        contract.POLICY_PATH,
        contract.DIAGNOSTICS_PATH,
        contract.MANAGER_PATH,
        contract.TEST_PATH,
        contract.OBSERVABILITY_TEST_PATH,
        contract.COLLECTION_PATH,
        contract.OBSERVABILITY_README_PATH,
        contract.ROOT_README_PATH,
        contract.RUNBOOK_PATH,
        contract.DEPLOYMENT_PATH,
        contract.REFERENCE_REVIEW_PATH,
        *contract.WORKFLOWS,
    )

    def fixture(self, root: Path) -> None:
        for relative in self.files:
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, target)

    @staticmethod
    def policy(root: Path) -> dict:
        return json.loads((root / contract.POLICY_PATH).read_text(encoding="utf-8"))

    @staticmethod
    def save(root: Path, value: dict) -> None:
        (root / contract.POLICY_PATH).write_text(
            json.dumps(value, indent=2) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    def reject_policy(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            value = self.policy(root)
            mutation(value)
            self.save(root, value)
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    def replace_and_reject(self, relative: str, old: str, new: str, message: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / relative
            source = path.read_text(encoding="utf-8")
            self.assertEqual(1, source.count(old), old)
            path.write_text(source.replace(old, new), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    def test_repository_contract(self) -> None:
        contract.validate(ROOT)

    def test_rejects_api_role(self) -> None:
        self.reject_policy(lambda p: p["scope"].update(processRoles=["Api", "Worker"]), "scope")

    def test_rejects_status_allowlist_drift(self) -> None:
        self.reject_policy(lambda p: p["statusAllowlist"].append("Running"), "status allowlist")

    def test_rejects_stage_allowlist_drift(self) -> None:
        self.reject_policy(lambda p: p["stageAllowlist"].append("dynamic"), "stage allowlist")

    def test_rejects_reason_allowlist_drift(self) -> None:
        self.reject_policy(lambda p: p["reasonAllowlist"].append("exception_type"), "reason allowlist")

    def test_rejects_forbidden_attribute(self) -> None:
        self.reject_policy(lambda p: p["instruments"][0]["allowedAttributes"].append("job_id"), "instrument")

    def test_rejects_metric_unit_drift(self) -> None:
        self.reject_policy(lambda p: p["instruments"][2].update(unit="{error}"), "instrument")

    def test_rejects_missing_telemetry_as_healthy(self) -> None:
        self.reject_policy(lambda p: p["pipeline"].update(silenceDisposition="healthy"), "pipeline")

    def test_rejects_alert_demotion(self) -> None:
        self.reject_policy(lambda p: p["alerts"][0].update(severity="warning"), "run-attempt-snapshot")

    def test_rejects_persistent_recovery_window_drift(self) -> None:
        self.reject_policy(lambda p: p["alerts"][2].update(evaluationWindowSeconds=60), "persistent")

    def test_rejects_alert_removal(self) -> None:
        self.reject_policy(lambda p: p["alerts"].pop(), "alert count")

    def test_rejects_public_recovery_counter(self) -> None:
        self.replace_and_reject(contract.DIAGNOSTICS_PATH, "private static readonly Counter<long> RunFinalizationRecoveries", "public static readonly Counter<long> RunFinalizationRecoveries", "failure-isolated")

    def test_rejects_public_reconciliation_counter(self) -> None:
        self.replace_and_reject(contract.DIAGNOSTICS_PATH, "private static readonly Counter<long> RunAttemptSnapshotReconciliations", "public static readonly Counter<long> RunAttemptSnapshotReconciliations", "failure-isolated")

    def test_rejects_public_failure_counter(self) -> None:
        self.replace_and_reject(contract.DIAGNOSTICS_PATH, "private static readonly Counter<long> RunAttemptSnapshotPersistenceFailures", "public static readonly Counter<long> RunAttemptSnapshotPersistenceFailures", "failure-isolated")

    def test_rejects_reason_validation_removal(self) -> None:
        self.replace_and_reject(contract.DIAGNOSTICS_PATH, 'reason is not (null or "snapshot_persistence")', "string.IsNullOrEmpty(reason)", "failure-isolated")

    def test_rejects_stage_validation_removal(self) -> None:
        self.replace_and_reject(contract.DIAGNOSTICS_PATH, 'stage is not ("finalization" or "terminal")', "string.IsNullOrEmpty(stage)", "failure-isolated")

    def test_rejects_manager_direct_publication(self) -> None:
        self.replace_and_reject(contract.MANAGER_PATH, "AgentDiagnostics.TryRecordRunAttemptSnapshotReconciliation(preparedRun.Status.ToString())", "AgentDiagnostics.RunAttemptSnapshotReconciliations.Add(1)", "manager bypasses")

    def test_rejects_recovery_publication_before_commit(self) -> None:
        old = """        await PersistRunFinalizationSnapshotAsync(
            state,
            executionContext,
            targetStatus,
            CancellationToken.None,
            forceReleaseLease);
        _ = AgentDiagnostics.TryRecordRunFinalizationRecovery(targetStatus.ToString());"""
        new = """        _ = AgentDiagnostics.TryRecordRunFinalizationRecovery(targetStatus.ToString());
        await PersistRunFinalizationSnapshotAsync(
            state,
            executionContext,
            targetStatus,
            CancellationToken.None,
            forceReleaseLease);"""
        self.replace_and_reject(contract.MANAGER_PATH, old, new, "recovery commit before telemetry")

    def test_rejects_reconciliation_publication_before_commit(self) -> None:
        old = """        await AppendTerminalProgressAsync(
            state,
            preparedRun.ExecutionContext,
            preparedRun.Status,"""
        new = """        _ = AgentDiagnostics.TryRecordRunAttemptSnapshotReconciliation(preparedRun.Status.ToString());
        await AppendTerminalProgressAsync(
            state,
            preparedRun.ExecutionContext,
            preparedRun.Status,"""
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / contract.MANAGER_PATH
            source = path.read_text(encoding="utf-8")
            self.assertEqual(1, source.count(old))
            source = source.replace(old, new)
            source = source.replace(
                """        _ = AgentDiagnostics.TryRecordRunAttemptSnapshotReconciliation(preparedRun.Status.ToString());
    }

    private async Task ScheduleDeveloperReceiptSigningRecoveryAsync""",
                """    }

    private async Task ScheduleDeveloperReceiptSigningRecoveryAsync""",
                1,
            )
            path.write_text(source, encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, "reconciliation commit before telemetry"):
                contract.validate(root)

    def test_rejects_hostile_persistence_test_removal(self) -> None:
        self.replace_and_reject(contract.TEST_PATH, "FrozenSucceededTarget_HostileRecoveryObserversCannotBlockTakeoverOrReplayOrchestrator", "ObserverCanBlockTakeover", "hostile-listener regression")

    def test_rejects_hostile_recovery_commit_test_removal(self) -> None:
        self.replace_and_reject(contract.TEST_PATH, "WorkspaceFinalizationFailure_HostileRecoveryObserverCannotBlockPersistedRecoverySnapshot", "ObserverCanBlockRecoverySnapshot", "hostile-listener regression")

    def test_rejects_hostile_reconciliation_test_removal(self) -> None:
        self.replace_and_reject(contract.TEST_PATH, "ExistingTerminalRunAttempt_HostileReconciliationObserverCannotBlockCommittedSnapshot", "ObserverCanBlockReconciliation", "hostile-listener regression")

    def test_rejects_unknown_status_test_removal(self) -> None:
        self.replace_and_reject(contract.OBSERVABILITY_TEST_PATH, '[InlineData("succeeded")]', '[InlineData("Succeeded")]', "allowlist regression")

    def test_rejects_nonparallel_collection_removal(self) -> None:
        self.replace_and_reject(contract.COLLECTION_PATH, "DisableParallelization = true", "DisableParallelization = false", "telemetry collection")

    def test_rejects_runbook_reference_removal(self) -> None:
        self.replace_and_reject(contract.RUNBOOK_PATH, "run-recovery-alert-policy.json", "recovery-policy.json", contract.RUNBOOK_PATH)

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.replace_and_reject(contract.WORKFLOWS[0], contract.COMMAND, 'python3 -c "print(\'skip\')"', "production-ci")

    def test_rejects_release_gate_removal(self) -> None:
        self.replace_and_reject(contract.WORKFLOWS[1], contract.COMMAND, 'python3 -c "print(\'skip\')"', "release-image")


if __name__ == "__main__":
    unittest.main()
