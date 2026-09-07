from __future__ import annotations

import copy
import datetime as dt
import hashlib
import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
TOOLS = REPOSITORY_ROOT / "tools/ci"
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))

import validate_kubernetes_workspace_csi_lifecycle_acceptance as validator
import run_kubernetes_workspace_csi_lifecycle_acceptance as runner


def uid(number: int) -> str:
    return f"00000000-0000-4000-8000-{number:012d}"


def expectations() -> validator.EvidenceExpectations:
    return validator.EvidenceExpectations(
        context="reviewed-csi-lifecycle",
        namespace_uid=uid(1),
        storage_class_uid=uid(2),
        csi_driver="csi.example.invalid",
        csi_driver_uid=uid(3),
        csi_fs_group_policy="File",
        source_node_name="storage-node-a.example.invalid",
        source_node_uid=uid(4),
        target_node_name="storage-node-b.example.invalid",
        target_node_uid=uid(5),
        probe_image="registry.example.invalid/coding-agent-csi-probe@sha256:" + ("a" * 64),
        change_id="chg-20260826-csi-lifecycle",
        attempt_id=uid(6),
        kubectl_sha256="b" * 64,
        api_server="https://kubernetes.example.invalid:6443",
        cluster_ca_sha256="c" * 64,
        client_version="v1.36.1",
        server_version="v1.36.1",
    )


def token(label: str, value: str) -> str:
    return validator.pseudonym(label, value)


def passed_document(expected: validator.EvidenceExpectations | None = None) -> dict[str, object]:
    expected = expected or expectations()
    source_attachment = token("volume-attachment-uid", uid(20))
    target_attachment = token("volume-attachment-uid", uid(21))
    canary = "d" * 64
    pvc_token = token("pvc-name", "csi-life-review")
    pv_token = token("pv-name", "pvc-review")
    handle_token = token("volume-handle", "opaque-volume-handle")
    start = dt.datetime(2026, 8, 26, 12, 0, 0, tzinfo=dt.timezone.utc)
    timeline = [
        {
            "phase": phase,
            "observedAtUtc": (start + dt.timedelta(seconds=index)).isoformat(
                timespec="milliseconds"
            ).replace("+00:00", "Z"),
        }
        for index, phase in enumerate(validator.CANONICAL_PHASES)
    ]
    return {
        "schema": validator.SCHEMA,
        "status": "passed",
        "recordedAtUtc": "2026-08-26T12:01:00.000Z",
        "expectationBinding": validator.expectation_binding(expected),
        "cluster": {
            "namespaceToken": token("namespace", validator.EXPECTED_NAMESPACE),
            "namespaceUidToken": token("namespace-uid", expected.namespace_uid),
            "clientVersion": expected.client_version,
            "serverVersion": expected.server_version,
            "identityVerified": True,
        },
        "authorization": {
            "subjectToken": token("acceptance-subject", validator.EXPECTED_SUBJECT),
            "credentialIdVerified": True,
            "leastPrivilegeVerified": True,
            "requiredChecks": len(validator.REQUIRED_PERMISSIONS),
            "forbiddenChecks": len(validator.FORBIDDEN_PERMISSIONS),
        },
        "storage": {
            "storageClassToken": token("storage-class", validator.WORKSPACE_STORAGE_CLASS_NAME),
            "storageClassUidToken": token("storage-class-uid", expected.storage_class_uid),
            "provisionerToken": token("csi-provisioner", expected.csi_driver),
            "csiDriverToken": token("csi-driver", expected.csi_driver),
            "csiDriverUidToken": token("csi-driver-uid", expected.csi_driver_uid),
            "attachRequired": True,
            "fsGroupPolicy": expected.csi_fs_group_policy,
            "volumeLifecycleModes": ["Persistent"],
            "pvcToken": pvc_token,
            "pvcUidToken": token("pvc-uid", uid(10)),
            "pvToken": pv_token,
            "pvUidToken": token("pv-uid", uid(11)),
            "volumeHandleToken": handle_token,
            "accessModes": ["ReadWriteOncePod"],
            "volumeMode": "Filesystem",
            "reclaimPolicy": "Retain",
            "capacityBytes": 1073741824,
            "bound": True,
        },
        "sourceWrite": {
            "podToken": token("pod-name", "source"),
            "podUidToken": token("pod-uid", uid(12)),
            "nodeToken": token("source-node-name", expected.source_node_name),
            "nodeUidToken": token("source-node-uid", expected.source_node_uid),
            "sourceAttachmentUidToken": source_attachment,
            "canarySha256": canary,
            "probeSchema": validator.PROBE_SCHEMA,
            "probeImage": expected.probe_image,
            "durability": "file-flush-and-directory-fsync",
            "running": True,
            "attached": True,
        },
        "rwopExclusivity": {
            "contenderPodToken": token("pod-name", "contender"),
            "contenderPodUidToken": token("pod-uid", uid(13)),
            "targetNodeToken": token("target-node-name", expected.target_node_name),
            "targetNodeUidToken": token("target-node-uid", expected.target_node_uid),
            "pendingSeconds": 30,
            "unschedulable": True,
            "sourceStillRunning": True,
            "sourceStillAttached": True,
            "noTargetAttachment": True,
        },
        "sourceDetach": {
            "sourcePodDeleted": True,
            "sourceDetached": True,
            "attachmentUidToken": source_attachment,
            "elapsedMilliseconds": 1250,
        },
        "targetRead": {
            "podToken": token("pod-name", "target"),
            "podUidToken": token("pod-uid", uid(14)),
            "nodeToken": token("target-node-name", expected.target_node_name),
            "nodeUidToken": token("target-node-uid", expected.target_node_uid),
            "targetAttachmentUidToken": target_attachment,
            "canarySha256": canary,
            "probeSchema": validator.PROBE_SCHEMA,
            "probeImage": expected.probe_image,
            "durability": "file-flush-and-directory-fsync",
            "running": True,
            "targetAttached": True,
        },
        "targetDetach": {
            "targetPodDeleted": True,
            "targetDetached": True,
            "attachmentUidToken": target_attachment,
            "elapsedMilliseconds": 1300,
        },
        "custody": {
            "pvcRetainedForCustody": True,
            "pvcStillBound": True,
            "manualCleanupRequired": True,
            "pvcToken": pvc_token,
            "pvToken": pv_token,
            "volumeHandleToken": handle_token,
            "cleanupCustodyToken": token("cleanup-custody", "reviewed"),
        },
        "timeline": timeline,
        "limitations": list(validator.LIMITATIONS),
    }


class LifecycleEvidenceValidatorTests(unittest.TestCase):
    def test_valid_passed_evidence_and_sidecar(self) -> None:
        expected = expectations()
        document = passed_document(expected)
        validator.validate_passed_document(document, expected)
        with tempfile.TemporaryDirectory() as raw:
            directory = Path(raw)
            content = (json.dumps(document, indent=2, sort_keys=True) + "\n").encode("utf-8")
            (directory / validator.EVIDENCE_NAME).write_bytes(content)
            (directory / validator.SIDECAR_NAME).write_bytes(
                f"{hashlib.sha256(content).hexdigest()}  {validator.EVIDENCE_NAME}\n".encode("ascii")
            )
            self.assertEqual(
                "passed",
                validator.validate_evidence_directory(directory, expected, require_passed=True)["status"],
            )

    def test_same_attachment_uid_fails_closed(self) -> None:
        expected = expectations()
        document = passed_document(expected)
        document["targetRead"]["targetAttachmentUidToken"] = document["sourceWrite"]["sourceAttachmentUidToken"]
        document["targetDetach"]["attachmentUidToken"] = document["sourceWrite"]["sourceAttachmentUidToken"]
        with self.assertRaisesRegex(validator.ContractError, "distinct VolumeAttachment"):
            validator.validate_passed_document(document, expected)

    def test_canary_storage_class_driver_and_node_drift_fail_closed(self) -> None:
        expected = expectations()
        mutations = [
            ("canary", lambda d: d["targetRead"].__setitem__("canarySha256", "e" * 64)),
            ("storage class", lambda d: d["storage"].__setitem__("storageClassUidToken", token("x", uid(2)))),
            ("CSI driver", lambda d: d["storage"].__setitem__("csiDriverUidToken", token("x", uid(3)))),
            ("node", lambda d: d["targetRead"].__setitem__("nodeUidToken", token("x", uid(5)))),
        ]
        for name, mutate in mutations:
            with self.subTest(name=name):
                document = passed_document(expected)
                mutate(document)
                with self.assertRaises(validator.ContractError):
                    validator.validate_passed_document(document, expected)

    def test_raw_identity_and_forbidden_field_names_are_rejected(self) -> None:
        expected = expectations()
        document = passed_document(expected)
        document["custody"]["cleanupCustodyToken"] = expected.target_node_name
        with self.assertRaisesRegex(validator.ContractError, "protected raw input"):
            validator.validate_no_raw_inputs(document, expected)
        document = passed_document(expected)
        document["custody"]["volumeHandle"] = "raw-handle"
        with self.assertRaisesRegex(validator.ContractError, "forbidden raw field"):
            validator.validate_no_raw_inputs(document, expected)

    def test_reordered_timeline_and_duplicate_json_key_are_rejected(self) -> None:
        expected = expectations()
        document = passed_document(expected)
        document["timeline"][2], document["timeline"][3] = document["timeline"][3], document["timeline"][2]
        with self.assertRaisesRegex(validator.ContractError, "reordered"):
            validator.validate_passed_document(document, expected)
        with self.assertRaisesRegex(ValueError, "duplicate JSON property"):
            validator.strict_json_bytes(b'{"status":"passed","status":"failed"}')

    def test_failure_custody_distinguishes_pre_create_and_retained_pvc(self) -> None:
        expected = expectations()
        state = runner.resource_names(expected.attempt_id)
        before = runner.failed_document(expected, state, "preflight-failed")
        self.assertFalse(before["custody"]["manualCleanupRequired"])
        validator.validate_failure_document(before, expected)
        state.pvc_created = True
        after = runner.failed_document(expected, state, "probe-failed")
        self.assertTrue(after["custody"]["pvcRetainedForCustody"])
        validator.validate_failure_document(after, expected)
        after["custody"]["manualCleanupRequired"] = False
        with self.assertRaisesRegex(validator.ContractError, "must agree"):
            validator.validate_failure_document(after, expected)


class LifecycleRunnerContractTests(unittest.TestCase):
    def test_parser_requires_all_protected_inputs_and_custody_ack(self) -> None:
        required = {action.dest for action in runner.parser()._actions if action.required}
        self.assertTrue({
            "expected_workspace_storage_class_uid",
            "expected_csi_driver_uid",
            "expected_source_node_uid",
            "expected_target_node_uid",
            "acknowledge_retained_volume_custody",
        }.issubset(required))

    def test_pvc_and_probe_manifests_are_exactly_restricted(self) -> None:
        expected = expectations()
        pvc = runner.build_pvc_manifest("probe-pvc", expected.attempt_id)
        self.assertEqual(["ReadWriteOncePod"], pvc["spec"]["accessModes"])
        self.assertEqual("Filesystem", pvc["spec"]["volumeMode"])
        self.assertEqual("1Gi", pvc["spec"]["resources"]["requests"]["storage"])
        pod = runner.build_probe_pod_manifest(
            "probe-source", "probe-pvc", expected.source_node_name,
            expected.probe_image, expected.attempt_id, "write",
        )
        self.assertFalse(pod["spec"]["automountServiceAccountToken"])
        container = pod["spec"]["containers"][0]
        self.assertTrue(container["securityContext"]["readOnlyRootFilesystem"])
        self.assertEqual(["ALL"], container["securityContext"]["capabilities"]["drop"])
        self.assertEqual(expected.probe_image, container["image"])
        self.assertEqual("metadata.name", pod["spec"]["affinity"]["nodeAffinity"][
            "requiredDuringSchedulingIgnoredDuringExecution"
        ]["nodeSelectorTerms"][0]["matchFields"][0]["key"])

    def test_probe_result_is_strict_and_binds_attempt_digest(self) -> None:
        expected = expectations()
        result = {
            "schema": validator.PROBE_SCHEMA,
            "mode": "write",
            "attemptId": expected.attempt_id,
            "canarySha256": "d" * 64,
            "canaryBytes": 32,
            "durability": "file-flush-and-directory-fsync",
        }
        content = (json.dumps(result, separators=(",", ":")) + "\n").encode()
        self.assertEqual("d" * 64, runner.parse_probe_result(content, "write", expected.attempt_id)["canarySha256"])
        changed = content.replace(expected.attempt_id.encode(), uid(99).encode())
        with self.assertRaisesRegex(runner.AcceptanceError, "attempt identity"):
            runner.parse_probe_result(changed, "write", expected.attempt_id)

    def test_runtime_image_digest_is_normalized_and_compared_exactly(self) -> None:
        digest = "sha256:" + ("a" * 64)
        self.assertEqual(digest, runner.runtime_image_digest(f"containerd://{digest}", "probe-image"))
        self.assertEqual(
            digest,
            runner.runtime_image_digest(f"docker-pullable://registry.example.invalid/probe@{digest}", "probe-image"),
        )
        for invalid in (
            f"containerd://{digest}suffix",
            f"prefix-{digest}",
            f"docker-pullable://registry.example.invalid/probe@{digest} extra",
            "registry.example.invalid/probe:latest",
        ):
            with self.subTest(invalid=invalid):
                with self.assertRaises(runner.AcceptanceError):
                    runner.runtime_image_digest(invalid, "probe-image")

    def test_runner_does_not_treat_kubectl_errors_as_not_found_or_match_exception_text(self) -> None:
        text = (TOOLS / "run_kubernetes_workspace_csi_lifecycle_acceptance.py").read_text(encoding="utf-8")
        self.assertIn('"--ignore-not-found=true", "--output=json"', text)
        self.assertNotIn('allowed_return_codes=frozenset({0, 1})', text)
        self.assertNotIn('if str(error) in {', text)
        self.assertIn("observe_attached_volume", text)

    def test_source_detach_precedes_target_create_in_orchestrator(self) -> None:
        text = (TOOLS / "run_kubernetes_workspace_csi_lifecycle_acceptance.py").read_text(encoding="utf-8")
        source_detach = text.index('timeline.record("source-detached")')
        target_create = text.index('name=state.target_pod_name', source_detach)
        self.assertLess(source_detach, target_create)
        self.assertIn("attachment-uid-reuse", text)
        self.assertIn("canary-drift", text)
        self.assertIn("pvcRetainedForCustody", text)

    def test_rbac_has_required_access_and_no_secret_exec_or_control_mutation(self) -> None:
        text = (REPOSITORY_ROOT / "deploy/kubernetes/operations/workspace-csi-lifecycle-acceptance-rbac.yaml").read_text(encoding="utf-8")
        self.assertIn('resources: ["persistentvolumes"]', text)
        self.assertIn('resources: ["volumeattachments"]', text)
        self.assertIn('resources: ["pods", "persistentvolumeclaims"]', text)
        for forbidden in ('resources: ["secrets"]', 'verbs: ["patch", "update"]', 'resources: ["pods/exec"]'):
            self.assertNotIn(forbidden, text)


if __name__ == "__main__":
    unittest.main()
