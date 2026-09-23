#!/usr/bin/env python3
"""Install one independently admitted local application bundle without replacement.

The fixed target is /opt/coding-agent/app. This entrypoint never creates identities,
reads secrets, changes systemd state, or removes an existing/partial installation.
It requires the separately pinned local-native release validator to accept the source,
the private staged copy, and the admitted tree before it emits a success receipt.
"""
from __future__ import annotations

import argparse
import ctypes
import errno
import hashlib
import importlib.util
import json
import os
import re
import stat
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath
from types import ModuleType
from typing import Any, NoReturn, Sequence

sys.dont_write_bytecode = True

TARGET_PARENT = Path("/opt/coding-agent")
TARGET_NAME = "app"
TARGET_PATH = TARGET_PARENT / TARGET_NAME
STAGING_PREFIX = ".app-install."
RELEASE_VALIDATOR_SHA256 = "dea7346f4e1c5af6485e0b34e7c2510f795489f57c1a41cde61e90cf47407c60"
RELEASE_SCHEMA_SHA256 = "689b78c56664db67a2c1a5d509d25c6a48ce1d59bfedea6bdebd2e65d4492b12"
RELEASE_SCHEMA_NAME = "local-native-release-v1.schema.json"
MAX_MANIFEST_BYTES = 2097152
MAX_VALIDATOR_BYTES = 65536
MAX_SCHEMA_BYTES = 65536
MAX_RECEIPT_BYTES = 4096
COPY_CHUNK_BYTES = 1048576
RENAME_NOREPLACE = 1
SHA256 = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
COMMIT = re.compile(r"^[0-9a-f]{40}$", re.ASCII)
CHANGE_ID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.:/-]{0,127}$", re.ASCII)
TIMESTAMP = re.compile(r"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$", re.ASCII)
REQUIRED_MEMBERS = (
    "CodingAgent.Api.deps.json",
    "CodingAgent.Api.dll",
    "CodingAgent.Api.runtimeconfig.json",
    "appsettings.Production.json",
    "appsettings.json",
    "wwwroot/app.js",
    "wwwroot/index.html",
    "wwwroot/sse-event-contract.js",
    "wwwroot/styles.css",
)


class InstallError(RuntimeError):
    """The bundle cannot be admitted under the reviewed first-install contract."""


def fail(message: str) -> NoReturn:
    raise InstallError(message)


def _mode_is_private(mode: int) -> bool:
    return mode & 0o022 == 0


def _is_symlink_or_reparse(info: os.stat_result) -> bool:
    return stat.S_ISLNK(info.st_mode) or bool(
        getattr(info, "st_file_attributes", 0) & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    )


def _same_identity(left: os.stat_result, right: os.stat_result) -> bool:
    fields = ("st_dev", "st_ino", "st_mode", "st_nlink", "st_uid", "st_gid", "st_size", "st_mtime_ns")
    return all(getattr(left, field) == getattr(right, field) for field in fields)


def _absolute(path: Path, label: str) -> Path:
    if not path.is_absolute():
        fail(f"{label} must be an absolute path")
    return path


def _safe_root_owned_directory(path: Path, label: str) -> os.stat_result:
    _absolute(path, label)
    try:
        info = path.lstat()
    except OSError as error:
        raise InstallError(f"cannot inspect {label}") from error
    if _is_symlink_or_reparse(info) or not stat.S_ISDIR(info.st_mode):
        fail(f"{label} must be a real directory")
    if info.st_uid != 0 or not _mode_is_private(info.st_mode):
        fail(f"{label} must be root-owned and not group/world writable")
    return info


def _read_root_owned_regular(path: Path, label: str, maximum: int) -> tuple[bytes, os.stat_result]:
    _absolute(path, label)
    flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
    try:
        descriptor = os.open(path, flags)
    except OSError as error:
        raise InstallError(f"cannot securely open {label}") from error
    try:
        before = os.fstat(descriptor)
        if (not stat.S_ISREG(before.st_mode) or before.st_uid != 0 or before.st_nlink != 1
                or not _mode_is_private(before.st_mode) or before.st_size <= 0 or before.st_size > maximum):
            fail(f"{label} must be a bounded root-owned private regular file with one link")
        chunks: list[bytes] = []
        remaining = maximum + 1
        while remaining > 0:
            chunk = os.read(descriptor, min(COPY_CHUNK_BYTES, remaining))
            if not chunk:
                break
            chunks.append(chunk)
            remaining -= len(chunk)
        raw = b"".join(chunks)
        after = os.fstat(descriptor)
        if len(raw) != before.st_size or not _same_identity(before, after):
            fail(f"{label} drifted while reading")
        return raw, after
    finally:
        os.close(descriptor)


def _require_digest(raw: bytes, expected: str, label: str) -> None:
    if SHA256.fullmatch(expected) is None or hashlib.sha256(raw).hexdigest() != expected:
        fail(f"{label} differs from the independently approved SHA-256")


def _canonical_validation_time(value: str) -> datetime:
    if TIMESTAMP.fullmatch(value) is None:
        raise argparse.ArgumentTypeError("validation time must use canonical UTC second precision")
    try:
        return datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
    except ValueError as error:
        raise argparse.ArgumentTypeError("validation time is not a real UTC timestamp") from error


def _canonical_member_path(value: Any) -> str:
    if type(value) is not str or not value or "\\" in value or "\x00" in value:
        fail("release member path is not canonical")
    path = PurePosixPath(value)
    if path.is_absolute() or value != path.as_posix() or any(part in ("", ".", "..") for part in path.parts):
        fail("release member path is not canonical")
    return value


def _manifest_members(raw: bytes) -> list[dict[str, Any]]:
    try:
        manifest = json.loads(raw.decode("utf-8", errors="strict"))
    except (UnicodeError, json.JSONDecodeError) as error:
        raise InstallError("approved manifest is not strict JSON") from error
    if type(manifest) is not dict or type(manifest.get("members")) is not list:
        fail("approved manifest does not contain the reviewed member inventory")
    members: list[dict[str, Any]] = []
    paths: list[str] = []
    for item in manifest["members"]:
        if type(item) is not dict or set(item) != {"path", "size", "sha256"}:
            fail("release member entry differs from the reviewed contract")
        member_path = _canonical_member_path(item["path"])
        if type(item["size"]) is not int or item["size"] < 0:
            fail("release member size is invalid")
        if member_path in REQUIRED_MEMBERS and item["size"] == 0:
            fail(f"required runtime member {member_path!r} must not be empty")
        if type(item["sha256"]) is not str or SHA256.fullmatch(item["sha256"]) is None:
            fail("release member SHA-256 is invalid")
        members.append(item)
        paths.append(member_path)
    if paths != sorted(paths) or len(paths) != len(set(paths)):
        fail("release member paths are not unique and bytewise sorted")
    missing = sorted(set(REQUIRED_MEMBERS) - set(paths))
    if missing:
        fail(f"application bundle is missing required runtime members: {missing!r}")
    return members


def _load_release_validator(path: Path) -> ModuleType:
    _safe_root_owned_directory(path.parent, "release validator directory")
    validator_raw, _ = _read_root_owned_regular(path, "release validator", MAX_VALIDATOR_BYTES)
    _require_digest(validator_raw, RELEASE_VALIDATOR_SHA256, "release validator")
    schema_path = path.with_name(RELEASE_SCHEMA_NAME)
    schema_raw, _ = _read_root_owned_regular(schema_path, "release schema", MAX_SCHEMA_BYTES)
    _require_digest(schema_raw, RELEASE_SCHEMA_SHA256, "release schema")
    name = "coding_agent_pinned_local_native_release"
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        fail("cannot load the pinned release validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    try:
        spec.loader.exec_module(module)
    except Exception as error:
        raise InstallError("pinned release validator failed to load") from error
    if not callable(getattr(module, "run", None)):
        fail("pinned release validator entrypoint is unavailable")
    return module


def _release_args(args: argparse.Namespace, artifact_root: Path) -> argparse.Namespace:
    return argparse.Namespace(
        manifest=args.manifest,
        artifact_root=artifact_root,
        expected_manifest_sha256=args.expected_manifest_sha256,
        expected_source_sha=args.expected_source_sha,
        expected_change_id=args.expected_change_id,
        approved_sequence=args.approved_sequence,
        approved_rollback=args.approved_rollback,
        validation_time=args.validation_time,
    )


def _validate_release(module: ModuleType, args: argparse.Namespace, artifact_root: Path) -> dict[str, Any]:
    try:
        receipt = module.run(_release_args(args, artifact_root))
    except Exception as error:
        raise InstallError("pinned release validator rejected the bundle") from error
    expected_keys = {
        "schema", "status", "profile", "manifestSha256", "memberTreeSha256",
        "writerArtifactSchema", "writerArtifactSha256", "members", "sourceSha",
        "releaseSequence", "schemaSha256", "cryptographicAcceptance", "liveProductionAcceptance",
    }
    if type(receipt) is not dict or set(receipt) != expected_keys:
        fail("release validator receipt shape differs from the reviewed contract")
    if (receipt["schema"] != "coding-agent-local-release-preflight-receipt/v1"
            or receipt["status"] != "contract-preflight-passed"
            or receipt["profile"] != "local-native-v1"
            or receipt["manifestSha256"] != args.expected_manifest_sha256
            or receipt["sourceSha"] != args.expected_source_sha
            or receipt["releaseSequence"] != args.approved_sequence
            or receipt["schemaSha256"] != RELEASE_SCHEMA_SHA256
            or receipt["cryptographicAcceptance"] != "pending"
            or receipt["liveProductionAcceptance"] != "pending"):
        fail("release validator receipt values differ from the reviewed contract")
    encoded = json.dumps(receipt, sort_keys=True, separators=(",", ":")).encode("utf-8")
    if len(encoded) == 0 or len(encoded) > MAX_RECEIPT_BYTES:
        fail("release validator receipt is outside the reviewed size bound")
    return receipt


def _open_directory_at(parent_fd: int, leaf: str, label: str) -> int:
    flags = os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
    try:
        descriptor = os.open(leaf, flags, dir_fd=parent_fd)
    except OSError as error:
        raise InstallError(f"cannot securely open {label}") from error
    info = os.fstat(descriptor)
    if not stat.S_ISDIR(info.st_mode):
        os.close(descriptor)
        fail(f"{label} is not a directory")
    return descriptor


def _open_source_member(root_fd: int, relative: str) -> tuple[int, list[int]]:
    parts = PurePosixPath(relative).parts
    current = os.dup(root_fd)
    opened = [current]
    try:
        for part in parts[:-1]:
            current = _open_directory_at(current, part, f"source directory {part!r}")
            opened.append(current)
            info = os.fstat(current)
            if info.st_uid != 0 or not _mode_is_private(info.st_mode):
                fail("source member directory must be root-owned and not group/world writable")
        flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
        descriptor = os.open(parts[-1], flags, dir_fd=current)
        return descriptor, opened
    except Exception:
        for descriptor in reversed(opened):
            os.close(descriptor)
        raise


def _ensure_destination_directory(root_fd: int, parts: tuple[str, ...]) -> tuple[int, list[int]]:
    current = os.dup(root_fd)
    opened = [current]
    try:
        for part in parts:
            try:
                os.mkdir(part, 0o700, dir_fd=current)
            except FileExistsError:
                pass
            next_fd = _open_directory_at(current, part, f"staged directory {part!r}")
            opened.append(next_fd)
            current = next_fd
        return current, opened
    except Exception:
        for descriptor in reversed(opened):
            os.close(descriptor)
        raise


def _copy_member(source_root_fd: int, destination_root_fd: int, member: dict[str, Any]) -> None:
    relative = str(member["path"])
    source_fd, source_directories = _open_source_member(source_root_fd, relative)
    destination_directories: list[int] = []
    destination_fd = -1
    try:
        before = os.fstat(source_fd)
        if (not stat.S_ISREG(before.st_mode) or before.st_uid != 0 or before.st_nlink != 1
                or not _mode_is_private(before.st_mode) or before.st_size != member["size"]):
            fail(f"source member {relative!r} violates the root-owned regular-file contract")
        parent_fd, destination_directories = _ensure_destination_directory(
            destination_root_fd, PurePosixPath(relative).parts[:-1]
        )
        flags = (os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_CLOEXEC", 0)
                 | getattr(os, "O_NOFOLLOW", 0))
        destination_fd = os.open(PurePosixPath(relative).name, flags, 0o400, dir_fd=parent_fd)
        digest = hashlib.sha256()
        total = 0
        while True:
            chunk = os.read(source_fd, COPY_CHUNK_BYTES)
            if not chunk:
                break
            digest.update(chunk)
            total += len(chunk)
            view = memoryview(chunk)
            while view:
                written = os.write(destination_fd, view)
                if written <= 0:
                    fail(f"short write while staging {relative!r}")
                view = view[written:]
        after = os.fstat(source_fd)
        if (not _same_identity(before, after) or total != member["size"]
                or digest.hexdigest() != member["sha256"]):
            fail(f"source member {relative!r} drifted or differs from the manifest")
        os.fchmod(destination_fd, 0o444)
        os.fchown(destination_fd, 0, 0)
        os.fsync(destination_fd)
    finally:
        if destination_fd >= 0:
            os.close(destination_fd)
        for descriptor in reversed(destination_directories):
            os.close(descriptor)
        os.close(source_fd)
        for descriptor in reversed(source_directories):
            os.close(descriptor)


def _seal_directories(root: Path) -> None:
    directories = [item for item in root.rglob("*") if item.is_dir()]
    for directory in sorted(directories, key=lambda item: len(item.parts), reverse=True):
        info = directory.lstat()
        if _is_symlink_or_reparse(info) or not stat.S_ISDIR(info.st_mode):
            fail("staged application directory changed type")
        os.chown(directory, 0, 0, follow_symlinks=False)
        os.chmod(directory, 0o555, follow_symlinks=False)
        descriptor = os.open(directory, os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_NOFOLLOW", 0))
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)
    os.chown(root, 0, 0, follow_symlinks=False)
    os.chmod(root, 0o555, follow_symlinks=False)
    descriptor = os.open(root, os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_NOFOLLOW", 0))
    try:
        os.fsync(descriptor)
    finally:
        os.close(descriptor)


def _expected_sealed_directories(members: Sequence[dict[str, Any]]) -> set[str]:
    expected = {""}
    for member in members:
        parts = PurePosixPath(str(member["path"])).parts[:-1]
        for length in range(1, len(parts) + 1):
            expected.add(PurePosixPath(*parts[:length]).as_posix())
    return expected


def _require_sealed_inventory(
    observed_directories: set[str], observed_files: set[str],
    expected_directories: set[str], expected_files: dict[str, dict[str, Any]],
) -> None:
    if observed_directories != expected_directories:
        fail("sealed application directory inventory differs from the manifest")
    if observed_files != set(expected_files):
        fail("sealed application file inventory differs from the manifest")


def _require_sealed_entry(info: os.stat_result, label: str, *, expected_mode: int, directory: bool) -> None:
    expected_type = stat.S_ISDIR if directory else stat.S_ISREG
    if _is_symlink_or_reparse(info) or not expected_type(info.st_mode):
        fail(f"sealed application entry changed type: {label!r}")
    if info.st_uid != 0 or info.st_gid != 0 or stat.S_IMODE(info.st_mode) != expected_mode:
        fail(f"sealed application entry ownership or mode differs from the reviewed contract: {label!r}")
    if not directory and info.st_nlink != 1:
        fail(f"sealed application file must have exactly one link: {label!r}")


def _validate_sealed_tree(root: Path, members: Sequence[dict[str, Any]]) -> None:
    _absolute(root, "sealed application root")
    expected_files = {str(member["path"]): member for member in members}
    expected_directories = _expected_sealed_directories(members)
    observed_files: set[str] = set()
    observed_directories = {""}
    flags = os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
    try:
        before = root.lstat()
        root_fd = os.open(root, flags)
    except OSError as error:
        raise InstallError("cannot securely open sealed application root") from error
    try:
        current = os.fstat(root_fd)
        if not _same_identity(before, current):
            fail("sealed application root drifted while opening")
        _require_sealed_entry(current, "", expected_mode=0o555, directory=True)

        def visit(directory_fd: int, prefix: str) -> None:
            try:
                with os.scandir(directory_fd) as iterator:
                    entries = sorted(iterator, key=lambda item: item.name)
            except OSError as error:
                raise InstallError("cannot enumerate sealed application tree") from error
            for entry in entries:
                relative = f"{prefix}/{entry.name}" if prefix else entry.name
                try:
                    info = entry.stat(follow_symlinks=False)
                except OSError as error:
                    raise InstallError(f"cannot inspect sealed application entry {relative!r}") from error
                if _is_symlink_or_reparse(info):
                    fail(f"sealed application tree contains a linked entry: {relative!r}")
                if stat.S_ISDIR(info.st_mode):
                    if relative not in expected_directories or relative in observed_directories:
                        fail(f"sealed application tree contains an unexpected directory: {relative!r}")
                    _require_sealed_entry(info, relative, expected_mode=0o555, directory=True)
                    child_fd = _open_directory_at(directory_fd, entry.name, f"sealed directory {relative!r}")
                    try:
                        if not _same_identity(info, os.fstat(child_fd)):
                            fail(f"sealed application directory drifted while opening: {relative!r}")
                        observed_directories.add(relative)
                        visit(child_fd, relative)
                    finally:
                        os.close(child_fd)
                elif stat.S_ISREG(info.st_mode):
                    member = expected_files.get(relative)
                    if member is None or relative in observed_files:
                        fail(f"sealed application tree contains an unexpected file: {relative!r}")
                    _require_sealed_entry(info, relative, expected_mode=0o444, directory=False)
                    if info.st_size != member["size"]:
                        fail(f"sealed application file size differs from the manifest: {relative!r}")
                    file_flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
                    try:
                        descriptor = os.open(entry.name, file_flags, dir_fd=directory_fd)
                    except OSError as error:
                        raise InstallError(f"cannot securely open sealed application file {relative!r}") from error
                    try:
                        if not _same_identity(info, os.fstat(descriptor)):
                            fail(f"sealed application file drifted while opening: {relative!r}")
                    finally:
                        os.close(descriptor)
                    observed_files.add(relative)
                else:
                    fail(f"sealed application tree contains a non-regular entry: {relative!r}")

        visit(root_fd, "")
    finally:
        os.close(root_fd)
    _require_sealed_inventory(observed_directories, observed_files, expected_directories, expected_files)


def _target_absent(parent_fd: int) -> None:
    try:
        os.stat(TARGET_NAME, dir_fd=parent_fd, follow_symlinks=False)
    except FileNotFoundError:
        return
    except OSError as error:
        raise InstallError("cannot establish fixed application target absence") from error
    fail("fixed application target already exists; replacement is forbidden")


def _rename_noreplace(parent_fd: int, source_leaf: str) -> None:
    libc = ctypes.CDLL(None, use_errno=True)
    renameat2 = getattr(libc, "renameat2", None)
    if renameat2 is None:
        fail("renameat2 is unavailable; no replacement-capable fallback is allowed")
    renameat2.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    renameat2.restype = ctypes.c_int
    result = renameat2(parent_fd, os.fsencode(source_leaf), parent_fd, os.fsencode(TARGET_NAME), RENAME_NOREPLACE)
    if result != 0:
        error_number = ctypes.get_errno()
        if error_number == errno.EEXIST:
            fail("fixed application target already exists; replacement is forbidden")
        raise InstallError(f"renameat2 no-replacement admission failed with errno {error_number}")
    os.fsync(parent_fd)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, required=True)
    parser.add_argument("--artifact-root", type=Path, required=True)
    parser.add_argument("--release-validator", type=Path, required=True)
    parser.add_argument("--expected-manifest-sha256", required=True)
    parser.add_argument("--expected-source-sha", required=True)
    parser.add_argument("--expected-change-id", required=True)
    parser.add_argument("--approved-sequence", type=int, required=True)
    parser.add_argument("--approved-rollback", required=True)
    parser.add_argument("--validation-time", type=_canonical_validation_time, required=True)
    return parser


def install(args: argparse.Namespace) -> dict[str, Any]:
    if sys.platform != "linux" or not hasattr(os, "geteuid") or os.geteuid() != 0:
        fail("Linux root is required for local application first-install admission")
    if SHA256.fullmatch(args.expected_manifest_sha256) is None:
        fail("expected manifest SHA-256 is not canonical")
    if COMMIT.fullmatch(args.expected_source_sha) is None:
        fail("expected source SHA is not canonical")
    if CHANGE_ID.fullmatch(args.expected_change_id) is None:
        fail("expected change ID is not canonical")
    if type(args.approved_sequence) is not int or args.approved_sequence < 1:
        fail("approved release sequence must be positive")

    os.umask(0o077)
    target_parent_info = _safe_root_owned_directory(TARGET_PARENT, "fixed application parent")
    artifact_root_info = _safe_root_owned_directory(args.artifact_root, "artifact root")
    manifest_raw, _ = _read_root_owned_regular(args.manifest, "release manifest", MAX_MANIFEST_BYTES)
    _require_digest(manifest_raw, args.expected_manifest_sha256, "release manifest")
    members = _manifest_members(manifest_raw)
    validator = _load_release_validator(args.release_validator)
    source_receipt = _validate_release(validator, args, args.artifact_root)

    parent_fd = os.open(TARGET_PARENT, os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_NOFOLLOW", 0))
    source_root_fd = os.open(
        args.artifact_root,
        os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0),
    )
    if not _same_identity(target_parent_info, os.fstat(parent_fd)):
        os.close(source_root_fd)
        os.close(parent_fd)
        fail("fixed application parent drifted while opening")
    if not _same_identity(artifact_root_info, os.fstat(source_root_fd)):
        os.close(source_root_fd)
        os.close(parent_fd)
        fail("artifact root drifted while opening")
    staging_path: Path | None = None
    try:
        _target_absent(parent_fd)
        staging_path = Path(tempfile.mkdtemp(prefix=STAGING_PREFIX, dir=TARGET_PARENT))
        staging_leaf = staging_path.name
        staging_root_fd = os.open(
            staging_path,
            os.O_RDONLY | os.O_DIRECTORY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0),
        )
        try:
            for member in members:
                _copy_member(source_root_fd, staging_root_fd, member)
        finally:
            os.close(staging_root_fd)
        _seal_directories(staging_path)
        staged_receipt = _validate_release(validator, args, staging_path)
        if staged_receipt != source_receipt:
            fail("staged release receipt differs from the approved source receipt")
        _validate_sealed_tree(staging_path, members)
        _target_absent(parent_fd)
        _rename_noreplace(parent_fd, staging_leaf)
        staging_path = None
        admitted_receipt = _validate_release(validator, args, TARGET_PATH)
        if admitted_receipt != source_receipt:
            fail("admitted release receipt differs from the approved source receipt")
        _validate_sealed_tree(TARGET_PATH, members)
    finally:
        os.close(source_root_fd)
        os.close(parent_fd)

    return {
        "schema": "coding-agent-local-app-installation/v1",
        "status": "installed-inert-bundle",
        "target": str(TARGET_PATH),
        "manifestSha256": args.expected_manifest_sha256,
        "memberTreeSha256": source_receipt["memberTreeSha256"],
        "writerArtifactSha256": source_receipt["writerArtifactSha256"],
        "members": source_receipt["members"],
        "sourceSha": args.expected_source_sha,
        "releaseSequence": args.approved_sequence,
        "admission": "renameat2-RENAME_NOREPLACE",
        "serviceMutation": "none",
        "externalConfigurationMutation": "none",
        "liveProductionAcceptance": "pending",
    }


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        receipt = install(args)
    except (InstallError, OSError) as error:
        print(f"local application installation failed: {error}", file=sys.stderr)
        return 1
    print(json.dumps(receipt, sort_keys=True, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
