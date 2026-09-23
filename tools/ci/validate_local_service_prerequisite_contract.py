#!/usr/bin/env python3
"""Validate first-install local service identities and directory prerequisites.

This is a source-only gate. It does not create users or directories, mutate systemd,
read credentials, create network namespaces, or claim local runtime acceptance.
"""
from __future__ import annotations

import argparse
import hashlib
import re
import stat
import sys
from pathlib import Path
from typing import NoReturn

INSTALLER_RELATIVE = Path("tools/ci/install_local_service_prerequisites.sh")
API_UNIT_RELATIVE = Path("deploy/local-systemd/coding-agent-api.service")
WORKER_UNIT_RELATIVE = Path("deploy/local-systemd/coding-agent-worker.service")
README_RELATIVE = Path("deploy/local-systemd/README.md")
SHELL_LINT_RELATIVE = Path("tools/ci/lint_shell_scripts.sh")
EXPECTED_INSTALLER_SHA256 = "da59a7ec5a3a89bad1769e42946ce9634a0bf062ed24744a3740d7e8c810a2a1"
MAX_SOURCE_BYTES = 48_000


class ContractError(ValueError):
    """The reviewed local prerequisite contract is incomplete or weaker than required."""


def fail(message: str) -> NoReturn:
    raise ContractError(message)


def read_bounded_regular(path: Path, label: str) -> bytes:
    info = path.lstat()
    if (not stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode)
            or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or info.st_size <= 0 or info.st_size > MAX_SOURCE_BYTES):
        fail(f"Unsafe {label} source")
    with path.open("rb") as stream:
        raw = stream.read(MAX_SOURCE_BYTES + 1)
    if len(raw) != info.st_size:
        fail(f"{label} source drifted while reading")
    return raw


def source_text(raw: bytes, label: str) -> str:
    if raw.startswith(b"\xef\xbb\xbf") or not raw.endswith(b"\n") or b"\r" in raw or b"\x00" in raw:
        fail(f"{label} must be UTF-8 LF text without BOM or NUL")
    try:
        return raw.decode("utf-8", errors="strict")
    except UnicodeError as error:
        raise ContractError(f"{label} is not strict UTF-8") from error


def constant(text: str, name: str, label: str) -> str:
    values = re.findall(rf'^readonly {re.escape(name)}="([^"\r\n]+)"$', text, re.MULTILINE)
    if len(values) != 1:
        fail(f"{label} {name} must be defined exactly once")
    return values[0]


def validate_prerequisite_contract(
    installer_raw: bytes,
    api_unit_raw: bytes,
    worker_unit_raw: bytes,
    readme_raw: bytes,
    shell_lint_raw: bytes,
) -> None:
    installer = source_text(installer_raw, "prerequisite installer")
    readme = source_text(readme_raw, "local systemd README")
    shell_lint = source_text(shell_lint_raw, "shell quality gate")

    if constant(installer, "EXPECTED_API_UNIT_SHA256", "prerequisite installer") != hashlib.sha256(api_unit_raw).hexdigest():
        fail("Prerequisite installer no longer binds the current API unit")
    if constant(installer, "EXPECTED_WORKER_UNIT_SHA256", "prerequisite installer") != hashlib.sha256(worker_unit_raw).hexdigest():
        fail("Prerequisite installer no longer binds the current Worker unit")

    required_fragments = (
        'readonly API_USER="coding-agent-api"',
        'readonly WORKER_USER="coding-agent-worker"',
        'readonly APP_PARENT="/opt/coding-agent"',
        'readonly CONFIG_ROOT="/etc/coding-agent"',
        'readonly STATE_ROOT="/var/lib/coding-agent"',
        'readonly WORKSPACE_ROOT="/var/lib/coding-agent/workspaces"',
        '[[ "$#" == "0" ]] || fail "this first-install entrypoint accepts no arguments"',
        '[[ "$(/usr/bin/id -u)" == "0" ]] || fail "root is required for first-install prerequisites"',
        'require_exact_directory /opt 0 0 755 "application parent ancestor"',
        'require_exact_directory /etc 0 0 755 "configuration ancestor"',
        'require_exact_directory /var/lib 0 0 755 "state ancestor"',
        'require_installed_unit "coding-agent-api.service" "${EXPECTED_API_UNIT_SHA256}"',
        'require_installed_unit "coding-agent-worker.service" "${EXPECTED_WORKER_UNIT_SHA256}"',
        'require_unit_inert "coding-agent-api.service"',
        'require_unit_inert "coding-agent-worker.service"',
        'require_identity_absent "${API_USER}"',
        'require_identity_absent "${WORKER_USER}"',
        'require_path_absent "${APP_PARENT}"',
        'require_path_absent "${CONFIG_ROOT}"',
        'require_path_absent "${STATE_ROOT}"',
        'rollback_created_directory() {',
        'rollback_created_user() {',
        'rollback_created_group() {',
        '  trap - EXIT HUP INT TERM',
        "trap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM",
        '/usr/sbin/groupadd --system -- "${API_GROUP}"',
        '/usr/sbin/groupadd --system -- "${WORKER_GROUP}"',
        '/usr/sbin/groupdel -- "${group}"',
        '/usr/sbin/useradd --system --gid "${API_GROUP}" --home-dir "${API_HOME}" --no-create-home --shell /usr/sbin/nologin --comment "Coding Agent local API" -- "${API_USER}"',
        '/usr/sbin/useradd --system --gid "${WORKER_GROUP}" --home-dir "${WORKER_HOME}" --no-create-home --shell /usr/sbin/nologin --comment "Coding Agent local Worker" -- "${WORKER_USER}"',
        '/usr/sbin/userdel -- "${user}"',
        '/usr/bin/passwd --lock "${API_USER}" >/dev/null',
        '/usr/bin/passwd --lock "${WORKER_USER}" >/dev/null',
        '/usr/bin/mkdir --mode=0755 -- "${APP_PARENT}"',
        '/usr/bin/mkdir --mode=0755 -- "${CONFIG_ROOT}"',
        '/usr/bin/mkdir --mode=0700 -- "${API_CONFIG}"',
        '/usr/bin/mkdir --mode=0700 -- "${WORKER_CONFIG}"',
        '/usr/bin/mkdir --mode=0755 -- "${STATE_ROOT}"',
        '/usr/bin/mkdir --mode=0700 -- "${WORKSPACE_ROOT}"',
        '/usr/bin/chown -- "${worker_uid}:${worker_gid}" "${WORKSPACE_ROOT}"',
        'require_local_user "${API_USER}" "${API_GROUP}" "${API_HOME}" "Coding Agent local API"',
        'require_local_user "${WORKER_USER}" "${WORKER_GROUP}" "${WORKER_HOME}" "Coding Agent local Worker"',
        'passwd_by_uid="$(/usr/bin/getent passwd "${uid}")" || fail "numeric UID ${uid} is not resolvable"',
        'group_by_gid="$(/usr/bin/getent group "${gid}")" || fail "numeric GID ${gid} is not resolvable"',
        '[[ "${passwd_by_name}" == "${passwd_entry}" && "${passwd_by_uid}" == "${passwd_entry}" ]]',
        '[[ "${group_by_name}" == "${group_entry}" && "${group_by_gid}" == "${group_entry}" ]]',
        '[[ "${observed_passwd}" == "${expected_passwd}" && "${observed_shadow}" == "${expected_shadow}" ]]',
        '[[ "${observed_groups}" == "${expected_gid}" ]]',
        '[[ "${observed_group}" == "${expected_group}" ]]',
        '[[ "${observed_identity}" == "${expected_identity}" ]]',
        'rollback_created_directory "${workspace_root_admitted}" "${WORKSPACE_ROOT}" "${workspace_root_identity}" "Worker workspace root"',
        'rollback_created_directory "${app_parent_admitted}" "${APP_PARENT}" "${app_parent_identity}" "application parent"',
        'rollback_created_user "${worker_user_admitted}" "${WORKER_USER}" "${worker_passwd_binding}" "${worker_shadow_binding}" "${worker_gid_binding}" "Worker user"',
        'rollback_created_user "${api_user_admitted}" "${API_USER}" "${api_passwd_binding}" "${api_shadow_binding}" "${api_gid_binding}" "API user"',
        'rollback_created_group "${worker_group_admitted}" "${WORKER_GROUP}" "${worker_group_binding}" "Worker group"',
        'rollback_created_group "${api_group_admitted}" "${API_GROUP}" "${api_group_binding}" "API group"',
        'require_exact_directory "${WORKSPACE_ROOT}" "${worker_uid}" "${worker_gid}" 700 "Worker workspace root"',
        '"rollbackOnFailure":true',
        '"serviceMutation":"none"',
        '"namespaceMutation":"none"',
        '"credentialMutation":"none"',
        '"liveProductionAcceptance":"pending"',
    )
    repeated_fragments = {
        'require_unit_inert "coding-agent-api.service"': 2,
        'require_unit_inert "coding-agent-worker.service"': 2,
    }
    for fragment in required_fragments:
        if installer.count(fragment) != repeated_fragments.get(fragment, 1):
            fail("Prerequisite installer lost a required fail-closed step")

    ordered_fragments = (
        "trap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM",
        '/usr/sbin/groupadd --system -- "${API_GROUP}"',
        'api_group_admitted=1',
        '/usr/sbin/groupadd --system -- "${WORKER_GROUP}"',
        'worker_group_admitted=1',
        '/usr/sbin/useradd --system --gid "${API_GROUP}"',
        'api_user_admitted=1',
        '/usr/sbin/useradd --system --gid "${WORKER_GROUP}"',
        'worker_user_admitted=1',
        '/usr/bin/mkdir --mode=0755 -- "${APP_PARENT}"',
        'app_parent_admitted=1',
        'printf \'{"schema":"coding-agent-local-service-prerequisites/v1"',
        'install_committed=1\ntrap - EXIT HUP INT TERM',
    )
    positions = [installer.find(fragment) for fragment in ordered_fragments]
    if any(position < 0 for position in positions) or positions != sorted(positions):
        fail("Prerequisite installer transaction ordering drifted")

    if (installer.count('  trap - EXIT HUP INT TERM') != 1
            or installer.count("trap 'exit 1' HUP INT TERM") != 1
            or installer.count('install_committed=1\ntrap - EXIT HUP INT TERM') != 1):
        fail("Prerequisite installer cancellation rollback must remain single and non-reentrant")

    forbidden = (
        "systemctl enable", "systemctl start", "systemctl restart", "systemctl stop",
        "systemctl disable", "systemctl preset", "--now", "ip netns", "unshare ",
        "nsenter ", "curl ", "wget ", "apt-get ", "apt ", "docker ", "mount ",
        "umount ", "rm -rf", "sudo ", "chmod 777", "eval ", "openssl ", "certutil ",
    )
    for fragment in forbidden:
        if fragment in installer:
            fail("Prerequisite installer expanded beyond identity and directory admission")

    if hashlib.sha256(installer_raw).hexdigest() != EXPECTED_INSTALLER_SHA256:
        fail("Prerequisite installer source differs from the reviewed SHA-256")

    lint_entry = '  "tools/ci/install_local_service_prerequisites.sh"\n'
    if shell_lint.count(lint_entry) != 1:
        fail("Prerequisite installer must remain in the mandatory ShellCheck gate")
    command = "sudo bash tools/ci/install_local_service_prerequisites.sh\n"
    if readme.count(command) != 1:
        fail("First-install prerequisite command must remain documented exactly once")
    normalized_readme = re.sub(r"[ \t\n]+", " ", readme)
    for statement in (
        "creates only the two locked service identities and the reviewed empty directory scaffold",
        "exact local-files entries must then round-trip uniquely through both name and numeric NSS lookups",
        "does not create network namespaces, credentials, certificates or service configuration",
        "does not enable or start either service",
        "rolls back only the exact identities and empty directories created by that invocation",
        "compares captured local passwd, shadow, primary-group and group-file state",
        "Identity drift, supplementary-group drift, non-empty directories or removal failure fails closed",
        "HUP, INT and TERM are converted to a failing exit while prerequisite rollback remains armed",
        "Cleanup disarms EXIT/HUP/INT/TERM before identity-bound rollback to prevent re-entry",
        "This prerequisite-installation process-level ordering cannot recover from SIGKILL, host power loss or a kernel crash",
        'prerequisite receipt records `"rollbackOnFailure":true`',
    ):
        if normalized_readme.count(statement) != 1:
            fail(f"README lost the prerequisite/runtime boundary: {statement}")


def validate_repository(root: Path) -> None:
    validate_prerequisite_contract(
        read_bounded_regular(root / INSTALLER_RELATIVE, "prerequisite installer"),
        read_bounded_regular(root / API_UNIT_RELATIVE, "API unit"),
        read_bounded_regular(root / WORKER_UNIT_RELATIVE, "Worker unit"),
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
        print(f"Local service PREREQUISITE contract failed ({type(error).__name__}).", file=sys.stderr)
        return 1
    print("Local service PREREQUISITE contract passed; static validation does not infer Guest mutation or runtime state.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
