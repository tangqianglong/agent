from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_job_submission_observability_policy.py"
SPEC = importlib.util.spec_from_file_location("job_submission_observability", VALIDATOR)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)


class JobSubmissionObservabilityPolicyTests(unittest.TestCase):
    files = (
        contract.POLICY_PATH,
        contract.DIAGNOSTICS_PATH,
        contract.MANAGER_PATH,
        contract.TEST_PATH,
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
            json.dumps(value, indent=2) + "\n", encoding="utf-8", newline="\n"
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
            self.assertEqual(1, source.count(old))
            path.write_text(source.replace(old, new), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    def test_repository_contract(self) -> None:
        contract.validate(ROOT)

    def test_rejects_worker_role_removal(self) -> None:
        self.reject_policy(lambda p: p["scope"].update(processRoles=["Api"]), "scope")

    def test_rejects_storage_allowlist_drift(self) -> None:
        self.reject_policy(lambda p: p["storageAllowlist"].append("sql"), "storage allowlist")

    def test_rejects_forbidden_jobs_created_attribute(self) -> None:
        self.reject_policy(lambda p: p["instruments"][0]["allowedAttributes"].append("job_id"), "contract")

    def test_rejects_local_admission_attribute(self) -> None:
        self.reject_policy(lambda p: p["instruments"][1]["allowedAttributes"].append("reason"), "contract")

    def test_rejects_local_admission_unit_drift(self) -> None:
        self.reject_policy(lambda p: p["instruments"][1].update(unit="{rejection}"), "contract")

    def test_rejects_missing_telemetry_as_healthy(self) -> None:
        self.reject_policy(lambda p: p["pipeline"].update(silenceDisposition="healthy"), "pipeline")

    def test_rejects_critical_alert_demotion(self) -> None:
        self.reject_policy(lambda p: p["alerts"][0].update(severity="warning"), "local submission admission alert")

    def test_rejects_public_jobs_created_counter(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            "private static readonly Counter<long> JobsCreated",
            "public static readonly Counter<long> JobsCreated",
            "failure-isolated job-submission diagnostics",
        )

    def test_rejects_public_local_admission_counter(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            "private static readonly Counter<long> JobLocalAdmissionUnavailable",
            "public static readonly Counter<long> JobLocalAdmissionUnavailable",
            "failure-isolated job-submission diagnostics",
        )

    def test_rejects_runtime_local_admission_unit_drift(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'JobLocalAdmissionUnavailableMetricName,\n            "{submission}"',
            'JobLocalAdmissionUnavailableMetricName,\n            "{rejection}"',
            "failure-isolated job-submission diagnostics",
        )

    def test_rejects_storage_validation_removal(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'if (storage is not ("durable" or "local"))',
            'if (string.IsNullOrEmpty(storage))',
            "wrapper validation and containment",
        )

    def test_rejects_manager_direct_publication(self) -> None:
        self.replace_and_reject(
            contract.MANAGER_PATH,
            'AgentDiagnostics.TryRecordJobCreated("local")',
            "AgentDiagnostics.JobsCreated.Add(1)",
            "manager bypasses",
        )

    def test_rejects_atomic_publication_before_queue_signal(self) -> None:
        self.replace_and_reject(
            contract.MANAGER_PATH,
            "if (!_usesDurableLeases)\n                    _queue.Enqueue(job.JobId);\n\n                _ = AgentDiagnostics.TryRecordJobCreated(",
            "_ = AgentDiagnostics.TryRecordJobCreated(\n                    _usesDurableLeases ? \"durable\" : \"local\");\n\n                if (!_usesDurableLeases)\n                    _queue.Enqueue(job.JobId);\n\n                // publication moved before the queue signal\n                ",
            "atomic jobs-created telemetry",
        )

    def test_rejects_hostile_durable_test_removal(self) -> None:
        self.replace_and_reject(
            contract.TEST_PATH,
            "DurableCommittedCreate_HostileObserverCannotReplaceSuccessOrLoseProjection",
            "DurableCommittedCreate_ObserverCanReplaceSuccess",
            "hostile-listener regression",
        )

    def test_rejects_local_queue_signal_assertion_removal(self) -> None:
        self.replace_and_reject(
            contract.TEST_PATH,
            "Assert.True(LocalQueueContains(manager, created.Job.JobId));",
            "Assert.False(LocalQueueContains(manager, created.Job.JobId));",
            "local committed-create regression",
        )

    def test_rejects_local_admission_assertion_removal(self) -> None:
        self.replace_and_reject(
            contract.TEST_PATH,
            "Assert.Equal(0, GetAdmissionSlots(manager).CurrentCount);",
            "Assert.Equal(1, GetAdmissionSlots(manager).CurrentCount);",
            "local committed-create regression",
        )

    def test_rejects_divergence_no_orphan_assertion_removal(self) -> None:
        self.replace_and_reject(
            contract.TEST_PATH,
            "Assert.Empty(await store.LoadAsync(CancellationToken.None));",
            "Assert.Single(await store.LoadAsync(CancellationToken.None));",
            "local admission divergence regression",
        )

    def test_rejects_unknown_storage_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.TEST_PATH,
            '[InlineData("LOCAL")]',
            '[InlineData("local")]',
            "hostile-listener regression",
        )

    def test_rejects_nonparallel_collection_removal(self) -> None:
        self.replace_and_reject(
            contract.COLLECTION_PATH,
            "DisableParallelization = true",
            "DisableParallelization = false",
            "telemetry collection",
        )

    def test_rejects_runbook_reference_removal(self) -> None:
        self.replace_and_reject(
            contract.RUNBOOK_PATH,
            "job-submission-alert-policy.json",
            "job-submission-policy.json",
            contract.RUNBOOK_PATH,
        )

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.replace_and_reject(
            contract.WORKFLOWS[0],
            contract.COMMAND,
            'python3 -c "print(\'skip\')"',
            "production-ci",
        )

    def test_rejects_release_gate_removal(self) -> None:
        self.replace_and_reject(
            contract.WORKFLOWS[1],
            contract.COMMAND,
            'python3 -c "print(\'skip\')"',
            "release-image",
        )


if __name__ == "__main__":
    unittest.main()
