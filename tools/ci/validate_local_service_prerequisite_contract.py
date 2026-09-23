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
EXPECTED_INSTALLER_SHA256 = "d2f473c7aacd005cf8e5080817fc0a4709e5e190df37c78fe6ea854bf838ed85"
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
        '/usr/sbin/groupadd --system -- "${API_GROUP}"',
        '/usr/sbin/groupadd --system -- "${WORKER_GROUP}"',
        '/usr/sbin/useradd --system --gid "${API_GROUP}" --home-dir "${API_HOME}" --no-create-home --shell /usr/sbin/nologin --comment "Coding Agent local API" -- "${API_USER}"',
        '/usr/sbin/useradd --system --gid "${WORKER_GROUP}" --home-dir "${WORKER_HOME}" --no-create-home --shell /usr/sbin/nologin --comment "Coding Agent local Worker" -- "${WORKER_USER}"',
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
        'require_exact_directory "${WORKSPACE_ROOT}" "${worker_uid}" "${worker_gid}" 700 "Worker workspace root"',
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
    ):
        if normalized_readme.count(statement) != 1:
            fail("README lost the prerequisite/runtime boundary")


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
