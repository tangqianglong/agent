#!/usr/bin/env python3
"""Apply, verify, or remove the bounded local namespace link policy.

The helper is deliberately narrower than a general network manager. It accepts two
operator-supplied private /30 links, creates no default route, bridge, NAT, forwarding
or relay, and installs one default-drop nftables table inside each existing role
namespace. Runtime acceptance remains pending until the relays and allowed/denied
traffic are exercised separately.
"""
from __future__ import annotations

import argparse
import ctypes
import errno
import hashlib
import ipaddress
import json
import os
import stat
import subprocess
import sys
import tempfile
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable, Mapping, Sequence

CONFIG_PATH = Path("/etc/coding-agent/network-topology.json")
STATE_DIRECTORY = Path("/run/coding-agent-network-topology")
STATE_PATH = STATE_DIRECTORY / "state.json"
IP_BINARY = Path("/usr/sbin/ip")
NFT_BINARY = Path("/usr/sbin/nft")
EXPECTED_POLICY_SHA256 = "64d1116215d1ae89c7f30bf32c79f2db49e040a92a05e463bac1fe7b169821a6"
CONFIG_SCHEMA = "coding-agent-local-network-topology-input/v1"
STATE_SCHEMA = "coding-agent-local-network-topology-state/v1"
TABLE_NAME = "coding_agent"
MAX_CONFIG_BYTES = 4096
MAX_STATE_BYTES = 16384
MAX_COMMAND_OUTPUT_BYTES = 1024 * 1024
RFC1918_NETWORKS = tuple(
    ipaddress.ip_network(value)
    for value in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")
)


class TopologyError(RuntimeError):
    """Raised when the fixed topology contract cannot be satisfied."""


@dataclass(frozen=True)
class RoleDefinition:
    role_id: str
    namespace: str
    host_interface: str
    namespace_interface: str
    ingress_tcp_ports: tuple[int, ...]
    egress_tcp_ports: tuple[int, ...]
    egress_udp_ports: tuple[int, ...]


ROLE_DEFINITIONS = (
    RoleDefinition(
        role_id="api",
        namespace="agent-api",
        host_interface="ca-api-h",
        namespace_interface="ca-api-n",
        ingress_tcp_ports=(8080, 8081, 8443),
        egress_tcp_ports=(53, 1433, 4317),
        egress_udp_ports=(53,),
    ),
    RoleDefinition(
        role_id="worker",
        namespace="agent-worker",
        host_interface="ca-wkr-h",
        namespace_interface="ca-wkr-n",
        ingress_tcp_ports=(8081,),
        egress_tcp_ports=(53, 1433, 2376, 3128, 4317),
        egress_udp_ports=(53,),
    ),
)
ROLE_BY_ID = {role.role_id: role for role in ROLE_DEFINITIONS}


@dataclass(frozen=True)
class RoleConfig:
    definition: RoleDefinition
    subnet: ipaddress.IPv4Network
    host_address: ipaddress.IPv4Address
    namespace_address: ipaddress.IPv4Address

    @property
    def prefix_length(self) -> int:
        return self.subnet.prefixlen

    @property
    def host_cidr(self) -> str:
        return f"{self.host_address}/{self.prefix_length}"

    @property
    def namespace_cidr(self) -> str:
        return f"{self.namespace_address}/{self.prefix_length}"


@dataclass(frozen=True)
class TopologyConfig:
    policy_sha256: str
    roles: tuple[RoleConfig, ...]

    def role(self, role_id: str) -> RoleConfig:
        for role in self.roles:
            if role.definition.role_id == role_id:
                return role
        raise TopologyError(f"missing admitted role: {role_id}")


def _reject_duplicate_properties(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise TopologyError(f"duplicate JSON property: {key}")
        result[key] = value
    return result


def _strict_object(value: Any, keys: Iterable[str], label: str) -> dict[str, Any]:
    if not isinstance(value, dict) or set(value) != set(keys):
        raise TopologyError(f"{label} properties differ from the reviewed contract")
    return value


def _lower_sha256(value: Any, label: str) -> str:
    if not isinstance(value, str) or len(value) != 64 or any(character not in "0123456789abcdef" for character in value):
        raise TopologyError(f"{label} must be a lowercase SHA-256")
    return value


def _parse_ipv4_network(value: Any, label: str) -> ipaddress.IPv4Network:
    if not isinstance(value, str):
        raise TopologyError(f"{label} must be an IPv4 /30 string")
    try:
        network = ipaddress.ip_network(value, strict=True)
    except ValueError as error:
        raise TopologyError(f"{label} must be a canonical IPv4 /30") from error
    if not isinstance(network, ipaddress.IPv4Network) or network.prefixlen != 30:
        raise TopologyError(f"{label} must be an IPv4 /30")
    if not any(network.subnet_of(rfc1918_network) for rfc1918_network in RFC1918_NETWORKS):
        raise TopologyError(f"{label} must be an unicast RFC1918 /30")
    return network


def _parse_ipv4_address(value: Any, label: str) -> ipaddress.IPv4Address:
    if not isinstance(value, str):
        raise TopologyError(f"{label} must be a canonical IPv4 address")
    try:
        address = ipaddress.ip_address(value)
    except ValueError as error:
        raise TopologyError(f"{label} must be a canonical IPv4 address") from error
    if not isinstance(address, ipaddress.IPv4Address) or str(address) != value:
        raise TopologyError(f"{label} must be a canonical IPv4 address")
    return address


def parse_config_bytes(raw: bytes) -> TopologyConfig:
    if (not raw or len(raw) > MAX_CONFIG_BYTES or raw.startswith(b"\xef\xbb\xbf")
            or not raw.endswith(b"\n") or b"\r" in raw or b"\x00" in raw):
        raise TopologyError("topology input must be bounded UTF-8/LF/no-BOM JSON")
    try:
        value = json.loads(raw.decode("utf-8", errors="strict"), object_pairs_hook=_reject_duplicate_properties)
    except (UnicodeError, json.JSONDecodeError) as error:
        raise TopologyError("topology input must be strict UTF-8 JSON") from error
    root = _strict_object(value, ("schema", "policySha256", "roles"), "topology input")
    if root["schema"] != CONFIG_SCHEMA:
        raise TopologyError("topology input schema differs")
    policy_sha256 = _lower_sha256(root["policySha256"], "topology policy digest")
    if policy_sha256 != EXPECTED_POLICY_SHA256:
        raise TopologyError("topology input policy digest differs from the reviewed source policy")
    roles_value = root["roles"]
    if not isinstance(roles_value, list) or len(roles_value) != len(ROLE_DEFINITIONS):
        raise TopologyError("topology input must contain exactly the API and Worker roles")

    roles: list[RoleConfig] = []
    seen: set[str] = set()
    for index, role_value in enumerate(roles_value):
        role_object = _strict_object(
            role_value,
            ("id", "subnet", "hostAddress", "namespaceAddress"),
            f"topology role {index}",
        )
        role_id = role_object["id"]
        if not isinstance(role_id, str) or role_id not in ROLE_BY_ID or role_id in seen:
            raise TopologyError("topology role identity differs from the reviewed pair")
        seen.add(role_id)
        definition = ROLE_BY_ID[role_id]
        subnet = _parse_ipv4_network(role_object["subnet"], f"{role_id} subnet")
        host_address = _parse_ipv4_address(role_object["hostAddress"], f"{role_id} host address")
        namespace_address = _parse_ipv4_address(role_object["namespaceAddress"], f"{role_id} namespace address")
        if host_address != subnet.network_address + 1 or namespace_address != subnet.network_address + 2:
            raise TopologyError(f"{role_id} /30 must assign network+1 to host and network+2 to namespace")
        roles.append(RoleConfig(definition, subnet, host_address, namespace_address))

    if seen != set(ROLE_BY_ID):
        raise TopologyError("topology input role inventory differs")
    roles.sort(key=lambda role: tuple(ROLE_BY_ID).index(role.definition.role_id))
    for index, left in enumerate(roles):
        for right in roles[index + 1:]:
            if left.subnet.overlaps(right.subnet):
                raise TopologyError("role point-to-point networks must not overlap")
    return TopologyConfig(policy_sha256=policy_sha256, roles=tuple(roles))


def config_to_json(config: TopologyConfig) -> dict[str, Any]:
    return {
        "schema": CONFIG_SCHEMA,
        "policySha256": config.policy_sha256,
        "roles": [
            {
                "id": role.definition.role_id,
                "subnet": str(role.subnet),
                "hostAddress": str(role.host_address),
                "namespaceAddress": str(role.namespace_address),
            }
            for role in config.roles
        ],
    }


def _require_secure_regular(path: Path, mode: int, maximum_bytes: int, label: str) -> bytes:
    flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
    descriptor = os.open(path, flags)
    try:
        metadata = os.fstat(descriptor)
        path_metadata = os.lstat(path)
        if (not stat.S_ISREG(metadata.st_mode) or stat.S_ISLNK(path_metadata.st_mode)
                or metadata.st_dev != path_metadata.st_dev or metadata.st_ino != path_metadata.st_ino
                or metadata.st_uid != 0 or metadata.st_gid != 0 or metadata.st_nlink != 1
                or stat.S_IMODE(metadata.st_mode) != mode
                or metadata.st_size <= 0 or metadata.st_size > maximum_bytes):
            raise TopologyError(f"{label} metadata differs from the admitted contract")
        chunks: list[bytes] = []
        remaining = maximum_bytes + 1
        while remaining > 0:
            chunk = os.read(descriptor, min(65536, remaining))
            if not chunk:
                break
            chunks.append(chunk)
            remaining -= len(chunk)
        raw = b"".join(chunks)
        if len(raw) != metadata.st_size or len(raw) > maximum_bytes:
            raise TopologyError(f"{label} changed while it was read")
        return raw
    finally:
        os.close(descriptor)


def load_config(path: Path = CONFIG_PATH) -> tuple[TopologyConfig, bytes, str]:
    raw = _require_secure_regular(path, 0o600, MAX_CONFIG_BYTES, "topology input")
    return parse_config_bytes(raw), raw, hashlib.sha256(raw).hexdigest()


def _require_root_owned_tool(path: Path, label: str) -> None:
    metadata = path.stat(follow_symlinks=True)
    resolved = path.resolve(strict=True)
    if (not resolved.is_file() or resolved.is_symlink() or not os.access(resolved, os.X_OK)
            or metadata.st_uid != 0 or metadata.st_nlink < 1
            or stat.S_IMODE(metadata.st_mode) & 0o022):
        raise TopologyError(f"{label} is missing or unsafe")


class CommandRunner:
    def run(self, arguments: Sequence[str], *, input_text: str | None = None,
            accepted_exit_codes: tuple[int, ...] = (0,)) -> str:
        if not arguments or arguments[0] not in (str(IP_BINARY), str(NFT_BINARY)):
            raise TopologyError("runtime command escaped the reviewed tool inventory")
        try:
            completed = subprocess.run(
                list(arguments),
                input=input_text,
                text=True,
                encoding="utf-8",
                errors="strict",
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                check=False,
                close_fds=True,
                timeout=15,
                env={"LC_ALL": "C", "LANG": "C", "PATH": "/usr/sbin:/usr/bin:/sbin:/bin"},
            )
        except (OSError, subprocess.SubprocessError, UnicodeError) as error:
            raise TopologyError(f"runtime command failed to execute: {arguments[0]}") from error
        if len(completed.stdout.encode("utf-8")) > MAX_COMMAND_OUTPUT_BYTES or len(completed.stderr.encode("utf-8")) > MAX_COMMAND_OUTPUT_BYTES:
            raise TopologyError("runtime command output exceeded its bound")
        if completed.returncode not in accepted_exit_codes:
            diagnostic = completed.stderr.strip().replace("\n", " ")[:512]
            raise TopologyError(f"runtime command failed ({completed.returncode}): {diagnostic or 'no diagnostic'}")
        return completed.stdout

    def json(self, arguments: Sequence[str], label: str) -> Any:
        output = self.run(arguments)
        try:
            return json.loads(output)
        except json.JSONDecodeError as error:
            raise TopologyError(f"{label} did not return strict JSON") from error


def _ip(*arguments: str) -> tuple[str, ...]:
    return (str(IP_BINARY), *arguments)


def _namespace_nft(namespace: str, *arguments: str) -> tuple[str, ...]:
    return (str(IP_BINARY), "netns", "exec", namespace, str(NFT_BINARY), *arguments)


def _json_list(value: Any, label: str) -> list[dict[str, Any]]:
    if not isinstance(value, list) or any(not isinstance(entry, dict) for entry in value):
        raise TopologyError(f"{label} has an unexpected JSON shape")
    return value


def _interface_names(link_inventory: Any, label: str) -> set[str]:
    names: set[str] = set()
    for entry in _json_list(link_inventory, label):
        name = entry.get("ifname")
        if not isinstance(name, str) or not name or name in names:
            raise TopologyError(f"{label} contains an invalid interface identity")
        names.add(name)
    return names


def _nft_table_keys(value: Any, label: str) -> set[tuple[str, str]]:
    if not isinstance(value, dict) or set(value) != {"nftables"} or not isinstance(value["nftables"], list):
        raise TopologyError(f"{label} has an unexpected JSON shape")
    keys: set[tuple[str, str]] = set()
    for entry in value["nftables"]:
        if not isinstance(entry, dict) or len(entry) != 1:
            raise TopologyError(f"{label} has an unexpected entry")
        if "metainfo" in entry:
            if not isinstance(entry["metainfo"], dict):
                raise TopologyError(f"{label} has invalid metadata")
            continue
        if "table" not in entry or not isinstance(entry["table"], dict):
            raise TopologyError(f"{label} contains an unreviewed entry")
        family = entry["table"].get("family")
        name = entry["table"].get("name")
        if not isinstance(family, str) or not family or not isinstance(name, str) or not name:
            raise TopologyError(f"{label} contains an invalid table identity")
        key = (family, name)
        if key in keys:
            raise TopologyError(f"{label} contains a duplicate table identity")
        keys.add(key)
    return keys


def _networks_from_addresses(address_inventory: Any) -> list[ipaddress.IPv4Network]:
    result: list[ipaddress.IPv4Network] = []
    for interface in _json_list(address_inventory, "host address inventory"):
        addresses = interface.get("addr_info", [])
        if not isinstance(addresses, list):
            raise TopologyError("host address inventory has an unexpected shape")
        for address in addresses:
            if not isinstance(address, dict) or address.get("family") != "inet":
                continue
            local = address.get("local")
            prefix = address.get("prefixlen")
            if not isinstance(local, str) or not isinstance(prefix, int):
                raise TopologyError("host IPv4 address inventory is malformed")
            try:
                result.append(ipaddress.ip_network(f"{local}/{prefix}", strict=False))
            except ValueError as error:
                raise TopologyError("host IPv4 address inventory is malformed") from error
    return result


def _networks_from_routes(route_inventory: Any) -> list[ipaddress.IPv4Network]:
    result: list[ipaddress.IPv4Network] = []
    for route in _json_list(route_inventory, "host route inventory"):
        destination = route.get("dst")
        if destination in (None, "default"):
            continue
        if not isinstance(destination, str):
            raise TopologyError("host route inventory is malformed")
        try:
            network = ipaddress.ip_network(destination, strict=False)
        except ValueError as error:
            raise TopologyError("host route inventory is malformed") from error
        if isinstance(network, ipaddress.IPv4Network):
            result.append(network)
    return result


def validate_collision_free(config: TopologyConfig, address_inventory: Any, route_inventory: Any) -> None:
    occupied = _networks_from_addresses(address_inventory) + _networks_from_routes(route_inventory)
    for role in config.roles:
        for network in occupied:
            if role.subnet.overlaps(network):
                raise TopologyError(
                    f"{role.definition.role_id} subnet conflicts with an existing address or route"
                )


def render_nft_ruleset(role: RoleConfig) -> str:
    host = role.host_address
    lines = [
        f"table inet {TABLE_NAME} {{",
        "  chain input {",
        "    type filter hook input priority filter; policy drop;",
        '    iifname "lo" accept comment "coding-agent:v1:input:loopback"',
        '    ct state { established, related } accept comment "coding-agent:v1:input:established"',
    ]
    lines.extend(
        f'    ip saddr {host} tcp dport {port} accept comment "coding-agent:v1:input:tcp:{port}"'
        for port in role.definition.ingress_tcp_ports
    )
    lines.extend((
        "  }",
        "  chain output {",
        "    type filter hook output priority filter; policy drop;",
        '    oifname "lo" accept comment "coding-agent:v1:output:loopback"',
        '    ct state { established, related } accept comment "coding-agent:v1:output:established"',
    ))
    lines.extend(
        f'    ip daddr {host} tcp dport {port} accept comment "coding-agent:v1:output:tcp:{port}"'
        for port in role.definition.egress_tcp_ports
    )
    lines.extend(
        f'    ip daddr {host} udp dport {port} accept comment "coding-agent:v1:output:udp:{port}"'
        for port in role.definition.egress_udp_ports
    )
    lines.extend(("  }", "}", ""))
    return "\n".join(lines)


def _read_forwarding(path: Path, label: str) -> int:
    try:
        value = path.read_text(encoding="ascii").strip()
    except (OSError, UnicodeError) as error:
        raise TopologyError(f"cannot read {label}") from error
    if value not in ("0", "1"):
        raise TopologyError(f"{label} has an unexpected value")
    return int(value)


def _require_forwarding_disabled() -> dict[str, int]:
    result = {
        "ipv4": _read_forwarding(Path("/proc/sys/net/ipv4/ip_forward"), "IPv4 forwarding"),
        "ipv6": _read_forwarding(Path("/proc/sys/net/ipv6/conf/all/forwarding"), "IPv6 forwarding"),
    }
    if any(result.values()):
        raise TopologyError("host forwarding must remain disabled")
    return result


def _require_namespace_baseline(runner: CommandRunner, role: RoleConfig) -> None:
    links = runner.json(_ip("-n", role.definition.namespace, "-j", "link", "show"), "namespace link inventory")
    if _interface_names(links, "namespace link inventory") != {"lo"}:
        raise TopologyError(f"{role.definition.role_id} namespace is not loopback-only before apply")
    link = _json_list(links, "namespace link inventory")[0]
    if "UP" not in link.get("flags", []):
        raise TopologyError(f"{role.definition.role_id} namespace loopback is not active")
    routes = _json_list(
        runner.json(_ip("-n", role.definition.namespace, "-j", "-4", "route", "show", "table", "main"), "namespace route inventory"),
        "namespace route inventory",
    )
    if routes:
        raise TopologyError(f"{role.definition.role_id} namespace has unexpected IPv4 routes before apply")


def _named_namespace_names(runner: CommandRunner) -> set[str]:
    output = runner.run(_ip("netns", "list"))
    names: set[str] = set()
    for line in output.splitlines():
        if not line:
            continue
        name = line.split(" ", 1)[0]
        if (not name or name in names
                or any(character not in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.-" for character in name)):
            raise TopologyError("named namespace inventory is malformed")
        names.add(name)
    return names


def verify_absent_topology(runner: CommandRunner, config: TopologyConfig, config_sha256: str) -> dict[str, Any]:
    if STATE_DIRECTORY.exists() or STATE_DIRECTORY.is_symlink():
        raise TopologyError("topology runtime state directory remains")
    forwarding = _require_forwarding_disabled()
    host_names = _interface_names(
        runner.json(_ip("-j", "link", "show"), "host link inventory"),
        "host link inventory",
    )
    reserved = {
        interface
        for role in ROLE_DEFINITIONS
        for interface in (role.host_interface, role.namespace_interface)
    }
    if host_names & reserved:
        raise TopologyError("an admitted topology interface remains")
    namespace_names = _named_namespace_names(runner)
    for role in config.roles:
        definition = role.definition
        if definition.namespace not in namespace_names:
            continue
        links = _interface_names(
            runner.json(
                _ip("-n", definition.namespace, "-j", "link", "show"),
                "absent topology namespace link inventory",
            ),
            "absent topology namespace link inventory",
        )
        if links != {"lo"}:
            raise TopologyError(f"{definition.role_id} namespace is not loopback-only")
        table_keys = _nft_table_keys(
            runner.json(
                _namespace_nft(definition.namespace, "--json", "list", "tables"),
                "absent topology namespace nft table inventory",
            ),
            "absent topology namespace nft table inventory",
        )
        if ("inet", TABLE_NAME) in table_keys:
            raise TopologyError(f"{definition.role_id} topology nftables table remains")
    return {
        "schema": STATE_SCHEMA,
        "configSha256": config_sha256,
        "policySha256": config.policy_sha256,
        "forwarding": forwarding,
        "roles": [],
    }


def _preflight(runner: CommandRunner, config: TopologyConfig) -> None:
    _require_forwarding_disabled()
    links = runner.json(_ip("-j", "link", "show"), "host link inventory")
    names = _interface_names(links, "host link inventory")
    reserved = {
        interface
        for role in ROLE_DEFINITIONS
        for interface in (role.host_interface, role.namespace_interface)
    }
    if names & reserved:
        raise TopologyError("an admitted topology interface already exists")
    addresses = runner.json(_ip("-j", "address", "show"), "host address inventory")
    routes = runner.json(_ip("-j", "-4", "route", "show", "table", "all"), "host route inventory")
    validate_collision_free(config, addresses, routes)
    observed = _named_namespace_names(runner)
    if not all(role.definition.namespace in observed for role in config.roles):
        raise TopologyError("both admitted role namespaces must exist before topology apply")
    for role in config.roles:
        _require_namespace_baseline(runner, role)


def _single_link(value: Any, expected_name: str, label: str) -> dict[str, Any]:
    links = _json_list(value, label)
    if len(links) != 1 or links[0].get("ifname") != expected_name:
        raise TopologyError(f"{label} differs from the admitted interface")
    link = links[0]
    info = link.get("linkinfo")
    if not isinstance(info, dict) or info.get("info_kind") != "veth" or "UP" not in link.get("flags", []):
        raise TopologyError(f"{label} is not an active veth")
    ifindex = link.get("ifindex")
    link_index = link.get("link_index")
    if not isinstance(ifindex, int) or ifindex <= 0 or not isinstance(link_index, int) or link_index <= 0:
        raise TopologyError(f"{label} peer identity is unavailable")
    return link


def _require_exact_interface_address(value: Any, expected: RoleConfig, host_side: bool) -> None:
    interface_name = expected.definition.host_interface if host_side else expected.definition.namespace_interface
    expected_address = str(expected.host_address if host_side else expected.namespace_address)
    entries = _json_list(value, f"{interface_name} address inventory")
    if len(entries) != 1 or entries[0].get("ifname") != interface_name:
        raise TopologyError(f"{interface_name} address inventory differs")
    addresses = entries[0].get("addr_info")
    if not isinstance(addresses, list) or len(addresses) != 1:
        raise TopologyError(f"{interface_name} must have exactly one admitted address")
    address = addresses[0]
    if (not isinstance(address, dict) or address.get("family") != "inet"
            or address.get("local") != expected_address
            or address.get("prefixlen") != expected.prefix_length):
        raise TopologyError(f"{interface_name} address differs from the admitted /30")


def _require_exact_namespace_route(runner: CommandRunner, role: RoleConfig) -> None:
    routes = _json_list(
        runner.json(
            _ip("-n", role.definition.namespace, "-j", "-4", "route", "show", "table", "main"),
            "namespace route inventory",
        ),
        "namespace route inventory",
    )
    if len(routes) != 1:
        raise TopologyError(f"{role.definition.role_id} namespace route inventory differs")
    route = routes[0]
    if (route.get("dst") != str(role.subnet)
            or route.get("dev") != role.definition.namespace_interface
            or route.get("gateway") is not None):
        raise TopologyError(f"{role.definition.role_id} namespace connected route differs")
    defaults = _json_list(
        runner.json(
            _ip("-n", role.definition.namespace, "-j", "-4", "route", "show", "table", "all", "default"),
            "namespace default route inventory",
        ),
        "namespace default route inventory",
    )
    if defaults:
        raise TopologyError(f"{role.definition.role_id} namespace must not have a default route")


def _nft_ruleset_digest(runner: CommandRunner, role: RoleConfig) -> str:
    output = runner.run(
        _namespace_nft(role.definition.namespace, "--numeric", "--stateless", "list", "table", "inet", TABLE_NAME)
    )
    if (not output.endswith("\n") or len(output.encode("utf-8")) > 65536
            or output.count("policy drop;") != 2
            or output.count(f"table inet {TABLE_NAME}") != 1):
        raise TopologyError(f"{role.definition.role_id} nftables inventory is not canonical default-drop output")
    for port in role.definition.ingress_tcp_ports:
        if output.count(f"coding-agent:v1:input:tcp:{port}") != 1:
            raise TopologyError(f"{role.definition.role_id} nftables ingress allowlist differs")
    for port in role.definition.egress_tcp_ports:
        if output.count(f"coding-agent:v1:output:tcp:{port}") != 1:
            raise TopologyError(f"{role.definition.role_id} nftables TCP egress allowlist differs")
    for port in role.definition.egress_udp_ports:
        if output.count(f"coding-agent:v1:output:udp:{port}") != 1:
            raise TopologyError(f"{role.definition.role_id} nftables UDP egress allowlist differs")
    if output.count("coding-agent:v1:") != (
        4 + len(role.definition.ingress_tcp_ports)
        + len(role.definition.egress_tcp_ports) + len(role.definition.egress_udp_ports)
    ):
        raise TopologyError(f"{role.definition.role_id} nftables rule inventory has unreviewed entries")
    return hashlib.sha256(output.encode("utf-8")).hexdigest()


def _runtime_state(runner: CommandRunner, config: TopologyConfig, config_sha256: str) -> dict[str, Any]:
    forwarding = _require_forwarding_disabled()
    roles: list[dict[str, Any]] = []
    for role in config.roles:
        definition = role.definition
        host_link = _single_link(
            runner.json(_ip("-details", "-j", "link", "show", "dev", definition.host_interface), "host veth inventory"),
            definition.host_interface,
            "host veth inventory",
        )
        namespace_link = _single_link(
            runner.json(
                _ip("-n", definition.namespace, "-details", "-j", "link", "show", "dev", definition.namespace_interface),
                "namespace veth inventory",
            ),
            definition.namespace_interface,
            "namespace veth inventory",
        )
        if host_link["link_index"] != namespace_link["ifindex"] or namespace_link["link_index"] != host_link["ifindex"]:
            raise TopologyError(f"{definition.role_id} veth peer identities differ")
        _require_exact_interface_address(
            runner.json(_ip("-j", "address", "show", "dev", definition.host_interface), "host address inventory"),
            role,
            True,
        )
        _require_exact_interface_address(
            runner.json(
                _ip("-n", definition.namespace, "-j", "address", "show", "dev", definition.namespace_interface),
                "namespace address inventory",
            ),
            role,
            False,
        )
        _require_exact_namespace_route(runner, role)
        roles.append({
            "id": definition.role_id,
            "namespace": definition.namespace,
            "subnet": str(role.subnet),
            "hostAddress": str(role.host_address),
            "namespaceAddress": str(role.namespace_address),
            "hostInterface": definition.host_interface,
            "namespaceInterface": definition.namespace_interface,
            "hostIfindex": host_link["ifindex"],
            "namespaceIfindex": namespace_link["ifindex"],
            "nftRulesetSha256": _nft_ruleset_digest(runner, role),
        })
    return {
        "schema": STATE_SCHEMA,
        "configSha256": config_sha256,
        "policySha256": config.policy_sha256,
        "forwarding": forwarding,
        "roles": roles,
    }


def _require_state_directory(expected_entries: set[str], create: bool = False) -> None:
    if create and not STATE_DIRECTORY.exists():
        os.mkdir(STATE_DIRECTORY, 0o700)
    metadata = os.lstat(STATE_DIRECTORY)
    if (not stat.S_ISDIR(metadata.st_mode) or stat.S_ISLNK(metadata.st_mode)
            or metadata.st_uid != 0 or metadata.st_gid != 0
            or stat.S_IMODE(metadata.st_mode) != 0o700):
        raise TopologyError("topology state directory metadata differs")
    if set(os.listdir(STATE_DIRECTORY)) != expected_entries:
        raise TopologyError("topology state directory inventory differs")


def _rename_noreplace(source: Path, destination: Path) -> None:
    """Atomically publish source without ever replacing destination."""
    if sys.platform != "linux":
        raise TopologyError("atomic no-replace state publication is unavailable")
    try:
        library = ctypes.CDLL(None, use_errno=True)
        renameat2 = library.renameat2
    except (AttributeError, OSError) as error:
        raise TopologyError("atomic no-replace state publication is unavailable") from error
    renameat2.argtypes = (
        ctypes.c_int,
        ctypes.c_char_p,
        ctypes.c_int,
        ctypes.c_char_p,
        ctypes.c_uint,
    )
    renameat2.restype = ctypes.c_int
    ctypes.set_errno(0)
    result = renameat2(
        -100,  # AT_FDCWD
        os.fsencode(source),
        -100,  # AT_FDCWD
        os.fsencode(destination),
        1,  # RENAME_NOREPLACE
    )
    if result == 0:
        return
    error_number = ctypes.get_errno()
    if error_number == errno.EEXIST:
        raise TopologyError("topology state appeared during admission")
    unavailable = {errno.ENOSYS, errno.EINVAL, errno.ENOTSUP}
    if hasattr(errno, "EOPNOTSUPP"):
        unavailable.add(errno.EOPNOTSUPP)
    if error_number in unavailable:
        raise TopologyError("atomic no-replace state publication is unavailable")
    error_name = errno.errorcode.get(error_number, "UNKNOWN")
    raise TopologyError(f"atomic no-replace state publication failed ({error_name})")


def _fsync_state_directory() -> None:
    flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_NOFOLLOW", 0)
    descriptor = os.open(STATE_DIRECTORY, flags)
    try:
        metadata = os.fstat(descriptor)
        if (not stat.S_ISDIR(metadata.st_mode) or metadata.st_uid != 0 or metadata.st_gid != 0
                or stat.S_IMODE(metadata.st_mode) != 0o700):
            raise TopologyError("topology state directory metadata differs during fsync")
        os.fsync(descriptor)
    finally:
        os.close(descriptor)


def _unlink_published_state(expected_identity: tuple[int, int]) -> None:
    try:
        metadata = os.lstat(STATE_PATH)
    except FileNotFoundError:
        _fsync_state_directory()
        return
    actual_identity = (metadata.st_dev, metadata.st_ino)
    if (not stat.S_ISREG(metadata.st_mode) or stat.S_ISLNK(metadata.st_mode)
            or metadata.st_nlink != 1 or actual_identity != expected_identity):
        raise TopologyError("published topology state identity changed during cleanup")
    STATE_PATH.unlink()
    _fsync_state_directory()


def _write_state(state: Mapping[str, Any]) -> None:
    _require_state_directory(set(), create=True)
    raw = (json.dumps(state, sort_keys=True, separators=(",", ":")) + "\n").encode("utf-8")
    if len(raw) > MAX_STATE_BYTES:
        raise TopologyError("topology state exceeds its bound")
    descriptor, temporary_name = tempfile.mkstemp(prefix=".state.", dir=STATE_DIRECTORY)
    temporary_path = Path(temporary_name)
    prepared_identity: tuple[int, int] | None = None
    try:
        os.fchmod(descriptor, 0o600)
        with os.fdopen(descriptor, "wb", closefd=True) as stream:
            descriptor = -1
            stream.write(raw)
            stream.flush()
            os.fsync(stream.fileno())
            metadata = os.fstat(stream.fileno())
            prepared_identity = (metadata.st_dev, metadata.st_ino)
        _rename_noreplace(temporary_path, STATE_PATH)
        _fsync_state_directory()
    except BaseException:
        if prepared_identity is not None and not os.path.lexists(temporary_path):
            try:
                _unlink_published_state(prepared_identity)
            except BaseException as cleanup_error:
                raise TopologyError(
                    "topology state publication failed and identity-bound cleanup was incomplete"
                ) from cleanup_error
        raise
    finally:
        if descriptor >= 0:
            os.close(descriptor)
        if os.path.lexists(temporary_path):
            temporary_path.unlink()


def _load_state() -> dict[str, Any]:
    _require_state_directory({STATE_PATH.name})
    raw = _require_secure_regular(STATE_PATH, 0o600, MAX_STATE_BYTES, "topology runtime state")
    if raw.startswith(b"\xef\xbb\xbf") or not raw.endswith(b"\n") or b"\r" in raw or b"\x00" in raw:
        raise TopologyError("topology runtime state is not canonical JSON")
    try:
        value = json.loads(raw.decode("utf-8", errors="strict"), object_pairs_hook=_reject_duplicate_properties)
    except (UnicodeError, json.JSONDecodeError) as error:
        raise TopologyError("topology runtime state is invalid") from error
    return _strict_object(value, ("schema", "configSha256", "policySha256", "forwarding", "roles"), "topology runtime state")


def _apply_role(runner: CommandRunner, role: RoleConfig) -> None:
    definition = role.definition
    runner.run(_ip("link", "add", definition.host_interface, "type", "veth", "peer", "name", definition.namespace_interface))
    runner.run(_ip("link", "set", "dev", definition.host_interface, "addrgenmode", "none"))
    runner.run(_ip("link", "set", definition.namespace_interface, "netns", definition.namespace))
    runner.run(_ip("-n", definition.namespace, "link", "set", "dev", definition.namespace_interface, "addrgenmode", "none"))
    runner.run(_ip("address", "add", role.host_cidr, "dev", definition.host_interface))
    runner.run(_ip("-n", definition.namespace, "address", "add", role.namespace_cidr, "dev", definition.namespace_interface))
    ruleset = render_nft_ruleset(role)
    runner.run(_namespace_nft(definition.namespace, "--check", "--file", "-"), input_text=ruleset)
    runner.run(_namespace_nft(definition.namespace, "--file", "-"), input_text=ruleset)
    runner.run(_ip("link", "set", "dev", definition.host_interface, "up"))
    runner.run(_ip("-n", definition.namespace, "link", "set", "dev", definition.namespace_interface, "up"))


def _delete_role(runner: CommandRunner, role: RoleConfig) -> None:
    definition = role.definition
    runner.run(_namespace_nft(definition.namespace, "delete", "table", "inet", TABLE_NAME))
    runner.run(_ip("link", "delete", "dev", definition.host_interface))


def _require_role_rollback_complete(runner: CommandRunner, role: RoleConfig) -> None:
    definition = role.definition
    host_names = _interface_names(
        runner.json(_ip("-j", "link", "show"), "rollback host link inventory"),
        "rollback host link inventory",
    )
    namespace_names = _interface_names(
        runner.json(
            _ip("-n", definition.namespace, "-j", "link", "show"),
            "rollback namespace link inventory",
        ),
        "rollback namespace link inventory",
    )
    table_keys = _nft_table_keys(
        runner.json(
            _namespace_nft(definition.namespace, "--json", "list", "tables"),
            "rollback namespace nft table inventory",
        ),
        "rollback namespace nft table inventory",
    )
    problems: list[str] = []
    unexpected_host_interfaces = {
        definition.host_interface,
        definition.namespace_interface,
    } & host_names
    if unexpected_host_interfaces:
        problems.append("host-veth-remains=" + ",".join(sorted(unexpected_host_interfaces)))
    if namespace_names != {"lo"}:
        problems.append("namespace-not-loopback-only=" + ",".join(sorted(namespace_names)))
    if ("inet", TABLE_NAME) in table_keys:
        problems.append(f"nft-table-remains=inet/{TABLE_NAME}")
    if problems:
        raise TopologyError(";".join(problems))


def _rollback(runner: CommandRunner, applied_roles: list[RoleConfig]) -> list[str]:
    failures: list[str] = []
    for role in reversed(applied_roles):
        definition = role.definition
        try:
            runner.run(
                _namespace_nft(definition.namespace, "delete", "table", "inet", TABLE_NAME),
                accepted_exit_codes=(0, 1),
            )
        except TopologyError:
            pass
        try:
            runner.run(_ip("link", "delete", "dev", definition.host_interface), accepted_exit_codes=(0, 1))
        except TopologyError:
            pass
        try:
            _require_role_rollback_complete(runner, role)
        except TopologyError as error:
            failures.append(f"{definition.role_id}:{error}")
    return failures


def apply_topology(runner: CommandRunner, config: TopologyConfig, config_sha256: str) -> dict[str, Any]:
    if STATE_PATH.exists() or STATE_PATH.is_symlink():
        raise TopologyError("topology runtime state already exists")
    if STATE_DIRECTORY.exists() or STATE_DIRECTORY.is_symlink():
        _require_state_directory(set())
    _preflight(runner, config)
    applied: list[RoleConfig] = []
    try:
        for role in config.roles:
            applied.append(role)
            _apply_role(runner, role)
        state = _runtime_state(runner, config, config_sha256)
        _write_state(state)
        return state
    except BaseException as error:
        rollback_failures = _rollback(runner, applied)
        if rollback_failures:
            raise TopologyError(
                "topology apply failed and exact rollback was incomplete: " + ",".join(rollback_failures)
            ) from error
        if STATE_DIRECTORY.exists() and not os.listdir(STATE_DIRECTORY):
            os.rmdir(STATE_DIRECTORY)
        raise


def verify_topology(runner: CommandRunner, config: TopologyConfig, config_sha256: str) -> dict[str, Any]:
    state = _load_state()
    if state.get("schema") != STATE_SCHEMA:
        raise TopologyError("topology runtime state schema differs")
    if state.get("configSha256") != config_sha256 or state.get("policySha256") != config.policy_sha256:
        raise TopologyError("topology runtime state is not bound to the admitted input")
    current = _runtime_state(runner, config, config_sha256)
    if current != state:
        raise TopologyError("topology runtime state drifted")
    return current


def remove_topology(runner: CommandRunner, config: TopologyConfig, config_sha256: str) -> dict[str, Any]:
    state = verify_topology(runner, config, config_sha256)
    failures = _rollback(runner, list(config.roles))
    if failures:
        raise TopologyError("exact topology removal was incomplete: " + ",".join(failures))
    _require_state_directory({STATE_PATH.name})
    STATE_PATH.unlink()
    os.rmdir(STATE_DIRECTORY)
    verify_absent_topology(runner, config, config_sha256)
    return state


def _receipt(action: str, state: Mapping[str, Any]) -> dict[str, Any]:
    return {
        "schema": "coding-agent-local-network-topology-runtime/v1",
        "status": "passed",
        "action": action,
        "configSha256": state["configSha256"],
        "policySha256": state["policySha256"],
        "roleLinks": len(state["roles"]),
        "defaultRoutes": 0,
        "forwarding": False,
        "natConfigured": False,
        "networkPolicyConfigured": action in ("apply", "verify"),
        "relayConfigured": False,
        "egressConfigured": False,
        "liveProductionAcceptance": "pending",
    }


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("apply", "verify", "verify-absent", "remove"))
    parser.add_argument("--config", type=Path, default=CONFIG_PATH)
    args = parser.parse_args(argv)
    try:
        if os.name != "posix" or not hasattr(os, "geteuid") or os.geteuid() != 0:
            raise TopologyError("root on the admitted Linux Guest is required")
        if args.config != CONFIG_PATH:
            raise TopologyError("topology input path differs from the admitted contract")
        _require_root_owned_tool(IP_BINARY, "iproute2")
        _require_root_owned_tool(NFT_BINARY, "nftables")
        config, _raw, config_sha256 = load_config(args.config)
        runner = CommandRunner()
        if args.action == "apply":
            state = apply_topology(runner, config, config_sha256)
        elif args.action == "verify":
            state = verify_topology(runner, config, config_sha256)
        elif args.action == "verify-absent":
            state = verify_absent_topology(runner, config, config_sha256)
        else:
            state = remove_topology(runner, config, config_sha256)
        print(json.dumps(_receipt(args.action, state), sort_keys=True, separators=(",", ":")))
        return 0
    except (OSError, TopologyError) as error:
        print(f"Local network topology runtime failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
