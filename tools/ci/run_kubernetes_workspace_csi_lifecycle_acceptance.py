#!/usr/bin/env python3
"""Run the staging-only workspace CSI lifecycle production acceptance gate.

This gate intentionally leaves its disposable Retain PVC/PV under explicit
operator custody. It never operates on the production workspace PVC.
"""

from __future__ import annotations

import argparse
import base64
import binascii
import datetime as dt
import hashlib
import json
import math
import os
import stat
import sys
import time
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

import run_kubernetes_target_acceptance as secure
import validate_kubernetes_workspace_csi_lifecycle_acceptance as contract

NAMESPACE = contract.EXPECTED_NAMESPACE
SERVICE_ACCOUNT = "coding-agent-workspace-csi-lifecycle-acceptance"
PROBE_CONTAINER = "probe"
PROBE_HOLD_SECONDS = 3600
RWOP_OBSERVATION_SECONDS = 30
POLL_SECONDS = 2
RESOURCE_TIMEOUT_SECONDS = 600
DELETE_TIMEOUT_SECONDS = 600
MAX_MANIFEST_BYTES = 64 * 1024
MAX_PROBE_LOG_BYTES = 4096
MIN_LIFECYCLE_TOKEN_REMAINING_SECONDS = 3300
POD_SECURITY_LABELS = {
    "pod-security.kubernetes.io/enforce": "restricted",
    "pod-security.kubernetes.io/enforce-version": "v1.36",
    "pod-security.kubernetes.io/audit": "restricted",
    "pod-security.kubernetes.io/audit-version": "v1.36",
    "pod-security.kubernetes.io/warn": "restricted",
    "pod-security.kubernetes.io/warn-version": "v1.36",
}
PROBE_RESOURCES = {
    "requests": {"cpu": "10m", "memory": "32Mi", "ephemeral-storage": "1Mi"},
    "limits": {"cpu": "100m", "memory": "96Mi", "ephemeral-storage": "32Mi"},
}


AcceptanceError = secure.AcceptanceError


@dataclass
class LifecycleState:
    pvc_name: str
    source_pod_name: str
    contender_pod_name: str
    target_pod_name: str
    pvc_created: bool = False
    pvc_uid: str | None = None
    pv_name: str | None = None
    pv_uid: str | None = None
    volume_handle: str | None = None
    source_attachment_uid: str | None = None
    target_attachment_uid: str | None = None
    source_deleted: bool = False
    contender_deleted: bool = False
    target_deleted: bool = False


@dataclass
class Timeline:
    items: list[dict[str, str]] = field(default_factory=list)
    last: dt.datetime | None = None

    def record(self, phase: str) -> None:
        if phase != contract.CANONICAL_PHASES[len(self.items)]:
            raise AcceptanceError("internal-failure", "Lifecycle phase order differs from the reviewed contract.")
        current = dt.datetime.now(dt.timezone.utc)
        observed = current.replace(microsecond=(current.microsecond // 1000) * 1000)
        while self.last is not None and observed <= self.last:
            time.sleep(0.001)
            current = dt.datetime.now(dt.timezone.utc)
            observed = current.replace(microsecond=(current.microsecond // 1000) * 1000)
        self.last = observed
        self.items.append({"phase": phase, "observedAtUtc": canonical_utc(observed)})


def canonical_utc(value: dt.datetime | None = None) -> str:
    if value is None:
        value = dt.datetime.now(dt.timezone.utc)
    return value.astimezone(dt.timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def canonical_json_bytes(value: object) -> bytes:
    content = (json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=True) + "\n").encode("utf-8")
    if len(content) > MAX_MANIFEST_BYTES:
        raise AcceptanceError("manifest-invalid", "Lifecycle manifest exceeds the reviewed bound.")
    return content


def resource_names(attempt_id: str) -> LifecycleState:
    suffix = attempt_id.replace("-", "")[:12]
    return LifecycleState(
        pvc_name=f"csi-life-{suffix}",
        source_pod_name=f"csi-life-source-{suffix}",
        contender_pod_name=f"csi-life-contender-{suffix}",
        target_pod_name=f"csi-life-target-{suffix}",
    )


def exact_keys(value: object, expected: set[str], category: str, label: str) -> dict[str, Any]:
    mapping = secure.require_mapping(value, category, label)
    secure.require_exact_keys(mapping, expected, category, label)
    return mapping


def quantity_bytes(value: object, category: str, label: str) -> int:
    if not isinstance(value, str):
        raise AcceptanceError(category, f"{label} is not a canonical Kubernetes quantity.")
    suffixes = {"": 1, "Ki": 1024, "Mi": 1024**2, "Gi": 1024**3, "Ti": 1024**4}
    suffix = next((candidate for candidate in suffixes if candidate and value.endswith(candidate)), "")
    number = value[: -len(suffix)] if suffix else value
    if not number.isdigit() or (len(number) > 1 and number.startswith("0")):
        raise AcceptanceError(category, f"{label} is not a supported integral binary quantity.")
    result = int(number) * suffixes[suffix]
    if result <= 0:
        raise AcceptanceError(category, f"{label} must be positive.")
    return result


def object_metadata(value: dict[str, Any], kind: str, name: str, namespace: str | None, category: str) -> tuple[dict[str, Any], str]:
    if value.get("kind") != kind:
        raise AcceptanceError(category, f"Live {kind} kind differs from the requested object.")
    metadata = secure.require_mapping(value.get("metadata"), category, f"{kind} metadata")
    if metadata.get("name") != name or (namespace is not None and metadata.get("namespace") != namespace):
        raise AcceptanceError(category, f"Live {kind} identity differs from the requested object.")
    uid = secure.canonical_uuid(metadata.get("uid"), category, f"{kind} UID")
    if metadata.get("deletionTimestamp") is not None:
        raise AcceptanceError(category, f"Live {kind} is terminating.")
    return metadata, uid


def validate_expectation_acknowledgement(value: str) -> None:
    if value != "yes":
        raise AcceptanceError(
            "custody-not-acknowledged",
            "The operator must explicitly acknowledge retained-volume cleanup custody with yes.",
        )


def build_pvc_manifest(name: str, attempt_id: str) -> dict[str, object]:
    return {
        "apiVersion": "v1",
        "kind": "PersistentVolumeClaim",
        "metadata": {
            "name": name,
            "namespace": NAMESPACE,
            "labels": {
                "app.kubernetes.io/name": "coding-agent-csi-lifecycle-acceptance",
                "app.kubernetes.io/managed-by": "coding-agent-release-gate",
            },
            "annotations": {"coding-agent.openai.com/lifecycle-attempt": attempt_id},
        },
        "spec": {
            "accessModes": ["ReadWriteOncePod"],
            "resources": {"requests": {"storage": "1Gi"}},
            "storageClassName": contract.WORKSPACE_STORAGE_CLASS_NAME,
            "volumeMode": "Filesystem",
        },
    }


def node_affinity(node_name: str) -> dict[str, object]:
    return {
        "nodeAffinity": {
            "requiredDuringSchedulingIgnoredDuringExecution": {
                "nodeSelectorTerms": [{
                    "matchFields": [{"key": "metadata.name", "operator": "In", "values": [node_name]}]
                }]
            }
        }
    }


def build_probe_pod_manifest(
    name: str,
    pvc_name: str,
    node_name: str,
    probe_image: str,
    attempt_id: str,
    mode: str,
) -> dict[str, object]:
    if mode not in {"write", "read"}:
        raise ValueError("Probe mode must be write or read.")
    return {
        "apiVersion": "v1",
        "kind": "Pod",
        "metadata": {
            "name": name,
            "namespace": NAMESPACE,
            "labels": {
                "app.kubernetes.io/name": "coding-agent-csi-lifecycle-acceptance",
                "app.kubernetes.io/component": mode,
            },
            "annotations": {"coding-agent.openai.com/lifecycle-attempt": attempt_id},
        },
        "spec": {
            "affinity": node_affinity(node_name),
            "automountServiceAccountToken": False,
            "enableServiceLinks": False,
            "restartPolicy": "Never",
            "terminationGracePeriodSeconds": 10,
            "securityContext": {
                "runAsNonRoot": True,
                "runAsUser": 1654,
                "runAsGroup": 1654,
                "fsGroup": 1654,
                "fsGroupChangePolicy": "OnRootMismatch",
                "seccompProfile": {"type": "RuntimeDefault"},
            },
            "containers": [{
                "name": PROBE_CONTAINER,
                "image": probe_image,
                "imagePullPolicy": "Always",
                "args": [
                    mode,
                    "--workspace", "/workspace",
                    "--attempt-id", attempt_id,
                    "--hold-seconds", str(PROBE_HOLD_SECONDS),
                ],
                "resources": PROBE_RESOURCES,
                "securityContext": {
                    "allowPrivilegeEscalation": False,
                    "capabilities": {"drop": ["ALL"]},
                    "readOnlyRootFilesystem": True,
                    "runAsNonRoot": True,
                    "runAsUser": 1654,
                    "runAsGroup": 1654,
                },
                "volumeMounts": [{"name": "workspace", "mountPath": "/workspace"}],
            }],
            "volumes": [{
                "name": "workspace",
                "persistentVolumeClaim": {"claimName": pvc_name, "readOnly": False},
            }],
        },
    }


class LifecycleClient(secure.KubectlClient):
    def create_object(self, document: dict[str, object], category: str) -> dict[str, Any]:
        _, content, _ = self._run(
            ["create", "--filename=-", "--output=json"],
            category=category,
            input_bytes=canonical_json_bytes(document),
        )
        try:
            parsed = secure.strict_json_bytes(content)
        except (UnicodeError, ValueError, json.JSONDecodeError) as error:
            raise AcceptanceError(category, "kubectl create returned malformed JSON.") from error
        return secure.require_mapping(parsed, category, "created Kubernetes object")

    def try_get_object(self, resource: str, name: str, *, namespace: str | None) -> dict[str, Any] | None:
        arguments = ["get", resource, name]
        if namespace is not None:
            arguments.extend(["--namespace", namespace])
        arguments.extend(["--ignore-not-found=true", "--output=json"])
        _, content, _ = self._run(
            arguments,
            category="live-object-read-failed",
        )
        if not content:
            return None
        try:
            parsed = secure.strict_json_bytes(content)
        except (UnicodeError, ValueError, json.JSONDecodeError) as error:
            raise AcceptanceError("live-object-read-failed", "kubectl get returned malformed JSON.") from error
        return secure.require_mapping(parsed, "live-object-read-failed", "live Kubernetes object")

    def list_cluster_objects(self, resource: str) -> dict[str, Any]:
        return self.json(
            ["get", resource, "--output=json"],
            category="live-object-read-failed",
            maximum_stdout_bytes=4 * secure.MAX_COMMAND_OUTPUT_BYTES,
        )

    def delete_pod(self, name: str, *, ignore_not_found: bool) -> float:
        arguments = [
            "delete", "pod", name,
            "--namespace", self.namespace,
            "--wait=true",
            f"--timeout={DELETE_TIMEOUT_SECONDS}s",
            f"--ignore-not-found={'true' if ignore_not_found else 'false'}",
            "--output=name",
        ]
        _, _, elapsed = self._run(
            arguments,
            timeout_seconds=DELETE_TIMEOUT_SECONDS + secure.REQUEST_TIMEOUT_SECONDS,
            category="pod-delete-failed",
        )
        return elapsed

    def pod_logs(self, name: str) -> bytes:
        _, content, _ = self._run(
            [
                "logs", name,
                "--namespace", self.namespace,
                f"--container={PROBE_CONTAINER}",
                "--tail=1",
                "--timestamps=false",
            ],
            category="probe-log-invalid",
            maximum_stdout_bytes=MAX_PROBE_LOG_BYTES,
        )
        return content


def audit_lifecycle_static_jwt(
    token: str,
    expected_audience: str,
    *,
    now_utc: dt.datetime | None = None,
) -> secure.StaticTokenAudit:
    category = "kubeconfig-policy-mismatch"
    expected_audience = secure.bounded_config_string(
        expected_audience,
        secure.MAX_TOKEN_AUDIENCE_BYTES,
        "approved service-account token audience",
    )
    if any(character.isspace() for character in expected_audience):
        raise AcceptanceError(category, "Approved service-account token audience must not contain whitespace.")
    if not secure.JWT_TOKEN.fullmatch(token):
        raise AcceptanceError(category, "Resolved kubeconfig must use exactly one bounded static JWT bearer token.")
    encoded_header, encoded_payload, _ = token.split(".")
    header = secure.decode_jwt_json_segment(encoded_header, "service-account token protected header")
    if set(header) not in ({"alg", "kid"}, {"alg", "kid", "typ"}):
        raise AcceptanceError(category, "Service-account token protected header differs from a supported Kubernetes signer shape.")
    algorithm = secure.bounded_config_string(header["alg"], 16, "service-account token algorithm")
    secure.bounded_config_string(header["kid"], 1024, "service-account token key ID")
    if header.get("typ", "JWT") != "JWT" or algorithm not in secure.ALLOWED_TOKEN_ALGORITHMS:
        raise AcceptanceError(category, "Service-account token protected header is outside the reviewed allowlist.")

    claims = secure.decode_jwt_json_segment(encoded_payload, "service-account token claims")
    secure.require_exact_keys(
        claims,
        {"aud", "exp", "iat", "iss", "jti", "kubernetes.io", "nbf", "sub"},
        category,
        "service-account token claims",
    )
    secure.bounded_config_string(claims["iss"], 2048, "service-account token issuer")
    if claims["sub"] != contract.EXPECTED_SUBJECT:
        raise AcceptanceError(category, "Service-account token subject differs from the dedicated lifecycle identity.")
    audience_claim = claims["aud"]
    audiences = [audience_claim] if isinstance(audience_claim, str) else secure.require_list(
        audience_claim, category, "service-account token audiences"
    )
    if audiences != [expected_audience]:
        raise AcceptanceError(category, "Service-account token must contain exactly the approved audience.")

    issued_at = secure.require_int(claims["iat"], category, "service-account token issued-at", minimum=1)
    not_before = secure.require_int(claims["nbf"], category, "service-account token not-before", minimum=1)
    expires_at = secure.require_int(claims["exp"], category, "service-account token expiration", minimum=1)
    if issued_at != not_before:
        raise AcceptanceError(category, "Service-account token issued-at and not-before claims must match.")
    if now_utc is None:
        now_utc = dt.datetime.now(dt.timezone.utc)
    if now_utc.tzinfo is None or now_utc.utcoffset() != dt.timedelta(0):
        raise AcceptanceError("internal-failure", "Token audit clock must be timezone-aware UTC.")
    now_seconds = int(now_utc.timestamp())
    if issued_at > now_seconds + secure.TOKEN_CLOCK_SKEW_SECONDS:
        raise AcceptanceError(category, "Service-account token is not yet valid on the release runner clock.")
    if now_seconds - issued_at > secure.MAX_TOKEN_AGE_AT_AUDIT_SECONDS:
        raise AcceptanceError(category, "Service-account token was not freshly issued for this lifecycle run.")
    lifetime = expires_at - issued_at
    if lifetime <= 0 or lifetime > secure.MAX_TOKEN_LIFETIME_SECONDS:
        raise AcceptanceError(category, "Service-account token lifetime exceeds the reviewed short-lived bound.")
    if expires_at - now_seconds < MIN_LIFECYCLE_TOKEN_REMAINING_SECONDS:
        raise AcceptanceError(
            category,
            "Service-account token does not have enough remaining lifetime for the bounded lifecycle gate.",
        )

    credential_id = secure.canonical_uuid(claims["jti"], category, "service-account token credential ID")
    private_claims = secure.require_mapping(claims["kubernetes.io"], category, "service-account private claims")
    secure.require_exact_keys(
        private_claims,
        {"namespace", "serviceaccount"},
        category,
        "unbound service-account private claims",
    )
    if private_claims["namespace"] != NAMESPACE:
        raise AcceptanceError(category, "Service-account token namespace differs from the lifecycle namespace.")
    service_account = secure.require_mapping(
        private_claims["serviceaccount"], category, "service-account token identity"
    )
    secure.require_exact_keys(service_account, {"name", "uid"}, category, "service-account token identity")
    if service_account["name"] != SERVICE_ACCOUNT:
        raise AcceptanceError(category, "Service-account token name differs from the dedicated lifecycle identity.")
    secure.canonical_uuid(service_account["uid"], category, "service-account token subject UID")
    return secure.StaticTokenAudit(credential_id=credential_id, expires_at=expires_at)


def audit_lifecycle_kubeconfig(
    expected: contract.EvidenceExpectations,
    client: LifecycleClient,
    expected_token_audience: str,
) -> secure.StaticTokenAudit:
    category = "kubeconfig-policy-mismatch"
    document = client.resolved_kubeconfig()
    secure.require_exact_keys(
        document,
        {"apiVersion", "kind", "preferences", "clusters", "contexts", "current-context", "users"},
        category,
        "resolved kubeconfig",
    )
    if document["apiVersion"] != "v1" or document["kind"] != "Config":
        raise AcceptanceError(category, "Resolved kubeconfig identity is not an exact v1 Config.")
    if secure.require_mapping(document["preferences"], category, "resolved kubeconfig preferences"):
        raise AcceptanceError(category, "Resolved kubeconfig preferences must be empty.")
    if document["current-context"] != expected.context:
        raise AcceptanceError(category, "Resolved kubeconfig current context differs from the approved context.")
    clusters = secure.require_list(document["clusters"], category, "resolved kubeconfig clusters")
    contexts = secure.require_list(document["contexts"], category, "resolved kubeconfig contexts")
    users = secure.require_list(document["users"], category, "resolved kubeconfig users")
    if len(clusters) != 1 or len(contexts) != 1 or len(users) != 1:
        raise AcceptanceError(category, "Resolved kubeconfig must contain exactly one cluster, context, and user.")
    cluster_entry = exact_keys(clusters[0], {"name", "cluster"}, category, "resolved cluster entry")
    context_entry = exact_keys(contexts[0], {"name", "context"}, category, "resolved context entry")
    user_entry = exact_keys(users[0], {"name", "user"}, category, "resolved user entry")
    cluster_name = secure.bounded_config_string(cluster_entry["name"], 512, "resolved cluster name")
    user_name = secure.bounded_config_string(user_entry["name"], 512, "resolved user name")
    if context_entry["name"] != expected.context:
        raise AcceptanceError(category, "Resolved kubeconfig context entry differs from the approved context.")
    cluster = exact_keys(
        cluster_entry["cluster"], {"server", "certificate-authority-data"}, category, "resolved cluster"
    )
    if cluster["server"] != expected.api_server:
        raise AcceptanceError(category, "Resolved Kubernetes API server differs from the approved endpoint.")
    try:
        ca_bytes = base64.b64decode(str(cluster["certificate-authority-data"]).encode("ascii"), validate=True)
    except (UnicodeEncodeError, binascii.Error) as error:
        raise AcceptanceError(category, "Resolved Kubernetes cluster CA data is not canonical base64.") from error
    if not ca_bytes or len(ca_bytes) > secure.MAX_CLUSTER_CA_BYTES:
        raise AcceptanceError(category, "Resolved Kubernetes cluster CA data is outside the reviewed bounds.")
    if hashlib.sha256(ca_bytes).hexdigest() != expected.cluster_ca_sha256:
        raise AcceptanceError(category, "Resolved Kubernetes cluster CA differs from the approved digest.")
    context_value = exact_keys(
        context_entry["context"], {"cluster", "namespace", "user"}, category, "resolved context"
    )
    if context_value != {"cluster": cluster_name, "namespace": NAMESPACE, "user": user_name}:
        raise AcceptanceError(category, "Resolved kubeconfig context references differ from the lifecycle target.")
    user = exact_keys(user_entry["user"], {"token"}, category, "resolved user")
    token = secure.bounded_config_string(user["token"], secure.MAX_STATIC_TOKEN_BYTES, "resolved static bearer token")
    return audit_lifecycle_static_jwt(token, expected_token_audience)


def validate_lifecycle_identity(value: dict[str, Any], expected_credential_id: str) -> None:
    category = "authorization-identity-mismatch"
    if value.get("apiVersion") != "authentication.k8s.io/v1" or value.get("kind") != "SelfSubjectReview":
        raise AcceptanceError(category, "kubectl auth whoami returned an unsupported identity document.")
    status = secure.require_mapping(value.get("status"), category, "identity status")
    user_info = secure.require_mapping(status.get("userInfo"), category, "identity userInfo")
    if user_info.get("username") != contract.EXPECTED_SUBJECT:
        raise AcceptanceError(category, "Acceptance must run as the dedicated lifecycle ServiceAccount.")
    groups = secure.require_list(user_info.get("groups"), category, "identity groups")
    if not all(isinstance(group, str) for group in groups) or len(groups) != len(set(groups)):
        raise AcceptanceError(category, "Lifecycle identity groups are malformed.")
    if set(groups) != contract.EXPECTED_GROUPS:
        raise AcceptanceError(category, "Lifecycle identity group membership differs from the reviewed contract.")
    extra = secure.require_mapping(user_info.get("extra"), category, "identity extra attributes")
    if set(extra) != {contract.SERVICE_ACCOUNT_CREDENTIAL_ID_KEY}:
        raise AcceptanceError(category, "Lifecycle authentication attributes differ from an unbound token.")
    credential_ids = secure.require_list(
        extra[contract.SERVICE_ACCOUNT_CREDENTIAL_ID_KEY], category, "service-account credential ID"
    )
    expected = f"JTI={expected_credential_id}"
    if credential_ids != [expected]:
        raise AcceptanceError(category, "Authenticated credential ID differs from the audited static token JTI.")


def validate_permissions(client: LifecycleClient) -> None:
    for check in contract.REQUIRED_PERMISSIONS:
        if not client.can_i(check, NAMESPACE):
            raise AcceptanceError("authorization-mismatch", "Lifecycle identity lacks a required permission.")
    for check in contract.FORBIDDEN_PERMISSIONS:
        if client.can_i(check, NAMESPACE):
            raise AcceptanceError("authorization-mismatch", "Lifecycle identity has a forbidden sensitive or mutating permission.")


def validate_namespace(value: dict[str, Any], expected_uid: str) -> None:
    metadata, uid = object_metadata(value, "Namespace", NAMESPACE, None, "namespace-identity-mismatch")
    if uid != expected_uid:
        raise AcceptanceError("namespace-identity-mismatch", "Lifecycle namespace UID differs from the protected input.")
    labels = secure.require_mapping(metadata.get("labels"), "namespace-security-mismatch", "namespace labels")
    if {key: labels.get(key) for key in POD_SECURITY_LABELS} != POD_SECURITY_LABELS:
        raise AcceptanceError("namespace-security-mismatch", "Lifecycle namespace Pod Security labels differ from restricted v1.36.")


def validate_storage_class(value: dict[str, Any], expected: contract.EvidenceExpectations) -> None:
    metadata, uid = object_metadata(
        value,
        "StorageClass",
        contract.WORKSPACE_STORAGE_CLASS_NAME,
        None,
        "storage-class-identity-mismatch",
    )
    if metadata.get("namespace") is not None:
        raise AcceptanceError("storage-class-identity-mismatch", "StorageClass must be cluster scoped.")
    if uid != expected.storage_class_uid:
        raise AcceptanceError(
            "storage-class-uid-mismatch",
            "Workspace StorageClass UID differs from the protected input; same-name replacement is blocked.",
        )
    if value.get("apiVersion") != "storage.k8s.io/v1" or value.get("provisioner") != expected.csi_driver:
        raise AcceptanceError("storage-class-mismatch", "Workspace StorageClass provisioner differs from protected inventory.")
    if value.get("volumeBindingMode") != "WaitForFirstConsumer":
        raise AcceptanceError("storage-class-mismatch", "Workspace StorageClass must use WaitForFirstConsumer.")
    if value.get("reclaimPolicy") != "Retain" or value.get("allowVolumeExpansion") is not True:
        raise AcceptanceError("storage-class-mismatch", "Workspace StorageClass must use Retain and allow expansion.")


def validate_csi_driver(value: dict[str, Any], expected: contract.EvidenceExpectations) -> None:
    metadata, uid = object_metadata(value, "CSIDriver", expected.csi_driver, None, "csi-driver-identity-mismatch")
    if metadata.get("namespace") is not None:
        raise AcceptanceError("csi-driver-identity-mismatch", "CSIDriver must be cluster scoped.")
    if uid != expected.csi_driver_uid:
        raise AcceptanceError(
            "csi-driver-uid-mismatch",
            "CSIDriver UID differs from the protected input; same-name replacement is blocked.",
        )
    spec = secure.require_mapping(value.get("spec"), "csi-driver-mismatch", "CSIDriver spec")
    if spec.get("attachRequired") is not True:
        raise AcceptanceError("csi-driver-mismatch", "Lifecycle acceptance requires a CSI driver with attachRequired true.")
    if spec.get("fsGroupPolicy") != expected.csi_fs_group_policy:
        raise AcceptanceError("csi-driver-mismatch", "CSIDriver fsGroupPolicy differs from the protected input.")
    if spec.get("volumeLifecycleModes") != ["Persistent"]:
        raise AcceptanceError("csi-driver-mismatch", "CSIDriver lifecycle modes must be exactly Persistent.")


def validate_node(value: dict[str, Any], name: str, expected_uid: str, category: str) -> None:
    _, uid = object_metadata(value, "Node", name, None, category)
    if uid != expected_uid:
        raise AcceptanceError(category, f"{category} protected identity differs from the live Node UID.")
    spec = secure.require_mapping(value.get("spec"), category, "Node spec")
    if spec.get("unschedulable") is True:
        raise AcceptanceError(category, "Protected lifecycle Node is unschedulable.")
    taints = spec.get("taints", [])
    if not isinstance(taints, list):
        raise AcceptanceError(category, "Node taints are malformed.")
    for taint in taints:
        item = secure.require_mapping(taint, category, "Node taint")
        if item.get("effect") in {"NoSchedule", "NoExecute"}:
            raise AcceptanceError(category, "Protected lifecycle Node has a blocking taint.")
    status = secure.require_mapping(value.get("status"), category, "Node status")
    conditions = secure.require_list(status.get("conditions"), category, "Node conditions")
    ready = [item for item in conditions if isinstance(item, dict) and item.get("type") == "Ready"]
    if len(ready) != 1 or ready[0].get("status") != "True":
        raise AcceptanceError(category, "Protected lifecycle Node is not uniquely Ready.")


def validate_versions(value: dict[str, Any], expected: contract.EvidenceExpectations) -> None:
    client_version = secure.nested(value, "clientVersion", "gitVersion")
    server_version = secure.nested(value, "serverVersion", "gitVersion")
    if client_version != expected.client_version or server_version != expected.server_version:
        raise AcceptanceError("version-mismatch", "Kubernetes client or server version differs from protected inputs.")


def validate_created_pvc(value: dict[str, Any], expected_name: str) -> str:
    if value.get("apiVersion") != "v1":
        raise AcceptanceError("pvc-create-mismatch", "Created PVC apiVersion differs from v1.")
    _, uid = object_metadata(value, "PersistentVolumeClaim", expected_name, NAMESPACE, "pvc-create-mismatch")
    spec = secure.require_mapping(value.get("spec"), "pvc-create-mismatch", "PVC spec")
    if spec.get("accessModes") != ["ReadWriteOncePod"]:
        raise AcceptanceError("pvc-create-mismatch", "Lifecycle PVC access mode must be exactly ReadWriteOncePod.")
    if spec.get("storageClassName") != contract.WORKSPACE_STORAGE_CLASS_NAME or spec.get("volumeMode") != "Filesystem":
        raise AcceptanceError("pvc-create-mismatch", "Lifecycle PVC storage class or volume mode differs from contract.")
    requests = secure.nested(spec, "resources", "requests", "storage")
    if quantity_bytes(requests, "pvc-create-mismatch", "PVC storage request") != 1024**3:
        raise AcceptanceError("pvc-create-mismatch", "Lifecycle PVC request must be exactly 1 GiB.")
    return uid


def validate_bound_storage(
    pvc: dict[str, Any],
    pv: dict[str, Any],
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
) -> dict[str, object]:
    _, pvc_uid = object_metadata(pvc, "PersistentVolumeClaim", state.pvc_name, NAMESPACE, "pvc-bind-mismatch")
    if state.pvc_uid is not None and pvc_uid != state.pvc_uid:
        raise AcceptanceError("pvc-bind-mismatch", "PVC UID changed after creation.")
    pvc_spec = secure.require_mapping(pvc.get("spec"), "pvc-bind-mismatch", "bound PVC spec")
    pvc_status = secure.require_mapping(pvc.get("status"), "pvc-bind-mismatch", "bound PVC status")
    if pvc_status.get("phase") != "Bound":
        raise AcceptanceError("pvc-bind-mismatch", "Lifecycle PVC is not Bound.")
    pv_name = pvc_spec.get("volumeName")
    if not isinstance(pv_name, str) or not pv_name:
        raise AcceptanceError("pvc-bind-mismatch", "Bound PVC does not name one backing PV.")
    _, pv_uid = object_metadata(pv, "PersistentVolume", pv_name, None, "pv-bind-mismatch")
    pv_spec = secure.require_mapping(pv.get("spec"), "pv-bind-mismatch", "bound PV spec")
    pv_status = secure.require_mapping(pv.get("status"), "pv-bind-mismatch", "bound PV status")
    if pv_status.get("phase") != "Bound" or pv_spec.get("persistentVolumeReclaimPolicy") != "Retain":
        raise AcceptanceError("pv-bind-mismatch", "Backing PV must be Bound with Retain reclaim policy.")
    if pv_spec.get("accessModes") != ["ReadWriteOncePod"] or pv_spec.get("volumeMode") != "Filesystem":
        raise AcceptanceError("pv-bind-mismatch", "Backing PV mode differs from the lifecycle contract.")
    if pv_spec.get("storageClassName") != contract.WORKSPACE_STORAGE_CLASS_NAME:
        raise AcceptanceError("pv-bind-mismatch", "Backing PV storage class differs from the protected class.")
    capacity = secure.nested(pv_spec, "capacity", "storage")
    if quantity_bytes(capacity, "pv-bind-mismatch", "PV capacity") != 1024**3:
        raise AcceptanceError("pv-bind-mismatch", "Backing PV capacity must be exactly 1 GiB.")
    claim_ref = secure.require_mapping(pv_spec.get("claimRef"), "pv-bind-mismatch", "PV claimRef")
    if (
        claim_ref.get("name") != state.pvc_name
        or claim_ref.get("namespace") != NAMESPACE
        or claim_ref.get("uid") != pvc_uid
    ):
        raise AcceptanceError("pv-bind-mismatch", "Backing PV claimRef does not bind the accepted PVC UID.")
    csi = secure.require_mapping(pv_spec.get("csi"), "pv-bind-mismatch", "PV CSI source")
    if csi.get("driver") != expected.csi_driver:
        raise AcceptanceError("pv-bind-mismatch", "Backing PV CSI driver differs from protected inventory.")
    volume_handle = csi.get("volumeHandle")
    if not isinstance(volume_handle, str) or not volume_handle or len(volume_handle.encode("utf-8")) > 2048:
        raise AcceptanceError("pv-bind-mismatch", "Backing PV CSI volume handle is invalid.")
    state.pvc_uid = pvc_uid
    state.pv_name = pv_name
    state.pv_uid = pv_uid
    state.volume_handle = volume_handle
    return {
        "storageClassToken": contract.pseudonym("storage-class", contract.WORKSPACE_STORAGE_CLASS_NAME),
        "storageClassUidToken": contract.pseudonym("storage-class-uid", expected.storage_class_uid),
        "provisionerToken": contract.pseudonym("csi-provisioner", expected.csi_driver),
        "csiDriverToken": contract.pseudonym("csi-driver", expected.csi_driver),
        "csiDriverUidToken": contract.pseudonym("csi-driver-uid", expected.csi_driver_uid),
        "attachRequired": True,
        "fsGroupPolicy": expected.csi_fs_group_policy,
        "volumeLifecycleModes": ["Persistent"],
        "pvcToken": contract.pseudonym("pvc-name", state.pvc_name),
        "pvcUidToken": contract.pseudonym("pvc-uid", pvc_uid),
        "pvToken": contract.pseudonym("pv-name", pv_name),
        "pvUidToken": contract.pseudonym("pv-uid", pv_uid),
        "volumeHandleToken": contract.pseudonym("volume-handle", volume_handle),
        "accessModes": ["ReadWriteOncePod"],
        "volumeMode": "Filesystem",
        "reclaimPolicy": "Retain",
        "capacityBytes": 1024**3,
        "bound": True,
    }


def wait_until(deadline_seconds: int, category: str, callback: Callable[[], Any | None]) -> Any:
    deadline = time.monotonic() + deadline_seconds
    while True:
        value = callback()
        if value is not None:
            return value
        if time.monotonic() >= deadline:
            raise AcceptanceError(category, "Lifecycle observation exceeded its reviewed deadline.")
        time.sleep(POLL_SECONDS)


def wait_for_bound_storage(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
) -> tuple[dict[str, Any], dict[str, Any], dict[str, object]]:
    def observe() -> tuple[dict[str, Any], dict[str, Any], dict[str, object]] | None:
        pvc = client.try_get_object("persistentvolumeclaim", state.pvc_name, namespace=NAMESPACE)
        if pvc is None:
            raise AcceptanceError("pvc-disappeared", "Lifecycle PVC disappeared after creation.")
        status = secure.require_mapping(pvc.get("status", {}), "pvc-bind-mismatch", "PVC status")
        if status.get("phase") != "Bound":
            return None
        pv_name = secure.nested(pvc, "spec", "volumeName")
        if not isinstance(pv_name, str) or not pv_name:
            return None
        pv = client.try_get_object("persistentvolume", pv_name, namespace=None)
        if pv is None:
            return None
        storage = validate_bound_storage(pvc, pv, expected, state)
        return pvc, pv, storage

    return wait_until(RESOURCE_TIMEOUT_SECONDS, "pvc-bind-timeout", observe)


def pod_container_status(value: dict[str, Any], category: str) -> dict[str, Any]:
    status = secure.require_mapping(value.get("status"), category, "Pod status")
    statuses = secure.require_list(status.get("containerStatuses"), category, "Pod container statuses")
    matching = [item for item in statuses if isinstance(item, dict) and item.get("name") == PROBE_CONTAINER]
    if len(matching) != 1:
        raise AcceptanceError(category, "Probe Pod does not expose one exact container status.")
    return matching[0]


def runtime_image_digest(image_id: object, category: str) -> str:
    if not isinstance(image_id, str) or not image_id or any(character.isspace() for character in image_id):
        raise AcceptanceError(category, "Probe runtime image ID is not a canonical digest reference.")
    candidate = image_id.rsplit("@", 1)[1] if "@" in image_id else image_id.rsplit("/", 1)[-1]
    if not contract.SHA256_TOKEN.fullmatch(candidate):
        raise AcceptanceError(category, "Probe runtime image ID is not a canonical SHA-256 digest reference.")
    return candidate


def validate_running_pod(
    value: dict[str, Any],
    name: str,
    expected_node: str,
    expected_image: str,
    category: str,
) -> tuple[str, dict[str, Any]]:
    _, pod_uid = object_metadata(value, "Pod", name, NAMESPACE, category)
    spec = secure.require_mapping(value.get("spec"), category, "Pod spec")
    status = secure.require_mapping(value.get("status"), category, "Pod status")
    if spec.get("nodeName") != expected_node or status.get("phase") != "Running":
        raise AcceptanceError(category, "Probe Pod is not Running on the protected Node.")
    container = pod_container_status(value, category)
    if container.get("restartCount") != 0 or not isinstance(container.get("state"), dict) or "running" not in container["state"]:
        raise AcceptanceError(category, "Probe container is not a never-restarted running process.")
    expected_digest = expected_image.rsplit("@", 1)[1]
    if runtime_image_digest(container.get("imageID"), category) != expected_digest:
        raise AcceptanceError(category, "Probe runtime image ID differs from the protected image digest.")
    return pod_uid, container


def wait_for_running_pod(
    client: LifecycleClient,
    name: str,
    node_name: str,
    image: str,
    category: str,
) -> tuple[dict[str, Any], str]:
    def observe() -> tuple[dict[str, Any], str] | None:
        pod = client.try_get_object("pod", name, namespace=NAMESPACE)
        if pod is None:
            raise AcceptanceError(category, "Probe Pod disappeared before reaching Running.")
        phase = secure.nested(pod, "status", "phase")
        if phase in {"Failed", "Succeeded"}:
            raise AcceptanceError(category, "Probe Pod terminated before lifecycle observation completed.")
        if phase != "Running":
            return None
        pod_uid, _ = validate_running_pod(pod, name, node_name, image, category)
        return pod, pod_uid

    return wait_until(RESOURCE_TIMEOUT_SECONDS, category, observe)


def list_items(value: dict[str, Any], category: str, label: str) -> list[dict[str, Any]]:
    items = secure.require_list(value.get("items"), category, label)
    if not all(isinstance(item, dict) for item in items):
        raise AcceptanceError(category, f"{label} contains a malformed object.")
    return items


def matching_attachments(
    client: LifecycleClient,
    pv_name: str,
    *,
    node_name: str | None = None,
) -> list[dict[str, Any]]:
    document = client.list_cluster_objects("volumeattachments.storage.k8s.io")
    matches: list[dict[str, Any]] = []
    for item in list_items(document, "attachment-read-failed", "VolumeAttachment list"):
        spec = secure.require_mapping(item.get("spec"), "attachment-read-failed", "VolumeAttachment spec")
        source = secure.require_mapping(spec.get("source"), "attachment-read-failed", "VolumeAttachment source")
        if source.get("persistentVolumeName") != pv_name:
            continue
        if node_name is not None and spec.get("nodeName") != node_name:
            continue
        matches.append(item)
    return matches


def observe_attached_volume(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
    node_name: str,
    category: str,
) -> tuple[dict[str, Any], str] | None:
    if state.pv_name is None:
        raise AcceptanceError("internal-failure", "Attachment observation started before PV binding.")
    matches = matching_attachments(client, state.pv_name, node_name=node_name)
    live = [item for item in matches if secure.nested(item, "metadata", "deletionTimestamp") is None]
    if not live:
        return None
    if len(live) != 1:
        raise AcceptanceError(category, "Multiple live VolumeAttachments exist for the protected Node and PV.")
    attachment = live[0]
    metadata, uid = object_metadata(
        attachment,
        "VolumeAttachment",
        str(secure.nested(attachment, "metadata", "name")),
        None,
        category,
    )
    if metadata.get("namespace") is not None:
        raise AcceptanceError(category, "VolumeAttachment must be cluster scoped.")
    spec = secure.require_mapping(attachment.get("spec"), category, "VolumeAttachment spec")
    status_value = attachment.get("status", {})
    status = secure.require_mapping(status_value, category, "VolumeAttachment status")
    if spec.get("attacher") != expected.csi_driver or spec.get("nodeName") != node_name:
        raise AcceptanceError(category, "VolumeAttachment attacher or Node differs from protected inventory.")
    if status.get("attachError") not in (None, {}):
        raise AcceptanceError(category, "VolumeAttachment reported an attach error.")
    attached = status.get("attached")
    if attached in (None, False):
        return None
    if attached is not True:
        raise AcceptanceError(category, "VolumeAttachment attached state is malformed.")
    return attachment, uid


def validate_attached_volume(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
    node_name: str,
    category: str,
) -> tuple[dict[str, Any], str]:
    result = observe_attached_volume(client, expected, state, node_name, category)
    if result is None:
        raise AcceptanceError(category, "Protected VolumeAttachment is absent or not cleanly attached.")
    return result


def wait_for_attachment(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
    node_name: str,
    category: str,
) -> tuple[dict[str, Any], str]:
    def observe() -> tuple[dict[str, Any], str] | None:
        return observe_attached_volume(client, expected, state, node_name, category)

    return wait_until(RESOURCE_TIMEOUT_SECONDS, category, observe)


def wait_for_attachment_absent(
    client: LifecycleClient,
    state: LifecycleState,
    attachment_uid: str,
    category: str,
) -> int:
    if state.pv_name is None:
        raise AcceptanceError("internal-failure", "Detach observation started before PV binding.")
    started = time.monotonic()

    def observe() -> bool | None:
        for item in matching_attachments(client, state.pv_name):
            uid = secure.nested(item, "metadata", "uid")
            if uid == attachment_uid:
                return None
        return True

    wait_until(DELETE_TIMEOUT_SECONDS, category, observe)
    return max(1, math.ceil((time.monotonic() - started) * 1000))


def parse_probe_result(content: bytes, expected_mode: str, expected_attempt_id: str) -> dict[str, Any]:
    category = "probe-log-invalid"
    if not content or len(content) > MAX_PROBE_LOG_BYTES or b"\r" in content or b"\x00" in content:
        raise AcceptanceError(category, "Probe log is outside the reviewed byte contract.")
    if content.count(b"\n") not in {0, 1} or (b"\n" in content and not content.endswith(b"\n")):
        raise AcceptanceError(category, "Probe log must contain exactly one JSON record.")
    payload = content[:-1] if content.endswith(b"\n") else content
    try:
        value = secure.strict_json_bytes(payload)
    except (UnicodeError, ValueError, json.JSONDecodeError) as error:
        raise AcceptanceError(category, "Probe log is not strict duplicate-free JSON.") from error
    result = exact_keys(
        value,
        {"schema", "mode", "attemptId", "canarySha256", "canaryBytes", "durability"},
        category,
        "probe result",
    )
    if result["schema"] != contract.PROBE_SCHEMA or result["mode"] != expected_mode:
        raise AcceptanceError(category, "Probe protocol schema or mode differs from the reviewed command.")
    if result["attemptId"] != expected_attempt_id:
        raise AcceptanceError(category, "Probe attempt identity differs from the protected input.")
    if not isinstance(result["canarySha256"], str) or not contract.SHA256_HEX.fullmatch(result["canarySha256"]):
        raise AcceptanceError(category, "Probe canary digest is not canonical SHA-256.")
    if result["canaryBytes"] != 32 or result["durability"] != "file-flush-and-directory-fsync":
        raise AcceptanceError(category, "Probe durability or canary size differs from the reviewed protocol.")
    return result


def pod_unschedulable(value: dict[str, Any]) -> bool:
    status = secure.require_mapping(value.get("status"), "rwop-exclusivity-failed", "contender Pod status")
    if status.get("phase") != "Pending":
        return False
    conditions = status.get("conditions", [])
    if not isinstance(conditions, list):
        raise AcceptanceError("rwop-exclusivity-failed", "Contender Pod conditions are malformed.")
    scheduled = [
        item for item in conditions
        if isinstance(item, dict) and item.get("type") == "PodScheduled"
    ]
    return (
        len(scheduled) == 1
        and scheduled[0].get("status") == "False"
        and scheduled[0].get("reason") == "Unschedulable"
    )


def observe_rwop_exclusivity(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
    source_uid: str,
    source_attachment_uid: str,
    contender_uid: str,
) -> dict[str, object]:
    started = time.monotonic()
    saw_unschedulable = False
    while True:
        contender = client.try_get_object("pod", state.contender_pod_name, namespace=NAMESPACE)
        if contender is None:
            raise AcceptanceError("rwop-exclusivity-failed", "RWOP contender disappeared during the observation window.")
        _, observed_contender_uid = object_metadata(
            contender, "Pod", state.contender_pod_name, NAMESPACE, "rwop-exclusivity-failed"
        )
        if observed_contender_uid != contender_uid:
            raise AcceptanceError("rwop-exclusivity-failed", "RWOP contender UID changed during observation.")
        if secure.nested(contender, "status", "phase") != "Pending":
            raise AcceptanceError("rwop-exclusivity-failed", "RWOP contender left Pending while the source held the claim.")
        if secure.nested(contender, "spec", "nodeName") not in (None, ""):
            raise AcceptanceError("rwop-exclusivity-failed", "RWOP contender was assigned to a Node while the source held the claim.")
        saw_unschedulable = saw_unschedulable or pod_unschedulable(contender)

        source = client.try_get_object("pod", state.source_pod_name, namespace=NAMESPACE)
        if source is None:
            raise AcceptanceError("rwop-exclusivity-failed", "Source Pod disappeared during RWOP observation.")
        _, observed_source_uid = validate_running_pod(
            source,
            state.source_pod_name,
            expected.source_node_name,
            expected.probe_image,
            "rwop-exclusivity-failed",
        )
        if observed_source_uid != source_uid:
            raise AcceptanceError("rwop-exclusivity-failed", "Source Pod UID changed during RWOP observation.")
        _, observed_attachment_uid = validate_attached_volume(
            client,
            expected,
            state,
            expected.source_node_name,
            "rwop-exclusivity-failed",
        )
        if observed_attachment_uid != source_attachment_uid:
            raise AcceptanceError("rwop-exclusivity-failed", "Source VolumeAttachment changed during RWOP observation.")
        if state.pv_name is None:
            raise AcceptanceError("internal-failure", "RWOP observation started before PV binding.")
        target_attachments = matching_attachments(client, state.pv_name, node_name=expected.target_node_name)
        if target_attachments:
            raise AcceptanceError("rwop-exclusivity-failed", "RWOP contender created a target VolumeAttachment.")

        elapsed = time.monotonic() - started
        if elapsed >= RWOP_OBSERVATION_SECONDS:
            if not saw_unschedulable:
                raise AcceptanceError("rwop-exclusivity-failed", "RWOP contender never reported Unschedulable.")
            return {
                "contenderPodToken": contract.pseudonym("pod-name", state.contender_pod_name),
                "contenderPodUidToken": contract.pseudonym("pod-uid", contender_uid),
                "targetNodeToken": contract.pseudonym("target-node-name", expected.target_node_name),
                "targetNodeUidToken": contract.pseudonym("target-node-uid", expected.target_node_uid),
                "pendingSeconds": max(RWOP_OBSERVATION_SECONDS, math.floor(elapsed)),
                "unschedulable": True,
                "sourceStillRunning": True,
                "sourceStillAttached": True,
                "noTargetAttachment": True,
            }
        time.sleep(POLL_SECONDS)


def create_and_validate_pod(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
    *,
    name: str,
    node_name: str,
    mode: str,
    category: str,
) -> str:
    created = client.create_object(
        build_probe_pod_manifest(name, state.pvc_name, node_name, expected.probe_image, expected.attempt_id, mode),
        category,
    )
    if created.get("apiVersion") != "v1":
        raise AcceptanceError(category, "Created Pod apiVersion differs from v1.")
    _, pod_uid = object_metadata(created, "Pod", name, NAMESPACE, category)
    spec = secure.require_mapping(created.get("spec"), category, "created Pod spec")
    containers = secure.require_list(spec.get("containers"), category, "created Pod containers")
    if len(containers) != 1 or not isinstance(containers[0], dict):
        raise AcceptanceError(category, "Created Pod does not contain one exact probe container.")
    security = secure.require_mapping(containers[0].get("securityContext"), category, "probe securityContext")
    if security != {
        "allowPrivilegeEscalation": False,
        "capabilities": {"drop": ["ALL"]},
        "readOnlyRootFilesystem": True,
        "runAsGroup": 1654,
        "runAsNonRoot": True,
        "runAsUser": 1654,
    }:
        raise AcceptanceError(category, "Created Pod securityContext differs from restricted policy.")
    return pod_uid


def create_lifecycle_pvc(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
) -> None:
    try:
        created = client.create_object(
            build_pvc_manifest(state.pvc_name, expected.attempt_id),
            "pvc-create-failed",
        )
    except AcceptanceError as error:
        existing = client.try_get_object("persistentvolumeclaim", state.pvc_name, namespace=NAMESPACE)
        if existing is not None:
            annotations = secure.nested(existing, "metadata", "annotations", default={})
            if isinstance(annotations, dict) and annotations.get("coding-agent.openai.com/lifecycle-attempt") == expected.attempt_id:
                state.pvc_created = True
                state.pvc_uid = secure.canonical_uuid(
                    secure.nested(existing, "metadata", "uid"),
                    "pvc-create-ambiguous",
                    "reconciled PVC UID",
                )
                raise AcceptanceError(
                    "pvc-create-ambiguous",
                    "PVC exists after an ambiguous create result and remains under operator custody.",
                ) from error
        raise
    state.pvc_created = True
    state.pvc_uid = secure.canonical_uuid(
        secure.nested(created, "metadata", "uid"),
        "pvc-create-mismatch",
        "created PVC UID",
    )
    validated_uid = validate_created_pvc(created, state.pvc_name)
    if validated_uid != state.pvc_uid:
        raise AcceptanceError("pvc-create-mismatch", "Created PVC UID changed during response validation.")


def validate_retained_custody(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
    storage: dict[str, object],
) -> dict[str, object]:
    if state.pv_name is None or state.volume_handle is None:
        raise AcceptanceError("internal-failure", "Cleanup custody started before storage binding.")
    pvc = client.try_get_object("persistentvolumeclaim", state.pvc_name, namespace=NAMESPACE)
    pv = client.try_get_object("persistentvolume", state.pv_name, namespace=None)
    if pvc is None or pv is None:
        raise AcceptanceError("custody-mismatch", "Retained PVC or PV disappeared before custody transfer.")
    current = validate_bound_storage(pvc, pv, expected, state)
    for key in ("pvcToken", "pvcUidToken", "pvToken", "pvUidToken", "volumeHandleToken"):
        if current[key] != storage[key]:
            raise AcceptanceError("custody-mismatch", "Retained storage identity changed before custody transfer.")
    return {
        "pvcRetainedForCustody": True,
        "pvcStillBound": True,
        "manualCleanupRequired": True,
        "pvcToken": storage["pvcToken"],
        "pvToken": storage["pvToken"],
        "volumeHandleToken": storage["volumeHandleToken"],
        "cleanupCustodyToken": cleanup_custody_token(expected, state),
    }


def cleanup_custody_token(expected: contract.EvidenceExpectations, state: LifecycleState) -> str:
    material = "\0".join(
        value for value in (
            expected.attempt_id,
            expected.change_id,
            state.pvc_name,
            state.pvc_uid or "unobserved",
            state.pv_name or "unobserved",
            state.pv_uid or "unobserved",
            state.volume_handle or "unobserved",
        )
    )
    return contract.pseudonym("cleanup-custody", material)


def validate_cluster_preconditions(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    credential_id: str,
) -> None:
    validate_versions(client.json(["version", "--output=json"], category="version-read-failed"), expected)
    validate_lifecycle_identity(client.whoami(), credential_id)
    validate_permissions(client)
    validate_namespace(client.get_object("namespace", NAMESPACE), expected.namespace_uid)
    validate_storage_class(
        client.get_object("storageclass.storage.k8s.io", contract.WORKSPACE_STORAGE_CLASS_NAME),
        expected,
    )
    validate_csi_driver(client.get_object("csidriver.storage.k8s.io", expected.csi_driver), expected)
    validate_node(
        client.get_object("node", expected.source_node_name),
        expected.source_node_name,
        expected.source_node_uid,
        "source-node-uid-mismatch",
    )
    validate_node(
        client.get_object("node", expected.target_node_name),
        expected.target_node_name,
        expected.target_node_uid,
        "target-node-uid-mismatch",
    )


def run_acceptance(
    expected: contract.EvidenceExpectations,
    client: LifecycleClient,
    credential_id: str,
    state: LifecycleState,
) -> dict[str, object]:
    validate_cluster_preconditions(client, expected, credential_id)
    timeline = Timeline()

    create_lifecycle_pvc(client, expected, state)
    source_uid = create_and_validate_pod(
        client,
        expected,
        state,
        name=state.source_pod_name,
        node_name=expected.source_node_name,
        mode="write",
        category="source-pod-create-failed",
    )
    _, _, storage = wait_for_bound_storage(client, expected, state)
    _, observed_source_uid = wait_for_running_pod(
        client,
        state.source_pod_name,
        expected.source_node_name,
        expected.probe_image,
        "source-probe-not-running",
    )
    if observed_source_uid != source_uid:
        raise AcceptanceError("source-pod-uid-mismatch", "Source Pod UID changed after creation.")
    _, source_attachment_uid = wait_for_attachment(
        client,
        expected,
        state,
        expected.source_node_name,
        "source-attachment-failed",
    )
    state.source_attachment_uid = source_attachment_uid
    source_probe = parse_probe_result(
        client.pod_logs(state.source_pod_name), "write", expected.attempt_id
    )
    source_write = {
        "podToken": contract.pseudonym("pod-name", state.source_pod_name),
        "podUidToken": contract.pseudonym("pod-uid", source_uid),
        "nodeToken": contract.pseudonym("source-node-name", expected.source_node_name),
        "nodeUidToken": contract.pseudonym("source-node-uid", expected.source_node_uid),
        "sourceAttachmentUidToken": contract.pseudonym("volume-attachment-uid", source_attachment_uid),
        "canarySha256": source_probe["canarySha256"],
        "probeSchema": contract.PROBE_SCHEMA,
        "probeImage": expected.probe_image,
        "durability": source_probe["durability"],
        "running": True,
        "attached": True,
    }
    timeline.record("source-write-attached")

    contender_uid = create_and_validate_pod(
        client,
        expected,
        state,
        name=state.contender_pod_name,
        node_name=expected.target_node_name,
        mode="read",
        category="contender-pod-create-failed",
    )
    rwop = observe_rwop_exclusivity(
        client,
        expected,
        state,
        source_uid,
        source_attachment_uid,
        contender_uid,
    )
    timeline.record("rwop-contender-rejected")
    client.delete_pod(state.contender_pod_name, ignore_not_found=False)
    state.contender_deleted = True

    client.delete_pod(state.source_pod_name, ignore_not_found=False)
    state.source_deleted = True
    source_detach_ms = wait_for_attachment_absent(
        client, state, source_attachment_uid, "source-detach-timeout"
    )
    source_detach = {
        "sourcePodDeleted": True,
        "sourceDetached": True,
        "attachmentUidToken": source_write["sourceAttachmentUidToken"],
        "elapsedMilliseconds": source_detach_ms,
    }
    timeline.record("source-detached")

    target_uid = create_and_validate_pod(
        client,
        expected,
        state,
        name=state.target_pod_name,
        node_name=expected.target_node_name,
        mode="read",
        category="target-pod-create-failed",
    )
    _, observed_target_uid = wait_for_running_pod(
        client,
        state.target_pod_name,
        expected.target_node_name,
        expected.probe_image,
        "target-probe-not-running",
    )
    if observed_target_uid != target_uid:
        raise AcceptanceError("target-pod-uid-mismatch", "Target Pod UID changed after creation.")
    _, target_attachment_uid = wait_for_attachment(
        client,
        expected,
        state,
        expected.target_node_name,
        "target-attachment-failed",
    )
    state.target_attachment_uid = target_attachment_uid
    if target_attachment_uid == source_attachment_uid:
        raise AcceptanceError(
            "attachment-uid-reuse",
            "Cross-node reattach must create a distinct VolumeAttachment UID.",
        )
    target_probe = parse_probe_result(client.pod_logs(state.target_pod_name), "read", expected.attempt_id)
    if target_probe["canarySha256"] != source_probe["canarySha256"]:
        raise AcceptanceError("canary-drift", "Cross-node reattach did not recover the exact source canary digest.")
    target_read = {
        "podToken": contract.pseudonym("pod-name", state.target_pod_name),
        "podUidToken": contract.pseudonym("pod-uid", target_uid),
        "nodeToken": contract.pseudonym("target-node-name", expected.target_node_name),
        "nodeUidToken": contract.pseudonym("target-node-uid", expected.target_node_uid),
        "targetAttachmentUidToken": contract.pseudonym("volume-attachment-uid", target_attachment_uid),
        "canarySha256": target_probe["canarySha256"],
        "probeSchema": contract.PROBE_SCHEMA,
        "probeImage": expected.probe_image,
        "durability": target_probe["durability"],
        "running": True,
        "targetAttached": True,
    }
    timeline.record("target-read-attached")

    client.delete_pod(state.target_pod_name, ignore_not_found=False)
    state.target_deleted = True
    target_detach_ms = wait_for_attachment_absent(
        client, state, target_attachment_uid, "target-detach-timeout"
    )
    target_detach = {
        "targetPodDeleted": True,
        "targetDetached": True,
        "attachmentUidToken": target_read["targetAttachmentUidToken"],
        "elapsedMilliseconds": target_detach_ms,
    }
    timeline.record("target-detached")

    custody = validate_retained_custody(client, expected, state, storage)
    timeline.record("pvc-retained")
    document: dict[str, object] = {
        "schema": contract.SCHEMA,
        "status": "passed",
        "recordedAtUtc": canonical_utc(),
        "expectationBinding": contract.expectation_binding(expected),
        "cluster": {
            "namespaceToken": contract.pseudonym("namespace", NAMESPACE),
            "namespaceUidToken": contract.pseudonym("namespace-uid", expected.namespace_uid),
            "clientVersion": expected.client_version,
            "serverVersion": expected.server_version,
            "identityVerified": True,
        },
        "authorization": {
            "subjectToken": contract.pseudonym("acceptance-subject", contract.EXPECTED_SUBJECT),
            "credentialIdVerified": True,
            "leastPrivilegeVerified": True,
            "requiredChecks": len(contract.REQUIRED_PERMISSIONS),
            "forbiddenChecks": len(contract.FORBIDDEN_PERMISSIONS),
        },
        "storage": storage,
        "sourceWrite": source_write,
        "rwopExclusivity": rwop,
        "sourceDetach": source_detach,
        "targetRead": target_read,
        "targetDetach": target_detach,
        "custody": custody,
        "timeline": timeline.items,
        "limitations": list(contract.LIMITATIONS),
    }
    contract.validate_passed_document(document, expected)
    return document


def write_evidence(directory: Path, document: dict[str, object]) -> None:
    content = (json.dumps(document, indent=2, sort_keys=True, ensure_ascii=True) + "\n").encode("utf-8")
    digest = hashlib.sha256(content).hexdigest()
    sidecar = f"{digest}  {contract.EVIDENCE_NAME}\n".encode("ascii")
    for name, payload in ((contract.EVIDENCE_NAME, content), (contract.SIDECAR_NAME, sidecar)):
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_CLOEXEC", 0)
        if hasattr(os, "O_NOFOLLOW"):
            flags |= os.O_NOFOLLOW
        try:
            descriptor = os.open(directory / name, flags, 0o600)
            with os.fdopen(descriptor, "wb") as stream:
                stream.write(payload)
                stream.flush()
                os.fsync(stream.fileno())
            (directory / name).chmod(0o600)
        except OSError as error:
            raise AcceptanceError("evidence-write-failed", "CSI lifecycle evidence could not be written safely.") from error
    descriptor = os.open(
        directory,
        os.O_RDONLY | os.O_DIRECTORY | os.O_CLOEXEC | getattr(os, "O_NOFOLLOW", 0),
    )
    try:
        os.fsync(descriptor)
    finally:
        os.close(descriptor)


def cleanup_evidence_staging(parent_descriptor: int, staging_name: str) -> None:
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_CLOEXEC | getattr(os, "O_NOFOLLOW", 0)
    staging_descriptor: int | None = None
    try:
        staging_descriptor = os.open(staging_name, flags, dir_fd=parent_descriptor)
        entries = set(os.listdir(staging_descriptor))
        if not entries.issubset({contract.EVIDENCE_NAME, contract.SIDECAR_NAME}):
            raise AcceptanceError("evidence-write-failed", "Unsafe evidence staging was preserved for investigation.")
        for name in sorted(entries):
            metadata = os.stat(name, dir_fd=staging_descriptor, follow_symlinks=False)
            if not stat.S_ISREG(metadata.st_mode) or metadata.st_nlink != 1 or secure.has_reparse_point(metadata):
                raise AcceptanceError("evidence-write-failed", "Unsafe evidence staging entry was preserved.")
        for name in sorted(entries):
            os.unlink(name, dir_fd=staging_descriptor)
        os.fsync(staging_descriptor)
        os.close(staging_descriptor)
        staging_descriptor = None
        os.rmdir(staging_name, dir_fd=parent_descriptor)
        os.fsync(parent_descriptor)
    finally:
        if staging_descriptor is not None:
            os.close(staging_descriptor)


def publish_evidence(
    directory: Path,
    document: dict[str, object],
    expected: contract.EvidenceExpectations,
    *,
    require_passed: bool,
) -> None:
    if os.path.lexists(directory):
        raise AcceptanceError("output-unsafe", "CSI lifecycle evidence output already exists.")
    parent = directory.parent
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_CLOEXEC | getattr(os, "O_NOFOLLOW", 0)
    parent_descriptor: int | None = None
    staging_name: str | None = None
    published = False
    try:
        parent_descriptor = os.open(parent, flags)
        parent_metadata = os.fstat(parent_descriptor)
        path_metadata = os.stat(parent, follow_symlinks=False)
        if (
            not stat.S_ISDIR(parent_metadata.st_mode)
            or secure.stable_node_identity(parent_metadata) != secure.stable_node_identity(path_metadata)
            or secure.has_reparse_point(path_metadata)
            or stat.S_IMODE(parent_metadata.st_mode) & 0o022
        ):
            raise AcceptanceError("output-unsafe", "Evidence output parent identity or permissions are unsafe.")
        for _ in range(32):
            candidate = f".coding-agent-csi-lifecycle-evidence-{uuid.uuid4().hex}.staging"
            try:
                os.mkdir(candidate, 0o700, dir_fd=parent_descriptor)
                staging_name = candidate
                break
            except FileExistsError:
                continue
        if staging_name is None:
            raise AcceptanceError("evidence-write-failed", "Private lifecycle evidence staging could not be allocated.")
        staging = parent / staging_name
        staging.chmod(0o700)
        write_evidence(staging, document)
        contract.validate_evidence_directory(staging, expected, require_passed=require_passed)
        secure.rename_directory_no_replace(parent_descriptor, staging_name, directory.name)
        published = True
        os.fsync(parent_descriptor)
        contract.validate_evidence_directory(directory, expected, require_passed=require_passed)
    except AcceptanceError:
        raise
    except (OSError, UnicodeError, ValueError) as error:
        raise AcceptanceError("evidence-write-failed", "CSI lifecycle evidence publication failed closed.") from error
    finally:
        if parent_descriptor is not None:
            try:
                if staging_name is not None and not published:
                    cleanup_evidence_staging(parent_descriptor, staging_name)
            finally:
                os.close(parent_descriptor)


def reconcile_retained_storage(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
) -> None:
    pvc = client.try_get_object("persistentvolumeclaim", state.pvc_name, namespace=NAMESPACE)
    if pvc is None:
        return
    annotations = secure.nested(pvc, "metadata", "annotations", default={})
    if not isinstance(annotations, dict) or annotations.get("coding-agent.openai.com/lifecycle-attempt") != expected.attempt_id:
        return
    state.pvc_created = True
    uid = secure.nested(pvc, "metadata", "uid")
    if isinstance(uid, str):
        state.pvc_uid = uid
    pv_name = secure.nested(pvc, "spec", "volumeName")
    if not isinstance(pv_name, str) or not pv_name:
        return
    state.pv_name = pv_name
    pv = client.try_get_object("persistentvolume", pv_name, namespace=None)
    if pv is None:
        return
    pv_uid = secure.nested(pv, "metadata", "uid")
    if isinstance(pv_uid, str):
        state.pv_uid = pv_uid
    handle = secure.nested(pv, "spec", "csi", "volumeHandle")
    if isinstance(handle, str):
        state.volume_handle = handle


def best_effort_cleanup_pods(
    client: LifecycleClient,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
) -> None:
    for name in (state.target_pod_name, state.contender_pod_name, state.source_pod_name):
        try:
            pod = client.try_get_object("pod", name, namespace=NAMESPACE)
            if pod is None:
                continue
            annotations = secure.nested(pod, "metadata", "annotations", default={})
            if not isinstance(annotations, dict) or annotations.get("coding-agent.openai.com/lifecycle-attempt") != expected.attempt_id:
                continue
            client.delete_pod(name, ignore_not_found=True)
        except (AcceptanceError, OSError, ValueError):
            pass
    try:
        reconcile_retained_storage(client, expected, state)
    except (AcceptanceError, OSError, ValueError):
        pass


def failed_document(
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
    category: str,
) -> dict[str, object]:
    retained = state.pvc_created
    return {
        "schema": contract.SCHEMA,
        "status": "failed",
        "recordedAtUtc": canonical_utc(),
        "expectationBinding": contract.expectation_binding(expected),
        "failure": {"category": category},
        "custody": {
            "manualCleanupRequired": retained,
            "pvcRetainedForCustody": retained,
            "cleanupCustodyToken": cleanup_custody_token(expected, state),
        },
        "limitations": list(contract.LIMITATIONS),
    }


def persist_failure(
    directory: Path,
    expected: contract.EvidenceExpectations,
    state: LifecycleState,
    category: str,
) -> None:
    if os.path.lexists(directory):
        return
    document = failed_document(expected, state, category)
    contract.validate_failure_document(document, expected)
    publish_evidence(directory, document, expected, require_passed=False)


# Protected CLI contract: --expected-workspace-storage-class-uid,
# --expected-csi-driver-uid, --expected-source-node-uid, and
# --expected-target-node-uid are required by contract.add_expectation_arguments.
def parser() -> argparse.ArgumentParser:
    value = argparse.ArgumentParser(description=__doc__)
    value.add_argument("--kubectl", required=True, type=Path)
    value.add_argument("--kubeconfig", required=True, type=Path)
    value.add_argument("--output-dir", required=True, type=Path)
    value.add_argument("--expected-token-audience", required=True)
    value.add_argument("--acknowledge-retained-volume-custody", required=True, choices=("yes",))
    value.add_argument(
        "--stale-runtime-minimum-age-seconds",
        type=int,
        default=secure.DEFAULT_STALE_RUNTIME_AGE_SECONDS,
    )
    value.add_argument(
        "--stale-runtime-reap-seconds",
        type=int,
        default=secure.DEFAULT_STALE_RUNTIME_REAP_SECONDS,
    )
    contract.add_expectation_arguments(value)
    return value


def main() -> int:
    args = parser().parse_args()
    expected: contract.EvidenceExpectations | None = None
    state: LifecycleState | None = None
    inputs_validated = False
    try:
        secure.require_production_platform()
        validate_expectation_acknowledgement(args.acknowledge_retained_volume_custody)
        expected = contract.expectations_from_args(args)
        contract.validate_expectations(expected)
        state = resource_names(expected.attempt_id)
        snapshot = secure.validate_local_paths(
            args.kubectl,
            args.kubeconfig,
            args.output_dir,
            expected.kubectl_sha256,
        )
        inputs_validated = True
        reap_summary = secure.reap_stale_private_runtimes(
            args.output_dir.parent,
            minimum_age_seconds=args.stale_runtime_minimum_age_seconds,
            maximum_elapsed_seconds=args.stale_runtime_reap_seconds,
        )
        if reap_summary.retained:
            raise AcceptanceError(
                "runtime-reap-unsafe",
                "Ambiguous stale runtime candidates were retained for operator isolation.",
            )
        runtime = secure.create_private_runtime(args.output_dir.parent, snapshot)
        client: LifecycleClient | None = None
        document: dict[str, object] | None = None
        try:
            client = LifecycleClient(
                runtime.kubectl,
                runtime.kubeconfig,
                runtime.cache,
                expected.context,
                NAMESPACE,
            )
            try:
                token_audit = audit_lifecycle_kubeconfig(expected, client, args.expected_token_audience)
                document = run_acceptance(expected, client, token_audit.credential_id, state)
            finally:
                if document is None:
                    best_effort_cleanup_pods(client, expected, state)
        finally:
            try:
                if client is not None:
                    client.close()
            finally:
                secure.cleanup_private_runtime(runtime)
        if document is None:
            raise AcceptanceError("internal-failure", "Lifecycle acceptance produced no terminal document.")
        publish_evidence(args.output_dir, document, expected, require_passed=True)
    except AcceptanceError as error:
        if inputs_validated and expected is not None and state is not None:
            try:
                persist_failure(args.output_dir, expected, state, error.category)
            except (AcceptanceError, OSError, UnicodeError, ValueError):
                pass
        print(f"Kubernetes workspace CSI lifecycle acceptance failed [{error.category}]: {error}", file=sys.stderr)
        return 1
    except (OSError, UnicodeError, ValueError) as error:
        if inputs_validated and expected is not None and state is not None:
            try:
                persist_failure(args.output_dir, expected, state, "unexpected-failure")
            except (AcceptanceError, OSError, UnicodeError, ValueError):
                pass
        print(f"Kubernetes workspace CSI lifecycle acceptance failed [unexpected-failure]: {error}", file=sys.stderr)
        return 1
    print("Kubernetes workspace CSI lifecycle acceptance: PASS (Retain PVC/PV require operator cleanup).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
