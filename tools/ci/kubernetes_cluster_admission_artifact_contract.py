#!/usr/bin/env python3
"""Manage fail-closed, attempt-bound Kubernetes cluster-admission evidence."""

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

EVIDENCE_SCHEMA = "coding-agent-kubernetes-cluster-admission-artifacts/v1"
ARTIFACT_DIRECTORY = Path("artifacts/kubernetes-cluster-admission")
STATUS_FILE_NAME = "gate-status.json"
KIND_LOG_DIRECTORY_NAME = "kind-logs"
MAX_STATUS_BYTES = 1024 * 1024
MAX_EVIDENCE_FILES = 2048
MAX_EVIDENCE_DIRECTORIES = 1024
MAX_EVIDENCE_DEPTH = 12
MAX_RELATIVE_PATH_BYTES = 768
MAX_PATH_COMPONENT_BYTES = 255
MAX_TOTAL_EVIDENCE_BYTES = 512 * 1024 * 1024
MAX_KIND_LOG_FILE_BYTES = 64 * 1024 * 1024
ATTEMPT_ID_PATTERN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", re.ASCII)
REASON_PATTERN = re.compile(r"^[a-z0-9][a-z0-9-]{0,63}$", re.ASCII)
SHA256_PATTERN = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
TEMPORARY_STATUS_PATTERN = re.compile(r"^\.gate-status\.[0-9a-f]{32}\.tmp$", re.ASCII)
TERMINAL_STATES = frozenset({"failed", "passed"})


@dataclass(frozen=True)
class ArtifactSpec:
    maximum_bytes: int
    content: str = "text"
    allow_empty: bool = False


def text(maximum_bytes: int, *, allow_empty: bool = False) -> ArtifactSpec:
    return ArtifactSpec(maximum_bytes, "text", allow_empty)


def json_document(maximum_bytes: int) -> ArtifactSpec:
    return ArtifactSpec(maximum_bytes, "json", False)


TOP_LEVEL_ARTIFACT_SPECS: dict[str, ArtifactSpec] = {
    "admission-evidence.json": json_document(512 * 1024),
    "cleanup-rollback-preflight-admission.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "cleanup-rollback-preflight-admission.stdout.txt": text(16 * 1024 * 1024),
    "cluster-cleanup-evidence.json": json_document(256 * 1024),
    "docker-info.stderr.txt": text(4 * 1024 * 1024, allow_empty=True),
    "docker-server-version.json": json_document(256 * 1024),
    "docker-tls-materialization-probe-apply.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "docker-tls-materialization-probe-apply.stdout.txt": text(16 * 1024 * 1024),
    "docker-tls-materialization-probe-init-logs.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "docker-tls-materialization-probe-init-logs.stdout.txt": text(16 * 1024 * 1024),
    "docker-tls-materialization-probe-job-live.json": json_document(16 * 1024 * 1024),
    "docker-tls-materialization-probe-pods-live.json": json_document(32 * 1024 * 1024),
    "docker-tls-materialization-probe-verify-logs.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "docker-tls-materialization-probe-verify-logs.stdout.txt": text(16 * 1024 * 1024),
    "docker-tls-materialization-probe-wait.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "docker-tls-materialization-probe-wait.stdout.txt": text(16 * 1024 * 1024),
    "docker-tls-materialization-probe.yaml": text(2 * 1024 * 1024),
    "downloaded-tool-sha256.txt": text(256 * 1024),
    "input-sha256.txt": text(256 * 1024),
    "kind-create.stderr.txt": text(32 * 1024 * 1024, allow_empty=True),
    "kind-create.stdout.txt": text(32 * 1024 * 1024),
    "kind-delete.stderr.txt": text(32 * 1024 * 1024, allow_empty=True),
    "kind-delete.stdout.txt": text(32 * 1024 * 1024, allow_empty=True),
    "kind-export-logs.stderr.txt": text(32 * 1024 * 1024, allow_empty=True),
    "kind-export-logs.stdout.txt": text(32 * 1024 * 1024, allow_empty=True),
    "kind-node-container-identity.json": json_document(2 * 1024 * 1024),
    "kind-node-image-identity.json": json_document(32 * 1024 * 1024),
    "kind-nodes.txt": text(256 * 1024),
    "kind-post-cleanup-clusters.stderr.txt": text(4 * 1024 * 1024, allow_empty=True),
    "kind-post-cleanup-clusters.stdout.txt": text(4 * 1024 * 1024, allow_empty=True),
    "kind-pre-cleanup-clusters.stderr.txt": text(4 * 1024 * 1024, allow_empty=True),
    "kind-pre-cleanup-clusters.stdout.txt": text(4 * 1024 * 1024, allow_empty=True),
    "kind-version.txt": text(256 * 1024),
    "kubectl-client-version.json": json_document(2 * 1024 * 1024),
    "kubernetes-version.json": json_document(4 * 1024 * 1024),
    "namespace-apply.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "namespace-apply.stdout.txt": text(16 * 1024 * 1024),
    "namespace-live.json": json_document(8 * 1024 * 1024),
    "rendered-base-admission.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "rendered-base-admission.stdout.txt": text(16 * 1024 * 1024),
    "sql-migration-admission.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "sql-migration-admission.stdout.txt": text(16 * 1024 * 1024),
    "submission-admission-control-admission.stderr.txt": text(16 * 1024 * 1024, allow_empty=True),
    "submission-admission-control-admission.stdout.txt": text(16 * 1024 * 1024),
}


class ContractError(ValueError):
    """Raised when cluster-admission evidence violates its lifecycle contract."""


@dataclass(frozen=True)
class EvidenceScan:
    files: dict[str, Path]
    directories: tuple[Path, ...]


def fail(message: str) -> None:
    raise ContractError(message)


def absolute_without_resolving(path: Path) -> Path:
    return Path(os.path.abspath(os.fspath(path)))


def metadata_has_reparse_point(metadata: os.stat_result) -> bool:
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
    if metadata_has_reparse_point(metadata):
        fail(f"{context} must not be a symlink or reparse point: {path}")
    if not stat.S_ISDIR(metadata.st_mode):
        fail(f"{context} is not a directory: {path}")
    return metadata


def require_private_regular_file(path: Path, context: str) -> os.stat_result:
    metadata = lstat(path, context)
    if metadata_has_reparse_point(metadata):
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
            "Cluster-admission artifact attempt ID must be 1-128 ASCII letters, digits, "
            "dots, underscores or hyphens and must begin with a letter or digit."
        )
    return value


def validate_reason(reason: str) -> str:
    if not REASON_PATTERN.fullmatch(reason):
        fail(
            "Cluster-admission artifact failure reason must be a lowercase hyphenated "
            "token of at most 64 bytes."
        )
    return reason


def reject_duplicate_pairs(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    value: dict[str, Any] = {}
    for name, item in pairs:
        if name in value:
            fail(f"JSON contains duplicate property {name!r}.")
        value[name] = item
    return value


def parse_strict_json(text_value: str, context: str) -> Any:
    try:
        return json.loads(
            text_value,
            object_pairs_hook=reject_duplicate_pairs,
            parse_constant=lambda value: fail(
                f"{context} contains non-finite JSON value {value!r}."
            ),
        )
    except ContractError:
        raise
    except (TypeError, ValueError, json.JSONDecodeError) as error:
        fail(f"{context} is not strict JSON: {error}")


def validate_path_component(component: str, context: str) -> None:
    if component in {"", ".", ".."} or component.startswith("."):
        fail(f"{context} contains a hidden or unsafe path component: {component!r}")
    if "/" in component or "\\" in component:
        fail(f"{context} contains a path separator in a component: {component!r}")
    if any(ord(character) < 32 or ord(character) == 127 for character in component):
        fail(f"{context} contains a control character: {component!r}")
    try:
        encoded = component.encode("utf-8", errors="strict")
    except UnicodeEncodeError as error:
        fail(f"{context} is not strict UTF-8: {component!r}: {error}")
    if len(encoded) > MAX_PATH_COMPONENT_BYTES:
        fail(f"{context} contains a path component longer than {MAX_PATH_COMPONENT_BYTES} bytes.")


def validate_relative_path(relative_path: str) -> str:
    if not isinstance(relative_path, str):
        fail("Cluster-admission artifact path must be a string.")
    try:
        encoded = relative_path.encode("utf-8", errors="strict")
    except UnicodeEncodeError as error:
        fail(f"Cluster-admission artifact path is not strict UTF-8: {relative_path!r}: {error}")
    if not encoded or len(encoded) > MAX_RELATIVE_PATH_BYTES:
        fail(
            "Cluster-admission artifact path must be between 1 and "
            f"{MAX_RELATIVE_PATH_BYTES} UTF-8 bytes."
        )
    components = relative_path.split("/")
    for component in components:
        validate_path_component(component, f"Cluster-admission artifact path {relative_path!r}")
    if relative_path in TOP_LEVEL_ARTIFACT_SPECS:
        return relative_path
    if len(components) >= 2 and components[0] == KIND_LOG_DIRECTORY_NAME:
        return relative_path
    fail(f"Cluster-admission artifact path is outside the reviewed evidence namespace: {relative_path!r}")


def read_regular_bytes(path: Path, context: str, maximum_bytes: int) -> bytes:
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
    if len(payload) > maximum_bytes:
        fail(f"{context} exceeds the {maximum_bytes}-byte limit: {path}")
    return payload


def validate_text(payload: bytes, context: str, *, allow_empty: bool) -> str:
    if not payload:
        if allow_empty:
            return ""
        fail(f"{context} must not be empty.")
    if payload.startswith(b"\xef\xbb\xbf"):
        fail(f"{context} must be UTF-8 without BOM.")
    if b"\x00" in payload:
        fail(f"{context} contains a NUL byte.")
    if b"\r" in payload:
        fail(f"{context} must be LF-only.")
    if not payload.endswith(b"\n"):
        fail(f"{context} must end with LF.")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        fail(f"{context} is not strict UTF-8: {error}")


def read_reviewed_artifact(path: Path, relative_path: str) -> tuple[bytes, dict[str, object]]:
    validated_path = validate_relative_path(relative_path)
    spec = TOP_LEVEL_ARTIFACT_SPECS.get(validated_path)
    if spec is None:
        payload = read_regular_bytes(
            path,
            f"kind diagnostic artifact {validated_path}",
            MAX_KIND_LOG_FILE_BYTES,
        )
    else:
        payload = read_regular_bytes(
            path,
            f"cluster-admission artifact {validated_path}",
            spec.maximum_bytes,
        )
        if spec.content in {"text", "json"}:
            text_value = validate_text(
                payload,
                f"cluster-admission artifact {validated_path}",
                allow_empty=spec.allow_empty,
            )
            if spec.content == "json":
                parse_strict_json(text_value, f"cluster-admission artifact {validated_path}")
    return payload, {
        "path": validated_path,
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
    require_physical_directory(directory, "cluster-admission artifact directory")
    output = directory / STATUS_FILE_NAME
    try:
        output.lstat()
    except FileNotFoundError:
        pass
    else:
        require_private_regular_file(output, "cluster-admission gate status")
    payload = status_payload(document)
    if len(payload) > MAX_STATUS_BYTES:
        fail(f"cluster-admission gate status exceeds the {MAX_STATUS_BYTES}-byte limit.")
    temporary = directory / f".gate-status.{uuid.uuid4().hex}.tmp"
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
    try:
        descriptor = os.open(temporary, flags, 0o600)
        with os.fdopen(descriptor, "wb", closefd=True) as stream:
            stream.write(payload)
            stream.flush()
            os.fsync(stream.fileno())
        require_private_regular_file(temporary, "temporary cluster-admission gate status")
        require_physical_directory(directory, "cluster-admission artifact directory")
        os.replace(temporary, output)
        sync_directory(directory)
        observed = read_regular_bytes(output, "cluster-admission gate status", MAX_STATUS_BYTES)
        if observed != payload:
            fail("cluster-admission gate status changed during atomic publication.")
    finally:
        try:
            temporary.unlink()
        except FileNotFoundError:
            pass


def scan_evidence(directory: Path) -> EvidenceScan:
    require_physical_directory(directory, "cluster-admission artifact directory")
    files: dict[str, Path] = {}
    directories: list[Path] = []
    pending: list[tuple[Path, tuple[str, ...]]] = [(directory, ())]
    while pending:
        current, parent_components = pending.pop()
        require_physical_directory(current, "cluster-admission evidence directory")
        with os.scandir(current) as iterator:
            entries = sorted(iterator, key=lambda entry: entry.name)
        for entry in entries:
            component = entry.name
            if not parent_components and (
                component == STATUS_FILE_NAME or TEMPORARY_STATUS_PATTERN.fullmatch(component)
            ):
                relative_path = component
            else:
                validate_path_component(component, "cluster-admission evidence entry")
                relative_path = "/".join((*parent_components, component))
                if len(relative_path.encode("utf-8", errors="strict")) > MAX_RELATIVE_PATH_BYTES:
                    fail(
                        "Cluster-admission evidence entry exceeds the maximum relative path length: "
                        f"{relative_path!r}"
                    )
            path = current / component
            metadata = path.lstat()
            if metadata_has_reparse_point(metadata):
                fail(f"cluster-admission evidence entry must not be a symlink or reparse point: {path}")
            if stat.S_ISDIR(metadata.st_mode):
                if not parent_components and component != KIND_LOG_DIRECTORY_NAME:
                    fail(f"cluster-admission artifact directory contains an unreviewed directory: {component}")
                if parent_components and parent_components[0] != KIND_LOG_DIRECTORY_NAME:
                    fail(f"cluster-admission artifact directory contains an unreviewed directory: {relative_path}")
                components = (*parent_components, component)
                if len(components) > MAX_EVIDENCE_DEPTH:
                    fail(
                        "cluster-admission evidence directory exceeds the maximum depth: "
                        f"{relative_path}"
                    )
                directories.append(path)
                if len(directories) > MAX_EVIDENCE_DIRECTORIES:
                    fail(
                        "cluster-admission evidence exceeds the maximum directory count of "
                        f"{MAX_EVIDENCE_DIRECTORIES}."
                    )
                pending.append((path, components))
                continue
            if not stat.S_ISREG(metadata.st_mode):
                fail(f"cluster-admission evidence entry is not a regular file: {path}")
            if metadata.st_nlink != 1:
                fail(
                    "cluster-admission evidence file must have exactly one hard link, observed "
                    f"{metadata.st_nlink}: {path}"
                )
            if parent_components:
                validate_relative_path(relative_path)
            elif (
                component != STATUS_FILE_NAME
                and not TEMPORARY_STATUS_PATTERN.fullmatch(component)
                and component not in TOP_LEVEL_ARTIFACT_SPECS
            ):
                fail(f"cluster-admission artifact directory contains an unreviewed file: {component}")
            if relative_path in files:
                fail(f"cluster-admission artifact directory contains duplicate entry: {relative_path!r}")
            files[relative_path] = path
            if len(files) > MAX_EVIDENCE_FILES + 2:
                fail(
                    "cluster-admission evidence exceeds the maximum file count of "
                    f"{MAX_EVIDENCE_FILES}."
                )
    return EvidenceScan(files, tuple(directories))


def safe_unlink(path: Path, context: str) -> None:
    require_private_regular_file(path, context)
    path.unlink()
    try:
        path.lstat()
    except FileNotFoundError:
        return
    fail(f"{context} still exists after unlink: {path}")


def ensure_artifact_parent(repository_root: Path) -> Path:
    root = absolute_without_resolving(repository_root)
    require_physical_directory(root, "repository root")
    artifacts = root / ARTIFACT_DIRECTORY.parts[0]
    try:
        artifacts.lstat()
    except FileNotFoundError:
        os.mkdir(artifacts, 0o700)
    require_physical_directory(artifacts, "repository artifact directory")
    return artifacts


def artifact_directory(repository_root: Path) -> Path:
    artifacts = ensure_artifact_parent(repository_root)
    directory = artifacts / ARTIFACT_DIRECTORY.parts[1]
    require_physical_directory(directory, "cluster-admission artifact directory")
    return directory


def clean_previous_directory(directory: Path) -> None:
    scan = scan_evidence(directory)
    for relative_path, path in sorted(
        scan.files.items(), key=lambda item: item[0].count("/"), reverse=True
    ):
        safe_unlink(path, f"stale cluster-admission artifact {relative_path}")
    for path in sorted(scan.directories, key=lambda item: len(item.parts), reverse=True):
        require_physical_directory(path, "stale cluster-admission evidence directory")
        path.rmdir()
    directory.rmdir()


def running_status(attempt_id: str) -> dict[str, object]:
    return {
        "schema": EVIDENCE_SCHEMA,
        "attemptId": attempt_id,
        "state": "running",
        "files": [],
    }


def prepare(repository_root: Path, attempt_id: str | None = None) -> str:
    validated_attempt = validate_attempt_id(attempt_id, generate=True)
    artifacts = ensure_artifact_parent(repository_root)
    directory = artifacts / ARTIFACT_DIRECTORY.parts[1]
    try:
        directory.lstat()
    except FileNotFoundError:
        pass
    else:
        require_physical_directory(directory, "cluster-admission artifact directory")
        clean_previous_directory(directory)
    os.mkdir(directory, 0o700)
    require_physical_directory(directory, "cluster-admission artifact directory")
    write_status(directory, running_status(validated_attempt))
    if read_status(directory) != running_status(validated_attempt):
        fail("fresh cluster-admission gate status does not match the running contract.")
    scan = scan_evidence(directory)
    if set(scan.files) != {STATUS_FILE_NAME} or scan.directories:
        fail("fresh cluster-admission artifact directory contains unexpected entries.")
    return validated_attempt


def validate_file_records(value: Any, state: str) -> list[dict[str, object]]:
    if not isinstance(value, list):
        fail("cluster-admission gate status files must be an array.")
    if len(value) > MAX_EVIDENCE_FILES:
        fail(
            "cluster-admission gate status exceeds the maximum file count of "
            f"{MAX_EVIDENCE_FILES}."
        )
    records: list[dict[str, object]] = []
    observed_paths: list[str] = []
    total_bytes = 0
    for index, item in enumerate(value):
        if not isinstance(item, dict) or set(item) != {"path", "length", "sha256"}:
            fail(f"cluster-admission gate status file record {index} has unexpected properties.")
        relative_path = item.get("path")
        length = item.get("length")
        digest = item.get("sha256")
        if not isinstance(relative_path, str):
            fail(f"cluster-admission gate status file record {index} has an invalid path.")
        validate_relative_path(relative_path)
        if not isinstance(length, int) or isinstance(length, bool) or length < 0:
            fail(f"cluster-admission gate status file record {index} has an invalid length.")
        if not isinstance(digest, str) or not SHA256_PATTERN.fullmatch(digest):
            fail(f"cluster-admission gate status file record {index} has an invalid SHA-256 digest.")
        total_bytes += length
        if total_bytes > MAX_TOTAL_EVIDENCE_BYTES:
            fail(
                "cluster-admission gate status exceeds the maximum total evidence size of "
                f"{MAX_TOTAL_EVIDENCE_BYTES} bytes."
            )
        observed_paths.append(relative_path)
        records.append({"path": relative_path, "length": length, "sha256": digest})
    if observed_paths != sorted(observed_paths) or len(observed_paths) != len(set(observed_paths)):
        fail("cluster-admission gate status file records must have unique paths in lexical order.")
    if state == "passed":
        observed_top_level = {path for path in observed_paths if "/" not in path}
        if observed_top_level != set(TOP_LEVEL_ARTIFACT_SPECS):
            fail("passed cluster-admission gate status must bind the complete reviewed top-level artifact set.")
        if not any(path.startswith(f"{KIND_LOG_DIRECTORY_NAME}/") for path in observed_paths):
            fail("passed cluster-admission gate status must bind at least one kind diagnostic log file.")
    return records


def validate_status_document(document: Any) -> dict[str, object]:
    if not isinstance(document, dict):
        fail("cluster-admission gate status must contain a top-level JSON object.")
    state = document.get("state")
    if state not in {"running", "failed", "passed"}:
        fail("cluster-admission gate status has an invalid state.")
    expected_properties = {"schema", "attemptId", "state", "files"}
    if state == "failed":
        expected_properties.add("failure")
    if set(document) != expected_properties:
        fail(f"cluster-admission gate status state {state!r} has unexpected properties.")
    if document.get("schema") != EVIDENCE_SCHEMA:
        fail("cluster-admission gate status has an unexpected schema.")
    attempt_id = document.get("attemptId")
    if not isinstance(attempt_id, str):
        fail("cluster-admission gate status attemptId must be a string.")
    validate_attempt_id(attempt_id, generate=False)
    records = validate_file_records(document.get("files"), str(state))
    if state == "running" and records:
        fail("running cluster-admission gate status must not claim terminal artifact bindings.")
    if state == "failed":
        failure = document.get("failure")
        if not isinstance(failure, dict) or set(failure) != {"exitCode", "reason"}:
            fail("failed cluster-admission gate status has an invalid failure object.")
        exit_code = failure.get("exitCode")
        reason = failure.get("reason")
        if not isinstance(exit_code, int) or isinstance(exit_code, bool) or not 1 <= exit_code <= 255:
            fail("failed cluster-admission gate status exitCode must be between 1 and 255.")
        if not isinstance(reason, str):
            fail("failed cluster-admission gate status reason must be a string.")
        validate_reason(reason)
    return document


def read_status(directory: Path) -> dict[str, object]:
    payload = read_regular_bytes(
        directory / STATUS_FILE_NAME,
        "cluster-admission gate status",
        MAX_STATUS_BYTES,
    )
    text_value = validate_text(payload, "cluster-admission gate status", allow_empty=False)
    return validate_status_document(
        parse_strict_json(text_value, "cluster-admission gate status")
    )


def require_attempt(status: dict[str, object], attempt_id: str) -> None:
    if status.get("attemptId") != attempt_id:
        fail(
            "cluster-admission gate status belongs to a different attempt: "
            f"expected {attempt_id!r}, observed {status.get('attemptId')!r}."
        )


def collect_records(directory: Path, relative_paths: Iterable[str]) -> list[dict[str, object]]:
    records: list[dict[str, object]] = []
    total_bytes = 0
    for relative_path in sorted(relative_paths):
        payload, record = read_reviewed_artifact(
            directory.joinpath(*relative_path.split("/")),
            relative_path,
        )
        total_bytes += len(payload)
        if total_bytes > MAX_TOTAL_EVIDENCE_BYTES:
            fail(
                "cluster-admission evidence exceeds the maximum total size of "
                f"{MAX_TOTAL_EVIDENCE_BYTES} bytes."
            )
        records.append(record)
    return records


def verify(
    repository_root: Path,
    attempt_id: str,
    allowed_states: frozenset[str] = TERMINAL_STATES,
) -> dict[str, object]:
    validated_attempt = validate_attempt_id(attempt_id, generate=False)
    if not allowed_states or not allowed_states <= {"running", "failed", "passed"}:
        fail("cluster-admission verifier received an invalid allowed-state set.")
    directory = artifact_directory(repository_root)
    scan = scan_evidence(directory)
    if STATUS_FILE_NAME not in scan.files:
        fail("cluster-admission artifact directory is missing gate-status.json.")
    for relative_path in scan.files:
        if TEMPORARY_STATUS_PATTERN.fullmatch(relative_path):
            fail(
                "cluster-admission artifact directory contains an incomplete status publication: "
                f"{relative_path}"
            )
    status = read_status(directory)
    require_attempt(status, validated_attempt)
    state = str(status["state"])
    if state not in allowed_states:
        fail(
            f"cluster-admission gate state {state!r} is not one of the allowed states: "
            f"{', '.join(sorted(allowed_states))}."
        )
    records = status["files"]
    assert isinstance(records, list)
    bound_paths = {str(record["path"]) for record in records}
    observed_paths = set(scan.files) - {STATUS_FILE_NAME}
    if state == "running":
        if observed_paths:
            fail("running cluster-admission evidence is not uploadable while partial files exist.")
    elif observed_paths != bound_paths:
        fail(
            "cluster-admission artifact entries do not match gate-status.json bindings: "
            f"expected {sorted(bound_paths)}, observed {sorted(observed_paths)}."
        )
    observed_records = collect_records(directory, bound_paths)
    if observed_records != records:
        fail(
            "cluster-admission artifact content does not match gate-status.json length and "
            "SHA-256 bindings."
        )
    final_status = read_status(directory)
    if final_status != status:
        fail("cluster-admission gate status changed during verification.")
    return status


def complete(repository_root: Path, attempt_id: str) -> dict[str, object]:
    validated_attempt = validate_attempt_id(attempt_id, generate=False)
    directory = artifact_directory(repository_root)
    status = read_status(directory)
    require_attempt(status, validated_attempt)
    if status.get("state") == "passed":
        return verify(repository_root, validated_attempt, frozenset({"passed"}))
    if status.get("state") != "running":
        fail("a failed cluster-admission artifact attempt cannot transition to passed.")
    scan = scan_evidence(directory)
    for relative_path in scan.files:
        if TEMPORARY_STATUS_PATTERN.fullmatch(relative_path):
            fail(
                "cluster-admission completion refuses an incomplete status publication: "
                f"{relative_path}"
            )
    observed_paths = set(scan.files) - {STATUS_FILE_NAME}
    observed_top_level = {path for path in observed_paths if "/" not in path}
    if observed_top_level != set(TOP_LEVEL_ARTIFACT_SPECS):
        fail(
            "cluster-admission completion requires the exact reviewed top-level file set: "
            f"expected {sorted(TOP_LEVEL_ARTIFACT_SPECS)}, observed {sorted(observed_top_level)}."
        )
    if not any(path.startswith(f"{KIND_LOG_DIRECTORY_NAME}/") for path in observed_paths):
        fail("cluster-admission completion requires at least one kind diagnostic log file.")
    document = {
        "schema": EVIDENCE_SCHEMA,
        "attemptId": validated_attempt,
        "state": "passed",
        "files": collect_records(directory, observed_paths),
    }
    write_status(directory, document)
    return verify(repository_root, validated_attempt, frozenset({"passed"}))


def mark_failed(
    repository_root: Path,
    attempt_id: str,
    exit_code: int,
    reason: str,
) -> dict[str, object]:
    validated_attempt = validate_attempt_id(attempt_id, generate=False)
    validated_reason = validate_reason(reason)
    if isinstance(exit_code, bool) or not 1 <= exit_code <= 255:
        fail("cluster-admission artifact failure exit code must be between 1 and 255.")
    directory = artifact_directory(repository_root)
    status = read_status(directory)
    require_attempt(status, validated_attempt)
    if status.get("state") == "failed":
        return verify(repository_root, validated_attempt, frozenset({"failed"}))
    if status.get("state") != "running":
        fail("a passed cluster-admission artifact attempt cannot be downgraded to failed.")
    scan = scan_evidence(directory)
    for relative_path, path in list(scan.files.items()):
        if TEMPORARY_STATUS_PATTERN.fullmatch(relative_path):
            safe_unlink(path, f"incomplete cluster-admission status publication {relative_path}")
    scan = scan_evidence(directory)
    records: list[dict[str, object]] = []
    total_bytes = 0
    evidence_paths = sorted(set(scan.files) - {STATUS_FILE_NAME})
    for relative_path in evidence_paths:
        path = scan.files[relative_path]
        try:
            payload, record = read_reviewed_artifact(path, relative_path)
        except ContractError:
            safe_unlink(path, f"malformed partial cluster-admission artifact {relative_path}")
            continue
        if total_bytes + len(payload) > MAX_TOTAL_EVIDENCE_BYTES:
            safe_unlink(path, f"oversized partial cluster-admission artifact {relative_path}")
            continue
        total_bytes += len(payload)
        records.append(record)
    document = {
        "schema": EVIDENCE_SCHEMA,
        "attemptId": validated_attempt,
        "state": "failed",
        "files": records,
        "failure": {"exitCode": exit_code, "reason": validated_reason},
    }
    write_status(directory, document)
    return verify(repository_root, validated_attempt, frozenset({"failed"}))


def finalize(repository_root: Path, attempt_id: str) -> dict[str, object]:
    validated_attempt = validate_attempt_id(attempt_id, generate=False)
    directory = artifact_directory(repository_root)
    status = read_status(directory)
    require_attempt(status, validated_attempt)
    if status.get("state") in TERMINAL_STATES:
        return verify(repository_root, validated_attempt, TERMINAL_STATES)
    return mark_failed(repository_root, validated_attempt, 1, "workflow-finalization")


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)

    def add_common(subparser: argparse.ArgumentParser, *, optional_attempt: bool = False) -> None:
        subparser.add_argument("--repository-root", type=Path, default=Path("."))
        subparser.add_argument("--attempt-id", required=not optional_attempt)

    prepare_parser = subparsers.add_parser("prepare", help="start a fresh evidence attempt")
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
    verify_parser = subparsers.add_parser("verify", help="verify terminal evidence")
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
            attempt_id = prepare(args.repository_root, args.attempt_id)
            print(attempt_id)
            return 0
        if args.command == "complete":
            status = complete(args.repository_root, args.attempt_id)
        elif args.command == "fail":
            status = mark_failed(
                args.repository_root,
                args.attempt_id,
                args.exit_code,
                args.reason,
            )
        elif args.command == "finalize":
            status = finalize(args.repository_root, args.attempt_id)
        else:
            allowed_states = frozenset(args.allowed_states or TERMINAL_STATES)
            status = verify(args.repository_root, args.attempt_id, allowed_states)
    except (ContractError, OSError, UnicodeError) as error:
        print(f"Cluster-admission artifact contract failed: {error}", file=sys.stderr)
        return 1
    print(
        "Cluster-admission artifact contract passed: "
        f"attempt={status['attemptId']} state={status['state']} files={len(status['files'])}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
