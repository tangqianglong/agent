#!/usr/bin/env python3
"""Validate the bounded local network-namespace lifecycle source contract.

This validator never installs units, creates namespaces, changes networking, or infers
Guest/runtime acceptance. It intentionally accepts only the reviewed local profile.
"""
from __future__ import annotations

import argparse
import hashlib
import re
import sys
from pathlib import Path

MAX_SOURCE_BYTES = 65536
MANAGER_RELATIVE = Path("tools/ci/manage_local_network_namespaces.sh")
SERVICE_RELATIVE = Path("deploy/local-systemd/coding-agent-network-namespaces.service")
INSTALLER_RELATIVE = Path("tools/ci/install_local_network_namespace_lifecycle.sh")
README_RELATIVE = Path("deploy/local-systemd/README.md")
SHELL_LINT_RELATIVE = Path("tools/ci/lint_shell_scripts.sh")
EXPECTED_MANAGER_SHA256 = "9615b4b20db0379485bb0a606657fe37c3d55680b2428968f1e93a910498f3b0"
EXPECTED_SERVICE_SHA256 = "b6bbc51eec7c50e3f0b36cc8e84159a531bde6ef35fb1a40527335a41e568d8a"
EXPECTED_INSTALLER_SHA256 = "36d03c708ab6b974dcedb4d895672734f33b492e32679f648ec5074e4d456a97"


class ContractError(ValueError):
    pass


def read_bounded_regular(path: Path, label: str) -> bytes:
    metadata = path.lstat()
    if not path.is_file() or path.is_symlink() or metadata.st_size <= 0 or metadata.st_size > MAX_SOURCE_BYTES:
        raise ContractError(f"{label} must be a bounded regular non-symlink file")
    return path.read_bytes()


def decode_source(raw: bytes, label: str) -> str:
    if (not raw or len(raw) > MAX_SOURCE_BYTES or raw.startswith(b"\xef\xbb\xbf")
            or not raw.endswith(b"\n") or b"\r" in raw
            or any(byte < 32 and byte not in (9, 10) for byte in raw) or b"\x7f" in raw):
        raise ContractError(f"{label} must be bounded UTF-8/LF/no-BOM text")
    try:
        return raw.decode("utf-8", errors="strict")
    except UnicodeError as error:
        raise ContractError(f"{label} has invalid UTF-8") from error


def parse_unit(raw: bytes) -> dict[tuple[str, str], str]:
    text = decode_source(raw, "network namespace lifecycle unit")
    section: str | None = None
    seen_sections: set[str] = set()
    entries: dict[tuple[str, str], str] = {}
    for source_line in text.splitlines():
        line = source_line.strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("["):
            if line not in ("[Unit]", "[Service]") or line in seen_sections:
                raise ContractError("lifecycle unit has unknown or repeated section")
            seen_sections.add(line)
            section = line[1:-1]
            continue
        if section is None or "=" not in line or line.endswith("\\"):
            raise ContractError("lifecycle unit uses unsupported directive syntax")
        key, value = line.split("=", 1)
        if not key.isascii() or not key.isalnum() or (section, key) in entries:
            raise ContractError("lifecycle unit has invalid or duplicate directive")
        entries[(section, key)] = value
    return entries


def validate_service(raw: bytes) -> None:
    entries = parse_unit(raw)
    expected = {
        ("Unit", "Description"): "Coding Agent local network namespace lifecycle",
        ("Unit", "Before"): "coding-agent-api.service coding-agent-worker.service",
        ("Unit", "PropagatesStopTo"): "coding-agent-api.service coding-agent-worker.service",
        ("Unit", "StopWhenUnneeded"): "yes",
        ("Service", "Type"): "oneshot",
        ("Service", "RemainAfterExit"): "yes",
        ("Service", "ExecStart"): "/usr/local/libexec/coding-agent/network-namespaces start",
        ("Service", "ExecStop"): "/usr/local/libexec/coding-agent/network-namespaces stop",
        ("Service", "TimeoutStartSec"): "30s",
        ("Service", "TimeoutStopSec"): "30s",
        ("Service", "UMask"): "0077",
        ("Service", "LimitCORE"): "0",
        ("Service", "NoNewPrivileges"): "yes",
        ("Service", "CapabilityBoundingSet"): "CAP_NET_ADMIN CAP_SYS_ADMIN",
        ("Service", "RestrictAddressFamilies"): "AF_UNIX AF_NETLINK",
        ("Service", "RestrictNamespaces"): "net",
        ("Service", "LockPersonality"): "yes",
        ("Service", "RestrictRealtime"): "yes",
        ("Service", "RestrictSUIDSGID"): "yes",
        ("Service", "SystemCallArchitectures"): "native",
        ("Service", "StandardOutput"): "journal",
        ("Service", "StandardError"): "journal",
        ("Service", "SyslogIdentifier"): "coding-agent-netns",
    }
    if entries != expected:
        raise ContractError("network namespace lifecycle unit differs from the reviewed exact profile")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_SERVICE_SHA256:
        raise ContractError("network namespace lifecycle unit SHA-256 differs")


def require_fragments(text: str, label: str, fragments: tuple[str, ...]) -> None:
    for fragment in fragments:
        if text.count(fragment) != 1:
            raise ContractError(f"{label} lost or duplicated a required fail-closed step")


def validate_manager(raw: bytes) -> None:
    text = decode_source(raw, "network namespace manager")
    require_fragments(text, "network namespace manager", (
        'readonly API_NAMESPACE="agent-api"',
        'readonly WORKER_NAMESPACE="agent-worker"',
        'readonly INPUT_MANIFEST="/etc/coding-agent/network-namespace-inputs.sha256"',
        '[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for network namespace lifecycle"',
        '/usr/bin/sha256sum --check --strict --status -- "${INPUT_MANIFEST}"',
        'inventory="$(/usr/sbin/ip netns list)" || fail "cannot enumerate named network namespaces"',
        'trap cleanup_created_on_exit EXIT',
        'CREATED_API=1',
        'CREATED_WORKER=1',
        'require_namespace_without_processes "${API_NAMESPACE}"',
        'require_namespace_without_processes "${WORKER_NAMESPACE}"',
        '/usr/sbin/ip netns add "${API_NAMESPACE}"',
        '/usr/sbin/ip netns add "${WORKER_NAMESPACE}"',
        '/usr/sbin/ip -n "${API_NAMESPACE}" link set dev lo up',
        '/usr/sbin/ip -n "${WORKER_NAMESPACE}" link set dev lo up',
        '"egressConfigured":false',
        'start) start_namespaces ;;',
        'stop) stop_namespaces ;;',
    ))
    forbidden = (
        " veth ", " bridge ", " route add", " address add", " addr add", "iptables", "nft ",
        "masquerade", "sysctl", "systemctl", "curl ", "wget ", "sudo ", "eval ", "rm -rf",
        "unshare ", "nsenter ", "PrivateNetwork", "enable --now", "restart ",
    )
    lowered = text.lower()
    for fragment in forbidden:
        if fragment.lower() in lowered:
            raise ContractError("network namespace manager expanded beyond isolated loopback lifecycle")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_MANAGER_SHA256:
        raise ContractError("network namespace manager SHA-256 differs")


def validate_installer(raw: bytes) -> None:
    text = decode_source(raw, "network namespace lifecycle installer")
    require_fragments(text, "network namespace lifecycle installer", (
        f'EXPECTED_MANAGER_SHA256="{EXPECTED_MANAGER_SHA256}"',
        f'EXPECTED_SERVICE_SHA256="{EXPECTED_SERVICE_SHA256}"',
        'readonly MANAGER_TARGET="/usr/local/libexec/coding-agent/network-namespaces"',
        'readonly INPUT_MANIFEST="/etc/coding-agent/network-namespace-inputs.sha256"',
        '[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for first-install network namespace lifecycle admission"',
        'trap cleanup EXIT\nservice_stage="$(/usr/bin/mktemp "${UNIT_DIRECTORY}/.coding-agent-netns-unit.XXXXXX")" || fail "cannot stage lifecycle unit"',
        '/usr/bin/ln --no-target-directory -- "${service_stage}" "${service_target}"',
        '/usr/bin/ln --no-target-directory -- "${manager_stage}" "${MANAGER_TARGET}"',
        '/usr/bin/ln --symbolic --no-target-directory -- "../${LIFECYCLE_UNIT}" "${api_requirement}"',
        '/usr/bin/ln --symbolic --no-target-directory -- "../${LIFECYCLE_UNIT}" "${worker_requirement}"',
        '/usr/bin/systemctl daemon-reload',
        '/usr/bin/systemd-analyze verify "${service_target}"',
        'require_dependency "coding-agent-api.service" Requires "${LIFECYCLE_UNIT}"',
        'require_dependency "coding-agent-worker.service" Requires "${LIFECYCLE_UNIT}"',
        'require_dependency "coding-agent-api.service" After "${LIFECYCLE_UNIT}"',
        'require_dependency "coding-agent-worker.service" After "${LIFECYCLE_UNIT}"',
        '"namespaceMutation":"none"',
        '"egressConfigured":false',
        '"liveProductionAcceptance":"pending"',
    ))
    if text.count('require_unit_inert "coding-agent-api.service"') != 2:
        raise ContractError("network namespace installer lost API pre/post inert checks")
    if text.count('require_unit_inert "coding-agent-worker.service"') != 2:
        raise ContractError("network namespace installer lost Worker pre/post inert checks")
    forbidden = (
        "systemctl enable", "systemctl start", "systemctl restart", "systemctl stop",
        "systemctl disable", "systemctl preset", "--now", "ip netns add", "ip netns delete",
        "unshare ", "nsenter ", "curl ", "wget ", "apt-get ", " apt ", "docker ",
        "mount ", "umount ", "rm -rf", "sudo ", "eval ", "openssl ", "certutil ",
    )
    for fragment in forbidden:
        if fragment in text:
            raise ContractError("network namespace installer expanded beyond inert first installation")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_INSTALLER_SHA256:
        raise ContractError("network namespace lifecycle installer SHA-256 differs")


def validate_documentation(readme_raw: bytes, shell_lint_raw: bytes) -> None:
    readme = decode_source(readme_raw, "local systemd README")
    shell_lint = decode_source(shell_lint_raw, "shell quality gate")
    for entry in (
        '  "tools/ci/manage_local_network_namespaces.sh"\n',
        '  "tools/ci/install_local_network_namespace_lifecycle.sh"\n',
    ):
        if shell_lint.count(entry) != 1:
            raise ContractError("network namespace scripts must remain in the mandatory ShellCheck gate")
    command = ("sudo bash tools/ci/install_local_network_namespace_lifecycle.sh "
               "/absolute/root-owned/netns-assets /absolute/root-owned/netns-config "
               "<api-resolv-sha256> <api-hosts-sha256> <worker-resolv-sha256> <worker-hosts-sha256>\n")
    if readme.count(command) != 1:
        raise ContractError("network namespace first-install command must remain documented exactly once")
    normalized = re.sub(r"[ \t\n]+", " ", readme)
    for statement in (
        "installs an inert namespace lifecycle and exact Requires dependencies without enabling or starting any service",
        "creates only isolated loopback interfaces and records egressConfigured=false",
        "partial installation is preserved for exact operator inspection rather than overwritten or broadly cleaned",
        "does not configure veth pairs, routes, NAT, firewall policy, SQL/model connectivity or production readiness",
    ):
        if normalized.count(statement) != 1:
            raise ContractError("README lost the namespace lifecycle/runtime boundary")


def validate_contract(manager_raw: bytes, service_raw: bytes, installer_raw: bytes,
                      readme_raw: bytes, shell_lint_raw: bytes) -> None:
    validate_manager(manager_raw)
    validate_service(service_raw)
    validate_installer(installer_raw)
    validate_documentation(readme_raw, shell_lint_raw)


def validate_repository(root: Path) -> None:
    validate_contract(
        read_bounded_regular(root / MANAGER_RELATIVE, "network namespace manager"),
        read_bounded_regular(root / SERVICE_RELATIVE, "network namespace lifecycle unit"),
        read_bounded_regular(root / INSTALLER_RELATIVE, "network namespace lifecycle installer"),
        read_bounded_regular(root / README_RELATIVE, "local systemd README"),
        read_bounded_regular(root / SHELL_LINT_RELATIVE, "shell quality gate"),
    )


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path.cwd())
    args = parser.parse_args(argv)
    try:
        validate_repository(args.repository_root)
    except (OSError, ContractError, UnicodeError) as error:
        print(f"Local network namespace contract failed ({type(error).__name__}).", file=sys.stderr)
        return 1
    print("Local network namespace contract passed; static validation does not infer Guest mutation, egress, service readiness, or live production acceptance.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
