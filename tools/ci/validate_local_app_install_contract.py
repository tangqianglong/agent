#!/usr/bin/env python3
"""Validate the fixed-target local application first-install source contract.

This gate reads repository text only. It does not build or install an application,
query the Guest, mutate systemd, read secrets, or claim live runtime acceptance.
"""
from __future__ import annotations

import argparse
import ast
import hashlib
import stat
import sys
from pathlib import Path
from typing import Any, NoReturn

INSTALLER_RELATIVE = Path("tools/ci/install_local_app_bundle.py")
RELEASE_VALIDATOR_RELATIVE = Path("tools/ci/validate_local_native_release.py")
RELEASE_SCHEMA_RELATIVE = Path("tools/ci/local-native-release-v1.schema.json")
README_RELATIVE = Path("deploy/local-systemd/README.md")
EXPECTED_INSTALLER_SHA256 = "8899a75866b653ccfdf8c5c73f214becec6d4da939c1cd6d08707b0dda0976f3"
MAX_SOURCE_BYTES = 64 * 1024
MAX_README_BYTES = 128 * 1024


class ContractError(ValueError):
    """The reviewed local application installation source contract drifted."""


def fail(message: str) -> NoReturn:
    raise ContractError(message)


def read_bounded_regular(path: Path, label: str, maximum: int) -> bytes:
    try:
        info = path.lstat()
    except OSError as error:
        raise ContractError(f"Cannot inspect {label}") from error
    if (not stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode)
            or getattr(info, "st_file_attributes", 0) & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
            or info.st_size <= 0 or info.st_size > maximum):
        fail(f"Unsafe {label} source")
    with path.open("rb") as stream:
        raw = stream.read(maximum + 1)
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


def module_constants(text: str) -> dict[str, Any]:
    try:
        tree = ast.parse(text)
    except SyntaxError as error:
        raise ContractError("Installer is not valid Python") from error
    result: dict[str, Any] = {}
    for node in tree.body:
        if not isinstance(node, ast.Assign) or len(node.targets) != 1 or not isinstance(node.targets[0], ast.Name):
            continue
        name = node.targets[0].id
        try:
            result[name] = ast.literal_eval(node.value)
        except (TypeError, ValueError):
            continue
    return result


def require_once(text: str, fragment: str, label: str) -> None:
    if text.count(fragment) != 1:
        fail(f"{label} must contain the reviewed fragment exactly once: {fragment!r}")


def require_identity_bound_removals(text: str) -> None:
    try:
        tree = ast.parse(text)
    except SyntaxError as error:
        raise ContractError("Installer is not valid Python") from error
    counts = {"unlink": 0, "rmdir": 0}
    for node in ast.walk(tree):
        if not isinstance(node, ast.Call) or not isinstance(node.func, ast.Attribute):
            continue
        if node.func.attr not in counts:
            continue
        if not isinstance(node.func.value, ast.Name) or node.func.value.id != "os":
            fail("Application rollback removals must use os.* with a verified parent descriptor")
        if not any(keyword.arg == "dir_fd" for keyword in node.keywords):
            fail("Application rollback removals must remain descriptor-relative")
        counts[node.func.attr] += 1
    if counts != {"unlink": 1, "rmdir": 2}:
        fail("Application rollback must keep one file unlink and two directory removals")


def validate_install_contract(
    installer_raw: bytes,
    release_validator_raw: bytes,
    release_schema_raw: bytes,
    readme_raw: bytes,
) -> None:
    if hashlib.sha256(installer_raw).hexdigest() != EXPECTED_INSTALLER_SHA256:
        fail("Application installer source differs from the reviewed SHA-256")

    installer = source_text(installer_raw, "application installer")
    source_text(release_validator_raw, "native release validator")
    source_text(release_schema_raw, "native release schema")
    readme = source_text(readme_raw, "local systemd README")
    constants = module_constants(installer)

    expected_constants = {
        "TARGET_NAME": "app",
        "STAGING_PREFIX": ".app-install.",
        "CANCELLATION_SIGNAL_NAMES": ("SIGHUP", "SIGINT", "SIGTERM"),
        "RELEASE_VALIDATOR_SHA256": hashlib.sha256(release_validator_raw).hexdigest(),
        "RELEASE_SCHEMA_SHA256": hashlib.sha256(release_schema_raw).hexdigest(),
        "RELEASE_SCHEMA_NAME": RELEASE_SCHEMA_RELATIVE.name,
        "MAX_MANIFEST_BYTES": 2 * 1024 * 1024,
        "MAX_VALIDATOR_BYTES": 64 * 1024,
        "MAX_SCHEMA_BYTES": 64 * 1024,
        "MAX_RECEIPT_BYTES": 4 * 1024,
        "INSTALL_CAPACITY_HEADROOM_BYTES": 64 * 1024 * 1024,
        "INSTALL_CAPACITY_HEADROOM_INODES": 32,
        "MAX_CAPACITY_INTEGER": (1 << 63) - 1,
        "RENAME_NOREPLACE": 1,
    }
    for name, expected in expected_constants.items():
        if constants.get(name) != expected:
            fail(f"Installer constant {name} drifted from the reviewed contract")

    required_members = constants.get("REQUIRED_MEMBERS")
    expected_members = (
        "CodingAgent.Api.deps.json",
        "CodingAgent.Api.dll",
        "CodingAgent.Api.runtimeconfig.json",
        "CodingAgent.DeveloperSessionCleanupPreflight.deps.json",
        "CodingAgent.DeveloperSessionCleanupPreflight.dll",
        "CodingAgent.DeveloperSessionCleanupPreflight.runtimeconfig.json",
        "CodingAgent.DeveloperSessionResultPreflight.deps.json",
        "CodingAgent.DeveloperSessionResultPreflight.dll",
        "CodingAgent.DeveloperSessionResultPreflight.runtimeconfig.json",
        "CodingAgent.ReplayContractPreflight.deps.json",
        "CodingAgent.ReplayContractPreflight.dll",
        "CodingAgent.ReplayContractPreflight.runtimeconfig.json",
        "CodingAgent.SourceIdentityPreflight.deps.json",
        "CodingAgent.SourceIdentityPreflight.dll",
        "CodingAgent.SourceIdentityPreflight.runtimeconfig.json",
        "appsettings.Production.json",
        "appsettings.json",
        "migrations/sql-server-schema.sql",
        "operator-tools/materialize-operator-tls.sh",
        "replay-contract-manifests/coding-agent-worker-v1.json",
        "wwwroot/app.js",
        "wwwroot/index.html",
        "wwwroot/sse-event-contract.js",
        "wwwroot/styles.css",
    )
    if required_members != expected_members:
        fail("Installer required member inventory drifted")

    required_fragments = (
        'TARGET_PARENT = Path("/opt/coding-agent")',
        "sys.dont_write_bytecode = True",
        "class InstallCancelled(InstallError):",
        "def _raise_install_cancellation(signum: int, _frame: object) -> NoReturn:",
        "signal.Signals(signum).name",
        "def _restore_cancellation_handlers(previous_handlers: dict[int, Any]) -> None:",
        "def _arm_cancellation_handlers() -> dict[int, Any]:",
        "if len(CANCELLATION_SIGNALS) != len(CANCELLATION_SIGNAL_NAMES):",
        "signal.signal(signum, _raise_install_cancellation)",
        "def _ignore_cancellation_signals(previous_handlers: dict[int, Any]) -> None:",
        "signal.signal(signum, signal.SIG_IGN)",
        'if sys.platform != "linux" or not hasattr(os, "geteuid") or os.geteuid() != 0:',
        'os.umask(0o077)',
        'previous_cancellation_handlers = _arm_cancellation_handlers()',
        '_ignore_cancellation_signals(previous_cancellation_handlers)',
        '_restore_cancellation_handlers(previous_cancellation_handlers)',
        'application installation failed closed with ambiguous cancellation handler state',
        'cancellation_restore_error: BaseException | None = None',
        'if cancellation_restore_error is not None:',
        'application installation failed closed with incomplete inherited cancellation ',
        'getattr(os, "O_NOFOLLOW", 0)',
        'before.st_uid != 0 or before.st_nlink != 1',
        'source member directory must be root-owned and not group/world writable',
        'required runtime member {member_path!r} must not be empty',
        'destination_fd = os.open(PurePosixPath(relative).name, flags, 0o400, dir_fd=parent_fd)',
        'os.fchmod(destination_fd, 0o444)',
        'os.chmod(directory, 0o555, follow_symlinks=False)',
        'def _validate_sealed_tree(root: Path, members: Sequence[dict[str, Any]]) -> None:',
        'info.st_uid != 0 or info.st_gid != 0 or stat.S_IMODE(info.st_mode) != expected_mode',
        'observed_directories != expected_directories',
        'observed_files != set(expected_files)',
        '_validate_sealed_tree(staging_path, members)',
        '_validate_sealed_tree(TARGET_PATH, members)',
        'target_parent_info = _safe_root_owned_directory(TARGET_PARENT, "fixed application parent")',
        'artifact_root_info = _safe_root_owned_directory(args.artifact_root, "artifact root")',
        'if not _same_identity(target_parent_info, os.fstat(parent_fd)):',
        'if not _same_identity(artifact_root_info, os.fstat(source_root_fd)):',
        'def _required_install_capacity(',
        'def _require_install_capacity(parent_fd: int, members: Sequence[dict[str, Any]]) -> None:',
        'inspector = getattr(os, "fstatvfs", None)',
        'if type(value) is not int or value < minimum or value > MAX_CAPACITY_INTEGER:',
        'fail(f"filesystem {label} is invalid")',
        'fragment_bytes = _capacity_integer(fragment_bytes, "fragment size", positive=True)',
        'required install fragments',
        'insufficient free byte capacity before staging',
        'insufficient free inode capacity before staging',
        '_require_install_capacity(parent_fd, members)\n        staging_path = Path(tempfile.mkdtemp(prefix=STAGING_PREFIX, dir=TARGET_PARENT))',
        '_target_absent(parent_fd)',
        '_rename_noreplace(parent_fd, staging_leaf)',
        'renameat2 = getattr(libc, "renameat2", None)',
        'renameat2 is unavailable; no replacement-capable fallback is allowed',
        'renameat2-RENAME_NOREPLACE',
        'def _rollback_created_tree(',
        'def _same_directory_state(left: os.stat_result, right: os.stat_result) -> bool:',
        'stat.S_IMODE(left.st_mode) == stat.S_IMODE(right.st_mode)',
        'root_leaf = _resolve_created_tree_leaf(parent_fd, staging_leaf, root_fd, expected_root)',
        'first_scan = _scan_rollback_tree(root_fd, members, require_complete=require_complete)',
        'second_scan = _scan_rollback_tree(root_fd, members, require_complete=require_complete)',
        'if not _same_rollback_scan(first_scan, second_scan):',
        'second_root, second_entries = second_scan',
        'or not _same_directory_state(observed_root, root_path_info)',
        'require_root_state()\n    visit(root_fd, "")\n    require_root_state()',
        'def _close_descriptor_noexcept(descriptor: int) -> None:',
        '_close_descriptor_noexcept(staging_root_fd)',
        'os.unlink(name, dir_fd=directory_fd)',
        'os.rmdir(name, dir_fd=directory_fd)',
        'os.rmdir(root_leaf, dir_fd=parent_fd)',
        'application installation failed closed with incomplete automatic rollback',
        'manual recovery is required',
        'install_committed = True',
        '"status": "installed-inert-bundle"',
        '"rollbackOnFailure": True',
        '"serviceMutation": "none"',
        '"externalConfigurationMutation": "none"',
        '"liveProductionAcceptance": "pending"',
        'print(f"local application installation failed: {error}", file=sys.stderr)',
    )
    for fragment in required_fragments:
        if fragment not in installer:
            fail(f"Installer is missing reviewed fail-closed behavior: {fragment!r}")

    if installer.count("_target_absent(parent_fd)") != 2:
        fail("Installer must prove target absence immediately before staging and admission")
    if installer.count("_require_install_capacity(parent_fd, members)") != 1:
        fail("Installer must perform exactly one descriptor-bound capacity admission")
    if installer.count("_validate_release(validator, args,") != 3:
        fail("Installer must validate the source, sealed staging tree and admitted target")
    if installer.count("_validate_sealed_tree(") != 3:
        fail("Installer must define sealed-tree validation and apply it to staging and admitted targets")
    if installer.count("source_receipt") < 5:
        fail("Installer must bind all admission receipts to one source receipt")

    publication_fragments = (
        "publish_receipt: Callable[[dict[str, Any]], None]",
        "receipt = _installation_receipt(args, source_receipt)",
        "publish_receipt(receipt)",
        "def _publish_stdout_receipt(receipt: dict[str, Any]) -> None:",
        'print(json.dumps(receipt, sort_keys=True, separators=(",", ":")), flush=True)',
        "install(args, _publish_stdout_receipt)",
    )
    for fragment in publication_fragments:
        require_once(installer, fragment, "application receipt publication contract")
    arm = installer.index("previous_cancellation_handlers = _arm_cancellation_handlers()")
    staging = installer.index("staging_path = Path(tempfile.mkdtemp", arm)
    publication = installer.index("publish_receipt(receipt)", staging)
    successful_restore = installer.index(
        "_restore_cancellation_handlers(previous_cancellation_handlers)", publication
    )
    commit = installer.index("install_committed = True", successful_restore)
    cancellation_guard = installer.index("_ignore_cancellation_signals(previous_cancellation_handlers)")
    rollback = installer.index("_rollback_created_tree(", cancellation_guard)
    if not arm < staging < publication < successful_restore < commit:
        fail("Cancellation handlers must cover staging through synchronous receipt publication")
    if cancellation_guard >= rollback:
        fail("Cancellation signals must be ignored before identity-bound rollback")
    if installer.count("_restore_cancellation_handlers(previous_cancellation_handlers)") != 2:
        fail("Inherited cancellation handlers must be restored on success and failure")

    if installer.count("_rollback_created_tree(") != 2:
        fail("Installer must define and invoke exactly one identity-bound rollback")
    require_identity_bound_removals(installer)

    forbidden_fragments = (
        "import subprocess",
        "from subprocess",
        "import shutil",
        "shutil.rmtree",
        "shutil.disk_usage",
        "os.statvfs(",
        "from os import",
        "os.remove(",
        "os.replace(",
        "os.rename(",
        ".replace(TARGET_PATH",
        "systemctl",
        "daemon-reload",
        "enable --now",
        "restart ",
        "chmod(0o777",
        "chmod(0o666",
        "shell=True",
    )
    for fragment in forbidden_fragments:
        if fragment in installer:
            fail(f"Installer contains forbidden mutation/fallback behavior: {fragment!r}")

    readme_fragments = (
        "python -B tools/ci/validate_local_app_install_contract.py\n",
        "python -B -m unittest tools.ci.tests.test_local_app_install_contract -v\n",
        "sudo /usr/bin/python3 -I -B tools/ci/install_local_app_bundle.py \\\n",
        "Linux `renameat2(RENAME_NOREPLACE)`",
        "The application bundle installer has not been executed on the Guest.",
        "candidate source identities, complete member inventories, storage measurements and\nremaining admission requirements are recorded in `F:/kakou/docs/DELIVERY_PLAN.md`.",
        "A successful local build or tool `--help` does not admit a release.",
        "It does not create the\nparent directory, users, groups, namespaces or external role configuration, read\nsecrets, alter systemd",
        "failed invocation automatically rolls back only the private staging or admitted tree\ncreated by that invocation",
        "Any parent/root/member identity drift, rollback-tree mode drift, unsafe mode, linked or\nspecial entry, unexpected path, removal failure or ambiguous rename result fails closed,\nemits no success receipt",
        "preserves the remainder for exact manual recovery rather than\ndeleting or overwriting an unknown path.",
        "synchronously writes and flushes it while\nthe invocation-created tree is still eligible for the same identity-bound rollback",
        "A\nstdout write or flush exception therefore enters that rollback before commit",
        "receipt bytes alone are not durable install\nevidence",
        "HUP, INT and TERM are converted to a typed installation failure from before\nprivate staging creation through synchronous success receipt publication.",
        "the installer ignores those signals before identity-bound rollback to prevent re-entry, then\nrestores the inherited handlers before returning or failing.",
        "cannot recover from SIGKILL, host power loss or a kernel crash",
        '`"rollbackOnFailure":true`',
        "root:root ownership, `0555` directories,\n`0444` single-link files",
        "Before creating a staging directory, the installer calls descriptor-relative\n`os.fstatvfs(parent_fd)`",
        "fixed 64 MiB byte headroom",
        "derived directory plus 32 inode headroom",
        "not a filesystem quota, runtime growth allowance, or live\ncapacity/readiness acceptance",
        "**repository/local contract passed; live production acceptance pending**",
    )
    for fragment in readme_fragments:
        if fragment not in readme:
            fail(f"README is missing the reviewed application installation boundary: {fragment!r}")


def validate_repository(root: Path) -> None:
    installer_raw = read_bounded_regular(root / INSTALLER_RELATIVE, "application installer", MAX_SOURCE_BYTES)
    release_validator_raw = read_bounded_regular(
        root / RELEASE_VALIDATOR_RELATIVE, "native release validator", MAX_SOURCE_BYTES
    )
    release_schema_raw = read_bounded_regular(root / RELEASE_SCHEMA_RELATIVE, "native release schema", MAX_SOURCE_BYTES)
    readme_raw = read_bounded_regular(root / README_RELATIVE, "local systemd README", MAX_README_BYTES)
    validate_install_contract(installer_raw, release_validator_raw, release_schema_raw, readme_raw)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", type=Path, default=Path(__file__).resolve().parents[2])
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        validate_repository(args.root.resolve())
    except (ContractError, OSError) as error:
        print(f"Local application INSTALL contract failed: {error}", file=sys.stderr)
        return 1
    print("Local application INSTALL contract passed; source validation does not infer Guest installation or runtime state.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
