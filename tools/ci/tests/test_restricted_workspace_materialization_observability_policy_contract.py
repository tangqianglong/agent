from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = ROOT / "tools/ci/validate_restricted_workspace_materialization_observability_policy.py"
SPEC = importlib.util.spec_from_file_location("materialization_observability_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)


class RestrictedWorkspaceMaterializationObservabilityPolicyContractTests(unittest.TestCase):
    required_paths = (
        contract.POLICY_PATH,
        contract.DIAGNOSTICS_PATH,
        contract.MANAGER_PATH,
        contract.UNIT_TEST_PATH,
        contract.HISTOGRAM_TEST_PATH,
        contract.INTEGRATION_TEST_PATH,
        contract.OBSERVABILITY_README_PATH,
        contract.ROOT_README_PATH,
        contract.RUNBOOK_PATH,
        contract.DEPLOYMENT_PATH,
        contract.REFERENCE_REVIEW_PATH,
        contract.COMPARISON_PATH,
        *contract.WORKFLOWS,
    )

    def fixture(self, root: Path) -> None:
        for relative in self.required_paths:
            source = ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, destination)

    def mutate_policy(self, mutation) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / contract.POLICY_PATH
            policy = json.loads(path.read_text(encoding="utf-8"))
            mutation(policy)
            path.write_text(json.dumps(policy, indent=2) + "\n", encoding="utf-8", newline="\n")
            with self.assertRaises(ValueError):
                contract.validate(root)

    def replace_and_reject(self, relative: str, old: str, new: str, message: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / relative
            source = path.read_text(encoding="utf-8")
            self.assertEqual(1, source.count(old), f"fixture fragment count for {relative}")
            path.write_text(source.replace(old, new), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    def test_repository_contract(self) -> None:
        contract.validate(ROOT)

    def test_rejects_duplicate_json_member(self) -> None:
        self.replace_and_reject(
            contract.POLICY_PATH,
            '  "policyId": "restricted-workspace-materialization",',
            '  "policyId": "restricted-workspace-materialization",\n  "policyId": "shadow",',
            "duplicate JSON member",
        )

    def test_rejects_api_process_role(self) -> None:
        self.mutate_policy(lambda policy: policy["scope"].update(processRoles=["Api", "Worker"]))

    def test_rejects_mode_allowlist_expansion(self) -> None:
        self.mutate_policy(lambda policy: policy["dimensionAllowlist"]["mode"].append("git"))

    def test_rejects_outcome_reason_cross_product(self) -> None:
        self.mutate_policy(
            lambda policy: policy["dimensionAllowlist"]["outcomeReason"][0]["reasons"].append("unexpected")
        )

    def test_rejects_forbidden_metric_attribute(self) -> None:
        self.mutate_policy(lambda policy: policy["instruments"][0]["allowedAttributes"].append("workspace_id"))

    def test_rejects_histogram_boundary_coarsening(self) -> None:
        self.mutate_policy(lambda policy: policy["instruments"][4]["histogramBucketBoundaries"].remove(512000000))

    def test_rejects_terminal_limit_boundary_removal(self) -> None:
        self.mutate_policy(lambda policy: policy["instruments"][2]["histogramBucketBoundaries"].pop())

    def test_rejects_operational_failure_alert_demotion(self) -> None:
        self.mutate_policy(lambda policy: policy["alerts"][0].update(severity="warning"))

    def test_rejects_resource_shape_alert_removal(self) -> None:
        self.mutate_policy(lambda policy: policy["alerts"].pop())

    def test_rejects_missing_telemetry_as_healthy(self) -> None:
        self.mutate_policy(lambda policy: policy["pipeline"].update(silenceDisposition="healthy"))

    def test_rejects_diagnostics_allowlist_drift(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'mode is not ("legacy" or "durable")',
            'mode is not ("legacy" or "durable" or "git")',
            "stable materialization tuple allowlist",
        )

    def test_rejects_failure_isolation_comment_removal(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            "Workspace cleanup, durable custody, and the original failure remain authoritative.",
            "Telemetry is authoritative.",
            "failure-isolated materialization diagnostics",
        )

    def test_rejects_hostile_listener_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.UNIT_TEST_PATH,
            "CreateIsolatedWorkspace_HostileMetricListenerCannotReplaceFailureOrCleanup",
            "HostileMetricListenerCanReplaceFailure",
            "workspace materialization regression tests",
        )

    def test_rejects_histogram_advice_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.HISTOGRAM_TEST_PATH,
            "HistogramBuckets_AreStrictlyIncreasingAndCoverConfiguredProductionLimits",
            "HistogramBucketsAreOptional",
            "workspace histogram regression tests",
        )

    def test_rejects_configured_sdk_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.INTEGRATION_TEST_PATH,
            "WorkspaceMaterializationHistogramAdvice_IsAppliedByConfiguredSdk",
            "WorkspaceMaterializationAdviceIsMetadataOnly",
            "configured SDK histogram regression",
        )

    def test_rejects_runbook_policy_reference_removal(self) -> None:
        self.replace_and_reject(
            contract.RUNBOOK_PATH,
            "restricted-workspace-materialization-alert-policy.json",
            "materialization-policy.json",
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
