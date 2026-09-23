#!/usr/bin/env python3
"""Validate the bounded first-install systemd unit admission contract.

This is a source-only gate. It does not install units, query systemd, read secrets,
or claim that either Agent role is enabled, active, ready, or production accepted.
"""
from __future__ import annotations

import argparse
import hashlib
import re
import stat
import sys
from pathlib import Path
from typing import NoReturn

INSTALLER_RELATIVE = Path("tools/ci/install_local_systemd_units.sh")
VERIFIER_RELATIVE = Path("tools/ci/verify_local_systemd_guest.sh")
README_RELATIVE = Path("deploy/local-systemd/README.md")
SHELL_LINT_RELATIVE = Path("tools/ci/lint_shell_scripts.sh")
EXPECTED_INSTALLER_SHA256 = "d2a8cf33361922e2559e2fbed99de31f376115cc3bbf9bd86a83e566fffeddcf"
MAX_SOURCE_BYTES = 32_768
MAX_README_BYTES = 48_000


class ContractError(ValueError):
    """The first-install source contract is incomplete or weaker than reviewed."""


def fail(message: str) -> NoReturn:
    raise ContractError(message)


def read_bounded_regular(path: Path, label: str, max_bytes: int = MAX_SOURCE_BYTES) -> bytes:
    info = path.lstat()
    if (not stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode)
            or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or info.st_size <= 0 or info.st_size > max_bytes):
        fail(f"Unsafe {label} source")
    with path.open("rb") as stream:
        raw = stream.read(max_bytes + 1)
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


def validate_install_contract(installer_raw: bytes, verifier_raw: bytes,
                              readme_raw: bytes, shell_lint_raw: bytes) -> None:
    if hashlib.sha256(installer_raw).hexdigest() != EXPECTED_INSTALLER_SHA256:
        fail("Installer source differs from the reviewed SHA-256")
    installer = source_text(installer_raw, "installer")
    verifier = source_text(verifier_raw, "guest verifier")
    readme = source_text(readme_raw, "local systemd README")
    shell_lint = source_text(shell_lint_raw, "shell quality gate")

    verifier_sha = hashlib.sha256(verifier_raw).hexdigest()
    expected_constants = {
        "EXPECTED_GUEST_VERIFIER_SHA256": verifier_sha,
        "EXPECTED_API_SHA256": constant(verifier, "EXPECTED_API_SHA256", "guest verifier"),
        "EXPECTED_WORKER_SHA256": constant(verifier, "EXPECTED_WORKER_SHA256", "guest verifier"),
        "INSTALL_DIRECTORY": "/etc/systemd/system",
        "MAX_INPUT_BYTES": "32768",
        "MAX_VERIFIER_RECEIPT_BYTES": "2048",
    }
    for name, expected in expected_constants.items():
        if constant(installer, name, "installer") != expected:
            fail(f"Installer {name} drifted from the reviewed contract")

    required_fragments = (
        "#!/usr/bin/env bash\nset -Eeuo pipefail\n",
        '[[ "$(/usr/bin/id -u)" == "0" ]]',
        'require_safe_directory "${staging}" "unit staging directory"',
        'require_safe_file "${verifier}" "guest verifier"',
        'unit staging directory must contain only the two reviewed units',
        'verification_receipt="$(/usr/bin/bash "${verifier}" "${staging}")"',
        "guest verifier receipt is not the reviewed success schema",
        ('unit_roots=("/etc/systemd/system.control" "/run/systemd/system.control" '
         '"/run/systemd/transient" "/run/systemd/generator.early" '
         '"/etc/systemd/system" "/etc/systemd/system.attached" '
         '"/run/systemd/system" "/run/systemd/system.attached" '
         '"/run/systemd/generator" "/usr/local/lib/systemd/system" '
         '"/usr/lib/systemd/system" "/run/systemd/generator.late")'),
        ('dropin_directories=("${unit_name}.d" "coding-agent-.service.d" '
         '"coding-.service.d" "service.d")'),
        'require_safe_directory "${unit_root}" "systemd unit search root"',
        "refusing to replace a pre-existing unit",
        "refusing a pre-existing applicable unit drop-in",
        "refusing a pre-existing unit alias or target dependency",
        'load_state="$(/usr/bin/systemctl show --property=LoadState --value "${unit_name}")"',
        'work_directory="$(/usr/bin/mktemp --directory "${INSTALL_DIRECTORY}/.coding-agent-unit-install.XXXXXX")"',
        "api_admitted=0\nworker_admitted=0\ndaemon_reload_attempted=0\ninstall_committed=0",
        "rollback_admitted_target() {",
        '[[ ! -f "${target}" || -L "${target}" || ! "${target}" -ef "${source}" ]]',
        '/usr/bin/rm --force -- "${target}" || {',
        'rollback_admitted_target "${worker_admitted}" "${staged_worker}" "${target_worker}" "Worker unit"',
        'rollback_admitted_target "${api_admitted}" "${staged_api}" "${target_api}" "API unit"',
        "if (( daemon_reload_attempted == 1 && rollback_failed == 0 )); then",
        "if ! /usr/bin/systemctl daemon-reload; then",
        "  trap - EXIT HUP INT TERM",
        "trap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM",
        '/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${api_unit}" "${staged_api}"',
        '/usr/bin/install --owner=root --group=root --mode=0644 --no-target-directory -- "${worker_unit}" "${staged_worker}"',
        '/usr/bin/ln --no-target-directory -- "${staged_api}" "${target_api}"',
        "api_admitted=1",
        '/usr/bin/ln --no-target-directory -- "${staged_worker}" "${target_worker}"',
        "first installation is incomplete and must be rolled back",
        "worker_admitted=1",
        "daemon_reload_attempted=1",
        '/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"',
        '/usr/bin/systemctl is-enabled "${unit_name}"',
        '/usr/bin/systemctl is-active "${unit_name}"',
        "printf '{\"schema\":\"coding-agent-local-systemd-unit-installation/v1\"",
        "install_committed=1\ntrap - EXIT HUP INT TERM\ncleanup_staging",
        '"enabled":false,"active":false,"daemonReloadExitCode":0,"rollbackOnFailure":true',
        '"liveProductionAcceptance":"pending"',
    )
    for fragment in required_fragments:
        if installer.count(fragment) != 1:
            fail("Installer lost a required fail-closed first-install step")

    ordered_fragments = (
        "trap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM",
        '/usr/bin/ln --no-target-directory -- "${staged_api}" "${target_api}"',
        "api_admitted=1",
        '/usr/bin/ln --no-target-directory -- "${staged_worker}" "${target_worker}"',
        "worker_admitted=1",
        "daemon_reload_attempted=1",
        '/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"',
        '/usr/bin/systemctl is-enabled "${unit_name}"',
        '/usr/bin/systemctl is-active "${unit_name}"',
        "printf '{\"schema\":\"coding-agent-local-systemd-unit-installation/v1\"",
        "install_committed=1",
        "trap - EXIT HUP INT TERM",
        "cleanup_staging",
    )
    cursor = -1
    for fragment in ordered_fragments:
        position = installer.find(fragment, cursor + 1)
        if position < 0:
            fail("Installer transactional admission order drifted")
        cursor = position

    if (installer.count("  trap - EXIT HUP INT TERM") != 1
            or installer.count("trap 'exit 1' HUP INT TERM") != 1
            or installer.count("install_committed=1\ntrap - EXIT HUP INT TERM") != 1):
        fail("Installer cancellation rollback must remain single and non-reentrant")

    forbidden = (
        "systemctl enable", "systemctl start", "systemctl restart", "systemctl stop",
        "systemctl disable", "systemctl preset", "--now", "useradd", "groupadd",
        "usermod", "ip netns", "curl ", "wget ", "apt-get ", "apt ", "docker ",
        "mount ", "umount ", "rm -rf", "sudo ", "chmod 777", "eval ",
    )
    for fragment in forbidden:
        if fragment in installer:
            fail("Installer expanded beyond inert first-install unit admission")

    lint_entry = '  "tools/ci/install_local_systemd_units.sh"\n'
    if shell_lint.count(lint_entry) != 1:
        fail("Installer must remain in the mandatory ShellCheck gate")
    command = ("sudo bash tools/ci/install_local_systemd_units.sh "
               "/absolute/root-owned/unit-staging "
               "/absolute/root-owned/verify_local_systemd_guest.sh\n")
    if readme.count(command) != 1:
        fail("First-install command must remain documented exactly once")
    normalized_readme = re.sub(r"[ \t\n]+", " ", readme)
    for statement in (
        "never creates identities or namespaces",
        "enables, starts, stops or restarts a service",
        ("rolls back only unit files created by that invocation whose regular-file, "
         "non-symlink inode identity still matches the private staging link."),
        "it never deletes or overwrites an unknown path.",
        ("writes the success receipt while the rollback trap and private staging "
         "identity links are still present."),
        ("stdout publication failure therefore enters the same identity-bound "
         "rollback path."),
        "a downstream sink may already have observed a partial receipt line.",
        "HUP, INT and TERM are converted to a failing exit while unit rollback remains armed.",
        "Cleanup disarms EXIT/HUP/INT/TERM before unit identity-bound rollback to prevent re-entry.",
        "does not recover from SIGKILL, host power loss or a kernel crash.",
        "Service enablement and startup have not yet been executed on the Guest.",
    ):
        if normalized_readme.count(statement) != 1:
            fail("README lost the inert-admission/runtime execution boundary")


def validate_repository(root: Path) -> None:
    installer = read_bounded_regular(root / INSTALLER_RELATIVE, "installer")
    verifier = read_bounded_regular(root / VERIFIER_RELATIVE, "guest verifier")
    readme = read_bounded_regular(root / README_RELATIVE, "local systemd README", MAX_README_BYTES)
    shell_lint = read_bounded_regular(root / SHELL_LINT_RELATIVE, "shell quality gate")
    validate_install_contract(installer, verifier, readme, shell_lint)

    verifier_text = source_text(verifier, "guest verifier")
    for role in ("api", "worker"):
        unit = read_bounded_regular(root / "deploy/local-systemd" / f"coding-agent-{role}.service",
                                    f"{role} unit")
        expected = hashlib.sha256(unit).hexdigest()
        name = f"EXPECTED_{role.upper()}_SHA256"
        if constant(verifier_text, name, "guest verifier") != expected:
            fail("Guest verifier no longer binds the current service units")


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path.cwd())
    args = parser.parse_args(argv)
    try:
        validate_repository(args.repository_root)
    except (OSError, ContractError, UnicodeError) as error:
        print(f"Local systemd INSTALL contract failed ({type(error).__name__}).", file=sys.stderr)
        return 1
    print("Local systemd INSTALL contract passed; static validation does not infer Guest runtime state.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
