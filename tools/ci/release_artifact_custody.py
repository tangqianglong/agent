#!/usr/bin/env python3
"""Finalize a release evidence directory before GitHub artifact upload.

The finalizer is intentionally Linux-only. It traverses from the filesystem root
with directory file descriptors, rejects symlinks/hardlinks/non-regular files,
requires exact reviewed membership, hashes stable open file descriptors, writes
a no-replace canonical manifest, and removes write permission before upload.
"""

from __future__ import annotations

import argparse
import errno
import hashlib
import json
import os
import re
import stat
import sys
from pathlib import Path, PurePosixPath
from typing import Any, Sequence

SCHEMA = "coding-agent-release-artifact-custody/v1"
STATUS = "finalized"
MANIFEST_NAME = "artifact-custody-manifest.json"
MAX_FILE_BYTES = 128 * 1024 * 1024
MAX_TOTAL_BYTES = 512 * 1024 * 1024
COMPONENT = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$", re.ASCII)
ARTIFACT_NAME = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]{0,255}$", re.ASCII)
COMMIT = re.compile(r"^[0-9a-f]{40}$", re.ASCII)
RUN_NUMBER = re.compile(r"^[1-9][0-9]{0,19}$", re.ASCII)
SHA256 = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
MAX_MANIFEST_BYTES = 1024 * 1024

CONTRACT_FILES: dict[str, tuple[str, ...]] = {
    "pushed-image-v1": tuple(sorted((
        "app-registry-inspect.txt",
        "app-ubuntu-packages.tsv",
        "app-vulnerability-scan.json",
        "buildkit-primary-bootstrap.json",
        "buildkit-primary-bootstrap.log",
        "buildkit-primary-final.json",
        "buildkit-primary-final.log",
        "buildkit-repro-bootstrap.json",
        "buildkit-repro-bootstrap.log",
        "buildkit-repro-final.json",
        "buildkit-repro-final.log",
        "buildx-primary-bootstrap.txt",
        "buildx-primary-final.txt",
        "buildx-repro-bootstrap.txt",
        "buildx-repro-final.txt",
        "primary-builder-inspect.txt",
        "repro-builder-inspect.txt",
        "reproducibility.json",
        "sandbox-registry-inspect.txt",
        "sandbox-ubuntu-packages.tsv",
        "sandbox-vulnerability-scan.json",
        "subjects.json",
    ))),
}


class CustodyError(RuntimeError):
    pass


def fail(message: str) -> None:
    raise CustodyError(message)


def require_linux_support() -> None:
    if sys.platform != "linux":
        fail("Release artifact custody requires a Linux runner.")
    for name in ("O_DIRECTORY", "O_NOFOLLOW", "O_CLOEXEC"):
        if not hasattr(os, name):
            fail(f"Release artifact custody is missing required flag {name}.")
    if os.open not in os.supports_dir_fd or os.stat not in os.supports_dir_fd:
        fail("Release artifact custody requires openat/fstatat dir_fd support.")
    if os.stat not in os.supports_follow_symlinks:
        fail("Release artifact custody requires no-follow fstatat support.")


def validate_component(value: str, label: str) -> str:
    if value in ("", ".", "..") or COMPONENT.fullmatch(value) is None:
        fail(f"{label} is not a bounded path component: {value!r}")
    return value


def relative_components(workspace: Path, evidence_dir: Path) -> tuple[tuple[str, ...], tuple[str, ...]]:
    if not workspace.is_absolute() or workspace.anchor != "/":
        fail("Workspace must be an absolute Linux path anchored at '/'.")
    if any(part in ("", ".", "..") for part in workspace.parts[1:]):
        fail("Workspace must contain only bounded absolute path components.")
    if evidence_dir.is_absolute():
        fail("Evidence directory must be repository-relative.")
    raw = PurePosixPath(evidence_dir.as_posix())
    if not raw.parts or any(part in ("", ".", "..") for part in raw.parts):
        fail("Evidence directory must contain only bounded repository-relative components.")
    workspace_parts = tuple(validate_component(part, "Workspace component") for part in workspace.parts[1:])
    evidence_parts = tuple(validate_component(part, "Evidence directory component") for part in raw.parts)
    return workspace_parts, evidence_parts


def validate_directory_identity(parent_fd: int, name: str, child_fd: int) -> None:
    opened = os.fstat(child_fd)
    linked = os.stat(name, dir_fd=parent_fd, follow_symlinks=False)
    if not stat.S_ISDIR(opened.st_mode) or not stat.S_ISDIR(linked.st_mode):
        fail(f"Release evidence path component is not a directory: {name!r}")
    if (opened.st_dev, opened.st_ino) != (linked.st_dev, linked.st_ino):
        fail(f"Release evidence directory identity drifted while opening: {name!r}")


def open_existing_directory(workspace: Path, evidence_dir: Path) -> int:
    require_linux_support()
    workspace_parts, evidence_parts = relative_components(workspace, evidence_dir)
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC
    current_fd = os.open("/", flags)
    try:
        for component in (*workspace_parts, *evidence_parts):
            next_fd = os.open(component, flags, dir_fd=current_fd)
            try:
                validate_directory_identity(current_fd, component, next_fd)
            except BaseException:
                os.close(next_fd)
                raise
            os.close(current_fd)
            current_fd = next_fd
        return current_fd
    except BaseException:
        os.close(current_fd)
        raise


def validate_reopened_directory_identity(
    workspace: Path,
    evidence_dir: Path,
    directory_fd: int,
) -> None:
    reopened_fd = open_existing_directory(workspace, evidence_dir)
    try:
        opened = os.fstat(directory_fd)
        reopened = os.fstat(reopened_fd)
        if not stat.S_ISDIR(opened.st_mode) or not stat.S_ISDIR(reopened.st_mode):
            fail("Release evidence path no longer resolves to a directory.")
        if (opened.st_dev, opened.st_ino) != (reopened.st_dev, reopened.st_ino):
            fail("Release evidence path identity drifted before custody completion.")
    finally:
        os.close(reopened_fd)


def validate_regular_file(value: os.stat_result, name: str) -> None:
    if not stat.S_ISREG(value.st_mode):
        fail(f"Release artifact member is not a regular file: {name}")
    if value.st_nlink != 1:
        fail(f"Release artifact member has an unsafe link count: {name}")
    if value.st_size < 0 or value.st_size > MAX_FILE_BYTES:
        fail(f"Release artifact member exceeds the reviewed size bound: {name}")


def hash_stable_file(
    directory_fd: int,
    name: str,
    *,
    remaining_total_bytes: int = MAX_TOTAL_BYTES,
) -> dict[str, Any]:
    validate_component(name, "Release artifact member")
    if (
        isinstance(remaining_total_bytes, bool)
        or not isinstance(remaining_total_bytes, int)
        or remaining_total_bytes < 0
        or remaining_total_bytes > MAX_TOTAL_BYTES
    ):
        fail("Release artifact hashing received an invalid aggregate byte budget.")
    flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC
    file_fd = os.open(name, flags, dir_fd=directory_fd)
    try:
        before = os.fstat(file_fd)
        validate_regular_file(before, name)
        if before.st_size > remaining_total_bytes:
            fail("Release artifact exceeds the reviewed aggregate size bound.")
        read_limit = min(MAX_FILE_BYTES, remaining_total_bytes)
        digest = hashlib.sha256()
        total = 0
        while True:
            block = os.read(file_fd, min(1024 * 1024, read_limit + 1 - total))
            if not block:
                break
            total += len(block)
            if total > remaining_total_bytes:
                fail("Release artifact exceeds the reviewed aggregate size bound.")
            if total > MAX_FILE_BYTES:
                fail(f"Release artifact member exceeds the reviewed size bound: {name}")
            digest.update(block)
        after = os.fstat(file_fd)
        linked = os.stat(name, dir_fd=directory_fd, follow_symlinks=False)
        validate_regular_file(after, name)
        validate_regular_file(linked, name)
        identity = (before.st_dev, before.st_ino)
        if identity != (after.st_dev, after.st_ino) or identity != (linked.st_dev, linked.st_ino):
            fail(f"Release artifact member identity drifted while hashing: {name}")
        if before.st_size != total or after.st_size != total or linked.st_size != total:
            fail(f"Release artifact member length drifted while hashing: {name}")
        os.fchmod(file_fd, 0o400)
        locked = os.fstat(file_fd)
        locked_linked = os.stat(name, dir_fd=directory_fd, follow_symlinks=False)
        validate_regular_file(locked, name)
        validate_regular_file(locked_linked, name)
        if identity != (locked.st_dev, locked.st_ino) or identity != (locked_linked.st_dev, locked_linked.st_ino):
            fail(f"Release artifact member identity drifted while locking: {name}")
        if locked.st_mode & 0o222 or locked_linked.st_mode & 0o222:
            fail(f"Release artifact member remained writable after finalization: {name}")
        return {"path": name, "sha256": digest.hexdigest(), "size": total}
    finally:
        os.close(file_fd)


def hash_contract_files(directory_fd: int, expected: Sequence[str]) -> list[dict[str, Any]]:
    files: list[dict[str, Any]] = []
    total = 0
    for name in expected:
        item = hash_stable_file(
            directory_fd,
            name,
            remaining_total_bytes=MAX_TOTAL_BYTES - total,
        )
        files.append(item)
        total += item["size"]
        if total > MAX_TOTAL_BYTES:
            fail("Release artifact exceeds the reviewed aggregate size bound.")
    return files


def read_stable_bytes(directory_fd: int, name: str, maximum_bytes: int) -> bytes:
    validate_component(name, "Release artifact member")
    flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC
    file_fd = os.open(name, flags, dir_fd=directory_fd)
    try:
        before = os.fstat(file_fd)
        validate_regular_file(before, name)
        if before.st_size > maximum_bytes:
            fail(f"Release artifact member exceeds its reviewed read bound: {name}")
        chunks: list[bytes] = []
        total = 0
        while True:
            block = os.read(file_fd, min(1024 * 1024, maximum_bytes + 1 - total))
            if not block:
                break
            chunks.append(block)
            total += len(block)
            if total > maximum_bytes:
                fail(f"Release artifact member exceeds its reviewed read bound: {name}")
        after = os.fstat(file_fd)
        linked = os.stat(name, dir_fd=directory_fd, follow_symlinks=False)
        validate_regular_file(after, name)
        validate_regular_file(linked, name)
        identity = (before.st_dev, before.st_ino)
        if identity != (after.st_dev, after.st_ino) or identity != (linked.st_dev, linked.st_ino):
            fail(f"Release artifact member identity drifted while reading: {name}")
        if before.st_size != total or after.st_size != total or linked.st_size != total:
            fail(f"Release artifact member length drifted while reading: {name}")
        os.fchmod(file_fd, 0o400)
        locked = os.fstat(file_fd)
        locked_linked = os.stat(name, dir_fd=directory_fd, follow_symlinks=False)
        validate_regular_file(locked, name)
        validate_regular_file(locked_linked, name)
        if identity != (locked.st_dev, locked.st_ino) or identity != (locked_linked.st_dev, locked_linked.st_ino):
            fail(f"Release artifact member identity drifted while locking: {name}")
        if locked.st_mode & 0o222 or locked_linked.st_mode & 0o222:
            fail(f"Release artifact member remained writable after verification: {name}")
        return b"".join(chunks)
    finally:
        os.close(file_fd)


def canonical_manifest(args: argparse.Namespace, files: list[dict[str, Any]]) -> bytes:
    document = {
        "schema": SCHEMA,
        "status": STATUS,
        "contract": args.contract,
        "artifactName": args.artifact_name,
        "sourceCommit": args.source_commit,
        "runId": args.run_id,
        "runAttempt": args.run_attempt,
        "files": files,
    }
    return (json.dumps(document, ensure_ascii=True, separators=(",", ":"), sort_keys=True) + "\n").encode("utf-8")


def reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    value: dict[str, Any] = {}
    for key, item in pairs:
        if key in value:
            fail(f"Release artifact custody manifest contains duplicate key: {key!r}")
        value[key] = item
    return value


def validate_manifest(
    payload: bytes,
    args: argparse.Namespace,
    expected: tuple[str, ...],
) -> list[dict[str, Any]]:
    try:
        document = json.loads(
            payload.decode("utf-8"),
            object_pairs_hook=reject_duplicate_keys,
            parse_constant=lambda value: fail(
                f"Release artifact custody manifest contains invalid JSON constant: {value}"
            ),
        )
    except (UnicodeError, json.JSONDecodeError) as error:
        fail(f"Release artifact custody manifest is not strict UTF-8 JSON: {error}")
    if not isinstance(document, dict):
        fail("Release artifact custody manifest root must be an object.")
    required_keys = {
        "schema", "status", "contract", "artifactName", "sourceCommit",
        "runId", "runAttempt", "files",
    }
    if set(document) != required_keys:
        fail("Release artifact custody manifest fields differ from the reviewed schema.")
    expected_context = {
        "schema": SCHEMA,
        "status": STATUS,
        "contract": args.contract,
        "artifactName": args.artifact_name,
        "sourceCommit": args.source_commit,
        "runId": args.run_id,
        "runAttempt": args.run_attempt,
    }
    for key, expected_value in expected_context.items():
        if document[key] != expected_value:
            fail(f"Release artifact custody manifest context mismatch: {key}")
    raw_files = document["files"]
    if not isinstance(raw_files, list) or len(raw_files) != len(expected):
        fail("Release artifact custody manifest file count differs from the reviewed contract.")
    files: list[dict[str, Any]] = []
    for expected_name, item in zip(expected, raw_files, strict=True):
        if not isinstance(item, dict) or set(item) != {"path", "sha256", "size"}:
            fail("Release artifact custody manifest file entry differs from the reviewed schema.")
        if item["path"] != expected_name:
            fail("Release artifact custody manifest file order or membership drifted.")
        if not isinstance(item["sha256"], str) or SHA256.fullmatch(item["sha256"]) is None:
            fail(f"Release artifact custody manifest has an invalid SHA-256: {expected_name}")
        size = item["size"]
        if isinstance(size, bool) or not isinstance(size, int) or size < 0 or size > MAX_FILE_BYTES:
            fail(f"Release artifact custody manifest has an invalid size: {expected_name}")
        files.append({"path": expected_name, "sha256": item["sha256"], "size": size})
    if sum(item["size"] for item in files) > MAX_TOTAL_BYTES:
        fail("Release artifact custody manifest exceeds the reviewed aggregate size bound.")
    if canonical_manifest(args, files) != payload:
        fail("Release artifact custody manifest is not in canonical byte form.")
    return files


def write_manifest(directory_fd: int, payload: bytes) -> None:
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC
    file_fd: int | None = None
    try:
        try:
            file_fd = os.open(MANIFEST_NAME, flags, 0o400, dir_fd=directory_fd)
        except OSError as error:
            if error.errno == errno.EEXIST:
                fail("Refusing to replace a pre-existing release artifact custody manifest.")
            raise
        offset = 0
        while offset < len(payload):
            written = os.write(file_fd, payload[offset:])
            if written <= 0:
                fail("Release artifact custody manifest write made no progress.")
            offset += written
        os.fsync(file_fd)
        value = os.fstat(file_fd)
        validate_regular_file(value, MANIFEST_NAME)
        if value.st_size != len(payload) or value.st_mode & 0o222:
            fail("Release artifact custody manifest did not finalize read-only with the expected length.")
        linked = os.stat(MANIFEST_NAME, dir_fd=directory_fd, follow_symlinks=False)
        validate_regular_file(linked, MANIFEST_NAME)
        if linked.st_size != len(payload) or linked.st_mode & 0o222:
            fail("Release artifact custody manifest pathname is not read-only with the expected length.")
        if (value.st_dev, value.st_ino) != (linked.st_dev, linked.st_ino):
            fail("Release artifact custody manifest pathname identity drifted.")
        os.fsync(directory_fd)
    finally:
        if file_fd is not None:
            os.close(file_fd)


def validate_arguments(args: argparse.Namespace) -> tuple[str, ...]:
    if args.contract not in CONTRACT_FILES:
        fail(f"Unknown release artifact custody contract: {args.contract!r}")
    if ARTIFACT_NAME.fullmatch(args.artifact_name) is None:
        fail("Artifact name is not bounded and canonical.")
    if COMMIT.fullmatch(args.source_commit) is None:
        fail("Source commit must be a lower-case 40-character Git object ID.")
    if RUN_NUMBER.fullmatch(args.run_id) is None or RUN_NUMBER.fullmatch(args.run_attempt) is None:
        fail("Run ID and run attempt must be canonical positive decimal integers.")
    return CONTRACT_FILES[args.contract]


def finalize(args: argparse.Namespace) -> None:
    expected = validate_arguments(args)
    directory_fd = open_existing_directory(args.workspace, args.evidence_dir)
    try:
        observed = os.listdir(directory_fd)
        if any(not isinstance(name, str) for name in observed):
            fail("Release evidence directory returned a non-text member name.")
        expected_set = set(expected)
        observed_set = set(observed)
        if observed_set != expected_set:
            missing = sorted(expected_set - observed_set)
            extra = sorted(observed_set - expected_set)
            fail(f"Release artifact membership differs from the reviewed contract: missing={missing}, extra={extra}")
        files = hash_contract_files(directory_fd, expected)
        manifest_payload = canonical_manifest(args, files)
        write_manifest(directory_fd, manifest_payload)
        required_final = expected_set | {MANIFEST_NAME}
        if set(os.listdir(directory_fd)) != required_final:
            fail("Release artifact membership drifted before directory lock.")
        os.fchmod(directory_fd, 0o500)
        if os.fstat(directory_fd).st_mode & 0o222:
            fail("Release artifact directory remained writable after finalization.")
        os.fsync(directory_fd)

        terminal_payload = read_stable_bytes(directory_fd, MANIFEST_NAME, MAX_MANIFEST_BYTES)
        if terminal_payload != manifest_payload:
            fail("Release artifact custody manifest bytes drifted after directory lock.")
        terminal_manifest_files = validate_manifest(terminal_payload, args, expected)
        terminal_files = hash_contract_files(directory_fd, expected)
        if terminal_manifest_files != files or terminal_files != files:
            fail("Release artifact bytes drifted during terminal reconciliation.")
        if set(os.listdir(directory_fd)) != required_final:
            fail("Release artifact membership drifted during terminal reconciliation.")
        validate_reopened_directory_identity(args.workspace, args.evidence_dir, directory_fd)
    finally:
        os.close(directory_fd)


def verify(args: argparse.Namespace) -> None:
    expected = validate_arguments(args)
    directory_fd = open_existing_directory(args.workspace, args.evidence_dir)
    try:
        required = set(expected) | {MANIFEST_NAME}
        observed = os.listdir(directory_fd)
        if any(not isinstance(name, str) for name in observed) or set(observed) != required:
            fail("Downloaded release artifact membership differs from its finalized contract.")
        payload = read_stable_bytes(directory_fd, MANIFEST_NAME, MAX_MANIFEST_BYTES)
        manifest_files = validate_manifest(payload, args, expected)
        observed_files = hash_contract_files(directory_fd, expected)
        if observed_files != manifest_files:
            fail("Downloaded release artifact bytes differ from the canonical custody manifest.")
        if set(os.listdir(directory_fd)) != required:
            fail("Downloaded release artifact membership drifted before directory lock.")
        os.fchmod(directory_fd, 0o500)
        if os.fstat(directory_fd).st_mode & 0o222:
            fail("Downloaded release artifact directory remained writable after verification.")
        os.fsync(directory_fd)

        terminal_payload = read_stable_bytes(directory_fd, MANIFEST_NAME, MAX_MANIFEST_BYTES)
        if terminal_payload != payload:
            fail("Downloaded release artifact manifest bytes drifted after directory lock.")
        terminal_manifest_files = validate_manifest(terminal_payload, args, expected)
        terminal_observed_files = hash_contract_files(directory_fd, expected)
        if terminal_manifest_files != manifest_files or terminal_observed_files != manifest_files:
            fail("Downloaded release artifact bytes drifted during terminal reconciliation.")
        if set(os.listdir(directory_fd)) != required:
            fail("Downloaded release artifact membership drifted during terminal reconciliation.")
        validate_reopened_directory_identity(args.workspace, args.evidence_dir, directory_fd)
    finally:
        os.close(directory_fd)


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    subparsers = parser.add_subparsers(dest="command", required=True)
    for command in ("finalize", "verify"):
        command_parser = subparsers.add_parser(command)
        command_parser.add_argument("--workspace", required=True, type=Path)
        command_parser.add_argument("--evidence-dir", required=True, type=Path)
        command_parser.add_argument("--contract", required=True, choices=tuple(CONTRACT_FILES))
        command_parser.add_argument("--artifact-name", required=True)
        command_parser.add_argument("--source-commit", required=True)
        command_parser.add_argument("--run-id", required=True)
        command_parser.add_argument("--run-attempt", required=True)
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = parse_args(argv)
    try:
        if args.command == "finalize":
            finalize(args)
            print(f"Release artifact custody finalized: {args.artifact_name}")
        else:
            verify(args)
            print(f"Downloaded release artifact custody verified: {args.artifact_name}")
        return 0
    except (CustodyError, OSError) as error:
        print(f"Release artifact custody failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
