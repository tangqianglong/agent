#!/usr/bin/env python3
from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_namespace_resource_governance_policy.py"
spec = importlib.util.spec_from_file_location("namespace_resource_governance_contract", VALIDATOR_PATH)
assert spec is not None and spec.loader is not None
contract = importlib.util.module_from_spec(spec)
spec.loader.exec_module(contract)


class NamespaceResourceGovernancePolicyContractTests(unittest.TestCase):
    files = (
        "deploy/kubernetes/namespace-resource-governance-policy.json",
        "deploy/kubernetes/namespace-resource-governance.yaml",
        "deploy/kubernetes/kustomization.yaml",
        "deploy/kubernetes/api-deployment.yaml",
        "deploy/kubernetes/worker-deployment.yaml",
        "deploy/kubernetes/sql-migration-job.yaml",
        "deploy/kubernetes/persistent-volume-claims.yaml",
        "deploy/kubernetes/services.yaml",
        "README.md",
        "docs/production-deployment.md",
        "docs/operations-runbook.md",
        "docs/production-agent-reference-review.md",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
    )

    def create_fixture(self, root: Path) -> None:
        for relative in self.files:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)

    def validate_mutation(self, mutation, expected: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, expected):
                contract.validate(root)

    @staticmethod
    def mutate_policy(root: Path, mutation) -> None:
        path = root / contract.POLICY_PATH
        policy = json.loads(path.read_text(encoding="utf-8"))
        mutation(policy)
        path.write_text(json.dumps(policy, indent=2) + "\n", encoding="utf-8")

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(f"expected one occurrence of {old!r} in {relative}; found {text.count(old)}")
        path.write_text(text.replace(old, new, 1), encoding="utf-8")

    def test_repository_contract_passes(self) -> None:
        contract.validate(REPOSITORY_ROOT)

    def test_rejects_schema_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p.update(schema="coding-agent-kubernetes-namespace-resource-governance-policy/v2")),
            "policy schema",
        )

    def test_rejects_pod_quota_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["resourceQuota"]["hard"].update({"count/pods": "7"})),
            "resource quota hard",
        )

    def test_rejects_nodeport_quota_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["resourceQuota"]["hard"].update({"services.nodeports": "1"})),
            "resource quota hard",
        )

    def test_rejects_container_ratio_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["limitRange"]["limits"][0]["maxLimitRequestRatio"].update(cpu="32")),
            "limit range limits",
        )

    def test_rejects_headroom_reduction(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["capacityModel"].update(minimumAggregateHeadroomPercent=0)),
            "capacity minimum headroom",
        )

    def test_rejects_live_acceptance_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["liveAcceptance"].update(required=False)),
            "live acceptance required",
        )

    def test_rejects_repository_evidence_promoted_to_acceptance(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["liveAcceptance"].update(syntheticOrRepositoryEvidenceIsProductionAcceptance=True)),
            "repository evidence authority",
        )

    def test_rejects_missing_quota_exhaustion_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredScenarios"].remove("quota-exhaustion-denies-new-object-without-quota-bypass")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live scenarios")

    def test_rejects_manifest_quota_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.MANIFEST_PATH, '    count/pods: "8"\n', '    count/pods: "9"\n'),
            "namespace resource governance manifest",
        )

    def test_rejects_manifest_default_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.MANIFEST_PATH, "      defaultRequest:\n", "      removedDefaultRequest:\n"),
            "namespace resource governance manifest",
        )

    def test_rejects_kustomization_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.KUSTOMIZATION_PATH, "  - namespace-resource-governance.yaml\n", ""),
            "kustomization",
        )

    def test_rejects_api_explicit_request_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, "deploy/kubernetes/api-deployment.yaml",
                "              ephemeral-storage: 512Mi\n            limits:\n",
                "            limits:\n",
            ),
            "resources.requests keys",
        )

    def test_rejects_worker_container_limit_above_boundary(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, "deploy/kubernetes/worker-deployment.yaml", '              cpu: "4"\n              memory: 8Gi\n', '              cpu: "5"\n              memory: 8Gi\n'),
            "exceeds LimitRange max",
        )

    def test_rejects_migration_limit_request_ratio_above_boundary(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, "deploy/kubernetes/sql-migration-job.yaml", "              cpu: 500m\n              memory: 1Gi\n", "              cpu: 2\n              memory: 1Gi\n"),
            "limit/request ratio exceeds",
        )

    def test_rejects_workspace_claim_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.PVC_PATH, "      storage: 200Gi\n", "      storage: 201Gi\n"),
            "workspace PVC",
        )

    def test_rejects_nodeport_service(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.SERVICES_PATH,
                "    coding-agent.openai.com/process-role: api-only\nspec:\n  type: ClusterIP\n",
                "    coding-agent.openai.com/process-role: api-only\nspec:\n  type: NodePort\n",
            ),
            "must not create a NodePort",
        )

    def test_rejects_runbook_contract_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.RUNBOOK_PATH, "## 56 Namespace resource quota and limit response", "## 56 removed quota response"),
            "docs/operations-runbook.md",
        )

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.WORKFLOWS[0], contract.VALIDATOR_COMMAND, "python3 -c \"print('skip namespace governance')\""),
            "workflow .github/workflows/production-ci.yml",
        )

    def test_rejects_release_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.WORKFLOWS[1], contract.VALIDATOR_COMMAND, "python3 -c \"print('skip namespace governance')\""),
            "workflow .github/workflows/release-image.yml",
        )


if __name__ == "__main__":
    unittest.main()
