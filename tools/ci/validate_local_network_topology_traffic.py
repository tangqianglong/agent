#!/usr/bin/env python3
"""Exercise the bounded Guest host-peer network policy without starting Agent roles.

The validator runs only while the reviewed namespace lifecycle is already held active.
It creates short-lived TCP listeners bound to the admitted /30 addresses, proves exact
allowed connections, proves default-drop paths time out while a listener is present,
and proves direct/inter-role paths have no route. It does not configure relays, DNS,
SQL, model, OTLP, sandbox, TLS, persistent units, routes, forwarding or NAT.
"""
from __future__ import annotations

import errno
import json
import os
from pathlib import Path
import select
import socket
import stat
import subprocess
import sys
import time
from dataclasses import dataclass
from typing import Any, Callable, Mapping, Sequence

CONFIG_PATH = Path("/etc/coding-agent/network-topology.json")
IP_BINARY = Path("/usr/sbin/ip")
PYTHON_BINARY = Path("/usr/bin/python3")
EXPECTED_POLICY_SHA256 = "64d1116215d1ae89c7f30bf32c79f2db49e040a92a05e463bac1fe7b169821a6"
CONFIG_SCHEMA = "coding-agent-local-network-topology-input/v1"
MAX_CONFIG_BYTES = 4096
READY_TIMEOUT_SECONDS = 2.0
CONNECT_TIMEOUT_SECONDS = 0.6
PROCESS_TIMEOUT_SECONDS = 3.0
FIXED_ENVIRONMENT = {
    "HOME": "/root",
    "LANG": "C",
    "LC_ALL": "C",
    "PATH": "/usr/sbin:/usr/bin:/sbin:/bin",
}


class TrafficValidationError(RuntimeError):
    """Raised when the bounded traffic contract cannot be proved exactly."""


@dataclass(frozen=True)
class RoleAddresses:
    role_id: str
    namespace: str
    host_address: str
    namespace_address: str


@dataclass(frozen=True)
class TrafficCase:
    case_id: str
    listener_context: str | None
    client_context: str
    target: str
    port: int
    expected: str


TRAFFIC_CASES = (
    TrafficCase("api-egress-sql-allowed", "host", "api", "api-host", 1433, "allowed"),
    TrafficCase("api-egress-model-denied", "host", "api", "api-host", 3128, "firewall-drop"),
    TrafficCase("worker-egress-model-allowed", "host", "worker", "worker-host", 3128, "allowed"),
    TrafficCase("worker-egress-public-denied", "host", "worker", "worker-host", 8080, "firewall-drop"),
    TrafficCase("api-public-ingress-allowed", "api", "host", "api-namespace", 8080, "allowed"),
    TrafficCase("api-unreviewed-ingress-denied", "api", "host", "api-namespace", 9999, "firewall-drop"),
    TrafficCase("worker-management-ingress-allowed", "worker", "host", "worker-namespace", 8081, "allowed"),
    TrafficCase("worker-public-ingress-denied", "worker", "host", "worker-namespace", 8080, "firewall-drop"),
    TrafficCase("api-to-worker-denied", "worker", "api", "worker-namespace", 8081, "no-route"),
    TrafficCase("worker-direct-egress-denied", None, "worker", "documentation-test-net", 443, "no-route"),
)
CASE_BY_ID = {case.case_id: case for case in TRAFFIC_CASES}


def _reject_duplicate_properties(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise TrafficValidationError(f"duplicate JSON property: {key}")
        result[key] = value
    return result


def _strict_object(value: Any, keys: tuple[str, ...], label: str) -> dict[str, Any]:
    if not isinstance(value, dict) or set(value) != set(keys):
        raise TrafficValidationError(f"{label} properties differ from the reviewed contract")
    return value


def parse_topology_config(raw: bytes) -> dict[str, RoleAddresses]:
    if (not raw or len(raw) > MAX_CONFIG_BYTES or raw.startswith(b"\xef\xbb\xbf")
            or not raw.endswith(b"\n") or b"\r" in raw or b"\x00" in raw):
        raise TrafficValidationError("topology input must be bounded UTF-8/LF/no-BOM text")
    try:
        value = json.loads(raw.decode("utf-8", errors="strict"), object_pairs_hook=_reject_duplicate_properties)
    except (UnicodeError, json.JSONDecodeError) as error:
        raise TrafficValidationError("topology input is invalid JSON") from error
    root = _strict_object(value, ("schema", "policySha256", "roles"), "topology input")
    if root["schema"] != CONFIG_SCHEMA or root["policySha256"] != EXPECTED_POLICY_SHA256:
        raise TrafficValidationError("topology input identity differs from the reviewed contract")
    roles = root["roles"]
    if not isinstance(roles, list) or len(roles) != 2:
        raise TrafficValidationError("topology input must contain exactly two roles")
    result: dict[str, RoleAddresses] = {}
    for item in roles:
        role = _strict_object(
            item,
            ("id", "subnet", "hostAddress", "namespaceAddress"),
            "topology role",
        )
        role_id = role["id"]
        if role_id not in ("api", "worker") or role_id in result:
            raise TrafficValidationError("topology role identity differs")
        import ipaddress
        try:
            network = ipaddress.ip_network(role["subnet"], strict=True)
            host = ipaddress.ip_address(role["hostAddress"])
            namespace = ipaddress.ip_address(role["namespaceAddress"])
        except (TypeError, ValueError) as error:
            raise TrafficValidationError("topology role addresses are invalid") from error
        if (not isinstance(network, ipaddress.IPv4Network) or network.prefixlen != 30
                or host != network.network_address + 1 or namespace != network.network_address + 2):
            raise TrafficValidationError("topology role addresses differ from the admitted /30 offsets")
        result[role_id] = RoleAddresses(
            role_id=role_id,
            namespace=f"agent-{role_id}",
            host_address=str(host),
            namespace_address=str(namespace),
        )
    if set(result) != {"api", "worker"}:
        raise TrafficValidationError("topology role inventory differs")
    return result


def _read_config(path: Path = CONFIG_PATH) -> dict[str, RoleAddresses]:
    flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
    descriptor = os.open(path, flags)
    try:
        metadata = os.fstat(descriptor)
        if (not stat.S_ISREG(metadata.st_mode) or metadata.st_uid != 0 or metadata.st_gid != 0
                or stat.S_IMODE(metadata.st_mode) != 0o600 or metadata.st_nlink != 1
                or metadata.st_size <= 0 or metadata.st_size > MAX_CONFIG_BYTES):
            raise TrafficValidationError("topology input metadata differs from the admitted contract")
        raw = os.read(descriptor, MAX_CONFIG_BYTES + 1)
        if len(raw) != metadata.st_size:
            raise TrafficValidationError("topology input changed during the bounded read")
    finally:
        os.close(descriptor)
    return parse_topology_config(raw)


def _require_tool(path: Path, label: str) -> None:
    resolved = Path(os.path.realpath(path))
    metadata = resolved.stat()
    if (not resolved.is_file() or resolved.is_symlink() or not os.access(resolved, os.X_OK)
            or metadata.st_uid != 0 or metadata.st_gid != 0
            or stat.S_IMODE(metadata.st_mode) & 0o022):
        raise TrafficValidationError(f"{label} tool metadata differs")


def _namespace_identity(path: Path) -> tuple[int, int]:
    metadata = path.stat()
    return metadata.st_dev, metadata.st_ino


def _require_context(context: str) -> None:
    current = _namespace_identity(Path("/proc/self/ns/net"))
    host = _namespace_identity(Path("/proc/1/ns/net"))
    if context == "host":
        if current != host:
            raise TrafficValidationError("traffic helper expected the host network namespace")
        return
    if context not in ("api", "worker"):
        raise TrafficValidationError("traffic helper context differs")
    expected = _namespace_identity(Path(f"/run/netns/agent-{context}"))
    if current == host or current != expected:
        raise TrafficValidationError(f"traffic helper is not inside the admitted {context} namespace")


def _target_address(case: TrafficCase, roles: Mapping[str, RoleAddresses]) -> str:
    if case.target == "documentation-test-net":
        return "192.0.2.1"
    role_id, side = case.target.split("-", 1)
    role = roles[role_id]
    if side == "host":
        return role.host_address
    if side == "namespace":
        return role.namespace_address
    raise TrafficValidationError("traffic target differs")


def _token(case: TrafficCase) -> bytes:
    return f"coding-agent-traffic-v1:{case.case_id}".encode("ascii")


def _listener(case: TrafficCase, roles: Mapping[str, RoleAddresses]) -> int:
    if case.listener_context is None:
        raise TrafficValidationError("traffic case has no listener")
    _require_context(case.listener_context)
    address = _target_address(case, roles)
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind((address, case.port))
        listener.listen(1)
        listener.settimeout(PROCESS_TIMEOUT_SECONDS)
        print(json.dumps({"case": case.case_id, "ready": True}, sort_keys=True, separators=(",", ":")), flush=True)
        connection, _peer = listener.accept()
        with connection:
            connection.settimeout(CONNECT_TIMEOUT_SECONDS)
            received = connection.recv(256)
            if received != _token(case):
                raise TrafficValidationError("traffic listener received an unexpected proof token")
            connection.sendall(received)
    return 0


def _connect_result(case: TrafficCase, roles: Mapping[str, RoleAddresses]) -> str:
    _require_context(case.client_context)
    address = _target_address(case, roles)
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as client:
        client.settimeout(CONNECT_TIMEOUT_SECONDS)
        try:
            client.connect((address, case.port))
            token = _token(case)
            client.sendall(token)
            received = client.recv(256)
            if received != token:
                raise TrafficValidationError("traffic client received an unexpected proof token")
            return "allowed"
        except socket.timeout:
            return "firewall-drop"
        except OSError as error:
            if error.errno in (errno.ENETUNREACH, errno.EHOSTUNREACH):
                return "no-route"
            if error.errno == errno.ECONNREFUSED:
                return "refused"
            raise TrafficValidationError("traffic client failed with an unreviewed socket error") from error


def _script_path() -> Path:
    path = Path(__file__)
    metadata = path.lstat()
    if (not path.is_file() or path.is_symlink() or metadata.st_size <= 0 or metadata.st_size > 65536
            or metadata.st_nlink != 1 or stat.S_IMODE(metadata.st_mode) & 0o022):
        raise TrafficValidationError("traffic validator source metadata differs")
    return path.absolute()


def _command(context: str, mode: str, case: TrafficCase) -> list[str]:
    command = [str(PYTHON_BINARY), str(_script_path()), mode, case.case_id]
    if context == "host":
        return command
    if context not in ("api", "worker"):
        raise TrafficValidationError("traffic command context differs")
    return [str(IP_BINARY), "netns", "exec", f"agent-{context}", *command]


def _wait_ready(process: subprocess.Popen[str], case: TrafficCase) -> None:
    if process.stdout is None:
        raise TrafficValidationError("traffic listener stdout is unavailable")
    deadline = time.monotonic() + READY_TIMEOUT_SECONDS
    while True:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TrafficValidationError(f"traffic listener did not become ready: {case.case_id}")
        readable, _, _ = select.select([process.stdout], [], [], remaining)
        if not readable:
            continue
        line = process.stdout.readline()
        expected = json.dumps({"case": case.case_id, "ready": True}, sort_keys=True, separators=(",", ":"))
        if line.rstrip("\n") != expected:
            raise TrafficValidationError(f"traffic listener readiness differs: {case.case_id}")
        return


def _stop_listener(process: subprocess.Popen[str]) -> None:
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=1.0)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=1.0)


def run_case(case: TrafficCase) -> str:
    listener: subprocess.Popen[str] | None = None
    try:
        if case.listener_context is not None:
            listener = subprocess.Popen(
                _command(case.listener_context, "--internal-listener", case),
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                text=True,
                encoding="utf-8",
                errors="strict",
                env=FIXED_ENVIRONMENT,
                close_fds=True,
            )
            _wait_ready(listener, case)
        completed = subprocess.run(
            _command(case.client_context, "--internal-client", case),
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="strict",
            env=FIXED_ENVIRONMENT,
            timeout=PROCESS_TIMEOUT_SECONDS,
            check=False,
        )
        if completed.stderr:
            raise TrafficValidationError(f"traffic client emitted stderr: {case.case_id}")
        observed = completed.stdout.rstrip("\n")
        expected_exit = {"allowed": 0, "firewall-drop": 10, "no-route": 11}.get(observed)
        if expected_exit is None or completed.returncode != expected_exit:
            raise TrafficValidationError(f"traffic client result differs: {case.case_id}")
        if observed == "allowed":
            if listener is None:
                raise TrafficValidationError(f"allowed traffic case has no listener: {case.case_id}")
            try:
                listener_stdout, listener_stderr = listener.communicate(timeout=PROCESS_TIMEOUT_SECONDS)
            except subprocess.TimeoutExpired as error:
                raise TrafficValidationError(f"allowed traffic listener did not finish: {case.case_id}") from error
            if listener.returncode != 0 or listener_stdout or listener_stderr:
                raise TrafficValidationError(f"allowed traffic listener result differs: {case.case_id}")
        return observed
    finally:
        if listener is not None:
            _stop_listener(listener)


def execute_cases(case_runner: Callable[[TrafficCase], str] = run_case) -> dict[str, Any]:
    results: list[dict[str, str]] = []
    for case in TRAFFIC_CASES:
        observed = case_runner(case)
        if observed != case.expected:
            raise TrafficValidationError(
                f"traffic case {case.case_id} expected {case.expected} but observed {observed}"
            )
        results.append({"id": case.case_id, "expected": case.expected, "observed": observed})
    return {
        "schema": "coding-agent-local-network-topology-traffic-runtime/v1",
        "status": "passed",
        "cases": results,
        "allowedCases": sum(case.expected == "allowed" for case in TRAFFIC_CASES),
        "deniedCases": sum(case.expected != "allowed" for case in TRAFFIC_CASES),
        "firewallDropCases": sum(case.expected == "firewall-drop" for case in TRAFFIC_CASES),
        "noRouteCases": sum(case.expected == "no-route" for case in TRAFFIC_CASES),
        "defaultRoutePresent": False,
        "interRoleTrafficAllowed": False,
        "directExternalEgressAllowed": False,
        "relayConfigured": False,
        "apiWorkerMutation": "none",
        "liveProductionAcceptance": "pending",
    }


def _require_runtime() -> dict[str, RoleAddresses]:
    if os.name != "posix" or not hasattr(os, "geteuid") or os.geteuid() != 0:
        raise TrafficValidationError("root on the admitted Linux Guest is required")
    _require_tool(IP_BINARY, "iproute2")
    _require_tool(PYTHON_BINARY, "Python")
    return _read_config()


def main(argv: Sequence[str] | None = None) -> int:
    arguments = list(sys.argv[1:] if argv is None else argv)
    try:
        roles = _require_runtime()
        if not arguments:
            _require_context("host")
            receipt = execute_cases()
            print(json.dumps(receipt, sort_keys=True, separators=(",", ":")))
            return 0
        if len(arguments) != 2 or arguments[0] not in ("--internal-listener", "--internal-client"):
            raise TrafficValidationError("traffic validator accepts no operator arguments")
        case = CASE_BY_ID.get(arguments[1])
        if case is None:
            raise TrafficValidationError("traffic case identity differs")
        if arguments[0] == "--internal-listener":
            return _listener(case, roles)
        observed = _connect_result(case, roles)
        print(observed)
        return {"allowed": 0, "firewall-drop": 10, "no-route": 11, "refused": 12}[observed]
    except (OSError, TrafficValidationError, subprocess.SubprocessError) as error:
        print(f"Local network topology traffic validation failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
