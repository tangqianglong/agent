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
TOPOLOGY_MANAGER_RELATIVE = Path("tools/ci/manage_local_network_topology.py")
SERVICE_RELATIVE = Path("deploy/local-systemd/coding-agent-network-namespaces.service")
INSTALLER_RELATIVE = Path("tools/ci/install_local_network_namespace_lifecycle.sh")
RUNTIME_VERIFIER_RELATIVE = Path("tools/ci/verify_local_network_namespace_runtime.sh")
TRAFFIC_VALIDATOR_RELATIVE = Path("tools/ci/validate_local_network_topology_traffic.py")
RUNTIME_CYCLE_RELATIVE = Path("tools/ci/validate_local_network_namespace_runtime_cycle.sh")
README_RELATIVE = Path("deploy/local-systemd/README.md")
SHELL_LINT_RELATIVE = Path("tools/ci/lint_shell_scripts.sh")
EXPECTED_MANAGER_SHA256 = "69a1a138c0cb8efe50d186bda000b60d69c12ca822fd3f22761932a850efaaf7"
EXPECTED_TOPOLOGY_MANAGER_SHA256 = "d10f35d155dfe14c4cc056774cc64572962959f4086afb6c2ab3b707229b0d37"
EXPECTED_SERVICE_SHA256 = "e5c176dcd3eae8cff905cefe01d961a2836254aab382fadbdb211b515343737b"
EXPECTED_INSTALLER_SHA256 = "239627dc4be12499da9049cffff8a536d32bc8c7fcb67873a5a50cbc87ef2776"
EXPECTED_RUNTIME_VERIFIER_SHA256 = "c7595b735aa5e70cb5ce6a563bfda72f70d0a0f08ba4ef47664f8d8aec1bd366"
EXPECTED_TRAFFIC_VALIDATOR_SHA256 = "855517fa2ca8e29267171496eb82713115305c513b36e35d886db3228e1142b3"
EXPECTED_RUNTIME_CYCLE_SHA256 = "96e5e13779856312815a641859ff68a3fcec8ff01b9cf03968148b86a5946616"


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
        'readonly TOPOLOGY_MANAGER="/usr/local/libexec/coding-agent/network-topology"',
        'readonly TOPOLOGY_CONFIG="/etc/coding-agent/network-topology.json"',
        'readonly TOPOLOGY_STATE="${TOPOLOGY_STATE_ROOT}/state.json"',
        f'readonly EXPECTED_TOPOLOGY_MANAGER_SHA256="{EXPECTED_TOPOLOGY_MANAGER_SHA256}"',
        '[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for network namespace lifecycle"',
        'resolved="$(/usr/bin/readlink --canonicalize-existing -- "${path}")"',
        '[[ -f "${resolved}" && ! -L "${resolved}" && -x "${resolved}" ]]',
        'output="$(/usr/bin/python3 -B "${TOPOLOGY_MANAGER}" "${action}")"',
        '/usr/bin/sha256sum --check --strict --status -- "${INPUT_MANIFEST}"',
        '    "${TOPOLOGY_CONFIG}"',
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
        '  run_topology verify-absent\n  if [[ ! -e "${NETNS_ROOT}"',
        '  run_topology apply\n  run_topology verify',
        "  trap '' HUP INT TERM",
        '"rollbackOnFailure":true',
        '      run_topology verify\n      run_topology remove\n    else\n      run_topology verify-absent',
        'start) start_namespaces ;;',
        'stop) stop_namespaces ;;',
    ))
    start_apply = text.index("  run_topology apply")
    start_verify = text.index("  run_topology verify", start_apply)
    start_receipt = text.index(
        'printf \'{"schema":"coding-agent-local-network-namespace-lifecycle/v1",'
        '"status":"started-isolated-filtered"',
        start_verify,
    )
    if (text.count("  trap cleanup_created_on_exit EXIT") != 1
            or text.count("  trap 'exit 1' HUP INT TERM") != 1
            or text.count("  trap '' HUP INT TERM") != 1
            or text.count("  trap - EXIT HUP INT TERM") != 2):
        raise ContractError("network namespace cancellation signal inventory differs")
    exit_trap = text.index("  trap cleanup_created_on_exit EXIT")
    signal_trap = text.index("  trap 'exit 1' HUP INT TERM", exit_trap)
    commit_barrier = text.index("  trap '' HUP INT TERM", start_verify)
    cleanup_disarm = text.index("  trap - EXIT HUP INT TERM")
    start_cleanup_disable = text.index("  trap - EXIT HUP INT TERM", start_receipt)
    if not cleanup_disarm < exit_trap < signal_trap < start_apply < start_verify < commit_barrier < start_receipt < start_cleanup_disable:
        raise ContractError("network namespace signal cleanup or start receipt ordering differs")
    if (text.count('"networkPolicyConfigured":true') != 1
            or text.count('"networkPolicyConfigured":false') != 1
            or text.count('"relayConfigured":false') != 2
            or text.count('"egressConfigured":false') != 2
            or text.count('"rollbackOnFailure":true') != 1
            or text.count('"liveProductionAcceptance":"pending"') != 2):
        raise ContractError("network namespace manager receipts lost their fail-closed/pending boundary")
    forbidden_patterns = (
        r'(?m)^[ \t]*/usr/sbin/ip(?: -n "[^"\n]+")? (?:link (?:add|delete)|(?:address|addr|route) (?:add|delete|replace))\b',
        r'(?m)^[ \t]*/usr/sbin/nft[ \t]+(?:add|delete|insert|replace|flush)\b',
        r'(?m)^[^#\n]*run_topology[ \t]+(?:apply|verify|verify-absent|remove)[ \t]*(?:\|\||;)[ \t]*(?:true|:)(?:[ \t]|$)',
    )
    if any(re.search(pattern, text) for pattern in forbidden_patterns):
        raise ContractError("network namespace manager bypasses the hash-pinned topology helper")
    forbidden = (
        " bridge ", "iptables", "masquerade", "sysctl", "systemctl", "curl ",
        "wget ", "sudo ", "eval ", "rm -rf", "unshare ", "nsenter ",
        "PrivateNetwork", "enable --now", "restart ",
    )
    lowered = text.lower()
    for fragment in forbidden:
        if fragment.lower() in lowered:
            raise ContractError("network namespace manager expanded beyond the reviewed lifecycle")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_MANAGER_SHA256:
        raise ContractError("network namespace manager SHA-256 differs")


def validate_topology_manager(raw: bytes) -> None:
    text = decode_source(raw, "network topology manager")
    require_fragments(text, "network topology manager", (
        'STATE_DIRECTORY = Path("/run/coding-agent-network-topology")',
        'parser.add_argument("action", choices=("apply", "verify", "verify-absent", "remove"))',
        'failures = _rollback(runner, list(config.roles))',
        'STATE_PATH.unlink()\n    os.rmdir(STATE_DIRECTORY)\n    verify_absent_topology(runner, config, config_sha256)',
        '"networkPolicyConfigured": action in ("apply", "verify")',
        '"relayConfigured": False',
        '"egressConfigured": False',
        '"liveProductionAcceptance": "pending"',
    ))
    for forbidden in ("shell=True", "os.system(", "subprocess.Popen("):
        if forbidden in text:
            raise ContractError("network topology manager contains an unreviewed command path")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_TOPOLOGY_MANAGER_SHA256:
        raise ContractError("network topology manager SHA-256 differs")


def validate_installer(raw: bytes) -> None:
    text = decode_source(raw, "network namespace lifecycle installer")
    require_fragments(text, "network namespace lifecycle installer", (
        f'EXPECTED_MANAGER_SHA256="{EXPECTED_MANAGER_SHA256}"',
        f'EXPECTED_TOPOLOGY_MANAGER_SHA256="{EXPECTED_TOPOLOGY_MANAGER_SHA256}"',
        f'EXPECTED_SERVICE_SHA256="{EXPECTED_SERVICE_SHA256}"',
        'readonly MANAGER_TARGET="/usr/local/libexec/coding-agent/network-namespaces"',
        'readonly TOPOLOGY_MANAGER_TARGET="/usr/local/libexec/coding-agent/network-topology"',
        'readonly INPUT_MANIFEST="/etc/coding-agent/network-namespace-inputs.sha256"',
        'readonly TOPOLOGY_CONFIG_TARGET="/etc/coding-agent/network-topology.json"',
        'if (( $# != 7 )); then',
        'TOPOLOGY_CONFIG_SHA256"',
        '[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for first-install network namespace lifecycle admission"',
        'resolved="$(/usr/bin/readlink --canonicalize-existing -- "${path}")"',
        '[[ -f "${resolved}" && ! -L "${resolved}" && -x "${resolved}" ]]',
        '(( ${#asset_entries[@]} == 3 ))',
        'topology_manager_source="${asset_staging}/network-topology"',
        '(( ${#config_entries[@]} == 3 ))',
        'topology_config_source="${config_staging}/network-topology.json"',
        'require_path_absent "${EXEC_DIRECTORY}" "network namespace executable directory"',
        'require_path_absent "${TOPOLOGY_CONFIG_TARGET}" "network topology input target"',
        'daemon_reload_attempted=0\ninstall_committed=0',
        'cleanup_staging() {',
        'create_tracked_exact_directory() {',
        'created_directory_identities+=("")',
        'identity="$(/usr/bin/stat --format=\'%d:%i\' -- "${path}")"',
        'admit_hard_link() {',
        '[[ -f "${target}" && ! -L "${target}" && "${target}" -ef "${source}" ]]',
        'admit_symbolic_link() {',
        'identity="$(/usr/bin/stat --format=\'%d:%i\' -- "${target}")"',
        '[[ "$(/usr/bin/readlink -- "${target}")" == "${expected_target}" ]]',
        'rollback_admitted_hard_link() {',
        '[[ ! -f "${target}" || -L "${target}" || ! "${target}" -ef "${source}" ]]',
        'rollback_admitted_symbolic_link() {',
        '[[ "$(/usr/bin/readlink -- "${target}")" != "${expected_target}" ]]',
        'rollback_created_directory() {',
        '[[ "$(/usr/bin/stat --format=\'%d:%i\' -- "${path}")" != "${identity}" ]]',
        'if (( daemon_reload_attempted == 1 && rollback_failed == 0 )); then',
        'Local network namespace lifecycle installation failed closed with incomplete automatic rollback.',
        '  trap - EXIT HUP INT TERM',
        "trap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM",
        'create_tracked_exact_directory "${EXEC_PARENT}" 755 "local libexec root"',
        'create_tracked_exact_directory "${worker_requires}" 755 "Worker requirement directory"',
        'service_stage="$(/usr/bin/mktemp "${UNIT_DIRECTORY}/.coding-agent-netns-unit.XXXXXX")"',
        'topology_manager_stage="$(/usr/bin/mktemp "${EXEC_DIRECTORY}/.network-topology.XXXXXX")"',
        'topology_config_stage="$(/usr/bin/mktemp "${CONFIG_ROOT}/.network-topology.XXXXXX")"',
        '/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${topology_manager_source}" "${topology_manager_stage}"',
        '/usr/bin/install --owner=root --group=root --mode=0600 --no-target-directory -- "${topology_config_source}" "${topology_config_stage}"',
        '${topology_config_sha256}" "${TOPOLOGY_CONFIG_TARGET}" > "${manifest_stage}"',
        'admit_hard_link "${service_stage}" "${service_target}" "lifecycle unit"',
        'admit_hard_link "${manager_stage}" "${MANAGER_TARGET}" "namespace manager"',
        'admit_hard_link "${topology_manager_stage}" "${TOPOLOGY_MANAGER_TARGET}" "topology manager"',
        'admit_hard_link "${topology_config_stage}" "${TOPOLOGY_CONFIG_TARGET}" "network topology input"',
        'admit_hard_link "${manifest_stage}" "${INPUT_MANIFEST}" "input manifest"',
        'admit_symbolic_link "../${LIFECYCLE_UNIT}" "${api_requirement}" "API lifecycle requirement"',
        'admit_symbolic_link "../${LIFECYCLE_UNIT}" "${worker_requirement}" "Worker lifecycle requirement"',
        'require_exact_file "${TOPOLOGY_MANAGER_TARGET}" 644 "${EXPECTED_TOPOLOGY_MANAGER_SHA256}" "installed topology manager"',
        'require_exact_file "${TOPOLOGY_CONFIG_TARGET}" 600 "${topology_config_sha256}" "installed network topology input"',
        '/usr/bin/sha256sum --check --strict --status -- "${INPUT_MANIFEST}"',
        'daemon_reload_attempted=1\n/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"',
        '/usr/bin/systemd-analyze verify "${service_target}"',
        'require_dependency "coding-agent-api.service" Requires "${LIFECYCLE_UNIT}"',
        'require_dependency "coding-agent-worker.service" Requires "${LIFECYCLE_UNIT}"',
        'require_dependency "coding-agent-api.service" After "${LIFECYCLE_UNIT}"',
        'require_dependency "coding-agent-worker.service" After "${LIFECYCLE_UNIT}"',
        '"topologyManagerSha256":"%s"',
        '"topologyConfigSha256":"%s"',
        '"unitFileState":"enabled"',
        '"bootTargetWanted":false',
        '--property=WantedBy --value "${LIFECYCLE_UNIT}"',
        '--property=RequiredBy --value "${LIFECYCLE_UNIT}"',
        '"namespaceMutation":"none"',
        '"networkPolicyConfigured":false',
        '"egressConfigured":false',
        '"rollbackOnFailure":true',
        '"liveProductionAcceptance":"pending"',
        'install_committed=1\ntrap - EXIT HUP INT TERM\ncleanup_staging',
    ))
    if text.count('require_unit_inert "coding-agent-api.service"') != 2:
        raise ContractError("network namespace installer lost API pre/post inert checks")
    if text.count('require_unit_inert "coding-agent-worker.service"') != 2:
        raise ContractError("network namespace installer lost Worker pre/post inert checks")
    if text.count('admit_hard_link "') != 9:
        raise ContractError("network namespace installer must admit exactly nine hard-link targets")
    if text.count('admit_symbolic_link "') != 2:
        raise ContractError("network namespace installer must admit exactly two dependency symlinks")
    if text.count('/usr/bin/systemctl daemon-reload') != 2:
        raise ContractError("network namespace installer must reload systemd on admission and complete rollback")
    ordered = (
        "trap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM",
        'create_tracked_exact_directory "${EXEC_PARENT}"',
        'service_stage="$(/usr/bin/mktemp',
        'admit_hard_link "${service_stage}" "${service_target}" "lifecycle unit"',
        'require_exact_file "${service_target}" 644 "${EXPECTED_SERVICE_SHA256}" "installed lifecycle unit"',
        'daemon_reload_attempted=1\n/usr/bin/systemctl daemon-reload',
        'printf \'{"schema":"coding-agent-local-network-namespace-installation/v1"',
        'install_committed=1\ntrap - EXIT HUP INT TERM\ncleanup_staging',
    )
    positions = [text.index(fragment) for fragment in ordered]
    if positions != sorted(positions):
        raise ContractError("network namespace installer transaction ordering drifted")
    if (text.count('  trap - EXIT HUP INT TERM') != 1
            or text.count("trap 'exit 1' HUP INT TERM") != 1
            or text.count('install_committed=1\ntrap - EXIT HUP INT TERM') != 1):
        raise ContractError("network namespace installer cancellation rollback must remain single and non-reentrant")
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
        f'readonly EXPECTED_MANAGER_SHA256="{EXPECTED_MANAGER_SHA256}"',
        f'readonly EXPECTED_TOPOLOGY_MANAGER_SHA256="{EXPECTED_TOPOLOGY_MANAGER_SHA256}"',
        'readonly TOPOLOGY_CONFIG="/etc/coding-agent/network-topology.json"',
        'require_installed_file "${MANAGER}" 755 "${EXPECTED_MANAGER_SHA256}" "network namespace manager"',
        'require_installed_file "${TOPOLOGY_MANAGER}" 644 "${EXPECTED_TOPOLOGY_MANAGER_SHA256}" "network topology manager"',
        'require_input_manifest\nrequire_installed_file "${TOPOLOGY_CONFIG}" 600',
        '    "${TOPOLOGY_CONFIG}"',
        '(( ${#lines[@]} == ${#expected_paths[@]} ))',
        '/usr/bin/sha256sum --check --strict --status -- "${INPUT_MANIFEST}"',
        'require_installed_file "${TOPOLOGY_CONFIG}" 600 "$(sha256_file "${TOPOLOGY_CONFIG}")" "network topology input"',
        'require_installed_file "${LIFECYCLE_UNIT}" 644 "${EXPECTED_SERVICE_SHA256}" "network namespace lifecycle unit"',
        'output="$(/usr/bin/python3 -B "${TOPOLOGY_MANAGER}" "${action}")"',
        '    verify)\n      expected="{\\"action\\":\\"verify\\"',
        '    verify-absent)\n      expected="{\\"action\\":\\"verify-absent\\"',
        'mapfile -t namespaces < <(namespace_inventory)',
        '/usr/sbin/ip netns pids "${name}"',
        'namespace_identity /proc/1/ns/net',
        'require_unit_state coding-agent-network-namespaces.service active exited',
        'require_unit_state coding-agent-network-namespaces.service inactive dead',
        'systemctl_value coding-agent-network-namespaces.service WantedBy',
        'systemctl_value coding-agent-network-namespaces.service RequiredBy',
        'found_api_sql_relay_required_by=0',
        'found_worker_sql_relay_required_by=0',
        'coding-agent-api-sql-relay.socket) ((found_api_sql_relay_required_by += 1)) ;;',
        'coding-agent-worker-sql-relay.socket) ((found_worker_sql_relay_required_by += 1)) ;;',
        'if [[ ${#required_by_units[@]} == 2',
        '${found_api_sql_relay_required_by} == 0',
        '${found_worker_sql_relay_required_by} == 0',
        'elif [[ ${#required_by_units[@]} == 4',
        '${found_api_sql_relay_required_by} == 1',
        '${found_worker_sql_relay_required_by} == 1',
        'fail "lifecycle RequiredBy relationships differ from the admitted pre-relay or relay-bound sets"',
        'systemctl_value coding-agent-network-namespaces.service UpheldBy',
        'require_unit_state "${VALIDATION_ANCHOR}" active exited',
        'systemctl_value "${VALIDATION_ANCHOR}" Transient',
        'systemctl_value "${VALIDATION_ANCHOR}" Upholds',
        '  run_topology_verification verify\n  printf',
        '  run_topology_verification verify-absent\n  printf',
        '"validationAnchor":"transient-upholds"',
        '"validationAnchorAbsent":true',
    ))
    if (text.count('coding-agent-api-sql-relay.socket) ((found_api_sql_relay_required_by += 1)) ;;') != 1
            or text.count('coding-agent-worker-sql-relay.socket) ((found_worker_sql_relay_required_by += 1)) ;;') != 1
            or text.count('*) fail "lifecycle unit has an unreviewed RequiredBy relationship" ;;') != 1
            or text.count('[[ ${#required_by_units[@]} == 2') != 1
            or text.count('elif [[ ${#required_by_units[@]} == 4') != 1):
        raise ContractError("network namespace runtime verifier lost its exact RequiredBy phase sets")
    if (text.count('"serviceMutation":"none"') != 2
            or text.count('"liveProductionAcceptance":"pending"') != 2
            or text.count('"lifecycleUnitFileState":"enabled"') != 2
            or text.count('"bootTargetWanted":false') != 2
            or text.count('"relayConfigured":false') != 2
            or text.count('"egressConfigured":false') != 2
            or text.count('"networkPolicyConfigured":true') != 1
            or text.count('"networkPolicyConfigured":false') != 1):
        raise ContractError("network namespace runtime receipts lost their topology/non-mutation/pending boundary")
    forbidden = (
        "systemctl start", "systemctl stop", "systemctl restart", "systemctl enable",
        "systemctl disable", "ip netns add", "ip netns delete", "ip link add",
        "ip route add", "iptables", "mount ", "umount ", "rm ",
        "curl ", "wget ", "apt-get ", "sudo ", "eval ",
        'run_topology_verification apply', 'run_topology_verification remove',
    )
    for fragment in forbidden:
        if fragment in text:
            raise ContractError("network namespace runtime verifier must remain read-only")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_RUNTIME_VERIFIER_SHA256:
        raise ContractError("network namespace runtime verifier SHA-256 differs")


def validate_traffic_validator(raw: bytes) -> None:
    text = decode_source(raw, "network topology traffic validator")
    require_fragments(text, "network topology traffic validator", (
        'CONFIG_PATH = Path("/etc/coding-agent/network-topology.json")',
        'IP_BINARY = Path("/usr/sbin/ip")',
        'PYTHON_BINARY = Path("/usr/bin/python3")',
        'EXPECTED_POLICY_SHA256 = "64d1116215d1ae89c7f30bf32c79f2db49e040a92a05e463bac1fe7b169821a6"',
        'flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)',
        'not stat.S_ISREG(metadata.st_mode) or metadata.st_uid != 0 or metadata.st_gid != 0',
        'stat.S_IMODE(metadata.st_mode) != 0o600 or metadata.st_nlink != 1',
        'TrafficCase("api-egress-sql-allowed", "host", "api", "api-host", 1433, "allowed")',
        'TrafficCase("api-egress-model-denied", "host", "api", "api-host", 3128, "firewall-drop")',
        'TrafficCase("worker-egress-model-allowed", "host", "worker", "worker-host", 3128, "allowed")',
        'TrafficCase("worker-egress-public-denied", "host", "worker", "worker-host", 8080, "firewall-drop")',
        'TrafficCase("api-public-ingress-allowed", "api", "host", "api-namespace", 8080, "allowed")',
        'TrafficCase("api-unreviewed-ingress-denied", "api", "host", "api-namespace", 9999, "firewall-drop")',
        'TrafficCase("worker-management-ingress-allowed", "worker", "host", "worker-namespace", 8081, "allowed")',
        'TrafficCase("worker-public-ingress-denied", "worker", "host", "worker-namespace", 8080, "firewall-drop")',
        'TrafficCase("api-to-worker-denied", "worker", "api", "worker-namespace", 8081, "no-route")',
        'TrafficCase("worker-direct-egress-denied", None, "worker", "documentation-test-net", 443, "no-route")',
        'return [str(IP_BINARY), "netns", "exec", f"agent-{context}", *command]',
        'if error.errno in (errno.ENETUNREACH, errno.EHOSTUNREACH):',
        '"defaultRoutePresent": False',
        '"interRoleTrafficAllowed": False',
        '"directExternalEgressAllowed": False',
        '"relayConfigured": False',
        '"apiWorkerMutation": "none"',
        '"liveProductionAcceptance": "pending"',
    ))
    if text.count("TrafficCase(") != 10:
        raise ContractError("traffic validator case inventory differs")
    forbidden = (
        "shell=True", "os.system(", "subprocess.call(",
        '[str(IP_BINARY), "route"', '[str(IP_BINARY), "link"',
        '[str(IP_BINARY), "netns", "add"', '[str(IP_BINARY), "netns", "delete"',
    )
    for fragment in forbidden:
        if fragment in text:
            raise ContractError("traffic validator expanded beyond bounded probes")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_TRAFFIC_VALIDATOR_SHA256:
        raise ContractError("network topology traffic validator SHA-256 differs")


def validate_runtime_cycle(raw: bytes) -> None:
    text = decode_source(raw, "network namespace runtime cycle")
    require_fragments(text, "network namespace runtime cycle", (
        f'EXPECTED_VERIFIER_SHA256="{EXPECTED_RUNTIME_VERIFIER_SHA256}"',
        f'EXPECTED_TRAFFIC_VALIDATOR_SHA256="{EXPECTED_TRAFFIC_VALIDATOR_SHA256}"',
        '(( $# == 0 )) || fail "this bounded validation cycle accepts no arguments"',
        '[[ "$(/usr/bin/id -u)" == "0" ]]',
        'SCRIPT_PATH="$(/usr/bin/readlink -e -- "${BASH_SOURCE[0]}")" || fail "cannot resolve validation cycle path"\nreadonly SCRIPT_PATH',
        'SCRIPT_DIRECTORY="$(/usr/bin/dirname -- "${SCRIPT_PATH}")" || fail "cannot resolve validation cycle directory"\nreadonly SCRIPT_DIRECTORY',
        'readonly TRAFFIC_VALIDATOR="${SCRIPT_DIRECTORY}/validate_local_network_topology_traffic.py"',
        'require_verifier_source\nrequire_traffic_validator_source\n[[',
        '  trap - EXIT HUP INT TERM',
        "trap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM",
        '/usr/bin/systemd-run \\\n  --quiet \\\n  --collect',
        '--unit="${ANCHOR}"',
        '--property="Description=Coding Agent network namespace validation anchor"',
        '--property=Type=oneshot',
        '--property=RemainAfterExit=yes',
        '--property=RuntimeMaxSec=30s',
        '--property="Upholds=${LIFECYCLE}"',
        '/bin/bash "${VERIFIER}" started --validation-anchor',
        '/usr/bin/python3 -B "${TRAFFIC_VALIDATOR}"',
        '/usr/bin/systemctl stop -- "${ANCHOR}"\nwait_state "${LIFECYCLE}" inactive dead',
        'wait_state "${LIFECYCLE}" inactive dead',
        'wait_load_state "${ANCHOR}" not-found',
        '"anchorTransient":true',
        '"anchorRuntimeLimitSeconds":30',
        '"trafficValidation":"passed"',
        '"trafficCases":10',
        '"allowedTrafficCases":4',
        '"deniedTrafficCases":6',
        '"apiWorkerMutation":"none"',
        '"cleanupVerified":true',
        '"rollbackOnFailure":true',
        '"liveProductionAcceptance":"pending"',
    ))
    cleanup_disarm = text.index('  trap - EXIT HUP INT TERM')
    exit_trap = text.index('trap cleanup_on_exit EXIT')
    signal_trap = text.index("trap 'exit 1' HUP INT TERM")
    receipt = text.index('"schema":"coding-agent-local-network-namespace-runtime-cycle/v1"')
    rollback_receipt = text.index('"rollbackOnFailure":true', receipt)
    final_disarm = text.index('\ntrap - EXIT HUP INT TERM\n', rollback_receipt)
    if not cleanup_disarm < exit_trap < signal_trap < receipt < rollback_receipt < final_disarm:
        raise ContractError("runtime cycle cleanup escaped cancellation or receipt ordering")
    if (text.count('  trap - EXIT HUP INT TERM') != 1
            or text.count("trap 'exit 1' HUP INT TERM") != 1
            or text.count('"rollbackOnFailure":true') != 1
            or text.count('\ntrap - EXIT HUP INT TERM\n') != 1):
        raise ContractError("runtime cycle cancellation cleanup must remain single and non-reentrant")
    if text.count('  for _ in {1..100}; do') != 2:
        raise ContractError("runtime cycle polling loops must remain bounded and ShellCheck-clean")
    if text.count('/bin/bash "${VERIFIER}" stopped') != 2:
        raise ContractError("runtime cycle must verify both initial and final stopped states")
    if text.count('/bin/bash "${VERIFIER}" started --validation-anchor') != 1:
        raise ContractError("runtime cycle must verify exactly one admitted held state")
    if text.count('/usr/bin/python3 -B "${TRAFFIC_VALIDATOR}"') != 1:
        raise ContractError("runtime cycle must execute exactly one hash-pinned traffic validation")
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
               "<api-resolv-sha256> <api-hosts-sha256> <worker-resolv-sha256> <worker-hosts-sha256> "
               "<topology-config-sha256>\n")
    if readme.count(command) != 1:
        raise ContractError("network namespace first-install command must remain documented exactly once")
    normalized = re.sub(r"[ \t\n]+", " ", readme)
    for statement in (
        "installs an inert namespace lifecycle and exact Requires dependencies without enabling or starting any service",
        "creates isolated namespaces plus exactly two reviewed filtered role links with no default route",
        "runtime-start receipt is synchronously written while failure cleanup remains armed",
        "a stdout publication failure removes the topology and both invocation-created namespaces before systemd observes start failure",
        'runtime-start receipt records `"rollbackOnFailure":true`',
        "This runtime process-level cleanup cannot recover from SIGKILL, host power loss or a kernel crash",
        "failed process-level invocation rolls back only hard links, dependency symlinks and directories created by that invocation",
        "The success receipt is synchronously written while the EXIT rollback trap and private staging identity links remain active",
        "stdout publication failure therefore enters the same rollback path",
        "HUP, INT and TERM are converted to a failing exit while lifecycle rollback remains armed",
        "Cleanup disarms EXIT/HUP/INT/TERM before lifecycle identity-bound rollback to prevent re-entry",
        "This network-namespace installation process-level ordering cannot recover from SIGKILL, host power loss or a kernel crash",
        'network-namespace receipt records `"rollbackOnFailure":true`',
        "executes ten synthetic TCP probes across the admitted host-peer and no-route boundaries",
        "HUP, INT and TERM are converted to a failing exit while EXIT cleanup remains armed",
        "The success receipt is synchronously written while the runtime-cycle cleanup trap remains active",
        'that receipt records `"rollbackOnFailure":true`',
        "This runtime-cycle process-level cleanup cannot recover from SIGKILL, host power loss or a kernel crash",
        "does not configure relays, NAT, default routes, SQL/model connectivity or production readiness",
    ):
        if normalized.count(statement) != 1:
            raise ContractError("README lost the namespace lifecycle/runtime boundary")


def validate_contract(manager_raw: bytes, topology_manager_raw: bytes,
                      service_raw: bytes, installer_raw: bytes,
                      runtime_verifier_raw: bytes, traffic_validator_raw: bytes,
                      runtime_cycle_raw: bytes, readme_raw: bytes,
                      shell_lint_raw: bytes) -> None:
    validate_manager(manager_raw)
    validate_topology_manager(topology_manager_raw)
    validate_service(service_raw)
    validate_installer(installer_raw)
    validate_runtime_verifier(runtime_verifier_raw)
    validate_traffic_validator(traffic_validator_raw)
    validate_runtime_cycle(runtime_cycle_raw)
    validate_documentation(readme_raw, shell_lint_raw)


def validate_repository(root: Path) -> None:
    validate_contract(
        read_bounded_regular(root / MANAGER_RELATIVE, "network namespace manager"),
        read_bounded_regular(root / TOPOLOGY_MANAGER_RELATIVE, "network topology manager"),
        read_bounded_regular(root / SERVICE_RELATIVE, "network namespace lifecycle unit"),
        read_bounded_regular(root / INSTALLER_RELATIVE, "network namespace lifecycle installer"),
        read_bounded_regular(root / RUNTIME_VERIFIER_RELATIVE, "network namespace runtime verifier"),
        read_bounded_regular(root / TRAFFIC_VALIDATOR_RELATIVE, "network topology traffic validator"),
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
