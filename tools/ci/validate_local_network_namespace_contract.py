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
RUNTIME_VERIFIER_RELATIVE = Path("tools/ci/verify_local_network_namespace_runtime.sh")
RUNTIME_CYCLE_RELATIVE = Path("tools/ci/validate_local_network_namespace_runtime_cycle.sh")
README_RELATIVE = Path("deploy/local-systemd/README.md")
SHELL_LINT_RELATIVE = Path("tools/ci/lint_shell_scripts.sh")
EXPECTED_MANAGER_SHA256 = "7e8098f0c3ee89adf4f8a8c7d139dac5c2de8471538a26b8d35ebc7b968a0479"
EXPECTED_SERVICE_SHA256 = "e5c176dcd3eae8cff905cefe01d961a2836254aab382fadbdb211b515343737b"
EXPECTED_INSTALLER_SHA256 = "ca62c2805ea828993c158e0e82fb7475540dff920ea10cc2050c01408d944900"
EXPECTED_RUNTIME_VERIFIER_SHA256 = "72f2286ef0701433e046d0f2b6816f8995de1564cdb25f47c2d1ebb8af9c12cf"
EXPECTED_RUNTIME_CYCLE_SHA256 = "359d56c4136e77730a6562f2c8cdfdca14277fc8a0e10dfe91035aefafe1f865"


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
        ("Service", "RestrictNamespaces"): "mnt net",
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
        'resolved="$(/usr/bin/readlink --canonicalize-existing -- "${path}")"',
        '[[ -f "${resolved}" && ! -L "${resolved}" && -x "${resolved}" ]]',
        '/usr/bin/sha256sum --check --strict --status -- "${INPUT_MANIFEST}"',
        'namespace_identity /proc/self/ns/net',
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
        'resolved="$(/usr/bin/readlink --canonicalize-existing -- "${path}")"',
        '[[ -f "${resolved}" && ! -L "${resolved}" && -x "${resolved}" ]]',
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
        '"unitFileState":"enabled"',
        '"bootTargetWanted":false',
        '--property=WantedBy --value "${LIFECYCLE_UNIT}"',
        '--property=RequiredBy --value "${LIFECYCLE_UNIT}"',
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


def validate_runtime_verifier(raw: bytes) -> None:
    text = decode_source(raw, "network namespace runtime verifier")
    require_fragments(text, "network namespace runtime verifier", (
        'fail "usage: $0 stopped | $0 started --validation-anchor"',
        'elif [[ $# == 2 && "$1" == "started" && "$2" == "--validation-anchor" ]]; then',
        '[[ "$(/usr/bin/id -u)" == "0" ]]',
        'require_installed_file "${MANAGER}" 755 "${EXPECTED_MANAGER_SHA256}"',
        'require_installed_file "${LIFECYCLE_UNIT}" 644 "${EXPECTED_SERVICE_SHA256}"',
        'mapfile -t namespaces < <(namespace_inventory)',
        '/usr/sbin/ip netns pids "${name}"',
        '/usr/sbin/ip -n "${name}" -o link show',
        '/usr/sbin/ip -n "${name}" route show table all',
        'namespace_identity /proc/1/ns/net',
        'require_unit_state coding-agent-network-namespaces.service active exited',
        'require_unit_state coding-agent-network-namespaces.service inactive dead',
        'systemctl_value coding-agent-network-namespaces.service WantedBy',
        'systemctl_value coding-agent-network-namespaces.service RequiredBy',
        'systemctl_value coding-agent-network-namespaces.service UpheldBy',
        'require_unit_state "${VALIDATION_ANCHOR}" active exited',
        'systemctl_value "${VALIDATION_ANCHOR}" Transient',
        'systemctl_value "${VALIDATION_ANCHOR}" Upholds',
        '"validationAnchor":"transient-upholds"',
        '"validationAnchorAbsent":true',
        '"egressConfigured":false',
    ))
    if (text.count('"serviceMutation":"none"') != 2
            or text.count('"liveProductionAcceptance":"pending"') != 2
            or text.count('"lifecycleUnitFileState":"enabled"') != 2
            or text.count('"bootTargetWanted":false') != 2):
        raise ContractError("network namespace runtime receipts lost their relationship/non-mutation/pending boundary")
    forbidden = (
        "systemctl start", "systemctl stop", "systemctl restart", "systemctl enable",
        "systemctl disable", "ip netns add", "ip netns delete", "ip link add",
        "ip route add", "iptables", "nft ", "mount ", "umount ", "rm ",
        "curl ", "wget ", "apt-get ", "sudo ", "eval ",
    )
    for fragment in forbidden:
        if fragment in text:
            raise ContractError("network namespace runtime verifier must remain read-only")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_RUNTIME_VERIFIER_SHA256:
        raise ContractError("network namespace runtime verifier SHA-256 differs")


def validate_runtime_cycle(raw: bytes) -> None:
    text = decode_source(raw, "network namespace runtime cycle")
    require_fragments(text, "network namespace runtime cycle", (
        f'EXPECTED_VERIFIER_SHA256="{EXPECTED_RUNTIME_VERIFIER_SHA256}"',
        '(( $# == 0 )) || fail "this bounded validation cycle accepts no arguments"',
        '[[ "$(/usr/bin/id -u)" == "0" ]]',
        'trap cleanup_on_exit EXIT',
        '/usr/bin/systemd-run \\\n  --quiet \\\n  --collect',
        '--unit="${ANCHOR}"',
        '--property="Description=Coding Agent network namespace validation anchor"',
        '--property=Type=oneshot',
        '--property=RemainAfterExit=yes',
        '--property=RuntimeMaxSec=30s',
        '--property="Upholds=${LIFECYCLE}"',
        '/bin/bash "${VERIFIER}" started --validation-anchor',
        '/usr/bin/systemctl stop -- "${ANCHOR}"\nwait_state "${LIFECYCLE}" inactive dead',
        'wait_state "${LIFECYCLE}" inactive dead',
        'wait_load_state "${ANCHOR}" not-found',
        '"anchorTransient":true',
        '"anchorRuntimeLimitSeconds":30',
        '"apiWorkerMutation":"none"',
        '"cleanupVerified":true',
        '"liveProductionAcceptance":"pending"',
    ))
    if text.count('/bin/bash "${VERIFIER}" stopped') != 2:
        raise ContractError("runtime cycle must verify both initial and final stopped states")
    if text.count('/bin/bash "${VERIFIER}" started --validation-anchor') != 1:
        raise ContractError("runtime cycle must verify exactly one admitted held state")
    forbidden = (
        "systemctl start", "systemctl enable", "systemctl restart", "systemctl disable",
        "ip netns add", "ip netns delete", "ip link add", "ip route add", "iptables",
        "nft ", "mount ", "umount ", "rm ", "curl ", "wget ", "apt-get ",
        "sudo ", "eval ", "coding-agent-api.service start", "coding-agent-worker.service start",
    )
    for fragment in forbidden:
        if fragment in text:
            raise ContractError("network namespace runtime cycle expanded beyond bounded lifecycle validation")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_RUNTIME_CYCLE_SHA256:
        raise ContractError("network namespace runtime cycle SHA-256 differs")

def validate_documentation(readme_raw: bytes, shell_lint_raw: bytes) -> None:
    readme = decode_source(readme_raw, "local systemd README")
    shell_lint = decode_source(shell_lint_raw, "shell quality gate")
    for entry in (
        '  "tools/ci/manage_local_network_namespaces.sh"\n',
        '  "tools/ci/install_local_network_namespace_lifecycle.sh"\n',
        '  "tools/ci/verify_local_network_namespace_runtime.sh"\n',
        '  "tools/ci/validate_local_network_namespace_runtime_cycle.sh"\n',
    ):
        if shell_lint.count(entry) != 1:
            raise ContractError("network namespace scripts must remain in the mandatory ShellCheck gate")
    runtime_command = "sudo bash tools/ci/validate_local_network_namespace_runtime_cycle.sh\n"
    if readme.count(runtime_command) != 1:
        raise ContractError("network namespace runtime verification command must remain documented exactly once")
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
                      runtime_verifier_raw: bytes, runtime_cycle_raw: bytes,
                      readme_raw: bytes, shell_lint_raw: bytes) -> None:
    validate_manager(manager_raw)
    validate_service(service_raw)
    validate_installer(installer_raw)
    validate_runtime_verifier(runtime_verifier_raw)
    validate_runtime_cycle(runtime_cycle_raw)
    validate_documentation(readme_raw, shell_lint_raw)


def validate_repository(root: Path) -> None:
    validate_contract(
        read_bounded_regular(root / MANAGER_RELATIVE, "network namespace manager"),
        read_bounded_regular(root / SERVICE_RELATIVE, "network namespace lifecycle unit"),
        read_bounded_regular(root / INSTALLER_RELATIVE, "network namespace lifecycle installer"),
        read_bounded_regular(root / RUNTIME_VERIFIER_RELATIVE, "network namespace runtime verifier"),
        read_bounded_regular(root / RUNTIME_CYCLE_RELATIVE, "network namespace runtime cycle"),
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
