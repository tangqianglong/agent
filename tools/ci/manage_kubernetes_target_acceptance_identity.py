#!/usr/bin/env python3
"""Provision and remove the short-lived Kubernetes target-acceptance identity."""

from __future__ import annotations

import argparse
import base64
import binascii
import copy
import hashlib
import json
import os
import re
import stat
import sys
import time
import urllib.parse
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable

import run_kubernetes_target_acceptance as acceptance


RECEIPT_SCHEMA = "coding-agent-kubernetes-target-acceptance-identity/v1"
CLEANUP_SCHEMA = "coding-agent-kubernetes-target-acceptance-cleanup/v1"
RUN_ANNOTATION = "coding-agent.openai.com/target-acceptance-run-id"
NAMESPACE = "coding-agent-system"
SERVICE_ACCOUNT = "coding-agent-target-acceptance"
TOKEN_DURATION = "1h"
MAX_RBAC_MANIFEST_BYTES = 512 * 1024
MAX_RECEIPT_BYTES = 64 * 1024
MAX_LIVE_OBJECT_BYTES = 512 * 1024
DELETE_CONFIRMATION_SECONDS = 30
DELETE_CONFIRMATION_INTERVAL_SECONDS = 0.2
SHA256 = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
KUBERNETES_UID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}$", re.ASCII)


class LifecycleError(Exception):
    def __init__(self, category: str, message: str):
        if not re.fullmatch(r"[a-z][a-z0-9-]{0,63}", category, re.ASCII):
            raise ValueError("Lifecycle failure category is invalid.")
        super().__init__(message)
        self.category = category


@dataclass(frozen=True)
class ResourceSpec:
    api_version: str
    kind: str
    resource: str
    name: str
    namespace: str | None
    raw_path: str

    @property
    def key(self) -> tuple[str, str, str | None]:
        return self.kind, self.name, self.namespace


RESOURCE_SPECS = (
    ResourceSpec(
        "v1", "ServiceAccount", "serviceaccount", SERVICE_ACCOUNT, NAMESPACE,
        f"/api/v1/namespaces/{NAMESPACE}/serviceaccounts/{SERVICE_ACCOUNT}",
    ),
    ResourceSpec(
        "rbac.authorization.k8s.io/v1", "ClusterRole",
        "clusterrole.rbac.authorization.k8s.io",
        "coding-agent-target-acceptance-namespace-reader", None,
        "/apis/rbac.authorization.k8s.io/v1/clusterroles/"
        "coding-agent-target-acceptance-namespace-reader",
    ),
    ResourceSpec(
        "rbac.authorization.k8s.io/v1", "ClusterRoleBinding",
        "clusterrolebinding.rbac.authorization.k8s.io",
        "coding-agent-target-acceptance-namespace-reader", None,
        "/apis/rbac.authorization.k8s.io/v1/clusterrolebindings/"
        "coding-agent-target-acceptance-namespace-reader",
    ),
    ResourceSpec(
        "rbac.authorization.k8s.io/v1", "Role", "role.rbac.authorization.k8s.io",
        SERVICE_ACCOUNT, NAMESPACE,
        f"/apis/rbac.authorization.k8s.io/v1/namespaces/{NAMESPACE}/roles/{SERVICE_ACCOUNT}",
    ),
    ResourceSpec(
        "rbac.authorization.k8s.io/v1", "RoleBinding",
        "rolebinding.rbac.authorization.k8s.io", SERVICE_ACCOUNT, NAMESPACE,
        f"/apis/rbac.authorization.k8s.io/v1/namespaces/{NAMESPACE}/rolebindings/{SERVICE_ACCOUNT}",
    ),
)
RESOURCE_BY_KEY = {spec.key: spec for spec in RESOURCE_SPECS}
CLEANUP_ORDER = (
    RESOURCE_SPECS[0], RESOURCE_SPECS[4], RESOURCE_SPECS[3],
    RESOURCE_SPECS[2], RESOURCE_SPECS[1],
)


@dataclass(frozen=True)
class BootstrapCluster:
    cluster_name: str
    server: str
    ca_data: str


@dataclass(frozen=True)
class InputSnapshot:
    kubectl_bytes: bytes
    kubeconfig_bytes: bytes
    manifest_bytes: bytes | None
    kubectl_name: str


def fail(category: str, message: str) -> None:
    raise LifecycleError(category, message)


def canonical_run_id(value: str) -> str:
    try:
        parsed = uuid.UUID(value)
    except ValueError as error:
        raise LifecycleError("input-invalid", "Run ID must be a canonical UUID.") from error
    if str(parsed) != value:
        fail("input-invalid", "Run ID must use canonical lower-case UUID form.")
    return value


def checked_digest(value: str, label: str) -> str:
    if not SHA256.fullmatch(value):
        fail("input-invalid", f"{label} must be a lower-case SHA-256 digest.")
    return value


def require_production_platform() -> None:
    try:
        acceptance.require_production_platform()
    except acceptance.AcceptanceError as error:
        raise LifecycleError(error.category, str(error)) from error

def require_safe_parent(paths: Iterable[Path]) -> Path:
    values = tuple(paths)
    if not values:
        raise ValueError("At least one state path is required.")
    if any(not path.is_absolute() for path in values):
        fail("output-unsafe", "Lifecycle state paths must be absolute.")
    parents = {path.parent for path in values}
    if len(parents) != 1 or len(set(values)) != len(values):
        fail("output-unsafe", "Lifecycle state files must be distinct siblings.")
    parent = values[0].parent
    try:
        metadata = os.lstat(parent)
        resolved = parent.resolve(strict=True)
    except OSError as error:
        raise LifecycleError("output-unsafe", "Lifecycle state parent could not be inspected.") from error
    if resolved != parent or not stat.S_ISDIR(metadata.st_mode) or acceptance.has_reparse_point(metadata):
        fail("output-unsafe", "Lifecycle state parent must be an exact non-reparse directory.")
    if os.name != "nt" and stat.S_IMODE(metadata.st_mode) & 0o022:
        fail("output-unsafe", "Lifecycle state parent must not grant group or world write access.")
    return parent


def stable_pinned_file(path: Path, label: str, maximum_bytes: int, digest: str) -> bytes:
    if not path.is_absolute():
        fail("input-invalid", f"{label} path must be absolute.")
    try:
        if path.resolve(strict=True) != path:
            fail("input-invalid", f"{label} path must not traverse symlinks or aliases.")
    except OSError as error:
        raise LifecycleError("input-invalid", f"{label} path could not be resolved.") from error
    try:
        content, metadata = acceptance.stable_read_regular_file(path, label, maximum_bytes)
    except acceptance.AcceptanceError as error:
        raise LifecycleError(error.category, str(error)) from error
    if label.endswith("kubeconfig") and os.name != "nt" and stat.S_IMODE(metadata.st_mode) & 0o077:
        fail("input-invalid", f"{label} must not grant group or world permissions.")
    if hashlib.sha256(content).hexdigest() != checked_digest(digest, f"expected {label}"):
        fail("input-identity-mismatch", f"{label} bytes differ from the approved SHA-256.")
    return content


def snapshot_inputs(args: argparse.Namespace, *, include_manifest: bool) -> InputSnapshot:
    kubectl_bytes = stable_pinned_file(
        args.kubectl, "kubectl", acceptance.MAX_KUBECTL_BYTES, args.kubectl_sha256,
    )
    kubeconfig_bytes = stable_pinned_file(
        args.bootstrap_kubeconfig, "bootstrap kubeconfig",
        acceptance.MAX_KUBECONFIG_BYTES, args.bootstrap_kubeconfig_sha256,
    )
    manifest_bytes = None
    if include_manifest:
        manifest_bytes = stable_pinned_file(
            args.rbac_manifest, "target-acceptance RBAC manifest",
            MAX_RBAC_MANIFEST_BYTES, args.rbac_manifest_sha256,
        )
        try:
            text = manifest_bytes.decode("utf-8")
        except UnicodeDecodeError as error:
            raise LifecycleError("input-invalid", "RBAC manifest must be UTF-8.") from error
        if "\x00" in text or "\r" in text:
            fail("input-invalid", "RBAC manifest contains forbidden control bytes.")
    return InputSnapshot(
        kubectl_bytes=kubectl_bytes,
        kubeconfig_bytes=kubeconfig_bytes,
        manifest_bytes=manifest_bytes,
        kubectl_name="kubectl.exe" if args.kubectl.suffix.lower() == ".exe" else "kubectl",
    )


def strict_mapping(content: bytes, category: str, context: str) -> dict[str, Any]:
    try:
        value = acceptance.strict_json_bytes(content)
    except (UnicodeDecodeError, ValueError, json.JSONDecodeError) as error:
        raise LifecycleError(category, f"{context} is not strict UTF-8 JSON.") from error
    if not isinstance(value, dict) or not all(isinstance(key, str) for key in value):
        fail(category, f"{context} is not a JSON object.")
    return value


def exact_keys(value: dict[str, Any], expected: set[str], category: str, context: str) -> None:
    if set(value) != expected:
        fail(category, f"{context} differs from the reviewed fail-closed shape.")


def bounded_string(value: object, maximum: int, category: str, context: str) -> str:
    if (
        not isinstance(value, str)
        or not value
        or len(value.encode("utf-8")) > maximum
        or any(ord(character) < 0x20 for character in value)
    ):
        fail(category, f"{context} is not a bounded string.")
    return value


def canonical_base64(value: object, category: str, context: str) -> str:
    encoded = bounded_string(value, acceptance.MAX_KUBECONFIG_BYTES, category, context)
    try:
        decoded = base64.b64decode(encoded.encode("ascii"), validate=True)
    except (UnicodeEncodeError, binascii.Error) as error:
        raise LifecycleError(category, f"{context} is not canonical base64.") from error
    if (
        not decoded
        or len(decoded) > acceptance.MAX_CLUSTER_CA_BYTES
        or base64.b64encode(decoded).decode("ascii") != encoded
    ):
        fail(category, f"{context} is outside the reviewed bounds.")
    return encoded


def mapping(value: object, category: str, context: str) -> dict[str, Any]:
    if not isinstance(value, dict) or not all(isinstance(key, str) for key in value):
        fail(category, f"{context} is not an object.")
    return value


def sequence(value: object, category: str, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(category, f"{context} is not an array.")
    return value

def validate_bootstrap_kubeconfig(document: dict[str, Any], context_name: str) -> BootstrapCluster:
    category = "bootstrap-kubeconfig-policy-mismatch"
    exact_keys(
        document,
        {"apiVersion", "clusters", "contexts", "current-context", "kind", "preferences", "users"},
        category,
        "resolved bootstrap kubeconfig",
    )
    if document.get("apiVersion") != "v1" or document.get("kind") != "Config":
        fail(category, "Resolved bootstrap kubeconfig is not an exact v1 Config.")
    if mapping(document["preferences"], category, "bootstrap preferences"):
        fail(category, "Resolved bootstrap kubeconfig preferences must be empty.")
    if document["current-context"] != context_name:
        fail(category, "Resolved bootstrap kubeconfig current context differs from the approved context.")
    clusters = sequence(document["clusters"], category, "bootstrap clusters")
    contexts = sequence(document["contexts"], category, "bootstrap contexts")
    users = sequence(document["users"], category, "bootstrap users")
    if len(clusters) != 1 or len(contexts) != 1 or len(users) != 1:
        fail(category, "Resolved bootstrap kubeconfig must contain one cluster, context, and user.")

    cluster_entry = mapping(clusters[0], category, "bootstrap cluster entry")
    context_entry = mapping(contexts[0], category, "bootstrap context entry")
    user_entry = mapping(users[0], category, "bootstrap user entry")
    exact_keys(cluster_entry, {"name", "cluster"}, category, "bootstrap cluster entry")
    exact_keys(context_entry, {"name", "context"}, category, "bootstrap context entry")
    exact_keys(user_entry, {"name", "user"}, category, "bootstrap user entry")
    cluster_name = bounded_string(cluster_entry["name"], 512, category, "bootstrap cluster name")
    user_name = bounded_string(user_entry["name"], 512, category, "bootstrap user name")
    if context_entry["name"] != context_name:
        fail(category, "Resolved bootstrap context entry differs from the approved context.")

    cluster = mapping(cluster_entry["cluster"], category, "bootstrap cluster")
    exact_keys(cluster, {"certificate-authority-data", "server"}, category, "bootstrap cluster")
    server = bounded_string(cluster["server"], 2048, category, "bootstrap API server")
    parsed = urllib.parse.urlsplit(server)
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or parsed.username is not None
        or parsed.password is not None
        or parsed.query
        or parsed.fragment
        or parsed.path not in ("", "/")
    ):
        fail(category, "Resolved bootstrap API server must be a direct HTTPS origin.")
    try:
        port = parsed.port
    except ValueError as error:
        raise LifecycleError(category, "Resolved bootstrap API server port is invalid.") from error
    if port is not None and not 1 <= port <= 65535:
        fail(category, "Resolved bootstrap API server port is invalid.")
    ca_data = canonical_base64(cluster["certificate-authority-data"], category, "bootstrap cluster CA")

    context = mapping(context_entry["context"], category, "bootstrap context")
    if set(context) not in ({"cluster", "user"}, {"cluster", "namespace", "user"}):
        fail(category, "Resolved bootstrap context differs from the reviewed shape.")
    if context.get("cluster") != cluster_name or context.get("user") != user_name:
        fail(category, "Resolved bootstrap context references differ from its entries.")
    if "namespace" in context and context["namespace"] != NAMESPACE:
        fail(category, "Resolved bootstrap context namespace differs from the target namespace.")

    user = mapping(user_entry["user"], category, "bootstrap user")
    exact_keys(user, {"token"}, category, "bootstrap user")
    token = bounded_string(user["token"], acceptance.MAX_STATIC_TOKEN_BYTES, category, "bootstrap static token")
    if any(character.isspace() for character in token):
        fail(category, "Resolved bootstrap static token must not contain whitespace.")
    return BootstrapCluster(cluster_name=cluster_name, server=server, ca_data=ca_data)


def validate_binding(item: dict[str, Any], *, cluster: bool) -> None:
    category = "rbac-manifest-invalid"
    role_ref = mapping(item.get("roleRef"), category, "RBAC roleRef")
    subjects = sequence(item.get("subjects"), category, "RBAC subjects")
    if len(subjects) != 1:
        fail(category, "RBAC binding must contain exactly one subject.")
    subject = mapping(subjects[0], category, "RBAC subject")
    exact_keys(subject, {"kind", "name", "namespace"}, category, "RBAC subject")
    if subject != {"kind": "ServiceAccount", "name": SERVICE_ACCOUNT, "namespace": NAMESPACE}:
        fail(category, "RBAC binding subject differs from the dedicated ServiceAccount.")
    expected_ref = {
        "apiGroup": "rbac.authorization.k8s.io",
        "kind": "ClusterRole" if cluster else "Role",
        "name": "coding-agent-target-acceptance-namespace-reader" if cluster else SERVICE_ACCOUNT,
    }
    if role_ref != expected_ref:
        fail(category, "RBAC binding roleRef differs from the dedicated acceptance role.")


def validate_rendered_manifest(document: dict[str, Any]) -> tuple[dict[str, Any], ...]:
    category = "rbac-manifest-invalid"
    exact_keys(document, {"apiVersion", "items", "kind", "metadata"}, category, "rendered manifest List")
    if document.get("apiVersion") != "v1" or document.get("kind") != "List":
        fail(category, "Rendered RBAC manifest must be an exact v1 List.")
    if mapping(document.get("metadata"), category, "rendered List metadata"):
        fail(category, "Rendered RBAC List metadata must be empty.")
    items = sequence(document.get("items"), category, "rendered RBAC items")
    if len(items) != len(RESOURCE_SPECS):
        fail(category, "Rendered RBAC manifest must contain exactly five objects.")
    observed: dict[tuple[str, str, str | None], dict[str, Any]] = {}
    for raw_item in items:
        item = mapping(raw_item, category, "rendered RBAC item")
        kind = bounded_string(item.get("kind"), 64, category, "rendered RBAC kind")
        api_version = bounded_string(item.get("apiVersion"), 128, category, "rendered RBAC apiVersion")
        metadata = mapping(item.get("metadata"), category, "rendered RBAC metadata")
        allowed_metadata = {"name", "namespace", "creationTimestamp", "labels", "annotations"}
        if not set(metadata).issubset(allowed_metadata):
            fail(category, "Rendered RBAC metadata contains an unreviewed ownership or lifecycle field.")
        name = bounded_string(metadata.get("name"), 253, category, "rendered RBAC name")
        namespace = metadata.get("namespace")
        if namespace is not None and not isinstance(namespace, str):
            fail(category, "Rendered RBAC namespace is malformed.")
        if metadata.get("creationTimestamp") not in (None,):
            fail(category, "Rendered RBAC creationTimestamp must be null when present.")
        for field in ("labels", "annotations"):
            if field in metadata and mapping(metadata[field], category, f"rendered RBAC {field}"):
                fail(category, f"Rendered RBAC {field} must be empty before run binding.")
        key = (kind, name, namespace)
        spec = RESOURCE_BY_KEY.get(key)
        if spec is None or api_version != spec.api_version or key in observed:
            fail(category, "Rendered RBAC object set differs from the reviewed fixed identities.")
        observed[key] = item
    if set(observed) != set(RESOURCE_BY_KEY):
        fail(category, "Rendered RBAC object set is incomplete.")

    service_account = observed[RESOURCE_SPECS[0].key]
    if service_account.get("automountServiceAccountToken") is not False:
        fail(category, "Dedicated ServiceAccount must disable automatic token mounting.")
    for spec in (RESOURCE_SPECS[1], RESOURCE_SPECS[3]):
        role = observed[spec.key]
        if not isinstance(role.get("rules"), list) or not role["rules"] or "aggregationRule" in role:
            fail(category, "Acceptance roles must contain explicit non-aggregated rules.")
    validate_binding(observed[RESOURCE_SPECS[2].key], cluster=True)
    validate_binding(observed[RESOURCE_SPECS[4].key], cluster=False)
    return tuple(observed[spec.key] for spec in RESOURCE_SPECS)


def annotate_manifest(document: dict[str, Any], run_id: str) -> bytes:
    annotated = copy.deepcopy(document)
    validate_rendered_manifest(annotated)
    for item in annotated["items"]:
        metadata = item["metadata"]
        metadata.pop("labels", None)
        metadata["annotations"] = {RUN_ANNOTATION: run_id}
    content = json.dumps(annotated, ensure_ascii=True, separators=(",", ":"), sort_keys=True).encode("utf-8") + b"\n"
    if len(content) > acceptance.MAX_COMMAND_INPUT_BYTES:
        fail("rbac-manifest-invalid", "Annotated RBAC manifest exceeds the reviewed kubectl input bound.")
    return content

def kubectl_run(
    client: acceptance.KubectlClient,
    arguments: list[str],
    *,
    category: str,
    input_bytes: bytes | None = None,
    maximum_stdout_bytes: int = acceptance.MAX_COMMAND_OUTPUT_BYTES,
) -> bytes:
    try:
        _, content, _ = client._run(
            arguments,
            category=category,
            input_bytes=input_bytes,
            maximum_stdout_bytes=maximum_stdout_bytes,
        )
    except acceptance.AcceptanceError as error:
        raise LifecycleError(error.category, str(error)) from error
    return content


def kubectl_json_input(
    client: acceptance.KubectlClient,
    arguments: list[str],
    content: bytes,
    *,
    category: str,
) -> dict[str, Any]:
    output = kubectl_run(
        client,
        arguments,
        category=category,
        input_bytes=content,
        maximum_stdout_bytes=acceptance.MAX_COMMAND_OUTPUT_BYTES,
    )
    return strict_mapping(output, category, "kubectl JSON output")


def get_live_resource(client: acceptance.KubectlClient, spec: ResourceSpec) -> dict[str, Any] | None:
    arguments = ["get", spec.resource, spec.name]
    if spec.namespace is not None:
        arguments.extend(["--namespace", spec.namespace])
    arguments.extend(["--ignore-not-found=true", "--output=json"])
    content = kubectl_run(
        client,
        arguments,
        category="identity-read-failed",
        maximum_stdout_bytes=MAX_LIVE_OBJECT_BYTES,
    )
    if not content.strip():
        return None
    return strict_mapping(content, "identity-read-failed", "live identity object")


def validate_live_identity(
    value: dict[str, Any],
    spec: ResourceSpec,
    *,
    run_id: str | None = None,
    require_clean_lifecycle: bool = False,
) -> tuple[str, str | None]:
    category = "identity-mismatch"
    if value.get("apiVersion") != spec.api_version or value.get("kind") != spec.kind:
        fail(category, "Live target-acceptance identity kind differs from the fixed contract.")
    metadata = mapping(value.get("metadata"), category, "live identity metadata")
    if metadata.get("name") != spec.name or metadata.get("namespace") != spec.namespace:
        fail(category, "Live target-acceptance identity name or namespace differs from the fixed contract.")
    uid = bounded_string(metadata.get("uid"), 128, category, "live identity UID")
    if not KUBERNETES_UID.fullmatch(uid):
        fail(category, "Live target-acceptance identity UID is malformed.")
    annotations_value = metadata.get("annotations", {})
    annotations = mapping(annotations_value, category, "live identity annotations")
    if len(annotations) > 64 or any(
        not isinstance(key, str)
        or not isinstance(annotation_value, str)
        or len(key.encode("utf-8")) > 253
        or len(annotation_value.encode("utf-8")) > 4096
        or any(ord(character) < 0x20 for character in key + annotation_value)
        for key, annotation_value in annotations.items()
    ):
        fail(category, "Live target-acceptance annotations are malformed or unbounded.")
    annotation = annotations.get(RUN_ANNOTATION)
    if run_id is not None and annotation != run_id:
        fail(category, "Live target-acceptance run annotation differs from this Gate run.")
    if require_clean_lifecycle and any(
        metadata.get(field) not in (None, [], {})
        for field in ("deletionTimestamp", "finalizers", "ownerReferences")
    ):
        fail(category, "Live target-acceptance identity has an unreviewed lifecycle owner or finalizer.")
    return uid, annotation


def ensure_fixed_objects_absent(client: acceptance.KubectlClient) -> None:
    occupied = [spec for spec in RESOURCE_SPECS if get_live_resource(client, spec) is not None]
    if occupied:
        fail(
            "identity-already-exists",
            "A fixed target-acceptance identity object already exists; concurrent or stale Gate use is blocked.",
        )


def discover_created_objects(client: acceptance.KubectlClient, run_id: str) -> dict[ResourceSpec, str]:
    result: dict[ResourceSpec, str] = {}
    for spec in RESOURCE_SPECS:
        value = get_live_resource(client, spec)
        if value is None:
            fail("identity-create-incomplete", "Target-acceptance identity creation did not produce all five objects.")
        uid, _ = validate_live_identity(value, spec, run_id=run_id, require_clean_lifecycle=True)
        result[spec] = uid
    return result


def build_receipt(args: argparse.Namespace, uids: dict[ResourceSpec, str]) -> dict[str, Any]:
    return {
        "schema": RECEIPT_SCHEMA,
        "runId": args.run_id,
        "context": args.context,
        "namespace": NAMESPACE,
        "inputs": {
            "bootstrapKubeconfigSha256": args.bootstrap_kubeconfig_sha256,
            "kubectlSha256": args.kubectl_sha256,
            "rbacManifestSha256": args.rbac_manifest_sha256,
        },
        "resources": [
            {
                "apiVersion": spec.api_version,
                "kind": spec.kind,
                "name": spec.name,
                "namespace": spec.namespace,
                "uid": uids[spec],
            }
            for spec in RESOURCE_SPECS
        ],
    }


def validate_receipt(document: dict[str, Any], run_id: str) -> dict[ResourceSpec, str]:
    category = "receipt-invalid"
    exact_keys(
        document,
        {"context", "inputs", "namespace", "resources", "runId", "schema"},
        category,
        "identity receipt",
    )
    if document.get("schema") != RECEIPT_SCHEMA or document.get("runId") != run_id:
        fail(category, "Identity receipt schema or run ID differs from this cleanup request.")
    bounded_string(document.get("context"), 512, category, "receipt context")
    if document.get("namespace") != NAMESPACE:
        fail(category, "Identity receipt namespace differs from the fixed target namespace.")
    inputs = mapping(document.get("inputs"), category, "receipt inputs")
    exact_keys(
        inputs,
        {"bootstrapKubeconfigSha256", "kubectlSha256", "rbacManifestSha256"},
        category,
        "receipt inputs",
    )
    for name, value in inputs.items():
        checked_digest(value, f"receipt {name}")
    resources = sequence(document.get("resources"), category, "receipt resources")
    if len(resources) != len(RESOURCE_SPECS):
        fail(category, "Identity receipt must contain exactly five resources.")
    result: dict[ResourceSpec, str] = {}
    for raw_resource in resources:
        resource = mapping(raw_resource, category, "receipt resource")
        exact_keys(resource, {"apiVersion", "kind", "name", "namespace", "uid"}, category, "receipt resource")
        key = (resource.get("kind"), resource.get("name"), resource.get("namespace"))
        spec = RESOURCE_BY_KEY.get(key)
        if spec is None or resource.get("apiVersion") != spec.api_version or spec in result:
            fail(category, "Identity receipt resource set differs from the fixed contract.")
        uid = bounded_string(resource.get("uid"), 128, category, "receipt resource UID")
        if not KUBERNETES_UID.fullmatch(uid):
            fail(category, "Identity receipt resource UID is malformed.")
        result[spec] = uid
    if set(result) != set(RESOURCE_SPECS):
        fail(category, "Identity receipt resource set is incomplete.")
    return result

def fsync_parent(parent: Path) -> None:
    flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_DIRECTORY", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor: int | None = None
    try:
        descriptor = os.open(parent, flags)
        os.fsync(descriptor)
    except OSError as error:
        raise LifecycleError("state-io-failed", "Lifecycle state parent could not be synchronized.") from error
    finally:
        if descriptor is not None:
            os.close(descriptor)


def write_state_file(path: Path, content: bytes, label: str) -> None:
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor: int | None = None
    try:
        descriptor = os.open(path, flags, 0o600)
        with os.fdopen(descriptor, "wb") as stream:
            descriptor = None
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        if os.name != "nt":
            path.chmod(0o600)
        metadata = os.lstat(path)
        if (
            not stat.S_ISREG(metadata.st_mode)
            or acceptance.has_reparse_point(metadata)
            or metadata.st_nlink != 1
            or metadata.st_size != len(content)
            or (os.name != "nt" and stat.S_IMODE(metadata.st_mode) != 0o600)
        ):
            fail("state-io-failed", f"{label} identity or permissions are invalid after creation.")
        fsync_parent(path.parent)
    except FileExistsError as error:
        raise LifecycleError("output-exists", f"{label} already exists; overwrite is forbidden.") from error
    except LifecycleError:
        raise
    except OSError as error:
        raise LifecycleError("state-io-failed", f"{label} could not be created safely.") from error
    finally:
        if descriptor is not None:
            os.close(descriptor)


def read_receipt(path: Path, run_id: str) -> tuple[dict[str, Any], dict[ResourceSpec, str]] | None:
    if not os.path.lexists(path):
        return None
    try:
        content, metadata = acceptance.stable_read_regular_file(path, "identity receipt", MAX_RECEIPT_BYTES)
    except acceptance.AcceptanceError as error:
        raise LifecycleError(error.category, str(error)) from error
    if metadata.st_nlink != 1 or (os.name != "nt" and stat.S_IMODE(metadata.st_mode) != 0o600):
        fail("receipt-invalid", "Identity receipt must be a private single-link file.")
    document = strict_mapping(content, "receipt-invalid", "identity receipt")
    return document, validate_receipt(document, run_id)


def safe_unlink_state_file(path: Path, label: str) -> bool:
    if not os.path.lexists(path):
        return False
    try:
        before = os.lstat(path)
    except OSError as error:
        raise LifecycleError("state-cleanup-failed", f"{label} could not be inspected.") from error
    if (
        not stat.S_ISREG(before.st_mode)
        or acceptance.has_reparse_point(before)
        or before.st_nlink != 1
        or (os.name != "nt" and stat.S_IMODE(before.st_mode) != 0o600)
    ):
        fail("state-cleanup-failed", f"{label} is not an exact private single-link file.")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor: int | None = None
    try:
        descriptor = os.open(path, flags)
        opened = os.fstat(descriptor)
        if acceptance.stable_node_identity(opened) != acceptance.stable_node_identity(before):
            fail("state-cleanup-failed", f"{label} changed before cleanup.")
        if os.name == "nt":
            os.close(descriptor)
            descriptor = None
            os.unlink(path)
        else:
            os.unlink(path)
            after = os.fstat(descriptor)
            if after.st_nlink != 0:
                fail("state-cleanup-failed", f"{label} unlink postcondition failed.")
        fsync_parent(path.parent)
    except LifecycleError:
        raise
    except OSError as error:
        raise LifecycleError("state-cleanup-failed", f"{label} could not be removed exactly.") from error
    finally:
        if descriptor is not None:
            os.close(descriptor)
    return True


def cleanup_resources(
    client: acceptance.KubectlClient,
    run_id: str,
    expected_uids: dict[ResourceSpec, str] | None,
) -> dict[str, Any]:
    candidates: dict[ResourceSpec, str] = {}
    for spec in RESOURCE_SPECS:
        value = get_live_resource(client, spec)
        if value is None:
            continue
        uid, annotation = validate_live_identity(value, spec)
        if expected_uids is not None:
            expected_uid = expected_uids[spec]
            validate_live_identity(value, spec, run_id=run_id)
            if uid != expected_uid:
                fail("identity-mismatch", "Live identity UID differs from the durable receipt.")
            candidates[spec] = uid
        elif annotation == run_id:
            validate_live_identity(value, spec, run_id=run_id)
            candidates[spec] = uid

    deleted = 0
    for spec in CLEANUP_ORDER:
        uid = candidates.get(spec)
        if uid is None:
            continue
        options = {
            "apiVersion": "v1",
            "kind": "DeleteOptions",
            "preconditions": {"uid": uid},
            "propagationPolicy": "Background",
        }
        body = json.dumps(options, separators=(",", ":"), sort_keys=True).encode("utf-8") + b"\n"
        kubectl_run(
            client,
            ["delete", f"--raw={spec.raw_path}", "--filename=-"],
            category="identity-delete-failed",
            input_bytes=body,
            maximum_stdout_bytes=MAX_LIVE_OBJECT_BYTES,
        )
        deadline = time.monotonic() + DELETE_CONFIRMATION_SECONDS
        while True:
            current = get_live_resource(client, spec)
            if current is None:
                break
            current_uid, current_annotation = validate_live_identity(current, spec)
            if current_uid != uid and current_annotation != run_id:
                break
            if current_uid != uid and current_annotation == run_id:
                fail("identity-delete-incomplete", "Gate run ID was reused by a replacement identity object.")
            if time.monotonic() >= deadline:
                fail("identity-delete-incomplete", "UID-preconditioned identity deletion did not reach its postcondition.")
            time.sleep(DELETE_CONFIRMATION_INTERVAL_SECONDS)
        deleted += 1
    return {
        "schema": CLEANUP_SCHEMA,
        "runId": run_id,
        "deletedResources": deleted,
        "remainingRunResources": 0,
    }


def acceptance_kubeconfig(cluster: BootstrapCluster, context_name: str, token: str) -> bytes:
    document = {
        "apiVersion": "v1",
        "clusters": [{
            "cluster": {
                "certificate-authority-data": cluster.ca_data,
                "server": cluster.server,
            },
            "name": cluster.cluster_name,
        }],
        "contexts": [{
            "context": {
                "cluster": cluster.cluster_name,
                "namespace": NAMESPACE,
                "user": "target-acceptance",
            },
            "name": context_name,
        }],
        "current-context": context_name,
        "kind": "Config",
        "preferences": {},
        "users": [{"name": "target-acceptance", "user": {"token": token}}],
    }
    return json.dumps(document, ensure_ascii=True, separators=(",", ":"), sort_keys=True).encode("utf-8") + b"\n"

def render_manifest(client: acceptance.KubectlClient, manifest_bytes: bytes) -> dict[str, Any]:
    documents = [
        document.strip() + b"\n"
        for document in re.split(rb"(?m)^---[ \t]*\n", manifest_bytes)
        if document.strip()
    ]
    if len(documents) != len(RESOURCE_SPECS):
        fail("rbac-manifest-invalid", "Reviewed RBAC source must contain exactly five YAML documents.")
    items = [
        kubectl_json_input(
            client,
            ["create", "--dry-run=client", "--filename=-", "--output=json"],
            document,
            category="rbac-manifest-invalid",
        )
        for document in documents
    ]
    return {"apiVersion": "v1", "items": items, "kind": "List", "metadata": {}}


def bootstrap_with_client(
    client: acceptance.KubectlClient,
    args: argparse.Namespace,
    snapshot: InputSnapshot,
) -> dict[str, Any]:
    if snapshot.manifest_bytes is None:
        raise ValueError("Bootstrap requires the reviewed RBAC manifest snapshot.")
    create_attempted = False
    uids: dict[ResourceSpec, str] | None = None
    try:
        try:
            resolved = client.resolved_kubeconfig()
        except acceptance.AcceptanceError as error:
            raise LifecycleError(error.category, str(error)) from error
        cluster = validate_bootstrap_kubeconfig(resolved, args.context)
        rendered = render_manifest(client, snapshot.manifest_bytes)
        annotated = annotate_manifest(rendered, args.run_id)
        ensure_fixed_objects_absent(client)

        create_attempted = True
        kubectl_run(
            client,
            ["create", "--filename=-", "--output=name"],
            category="identity-create-failed",
            input_bytes=annotated,
            maximum_stdout_bytes=16 * 1024,
        )
        uids = discover_created_objects(client, args.run_id)
        receipt = build_receipt(args, uids)
        receipt_bytes = (
            json.dumps(receipt, ensure_ascii=True, separators=(",", ":"), sort_keys=True).encode("utf-8")
            + b"\n"
        )
        if len(receipt_bytes) > MAX_RECEIPT_BYTES:
            fail("receipt-invalid", "Identity receipt exceeds the reviewed size bound.")
        write_state_file(args.receipt, receipt_bytes, "identity receipt")

        token_content = kubectl_run(
            client,
            [
                "create", "token", SERVICE_ACCOUNT,
                "--namespace", NAMESPACE,
                f"--audience={args.token_audience}",
                f"--duration={TOKEN_DURATION}",
            ],
            category="token-request-failed",
            maximum_stdout_bytes=acceptance.MAX_STATIC_TOKEN_BYTES + 2,
        )
        try:
            token = client._decode_text(token_content, "token-request-failed").strip()
            acceptance.audit_static_jwt(token, args.token_audience)
        except acceptance.AcceptanceError as error:
            raise LifecycleError(error.category, str(error)) from error
        write_state_file(
            args.acceptance_kubeconfig,
            acceptance_kubeconfig(cluster, args.context, token),
            "acceptance kubeconfig",
        )
        return {
            "schema": RECEIPT_SCHEMA,
            "runId": args.run_id,
            "context": args.context,
            "namespace": NAMESPACE,
            "resources": len(RESOURCE_SPECS),
            "tokenDuration": TOKEN_DURATION,
        }
    except Exception as error:
        rollback_errors: list[Exception] = []
        if create_attempted:
            try:
                cleanup_resources(client, args.run_id, uids)
            except Exception as cleanup_error:
                rollback_errors.append(cleanup_error)
        try:
            safe_unlink_state_file(args.acceptance_kubeconfig, "acceptance kubeconfig")
        except Exception as cleanup_error:
            rollback_errors.append(cleanup_error)
        if not rollback_errors:
            try:
                safe_unlink_state_file(args.receipt, "identity receipt")
            except Exception as cleanup_error:
                rollback_errors.append(cleanup_error)
        if rollback_errors:
            raise LifecycleError(
                "rollback-failed",
                "Bootstrap failed and exact best-effort identity rollback did not complete.",
            ) from error
        if isinstance(error, LifecycleError):
            raise
        if isinstance(error, acceptance.AcceptanceError):
            raise LifecycleError(error.category, str(error)) from error
        raise LifecycleError("internal-failure", "Identity bootstrap failed closed.") from error


def cleanup_with_client(client: acceptance.KubectlClient, args: argparse.Namespace) -> dict[str, Any]:
    try:
        resolved = client.resolved_kubeconfig()
    except acceptance.AcceptanceError as error:
        raise LifecycleError(error.category, str(error)) from error
    validate_bootstrap_kubeconfig(resolved, args.context)
    receipt = read_receipt(args.receipt, args.run_id)
    expected_uids: dict[ResourceSpec, str] | None = None
    if receipt is not None:
        document, expected_uids = receipt
        inputs = document["inputs"]
        if (
            document["context"] != args.context
            or inputs["kubectlSha256"] != args.kubectl_sha256
            or inputs["bootstrapKubeconfigSha256"] != args.bootstrap_kubeconfig_sha256
        ):
            fail("receipt-invalid", "Cleanup inputs differ from the durable identity receipt.")

    result: dict[str, Any] | None = None
    resource_error: Exception | None = None
    try:
        result = cleanup_resources(client, args.run_id, expected_uids)
    except Exception as error:
        resource_error = error
    state_error: Exception | None = None
    try:
        safe_unlink_state_file(args.acceptance_kubeconfig, "acceptance kubeconfig")
    except Exception as error:
        state_error = error
    if resource_error is not None:
        if isinstance(resource_error, LifecycleError):
            raise resource_error
        if isinstance(resource_error, acceptance.AcceptanceError):
            raise LifecycleError(resource_error.category, str(resource_error)) from resource_error
        raise LifecycleError("identity-cleanup-failed", "Identity cleanup failed closed.") from resource_error
    if state_error is not None:
        if isinstance(state_error, LifecycleError):
            raise state_error
        raise LifecycleError("state-cleanup-failed", "Acceptance kubeconfig cleanup failed closed.") from state_error
    safe_unlink_state_file(args.receipt, "identity receipt")
    if result is None:
        raise LifecycleError("internal-failure", "Identity cleanup produced no result.")
    return result


def add_common_arguments(parser: argparse.ArgumentParser) -> None:
    parser.add_argument("--kubectl", required=True, type=Path)
    parser.add_argument("--kubectl-sha256", required=True)
    parser.add_argument("--bootstrap-kubeconfig", required=True, type=Path)
    parser.add_argument("--bootstrap-kubeconfig-sha256", required=True)
    parser.add_argument("--context", required=True)
    parser.add_argument("--run-id", required=True)
    parser.add_argument("--receipt", required=True, type=Path)
    parser.add_argument("--acceptance-kubeconfig", required=True, type=Path)


def parser() -> argparse.ArgumentParser:
    value = argparse.ArgumentParser(description=__doc__)
    subparsers = value.add_subparsers(dest="command", required=True)
    bootstrap = subparsers.add_parser("bootstrap", help="Create the dedicated identity and short-lived kubeconfig.")
    add_common_arguments(bootstrap)
    bootstrap.add_argument("--rbac-manifest", required=True, type=Path)
    bootstrap.add_argument("--rbac-manifest-sha256", required=True)
    bootstrap.add_argument("--token-audience", required=True)
    cleanup = subparsers.add_parser("cleanup", help="Delete only resources bound to one Gate run ID.")
    add_common_arguments(cleanup)
    return value

def validate_arguments(args: argparse.Namespace) -> Path:
    args.run_id = canonical_run_id(args.run_id)
    checked_digest(args.kubectl_sha256, "kubectl SHA-256")
    checked_digest(args.bootstrap_kubeconfig_sha256, "bootstrap kubeconfig SHA-256")
    context = bounded_string(args.context, 512, "input-invalid", "Kubernetes context")
    if any(character.isspace() for character in context):
        fail("input-invalid", "Kubernetes context must not contain whitespace.")
    paths = [args.receipt, args.acceptance_kubeconfig]
    parent = require_safe_parent(paths)
    inputs = {args.kubectl, args.bootstrap_kubeconfig}
    if args.command == "bootstrap":
        checked_digest(args.rbac_manifest_sha256, "RBAC manifest SHA-256")
        inputs.add(args.rbac_manifest)
        audience = bounded_string(
            args.token_audience,
            acceptance.MAX_TOKEN_AUDIENCE_BYTES,
            "input-invalid",
            "service-account token audience",
        )
        if any(character.isspace() for character in audience):
            fail("input-invalid", "Service-account token audience must not contain whitespace.")
        for path, label in (
            (args.receipt, "identity receipt"),
            (args.acceptance_kubeconfig, "acceptance kubeconfig"),
        ):
            if os.path.lexists(path):
                fail("output-exists", f"{label} already exists; overwrite is forbidden.")
    if any(path in inputs for path in paths):
        fail("output-unsafe", "Lifecycle state paths must not alias reviewed input files.")
    return parent


def run_with_private_client(
    args: argparse.Namespace,
    snapshot: InputSnapshot,
    parent: Path,
) -> dict[str, Any]:
    private_snapshot = acceptance.LocalInputSnapshot(
        kubectl_bytes=snapshot.kubectl_bytes,
        kubeconfig_bytes=snapshot.kubeconfig_bytes,
        kubectl_name=snapshot.kubectl_name,
    )
    try:
        runtime = acceptance.create_private_runtime(parent, private_snapshot)
    except acceptance.AcceptanceError as error:
        raise LifecycleError(error.category, str(error)) from error
    client: acceptance.KubectlClient | None = None
    result: dict[str, Any] | None = None
    action_error: Exception | None = None
    try:
        client = acceptance.KubectlClient(
            runtime.kubectl,
            runtime.kubeconfig,
            runtime.cache,
            args.context,
            NAMESPACE,
        )
        if args.command == "bootstrap":
            result = bootstrap_with_client(client, args, snapshot)
        else:
            result = cleanup_with_client(client, args)
    except Exception as error:
        action_error = error
    runtime_error: Exception | None = None
    try:
        if client is not None:
            client.close()
    except Exception as error:
        runtime_error = error
    try:
        acceptance.cleanup_private_runtime(runtime)
    except Exception as error:
        if runtime_error is None:
            runtime_error = error
    if runtime_error is not None:
        if isinstance(runtime_error, acceptance.AcceptanceError):
            raise LifecycleError(runtime_error.category, str(runtime_error)) from runtime_error
        raise LifecycleError("runtime-cleanup-failed", "Private lifecycle runtime cleanup failed closed.") from runtime_error
    if action_error is not None:
        if isinstance(action_error, LifecycleError):
            raise action_error
        if isinstance(action_error, acceptance.AcceptanceError):
            raise LifecycleError(action_error.category, str(action_error)) from action_error
        raise LifecycleError("internal-failure", "Identity lifecycle operation failed closed.") from action_error
    if result is None:
        raise LifecycleError("internal-failure", "Identity lifecycle operation produced no result.")
    return result


def main() -> int:
    args = parser().parse_args()
    try:
        require_production_platform()
        parent = validate_arguments(args)
        snapshot = snapshot_inputs(args, include_manifest=args.command == "bootstrap")
        result = run_with_private_client(args, snapshot, parent)
    except LifecycleError as error:
        print(f"Kubernetes target-acceptance identity failed [{error.category}]: {error}", file=sys.stderr)
        return 1
    except (OSError, UnicodeError, ValueError, json.JSONDecodeError) as error:
        print("Kubernetes target-acceptance identity failed [internal-failure].", file=sys.stderr)
        return 1
    print(json.dumps(result, ensure_ascii=True, separators=(",", ":"), sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())