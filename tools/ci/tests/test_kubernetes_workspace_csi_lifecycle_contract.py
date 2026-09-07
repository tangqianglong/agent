from __future__ import annotations

import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
RUNNER = REPOSITORY_ROOT / "tools/ci/run_kubernetes_workspace_csi_lifecycle_acceptance.py"
VALIDATOR = REPOSITORY_ROOT / "tools/ci/validate_kubernetes_workspace_csi_lifecycle_acceptance.py"
RBAC = REPOSITORY_ROOT / "deploy/kubernetes/operations/workspace-csi-lifecycle-acceptance-rbac.yaml"
PROBE_PROJECT = REPOSITORY_ROOT / "tools/CodingAgent.CsiProbe/CodingAgent.CsiProbe.csproj"
PROBE_DOCKERFILE = REPOSITORY_ROOT / "Dockerfile.csi-probe"


class KubernetesWorkspaceCsiLifecycleContractTests(unittest.TestCase):
    def test_lifecycle_runner_exists_and_requires_protected_storage_and_node_identity(self) -> None:
        text = RUNNER.read_text(encoding="utf-8")
        for token in (
            "--expected-workspace-storage-class-uid",
            "--expected-csi-driver-uid",
            "--expected-source-node-uid",
            "--expected-target-node-uid",
            "source-node-uid-mismatch",
            "target-node-uid-mismatch",
        ):
            self.assertIn(token, text)

    def test_lifecycle_evidence_validator_binds_cross_node_detach_and_reattach(self) -> None:
        text = VALIDATOR.read_text(encoding="utf-8")
        for token in (
            "coding-agent-kubernetes-workspace-csi-lifecycle/v1",
            "sourceAttachmentUidToken",
            "targetAttachmentUidToken",
            "sourceDetached",
            "targetAttached",
            "canarySha256",
            "pvcRetainedForCustody",
        ):
            self.assertIn(token, text)

    def test_lifecycle_identity_is_separate_and_cannot_mutate_cluster_control_objects(self) -> None:
        text = RBAC.read_text(encoding="utf-8")
        self.assertIn("coding-agent-workspace-csi-lifecycle-acceptance", text)
        self.assertIn('resources: ["pods", "persistentvolumeclaims"]', text)
        self.assertIn('resources: ["storageclasses"]', text)
        self.assertIn('resources: ["csidrivers"]', text)
        self.assertNotIn('resources: ["secrets"]', text)
        self.assertNotIn('verbs: ["patch", "update"]', text)
        self.assertNotIn('verbs: ["delete", "patch"]', text)

    def test_dedicated_probe_is_digest_pinned_nonroot_and_has_durable_canary_protocol(self) -> None:
        project = PROBE_PROJECT.read_text(encoding="utf-8")
        dockerfile = PROBE_DOCKERFILE.read_text(encoding="utf-8")
        self.assertIn("net10.0", project)
        self.assertIn("Flush(flushToDisk: true)", (REPOSITORY_ROOT / "tools/CodingAgent.CsiProbe/CsiProbeCommand.cs").read_text(encoding="utf-8"))
        self.assertIn("@sha256:", dockerfile)
        self.assertIn("USER 1654:1654", dockerfile)
        self.assertIn("readOnlyRootFilesystem", RUNNER.read_text(encoding="utf-8"))

    def test_production_docs_require_live_lifecycle_gate_without_claiming_node_failure(self) -> None:
        for relative in (
            "README.md",
            "docs/production-deployment.md",
            "docs/operations-runbook.md",
            "docs/production-agent-reference-review.md",
            "docs/github-agent-comparison.md",
        ):
            text = (REPOSITORY_ROOT / relative).read_text(encoding="utf-8")
            self.assertIn("workspace CSI lifecycle acceptance", text, relative)
            self.assertIn("non-graceful node failure", text, relative)


if __name__ == "__main__":
    unittest.main()
