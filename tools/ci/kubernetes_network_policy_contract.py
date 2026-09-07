#!/usr/bin/env python3
"""Shared fail-closed normalization and digest contract for production NetworkPolicies."""

from __future__ import annotations

import hashlib
import ipaddress
import json
import os
import stat
from pathlib import Path
from typing import Any

PRODUCTION_NAMESPACE = "coding-agent-system"
NETWORK_POLICY_SPEC_DIGEST_DOMAIN = "coding-agent-kubernetes-network-policy-specs/v1"
MAX_NETWORK_POLICY_JSON_BYTES = 4 * 1024 * 1024
REQUIRED_NETWORK_POLICIES = frozenset({
    "default-deny",
    "allow-api-ingress",
    "allow-operator-ingress",
    "allow-api-egress",
    "allow-worker-egress",
    "allow-docker-sandbox-ingress",
    "allow-sql-migration-egress",
})
SQL_POLICY_NAMES = frozenset({
    "allow-api-egress",
    "allow-worker-egress",
    "allow-sql-migration-egress",
})


class NetworkPolicyContractError(ValueError):
    """Raised when a rendered or live NetworkPolicy differs from the reviewed contract."""


def fail(message: str) -> None:
    raise NetworkPolicyContractError(message)


def require_mapping(value: object, context: str) -> dict[str, Any]:
    if not isinstance(value, dict) or not all(isinstance(key, str) for key in value):
        fail(f"{context} must be a JSON object with string keys.")
    return value


def require_list(value: object, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be a JSON array.")
    return value


def require_string(value: object, context: str) -> str:
    if not isinstance(value, str) or not value:
        fail(f"{context} must be a non-empty string.")
    return value


def require_int(value: object, context: str, minimum: int = 0) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value < minimum:
        fail(f"{context} must be an integer greater than or equal to {minimum}.")
    return value


def require_exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    observed = set(value)
    if observed != expected:
        fail(
            f"{context} keys differ from the reviewed contract: "
            f"missing={sorted(expected - observed)}, unexpected={sorted(observed - expected)}."
        )


def canonical_objects(values: list[dict[str, object]]) -> list[dict[str, object]]:
    return sorted(
        values,
        key=lambda item: json.dumps(item, sort_keys=True, separators=(",", ":"), ensure_ascii=True),
    )


def normalize_selector(
    value: object,
    *,
    context: str,
    allow_empty: bool,
) -> dict[str, object]:
    selector = require_mapping(value, context)
    if not selector:
        if allow_empty:
            return {}
        fail(f"{context} must not select every Pod or Namespace.")
    require_exact_keys(selector, {"matchLabels"}, context)
    labels = require_mapping(selector["matchLabels"], f"{context} matchLabels")
    if not labels:
        fail(f"{context} matchLabels must not be empty.")
    normalized: dict[str, str] = {}
    for raw_key, raw_value in labels.items():
        key = require_string(raw_key, f"{context} label key")
        label_value = require_string(raw_value, f"{context} label value")
        normalized[key] = label_value
    return {"matchLabels": dict(sorted(normalized.items()))}


def normalize_port(value: object, context: str) -> dict[str, object]:
    port = require_mapping(value, context)
    require_exact_keys(port, {"protocol", "port"}, context)
    protocol = require_string(port["protocol"], f"{context} protocol")
    if protocol not in {"TCP", "UDP"}:
        fail(f"{context} protocol is not reviewed.")
    number = require_int(port["port"], f"{context} port", minimum=1)
    if number > 65535:
        fail(f"{context} port is outside the TCP/UDP range.")
    return {"protocol": protocol, "port": number}


def normalize_peer(value: object, context: str) -> dict[str, object]:
    peer = require_mapping(value, context)
    keys = set(peer)
    if keys == {"namespaceSelector", "podSelector"}:
        return {
            "namespaceSelector": normalize_selector(
                peer["namespaceSelector"],
                context=f"{context} namespaceSelector",
                allow_empty=False,
            ),
            "podSelector": normalize_selector(
                peer["podSelector"],
                context=f"{context} podSelector",
                allow_empty=False,
            ),
        }
    if keys == {"podSelector"}:
        return {
            "podSelector": normalize_selector(
                peer["podSelector"],
                context=f"{context} podSelector",
                allow_empty=False,
            )
        }
    if keys == {"ipBlock"}:
        ip_block = require_mapping(peer["ipBlock"], f"{context} ipBlock")
        require_exact_keys(ip_block, {"cidr"}, f"{context} ipBlock")
        cidr = require_string(ip_block["cidr"], f"{context} CIDR")
        try:
            network = ipaddress.ip_network(cidr, strict=True)
        except ValueError as error:
            raise NetworkPolicyContractError(f"{context} CIDR is not canonical.") from error
        if (
            network.prefixlen == 0
            or network.is_unspecified
            or network.is_loopback
            or network.is_link_local
            or network.is_multicast
        ):
            fail(f"{context} CIDR is not an approved bounded destination.")
        return {"ipBlock": {"cidr": str(network)}}
    fail(f"{context} peer shape is not reviewed.")


def normalize_rule(value: object, direction: str, context: str) -> dict[str, object]:
    rule = require_mapping(value, context)
    peer_key = "from" if direction == "ingress" else "to"
    require_exact_keys(rule, {peer_key, "ports"}, context)
    peers = require_list(rule[peer_key], f"{context} {peer_key}")
    ports = require_list(rule["ports"], f"{context} ports")
    if not peers or not ports:
        fail(f"{context} peers and ports must be non-empty.")
    return {
        peer_key: canonical_objects([
            normalize_peer(item, f"{context} {peer_key} peer")
            for item in peers
        ]),
        "ports": canonical_objects([
            normalize_port(item, f"{context} port")
            for item in ports
        ]),
    }


def normalize_network_policy_spec(name: str, value: object) -> dict[str, object]:
    if name not in REQUIRED_NETWORK_POLICIES:
        fail(f"NetworkPolicy name is not reviewed: {name}")
    spec = require_mapping(value, f"{name} spec")
    if name == "default-deny":
        require_exact_keys(spec, {"podSelector", "policyTypes"}, f"{name} spec")
        if normalize_selector(
            spec["podSelector"],
            context=f"{name} podSelector",
            allow_empty=True,
        ) != {}:
            fail("default-deny must select every Pod in the application Namespace.")
        raw_types = require_list(spec["policyTypes"], f"{name} policyTypes")
        policy_types = sorted(require_string(item, f"{name} policyType") for item in raw_types)
        if policy_types != ["Egress", "Ingress"]:
            fail("default-deny must isolate both ingress and egress.")
        return {"podSelector": {}, "policyTypes": policy_types}

    direction = "ingress" if name in {
        "allow-api-ingress",
        "allow-operator-ingress",
        "allow-docker-sandbox-ingress",
    } else "egress"
    policy_type = "Ingress" if direction == "ingress" else "Egress"
    require_exact_keys(spec, {"podSelector", "policyTypes", direction}, f"{name} spec")
    pod_selector = normalize_selector(
        spec["podSelector"],
        context=f"{name} podSelector",
        allow_empty=False,
    )
    raw_types = require_list(spec["policyTypes"], f"{name} policyTypes")
    policy_types = [require_string(item, f"{name} policyType") for item in raw_types]
    if policy_types != [policy_type]:
        fail(f"{name} policyTypes differ from the reviewed direction.")
    rules = require_list(spec[direction], f"{name} {direction}")
    if not rules:
        fail(f"{name} must contain reviewed {direction} rules.")
    return {
        "podSelector": pod_selector,
        "policyTypes": policy_types,
        direction: canonical_objects([
            normalize_rule(item, direction, f"{name} {direction} rule")
            for item in rules
        ]),
    }


def reviewed_network_policy_specs(sql_cidr: str) -> dict[str, dict[str, object]]:
    app_api = {
        "matchLabels": {
            "app.kubernetes.io/name": "coding-agent",
            "app.kubernetes.io/component": "api",
        }
    }
    app_worker = {
        "matchLabels": {
            "app.kubernetes.io/name": "coding-agent",
            "app.kubernetes.io/component": "worker",
        }
    }
    dns_peer = {
        "namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "kube-system"}},
        "podSelector": {"matchLabels": {"k8s-app": "kube-dns"}},
    }
    otlp_peer = {
        "namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "observability"}},
        "podSelector": {"matchLabels": {"app.kubernetes.io/name": "opentelemetry-collector"}},
    }
    sql_rule = {
        "to": [{"ipBlock": {"cidr": sql_cidr}}],
        "ports": [{"protocol": "TCP", "port": 1433}],
    }
    dns_rule = {
        "to": [dns_peer],
        "ports": [{"protocol": "UDP", "port": 53}, {"protocol": "TCP", "port": 53}],
    }
    otlp_rule = {
        "to": [otlp_peer],
        "ports": [{"protocol": "TCP", "port": 4317}],
    }
    raw: dict[str, dict[str, object]] = {
        "default-deny": {"podSelector": {}, "policyTypes": ["Ingress", "Egress"]},
        "allow-api-ingress": {
            "podSelector": app_api,
            "policyTypes": ["Ingress"],
            "ingress": [{
                "from": [{
                    "namespaceSelector": {
                        "matchLabels": {"kubernetes.io/metadata.name": "ingress-nginx"}
                    },
                    "podSelector": {"matchLabels": {
                        "app.kubernetes.io/name": "ingress-nginx",
                        "app.kubernetes.io/component": "controller",
                    }},
                }],
                "ports": [{"protocol": "TCP", "port": 8080}],
            }],
        },
        "allow-operator-ingress": {
            "podSelector": app_api,
            "policyTypes": ["Ingress"],
            "ingress": [{
                "from": [{
                    "namespaceSelector": {
                        "matchLabels": {
                            "kubernetes.io/metadata.name": "coding-agent-operator-gateway"
                        }
                    },
                    "podSelector": {"matchLabels": {
                        "app.kubernetes.io/name": "coding-agent-operator-gateway",
                        "app.kubernetes.io/component": "gateway",
                    }},
                }],
                "ports": [{"protocol": "TCP", "port": 8443}],
            }],
        },
        "allow-api-egress": {
            "podSelector": app_api,
            "policyTypes": ["Egress"],
            "egress": [dns_rule, otlp_rule, sql_rule],
        },
        "allow-worker-egress": {
            "podSelector": app_worker,
            "policyTypes": ["Egress"],
            "egress": [
                dns_rule,
                {
                    "to": [{"podSelector": {"matchLabels": {
                        "app.kubernetes.io/name": "coding-agent-docker-sandbox"
                    }}}],
                    "ports": [{"protocol": "TCP", "port": 2376}],
                },
                otlp_rule,
                {
                    "to": [{
                        "namespaceSelector": {
                            "matchLabels": {"kubernetes.io/metadata.name": "coding-agent-egress"}
                        },
                        "podSelector": {"matchLabels": {
                            "app.kubernetes.io/name": "coding-agent-egress-proxy",
                            "app.kubernetes.io/component": "proxy",
                        }},
                    }],
                    "ports": [{"protocol": "TCP", "port": 3128}],
                },
                sql_rule,
            ],
        },
        "allow-docker-sandbox-ingress": {
            "podSelector": {
                "matchLabels": {"app.kubernetes.io/name": "coding-agent-docker-sandbox"}
            },
            "policyTypes": ["Ingress"],
            "ingress": [{
                "from": [{"podSelector": app_worker}],
                "ports": [{"protocol": "TCP", "port": 2376}],
            }],
        },
        "allow-sql-migration-egress": {
            "podSelector": {
                "matchLabels": {"app.kubernetes.io/name": "coding-agent-sql-migration"}
            },
            "policyTypes": ["Egress"],
            "egress": [dns_rule, sql_rule],
        },
    }
    return {
        name: normalize_network_policy_spec(name, spec)
        for name, spec in raw.items()
    }


def network_policy_ip_blocks(spec: dict[str, object]) -> list[str]:
    result: list[str] = []
    for direction in ("ingress", "egress"):
        raw_rules = spec.get(direction, [])
        if not isinstance(raw_rules, list):
            continue
        peer_key = "from" if direction == "ingress" else "to"
        for raw_rule in raw_rules:
            if not isinstance(raw_rule, dict):
                continue
            raw_peers = raw_rule.get(peer_key, [])
            if not isinstance(raw_peers, list):
                continue
            for raw_peer in raw_peers:
                if isinstance(raw_peer, dict) and isinstance(raw_peer.get("ipBlock"), dict):
                    cidr = raw_peer["ipBlock"].get("cidr")
                    if isinstance(cidr, str):
                        result.append(cidr)
    return result


def validate_reviewed_specs(
    normalized: dict[str, dict[str, object]],
) -> dict[str, dict[str, object]]:
    if set(normalized) != REQUIRED_NETWORK_POLICIES or len(normalized) != len(REQUIRED_NETWORK_POLICIES):
        fail("Required NetworkPolicy names are missing, duplicated, or unreviewed.")
    sql_cidrs: set[str] = set()
    for name, spec in normalized.items():
        cidrs = network_policy_ip_blocks(spec)
        if name in SQL_POLICY_NAMES:
            if len(cidrs) != 1:
                fail("SQL egress policies must contain one bounded CIDR each.")
            sql_cidrs.add(cidrs[0])
        elif cidrs:
            fail("Non-SQL NetworkPolicies contain an unreviewed IP block.")
    if len(sql_cidrs) != 1:
        fail("API, Worker, and migration SQL egress CIDRs must be identical.")
    reviewed = reviewed_network_policy_specs(next(iter(sql_cidrs)))
    if normalized != reviewed:
        fail("NetworkPolicy specs differ from the reviewed fail-closed contract.")
    return normalized


def normalize_network_policy_items(
    values: object,
    namespace: str,
    *,
    rendered: bool,
) -> dict[str, dict[str, object]]:
    if namespace != PRODUCTION_NAMESPACE:
        fail(f"NetworkPolicy namespace must be exactly {PRODUCTION_NAMESPACE}.")
    items = require_list(values, "NetworkPolicy items")
    if len(items) != len(REQUIRED_NETWORK_POLICIES):
        fail("NetworkPolicy set contains missing or unreviewed additive policies.")
    normalized: dict[str, dict[str, object]] = {}
    for raw_item in items:
        item = require_mapping(raw_item, "NetworkPolicy object")
        if rendered:
            require_exact_keys(item, {"apiVersion", "kind", "metadata", "spec"}, "rendered NetworkPolicy")
        if item.get("apiVersion") != "networking.k8s.io/v1" or item.get("kind") != "NetworkPolicy":
            fail("NetworkPolicy API identity differs from the reviewed contract.")
        metadata = require_mapping(item.get("metadata"), "NetworkPolicy metadata")
        if rendered:
            require_exact_keys(metadata, {"name", "namespace"}, "rendered NetworkPolicy metadata")
        name = require_string(metadata.get("name"), "NetworkPolicy name")
        if name not in REQUIRED_NETWORK_POLICIES or name in normalized:
            fail("NetworkPolicy names are missing, duplicated, or unreviewed.")
        if metadata.get("namespace") != namespace or metadata.get("deletionTimestamp") is not None:
            fail("NetworkPolicy namespace or lifecycle differs from the reviewed target.")
        normalized[name] = normalize_network_policy_spec(name, item.get("spec"))
    return validate_reviewed_specs(normalized)


def normalize_rendered_network_policy_document(
    value: object,
    namespace: str,
) -> dict[str, dict[str, object]]:
    document = require_mapping(value, "rendered NetworkPolicy document")
    require_exact_keys(document, {"apiVersion", "kind", "items"}, "rendered NetworkPolicy document")
    if document.get("apiVersion") != "v1" or document.get("kind") != "List":
        fail("Rendered NetworkPolicy JSON must be one Kubernetes v1 List.")
    return normalize_network_policy_items(document["items"], namespace, rendered=True)


def canonical_specs_bytes(
    namespace: str,
    normalized: dict[str, dict[str, object]],
) -> bytes:
    validate_reviewed_specs(normalized)
    payload = {
        "namespace": namespace,
        "policies": [
            {"name": name, "spec": normalized[name]}
            for name in sorted(normalized)
        ],
    }
    canonical = json.dumps(
        payload,
        sort_keys=True,
        separators=(",", ":"),
        ensure_ascii=True,
    ).encode("utf-8")
    return NETWORK_POLICY_SPEC_DIGEST_DOMAIN.encode("ascii") + b"\0" + canonical


def network_policy_specs_sha256(
    namespace: str,
    normalized: dict[str, dict[str, object]],
) -> str:
    return hashlib.sha256(canonical_specs_bytes(namespace, normalized)).hexdigest()


def reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            fail(f"Rendered NetworkPolicy JSON contains duplicate property: {key}")
        result[key] = value
    return result


def has_reparse_point(metadata: os.stat_result) -> bool:
    marker = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    return bool(marker and getattr(metadata, "st_file_attributes", 0) & marker)


def stable_file_identity(metadata: os.stat_result) -> tuple[int, int, int, int, int]:
    return (
        metadata.st_dev,
        metadata.st_ino,
        stat.S_IFMT(metadata.st_mode),
        metadata.st_size,
        metadata.st_mtime_ns,
    )


def stable_read_network_policy_json(path: Path) -> bytes:
    if not path.is_absolute():
        fail(f"Rendered NetworkPolicy JSON path must be absolute: {path}")
    try:
        before = os.lstat(path)
    except OSError as error:
        raise NetworkPolicyContractError(
            f"Rendered NetworkPolicy JSON path could not be inspected: {path}"
        ) from error
    if (
        not stat.S_ISREG(before.st_mode)
        or has_reparse_point(before)
        or before.st_nlink != 1
    ):
        fail(f"Rendered NetworkPolicy JSON must be a regular non-link file: {path}")
    if before.st_size <= 0 or before.st_size > MAX_NETWORK_POLICY_JSON_BYTES:
        fail(f"Rendered NetworkPolicy JSON has an invalid size: {path}")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor: int | None = None
    try:
        descriptor = os.open(path, flags)
        opened = os.fstat(descriptor)
        if opened.st_nlink != 1 or stable_file_identity(opened) != stable_file_identity(before):
            fail(f"Rendered NetworkPolicy JSON changed before its stable read: {path}")
        chunks: list[bytes] = []
        observed = 0
        while True:
            chunk = os.read(descriptor, min(64 * 1024, MAX_NETWORK_POLICY_JSON_BYTES + 1 - observed))
            if not chunk:
                break
            chunks.append(chunk)
            observed += len(chunk)
            if observed > MAX_NETWORK_POLICY_JSON_BYTES:
                fail(f"Rendered NetworkPolicy JSON exceeds its size limit: {path}")
        after = os.fstat(descriptor)
    except OSError as error:
        raise NetworkPolicyContractError(
            f"Rendered NetworkPolicy JSON could not be read safely: {path}"
        ) from error
    finally:
        if descriptor is not None:
            os.close(descriptor)
    try:
        final = os.lstat(path)
    except OSError as error:
        raise NetworkPolicyContractError(
            f"Rendered NetworkPolicy JSON disappeared during its stable read: {path}"
        ) from error
    content = b"".join(chunks)
    if (
        after.st_nlink != 1
        or final.st_nlink != 1
        or stable_file_identity(after) != stable_file_identity(opened)
        or stable_file_identity(final) != stable_file_identity(before)
        or len(content) != before.st_size
    ):
        fail(f"Rendered NetworkPolicy JSON changed while it was read: {path}")
    if content.startswith(b"\xef\xbb\xbf"):
        fail(f"Rendered NetworkPolicy JSON must not contain a UTF-8 BOM: {path}")
    return content


def read_rendered_network_policy_json(
    path: Path,
    namespace: str = PRODUCTION_NAMESPACE,
) -> dict[str, dict[str, object]]:
    raw = stable_read_network_policy_json(path)
    try:
        document = json.loads(raw.decode("utf-8"), object_pairs_hook=reject_duplicate_keys)
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise NetworkPolicyContractError(
            f"Rendered NetworkPolicy JSON must be strict UTF-8 JSON: {path}"
        ) from error
    return normalize_rendered_network_policy_document(document, namespace)
