from __future__ import annotations

import base64
import copy
import importlib.util
import json
import os
import sys
import tempfile
import unittest
from argparse import Namespace
from pathlib import Path
from unittest import mock


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
TOOLS_DIRECTORY = REPOSITORY_ROOT / "tools/ci"
if str(TOOLS_DIRECTORY) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIRECTORY))

RUNNER_PATH = TOOLS_DIRECTORY / "run_kubernetes_target_acceptance.py"
LIFECYCLE_PATH = TOOLS_DIRECTORY / "manage_kubernetes_target_acceptance_identity.py"

RUNNER_SPEC = importlib.util.spec_from_file_location("run_kubernetes_target_acceptance", RUNNER_PATH)
assert RUNNER_SPEC is not None and RUNNER_SPEC.loader is not None
runner = importlib.util.module_from_spec(RUNNER_SPEC)
sys.modules[RUNNER_SPEC.name] = runner
RUNNER_SPEC.loader.exec_module(runner)

LIFECYCLE_SPEC = importlib.util.spec_from_file_location(
    "manage_kubernetes_target_acceptance_identity", LIFECYCLE_PATH,
)
assert LIFECYCLE_SPEC is not None and LIFECYCLE_SPEC.loader is not None
lifecycle = importlib.util.module_from_spec(LIFECYCLE_SPEC)
sys.modules[LIFECYCLE_SPEC.name] = lifecycle
LIFECYCLE_SPEC.loader.exec_module(lifecycle)


def object_uid(number: int) -> str:
    return f"00000000-0000-4000-8000-{number:012d}"


def rendered_items() -> list[dict[str, object]]:
    common_subject = [{
        "kind": "ServiceAccount",
        "name": lifecycle.SERVICE_ACCOUNT,
        "namespace": lifecycle.NAMESPACE,
    }]
    return [
        {
            "apiVersion": "v1",
            "kind": "ServiceAccount",
            "metadata": {
                "name": lifecycle.SERVICE_ACCOUNT,
                "namespace": lifecycle.NAMESPACE,
                "creationTimestamp": None,
            },
            "automountServiceAccountToken": False,
        },
        {
            "apiVersion": "rbac.authorization.k8s.io/v1",
            "kind": "ClusterRole",
            "metadata": {
                "name": "coding-agent-target-acceptance-namespace-reader",
                "creationTimestamp": None,
            },
            "rules": [{"apiGroups": [""], "resources": ["namespaces"], "verbs": ["get"]}],
        },
        {
            "apiVersion": "rbac.authorization.k8s.io/v1",
            "kind": "ClusterRoleBinding",
            "metadata": {
                "name": "coding-agent-target-acceptance-namespace-reader",
                "creationTimestamp": None,
            },
            "roleRef": {
                "apiGroup": "rbac.authorization.k8s.io",
                "kind": "ClusterRole",
                "name": "coding-agent-target-acceptance-namespace-reader",
            },
            "subjects": copy.deepcopy(common_subject),
        },
        {
            "apiVersion": "rbac.authorization.k8s.io/v1",
            "kind": "Role",
            "metadata": {
                "name": lifecycle.SERVICE_ACCOUNT,
                "namespace": lifecycle.NAMESPACE,
                "creationTimestamp": None,
            },
            "rules": [{"apiGroups": [""], "resources": ["pods"], "verbs": ["get"]}],
        },
        {
            "apiVersion": "rbac.authorization.k8s.io/v1",
            "kind": "RoleBinding",
            "metadata": {
                "name": lifecycle.SERVICE_ACCOUNT,
                "namespace": lifecycle.NAMESPACE,
                "creationTimestamp": None,
            },
            "roleRef": {
                "apiGroup": "rbac.authorization.k8s.io",
                "kind": "Role",
                "name": lifecycle.SERVICE_ACCOUNT,
            },
            "subjects": copy.deepcopy(common_subject),
        },
    ]


def rendered_list() -> dict[str, object]:
    return {"apiVersion": "v1", "items": rendered_items(), "kind": "List", "metadata": {}}


def bootstrap_kubeconfig(context: str) -> dict[str, object]:
    return {
        "apiVersion": "v1",
        "clusters": [{
            "name": "reviewed-cluster",
            "cluster": {
                "certificate-authority-data": base64.b64encode(b"reviewed-ca").decode("ascii"),
                "server": "https://kubernetes.example.invalid:6443",
            },
        }],
        "contexts": [{
            "name": context,
            "context": {
                "cluster": "reviewed-cluster",
                "namespace": lifecycle.NAMESPACE,
                "user": "bootstrap-user",
            },
        }],
        "current-context": context,
        "kind": "Config",
        "preferences": {},
        "users": [{"name": "bootstrap-user", "user": {"token": "reviewed-bootstrap-token"}}],
    }


class FakeLifecycleClient:
    def __init__(self, context: str, *, fail_token: bool = False):
        self.context = context
        self.fail_token = fail_token
        self.rendered = rendered_items()
        self.render_index = 0
        self.live: dict[tuple[str, str, str | None], dict[str, object]] = {}
        self.calls: list[tuple[list[str], bytes | None]] = []
        self.delete_bodies: list[dict[str, object]] = []

    def resolved_kubeconfig(self) -> dict[str, object]:
        return bootstrap_kubeconfig(self.context)

    @staticmethod
    def _decode_text(content: bytes, category: str) -> str:
        del category
        return content.decode("utf-8")

    def _run(self, arguments: list[str], **kwargs: object) -> tuple[int, bytes, float]:
        input_bytes = kwargs.get("input_bytes")
        assert input_bytes is None or isinstance(input_bytes, bytes)
        self.calls.append((list(arguments), input_bytes))
        if arguments[:2] == ["create", "--dry-run=client"]:
            item = self.rendered[self.render_index]
            self.render_index += 1
            return 0, json.dumps(item, separators=(",", ":")).encode("utf-8"), 1.0
        if arguments[:2] == ["create", "--filename=-"]:
            assert isinstance(input_bytes, bytes)
            document = json.loads(input_bytes)
            for index, raw_item in enumerate(document["items"], start=1):
                item = copy.deepcopy(raw_item)
                item["metadata"]["uid"] = object_uid(index)
                key = (
                    item["kind"],
                    item["metadata"]["name"],
                    item["metadata"].get("namespace"),
                )
                self.live[key] = item
            return 0, b"created\n", 1.0
        if arguments[:2] == ["create", "token"]:
            if self.fail_token:
                raise runner.AcceptanceError("token-request-failed", "token request failed closed")
            return 0, b"header.payload.signature\n", 1.0
        if arguments and arguments[0] == "get":
            resource = arguments[1]
            name = arguments[2]
            namespace = None
            if "--namespace" in arguments:
                namespace = arguments[arguments.index("--namespace") + 1]
            spec = next(
                spec for spec in lifecycle.RESOURCE_SPECS
                if spec.resource == resource and spec.name == name and spec.namespace == namespace
            )
            item = self.live.get(spec.key)
            return 0, b"" if item is None else json.dumps(item, separators=(",", ":")).encode("utf-8"), 1.0
        if arguments and arguments[0] == "delete":
            assert isinstance(input_bytes, bytes)
            body = json.loads(input_bytes)
            self.delete_bodies.append(body)
            raw_path = arguments[1].removeprefix("--raw=")
            spec = next(spec for spec in lifecycle.RESOURCE_SPECS if spec.raw_path == raw_path)
            item = self.live.get(spec.key)
            if item is not None and item["metadata"]["uid"] == body["preconditions"]["uid"]:
                del self.live[spec.key]
            return 0, b"{}\n", 1.0
        raise AssertionError(f"Unexpected kubectl call: {arguments}")

class KubernetesTargetAcceptanceIdentityTests(unittest.TestCase):
    def setUp(self) -> None:
        self.context = "production-context"
        self.run_id = "11111111-2222-4333-8444-555555555555"
        self.audience = "https://kubernetes.default.svc"

    def args(self, root: Path, *, command: str = "bootstrap") -> Namespace:
        values: dict[str, object] = {
            "command": command,
            "kubectl": root / "kubectl",
            "kubectl_sha256": "1" * 64,
            "bootstrap_kubeconfig": root / "bootstrap-kubeconfig",
            "bootstrap_kubeconfig_sha256": "2" * 64,
            "context": self.context,
            "run_id": self.run_id,
            "receipt": root / "identity-receipt.json",
            "acceptance_kubeconfig": root / "acceptance-kubeconfig",
        }
        if command == "bootstrap":
            values.update({
                "rbac_manifest": root / "target-acceptance-rbac.yaml",
                "rbac_manifest_sha256": "3" * 64,
                "token_audience": self.audience,
            })
        return Namespace(**values)

    @staticmethod
    def snapshot() -> object:
        manifest = b"\n---\n".join(f"kind: Object{index}\n".encode("ascii") for index in range(5))
        return lifecycle.InputSnapshot(
            kubectl_bytes=b"kubectl",
            kubeconfig_bytes=b"kubeconfig",
            manifest_bytes=manifest,
            kubectl_name="kubectl",
        )

    def bind_live(self, client: FakeLifecycleClient, run_id: str) -> dict[object, str]:
        result: dict[object, str] = {}
        for index, (spec, item) in enumerate(zip(lifecycle.RESOURCE_SPECS, rendered_items()), start=1):
            value = copy.deepcopy(item)
            value["metadata"]["uid"] = object_uid(index)
            value["metadata"]["annotations"] = {lifecycle.RUN_ANNOTATION: run_id}
            client.live[spec.key] = value
            result[spec] = object_uid(index)
        return result

    def test_rendered_manifest_requires_exact_objects_and_injects_only_run_annotation(self) -> None:
        document = rendered_list()
        lifecycle.validate_rendered_manifest(document)
        content = lifecycle.annotate_manifest(document, self.run_id)
        annotated = json.loads(content)
        self.assertEqual(5, len(annotated["items"]))
        for item in annotated["items"]:
            self.assertEqual(
                {lifecycle.RUN_ANNOTATION: self.run_id},
                item["metadata"]["annotations"],
            )
        changed = copy.deepcopy(document)
        changed["items"][4]["metadata"]["name"] = "unexpected-binding"
        with self.assertRaisesRegex(lifecycle.LifecycleError, "object set differs"):
            lifecycle.validate_rendered_manifest(changed)

    def test_render_manifest_uses_five_bounded_stdin_dry_runs(self) -> None:
        client = FakeLifecycleClient(self.context)
        result = lifecycle.render_manifest(client, self.snapshot().manifest_bytes)
        lifecycle.validate_rendered_manifest(result)
        dry_runs = [call for call in client.calls if call[0][:2] == ["create", "--dry-run=client"]]
        self.assertEqual(5, len(dry_runs))
        self.assertTrue(all(call[1] and call[1].endswith(b"\n") for call in dry_runs))
        with self.assertRaisesRegex(lifecycle.LifecycleError, "exactly five YAML documents"):
            lifecycle.render_manifest(client, b"kind: ServiceAccount\n")

    def test_bootstrap_creates_receipt_before_exact_token_request_and_never_overwrites(self) -> None:
        with tempfile.TemporaryDirectory() as raw_root:
            root = Path(raw_root)
            args = self.args(root)
            client = FakeLifecycleClient(self.context)
            with (
                mock.patch.object(lifecycle, "fsync_parent"),
                mock.patch.object(lifecycle.acceptance, "audit_static_jwt") as audit,
            ):
                result = lifecycle.bootstrap_with_client(client, args, self.snapshot())
            self.assertEqual(lifecycle.RECEIPT_SCHEMA, result["schema"])
            self.assertTrue(args.receipt.is_file())
            self.assertTrue(args.acceptance_kubeconfig.is_file())
            receipt = json.loads(args.receipt.read_text(encoding="utf-8"))
            self.assertNotIn("token", json.dumps(receipt).lower())
            self.assertEqual(5, len(receipt["resources"]))
            config = json.loads(args.acceptance_kubeconfig.read_text(encoding="utf-8"))
            self.assertEqual("header.payload.signature", config["users"][0]["user"]["token"])
            token_call = next(call for call in client.calls if call[0][:2] == ["create", "token"])
            self.assertEqual(
                [
                    "create", "token", lifecycle.SERVICE_ACCOUNT,
                    "--namespace", lifecycle.NAMESPACE,
                    f"--audience={self.audience}",
                    "--duration=1h",
                ],
                token_call[0],
            )
            audit.assert_called_once_with("header.payload.signature", self.audience)
            with self.assertRaisesRegex(lifecycle.LifecycleError, "overwrite is forbidden"):
                lifecycle.write_state_file(args.acceptance_kubeconfig, b"replacement", "acceptance kubeconfig")

    def test_bootstrap_fails_closed_when_fixed_name_is_preoccupied(self) -> None:
        with tempfile.TemporaryDirectory() as raw_root:
            root = Path(raw_root)
            args = self.args(root)
            client = FakeLifecycleClient(self.context)
            foreign_run = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"
            self.bind_live(client, foreign_run)
            with (
                mock.patch.object(lifecycle, "fsync_parent"),
                self.assertRaisesRegex(lifecycle.LifecycleError, "already exists"),
            ):
                lifecycle.bootstrap_with_client(client, args, self.snapshot())
            self.assertFalse(any(call[0][:2] == ["create", "--filename=-"] for call in client.calls))
            self.assertFalse(client.delete_bodies)

    def test_token_failure_rolls_back_all_created_resources_and_state(self) -> None:
        with tempfile.TemporaryDirectory() as raw_root:
            root = Path(raw_root)
            args = self.args(root)
            client = FakeLifecycleClient(self.context, fail_token=True)
            with (
                mock.patch.object(lifecycle, "fsync_parent"),
                self.assertRaisesRegex(lifecycle.LifecycleError, "token request failed"),
            ):
                lifecycle.bootstrap_with_client(client, args, self.snapshot())
            self.assertEqual({}, client.live)
            self.assertEqual(5, len(client.delete_bodies))
            self.assertFalse(os.path.lexists(args.receipt))
            self.assertFalse(os.path.lexists(args.acceptance_kubeconfig))

    def test_cleanup_uses_uid_precondition_and_service_account_first(self) -> None:
        client = FakeLifecycleClient(self.context)
        uids = self.bind_live(client, self.run_id)
        result = lifecycle.cleanup_resources(client, self.run_id, uids)
        self.assertEqual(5, result["deletedResources"])
        self.assertEqual({}, client.live)
        self.assertEqual(
            [uids[spec] for spec in lifecycle.CLEANUP_ORDER],
            [body["preconditions"]["uid"] for body in client.delete_bodies],
        )
        for body in client.delete_bodies:
            self.assertEqual(
                {"apiVersion", "kind", "preconditions", "propagationPolicy"},
                set(body),
            )
            self.assertEqual("Background", body["propagationPolicy"])

    def test_cleanup_receipt_uid_mismatch_deletes_nothing(self) -> None:
        client = FakeLifecycleClient(self.context)
        uids = self.bind_live(client, self.run_id)
        uids[lifecycle.RESOURCE_SPECS[3]] = object_uid(99)
        with self.assertRaisesRegex(lifecycle.LifecycleError, "differs from the durable receipt"):
            lifecycle.cleanup_resources(client, self.run_id, uids)
        self.assertEqual(5, len(client.live))
        self.assertFalse(client.delete_bodies)

    def test_receiptless_cleanup_deletes_only_this_run_annotation(self) -> None:
        client = FakeLifecycleClient(self.context)
        self.bind_live(client, self.run_id)
        foreign_spec = lifecycle.RESOURCE_SPECS[2]
        client.live[foreign_spec.key]["metadata"]["annotations"] = {
            lifecycle.RUN_ANNOTATION: "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
        }
        result = lifecycle.cleanup_resources(client, self.run_id, None)
        self.assertEqual(4, result["deletedResources"])
        self.assertEqual([foreign_spec.key], list(client.live))
        self.assertEqual(4, len(client.delete_bodies))
    def test_partial_create_failure_cleans_only_objects_bound_to_this_run(self) -> None:
        class PartialCreateClient(FakeLifecycleClient):
            def _run(self, arguments: list[str], **kwargs: object) -> tuple[int, bytes, float]:
                if arguments[:2] == ["create", "--filename=-"]:
                    input_bytes = kwargs.get("input_bytes")
                    assert isinstance(input_bytes, bytes)
                    self.calls.append((list(arguments), input_bytes))
                    document = json.loads(input_bytes)
                    for index, raw_item in enumerate(document["items"][:2], start=1):
                        item = copy.deepcopy(raw_item)
                        item["metadata"]["uid"] = object_uid(index)
                        key = (
                            item["kind"], item["metadata"]["name"],
                            item["metadata"].get("namespace"),
                        )
                        self.live[key] = item
                    raise runner.AcceptanceError("identity-create-failed", "partial create failed closed")
                return super()._run(arguments, **kwargs)

        with tempfile.TemporaryDirectory() as raw_root:
            root = Path(raw_root)
            client = PartialCreateClient(self.context)
            with (
                mock.patch.object(lifecycle, "fsync_parent"),
                self.assertRaisesRegex(lifecycle.LifecycleError, "partial create failed"),
            ):
                lifecycle.bootstrap_with_client(client, self.args(root), self.snapshot())
            self.assertEqual({}, client.live)
            self.assertEqual(2, len(client.delete_bodies))

    def test_cleanup_with_receipt_removes_cluster_resources_kubeconfig_and_receipt(self) -> None:
        with tempfile.TemporaryDirectory() as raw_root:
            root = Path(raw_root)
            bootstrap_args = self.args(root)
            client = FakeLifecycleClient(self.context)
            with (
                mock.patch.object(lifecycle, "fsync_parent"),
                mock.patch.object(lifecycle.acceptance, "audit_static_jwt"),
            ):
                lifecycle.bootstrap_with_client(client, bootstrap_args, self.snapshot())
                cleanup_args = self.args(root, command="cleanup")
                result = lifecycle.cleanup_with_client(client, cleanup_args)
            self.assertEqual(5, result["deletedResources"])
            self.assertFalse(os.path.lexists(cleanup_args.acceptance_kubeconfig))
            self.assertFalse(os.path.lexists(cleanup_args.receipt))

    def test_bootstrap_kubeconfig_rejects_dynamic_or_ambiguous_credentials(self) -> None:
        document = bootstrap_kubeconfig(self.context)
        lifecycle.validate_bootstrap_kubeconfig(document, self.context)
        for user in (
            {"exec": {"command": "credential-plugin"}},
            {"token": "static", "client-key-data": "secret"},
        ):
            changed = copy.deepcopy(document)
            changed["users"][0]["user"] = user
            with self.assertRaisesRegex(lifecycle.LifecycleError, "bootstrap user"):
                lifecycle.validate_bootstrap_kubeconfig(changed, self.context)

    def test_runner_stdin_is_bounded_and_never_enables_a_shell(self) -> None:
        with mock.patch.object(runner.os, "name", "nt"):
            client = runner.KubectlClient(
                Path("C:/kubectl.exe"),
                Path("C:/kubeconfig"),
                Path("C:/private/cache"),
                self.context,
                lifecycle.NAMESPACE,
            )
        completed = mock.Mock(returncode=0, stdout=b"ok\n", stderr=b"")
        with mock.patch.object(runner.subprocess, "run", return_value=completed) as run:
            client._run(["create", "--filename=-"], input_bytes=b"{}\n")
        self.assertIs(run.call_args.kwargs["shell"], False)
        self.assertEqual(b"{}\n", run.call_args.kwargs["input"])
        self.assertNotIn("stdin", run.call_args.kwargs)
        with (
            mock.patch.object(runner.subprocess, "run") as oversized_run,
            self.assertRaisesRegex(runner.AcceptanceError, "input exceeds"),
        ):
            client._run(["create", "--filename=-"], input_bytes=b"x" * (runner.MAX_COMMAND_INPUT_BYTES + 1))
        oversized_run.assert_not_called()

    def test_production_entry_rejects_unsupported_platform(self) -> None:
        failure = runner.AcceptanceError("platform-unsupported", "dedicated Linux runner required")
        with (
            mock.patch.object(lifecycle.acceptance, "require_production_platform", side_effect=failure),
            self.assertRaisesRegex(lifecycle.LifecycleError, "dedicated Linux runner"),
        ):
            lifecycle.require_production_platform()


if __name__ == "__main__":
    unittest.main()