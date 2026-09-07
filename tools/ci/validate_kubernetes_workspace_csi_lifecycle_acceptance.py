#!/usr/bin/env python3
"""Validate low-sensitivity evidence from a destructive workspace CSI lifecycle gate."""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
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

SCHEMA = "coding-agent-kubernetes-workspace-csi-lifecycle/v1"
PROBE_SCHEMA = "coding-agent-csi-probe/v1"
EVIDENCE_NAME = "workspace-csi-lifecycle-evidence.json"
SIDECAR_NAME = f"{EVIDENCE_NAME}.sha256"
TOKEN_DOMAIN = SCHEMA
EXPECTED_NAMESPACE = "coding-agent-storage-acceptance"
EXPECTED_SUBJECT = (
    "system:serviceaccount:coding-agent-storage-acceptance:"
    "coding-agent-workspace-csi-lifecycle-acceptance"
)
EXPECTED_GROUPS = frozenset({
    "system:authenticated",
    "system:serviceaccounts",
    "system:serviceaccounts:coding-agent-storage-acceptance",
})
SERVICE_ACCOUNT_CREDENTIAL_ID_KEY = "authentication.kubernetes.io/credential-id"
WORKSPACE_STORAGE_CLASS_NAME = "coding-agent-workspace-rwop"
MAX_EVIDENCE_BYTES = 1024 * 1024
MAX_SIDECAR_BYTES = 256
SHA256_HEX = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
SHA256_TOKEN = re.compile(r"^sha256:[0-9a-f]{64}$", re.ASCII)
DIGEST_IMAGE = re.compile(r"^[^\s@]+@sha256:[0-9a-f]{64}$", re.ASCII)
FAILURE_CATEGORY = re.compile(r"^[a-z][a-z0-9-]{0,62}$", re.ASCII)
DNS_SUBDOMAIN = re.compile(
    r"^[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?$",
    re.ASCII,
)
CSI_DRIVER = re.compile(
    r"^(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+"
    r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$",
    re.ASCII,
)
KUBERNETES_VERSION = re.compile(r"^v1\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.-]+)?$", re.ASCII)
CANONICAL_PHASES = (
    "source-write-attached",
    "rwop-contender-rejected",
    "source-detached",
    "target-read-attached",
    "target-detached",
    "pvc-retained",
)
LIMITATIONS = (
    "This gate uses a disposable staging PVC and never mutates the production workspace PVC.",
    "It proves dynamic provisioning, ReadWriteOncePod exclusion, orderly Pod deletion, detach, cross-node reattach, and durable canary recovery for one reviewed CSI path.",
    "It does not prove non-graceful node failure, power loss, out-of-service taint recovery, control-plane partition, or multi-zone disaster recovery.",
    "The StorageClass uses Retain; the bound probe PVC and backing volume remain under explicit operator cleanup custody after the gate.",
    "The evidence sidecar detects accidental drift only; protected CI artifact storage and authenticated provenance remain required.",
)
FORBIDDEN_FIELD_NAMES = frozenset({
    "message", "node", "nodename", "podname", "pvcname", "pvname", "stderr", "stdout",
    "volumehandle", "uid", "username", "kubeconfig", "command", "secret", "token",
})




@dataclass(frozen=True)
class PermissionCheck:
    verb: str
    resource: str
    name: str | None = None
    subresource: str | None = None
    namespaced: bool = True


REQUIRED_PERMISSIONS = (
    PermissionCheck("get", "namespaces", EXPECTED_NAMESPACE, namespaced=False),
    PermissionCheck("get", "storageclasses.storage.k8s.io", WORKSPACE_STORAGE_CLASS_NAME, namespaced=False),
    PermissionCheck("get", "csidrivers.storage.k8s.io", namespaced=False),
    PermissionCheck("list", "csidrivers.storage.k8s.io", namespaced=False),
    PermissionCheck("get", "nodes", namespaced=False),
    PermissionCheck("list", "nodes", namespaced=False),
    PermissionCheck("get", "persistentvolumes", namespaced=False),
    PermissionCheck("list", "persistentvolumes", namespaced=False),
    PermissionCheck("watch", "persistentvolumes", namespaced=False),
    PermissionCheck("get", "volumeattachments.storage.k8s.io", namespaced=False),
    PermissionCheck("list", "volumeattachments.storage.k8s.io", namespaced=False),
    PermissionCheck("watch", "volumeattachments.storage.k8s.io", namespaced=False),
    PermissionCheck("create", "pods"),
    PermissionCheck("get", "pods"),
    PermissionCheck("list", "pods"),
    PermissionCheck("watch", "pods"),
    PermissionCheck("delete", "pods"),
    PermissionCheck("get", "pods", subresource="log"),
    PermissionCheck("create", "persistentvolumeclaims"),
    PermissionCheck("get", "persistentvolumeclaims"),
    PermissionCheck("list", "persistentvolumeclaims"),
    PermissionCheck("watch", "persistentvolumeclaims"),
    PermissionCheck("delete", "persistentvolumeclaims"),
    PermissionCheck("get", "events"),
    PermissionCheck("list", "events"),
    PermissionCheck("watch", "events"),
)

FORBIDDEN_PERMISSIONS = (
    PermissionCheck("get", "secrets"),
    PermissionCheck("list", "secrets"),
    PermissionCheck("create", "secrets"),
    PermissionCheck("get", "configmaps"),
    PermissionCheck("create", "configmaps"),
    PermissionCheck("create", "serviceaccounts", subresource="token"),
    PermissionCheck("create", "pods", subresource="exec"),
    PermissionCheck("create", "pods", subresource="attach"),
    PermissionCheck("create", "pods", subresource="portforward"),
    PermissionCheck("create", "namespaces", namespaced=False),
    PermissionCheck("patch", "namespaces", namespaced=False),
    PermissionCheck("delete", "namespaces", namespaced=False),
    PermissionCheck("patch", "nodes", namespaced=False),
    PermissionCheck("update", "nodes", namespaced=False),
    PermissionCheck("delete", "nodes", namespaced=False),
    PermissionCheck("patch", "persistentvolumes", namespaced=False),
    PermissionCheck("delete", "persistentvolumes", namespaced=False),
    PermissionCheck("patch", "volumeattachments.storage.k8s.io", namespaced=False),
    PermissionCheck("delete", "volumeattachments.storage.k8s.io", namespaced=False),
    PermissionCheck("create", "storageclasses.storage.k8s.io", namespaced=False),
    PermissionCheck("patch", "storageclasses.storage.k8s.io", namespaced=False),
    PermissionCheck("delete", "storageclasses.storage.k8s.io", namespaced=False),
    PermissionCheck("create", "csidrivers.storage.k8s.io", namespaced=False),
    PermissionCheck("patch", "csidrivers.storage.k8s.io", namespaced=False),
    PermissionCheck("delete", "csidrivers.storage.k8s.io", namespaced=False),
    PermissionCheck("create", "deployments.apps"),
    PermissionCheck("create", "jobs.batch"),
    PermissionCheck("impersonate", "users", namespaced=False),
    PermissionCheck("impersonate", "groups", namespaced=False),
    PermissionCheck("impersonate", "serviceaccounts", namespaced=False),
)


@dataclass(frozen=True)
class EvidenceExpectations:
    context: str
    namespace_uid: str
    storage_class_uid: str
    csi_driver: str
    csi_driver_uid: str
    csi_fs_group_policy: str
    source_node_name: str
    source_node_uid: str
    target_node_name: str
    target_node_uid: str
    probe_image: str
    change_id: str
    attempt_id: str
    kubectl_sha256: str
    api_server: str
    cluster_ca_sha256: str
    client_version: str
    server_version: str


class ContractError(ValueError):
    pass


def fail(message: str) -> None:
    raise ContractError(message)


def canonical_uuid(value: object, label: str) -> str:
    if not isinstance(value, str):
        fail(f"{label} must be a canonical lowercase UUID.")
    try:
        parsed = uuid.UUID(value)
    except ValueError as error:
        raise ContractError(f"{label} must be a canonical lowercase UUID.") from error
    if parsed.int == 0 or str(parsed) != value:
        fail(f"{label} must be a non-zero canonical lowercase UUID.")
    return value


def bounded_string(value: object, label: str, maximum: int = 2048) -> str:
    if (
        not isinstance(value, str)
        or not value
        or len(value.encode("utf-8")) > maximum
        or any(ord(character) < 0x20 or ord(character) == 0x7F for character in value)
    ):
        fail(f"{label} must be a bounded non-empty string.")
    return value


def pseudonym(label: str, value: str) -> str:
    payload = f"{TOKEN_DOMAIN}\0{label}\0{value}".encode("utf-8")
    return f"sha256:{hashlib.sha256(payload).hexdigest()}"


def validate_https_origin(value: str) -> None:
    parsed = urllib.parse.urlsplit(value)
    if (
        parsed.scheme != "https"
        or not parsed.hostname
        or parsed.username is not None
        or parsed.password is not None
        or parsed.path not in ("", "/")
        or parsed.query
        or parsed.fragment
    ):
        fail("Expected Kubernetes API server must be a canonical HTTPS origin.")
    if parsed.hostname != parsed.hostname.lower() or value.endswith("/"):
        fail("Expected Kubernetes API server must be a canonical HTTPS origin without trailing slash.")
    try:
        port = parsed.port
    except ValueError as error:
        raise ContractError("Expected Kubernetes API server port is invalid.") from error
    expected = f"https://{parsed.hostname}" + (f":{port}" if port is not None else "")
    if value != expected:
        fail("Expected Kubernetes API server must be a canonical HTTPS origin.")


def validate_expectations(expected: EvidenceExpectations) -> None:
    bounded_string(expected.context, "Kubernetes context", 512)
    canonical_uuid(expected.namespace_uid, "Acceptance namespace UID")
    canonical_uuid(expected.storage_class_uid, "Workspace StorageClass UID")
    if not CSI_DRIVER.fullmatch(expected.csi_driver):
        fail("Expected CSI driver must be a canonical fully-qualified CSI provisioner name.")
    canonical_uuid(expected.csi_driver_uid, "CSI driver UID")
    if expected.csi_fs_group_policy not in {"File", "ReadWriteOnceWithFSType"}:
        fail("Expected CSI fsGroupPolicy must be File or ReadWriteOnceWithFSType.")
    for name, value in (
        ("source node name", expected.source_node_name),
        ("target node name", expected.target_node_name),
    ):
        if not DNS_SUBDOMAIN.fullmatch(value):
            fail(f"Expected {name} must be a canonical DNS subdomain.")
    canonical_uuid(expected.source_node_uid, "Source node UID")
    canonical_uuid(expected.target_node_uid, "Target node UID")
    if expected.source_node_name == expected.target_node_name:
        fail("Source and target node names must be distinct protected inputs.")
    if expected.source_node_uid == expected.target_node_uid:
        fail("Source and target node UIDs must be distinct protected inputs.")
    if not DIGEST_IMAGE.fullmatch(expected.probe_image):
        fail("CSI probe image must be an immutable OCI digest reference.")
    bounded_string(expected.change_id, "Change ID", 256)
    canonical_uuid(expected.attempt_id, "CSI lifecycle attempt ID")
    for label, digest in (
        ("kubectl SHA-256", expected.kubectl_sha256),
        ("cluster CA SHA-256", expected.cluster_ca_sha256),
    ):
        if not SHA256_HEX.fullmatch(digest):
            fail(f"Expected {label} must be canonical lowercase SHA-256.")
    validate_https_origin(expected.api_server)
    if not KUBERNETES_VERSION.fullmatch(expected.client_version):
        fail("Expected kubectl version is invalid.")
    if not KUBERNETES_VERSION.fullmatch(expected.server_version):
        fail("Expected Kubernetes server version is invalid.")


def expectation_binding(expected: EvidenceExpectations) -> dict[str, object]:
    return {
        "contextToken": pseudonym("context", expected.context),
        "namespaceUidToken": pseudonym("namespace-uid", expected.namespace_uid),
        "storageClassUidToken": pseudonym("storage-class-uid", expected.storage_class_uid),
        "csiDriverToken": pseudonym("csi-driver", expected.csi_driver),
        "csiDriverUidToken": pseudonym("csi-driver-uid", expected.csi_driver_uid),
        "csiFsGroupPolicy": expected.csi_fs_group_policy,
        "sourceNodeToken": pseudonym("source-node-name", expected.source_node_name),
        "sourceNodeUidToken": pseudonym("source-node-uid", expected.source_node_uid),
        "targetNodeToken": pseudonym("target-node-name", expected.target_node_name),
        "targetNodeUidToken": pseudonym("target-node-uid", expected.target_node_uid),
        "probeImage": expected.probe_image,
        "changeIdToken": pseudonym("change-id", expected.change_id),
        "attemptToken": pseudonym("attempt-id", expected.attempt_id),
        "kubectlSha256": expected.kubectl_sha256,
        "apiServerToken": pseudonym("api-server", expected.api_server),
        "clusterCaSha256": expected.cluster_ca_sha256,
        "clientVersion": expected.client_version,
        "serverVersion": expected.server_version,
    }


def exact_mapping(value: object, keys: set[str], label: str) -> dict[str, Any]:
    if not isinstance(value, dict) or set(value) != keys:
        fail(f"{label} differs from the reviewed exact shape.")
    return value


def exact_list(value: object, length: int, label: str) -> list[Any]:
    if not isinstance(value, list) or len(value) != length:
        fail(f"{label} must contain exactly {length} item(s).")
    return value


def require_bool(value: object, label: str, expected: bool = True) -> None:
    if value is not expected:
        fail(f"{label} must be {str(expected).lower()}.")


def require_token(value: object, label: str) -> str:
    if not isinstance(value, str) or not SHA256_TOKEN.fullmatch(value):
        fail(f"{label} must be a domain-separated SHA-256 token.")
    return value


def require_sha(value: object, label: str) -> str:
    if not isinstance(value, str) or not SHA256_HEX.fullmatch(value):
        fail(f"{label} must be canonical lowercase SHA-256.")
    return value


def parse_utc(value: object, label: str) -> dt.datetime:
    if not isinstance(value, str) or not value.endswith("Z"):
        fail(f"{label} must be canonical UTC.")
    try:
        parsed = dt.datetime.fromisoformat(value[:-1] + "+00:00")
    except ValueError as error:
        raise ContractError(f"{label} must be canonical UTC.") from error
    if parsed.tzinfo != dt.timezone.utc or parsed.isoformat(timespec="milliseconds").replace("+00:00", "Z") != value:
        fail(f"{label} must use millisecond canonical UTC form.")
    return parsed


def validate_no_raw_inputs(value: object, expected: EvidenceExpectations) -> None:
    raw_values = {
        expected.context,
        expected.namespace_uid,
        expected.storage_class_uid,
        expected.csi_driver_uid,
        expected.source_node_name,
        expected.source_node_uid,
        expected.target_node_name,
        expected.target_node_uid,
        expected.change_id,
        expected.attempt_id,
        expected.api_server,
    }

    def walk(item: object, path: str) -> None:
        if isinstance(item, dict):
            for name, child in item.items():
                if name.lower() in FORBIDDEN_FIELD_NAMES:
                    fail(f"Evidence contains forbidden raw field {path}.{name}.")
                walk(child, f"{path}.{name}")
        elif isinstance(item, list):
            for index, child in enumerate(item):
                walk(child, f"{path}[{index}]")
        elif isinstance(item, str) and item in raw_values:
            fail(f"Evidence discloses a protected raw input at {path}.")

    walk(value, "$")


def validate_passed_document(document: object, expected: EvidenceExpectations) -> dict[str, Any]:
    validate_expectations(expected)
    root = exact_mapping(
        document,
        {
            "schema", "status", "recordedAtUtc", "expectationBinding", "cluster",
            "authorization", "storage", "sourceWrite", "rwopExclusivity", "sourceDetach",
            "targetRead", "targetDetach", "custody", "timeline", "limitations",
        },
        "CSI lifecycle evidence",
    )
    if root["schema"] != SCHEMA or root["status"] != "passed":
        fail("CSI lifecycle evidence schema or terminal status is invalid.")
    parse_utc(root["recordedAtUtc"], "Evidence timestamp")
    if root["expectationBinding"] != expectation_binding(expected):
        fail("CSI lifecycle expectation binding differs from protected inputs.")

    cluster = exact_mapping(
        root["cluster"],
        {"namespaceToken", "namespaceUidToken", "clientVersion", "serverVersion", "identityVerified"},
        "Cluster evidence",
    )
    if cluster != {
        "namespaceToken": pseudonym("namespace", EXPECTED_NAMESPACE),
        "namespaceUidToken": pseudonym("namespace-uid", expected.namespace_uid),
        "clientVersion": expected.client_version,
        "serverVersion": expected.server_version,
        "identityVerified": True,
    }:
        fail("Cluster evidence differs from expectations.")

    authorization = exact_mapping(
        root["authorization"],
        {"subjectToken", "credentialIdVerified", "leastPrivilegeVerified", "requiredChecks", "forbiddenChecks"},
        "Authorization evidence",
    )
    if authorization["subjectToken"] != pseudonym("acceptance-subject", EXPECTED_SUBJECT):
        fail("Authorization subject token differs from the dedicated lifecycle identity.")
    require_bool(authorization["credentialIdVerified"], "Credential identity verification")
    require_bool(authorization["leastPrivilegeVerified"], "Least privilege verification")
    if authorization["requiredChecks"] != len(REQUIRED_PERMISSIONS):
        fail("Authorization required-check count differs from the reviewed contract.")
    if authorization["forbiddenChecks"] != len(FORBIDDEN_PERMISSIONS):
        fail("Authorization forbidden-check count differs from the reviewed contract.")

    storage = exact_mapping(
        root["storage"],
        {
            "storageClassToken", "storageClassUidToken", "provisionerToken", "csiDriverToken",
            "csiDriverUidToken", "attachRequired", "fsGroupPolicy", "volumeLifecycleModes",
            "pvcToken", "pvcUidToken", "pvToken", "pvUidToken", "volumeHandleToken",
            "accessModes", "volumeMode", "reclaimPolicy", "capacityBytes", "bound",
        },
        "Storage evidence",
    )
    if storage["storageClassToken"] != pseudonym("storage-class", WORKSPACE_STORAGE_CLASS_NAME):
        fail("StorageClass token differs from the reviewed workspace class.")
    if storage["storageClassUidToken"] != pseudonym("storage-class-uid", expected.storage_class_uid):
        fail("StorageClass UID token differs from protected inventory.")
    if storage["provisionerToken"] != pseudonym("csi-provisioner", expected.csi_driver):
        fail("CSI provisioner token differs from protected inventory.")
    if storage["csiDriverToken"] != pseudonym("csi-driver", expected.csi_driver):
        fail("CSI driver token differs from protected inventory.")
    if storage["csiDriverUidToken"] != pseudonym("csi-driver-uid", expected.csi_driver_uid):
        fail("CSI driver UID token differs from protected inventory.")
    require_bool(storage["attachRequired"], "CSI attachRequired")
    if storage["fsGroupPolicy"] != expected.csi_fs_group_policy:
        fail("CSI fsGroupPolicy differs from protected inventory.")
    if storage["volumeLifecycleModes"] != ["Persistent"]:
        fail("CSI driver volumeLifecycleModes must be exactly Persistent.")
    for key in ("pvcToken", "pvcUidToken", "pvToken", "pvUidToken", "volumeHandleToken"):
        require_token(storage[key], f"Storage {key}")
    if storage["accessModes"] != ["ReadWriteOncePod"] or storage["volumeMode"] != "Filesystem":
        fail("Probe volume access mode or volume mode differs from the production workspace contract.")
    if storage["reclaimPolicy"] != "Retain":
        fail("Probe PV must retain production-equivalent cleanup custody.")
    if storage["capacityBytes"] != 1073741824 or storage["bound"] is not True:
        fail("Probe PVC must be a bound 1 GiB volume.")

    source = exact_mapping(
        root["sourceWrite"],
        {
            "podToken", "podUidToken", "nodeToken", "nodeUidToken", "sourceAttachmentUidToken",
            "canarySha256", "probeSchema", "probeImage", "durability", "running", "attached",
        },
        "Source write evidence",
    )
    for key in ("podToken", "podUidToken", "sourceAttachmentUidToken"):
        require_token(source[key], f"Source {key}")
    if source["nodeToken"] != pseudonym("source-node-name", expected.source_node_name):
        fail("Source node token differs from protected inventory.")
    if source["nodeUidToken"] != pseudonym("source-node-uid", expected.source_node_uid):
        fail("Source node UID token differs from protected inventory.")
    source_digest = require_sha(source["canarySha256"], "Source canary digest")
    if source["probeSchema"] != PROBE_SCHEMA or source["probeImage"] != expected.probe_image:
        fail("Source probe protocol or image differs from protected inputs.")
    if source["durability"] != "file-flush-and-directory-fsync":
        fail("Source probe did not report the durable canary protocol.")
    require_bool(source["running"], "Source probe running")
    require_bool(source["attached"], "Source attachment")

    exclusivity = exact_mapping(
        root["rwopExclusivity"],
        {
            "contenderPodToken", "contenderPodUidToken", "targetNodeToken", "targetNodeUidToken",
            "pendingSeconds", "unschedulable", "sourceStillRunning", "sourceStillAttached",
            "noTargetAttachment",
        },
        "ReadWriteOncePod evidence",
    )
    for key in ("contenderPodToken", "contenderPodUidToken"):
        require_token(exclusivity[key], f"RWOP {key}")
    if exclusivity["targetNodeToken"] != pseudonym("target-node-name", expected.target_node_name):
        fail("RWOP contender target node token differs from protected inventory.")
    if exclusivity["targetNodeUidToken"] != pseudonym("target-node-uid", expected.target_node_uid):
        fail("RWOP contender target node UID token differs from protected inventory.")
    if not isinstance(exclusivity["pendingSeconds"], int) or exclusivity["pendingSeconds"] < 30:
        fail("RWOP contender must remain pending for at least 30 seconds.")
    for key in ("unschedulable", "sourceStillRunning", "sourceStillAttached", "noTargetAttachment"):
        require_bool(exclusivity[key], f"RWOP {key}")

    source_detach = exact_mapping(
        root["sourceDetach"],
        {"sourcePodDeleted", "sourceDetached", "attachmentUidToken", "elapsedMilliseconds"},
        "Source detach evidence",
    )
    require_bool(source_detach["sourcePodDeleted"], "Source Pod deletion")
    require_bool(source_detach["sourceDetached"], "sourceDetached")
    if source_detach["attachmentUidToken"] != source["sourceAttachmentUidToken"]:
        fail("Source detach receipt does not bind the source attachment UID.")
    if not isinstance(source_detach["elapsedMilliseconds"], int) or source_detach["elapsedMilliseconds"] <= 0:
        fail("Source detach elapsed duration is invalid.")

    target = exact_mapping(
        root["targetRead"],
        {
            "podToken", "podUidToken", "nodeToken", "nodeUidToken", "targetAttachmentUidToken",
            "canarySha256", "probeSchema", "probeImage", "durability", "running", "targetAttached",
        },
        "Target read evidence",
    )
    for key in ("podToken", "podUidToken", "targetAttachmentUidToken"):
        require_token(target[key], f"Target {key}")
    if target["nodeToken"] != pseudonym("target-node-name", expected.target_node_name):
        fail("Target node token differs from protected inventory.")
    if target["nodeUidToken"] != pseudonym("target-node-uid", expected.target_node_uid):
        fail("Target node UID token differs from protected inventory.")
    if target["canarySha256"] != source_digest:
        fail("Cross-node reattach did not recover the exact durable canary.")
    if target["targetAttachmentUidToken"] == source["sourceAttachmentUidToken"]:
        fail("Cross-node reattach must produce a distinct VolumeAttachment UID.")
    if target["probeSchema"] != PROBE_SCHEMA or target["probeImage"] != expected.probe_image:
        fail("Target probe protocol or image differs from protected inputs.")
    if target["durability"] != "file-flush-and-directory-fsync":
        fail("Target probe did not report the durable reattach protocol.")
    require_bool(target["running"], "Target probe running")
    require_bool(target["targetAttached"], "targetAttached")

    target_detach = exact_mapping(
        root["targetDetach"],
        {"targetPodDeleted", "targetDetached", "attachmentUidToken", "elapsedMilliseconds"},
        "Target detach evidence",
    )
    require_bool(target_detach["targetPodDeleted"], "Target Pod deletion")
    require_bool(target_detach["targetDetached"], "Target detach")
    if target_detach["attachmentUidToken"] != target["targetAttachmentUidToken"]:
        fail("Target detach receipt does not bind the target attachment UID.")
    if not isinstance(target_detach["elapsedMilliseconds"], int) or target_detach["elapsedMilliseconds"] <= 0:
        fail("Target detach elapsed duration is invalid.")

    custody = exact_mapping(
        root["custody"],
        {
            "pvcRetainedForCustody", "pvcStillBound", "manualCleanupRequired", "pvcToken",
            "pvToken", "volumeHandleToken", "cleanupCustodyToken",
        },
        "Cleanup custody evidence",
    )
    for key in ("pvcRetainedForCustody", "pvcStillBound", "manualCleanupRequired"):
        require_bool(custody[key], key)
    if custody["pvcToken"] != storage["pvcToken"] or custody["pvToken"] != storage["pvToken"]:
        fail("Cleanup custody does not bind the accepted PVC/PV.")
    if custody["volumeHandleToken"] != storage["volumeHandleToken"]:
        fail("Cleanup custody does not bind the accepted volume handle.")
    require_token(custody["cleanupCustodyToken"], "Cleanup custody token")

    timeline = exact_list(root["timeline"], len(CANONICAL_PHASES), "Lifecycle timeline")
    prior: dt.datetime | None = None
    for expected_phase, item in zip(CANONICAL_PHASES, timeline, strict=True):
        phase = exact_mapping(item, {"phase", "observedAtUtc"}, "Timeline phase")
        if phase["phase"] != expected_phase:
            fail("Lifecycle timeline phases are missing, duplicated, or reordered.")
        observed = parse_utc(phase["observedAtUtc"], f"Timeline phase {expected_phase}")
        if prior is not None and observed <= prior:
            fail("Lifecycle timeline timestamps must be strictly increasing.")
        prior = observed

    if root["limitations"] != list(LIMITATIONS):
        fail("CSI lifecycle evidence limitations differ from the reviewed boundary.")
    validate_no_raw_inputs(root, expected)
    return root


def validate_failure_document(document: object, expected: EvidenceExpectations) -> dict[str, Any]:
    validate_expectations(expected)
    root = exact_mapping(
        document,
        {"schema", "status", "recordedAtUtc", "expectationBinding", "failure", "custody", "limitations"},
        "CSI lifecycle failure evidence",
    )
    if root["schema"] != SCHEMA or root["status"] != "failed":
        fail("CSI lifecycle failure evidence schema or terminal status is invalid.")
    parse_utc(root["recordedAtUtc"], "Failure evidence timestamp")
    if root["expectationBinding"] != expectation_binding(expected):
        fail("CSI lifecycle failure expectation binding differs from protected inputs.")
    failure = exact_mapping(root["failure"], {"category"}, "Failure receipt")
    if not isinstance(failure["category"], str) or not FAILURE_CATEGORY.fullmatch(failure["category"]):
        fail("CSI lifecycle failure category is invalid.")
    custody = exact_mapping(
        root["custody"],
        {"manualCleanupRequired", "pvcRetainedForCustody", "cleanupCustodyToken"},
        "Failure cleanup custody",
    )
    manual_cleanup = custody["manualCleanupRequired"]
    pvc_retained = custody["pvcRetainedForCustody"]
    if not isinstance(manual_cleanup, bool) or not isinstance(pvc_retained, bool):
        fail("Failure cleanup custody flags must be booleans.")
    if manual_cleanup != pvc_retained:
        fail("Failure cleanup custody flags must agree with whether a PVC was created.")
    require_token(custody["cleanupCustodyToken"], "Failure cleanup custody token")
    if root["limitations"] != list(LIMITATIONS):
        fail("CSI lifecycle failure limitations differ from the reviewed boundary.")
    validate_no_raw_inputs(root, expected)
    return root


def strict_json_bytes(content: bytes) -> object:
    def reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                fail("CSI lifecycle evidence contains a duplicate JSON property.")
            result[key] = value
        return result

    try:
        return json.loads(
            content.decode("utf-8"),
            object_pairs_hook=reject_duplicate_keys,
            parse_constant=lambda value: fail(f"Evidence contains non-finite JSON value {value}."),
        )
    except UnicodeDecodeError as error:
        raise ContractError("CSI lifecycle evidence must be valid UTF-8 JSON.") from error
    except json.JSONDecodeError as error:
        raise ContractError("CSI lifecycle evidence must be strict JSON.") from error


def has_reparse_point(metadata: os.stat_result) -> bool:
    marker = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    return bool(marker and getattr(metadata, "st_file_attributes", 0) & marker)


def stable_read(path: Path, maximum_bytes: int, label: str) -> bytes:
    try:
        before = os.lstat(path)
    except OSError as error:
        raise ContractError(f"{label} could not be inspected.") from error
    if not stat.S_ISREG(before.st_mode) or before.st_nlink != 1 or has_reparse_point(before):
        fail(f"{label} must be a singly-linked regular non-reparse file.")
    if before.st_size <= 0 or before.st_size > maximum_bytes:
        fail(f"{label} size is outside the reviewed bound.")
    content = path.read_bytes()
    after = os.lstat(path)
    identity = lambda item: (item.st_dev, item.st_ino, item.st_mode, item.st_size, item.st_mtime_ns, item.st_ctime_ns)
    if identity(before) != identity(after) or len(content) != before.st_size:
        fail(f"{label} changed during its stable read.")
    return content


def validate_evidence_directory(directory: Path, expected: EvidenceExpectations, *, require_passed: bool) -> dict[str, Any]:
    evidence_path = directory / EVIDENCE_NAME
    sidecar_path = directory / SIDECAR_NAME
    content = stable_read(evidence_path, MAX_EVIDENCE_BYTES, "CSI lifecycle evidence")
    sidecar = stable_read(sidecar_path, MAX_SIDECAR_BYTES, "CSI lifecycle sidecar")
    expected_sidecar = f"{hashlib.sha256(content).hexdigest()}  {EVIDENCE_NAME}\n".encode("ascii")
    if sidecar != expected_sidecar:
        fail("CSI lifecycle evidence SHA-256 sidecar does not match.")
    document = strict_json_bytes(content)
    if require_passed:
        return validate_passed_document(document, expected)
    if isinstance(document, dict) and document.get("status") == "passed":
        return validate_passed_document(document, expected)
    return validate_failure_document(document, expected)


def add_expectation_arguments(parser: argparse.ArgumentParser) -> None:
    parser.add_argument("--expected-context", required=True)
    parser.add_argument("--expected-namespace-uid", required=True)
    parser.add_argument("--expected-workspace-storage-class-uid", required=True)
    parser.add_argument("--expected-csi-driver", required=True)
    parser.add_argument("--expected-csi-driver-uid", required=True)
    parser.add_argument(
        "--expected-csi-fs-group-policy",
        required=True,
        choices=("File", "ReadWriteOnceWithFSType"),
    )
    parser.add_argument("--expected-source-node-name", required=True)
    parser.add_argument("--expected-source-node-uid", required=True)
    parser.add_argument("--expected-target-node-name", required=True)
    parser.add_argument("--expected-target-node-uid", required=True)
    parser.add_argument("--expected-probe-image", required=True)
    parser.add_argument("--change-id", required=True)
    parser.add_argument("--attempt-id", required=True)
    parser.add_argument("--expected-kubectl-sha256", required=True)
    parser.add_argument("--expected-api-server", required=True)
    parser.add_argument("--expected-cluster-ca-sha256", required=True)
    parser.add_argument("--expected-client-version", required=True)
    parser.add_argument("--expected-server-version", required=True)


def expectations_from_args(args: argparse.Namespace) -> EvidenceExpectations:
    return EvidenceExpectations(
        context=args.expected_context,
        namespace_uid=args.expected_namespace_uid,
        storage_class_uid=args.expected_workspace_storage_class_uid,
        csi_driver=args.expected_csi_driver,
        csi_driver_uid=args.expected_csi_driver_uid,
        csi_fs_group_policy=args.expected_csi_fs_group_policy,
        source_node_name=args.expected_source_node_name,
        source_node_uid=args.expected_source_node_uid,
        target_node_name=args.expected_target_node_name,
        target_node_uid=args.expected_target_node_uid,
        probe_image=args.expected_probe_image,
        change_id=args.change_id,
        attempt_id=args.attempt_id,
        kubectl_sha256=args.expected_kubectl_sha256,
        api_server=args.expected_api_server,
        cluster_ca_sha256=args.expected_cluster_ca_sha256,
        client_version=args.expected_client_version,
        server_version=args.expected_server_version,
    )


def parser() -> argparse.ArgumentParser:
    value = argparse.ArgumentParser(description=__doc__)
    value.add_argument("--evidence-dir", required=True, type=Path)
    value.add_argument("--allow-failed", action="store_true")
    add_expectation_arguments(value)
    return value


def main() -> int:
    args = parser().parse_args()
    try:
        expected = expectations_from_args(args)
        validate_expectations(expected)
        document = validate_evidence_directory(
            args.evidence_dir,
            expected,
            require_passed=not args.allow_failed,
        )
    except (ContractError, OSError, UnicodeError, ValueError) as error:
        print(f"Kubernetes workspace CSI lifecycle evidence failed: {error}", file=sys.stderr)
        return 1
    print(f"Kubernetes workspace CSI lifecycle evidence passed ({document['status']}).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
