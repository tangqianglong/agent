#!/usr/bin/env python3
"""Validate the bounded first-install SQL relay admission contract.

This source-only gate neither installs units nor changes systemd state. It proves that
the reviewed installer remains hash-bound, first-install-only, inert, and explicit
about the still-pending SQL/TLS/live-production acceptance boundary.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import stat
import sys
from pathlib import Path
from typing import Any, NoReturn, Sequence

INSTALLER_RELATIVE = Path("tools/ci/install_local_sql_relay_units.sh")
RENDERER_RELATIVE = Path("tools/ci/render_local_sql_relay_units.py")
POLICY_RELATIVE = Path("deploy/local-sql-relay-policy.json")
API_UNIT_RELATIVE = Path("deploy/local-systemd/coding-agent-api.service")
WORKER_UNIT_RELATIVE = Path("deploy/local-systemd/coding-agent-worker.service")
LIFECYCLE_UNIT_RELATIVE = Path("deploy/local-systemd/coding-agent-network-namespaces.service")
README_RELATIVE = Path("deploy/local-systemd/README.md")
SHELL_LINT_RELATIVE = Path("tools/ci/lint_shell_scripts.sh")
EXPECTED_INSTALLER_SHA256 = "06d13c6af30b34745178d648a0f244c68fde358ce5a504b2f6aeb3ee1ffc4b16"
MAX_SOURCE_BYTES = 131_072
TEST_COMMAND = "python -B -m unittest tools.ci.tests.test_local_sql_relay_install_contract -v"
INSTALL_COMMAND = (
    "sudo bash tools/ci/install_local_sql_relay_units.sh "
    "/absolute/root-owned/sql-relay-artifacts /absolute/root-owned/sql-relay-input.json "
    "<relay-input-sha256> <installed-topology-sha256> "
    "/absolute/root-owned/render_local_sql_relay_units.py"
)
BOUNDARY = "Installation does not start, stop, restart or enable any Agent or relay unit."
ROLLBACK_DOCUMENTATION = (
    "A failed process-level invocation rolls back the seven admitted hard links and two role-service drop-in directories created by that invocation",
    "The SQL-relay success receipt is synchronously written while the EXIT rollback trap and private staging identity links remain active",
    "HUP, INT and TERM are converted to a failing exit before private render staging is created and remain armed across the installation transaction",
    "Both cleanup paths disarm EXIT/HUP/INT/TERM before render or identity-bound rollback to prevent re-entry",
    "This SQL-relay installation process-level ordering cannot recover from SIGKILL, host power loss or a kernel crash",
    'SQL-relay receipt records `"rollbackOnFailure":true`',
)


class ContractError(ValueError):
    """The SQL relay installation source contract is incomplete or weakened."""


def fail(message: str) -> NoReturn:
    raise ContractError(message)


def read_bounded_regular(path: Path, label: str) -> bytes:
    try:
        info = path.lstat()
    except OSError as error:
        raise ContractError(f"Cannot inspect {label}") from error
    reparse = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    if (
        not stat.S_ISREG(info.st_mode)
        or stat.S_ISLNK(info.st_mode)
        or getattr(info, "st_file_attributes", 0) & reparse
        or info.st_size <= 0
        or info.st_size > MAX_SOURCE_BYTES
    ):
        fail(f"Unsafe {label} source")
    try:
        with path.open("rb") as stream:
            raw = stream.read(MAX_SOURCE_BYTES + 1)
    except OSError as error:
        raise ContractError(f"Cannot read {label}") from error
    if len(raw) != info.st_size:
        fail(f"{label} source drifted while reading")
    return raw


def source_text(raw: bytes, label: str) -> str:
    if raw.startswith(b"\xef\xbb\xbf") or not raw.endswith(b"\n") or b"\r" in raw or b"\x00" in raw:
        fail(f"{label} must be UTF-8 LF text without BOM, CR or NUL")
    try:
        return raw.decode("utf-8", errors="strict")
    except UnicodeError as error:
        raise ContractError(f"{label} is not strict UTF-8") from error


def constant(text: str, name: str, label: str) -> str:
    values = re.findall(rf'^readonly {re.escape(name)}="([^"\r\n]+)"$', text, re.MULTILINE)
    if len(values) != 1:
        fail(f"{label} {name} must be defined exactly once")
    return values[0]


def strict_json(raw: bytes, label: str) -> dict[str, Any]:
    text = source_text(raw, label)

    def reject_duplicates(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                fail(f"{label} contains duplicate JSON property {key}")
            result[key] = value
        return result

    try:
        value = json.loads(text, object_pairs_hook=reject_duplicates)
    except json.JSONDecodeError as error:
        raise ContractError(f"{label} is not strict JSON") from error
    if not isinstance(value, dict):
        fail(f"{label} root must be an object")
    return value


def validate_install_contract(
    installer_raw: bytes,
    renderer_raw: bytes,
    policy_raw: bytes,
    api_unit_raw: bytes,
    worker_unit_raw: bytes,
    lifecycle_unit_raw: bytes,
    readme_raw: bytes,
    shell_lint_raw: bytes,
) -> None:
    if hashlib.sha256(installer_raw).hexdigest() != EXPECTED_INSTALLER_SHA256:
        fail("SQL relay installer source differs from the reviewed SHA-256")
    installer = source_text(installer_raw, "SQL relay installer")
    renderer = source_text(renderer_raw, "SQL relay renderer")
    source_text(api_unit_raw, "API unit")
    source_text(worker_unit_raw, "Worker unit")
    source_text(lifecycle_unit_raw, "network namespace lifecycle unit")
    readme = source_text(readme_raw, "local systemd README")
    shell_lint = source_text(shell_lint_raw, "shell quality gate")
    policy = strict_json(policy_raw, "SQL relay policy")

    lifecycle = policy.get("lifecycle")
    if not isinstance(lifecycle, dict) or lifecycle.get("roleServiceRequiresSocket") is not True:
        fail("SQL relay policy must require each role service to pull in its socket")
    if lifecycle.get("automaticEnable") is not False or lifecycle.get("firstInstallState") != "disabled-inactive":
        fail("SQL relay policy first-install state differs from the reviewed inert contract")

    expected_constants = {
        "EXPECTED_RENDERER_SHA256": hashlib.sha256(renderer_raw).hexdigest(),
        "EXPECTED_API_UNIT_SHA256": hashlib.sha256(api_unit_raw).hexdigest(),
        "EXPECTED_WORKER_UNIT_SHA256": hashlib.sha256(worker_unit_raw).hexdigest(),
        "EXPECTED_NETWORK_LIFECYCLE_UNIT_SHA256": hashlib.sha256(lifecycle_unit_raw).hexdigest(),
        "UNIT_DIRECTORY": "/etc/systemd/system",
        "CONFIG_DIRECTORY": "/etc/coding-agent",
        "TOPOLOGY_CONFIG": "/etc/coding-agent/network-topology.json",
        "PROXY_MANIFEST_TARGET": "/etc/coding-agent/sql-relay-proxyd.sha256",
        "SOCKET_PROXYD": "/usr/lib/systemd/systemd-socket-proxyd",
        "MAX_INPUT_BYTES": "32768",
        "MAX_RENDER_RECEIPT_BYTES": "4096",
    }
    for name, expected in expected_constants.items():
        if constant(installer, name, "SQL relay installer") != expected:
            fail(f"SQL relay installer {name} drifted from the reviewed contract")

    required_fragments = (
        "#!/usr/bin/env bash\nset -Eeuo pipefail\nexport LC_ALL=C\n",
        'fail "usage: $0 RELAY_STAGING_DIRECTORY RELAY_INPUT RELAY_INPUT_SHA256 TOPOLOGY_SHA256 RENDERER"',
        '[[ "$(/usr/bin/id -u)" == "0" ]]',
        'require_safe_file "${relay_input}" "SQL relay input" 600',
        'require_exact_file "${TOPOLOGY_CONFIG}" 600 "${topology_sha256}" "installed network topology input"',
        'SQL relay staging directory must contain only the five reviewed artifacts',
        '/usr/bin/python3 -B "${renderer}"',
        '--topology "${TOPOLOGY_CONFIG}"',
        '--relay-input "${relay_input}"',
        'staged ${artifact_name} differs from the reviewed renderer output',
        '/usr/bin/sha256sum --check --strict --status -- "${staging}/sql-relay-proxyd.sha256"',
        ('unit_roots=("/etc/systemd/system.control" "/run/systemd/system.control" '
         '"/run/systemd/transient" "/run/systemd/generator.early" '
         '"/etc/systemd/system" "/etc/systemd/system.attached" '
         '"/run/systemd/system" "/run/systemd/system.attached" '
         '"/run/systemd/generator" "/usr/local/lib/systemd/system" '
         '"/usr/lib/systemd/system" "/run/systemd/generator.late")'),
        'SQL relay unit name is already known to systemd',
        'require_path_absent "${unit_root}/${role_dropin_name}" "pre-existing ${role} role service drop-in directory"',
        "Requires=coding-agent-api-sql-relay.socket",
        "After=coding-agent-api-sql-relay.socket",
        "Requires=coding-agent-worker-sql-relay.socket",
        "After=coding-agent-worker-sql-relay.socket",
        "daemon_reload_attempted=0",
        "install_committed=0",
        "cleanup_install() {",
        "create_tracked_exact_directory() {",
        "identity=\"$(/usr/bin/stat --format='%d:%i' -- \"${path}\")\"",
        "admit_hard_link() {",
        '[[ -f "${target}" && ! -L "${target}" && "${target}" -ef "${source}" ]]',
        "rollback_admitted_hard_link() {",
        '[[ ! -f "${target}" || -L "${target}" || ! "${target}" -ef "${source}" ]]',
        "rollback_created_directory() {",
        "[[ \"$(/usr/bin/stat --format='%d:%i' -- \"${path}\")\" != \"${identity}\" ]]",
        'for ((index=${#admitted_hard_link_targets[@]} - 1; index >= 0; index--)); do',
        'for ((index=${#created_directory_paths[@]} - 1; index >= 0; index--)); do',
        "if (( daemon_reload_attempted == 1 && rollback_failed == 0 )); then",
        "Local SQL relay installation failed closed with incomplete automatic rollback.",
        "  trap - EXIT HUP INT TERM",
        "trap cleanup_render_on_exit EXIT\ntrap 'exit 1' HUP INT TERM\nrender_directory=\"$(/usr/bin/mktemp",
        "trap cleanup_on_exit EXIT",
        'create_tracked_exact_directory "${api_dropin_directory}" 755 "API SQL relay dependency drop-in directory"',
        'create_tracked_exact_directory "${worker_dropin_directory}" 755 "Worker SQL relay dependency drop-in directory"',
        'admit_hard_link "${manifest_stage}" "${PROXY_MANIFEST_TARGET}" "SQL relay proxy manifest"',
        'for artifact_name in "${ARTIFACT_NAMES[@]:0:4}"; do',
        '"${api_dropin_directory}/50-sql-relay.conf"',
        '"${worker_dropin_directory}/50-sql-relay.conf"',
        'daemon_reload_attempted=1\n/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"',
        '/usr/bin/systemd-analyze --recursive-errors=yes verify',
        'require_unit_static "${unit_name}"',
        'require_unit_inactive "${unit_name}"',
        'require_dependency "coding-agent-api.service" Requires "coding-agent-api-sql-relay.socket"',
        'require_dependency "coding-agent-worker.service" Requires "coding-agent-worker-sql-relay.socket"',
        '"schema":"coding-agent-local-sql-relay-installation/v1"',
        '"unitFileState":"static","active":false,"startStopMutation":"none","rollbackOnFailure":true',
        '"sqlConnectivity":"unverified","sqlTlsIdentity":"application-contract-pending","liveProductionAcceptance":"pending"',
        "install_committed=1\ntrap - EXIT HUP INT TERM\ncleanup_install || true\ncleanup_render || true",
    )
    for fragment in required_fragments:
        if fragment not in installer:
            fail(f"SQL relay installer is missing reviewed fragment: {fragment}")

    if installer.count("admit_hard_link ") != 4:
        fail("SQL relay installer must retain four admission call sites for exactly seven hard-link targets")
    if installer.count('create_tracked_exact_directory "') != 2:
        fail("SQL relay installer must track exactly two invocation-created drop-in directories")
    if installer.count("/usr/bin/systemctl daemon-reload") != 2:
        fail("SQL relay installer must reload systemd on admission and after complete rollback")
    ordered = (
        "trap cleanup_render_on_exit EXIT\ntrap 'exit 1' HUP INT TERM",
        'render_directory="$(/usr/bin/mktemp',
        "trap cleanup_on_exit EXIT",
        'install_directory="$(/usr/bin/mktemp',
        'create_tracked_exact_directory "${api_dropin_directory}"',
        'admit_hard_link "${manifest_stage}" "${PROXY_MANIFEST_TARGET}"',
        '/usr/bin/cmp --silent -- "${PROXY_MANIFEST_TARGET}" "${staging}/sql-relay-proxyd.sha256"',
        "daemon_reload_attempted=1\n/usr/bin/systemctl daemon-reload",
        '/usr/bin/systemd-analyze --recursive-errors=yes verify',
        '/usr/bin/sha256sum --check --strict --status -- "${PROXY_MANIFEST_TARGET}"',
        'printf \'{"schema":"coding-agent-local-sql-relay-installation/v1"',
        "install_committed=1\ntrap - EXIT HUP INT TERM\ncleanup_install || true\ncleanup_render || true",
    )
    positions = [installer.index(fragment) for fragment in ordered]
    if positions != sorted(positions):
        fail("SQL relay installer transaction ordering drifted")
    if (installer.count("  trap - EXIT HUP INT TERM") != 2
            or installer.count("trap 'exit 1' HUP INT TERM") != 1
            or installer.count("install_committed=1\ntrap - EXIT HUP INT TERM") != 1):
        fail("SQL relay installer cancellation rollback must remain complete, single and non-reentrant")

    forbidden_fragments = (
        "/usr/bin/systemctl enable",
        "/usr/bin/systemctl start",
        "/usr/bin/systemctl stop",
        "/usr/bin/systemctl restart",
        "enable --now",
        "0.0.0.0:1433",
        "[::]:1433",
        "rm --recursive",
        "rm -rf",
        "cp --force",
    )
    for fragment in forbidden_fragments:
        if fragment in installer:
            fail(f"SQL relay installer contains forbidden side effect: {fragment}")

    lint_entry = '  "tools/ci/install_local_sql_relay_units.sh"\n'
    if shell_lint.count(lint_entry) != 1:
        fail("Shell quality gate must include the SQL relay installer exactly once")
    for required in (TEST_COMMAND, INSTALL_COMMAND, BOUNDARY):
        if readme.count(required) != 1:
            fail(f"SQL relay installation documentation must contain exactly one reviewed statement: {required}")
    normalized_readme = " ".join(readme.split())
    for required in ROLLBACK_DOCUMENTATION:
        if normalized_readme.count(required) != 1:
            fail(f"SQL relay installation documentation lost rollback boundary: {required}")
    if "static and inactive" not in readme:
        fail("SQL relay installation documentation must distinguish static/inactive from runtime acceptance")


def validate_repository(root: Path) -> dict[str, Any]:
    paths = {
        "installer": root / INSTALLER_RELATIVE,
        "renderer": root / RENDERER_RELATIVE,
        "policy": root / POLICY_RELATIVE,
        "api_unit": root / API_UNIT_RELATIVE,
        "worker_unit": root / WORKER_UNIT_RELATIVE,
        "lifecycle_unit": root / LIFECYCLE_UNIT_RELATIVE,
        "readme": root / README_RELATIVE,
        "shell_lint": root / SHELL_LINT_RELATIVE,
    }
    raw = {name: read_bounded_regular(path, name.replace("_", " ")) for name, path in paths.items()}
    validate_install_contract(
        raw["installer"], raw["renderer"], raw["policy"], raw["api_unit"],
        raw["worker_unit"], raw["lifecycle_unit"], raw["readme"], raw["shell_lint"],
    )
    return {
        "schema": "coding-agent-local-sql-relay-install-contract-validation/v1",
        "status": "passed",
        "installerSha256": hashlib.sha256(raw["installer"]).hexdigest(),
        "stagedArtifacts": 5,
        "roleDependencyDropIns": True,
        "firstInstallOnly": True,
        "unitFileState": "static",
        "mutation": "none",
        "rollbackOnFailure": True,
        "installed": False,
        "sqlConnectivity": "unverified",
        "sqlTlsIdentity": "application-contract-pending",
        "liveProductionAcceptance": "pending",
    }


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path(__file__).resolve().parents[2])
    args = parser.parse_args(argv)
    try:
        receipt = validate_repository(args.repository_root.resolve())
    except (ContractError, OSError) as error:
        print(f"Local SQL relay install contract validation failed: {error}", file=sys.stderr)
        return 1
    print(json.dumps(receipt, separators=(",", ":"), sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
