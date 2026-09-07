from __future__ import annotations

import copy
import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path
from typing import Callable

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_namespace_resource_governance_alert_policy.py"
SPEC = importlib.util.spec_from_file_location("namespace_resource_governance_alert_contract", VALIDATOR_PATH)
assert SPEC and SPEC.loader
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)

REQUIRED_FILES = (
    contract.POLICY_PATH,
    contract.GOVERNANCE_POLICY_PATH,
    contract.OBSERVABILITY_README_PATH,
    contract.README_PATH,
    contract.DEPLOYMENT_DOC_PATH,
    contract.RUNBOOK_PATH,
    contract.REFERENCE_PATH,
    *contract.WORKFLOWS,
)


class NamespaceResourceGovernanceAlertPolicyContractTests(unittest.TestCase):
    def make_root(self) -> tuple[tempfile.TemporaryDirectory[str], Path]:
        temporary = tempfile.TemporaryDirectory()
        root = Path(temporary.name)
        for relative in REQUIRED_FILES:
            source = REPOSITORY_ROOT / relative
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, target)
        return temporary, root

    @staticmethod
    def write_json(path: Path, value: dict) -> None:
        path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n")

    def mutate_policy(self, root: Path, mutation: Callable[[dict], None]) -> None:
        path = root / contract.POLICY_PATH
        value = json.loads(path.read_text(encoding="utf-8"))
        mutation(value)
        self.write_json(path, value)

    def mutate_governance(self, root: Path, mutation: Callable[[dict], None]) -> None:
        path = root / contract.GOVERNANCE_POLICY_PATH
        value = json.loads(path.read_text(encoding="utf-8"))
        mutation(value)
        self.write_json(path, value)

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(f"expected exactly one {old!r} in {relative}; observed {text.count(old)}")
        path.write_text(text.replace(old, new, 1), encoding="utf-8", newline="\n")

    def validate_mutation(self, mutate: Callable[[Path], None], expected: str) -> None:
        temporary, root = self.make_root()
        with temporary:
            mutate(root)
            with self.assertRaisesRegex(ValueError, expected):
                contract.validate(root)

    @staticmethod
    def alert(policy: dict, alert_id: str) -> dict:
        return next(alert for alert in policy["alerts"] if alert["id"] == alert_id)

    def test_current_repository_passes(self) -> None:
        contract.validate(REPOSITORY_ROOT)

    def test_rejects_extra_top_level_key(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p.update(prometheusRule={})), "policy keys")

    def test_rejects_source_metric_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["scope"].update(sourceMetric="resource_quota")), "source metric")

    def test_rejects_metric_label_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["scope"]["requiredMetricLabels"].remove("type")), "source metric labels")

    def test_rejects_duplicate_series_reduction_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["pipeline"].update(duplicateSeriesReduction="sum")), "pipeline")

    def test_rejects_telemetry_silence_extension(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["pipeline"].update(maximumTelemetrySilenceSeconds=600)), "pipeline")

    def test_rejects_alert_engine_self_monitoring_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["pipeline"].update(alertEngineSelfMonitoringRequired=False)), "pipeline")

    def test_rejects_forbidden_label_allowlisting(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["labelPolicy"]["allowedAlertLabels"].append("pod")), "allowed alert labels")

    def test_rejects_canonical_hard_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["canonicalHard"].update({"count/pods": "9"})), "canonical hard quota")

    def test_rejects_governance_policy_divergence(self) -> None:
        self.validate_mutation(lambda root: self.mutate_governance(root, lambda p: p["resourceQuota"]["hard"].update({"count/pods": "9"})), "alert canonical hard quota")

    def test_rejects_eligible_resource_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["ratioMonitoring"]["eligibleResources"].remove("count/pods")), "ratio eligible resources")

    def test_rejects_warning_threshold_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["ratioMonitoring"].update(warningRatio=0.85)), "warning threshold/window")

    def test_rejects_critical_threshold_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["ratioMonitoring"].update(criticalRatio=0.95)), "critical threshold/window")

    def test_rejects_full_window_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["ratioMonitoring"].update(fullyUsedForSeconds=600)), "full threshold/window")

    def test_rejects_severity_suppression_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["ratioMonitoring"].update(higherSeveritySuppressesLower=False)), "severity suppression")

    def test_rejects_protected_state_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["protectedState"]["expectedUsed"].update({"services.nodeports": "1"})), "protected expected used values")

    def test_rejects_missing_fully_used_alert(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["alerts"].pop(2)), "alert ids")

    def test_rejects_warning_alert_threshold_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "namespace-quota-sustained-warning")["threshold"] = 0.7
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "sustained-warning threshold")

    def test_rejects_stale_alert_window_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "namespace-quota-telemetry-stale-critical")["forSeconds"] = 600
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "telemetry-stale-critical window")

    def test_rejects_backend_rule_in_repository_base(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["adapterEvidence"].update(repositoryBaseContainsBackendSpecificRules=True)), "repository backend rule boundary")

    def test_rejects_live_adapter_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["adapterEvidence"].update(liveBackendAdapterRequired=False)), "live backend adapter requirement")

    def test_rejects_synthetic_silence_fault_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["adapterEvidence"]["requiredSyntheticFaults"].remove("used-series-silence")), "adapter synthetic faults")

    def test_rejects_auto_mutation_boundary_removal(self) -> None:
        def mutation(policy: dict) -> None:
            policy["interpretationConstraints"] = [value for value in policy["interpretationConstraints"] if "must never delete" not in value]
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "must never delete")

    def test_rejects_observability_readme_contract_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, contract.OBSERVABILITY_README_PATH, "Namespace ResourceQuota saturation and drift alert policy", "Quota notes"), "observability README")

    def test_rejects_runbook_auto_mutation_warning_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, contract.RUNBOOK_PATH, "绝不能自动删除、patch 或抬高 ResourceQuota/LimitRange", "may change quota"), "operations runbook")

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, contract.WORKFLOWS[0], contract.VALIDATOR_COMMAND, "python3 -c \"print('skip quota alerts')\""), "workflow .github/workflows/production-ci.yml")

    def test_rejects_release_gate_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, contract.WORKFLOWS[1], contract.VALIDATOR_COMMAND, "python3 -c \"print('skip quota alerts')\""), "workflow .github/workflows/release-image.yml")


if __name__ == "__main__":
    unittest.main()
