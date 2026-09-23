#!/usr/bin/env python3
"""Render bounded role-dedicated SQL relay artifacts without installing them.

The renderer accepts only the already admitted local network-topology input and a
separate root-owned, hash-bound relay input. Its CLI is read-only: it emits one
reviewed artifact or a receipt to stdout and never installs, enables, starts, or
stops a service. SQL TLS and server/user identity remain application contracts.
"""
from __future__ import annotations

import argparse
import hashlib
import ipaddress
import json
import os
import stat
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable, Mapping, Sequence

POLICY_SCHEMA = "coding-agent-local-sql-relay-policy/v1"
TOPOLOGY_SCHEMA = "coding-agent-local-network-topology-input/v1"
RELAY_SCHEMA = "coding-agent-local-sql-relay-input/v1"
RECEIPT_SCHEMA = "coding-agent-local-sql-relay-render/v1"
ROLES = ("api", "worker")
SQL_PORT = 1433
MAX_INPUT_BYTES = 4096
SOCKET_PROXYD_TEXT = "/usr/lib/systemd/systemd-socket-proxyd"
PROXY_MANIFEST_TEXT = "/etc/coding-agent/sql-relay-proxyd.sha256"
SOCKET_PROXYD = Path(SOCKET_PROXYD_TEXT)
CONNECTIONS_MAX = 64
EXIT_IDLE_SECONDS = 30
BACKLOG = 64
RFC1918_NETWORKS = tuple(
    ipaddress.ip_network(value)
    for value in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")
)
ARTIFACT_NAMES = (
    "coding-agent-api-sql-relay.socket",
    "coding-agent-api-sql-relay.service",
    "coding-agent-worker-sql-relay.socket",
    "coding-agent-worker-sql-relay.service",
    "sql-relay-proxyd.sha256",
)


class ContractError(ValueError):
    """Raised when an input or rendered artifact violates the reviewed contract."""


@dataclass(frozen=True)
class TopologyRole:
    role_id: str
    subnet: ipaddress.IPv4Network
    host_address: ipaddress.IPv4Address
    namespace_address: ipaddress.IPv4Address


@dataclass(frozen=True)
class RelayRole:
    role_id: str
    backend_address: ipaddress.IPv4Address
    backend_port: int


@dataclass(frozen=True)
class RenderInput:
    topology_sha256: str
    socket_proxyd_sha256: str
    topology_roles: tuple[TopologyRole, ...]
    relay_roles: tuple[RelayRole, ...]

    def topology_role(self, role_id: str) -> TopologyRole:
        return next(role for role in self.topology_roles if role.role_id == role_id)

    def relay_role(self, role_id: str) -> RelayRole:
        return next(role for role in self.relay_roles if role.role_id == role_id)


def _reject_duplicate_properties(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise ContractError(f"duplicate JSON property: {key}")
        result[key] = value
    return result


def _strict_object(value: Any, keys: Iterable[str], label: str) -> dict[str, Any]:
    if not isinstance(value, dict) or set(value) != set(keys):
        raise ContractError(f"{label} properties differ from the reviewed contract")
    return value


def _strict_list(value: Any, length: int, label: str) -> list[Any]:
    if not isinstance(value, list) or len(value) != length:
        raise ContractError(f"{label} must contain exactly {length} entries")
    return value


def _lower_sha256(value: Any, label: str) -> str:
    if (
        not isinstance(value, str)
        or len(value) != 64
        or any(character not in "0123456789abcdef" for character in value)
    ):
        raise ContractError(f"{label} must be a lowercase SHA-256")
    return value


def _decode_json(raw: bytes, label: str) -> dict[str, Any]:
    if (
        not raw
        or len(raw) > MAX_INPUT_BYTES
        or raw.startswith(b"\xef\xbb\xbf")
        or not raw.endswith(b"\n")
        or b"\r" in raw
        or any(byte < 32 and byte not in (9, 10) for byte in raw)
        or b"\x7f" in raw
    ):
        raise ContractError(f"{label} must be bounded UTF-8/LF/no-BOM text")
    try:
        text = raw.decode("utf-8", errors="strict")
        value = json.loads(text, object_pairs_hook=_reject_duplicate_properties)
    except (UnicodeError, json.JSONDecodeError) as error:
        raise ContractError(f"{label} is not strict JSON") from error
    if not isinstance(value, dict):
        raise ContractError(f"{label} root must be an object")
    return value


def _ipv4(value: Any, label: str) -> ipaddress.IPv4Address:
    if not isinstance(value, str):
        raise ContractError(f"{label} must be a literal IPv4 address")
    try:
        address = ipaddress.ip_address(value)
    except ValueError as error:
        raise ContractError(f"{label} must be a literal IPv4 address") from error
    if not isinstance(address, ipaddress.IPv4Address) or str(address) != value:
        raise ContractError(f"{label} must be a canonical literal IPv4 address")
    return address


def _rfc1918_address(value: Any, label: str) -> ipaddress.IPv4Address:
    address = _ipv4(value, label)
    if not any(address in network for network in RFC1918_NETWORKS):
        raise ContractError(f"{label} must be RFC1918")
    if address.is_loopback or address.is_link_local or address.is_multicast or address.is_unspecified:
        raise ContractError(f"{label} is not an admitted unicast address")
    return address


def validate_policy_document(raw: bytes) -> dict[str, Any]:
    policy = _strict_object(
        _decode_json(raw, "SQL relay policy"),
        (
            "schema", "policyId", "reviewedAsOf", "scope", "listener", "backend",
            "proxy", "identity", "lifecycle", "hardening", "transportSecurity",
            "runtimeAcceptance", "interpretationConstraints",
        ),
        "SQL relay policy",
    )
    expected = {
        "schema": POLICY_SCHEMA,
        "policyId": "hyperv-guest-role-dedicated-sql-relay",
        "reviewedAsOf": "2026-09-23",
        "scope": {
            "deployment": "single-ubuntu-hyperv-guest",
            "roles": ["api", "worker"],
            "sourceContractOnly": True,
            "liveProductionAcceptance": "pending",
        },
        "listener": {
            "protocol": "tcp", "port": SQL_PORT,
            "addressSource": "network-topology-role-host-address",
            "wildcardForbidden": True, "socketActivation": True,
            "acceptPerConnection": False, "backlog": BACKLOG,
        },
        "backend": {
            "targetSource": "operator-supplied-root-owned-hash-bound-input",
            "protocol": "tcp", "port": SQL_PORT, "literalIpv4Required": True,
            "rfc1918Required": True, "loopbackForbidden": True,
            "roleSpecificTargetRequired": True,
        },
        "proxy": {
            "binary": SOCKET_PROXYD_TEXT,
            "binarySha256Manifest": PROXY_MANIFEST_TEXT,
            "binaryHashCheckRequired": True,
            "connectionsMax": CONNECTIONS_MAX,
            "exitIdleTimeSeconds": EXIT_IDLE_SECONDS,
        },
        "identity": {
            "roleDedicatedUnits": True, "dynamicUser": True,
            "credentials": False, "secretValues": False,
        },
        "lifecycle": {
            "networkNamespaceLifecycleRequired": True,
            "roleServiceRequiresSocket": True,
            "roleStopPropagatesToRelay": True,
            "firstInstallState": "disabled-inactive",
            "automaticEnable": False,
        },
        "hardening": {
            "noNewPrivileges": True, "emptyCapabilitySet": True,
            "privateDevices": True, "privateTmp": True,
            "protectSystem": "strict", "protectHome": True,
            "memoryMaxBytes": 67108864, "tasksMax": 64, "cpuQuotaPercent": 25,
        },
        "transportSecurity": {
            "tcpPassthroughOnly": True,
            "sqlTlsAndIdentityValidation": "application-contract",
            "relayDoesNotTerminateTls": True,
            "relayDoesNotProveSqlAcceptance": True,
        },
        "runtimeAcceptance": {
            "status": "pending",
            "requiredChecks": [
                "installed-proxy-binary-matches-root-owned-sha256-manifest",
                "each-listener-binds-only-its-admitted-role-host-veth-address",
                "wildcard-and-cross-role-listeners-are-absent",
                "connection-and-idle-bounds-are-effective",
                "role-service-stop-removes-its-relay-listener",
                "unconfigured-targets-fail-closed",
                "api-and-worker-sql-identities-connect-over-application-validated-tls",
                "restart-recovery-preserves-the-same-role-and-target-isolation",
            ],
        },
        "interpretationConstraints": [
            "This policy and renderer do not install, enable, start or stop a service.",
            "A source pass is not SQL connectivity, SQL TLS identity or production acceptance evidence.",
            "The relay is a bounded TCP transport only and must not inspect or terminate SQL TLS.",
            "repository/local contract passed; live production acceptance pending",
        ],
    }
    if policy != expected:
        raise ContractError("SQL relay policy differs from the reviewed exact contract")
    return policy


def _parse_topology(raw: bytes) -> tuple[str, tuple[TopologyRole, ...]]:
    value = _strict_object(
        _decode_json(raw, "network topology input"),
        ("schema", "policySha256", "roles"),
        "network topology input",
    )
    if value["schema"] != TOPOLOGY_SCHEMA:
        raise ContractError("network topology input schema differs")
    _lower_sha256(value["policySha256"], "network topology policy hash")
    roles = _strict_list(value["roles"], len(ROLES), "network topology roles")
    parsed: list[TopologyRole] = []
    for expected_role, item in zip(ROLES, roles, strict=True):
        role = _strict_object(
            item, ("id", "subnet", "hostAddress", "namespaceAddress"),
            f"{expected_role} topology role",
        )
        if role["id"] != expected_role:
            raise ContractError("network topology role order or identity differs")
        try:
            subnet = ipaddress.ip_network(role["subnet"], strict=True)
        except (TypeError, ValueError) as error:
            raise ContractError(f"{expected_role} subnet must be a canonical network") from error
        if not isinstance(subnet, ipaddress.IPv4Network) or subnet.prefixlen != 30:
            raise ContractError(f"{expected_role} subnet must be IPv4 /30")
        if not any(subnet.subnet_of(network) for network in RFC1918_NETWORKS):
            raise ContractError(f"{expected_role} subnet must be RFC1918")
        host = _rfc1918_address(role["hostAddress"], f"{expected_role} host address")
        namespace = _rfc1918_address(role["namespaceAddress"], f"{expected_role} namespace address")
        if host != subnet.network_address + 1 or namespace != subnet.network_address + 2:
            raise ContractError(f"{expected_role} link addresses differ from the admitted /30 order")
        parsed.append(TopologyRole(expected_role, subnet, host, namespace))
    if parsed[0].subnet.overlaps(parsed[1].subnet):
        raise ContractError("network topology role subnets overlap")
    return hashlib.sha256(raw).hexdigest(), tuple(parsed)


def parse_render_input(topology_raw: bytes, relay_raw: bytes) -> RenderInput:
    topology_sha256, topology_roles = _parse_topology(topology_raw)
    value = _strict_object(
        _decode_json(relay_raw, "SQL relay input"),
        ("schema", "topologySha256", "socketProxydSha256", "roles"),
        "SQL relay input",
    )
    if value["schema"] != RELAY_SCHEMA:
        raise ContractError("SQL relay input schema differs")
    if _lower_sha256(value["topologySha256"], "SQL relay topology hash") != topology_sha256:
        raise ContractError("SQL relay input is not bound to the admitted topology bytes")
    proxy_sha256 = _lower_sha256(value["socketProxydSha256"], "socket proxy binary hash")
    roles = _strict_list(value["roles"], len(ROLES), "SQL relay roles")
    link_addresses = {
        address
        for role in topology_roles
        for address in (role.host_address, role.namespace_address)
    }
    parsed: list[RelayRole] = []
    for expected_role, item in zip(ROLES, roles, strict=True):
        role = _strict_object(
            item, ("id", "backendAddress", "backendPort"), f"{expected_role} SQL relay role",
        )
        if role["id"] != expected_role:
            raise ContractError("SQL relay role order or identity differs")
        backend = _rfc1918_address(role["backendAddress"], f"{expected_role} SQL backend")
        if backend in link_addresses:
            raise ContractError(f"{expected_role} SQL backend collides with a role link address")
        if type(role["backendPort"]) is not int or role["backendPort"] != SQL_PORT:
            raise ContractError(f"{expected_role} SQL backend port must be {SQL_PORT}")
        parsed.append(RelayRole(expected_role, backend, SQL_PORT))
    return RenderInput(topology_sha256, proxy_sha256, topology_roles, tuple(parsed))


def _socket_unit(role: str, listener: ipaddress.IPv4Address) -> str:
    title = role.title()
    return f"""# Generated only from root-owned hash-bound SQL relay inputs; do not edit.\n[Unit]\nDescription=Coding Agent local {title} SQL relay socket\nRequires=coding-agent-network-namespaces.service\nAfter=coding-agent-network-namespaces.service\nBefore=coding-agent-{role}.service\nPartOf=coding-agent-{role}.service\nStartLimitIntervalSec=300s\nStartLimitBurst=3\n\n[Socket]\nListenStream={listener}:{SQL_PORT}\nAccept=no\nBacklog={BACKLOG}\nKeepAlive=yes\nNoDelay=yes\nFreeBind=no\nReusePort=no\nService=coding-agent-{role}-sql-relay.service\nTriggerLimitIntervalSec=30s\nTriggerLimitBurst=10\n"""


def _service_unit(role: str, backend: ipaddress.IPv4Address) -> str:
    title = role.title()
    return f"""# Generated only from root-owned hash-bound SQL relay inputs; do not edit.\n[Unit]\nDescription=Coding Agent local {title} SQL relay service\nRequires=coding-agent-{role}-sql-relay.socket\nAfter=coding-agent-{role}-sql-relay.socket\nPartOf=coding-agent-{role}.service\nStartLimitIntervalSec=300s\nStartLimitBurst=3\n\n[Service]\nType=notify\nExecStartPre=/usr/bin/sha256sum --check --strict --status {PROXY_MANIFEST_TEXT}\nExecStart={SOCKET_PROXYD_TEXT} --connections-max={CONNECTIONS_MAX} --exit-idle-time={EXIT_IDLE_SECONDS}s {backend}:{SQL_PORT}\nDynamicUser=yes\nRestart=on-failure\nRestartSec=1s\nTimeoutStartSec=10s\nTimeoutStopSec=10s\nKillMode=mixed\nLimitCORE=0\nUMask=0077\nNoNewPrivileges=yes\nCapabilityBoundingSet=\nAmbientCapabilities=\nProtectSystem=strict\nProtectHome=yes\nPrivateDevices=yes\nPrivateTmp=yes\nProtectKernelTunables=yes\nProtectKernelModules=yes\nProtectKernelLogs=yes\nProtectControlGroups=yes\nProtectClock=yes\nProtectHostname=yes\nProtectProc=invisible\nProcSubset=pid\nRestrictNamespaces=yes\nRestrictAddressFamilies=AF_UNIX AF_INET\nRestrictRealtime=yes\nRestrictSUIDSGID=yes\nLockPersonality=yes\nKeyringMode=private\nRemoveIPC=yes\nSystemCallArchitectures=native\nCPUQuota=25%\nMemoryMax=64M\nMemorySwapMax=0\nTasksMax=64\nStandardOutput=journal\nStandardError=journal\nSyslogIdentifier=coding-agent-{role}-sql-relay\n"""


def render_artifacts(render_input: RenderInput) -> dict[str, bytes]:
    artifacts: dict[str, bytes] = {}
    for role in ROLES:
        topology = render_input.topology_role(role)
        relay = render_input.relay_role(role)
        artifacts[f"coding-agent-{role}-sql-relay.socket"] = _socket_unit(
            role, topology.host_address
        ).encode("utf-8")
        artifacts[f"coding-agent-{role}-sql-relay.service"] = _service_unit(
            role, relay.backend_address
        ).encode("utf-8")
    artifacts["sql-relay-proxyd.sha256"] = (
        f"{render_input.socket_proxyd_sha256}  {SOCKET_PROXYD_TEXT}\n".encode("ascii")
    )
    if tuple(artifacts) != ARTIFACT_NAMES:
        raise ContractError("rendered SQL relay artifact inventory differs")
    for name, raw in artifacts.items():
        if not raw.endswith(b"\n") or raw.startswith(b"\xef\xbb\xbf") or b"\r" in raw:
            raise ContractError(f"rendered artifact encoding differs: {name}")
        if name.endswith((".socket", ".service")):
            text = raw.decode("utf-8")
            if "[Install]" in text or "0.0.0.0" in text or "[::]" in text:
                raise ContractError(f"rendered unit weakens inert or exact-bind behavior: {name}")
    return artifacts


def render_from_bytes(topology_raw: bytes, relay_raw: bytes) -> dict[str, bytes]:
    return render_artifacts(parse_render_input(topology_raw, relay_raw))


def _read_root_owned_input(path: Path, label: str) -> bytes:
    if os.name == "nt" or not hasattr(os, "geteuid") or os.geteuid() != 0:
        raise ContractError("root on Linux is required for deployment-input rendering")
    try:
        metadata = path.lstat()
    except OSError as error:
        raise ContractError(f"cannot inspect {label}") from error
    if (
        not stat.S_ISREG(metadata.st_mode)
        or path.is_symlink()
        or metadata.st_uid != 0
        or metadata.st_gid != 0
        or stat.S_IMODE(metadata.st_mode) != 0o600
        or metadata.st_nlink != 1
        or metadata.st_size <= 0
        or metadata.st_size > MAX_INPUT_BYTES
    ):
        raise ContractError(f"{label} metadata differs from root:root 0600 single-link input")
    try:
        return path.read_bytes()
    except OSError as error:
        raise ContractError(f"cannot read {label}") from error


def _verify_socket_proxyd(expected_sha256: str) -> None:
    try:
        metadata = SOCKET_PROXYD.lstat()
        resolved = SOCKET_PROXYD.resolve(strict=True)
    except OSError as error:
        raise ContractError("cannot inspect systemd-socket-proxyd") from error
    if (
        resolved != SOCKET_PROXYD
        or not stat.S_ISREG(metadata.st_mode)
        or metadata.st_uid != 0
        or metadata.st_gid != 0
        or metadata.st_nlink != 1
        or stat.S_IMODE(metadata.st_mode) & 0o022
        or not os.access(SOCKET_PROXYD, os.X_OK)
    ):
        raise ContractError("systemd-socket-proxyd metadata differs from the reviewed contract")
    digest = hashlib.sha256(SOCKET_PROXYD.read_bytes()).hexdigest()
    if digest != expected_sha256:
        raise ContractError("systemd-socket-proxyd SHA-256 differs from the relay input")


def _receipt(render_input: RenderInput, artifacts: Mapping[str, bytes]) -> str:
    value = {
        "schema": RECEIPT_SCHEMA,
        "status": "passed",
        "topologySha256": render_input.topology_sha256,
        "socketProxydSha256": render_input.socket_proxyd_sha256,
        "roles": list(ROLES),
        "listenerPort": SQL_PORT,
        "wildcardListeners": False,
        "connectionsMax": CONNECTIONS_MAX,
        "exitIdleTimeSeconds": EXIT_IDLE_SECONDS,
        "artifactSha256": {
            name: hashlib.sha256(raw).hexdigest() for name, raw in artifacts.items()
        },
        "mutation": "none",
        "sqlConnectivity": "unverified",
        "sqlTlsIdentity": "application-contract-pending",
        "liveProductionAcceptance": "pending",
    }
    return json.dumps(value, separators=(",", ":"), sort_keys=True) + "\n"


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--topology", type=Path, required=True)
    parser.add_argument("--relay-input", type=Path, required=True)
    parser.add_argument("--artifact", choices=ARTIFACT_NAMES)
    args = parser.parse_args(argv)
    try:
        topology_raw = _read_root_owned_input(args.topology, "network topology input")
        relay_raw = _read_root_owned_input(args.relay_input, "SQL relay input")
        render_input = parse_render_input(topology_raw, relay_raw)
        _verify_socket_proxyd(render_input.socket_proxyd_sha256)
        artifacts = render_artifacts(render_input)
        if args.artifact:
            sys.stdout.buffer.write(artifacts[args.artifact])
        else:
            sys.stdout.write(_receipt(render_input, artifacts))
        return 0
    except (ContractError, OSError) as error:
        print(f"Local SQL relay rendering failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
