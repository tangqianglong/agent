#!/usr/bin/env python3
"""Validate low-sensitivity evidence from a target Kubernetes acceptance run."""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import ipaddress
import json
import os
import re
import stat
import sys
import urllib.parse
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import kubernetes_network_policy_contract as network_policy_contract

SCHEMA = "coding-agent-kubernetes-target-acceptance/v10"
EVIDENCE_NAME = "target-acceptance-evidence.json"
SIDECAR_NAME = f"{EVIDENCE_NAME}.sha256"
TOKEN_DOMAIN = SCHEMA
CONFIG_MAP_DIGEST_DOMAIN = "coding-agent-kubernetes-configmap-data/v1"
EXPECTED_ACCEPTANCE_SUBJECT = (
    "system:serviceaccount:coding-agent-system:coding-agent-target-acceptance"
)
EXPECTED_ACCEPTANCE_GROUPS = frozenset({
    "system:authenticated",
    "system:serviceaccounts",
    "system:serviceaccounts:coding-agent-system",
})
SERVICE_ACCOUNT_CREDENTIAL_ID_KEY = "authentication.kubernetes.io/credential-id"
MAX_EVIDENCE_BYTES = 2 * 1024 * 1024
MAX_SIDECAR_BYTES = 256
SHA256_HEX = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
SHA256_TOKEN = re.compile(r"^sha256:[0-9a-f]{64}$", re.ASCII)
DIGEST_IMAGE = re.compile(r"^[^\s@]+@sha256:[0-9a-f]{64}$", re.ASCII)
SOURCE_COMMIT = re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$", re.ASCII)
DNS_NAME = re.compile(r"^[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?$", re.ASCII)
ROUTE_SECRET = re.compile(r"^coding-agent-deployment-route-v[a-z0-9][a-z0-9.-]{2,62}$", re.ASCII)
DOCKER_TLS_SECRET = re.compile(r"^coding-agent-docker-client-tls-v[a-z0-9][a-z0-9.-]{2,62}$", re.ASCII)
OTLP_TLS_SECRET = re.compile(
    r"^coding-agent-(?:api|worker)-otlp-client-tls-v[a-z0-9][a-z0-9.-]{2,62}$",
    re.ASCII,
)
KUBERNETES_VERSION = re.compile(r"^v1\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.-]+)?$", re.ASCII)
FAILURE_CATEGORY = re.compile(r"^[a-z][a-z0-9-]{0,62}$", re.ASCII)
DNS_LABEL = re.compile(r"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", re.ASCII)
CSI_PROVISIONER = re.compile(
    r"^(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+"
    r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$",
    re.ASCII,
)
WORKSPACE_STORAGE_CLASS_NAME = "coding-agent-workspace-rwop"

API_CHECKS = frozenset({
    "configuration", "job-store", "conversation-store", "action-journal",
    "submission-admission",
})
WORKER_CHECKS = frozenset({
    "configuration", "job-store", "conversation-store", "action-journal",
    "deployment-route", "developer-session-cleanup", "docker-daemon",
})
LIVENESS_CHECKS = frozenset({"self"})
REQUIRED_NETWORK_POLICIES = network_policy_contract.REQUIRED_NETWORK_POLICIES
LIMITATIONS = (
    "This evidence is a read-only snapshot plus API-server-to-Pod proxy health verification.",
    "It verifies the live PVC and StorageClass API objects but does not prove CSI enforcement, attach, detach/reattach, failover, the external ingress path, kubelet probe transport, or every production CNI path.",
    "It does not replace destructive staging tests for Pod kill, eviction, node failure, SQL failover, Docker failure, or OTLP backpressure.",
    "Authorization is evaluated only for the enumerated effective-subject checks at snapshot time; protected CI identity provenance remains required.",
    "Container imageID is recorded only as a token because a runtime platform digest need not equal a multi-platform index digest.",
    "The SHA-256 sidecar detects accidental drift only; protected CI artifact storage and authenticated provenance remain required.",
)
FORBIDDEN_FIELD_NAMES = frozenset({
    "command", "correlationid", "description", "healthbody", "kubeconfig",
    "message", "nodename", "podname", "rawbody", "secretname", "stderr", "stdout",
})


@dataclass(frozen=True)
class PermissionCheck:
    verb: str
    resource: str
    name: str | None = None
    subresource: str | None = None
    namespaced: bool = True


REQUIRED_PERMISSIONS = (
    PermissionCheck("get", "namespaces", "kube-system", namespaced=False),
    PermissionCheck("get", "namespaces", "coding-agent-system", namespaced=False),
    PermissionCheck("get", "deployments.apps", "coding-agent-api"),
    PermissionCheck("get", "deployments.apps", "coding-agent-worker"),
    PermissionCheck("get", "horizontalpodautoscalers.autoscaling", "coding-agent-api"),
    PermissionCheck("list", "deployments.apps"),
    PermissionCheck("watch", "deployments.apps"),
    PermissionCheck("get", "replicasets.apps"),
    PermissionCheck("list", "replicasets.apps"),
    PermissionCheck("watch", "replicasets.apps"),
    PermissionCheck("get", "pods"),
    PermissionCheck("list", "pods"),
    PermissionCheck("watch", "pods"),
    PermissionCheck("get", "pods", subresource="proxy"),
    PermissionCheck("get", "services", "coding-agent"),
    PermissionCheck("get", "services", "coding-agent-docker-sandbox"),
    PermissionCheck("get", "endpointslices.discovery.k8s.io"),
    PermissionCheck("list", "endpointslices.discovery.k8s.io"),
    PermissionCheck("watch", "endpointslices.discovery.k8s.io"),
    PermissionCheck("get", "poddisruptionbudgets.policy", "coding-agent-api"),
    PermissionCheck("get", "poddisruptionbudgets.policy", "coding-agent-worker"),
    PermissionCheck("get", "networkpolicies.networking.k8s.io"),
    PermissionCheck("list", "networkpolicies.networking.k8s.io"),
    PermissionCheck("watch", "networkpolicies.networking.k8s.io"),
    PermissionCheck("get", "events"),
    PermissionCheck("get", "persistentvolumeclaims", "coding-agent-workspace"),
    PermissionCheck(
        "get",
        "storageclasses.storage.k8s.io",
        WORKSPACE_STORAGE_CLASS_NAME,
        namespaced=False,
    ),
    PermissionCheck("list", "events"),
    PermissionCheck("watch", "events"),
    PermissionCheck("get", "configmaps", "coding-agent-config"),
    PermissionCheck("get", "configmaps", "coding-agent-api-config"),
    PermissionCheck("get", "configmaps", "coding-agent-worker-config"),
)
FORBIDDEN_PERMISSIONS = tuple(
    PermissionCheck(verb, resource)
    for resource in (
        "secrets", "serviceaccounts", "deployments.apps", "replicasets.apps", "pods",
        "services", "endpoints", "configmaps", "endpointslices.discovery.k8s.io",
        "networkpolicies.networking.k8s.io", "poddisruptionbudgets.policy",
        "horizontalpodautoscalers.autoscaling", "events",
        "persistentvolumeclaims",
        "roles.rbac.authorization.k8s.io", "rolebindings.rbac.authorization.k8s.io",
    )
    for verb in ("create", "patch", "update", "delete", "deletecollection")
) + (
    *(PermissionCheck(verb, "namespaces", namespaced=False)
      for verb in ("create", "patch", "update", "delete", "deletecollection")),
    *(PermissionCheck(verb, "namespaces", name, namespaced=False)
      for name in ("kube-system", "coding-agent-system")
      for verb in ("patch", "update", "delete")),
    *(PermissionCheck(verb, resource, namespaced=False)
      for resource in (
          "clusterroles.rbac.authorization.k8s.io",
          "clusterrolebindings.rbac.authorization.k8s.io",
      )
      for verb in ("create", "patch", "update", "delete", "deletecollection")),
    PermissionCheck("get", "persistentvolumeclaims"),
    PermissionCheck("list", "persistentvolumeclaims"),
    PermissionCheck("watch", "persistentvolumeclaims"),
    *(PermissionCheck(verb, "storageclasses.storage.k8s.io", namespaced=False)
      for verb in (
          "get", "list", "watch", "create", "patch", "update", "delete",
          "deletecollection",
      )),
    PermissionCheck("get", "secrets"),
    PermissionCheck("list", "secrets"),
    PermissionCheck("watch", "secrets"),
    PermissionCheck("create", "serviceaccounts", subresource="token"),
    PermissionCheck("create", "pods", subresource="exec"),
    PermissionCheck("create", "pods", subresource="attach"),
    PermissionCheck("create", "pods", subresource="portforward"),
    PermissionCheck("create", "pods", subresource="eviction"),
    PermissionCheck("get", "pods", subresource="log"),
    PermissionCheck("patch", "deployments.apps", subresource="scale"),
    PermissionCheck("update", "deployments.apps", subresource="scale"),
    PermissionCheck("escalate", "roles.rbac.authorization.k8s.io"),
    PermissionCheck("bind", "roles.rbac.authorization.k8s.io"),
    PermissionCheck("escalate", "clusterroles.rbac.authorization.k8s.io", namespaced=False),
    PermissionCheck("bind", "clusterroles.rbac.authorization.k8s.io", namespaced=False),
    PermissionCheck("impersonate", "users", namespaced=False),
    PermissionCheck("impersonate", "groups", namespaced=False),
    PermissionCheck("impersonate", "serviceaccounts", namespaced=False),
)


@dataclass(frozen=True)
class EvidenceExpectations:
    context: str
    namespace: str
    kube_system_uid: str
    namespace_uid: str
    application_image: str
    sandbox_image: str
    route_secret: str
    docker_client_tls_secret: str
    api_otlp_client_tls_secret: str
    worker_otlp_client_tls_secret: str
    source_commit: str
    change_id: str
    api_replicas: int
    worker_replicas: int
    kubectl_sha256: str
    api_server: str
    cluster_ca_sha256: str
    client_version: str
    server_version: str
    shared_config_sha256: str
    api_config_sha256: str
    worker_config_sha256: str
    network_policy_specs_sha256: str
    workspace_csi_provisioner: str
    workspace_storage_class_uid: str


def fail(message: str) -> None:
    raise ValueError(message)


def require_production_platform() -> None:
    if os.name != "posix" or not sys.platform.startswith("linux"):
        fail("Target acceptance evidence validation requires a dedicated Linux runner with private POSIX permissions.")


def strict_json_bytes(content: bytes) -> object:
    def reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                fail("Target acceptance evidence contains a duplicate JSON property.")
            result[key] = value
        return result

    try:
        return json.loads(content.decode("utf-8"), object_pairs_hook=reject_duplicate_keys)
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise ValueError("Target acceptance evidence must be valid UTF-8 JSON.") from error


def has_reparse_point(metadata: os.stat_result) -> bool:
    marker = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    return bool(marker and getattr(metadata, "st_file_attributes", 0) & marker)


def stable_file_identity(metadata: os.stat_result) -> tuple[int, int, int, int, int, int]:
    return (
        metadata.st_dev,
        metadata.st_ino,
        stat.S_IFMT(metadata.st_mode),
        metadata.st_size,
        metadata.st_mtime_ns,
        metadata.st_ctime_ns,
    )


def stable_node_identity(metadata: os.stat_result) -> tuple[int, int, int]:
    return metadata.st_dev, metadata.st_ino, stat.S_IFMT(metadata.st_mode)


def stable_read_regular_file(path: Path, maximum_bytes: int) -> tuple[str, bytes, os.stat_result]:
    try:
        before = os.lstat(path)
    except OSError as error:
        raise ValueError(f"Evidence path could not be inspected: {path}") from error
    if not stat.S_ISREG(before.st_mode) or has_reparse_point(before) or before.st_nlink != 1:
        fail(f"Evidence path must be a regular, non-reparse, singly linked file: {path}")
    if before.st_size <= 0 or before.st_size > maximum_bytes:
        fail(f"Evidence path has an invalid size: {path}")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor: int | None = None
    try:
        descriptor = os.open(path, flags)
        opened = os.fstat(descriptor)
        if stable_node_identity(opened) != stable_node_identity(before):
            fail(f"Evidence path changed before its stable read: {path}")
        if not stat.S_ISREG(opened.st_mode) or opened.st_size <= 0 or opened.st_size > maximum_bytes:
            fail(f"Evidence path has an invalid size or type: {path}")
        chunks: list[bytes] = []
        total = 0
        while True:
            chunk = os.read(descriptor, min(1024 * 1024, maximum_bytes + 1 - total))
            if not chunk:
                break
            chunks.append(chunk)
            total += len(chunk)
            if total > maximum_bytes:
                fail(f"Evidence path has an invalid size: {path}")
        after_handle = os.fstat(descriptor)
    except ValueError:
        raise
    except OSError as error:
        raise ValueError(f"Evidence path could not be read safely: {path}") from error
    finally:
        if descriptor is not None:
            os.close(descriptor)
    try:
        after_path = os.lstat(path)
    except OSError as error:
        raise ValueError(f"Evidence path changed during its stable read: {path}") from error
    if (
        stable_file_identity(after_handle) != stable_file_identity(opened)
        or stable_file_identity(after_path) != stable_file_identity(before)
        or stable_node_identity(after_path) != stable_node_identity(opened)
        or has_reparse_point(after_path)
        or after_path.st_nlink != 1
    ):
        fail(f"Evidence path changed during its stable read: {path}")
    content = b"".join(chunks)
    if len(content) != opened.st_size:
        fail(f"Evidence path changed during its stable read: {path}")
    return hashlib.sha256(content).hexdigest(), content, opened


def pseudonym(label: str, value: str) -> str:
    payload = f"{TOKEN_DOMAIN}\0{label}\0{value}".encode("utf-8")
    return f"sha256:{hashlib.sha256(payload).hexdigest()}"


def config_map_data_sha256(name: str, data: dict[str, str]) -> str:
    if not DNS_NAME.fullmatch(name):
        fail("ConfigMap digest name must be a canonical DNS name.")
    if not isinstance(data, dict) or not all(
        isinstance(key, str) and isinstance(value, str)
        for key, value in data.items()
    ):
        fail("ConfigMap digest data must be a JSON object containing only string keys and values.")
    canonical = json.dumps(
        data,
        ensure_ascii=False,
        separators=(",", ":"),
        sort_keys=True,
    ).encode("utf-8")
    payload = CONFIG_MAP_DIGEST_DOMAIN.encode("ascii") + b"\0" + name.encode("ascii") + b"\0" + canonical
    return hashlib.sha256(payload).hexdigest()


def validate_api_server(value: str) -> None:
    if not value or len(value) > 2048:
        fail("Expected Kubernetes API server must contain between 1 and 2048 characters.")
    if any(ord(character) < 0x21 or ord(character) == 0x7F for character in value):
        fail("Expected Kubernetes API server must not contain whitespace or control characters.")
    try:
        parsed = urllib.parse.urlsplit(value)
        port = parsed.port
    except ValueError as error:
        raise ValueError("Expected Kubernetes API server is not a canonical HTTPS URL.") from error
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or parsed.username is not None
        or parsed.password is not None
        or parsed.path
        or parsed.query
        or parsed.fragment
    ):
        fail("Expected Kubernetes API server must be a canonical HTTPS origin without credentials, path, query, or fragment.")
    host = parsed.hostname
    if host != host.lower() or "%" in host:
        fail("Expected Kubernetes API server host must use canonical lower-case form without a zone identifier.")
    try:
        ipaddress.ip_address(host)
    except ValueError:
        labels = host.split(".")
        if len(host) > 253 or not labels or any(not DNS_LABEL.fullmatch(label) for label in labels):
            fail("Expected Kubernetes API server host must be a canonical IP address or lower-case DNS name.")
    if port is not None and not 1 <= port <= 65535:
        fail("Expected Kubernetes API server port is outside the valid range.")
    host_literal = f"[{host}]" if ":" in host else host
    canonical = f"https://{host_literal}" + (f":{port}" if port is not None else "")
    if value != canonical:
        fail("Expected Kubernetes API server must use one exact canonical HTTPS origin spelling.")


def validate_expectations(value: EvidenceExpectations) -> None:
    if not value.context or len(value.context) > 512:
        fail("Expected context must contain between 1 and 512 characters.")
    if any(ord(character) < 0x20 or ord(character) == 0x7F for character in value.context):
        fail("Expected context must not contain control characters.")
    if value.namespace != "coding-agent-system" or not DNS_NAME.fullmatch(value.namespace):
        fail("Expected namespace must be exactly coding-agent-system for the reviewed production manifests.")
    for label, raw in (
        ("kube-system UID", value.kube_system_uid),
        ("namespace UID", value.namespace_uid),
        ("workspace StorageClass UID", value.workspace_storage_class_uid),
    ):
        try:
            parsed = uuid.UUID(raw)
        except ValueError as error:
            raise ValueError(f"Expected {label} must be a canonical UUID.") from error
        if str(parsed) != raw:
            fail(f"Expected {label} must use canonical lower-case UUID form.")
    for label, image in (("application image", value.application_image), ("sandbox image", value.sandbox_image)):
        if not DIGEST_IMAGE.fullmatch(image):
            fail(f"Expected {label} must be an exact OCI sha256 digest reference.")
        if image.endswith("@sha256:" + "0" * 64):
            fail(f"Expected {label} cannot use the fail-closed zero digest placeholder.")
    if value.application_image == value.sandbox_image:
        fail("Application and sandbox images must be independently digest-pinned subjects.")
    if not ROUTE_SECRET.fullmatch(value.route_secret) or value.route_secret.endswith("-v0000"):
        fail("Expected deployment-route Secret must be a non-placeholder versioned object name.")
    if (
        not DOCKER_TLS_SECRET.fullmatch(value.docker_client_tls_secret)
        or value.docker_client_tls_secret.endswith("-v0000")
    ):
        fail("Expected Docker client TLS Secret must be a non-placeholder versioned object name.")
    for role, secret in (
        ("api", value.api_otlp_client_tls_secret),
        ("worker", value.worker_otlp_client_tls_secret),
    ):
        if (
            not OTLP_TLS_SECRET.fullmatch(secret)
            or not secret.startswith(f"coding-agent-{role}-otlp-client-tls-v")
            or secret.endswith("-v0000")
        ):
            fail(
                f"Expected {role.upper()} OTLP client TLS Secret must be a role-specific, "
                "non-placeholder versioned object name."
            )
    if value.api_otlp_client_tls_secret == value.worker_otlp_client_tls_secret:
        fail("Expected API and Worker OTLP client TLS Secrets must be distinct identities.")
    if not SOURCE_COMMIT.fullmatch(value.source_commit) or set(value.source_commit) == {"0"}:
        fail("Expected source commit must be a non-zero lower-case 40- or 64-hex object ID.")
    if not value.change_id or len(value.change_id) > 256:
        fail("Change ID must contain between 1 and 256 characters.")
    if any(ord(character) < 0x20 or ord(character) == 0x7F for character in value.change_id):
        fail("Change ID must not contain control characters.")
    if not 2 <= value.api_replicas <= 8:
        fail("Expected API replicas must be within the reviewed HPA range 2 through 8.")
    if value.worker_replicas != 1:
        fail("Expected Worker replicas must be exactly 1 while workspace cleanup custody is Worker-local.")
    if (
        not CSI_PROVISIONER.fullmatch(value.workspace_csi_provisioner)
        or "." not in value.workspace_csi_provisioner
        or value.workspace_csi_provisioner.startswith(".")
        or value.workspace_csi_provisioner.endswith(".")
    ):
        fail(
            "Expected workspace CSI provisioner must be an exact lower-case DNS-like "
            "driver name containing a domain separator."
        )
    if not SHA256_HEX.fullmatch(value.kubectl_sha256) or set(value.kubectl_sha256) == {"0"}:
        fail("Expected kubectl SHA-256 must be a non-zero lower-case digest.")
    validate_api_server(value.api_server)
    if not SHA256_HEX.fullmatch(value.cluster_ca_sha256) or set(value.cluster_ca_sha256) == {"0"}:
        fail("Expected Kubernetes cluster CA SHA-256 must be a non-zero lower-case digest.")
    for label, digest in (
        ("shared ConfigMap", value.shared_config_sha256),
        ("API ConfigMap", value.api_config_sha256),
        ("Worker ConfigMap", value.worker_config_sha256),
        ("NetworkPolicy specs", value.network_policy_specs_sha256),
    ):
        if not SHA256_HEX.fullmatch(digest) or set(digest) == {"0"}:
            fail(f"Expected {label} data SHA-256 must be a non-zero lower-case digest.")
    for label, version in (("kubectl client version", value.client_version), ("Kubernetes server version", value.server_version)):
        if not KUBERNETES_VERSION.fullmatch(version):
            fail(f"Expected {label} must be an exact v1.x.y version string.")


def expectation_binding(value: EvidenceExpectations) -> dict[str, object]:
    validate_expectations(value)
    return {
        "contextToken": pseudonym("context", value.context),
        "apiServerToken": pseudonym("api-server", value.api_server),
        "clusterCaSha256": value.cluster_ca_sha256,
        "namespaceToken": pseudonym("namespace", value.namespace),
        "kubeSystemUid": value.kube_system_uid,
        "namespaceUid": value.namespace_uid,
        "applicationImage": value.application_image,
        "sandboxImage": value.sandbox_image,
        "routeSecretToken": pseudonym("route-secret", value.route_secret),
        "dockerClientTlsSecretToken": pseudonym(
            "docker-client-tls-secret",
            value.docker_client_tls_secret,
        ),
        "apiOtlpClientTlsSecretToken": pseudonym(
            "api-otlp-client-tls-secret",
            value.api_otlp_client_tls_secret,
        ),
        "workerOtlpClientTlsSecretToken": pseudonym(
            "worker-otlp-client-tls-secret",
            value.worker_otlp_client_tls_secret,
        ),
        "sharedConfigSha256": value.shared_config_sha256,
        "apiConfigSha256": value.api_config_sha256,
        "workerConfigSha256": value.worker_config_sha256,
        "networkPolicySpecsSha256": value.network_policy_specs_sha256,
        "workspaceCsiProvisionerToken": pseudonym(
            "workspace-csi-provisioner",
            value.workspace_csi_provisioner,
        ),
        "workspaceStorageClassUidToken": pseudonym(
            "workspace-storage-class-uid",
            value.workspace_storage_class_uid,
        ),
        "apiReplicas": value.api_replicas,
        "workerReplicas": value.worker_replicas,
    }


def require_mapping(value: object, context: str) -> dict[str, Any]:
    if not isinstance(value, dict) or not all(isinstance(key, str) for key in value):
        fail(f"{context} must be a JSON object with string keys.")
    return value


def require_list(value: object, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be a JSON array.")
    return value


def require_exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    observed = set(value)
    if observed != expected:
        fail(f"{context} keys differ from the fail-closed schema: missing={sorted(expected - observed)}, unexpected={sorted(observed - expected)}.")


def require_token(value: object, context: str) -> str:
    if not isinstance(value, str) or not SHA256_TOKEN.fullmatch(value):
        fail(f"{context} must be a sha256 pseudonym token.")
    return value


def require_non_negative_int(value: object, context: str) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value < 0:
        fail(f"{context} must be a non-negative integer.")
    return value


def require_positive_int(value: object, context: str) -> int:
    result = require_non_negative_int(value, context)
    if result == 0:
        fail(f"{context} must be positive.")
    return result


def validate_timestamp(value: object) -> None:
    if not isinstance(value, str) or len(value) > 64:
        fail("verifiedAtUtc must be a bounded RFC 3339 timestamp.")
    normalized = value[:-1] + "+00:00" if value.endswith("Z") else value
    try:
        parsed = dt.datetime.fromisoformat(normalized)
    except ValueError as error:
        raise ValueError("verifiedAtUtc must be a valid RFC 3339 timestamp.") from error
    if parsed.tzinfo is None or parsed.utcoffset() != dt.timedelta(0):
        fail("verifiedAtUtc must identify UTC exactly.")


def reject_sensitive_fields(value: object, path: str = "$") -> None:
    if isinstance(value, dict):
        for key, child in value.items():
            if key.lower() in FORBIDDEN_FIELD_NAMES:
                fail(f"Evidence contains forbidden sensitive field {path}.{key}.")
            reject_sensitive_fields(child, f"{path}.{key}")
    elif isinstance(value, list):
        for index, child in enumerate(value):
            reject_sensitive_fields(child, f"{path}[{index}]")
    elif isinstance(value, str):
        if "\r" in value or "\n" in value or "\x00" in value:
            fail(f"Evidence contains a control-delimited string at {path}.")
        if len(value) > 1024:
            fail(f"Evidence contains an unexpectedly long string at {path}.")

def validate_rollouts(document: object, expected: EvidenceExpectations) -> dict[str, set[str]]:
    items = require_list(document, "rollouts")
    if len(items) != 2:
        fail("rollouts must contain exactly API and Worker summaries.")
    pod_tokens: dict[str, set[str]] = {}
    roles: set[str] = set()
    for raw in items:
        item = require_mapping(raw, "rollout summary")
        require_exact_keys(item, {
            "role", "deploymentUidToken", "generation", "observedGeneration",
            "desiredReplicas", "updatedReplicas", "readyReplicas", "availableReplicas",
            "unavailableReplicas", "strategy", "podTokens", "nodeTokens", "imageIdTokens",
        }, "rollout summary")
        role = item["role"]
        if role not in ("api", "worker") or role in roles:
            fail("rollouts must contain each supported role exactly once.")
        roles.add(role)
        require_token(item["deploymentUidToken"], f"{role} deployment UID token")
        generation = require_positive_int(item["generation"], f"{role} generation")
        observed = require_positive_int(item["observedGeneration"], f"{role} observedGeneration")
        if observed < generation:
            fail(f"{role} observedGeneration is behind generation.")
        desired = expected.api_replicas if role == "api" else expected.worker_replicas
        for key in ("desiredReplicas", "updatedReplicas", "readyReplicas", "availableReplicas"):
            if item[key] != desired:
                fail(f"{role} {key} must equal the expected replica count {desired}.")
        if item["unavailableReplicas"] != 0:
            fail(f"{role} rollout must have zero unavailable replicas.")
        expected_strategy = "RollingUpdate" if role == "api" else "Recreate"
        if item["strategy"] != expected_strategy:
            fail(f"{role} rollout strategy must be {expected_strategy}.")
        tokens = require_list(item["podTokens"], f"{role} pod tokens")
        if len(tokens) != desired or len(set(tokens)) != desired:
            fail(f"{role} rollout must contain exactly {desired} unique Pod tokens.")
        pod_tokens[role] = {require_token(token, f"{role} Pod token") for token in tokens}
        node_tokens = require_list(item["nodeTokens"], f"{role} node tokens")
        for token in node_tokens:
            require_token(token, f"{role} node token")
        if role == "api" and len(set(node_tokens)) < 2:
            fail("API replicas must be observed on at least two distinct nodes.")
        if role == "worker" and not node_tokens:
            fail("Worker rollout must identify at least one node token.")
        image_ids = require_list(item["imageIdTokens"], f"{role} imageID tokens")
        if len(image_ids) != desired:
            fail(f"{role} rollout must record one imageID token per Pod.")
        for token in image_ids:
            require_token(token, f"{role} imageID token")
    return pod_tokens


def validate_health(document: object, pod_tokens: dict[str, set[str]]) -> None:
    items = require_list(document, "health")
    expected_pairs = {
        (role, pod_token, path)
        for role, tokens in pod_tokens.items()
        for pod_token in tokens
        for path in ("/health/live", "/health/ready")
    }
    observed_pairs: set[tuple[str, str, str]] = set()
    for raw in items:
        item = require_mapping(raw, "health summary")
        require_exact_keys(item, {
            "role", "podToken", "path", "httpStatus", "bodySha256", "bodyBytes",
            "elapsedMilliseconds", "checks", "publicListenerPort", "managementListenerPort",
            "publicHealthRouteRejected", "publicHealthProbeElapsedMilliseconds",
        }, "health summary")
        role = item["role"]
        pod_token = require_token(item["podToken"], "health Pod token")
        path = item["path"]
        pair = (role, pod_token, path)
        if pair not in expected_pairs or pair in observed_pairs:
            fail("Health summaries must cover each expected role/Pod/path exactly once.")
        observed_pairs.add(pair)
        if item["httpStatus"] != 200:
            fail("Successful target health evidence must contain only HTTP 200 responses.")
        if (
            item["publicListenerPort"] != 8080
            or item["managementListenerPort"] != 8081
            or item["publicHealthRouteRejected"] is not True
        ):
            fail("Health evidence must prove public-listener rejection and management-listener isolation.")
        public_elapsed = item["publicHealthProbeElapsedMilliseconds"]
        if (
            isinstance(public_elapsed, bool)
            or not isinstance(public_elapsed, (int, float))
            or not 0 <= public_elapsed <= 30000
        ):
            fail("Public health rejection probe elapsedMilliseconds is invalid.")
        if not isinstance(item["bodySha256"], str) or not SHA256_HEX.fullmatch(item["bodySha256"]):
            fail("Health body SHA-256 is invalid.")
        if not 1 <= require_positive_int(item["bodyBytes"], "health bodyBytes") <= 131072:
            fail("Health bodyBytes exceeds the bounded response contract.")
        elapsed = item["elapsedMilliseconds"]
        if isinstance(elapsed, bool) or not isinstance(elapsed, (int, float)) or not 0 <= elapsed <= 30000:
            fail("Health elapsedMilliseconds is invalid.")
        checks = require_list(item["checks"], "health checks")
        names: set[str] = set()
        for raw_check in checks:
            check = require_mapping(raw_check, "health check")
            require_exact_keys(check, {"name", "status"}, "health check")
            name = check["name"]
            if not isinstance(name, str) or name in names or check["status"] != "Healthy":
                fail("Health checks must have unique names and Healthy status.")
            names.add(name)
        expected_checks = LIVENESS_CHECKS if path == "/health/live" else API_CHECKS if role == "api" else WORKER_CHECKS
        if names != expected_checks:
            fail(f"{role} {path} check names differ from the reviewed contract.")
    if observed_pairs != expected_pairs:
        fail("Health summaries are incomplete.")


def validate_horizontal_pod_autoscaler(document: object, expected: EvidenceExpectations) -> None:
    hpa = require_mapping(document, "horizontalPodAutoscaler")
    require_exact_keys(
        hpa,
        {
            "generation", "observedGeneration", "minReplicas", "maxReplicas",
            "currentReplicas", "desiredReplicas", "currentCpuAverageUtilization",
            "targetCpuAverageUtilization", "ableToScale", "scalingActive", "scalingLimited",
        },
        "horizontalPodAutoscaler",
    )
    generation = require_positive_int(hpa["generation"], "HPA generation")
    if require_positive_int(hpa["observedGeneration"], "HPA observedGeneration") < generation:
        fail("HorizontalPodAutoscaler status is stale.")
    if hpa["minReplicas"] != 2 or hpa["maxReplicas"] != 8:
        fail("HorizontalPodAutoscaler replica bounds differ from the reviewed contract.")
    if hpa["currentReplicas"] != expected.api_replicas or hpa["desiredReplicas"] != expected.api_replicas:
        fail("HorizontalPodAutoscaler replica status differs from the expected stable API rollout.")
    require_non_negative_int(hpa["currentCpuAverageUtilization"], "HPA current CPU utilization")
    if hpa["targetCpuAverageUtilization"] != 65:
        fail("HorizontalPodAutoscaler CPU target differs from the reviewed contract.")
    if hpa["ableToScale"] is not True or hpa["scalingActive"] is not True:
        fail("HorizontalPodAutoscaler has not proved an active metrics-backed scaling loop.")
    if not isinstance(hpa["scalingLimited"], bool):
        fail("HorizontalPodAutoscaler scalingLimited must be a boolean condition summary.")


def validate_passed_document(document: dict[str, Any], expected: EvidenceExpectations) -> None:
    require_exact_keys(document, {
        "schema", "result", "verifiedAtUtc", "sourceCommit", "changeIdSha256",
        "binding", "cluster", "authorization", "configuration", "rollouts", "services",
        "workspaceVolume", "horizontalPodAutoscaler", "podDisruptionBudgets",
        "networkPolicies", "warnings", "health", "limitations",
    }, "target acceptance evidence")
    if document["schema"] != SCHEMA or document["result"] != "passed":
        fail("Target acceptance evidence is not a successful supported-schema document.")
    validate_timestamp(document["verifiedAtUtc"])
    if document["sourceCommit"] != expected.source_commit:
        fail("Target acceptance source commit differs from the expected release source.")
    if document["changeIdSha256"] != hashlib.sha256(expected.change_id.encode("utf-8")).hexdigest():
        fail("Target acceptance change ID binding differs from the expected change.")
    if require_mapping(document["binding"], "binding") != expectation_binding(expected):
        fail("Target acceptance expectation binding differs from the requested target.")

    cluster = require_mapping(document["cluster"], "cluster")
    require_exact_keys(cluster, {
        "kubectlSha256", "clientVersion", "serverVersion", "apiServerToken",
        "clusterCaSha256", "kubeconfigStaticTokenVerified", "podSecurityVerified",
    }, "cluster")
    if cluster != {
        "kubectlSha256": expected.kubectl_sha256,
        "clientVersion": expected.client_version,
        "serverVersion": expected.server_version,
        "apiServerToken": pseudonym("api-server", expected.api_server),
        "clusterCaSha256": expected.cluster_ca_sha256,
        "kubeconfigStaticTokenVerified": True,
        "podSecurityVerified": True,
    }:
        fail("Cluster toolchain or Pod Security evidence differs from expectations.")

    authorization = require_mapping(document["authorization"], "authorization")
    require_exact_keys(authorization, {
        "subjectToken", "subjectGroupsVerified", "credentialIdVerified", "requiredChecks",
        "forbiddenChecks", "leastPrivilegeVerified",
    }, "authorization")
    if authorization != {
        "subjectToken": pseudonym("acceptance-subject", EXPECTED_ACCEPTANCE_SUBJECT),
        "subjectGroupsVerified": True,
        "credentialIdVerified": True,
        "requiredChecks": len(REQUIRED_PERMISSIONS),
        "forbiddenChecks": len(FORBIDDEN_PERMISSIONS),
        "leastPrivilegeVerified": True,
    }:
        fail("Acceptance identity authorization evidence is incomplete.")

    configuration = require_mapping(document["configuration"], "configuration")
    require_exact_keys(configuration, {
        "productionEnvironment", "sqlBackedStores", "readinessDeadlineSeconds",
        "otlpExporterRequired", "otlpMutualTlsRequired", "sandboxImageVerified",
        "reviewedConfigDigestsVerified",
    }, "configuration")
    if configuration != {
        "productionEnvironment": True,
        "sqlBackedStores": True,
        "readinessDeadlineSeconds": 6,
        "otlpExporterRequired": True,
        "otlpMutualTlsRequired": True,
        "sandboxImageVerified": True,
        "reviewedConfigDigestsVerified": True,
    }:
        fail("Live production ConfigMap summary differs from the reviewed contract.")

    workspace = require_mapping(document["workspaceVolume"], "workspaceVolume")
    require_exact_keys(
        workspace,
        {
            "claimUidToken", "storageClassName", "storageClassUidToken",
            "provisionerToken", "accessMode", "volumeMode", "phase",
            "volumeBindingMode", "reclaimPolicy", "allowVolumeExpansion",
            "volumeBindingVerified", "exclusivePodCustodyVerified",
        },
        "workspaceVolume",
    )
    require_token(workspace["claimUidToken"], "workspace volume claim UID token")
    require_token(workspace["storageClassUidToken"], "workspace StorageClass UID token")
    require_token(workspace["provisionerToken"], "workspace CSI provisioner token")
    if {
        key: value
        for key, value in workspace.items()
        if key not in {"claimUidToken", "storageClassUidToken", "provisionerToken"}
    } != {
        "storageClassName": WORKSPACE_STORAGE_CLASS_NAME,
        "accessMode": "ReadWriteOncePod",
        "volumeMode": "Filesystem",
        "phase": "Bound",
        "volumeBindingMode": "WaitForFirstConsumer",
        "reclaimPolicy": "Retain",
        "allowVolumeExpansion": True,
        "volumeBindingVerified": True,
        "exclusivePodCustodyVerified": True,
    }:
        fail("Live workspace volume summary differs from the reviewed StorageClass and exclusive-Pod custody contract.")
    if workspace["provisionerToken"] != pseudonym(
        "workspace-csi-provisioner",
        expected.workspace_csi_provisioner,
    ):
        fail("Live workspace CSI provisioner evidence differs from the approved release input.")
    if workspace["storageClassUidToken"] != pseudonym(
        "workspace-storage-class-uid",
        expected.workspace_storage_class_uid,
    ):
        fail("Live workspace StorageClass UID evidence differs from the approved release input.")

    pod_tokens = validate_rollouts(document["rollouts"], expected)
    validate_horizontal_pod_autoscaler(document["horizontalPodAutoscaler"], expected)
    services = require_mapping(document["services"], "services")
    require_exact_keys(services, {"apiSelectorVerified", "apiEndpointPodTokens", "sandboxReadyEndpointCount"}, "services")
    if services["apiSelectorVerified"] is not True:
        fail("API Service selector was not verified.")
    endpoint_tokens = require_list(services["apiEndpointPodTokens"], "API endpoint Pod tokens")
    if {require_token(token, "API endpoint Pod token") for token in endpoint_tokens} != pod_tokens["api"]:
        fail("Ready API EndpointSlice targetRefs differ from current API Pods.")
    if require_positive_int(services["sandboxReadyEndpointCount"], "sandbox endpoint count") < 1:
        fail("Docker sandbox Service has no ready EndpointSlice target.")

    pdbs = require_list(document["podDisruptionBudgets"], "podDisruptionBudgets")
    if len(pdbs) != 2:
        fail("PodDisruptionBudget evidence must contain API and Worker summaries.")
    observed_pdb_roles: set[str] = set()
    for raw in pdbs:
        pdb = require_mapping(raw, "PodDisruptionBudget summary")
        require_exact_keys(pdb, {
            "role", "generation", "observedGeneration", "currentHealthy",
            "desiredHealthy", "expectedPods", "disruptionsAllowed",
        }, "PodDisruptionBudget summary")
        role = pdb["role"]
        if role not in ("api", "worker") or role in observed_pdb_roles:
            fail("PodDisruptionBudget evidence must contain each role exactly once.")
        observed_pdb_roles.add(role)
        generation = require_positive_int(pdb["generation"], f"{role} PDB generation")
        if require_positive_int(pdb["observedGeneration"], f"{role} PDB observedGeneration") < generation:
            fail(f"{role} PodDisruptionBudget status is stale.")
        replicas = expected.api_replicas if role == "api" else expected.worker_replicas
        if pdb["expectedPods"] != replicas or pdb["currentHealthy"] != replicas:
            fail(f"{role} PodDisruptionBudget does not cover all expected healthy Pods.")
        if role == "api":
            if pdb["desiredHealthy"] != 1 or pdb["disruptionsAllowed"] < 1:
                fail("API PodDisruptionBudget must permit at least one voluntary disruption.")
        elif pdb["desiredHealthy"] != replicas or pdb["disruptionsAllowed"] != 0:
            fail("Worker PodDisruptionBudget must allow zero voluntary disruptions.")

    policies = require_mapping(document["networkPolicies"], "networkPolicies")
    require_exact_keys(
        policies,
        {"requiredPresent", "observedCount", "specsSha256"},
        "networkPolicies",
    )
    required_present = require_list(policies["requiredPresent"], "required network policies")
    if set(required_present) != REQUIRED_NETWORK_POLICIES or len(required_present) != len(REQUIRED_NETWORK_POLICIES):
        fail("Required live NetworkPolicies are incomplete.")
    if require_positive_int(policies["observedCount"], "observed NetworkPolicy count") != len(REQUIRED_NETWORK_POLICIES):
        fail("Observed NetworkPolicy count must equal the reviewed additive policy set.")
    if policies["specsSha256"] != expected.network_policy_specs_sha256:
        fail("Observed NetworkPolicy spec digest differs from the protected release expectation.")
    if require_mapping(document["warnings"], "warnings") != {"currentPodWarningEvents": 0}:
        fail("Current Pods have Warning events or warning evidence is malformed.")
    validate_health(document["health"], pod_tokens)
    if document["limitations"] != list(LIMITATIONS):
        fail("Target acceptance limitations must remain explicit and complete.")
    reject_sensitive_fields(document)

def validate_failure_document(document: dict[str, Any], expected: EvidenceExpectations) -> None:
    require_exact_keys(document, {
        "schema", "result", "verifiedAtUtc", "sourceCommit", "changeIdSha256",
        "binding", "failureCategory", "limitations",
    }, "failed target acceptance evidence")
    if document["schema"] != SCHEMA or document["result"] != "failed":
        fail("Failed target acceptance evidence has an unsupported schema or result.")
    validate_timestamp(document["verifiedAtUtc"])
    if document["sourceCommit"] != expected.source_commit:
        fail("Failed evidence source commit differs from expectations.")
    if document["changeIdSha256"] != hashlib.sha256(expected.change_id.encode("utf-8")).hexdigest():
        fail("Failed evidence change ID binding differs from expectations.")
    if document["binding"] != expectation_binding(expected):
        fail("Failed evidence target binding differs from expectations.")
    category = document["failureCategory"]
    if not isinstance(category, str) or not FAILURE_CATEGORY.fullmatch(category):
        fail("Failed evidence must contain one stable low-cardinality failure category.")
    if document["limitations"] != list(LIMITATIONS):
        fail("Failed evidence limitations must remain explicit.")
    reject_sensitive_fields(document)


def sha256_file(path: Path, maximum_bytes: int) -> tuple[str, bytes]:
    digest, content, _ = stable_read_regular_file(path, maximum_bytes)
    return digest, content


def reject_raw_sensitive_values(document: object, expected: EvidenceExpectations) -> None:
    sensitive_values = {
        expected.context: "context",
        expected.api_server: "Kubernetes API server",
        expected.namespace: "namespace",
        expected.route_secret: "deployment-route Secret name",
        expected.change_id: "change ID",
        expected.workspace_csi_provisioner: "workspace CSI provisioner",
        expected.workspace_storage_class_uid: "workspace StorageClass UID",
        EXPECTED_ACCEPTANCE_SUBJECT: "acceptance subject",
    }

    def visit(value: object) -> None:
        if isinstance(value, dict):
            for key, item in value.items():
                visit(key)
                visit(item)
        elif isinstance(value, list):
            for item in value:
                visit(item)
        elif isinstance(value, str) and value in sensitive_values:
            fail(
                f"Evidence leaks raw {sensitive_values[value]}; "
                "only a domain-separated token or digest is allowed."
            )

    visit(document)


def validate_evidence_directory(
    directory: Path,
    expected: EvidenceExpectations,
    *,
    require_passed: bool = True,
) -> dict[str, Any]:
    validate_expectations(expected)
    if not directory.is_absolute():
        fail("Evidence directory path must be absolute.")
    directory_metadata = os.lstat(directory)
    if not stat.S_ISDIR(directory_metadata.st_mode) or has_reparse_point(directory_metadata):
        fail(f"Evidence directory must be a regular non-reparse directory: {directory}")
    if directory.resolve(strict=True) != directory:
        fail("Evidence directory path must not traverse symlinks or aliases.")
    entries = {entry.name for entry in os.scandir(directory)}
    required_entries = {EVIDENCE_NAME, SIDECAR_NAME}
    if entries != required_entries:
        fail("Evidence directory must contain exactly the JSON document and its SHA-256 sidecar; " + f"observed={sorted(entries)}.")
    if os.name != "nt" and stat.S_IMODE(directory_metadata.st_mode) & 0o077:
        fail("Evidence directory must not grant group or world permissions.")
    evidence_path = directory / EVIDENCE_NAME
    sidecar_path = directory / SIDECAR_NAME
    observed_sha256, evidence_bytes, evidence_metadata = stable_read_regular_file(evidence_path, MAX_EVIDENCE_BYTES)
    _, sidecar_bytes, sidecar_metadata = stable_read_regular_file(sidecar_path, MAX_SIDECAR_BYTES)
    if os.name != "nt":
        for path, metadata in ((evidence_path, evidence_metadata), (sidecar_path, sidecar_metadata)):
            if stat.S_IMODE(metadata.st_mode) & 0o077:
                fail(f"Evidence file must not grant group or world permissions: {path}")
    final_directory_metadata = os.lstat(directory)
    final_entries = {entry.name for entry in os.scandir(directory)}
    if (
        stable_node_identity(final_directory_metadata) != stable_node_identity(directory_metadata)
        or has_reparse_point(final_directory_metadata)
        or final_entries != required_entries
    ):
        fail("Evidence directory identity or exact contents changed during validation.")
    try:
        sidecar = sidecar_bytes.decode("ascii")
    except UnicodeDecodeError as error:
        raise ValueError("Evidence SHA-256 sidecar must be ASCII.") from error
    if sidecar != f"{observed_sha256}  {EVIDENCE_NAME}\n":
        fail("Evidence SHA-256 sidecar does not match the exact JSON bytes.")
    document = strict_json_bytes(evidence_bytes)
    document = require_mapping(document, "target acceptance evidence")
    reject_raw_sensitive_values(document, expected)
    if document.get("result") == "passed":
        validate_passed_document(document, expected)
    elif document.get("result") == "failed":
        validate_failure_document(document, expected)
        if require_passed:
            fail(f"Target acceptance did not pass: {document['failureCategory']}.")
    else:
        fail("Target acceptance result must be exactly passed or failed.")
    final_evidence_sha256, final_evidence_bytes, final_evidence_metadata = stable_read_regular_file(
        evidence_path,
        MAX_EVIDENCE_BYTES,
    )
    _, final_sidecar_bytes, final_sidecar_metadata = stable_read_regular_file(
        sidecar_path,
        MAX_SIDECAR_BYTES,
    )
    final_directory_metadata = os.lstat(directory)
    final_entries = {entry.name for entry in os.scandir(directory)}
    if (
        final_evidence_sha256 != observed_sha256
        or final_evidence_bytes != evidence_bytes
        or final_sidecar_bytes != sidecar_bytes
        or stable_file_identity(final_evidence_metadata) != stable_file_identity(evidence_metadata)
        or stable_file_identity(final_sidecar_metadata) != stable_file_identity(sidecar_metadata)
        or stable_node_identity(final_directory_metadata) != stable_node_identity(directory_metadata)
        or has_reparse_point(final_directory_metadata)
        or final_entries != required_entries
    ):
        fail("Evidence directory or files changed while the document was validated.")
    return document


def add_expectation_arguments(parser: argparse.ArgumentParser) -> None:
    parser.add_argument("--context", required=True)
    parser.add_argument("--namespace", required=True)
    parser.add_argument("--expected-kube-system-uid", required=True)
    parser.add_argument("--expected-namespace-uid", required=True)
    parser.add_argument("--expected-application-image", required=True)
    parser.add_argument("--expected-sandbox-image", required=True)
    parser.add_argument("--expected-route-secret", required=True)
    parser.add_argument("--expected-docker-client-tls-secret", required=True)
    parser.add_argument("--expected-api-otlp-client-tls-secret", required=True)
    parser.add_argument("--expected-worker-otlp-client-tls-secret", required=True)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--change-id", required=True)
    parser.add_argument("--expected-api-replicas", required=True, type=int)
    parser.add_argument("--expected-worker-replicas", required=True, type=int)
    parser.add_argument("--expected-kubectl-sha256", required=True)
    parser.add_argument("--expected-api-server", required=True)
    parser.add_argument("--expected-cluster-ca-sha256", required=True)
    parser.add_argument("--expected-client-version", required=True)
    parser.add_argument("--expected-server-version", required=True)
    parser.add_argument("--expected-shared-config-sha256", required=True)
    parser.add_argument("--expected-api-config-sha256", required=True)
    parser.add_argument("--expected-worker-config-sha256", required=True)
    parser.add_argument("--expected-network-policy-specs-sha256", required=True)
    parser.add_argument("--expected-workspace-csi-provisioner", required=True)
    parser.add_argument("--expected-workspace-storage-class-uid", required=True)


def expectations_from_args(args: argparse.Namespace) -> EvidenceExpectations:
    return EvidenceExpectations(
        context=args.context,
        namespace=args.namespace,
        kube_system_uid=args.expected_kube_system_uid,
        namespace_uid=args.expected_namespace_uid,
        application_image=args.expected_application_image,
        sandbox_image=args.expected_sandbox_image,
        route_secret=args.expected_route_secret,
        docker_client_tls_secret=args.expected_docker_client_tls_secret,
        api_otlp_client_tls_secret=args.expected_api_otlp_client_tls_secret,
        worker_otlp_client_tls_secret=args.expected_worker_otlp_client_tls_secret,
        source_commit=args.source_commit,
        change_id=args.change_id,
        api_replicas=args.expected_api_replicas,
        worker_replicas=args.expected_worker_replicas,
        kubectl_sha256=args.expected_kubectl_sha256,
        api_server=args.expected_api_server,
        cluster_ca_sha256=args.expected_cluster_ca_sha256,
        client_version=args.expected_client_version,
        server_version=args.expected_server_version,
        shared_config_sha256=args.expected_shared_config_sha256,
        api_config_sha256=args.expected_api_config_sha256,
        worker_config_sha256=args.expected_worker_config_sha256,
        network_policy_specs_sha256=args.expected_network_policy_specs_sha256,
        workspace_csi_provisioner=args.expected_workspace_csi_provisioner,
        workspace_storage_class_uid=args.expected_workspace_storage_class_uid,
    )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--evidence-dir", required=True, type=Path)
    add_expectation_arguments(parser)
    args = parser.parse_args()
    try:
        require_production_platform()
        expected = expectations_from_args(args)
        validate_evidence_directory(args.evidence_dir, expected)
    except (OSError, UnicodeError, ValueError) as error:
        print(f"Kubernetes target acceptance evidence validation failed: {error}", file=sys.stderr)
        return 1
    print("Kubernetes target acceptance evidence passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
