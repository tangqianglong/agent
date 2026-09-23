#!/usr/bin/env python3
"""Validate the local role-dedicated SQL relay source contract only."""
from __future__ import annotations

import hashlib
import io
import json
import sys
from pathlib import Path
from typing import Any, Sequence

if __package__ in (None, ""):
    repository_root = Path(__file__).resolve().parents[2]
    if str(repository_root) not in sys.path:
        sys.path.insert(0, str(repository_root))

from tools.ci import render_local_sql_relay_units as relay

POLICY_RELATIVE = Path("deploy/local-sql-relay-policy.json")
TOPOLOGY_POLICY_RELATIVE = Path("deploy/local-network-topology-policy.json")
README_RELATIVE = Path("deploy/local-systemd/README.md")
MAX_SOURCE_BYTES = 131072
VALIDATOR_COMMAND = "python -B tools/ci/validate_local_sql_relay_contract.py"
TEST_COMMAND = "python -B -m unittest tools.ci.tests.test_local_sql_relay_contract -v"


class ContractError(ValueError):
    pass


def _read_source(path: Path, label: str) -> bytes:
    try:
        metadata = path.lstat()
        raw = path.read_bytes()
    except OSError as error:
        raise ContractError(f"cannot read {label}") from error
    if path.is_symlink() or not path.is_file() or metadata.st_nlink != 1:
        raise ContractError(f"{label} must be a single-link regular file")
    if (
        not raw
        or len(raw) > MAX_SOURCE_BYTES
        or raw.startswith(b"\xef\xbb\xbf")
        or not raw.endswith(b"\n")
        or b"\r" in raw
        or any(byte < 32 and byte not in (9, 10) for byte in raw)
        or b"\x7f" in raw
    ):
        raise ContractError(f"{label} must be bounded UTF-8/LF/no-BOM text")
    try:
        raw.decode("utf-8", errors="strict")
    except UnicodeError as error:
        raise ContractError(f"{label} is not UTF-8") from error
    return raw


def validate_network_policy(raw: bytes) -> None:
    try:
        policy = json.loads(raw.decode("utf-8"))
    except (UnicodeError, json.JSONDecodeError) as error:
        raise ContractError("local network topology policy is not JSON") from error
    if not isinstance(policy, dict):
        raise ContractError("local network topology policy root differs")
    roles = policy.get("roles")
    if not isinstance(roles, list) or [item.get("id") for item in roles if isinstance(item, dict)] != ["api", "worker"]:
        raise ContractError("local network topology role identities differ")
    expected_destination = {"api": "api-sql-relay", "worker": "worker-sql-relay"}
    for item in roles:
        egress = item.get("egress")
        sql = [
            entry for entry in egress if isinstance(entry, dict) and entry.get("id") == "sql"
        ] if isinstance(egress, list) else []
        expected = {
            "id": "sql", "protocol": "tcp", "port": 1433,
            "destination": expected_destination[item["id"]],
        }
        if sql != [expected]:
            raise ContractError(f"{item['id']} SQL relay topology destination differs")
    requirements = policy.get("relayRequirements")
    required = {
        "bindAddress": "dedicated-role-host-veth-peer-only",
        "wildcardListenersForbidden": True,
        "roleDedicatedIdentityRequired": True,
        "exactPortFirewallAllowlistRequired": True,
        "sqlTlsAndIdentityValidation": "application-contract",
    }
    if not isinstance(requirements, dict) or any(requirements.get(key) != value for key, value in required.items()):
        raise ContractError("local network topology SQL relay requirements differ")


def validate_readme(text: str) -> None:
    heading = "### Role-dedicated SQL TCP relay source contract"
    if text.count(heading) != 1:
        raise ContractError("local SQL relay documentation differs from the reviewed boundary")
    start = text.index(heading)
    next_heading = text.find("\n### ", start + len(heading))
    section = text[start:] if next_heading < 0 else text[start:next_heading]
    required = (
        heading,
        "systemd-socket-proxyd",
        "network-topology role host address",
        "root-owned, hash-bound relay input",
        "No wildcard listener is rendered",
        "The relay is TCP pass-through only",
        "does not prove SQL connectivity or TLS/server/user identity",
        VALIDATOR_COMMAND,
        TEST_COMMAND,
        "repository/local contract passed; live production acceptance pending",
    )
    if any(section.count(fragment) != 1 for fragment in required):
        raise ContractError("local SQL relay documentation differs from the reviewed boundary")


def _json_bytes(value: Any) -> bytes:
    return (json.dumps(value, separators=(",", ":")) + "\n").encode("utf-8")


def _synthetic_inputs(topology_policy_sha256: str) -> tuple[bytes, bytes]:
    topology = _json_bytes({
        "schema": relay.TOPOLOGY_SCHEMA,
        "policySha256": topology_policy_sha256,
        "roles": [
            {"id": "api", "subnet": "10.240.0.0/30", "hostAddress": "10.240.0.1", "namespaceAddress": "10.240.0.2"},
            {"id": "worker", "subnet": "10.240.0.4/30", "hostAddress": "10.240.0.5", "namespaceAddress": "10.240.0.6"},
        ],
    })
    relay_input = _json_bytes({
        "schema": relay.RELAY_SCHEMA,
        "topologySha256": hashlib.sha256(topology).hexdigest(),
        "socketProxydSha256": "531108f46976f24046072d1b68dd7db0e601911ef2919d6d072a457bf816c9de",
        "roles": [
            {"id": "api", "backendAddress": "172.19.208.1", "backendPort": 1433},
            {"id": "worker", "backendAddress": "172.19.208.1", "backendPort": 1433},
        ],
    })
    return topology, relay_input


def validate_rendered_artifacts(artifacts: dict[str, bytes]) -> None:
    if tuple(artifacts) != relay.ARTIFACT_NAMES:
        raise ContractError("local SQL relay rendered inventory differs")
    for role, listener in (("api", "10.240.0.1"), ("worker", "10.240.0.5")):
        socket_name = f"coding-agent-{role}-sql-relay.socket"
        service_name = f"coding-agent-{role}-sql-relay.service"
        socket = artifacts[socket_name].decode("utf-8")
        service = artifacts[service_name].decode("utf-8")
        socket_required = (
            f"ListenStream={listener}:1433",
            "Accept=no", "Backlog=64", "FreeBind=no", "ReusePort=no",
            f"Service={service_name}",
            "Requires=coding-agent-network-namespaces.service",
            f"Before=coding-agent-{role}.service",
            f"PartOf=coding-agent-{role}.service",
        )
        service_required = (
            "Type=notify",
            "ExecStartPre=/usr/bin/sha256sum --check --strict --status /etc/coding-agent/sql-relay-proxyd.sha256",
            "ExecStart=/usr/lib/systemd/systemd-socket-proxyd --connections-max=64 --exit-idle-time=30s 172.19.208.1:1433",
            "DynamicUser=yes", "NoNewPrivileges=yes", "CapabilityBoundingSet=",
            "AmbientCapabilities=", "ProtectSystem=strict", "PrivateDevices=yes",
            "PrivateTmp=yes", "RestrictAddressFamilies=AF_UNIX AF_INET",
            "CPUQuota=25%", "MemoryMax=64M", "MemorySwapMax=0", "TasksMax=64",
            f"SyslogIdentifier=coding-agent-{role}-sql-relay",
        )
        if any(fragment not in socket for fragment in socket_required):
            raise ContractError(f"{role} SQL relay socket lost an exact-bind or lifecycle requirement")
        if any(fragment not in service for fragment in service_required):
            raise ContractError(f"{role} SQL relay service lost an identity, hash, or resource bound")
        for text in (socket, service):
            if "[Install]" in text or "0.0.0.0" in text or "[::]" in text:
                raise ContractError(f"{role} SQL relay rendered a wildcard or auto-enable contract")
            if "ExecStart=/bin/sh" in text or "ExecStart=/bin/bash" in text or "Environment=" in text:
                raise ContractError(f"{role} SQL relay introduced a shell or ambient environment")
    manifest = artifacts["sql-relay-proxyd.sha256"].decode("ascii")
    if manifest != "531108f46976f24046072d1b68dd7db0e601911ef2919d6d072a457bf816c9de  /usr/lib/systemd/systemd-socket-proxyd\n":
        raise ContractError("SQL relay proxy manifest differs")


def validate_repository(root: Path) -> dict[str, Any]:
    policy_raw = _read_source(root / POLICY_RELATIVE, "local SQL relay policy")
    topology_policy_raw = _read_source(root / TOPOLOGY_POLICY_RELATIVE, "local network topology policy")
    readme_raw = _read_source(root / README_RELATIVE, "local systemd README")
    try:
        relay.validate_policy_document(policy_raw)
    except relay.ContractError as error:
        raise ContractError(str(error)) from error
    validate_network_policy(topology_policy_raw)
    validate_readme(readme_raw.decode("utf-8"))
    topology, relay_input = _synthetic_inputs(hashlib.sha256(topology_policy_raw).hexdigest())
    try:
        artifacts = relay.render_from_bytes(topology, relay_input)
    except relay.ContractError as error:
        raise ContractError(str(error)) from error
    validate_rendered_artifacts(artifacts)
    return {
        "schema": "coding-agent-local-sql-relay-source-contract/v1",
        "status": "passed",
        "roles": list(relay.ROLES),
        "listenerPort": relay.SQL_PORT,
        "wildcardListeners": False,
        "renderedArtifacts": len(artifacts),
        "sourceOnly": True,
        "mutation": "none",
        "sqlConnectivity": "unverified",
        "sqlTlsIdentity": "application-contract-pending",
        "liveProductionAcceptance": "pending",
    }


def main(argv: Sequence[str] | None = None) -> int:
    root = Path(argv[0]).resolve() if argv else Path(__file__).resolve().parents[2]
    try:
        receipt = validate_repository(root)
        print(json.dumps(receipt, separators=(",", ":"), sort_keys=True))
        return 0
    except (ContractError, OSError) as error:
        print(f"Local SQL relay source contract validation failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
