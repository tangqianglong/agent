#!/usr/bin/env python3
"""Manage fail-closed, attempt-bound Kubernetes manifest-gate artifacts."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import stat
import sys
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable

EVIDENCE_SCHEMA = "coding-agent-kubernetes-gate-artifacts/v1"
ARTIFACT_DIRECTORY = Path("artifacts/kubernetes")
STATUS_FILE_NAME = "gate-status.json"
MAX_STATUS_BYTES = 128 * 1024
ATTEMPT_ID_PATTERN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", re.ASCII)
REASON_PATTERN = re.compile(r"^[a-z0-9][a-z0-9-]{0,63}$", re.ASCII)
SHA256_PATTERN = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
TEMPORARY_STATUS_PATTERN = re.compile(r"^\.gate-status\.[0-9a-f]{32}\.tmp$", re.ASCII)
TERMINAL_STATES = frozenset({"failed", "passed"})


@dataclass(frozen=True)
class ArtifactSpec:
    maximum_bytes: int
    json_document: bool = False


ARTIFACT_SPECS: dict[str, ArtifactSpec] = {
    "kube-linter.json": ArtifactSpec(8 * 1024 * 1024, json_document=True),
    "kubeconform.json": ArtifactSpec(4 * 1024 * 1024, json_document=True),
    "kubernetes-schema-bundle.json": ArtifactSpec(256 * 1024, json_document=True),
    "rendered-azure-key-vault-overlay.yaml": ArtifactSpec(4 * 1024 * 1024),
    "rendered-base.yaml": ArtifactSpec(4 * 1024 * 1024),
    "toolchain-and-input-sha256.txt": ArtifactSpec(64 * 1024),
    "validation-input.yaml": ArtifactSpec(6 * 1024 * 1024),
}


class ContractError(ValueError):
    """Raised when the artifact lifecycle or evidence violates its contract."""


def fail(message: str) -> None:
    raise ContractError(message)


def absolute_without_resolving(path: Path) -> Path:
    return Path(os.path.abspath(os.fspath(path)))


def metadata_has_reparse_point(path: Path, metadata: os.stat_result) -> bool:
    attributes = getattr(metadata, "st_file_attributes", 0)
    return stat.S_ISLNK(metadata.st_mode) or bool(
        attributes & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    )


def lstat(path: Path, context: str) -> os.stat_result:
    try:
        return path.lstat()
    except FileNotFoundError:
        fail(f"{context} is missing: {path}")


def require_physical_directory(path: Path, context: str) -> os.stat_result:
    metadata = lstat(path, context)
    if metadata_has_reparse_point(path, metadata):
        fail(f"{context} must not be a symlink or reparse point: {path}")
    if not stat.S_ISDIR(metadata.st_mode):
        fail(f"{context} is not a directory: {path}")
    return metadata


def require_private_regular_file(path: Path, context: str) -> os.stat_result:
    metadata = lstat(path, context)
    if metadata_has_reparse_point(path, metadata):
        fail(f"{context} must not be a symlink or reparse point: {path}")
    if not stat.S_ISREG(metadata.st_mode):
        fail(f"{context} is not a regular file: {path}")
    if metadata.st_nlink != 1:
        fail(f"{context} must have exactly one hard link, observed {metadata.st_nlink}: {path}")
    return metadata


def validate_attempt_id(attempt_id: str | None, *, generate: bool) -> str:
    value = attempt_id or (uuid.uuid4().hex if generate else "")
    if not ATTEMPT_ID_PATTERN.fullmatch(value):
        fail(
            "Kubernetes artifact attempt ID must be 1-128 ASCII letters, digits, dots, "
            "underscores or hyphens and must begin with a letter or digit."
        )
    return value


def validate_reason(reason: str) -> str:
    if not REASON_PATTERN.fullmatch(reason):
        fail("Kubernetes artifact failure reason must be a lowercase hyphenated token of at most 64 bytes.")
    return reason


def reject_duplicate_pairs(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    value: dict[str, Any] = {}
    for name, item in pairs:
        if name in value:
            fail(f"JSON contains duplicate property {name!r}.")
        value[name] = item
    return value


def parse_strict_json(text: str, context: str) -> Any:
    try:
        return json.loads(
            text,
            object_pairs_hook=reject_duplicate_pairs,
            parse_constant=lambda value: fail(
                f"{context} contains non-finite JSON value {value!r}."
            ),
        )
    except ContractError:
        raise
    except (TypeError, ValueError, json.JSONDecodeError) as error:
        fail(f"{context} is not strict JSON: {error}")


def read_strict_text(path: Path, context: str, maximum_bytes: int) -> tuple[bytes, str]:
    metadata = require_private_regular_file(path, context)
    if metadata.st_size > maximum_bytes:
        fail(f"{context} exceeds the {maximum_bytes}-byte limit: {path}")
    payload = path.read_bytes()
    final_metadata = require_private_regular_file(path, context)
    if (
        final_metadata.st_size != metadata.st_size
        or final_metadata.st_mtime_ns != metadata.st_mtime_ns
        or final_metadata.st_ino != metadata.st_ino
        or final_metadata.st_dev != metadata.st_dev
    ):
        fail(f"{context} changed while it was being read: {path}")
    if len(payload) != metadata.st_size:
        fail(f"{context} length changed while it was being read: {path}")
    if not payload:
        fail(f"{context} must not be empty: {path}")
    if len(payload) > maximum_bytes:
        fail(f"{context} exceeds the {maximum_bytes}-byte limit: {path}")
    if payload.startswith(b"\xef\xbb\xbf"):
        fail(f"{context} must be UTF-8 without BOM: {path}")
    if b"\x00" in payload:
        fail(f"{context} contains a NUL byte: {path}")
    if b"\r" in payload:
        fail(f"{context} must be LF-only: {path}")
    if not payload.endswith(b"\n"):
        fail(f"{context} must end with LF: {path}")
    try:
        text = payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        fail(f"{context} is not strict UTF-8: {path}: {error}")
    return payload, text


def read_artifact(path: Path, name: str) -> tuple[bytes, dict[str, object]]:
    spec = ARTIFACT_SPECS[name]
    payload, text = read_strict_text(path, f"Kubernetes artifact {name}", spec.maximum_bytes)
    if spec.json_document:
        document = parse_strict_json(text, f"Kubernetes artifact {name}")
        if not isinstance(document, dict):
            fail(f"Kubernetes artifact {name} must contain a top-level JSON object.")
    return payload, {
        "path": name,
        "length": len(payload),
        "sha256": hashlib.sha256(payload).hexdigest(),
    }


def status_payload(document: dict[str, object]) -> bytes:
    return (
        json.dumps(document, ensure_ascii=True, indent=2, separators=(",", ": ")) + "\n"
    ).encode("utf-8")


def sync_directory(path: Path) -> None:
    flags = os.O_RDONLY | getattr(os, "O_DIRECTORY", 0)
    try:
        descriptor = os.open(path, flags)
    except OSError:
        return
    try:
        try:
            os.fsync(descriptor)
        except OSError:
            pass
    finally:
        os.close(descriptor)


def write_status(directory: Path, document: dict[str, object]) -> None:
    require_physical_directory(directory, "Kubernetes artifact directory")
    output = directory / STATUS_FILE_NAME
    try:
        output.lstat()
    except FileNotFoundError:
        pass
    else:
        require_private_regular_file(output, "Kubernetes artifact gate status")

    payload = status_payload(document)
    temporary = directory / f".gate-status.{uuid.uuid4().hex}.tmp"
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
    try:
        descriptor = os.open(temporary, flags, 0o600)
        with os.fdopen(descriptor, "wb", closefd=True) as stream:
            stream.write(payload)
            stream.flush()
            os.fsync(stream.fileno())
        require_private_regular_file(temporary, "temporary Kubernetes artifact gate status")
        require_physical_directory(directory, "Kubernetes artifact directory")
        os.replace(temporary, output)
        sync_directory(directory)
        observed, _ = read_strict_text(
            output, "Kubernetes artifact gate status", MAX_STATUS_BYTES
        )
        if observed != payload:
            fail("Kubernetes artifact gate status changed during atomic publication.")
    finally:
        try:
            temporary.unlink()
        except FileNotFoundError:
            pass


def directory_entries(directory: Path) -> dict[str, Path]:
    require_physical_directory(directory, "Kubernetes artifact directory")
    entries: dict[str, Path] = {}
    with os.scandir(directory) as iterator:
        for entry in iterator:
            if entry.name in entries:
                fail(f"Kubernetes artifact directory contains duplicate entry {entry.name!r}.")
            entries[entry.name] = directory / entry.name
    return entries


def safe_unlink(path: Path, context: str) -> None:
    require_private_regular_file(path, context)
    path.unlink()
    try:
        path.lstat()
    except FileNotFoundError:
        return
    fail(f"{context} still exists after unlink: {path}")


def ensure_artifact_parent(repository_root: Path, artifact_root: Path | None = None) -> Path:
    root = absolute_without_resolving(repository_root)
    require_physical_directory(root, "repository root")
    if artifact_root is not None:
        if not artifact_root.is_absolute() or ".." in artifact_root.parts:
            fail("external Kubernetes artifact root must be an absolute path without traversal.")
        external = absolute_without_resolving(artifact_root)
        if external.is_relative_to(root) or root.is_relative_to(external):
            fail("external Kubernetes artifact root must be disjoint from the repository root.")
        # The caller creates a dedicated parent; never resolve through a link or create
        # arbitrary configured ancestors. Every external attempt is exclusive below it.
        for ancestor in reversed((external, *external.parents)):
            require_physical_directory(ancestor, "external Kubernetes artifact root ancestor")
        return external
    artifacts = root / ARTIFACT_DIRECTORY.parts[0]
    try:
        artifacts.lstat()
    except FileNotFoundError:
        os.mkdir(artifacts, 0o700)
    require_physical_directory(artifacts, "repository artifact directory")
    return artifacts


def artifact_directory(repository_root: Path, artifact_root: Path | None = None) -> Path:
    artifacts = ensure_artifact_parent(repository_root, artifact_root)
    directory = artifacts / ARTIFACT_DIRECTORY.parts[1]
    require_physical_directory(directory, "Kubernetes artifact directory")
    return directory


def clean_previous_directory(directory: Path) -> None:
    entries = directory_entries(directory)
    for name, path in entries.items():
        if (
            name not in ARTIFACT_SPECS
            and name != STATUS_FILE_NAME
            and not TEMPORARY_STATUS_PATTERN.fullmatch(name)
        ):
            fail(f"Kubernetes artifact directory contains an unreviewed stale entry: {name}")
        safe_unlink(path, f"stale Kubernetes artifact {name}")
    directory.rmdir()


def running_status(attempt_id: str) -> dict[str, object]:
    return {
        "schema": EVIDENCE_SCHEMA,
        "attemptId": attempt_id,
        "state": "running",
        "files": [],
    }


def prepare(repository_root: Path, attempt_id: str | None = None, *, artifact_root: Path | None = None) -> str:
    validated_attempt = validate_attempt_id(attempt_id, generate=artifact_root is None)
    artifacts = ensure_artifact_parent(repository_root, artifact_root)
    directory = artifacts / ARTIFACT_DIRECTORY.parts[1]
    try:
        directory.lstat()
    except FileNotFoundError:
        pass
    else:
        require_physical_directory(directory, "Kubernetes artifact directory")
        if artifact_root is not None:
            fail("external Kubernetes artifact attempt directory already exists; use a fresh dedicated root.")
        clean_previous_directory(directory)
    os.mkdir(directory, 0o700)
    require_physical_directory(directory, "Kubernetes artifact directory")
    write_status(directory, running_status(validated_attempt))
    status = read_status(directory)
    if status != running_status(validated_attempt):
        fail("fresh Kubernetes artifact gate status does not match the running contract.")
    if set(directory_entries(directory)) != {STATUS_FILE_NAME}:
        fail("fresh Kubernetes artifact directory contains unexpected entries.")
    return validated_attempt


def validate_file_records(value: Any, state: str) -> list[dict[str, object]]:
    if not isinstance(value, list):
        fail("Kubernetes artifact gate status files must be an array.")
    records: list[dict[str, object]] = []
    observed_names: list[str] = []
    for index, item in enumerate(value):
        if not isinstance(item, dict) or set(item) != {"path", "length", "sha256"}:
            fail(f"Kubernetes artifact gate status file record {index} has unexpected properties.")
        name = item.get("path")
        length = item.get("length")
        digest = item.get("sha256")
        if not isinstance(name, str) or name not in ARTIFACT_SPECS:
            fail(f"Kubernetes artifact gate status file record {index} has an unreviewed path.")
        if not isinstance(length, int) or isinstance(length, bool) or length <= 0:
            fail(f"Kubernetes artifact gate status file record {index} has an invalid length.")
        if not isinstance(digest, str) or not SHA256_PATTERN.fullmatch(digest):
            fail(f"Kubernetes artifact gate status file record {index} has an invalid SHA-256 digest.")
        observed_names.append(name)
        records.append({"path": name, "length": length, "sha256": digest})
    if observed_names != sorted(observed_names) or len(observed_names) != len(set(observed_names)):
        fail("Kubernetes artifact gate status file records must have unique paths in lexical order.")
    if state == "passed" and set(observed_names) != set(ARTIFACT_SPECS):
        fail("passed Kubernetes artifact gate status must bind the complete reviewed artifact set.")
    return records


def validate_status_document(document: Any) -> dict[str, object]:
    if not isinstance(document, dict):
        fail("Kubernetes artifact gate status must contain a top-level JSON object.")
    state = document.get("state")
    if state not in {"running", "failed", "passed"}:
        fail("Kubernetes artifact gate status has an invalid state.")
    expected_properties = {"schema", "attemptId", "state", "files"}
    if state == "failed":
        expected_properties.add("failure")
    if set(document) != expected_properties:
        fail(f"Kubernetes artifact gate status state {state!r} has unexpected properties.")
    if document.get("schema") != EVIDENCE_SCHEMA:
        fail("Kubernetes artifact gate status has an unexpected schema.")
    attempt_id = document.get("attemptId")
    if not isinstance(attempt_id, str):
        fail("Kubernetes artifact gate status attemptId must be a string.")
    validate_attempt_id(attempt_id, generate=False)
    records = validate_file_records(document.get("files"), state)
    if state == "running" and records:
        fail("running Kubernetes artifact gate status must not claim terminal artifact bindings.")
    if state == "failed":
        failure = document.get("failure")
        if not isinstance(failure, dict) or set(failure) != {"exitCode", "reason"}:
            fail("failed Kubernetes artifact gate status has an invalid failure object.")
        exit_code = failure.get("exitCode")
        reason = failure.get("reason")
        if not isinstance(exit_code, int) or isinstance(exit_code, bool) or not 1 <= exit_code <= 255:
            fail("failed Kubernetes artifact gate status exitCode must be between 1 and 255.")
        if not isinstance(reason, str):
            fail("failed Kubernetes artifact gate status reason must be a string.")
        validate_reason(reason)
    return document


def read_status(directory: Path) -> dict[str, object]:
    _, text = read_strict_text(
        directory / STATUS_FILE_NAME,
        "Kubernetes artifact gate status",
        MAX_STATUS_BYTES,
    )
    return validate_status_document(parse_strict_json(text, "Kubernetes artifact gate status"))


def require_attempt(status: dict[str, object], attempt_id: str) -> None:
    if status.get("attemptId") != attempt_id:
        fail(
            "Kubernetes artifact gate status belongs to a different attempt: "
            f"expected {attempt_id!r}, observed {status.get('attemptId')!r}."
        )


def collect_records(directory: Path, names: Iterable[str]) -> list[dict[str, object]]:
    return [read_artifact(directory / name, name)[1] for name in sorted(names)]


def verify(
    repository_root: Path,
    attempt_id: str,
    allowed_states: frozenset[str] = TERMINAL_STATES,
    *, artifact_root: Path | None = None,
) -> dict[str, object]:
    validated_attempt = validate_attempt_id(attempt_id, generate=False)
    if not allowed_states or not allowed_states <= {"running", "failed", "passed"}:
        fail("Kubernetes artifact verifier received an invalid allowed-state set.")
    directory = artifact_directory(repository_root, artifact_root)
    entries = directory_entries(directory)
    if STATUS_FILE_NAME not in entries:
        fail("Kubernetes artifact directory is missing gate-status.json.")
    for name in entries:
        if TEMPORARY_STATUS_PATTERN.fullmatch(name):
            fail(f"Kubernetes artifact directory contains an incomplete status publication: {name}")
        if name != STATUS_FILE_NAME and name not in ARTIFACT_SPECS:
            fail(f"Kubernetes artifact directory contains an unreviewed entry: {name}")

    status = read_status(directory)
    require_attempt(status, validated_attempt)
    state = str(status["state"])
    if state not in allowed_states:
        fail(
            f"Kubernetes artifact gate state {state!r} is not one of the allowed states: "
            f"{', '.join(sorted(allowed_states))}."
        )
    records = status["files"]
    assert isinstance(records, list)
    bound_names = {str(record["path"]) for record in records}
    observed_names = set(entries) - {STATUS_FILE_NAME}
    if state == "running":
        if observed_names:
            fail("running Kubernetes artifact evidence is not uploadable while partial files exist.")
    elif observed_names != bound_names:
        fail(
            "Kubernetes artifact directory entries do not match gate-status.json bindings: "
            f"expected {sorted(bound_names)}, observed {sorted(observed_names)}."
        )
    observed_records = collect_records(directory, bound_names)
    if observed_records != records:
        fail("Kubernetes artifact content does not match gate-status.json length and SHA-256 bindings.")
    final_status = read_status(directory)
    if final_status != status:
        fail("Kubernetes artifact gate status changed during verification.")
    return status


def complete(repository_root: Path, attempt_id: str, *, artifact_root: Path | None = None) -> dict[str, object]:
    validated_attempt = validate_attempt_id(attempt_id, generate=False)
    directory = artifact_directory(repository_root, artifact_root)
    status = read_status(directory)
    require_attempt(status, validated_attempt)
    if status.get("state") != "running":
        fail("only a running Kubernetes artifact attempt can transition to passed.")
    entries = set(directory_entries(directory))
    expected_entries = set(ARTIFACT_SPECS) | {STATUS_FILE_NAME}
    if entries != expected_entries:
        fail(
            "Kubernetes artifact completion requires the exact reviewed file set: "
            f"expected {sorted(expected_entries)}, observed {sorted(entries)}."
        )
    document = {
        "schema": EVIDENCE_SCHEMA,
        "attemptId": validated_attempt,
        "state": "passed",
        "files": collect_records(directory, ARTIFACT_SPECS),
    }
    write_status(directory, document)
    return verify(repository_root, validated_attempt, frozenset({"passed"}), artifact_root=artifact_root)


def mark_failed(
    repository_root: Path,
    attempt_id: str,
    exit_code: int,
    reason: str,
    *, artifact_root: Path | None = None,
) -> dict[str, object]:
    validated_attempt = validate_attempt_id(attempt_id, generate=False)
    validated_reason = validate_reason(reason)
    if isinstance(exit_code, bool) or not 1 <= exit_code <= 255:
        fail("Kubernetes artifact failure exit code must be between 1 and 255.")
    directory = artifact_directory(repository_root, artifact_root)
    status = read_status(directory)
    require_attempt(status, validated_attempt)
    if status.get("state") == "failed":
        return verify(repository_root, validated_attempt, frozenset({"failed"}), artifact_root=artifact_root)
    if status.get("state") != "running":
        fail("a passed Kubernetes artifact attempt cannot be downgraded to failed.")

    entries = directory_entries(directory)
    for name in entries:
        if name == STATUS_FILE_NAME or name in ARTIFACT_SPECS or TEMPORARY_STATUS_PATTERN.fullmatch(name):
            continue
        fail(f"Kubernetes artifact directory contains an unreviewed entry: {name}")
    for name, path in list(entries.items()):
        if TEMPORARY_STATUS_PATTERN.fullmatch(name):
            safe_unlink(path, f"incomplete Kubernetes artifact status publication {name}")

    records: list[dict[str, object]] = []
    for name in sorted(set(entries) & set(ARTIFACT_SPECS)):
        path = directory / name
        try:
            _, record = read_artifact(path, name)
        except ContractError:
            # A failed native tool can leave an empty or truncated reviewed output. Do not
            # upload malformed evidence or bind it into the terminal failure document.
            safe_unlink(path, f"malformed partial Kubernetes artifact {name}")
            continue
        records.append(record)
    document = {
        "schema": EVIDENCE_SCHEMA,
        "attemptId": validated_attempt,
        "state": "failed",
        "files": records,
        "failure": {"exitCode": exit_code, "reason": validated_reason},
    }
    write_status(directory, document)
    return verify(repository_root, validated_attempt, frozenset({"failed"}), artifact_root=artifact_root)


def finalize(repository_root: Path, attempt_id: str, *, artifact_root: Path | None = None) -> dict[str, object]:
    validated_attempt = validate_attempt_id(attempt_id, generate=False)
    directory = artifact_directory(repository_root, artifact_root)
    status = read_status(directory)
    require_attempt(status, validated_attempt)
    if status.get("state") in TERMINAL_STATES:
        return verify(repository_root, validated_attempt, TERMINAL_STATES, artifact_root=artifact_root)
    return mark_failed(
        repository_root,
        validated_attempt,
        1,
        "workflow-finalization",
        artifact_root=artifact_root,
    )


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)

    def add_common(subparser: argparse.ArgumentParser, *, optional_attempt: bool = False) -> None:
        subparser.add_argument("--repository-root", type=Path, default=Path("."))
        subparser.add_argument("--attempt-id", required=not optional_attempt)
        subparser.add_argument("--artifact-root", type=Path,
                               default=os.environ.get("CODING_AGENT_KUBERNETES_ARTIFACT_ROOT"),
                               help="Existing, disjoint, physical parent for an exclusive kubernetes attempt directory.")

    prepare_parser = subparsers.add_parser("prepare", help="start a fresh artifact attempt")
    add_common(prepare_parser, optional_attempt=True)

    complete_parser = subparsers.add_parser("complete", help="atomically commit passed evidence")
    add_common(complete_parser)

    fail_parser = subparsers.add_parser("fail", help="commit safe partial failure evidence")
    add_common(fail_parser)
    fail_parser.add_argument("--exit-code", type=int, required=True)
    fail_parser.add_argument("--reason", default="gate-failed")

    finalize_parser = subparsers.add_parser(
        "finalize", help="make a running attempt terminal before artifact upload"
    )
    add_common(finalize_parser)

    verify_parser = subparsers.add_parser("verify", help="verify terminal artifact evidence")
    add_common(verify_parser)
    verify_parser.add_argument(
        "--allow-state",
        action="append",
        choices=("running", "failed", "passed"),
        dest="allowed_states",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)
    try:
        if args.command == "prepare":
            attempt_id = prepare(args.repository_root, args.attempt_id, artifact_root=args.artifact_root)
            print(attempt_id)
            return 0
        if args.command == "complete":
            status = complete(args.repository_root, args.attempt_id, artifact_root=args.artifact_root)
        elif args.command == "fail":
            status = mark_failed(
                args.repository_root,
                args.attempt_id,
                args.exit_code,
                args.reason,
                artifact_root=args.artifact_root,
            )
        elif args.command == "finalize":
            status = finalize(args.repository_root, args.attempt_id, artifact_root=args.artifact_root)
        else:
            allowed_states = frozenset(args.allowed_states or TERMINAL_STATES)
            status = verify(args.repository_root, args.attempt_id, allowed_states, artifact_root=args.artifact_root)
    except (ContractError, OSError, UnicodeError) as error:
        print(f"Kubernetes artifact contract failed: {error}", file=sys.stderr)
        return 1
    print(
        "Kubernetes artifact contract passed: "
        f"attempt={status['attemptId']} state={status['state']} files={len(status['files'])}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
