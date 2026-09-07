#!/usr/bin/env python3
"""Fail-closed validation for the isolated Event archive restore artifact."""

from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import os
import re
import stat
import sys
from pathlib import Path
from typing import Any

SCHEMA = "coding-agent-event-archive-restore-artifact-validation/v1"
ENTRYPOINT = "CodingAgent.EventArchiveRestore"
SQL_FILE = "event-archive-restore-target.sql"
MAX_FILES = 4096
MAX_TOTAL_BYTES = 512 * 1024 * 1024
SHA256_HEX = re.compile(r"^[0-9a-f]{64}$")

ALLOWED_FIRST_PARTY_FILES = {
    "CodingAgent.Domain.dll",
    "CodingAgent.Domain.pdb",
    "CodingAgent.EventArchive.Core.dll",
    "CodingAgent.EventArchive.Core.pdb",
    "CodingAgent.EventArchiveRestore.deps.json",
    "CodingAgent.EventArchiveRestore.dll",
    "CodingAgent.EventArchiveRestore.pdb",
    "CodingAgent.EventArchiveRestore.runtimeconfig.json",
    "CodingAgent.EventRetention.Core.dll",
    "CodingAgent.EventRetention.Core.pdb",
}
EXPECTED_FIRST_PARTY_LIBRARIES = {
    "CodingAgent.Domain",
    "CodingAgent.EventArchive.Core",
    "CodingAgent.EventArchiveRestore",
    "CodingAgent.EventRetention.Core",
}
BANNED_DEPENDENCY_PREFIXES = (
    "Azure.AI.OpenAI",
    "CodingAgent.Api",
    "CodingAgent.Application",
    "CodingAgent.EventArchive",
    "CodingAgent.EventRetention",
    "CodingAgent.Infrastructure",
    "Microsoft.AspNetCore",
    "Microsoft.SemanticKernel",
    "OpenAI",
    "OpenTelemetry",
)


class ValidationError(ValueError):
    """A safe validation failure suitable for CI output."""


def fail(message: str) -> None:
    raise ValidationError(message)


def absolute_without_resolving(path: Path) -> Path:
    return Path(os.path.abspath(os.fspath(path)))


def strict_json_loads(payload: str, label: str) -> Any:
    def reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                fail(f"{label} contains a duplicate JSON member: {key}.")
            result[key] = value
        return result

    def reject_nonstandard_constant(value: str) -> None:
        fail(f"{label} contains a non-standard JSON constant: {value}.")

    try:
        return json.loads(
            payload,
            object_pairs_hook=reject_duplicate_keys,
            parse_constant=reject_nonstandard_constant,
        )
    except json.JSONDecodeError as error:
        raise ValidationError(f"{label} contains invalid JSON.") from error


def metadata_has_reparse_point(path: Path, metadata: os.stat_result) -> bool:
    del path
    attributes = getattr(metadata, "st_file_attributes", 0)
    marker = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
    return stat.S_ISLNK(metadata.st_mode) or bool(attributes & marker)


def lstat(path: Path, label: str) -> os.stat_result:
    try:
        return path.lstat()
    except OSError as error:
        raise ValidationError(f"{label} is missing or unreadable: {path.name}.") from error


def require_physical_directory(path: Path, label: str) -> os.stat_result:
    metadata = lstat(path, label)
    if metadata_has_reparse_point(path, metadata):
        fail(f"{label} must not be a symlink or Windows reparse point/junction.")
    if not stat.S_ISDIR(metadata.st_mode):
        fail(f"{label} must be a physical directory.")
    return metadata


def require_regular_file(
    path: Path, label: str, maximum_bytes: int | None = None
) -> os.stat_result:
    metadata = lstat(path, label)
    if metadata_has_reparse_point(path, metadata):
        fail(f"{label} must not be a symlink or Windows reparse point.")
    if not stat.S_ISREG(metadata.st_mode):
        fail(f"{label} must be a regular file.")
    link_count = getattr(metadata, "st_nlink", None)
    if isinstance(link_count, int) and link_count > 1:
        fail(f"{label} must not be hard-linked; observed link count {link_count}.")
    if maximum_bytes is not None and metadata.st_size > maximum_bytes:
        fail(f"{label} exceeds the bounded {maximum_bytes} bytes.")
    return metadata


def stable_identity(metadata: os.stat_result) -> tuple[int, int, int, int]:
    return (metadata.st_dev, metadata.st_ino, metadata.st_size, metadata.st_mtime_ns)


def read_stable_bytes(
    path: Path,
    *,
    label: str,
    maximum_bytes: int,
    expected_identity: tuple[int, int, int, int] | None = None,
) -> bytes:
    before = require_regular_file(path, label, maximum_bytes)
    before_identity = stable_identity(before)
    if expected_identity is not None and before_identity != expected_identity:
        fail(f"{label} changed after artifact tree enumeration.")

    flags = os.O_RDONLY
    for flag in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        if hasattr(os, flag):
            flags |= getattr(os, flag)
    try:
        descriptor = os.open(path, flags)
    except OSError as error:
        raise ValidationError(f"{label} could not be opened without following links.") from error

    try:
        opened = os.fstat(descriptor)
        opened_link_count = getattr(opened, "st_nlink", None)
        if (
            metadata_has_reparse_point(path, opened)
            or not stat.S_ISREG(opened.st_mode)
            or (isinstance(opened_link_count, int) and opened_link_count > 1)
            or stable_identity(opened) != before_identity
        ):
            fail(f"{label} changed identity while being opened.")
        with os.fdopen(descriptor, "rb", closefd=True) as stream:
            descriptor = -1
            payload = stream.read(maximum_bytes + 1)
            opened_after = os.fstat(stream.fileno())
    finally:
        if descriptor >= 0:
            os.close(descriptor)

    if len(payload) > maximum_bytes:
        fail(f"{label} changed beyond the bounded {maximum_bytes} bytes while being read.")
    after = require_regular_file(path, label, maximum_bytes)
    identities = {
        stable_identity(metadata) for metadata in (before, opened, opened_after, after)
    }
    if len(identities) != 1:
        fail(f"{label} changed while it was read.")
    if len(payload) != before.st_size:
        fail(f"{label} size changed while it was read.")
    return payload


def sha256_file(
    path: Path, expected_identity: tuple[int, int, int, int] | None = None
) -> str:
    payload = read_stable_bytes(
        path,
        label=f"Artifact file {path.name}",
        maximum_bytes=MAX_TOTAL_BYTES,
        expected_identity=expected_identity,
    )
    return hashlib.sha256(payload).hexdigest()


def read_strict_text(
    path: Path,
    *,
    maximum_bytes: int,
    require_lf_only: bool = True,
    expected_identity: tuple[int, int, int, int] | None = None,
) -> str:
    data = read_stable_bytes(
        path,
        label=f"Artifact text file {path.name}",
        maximum_bytes=maximum_bytes,
        expected_identity=expected_identity,
    )
    if data.startswith(b"\xef\xbb\xbf"):
        fail(f"Artifact text file must not contain a UTF-8 BOM: {path.name}.")
    if b"\x00" in data:
        fail(f"Artifact text file contains forbidden NUL bytes: {path.name}.")
    if require_lf_only and b"\r" in data:
        fail(f"Artifact text file contains forbidden carriage-return bytes: {path.name}.")
    try:
        text = data.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise ValidationError(f"Artifact text file is not strict UTF-8: {path.name}.") from error
    if require_lf_only and not text.endswith("\n"):
        fail(f"Artifact text file must end with LF: {path.name}.")
    return text


def raise_walk_error(error: OSError) -> None:
    raise ValidationError("Artifact tree could not be enumerated completely.") from error


def enumerate_files(
    root: Path, report_path: Path
) -> tuple[list[Path], int, dict[Path, tuple[int, int, int, int]]]:
    files: list[Path] = []
    identities: dict[Path, tuple[int, int, int, int]] = {}
    total_bytes = 0

    for current, directories, names in os.walk(
        root, topdown=True, followlinks=False, onerror=raise_walk_error
    ):
        current_path = Path(current)
        directories.sort()
        names.sort()
        for directory in directories:
            candidate = current_path / directory
            metadata = lstat(candidate, "Artifact directory")
            relative = candidate.relative_to(root).as_posix()
            if metadata_has_reparse_point(candidate, metadata):
                fail(
                    "Artifact contains a symlinked or Windows reparse-point/junction "
                    f"directory: {relative}."
                )
            if not stat.S_ISDIR(metadata.st_mode):
                fail(f"Artifact contains a non-directory path in its directory tree: {relative}.")
        for name in names:
            candidate = current_path / name
            relative = candidate.relative_to(root).as_posix()
            if candidate == report_path:
                fail("Artifact validation report must not pre-exist; stale evidence is forbidden.")
            metadata = require_regular_file(candidate, f"Artifact file {relative}")
            files.append(candidate)
            identities[candidate] = stable_identity(metadata)
            total_bytes += metadata.st_size
            if len(files) > MAX_FILES:
                fail(f"Artifact contains more than the bounded {MAX_FILES} files.")
            if total_bytes > MAX_TOTAL_BYTES:
                fail(f"Artifact exceeds the bounded {MAX_TOTAL_BYTES} bytes.")

    files.sort(key=lambda item: item.relative_to(root).as_posix())
    return files, total_bytes, identities


def require_unchanged_enumerated_tree(
    root: Path,
    report_path: Path,
    expected_files: list[Path],
    expected_total_bytes: int,
    expected_identities: dict[Path, tuple[int, int, int, int]],
) -> None:
    observed_files, observed_total_bytes, observed_identities = enumerate_files(root, report_path)
    if (
        observed_files != expected_files
        or observed_total_bytes != expected_total_bytes
        or observed_identities != expected_identities
    ):
        fail("Artifact tree changed after its initial enumeration.")


def validate_file_tree(root: Path, files: list[Path]) -> list[str]:
    first_party: list[str] = []
    for path in files:
        relative = path.relative_to(root)
        relative_text = relative.as_posix()
        lowered_parts = [part.lower() for part in relative.parts]
        lowered_name = path.name.lower()

        if "app_data" in lowered_parts or lowered_name.startswith("appsettings"):
            fail(f"Restore artifact contains runtime configuration or data: {relative_text}.")
        if "staticwebassets" in lowered_name:
            fail(f"Restore artifact contains web-host assets: {relative_text}.")
        if path.suffix.lower() == ".exe":
            fail(f"Restore artifact contains a native or sibling executable: {relative_text}.")
        if lowered_name.endswith(".runtimeconfig.json") and path.name != f"{ENTRYPOINT}.runtimeconfig.json":
            fail(f"Restore artifact contains a sibling runtime configuration: {relative_text}.")
        if lowered_name.endswith(".deps.json") and path.name != f"{ENTRYPOINT}.deps.json":
            fail(f"Restore artifact contains a sibling dependency manifest: {relative_text}.")

        if path.name.startswith("CodingAgent."):
            if len(relative.parts) != 1 or path.name not in ALLOWED_FIRST_PARTY_FILES:
                fail(f"Restore artifact contains an unexpected first-party file: {relative_text}.")
            first_party.append(path.name)

    missing = sorted(ALLOWED_FIRST_PARTY_FILES.difference(first_party))
    if missing:
        fail(f"Restore artifact is missing expected first-party files: {missing}.")
    return sorted(first_party)


def validate_dependency_manifest(
    path: Path, expected_identity: tuple[int, int, int, int] | None = None
) -> tuple[list[str], int]:
    text = read_strict_text(
        path,
        maximum_bytes=4 * 1024 * 1024,
        require_lf_only=False,
        expected_identity=expected_identity,
    )
    payload = strict_json_loads(text, "Restore dependency manifest")
    if not isinstance(payload, dict):
        fail("Restore dependency manifest must contain a JSON object.")
    libraries = payload.get("libraries")
    targets = payload.get("targets")
    if not isinstance(libraries, dict) or not libraries:
        fail("Restore dependency manifest has no library graph.")
    if not isinstance(targets, dict) or len(targets) != 1:
        fail("Restore dependency manifest must contain exactly one target graph.")

    library_names: list[str] = []
    for raw_key in libraries:
        if not isinstance(raw_key, str) or "/" not in raw_key:
            fail("Restore dependency manifest contains an invalid library identity.")
        name, version = raw_key.rsplit("/", maxsplit=1)
        if not name or not version:
            fail("Restore dependency manifest contains an empty library name or version.")
        library_names.append(name)
        if name not in EXPECTED_FIRST_PARTY_LIBRARIES and any(
            name == prefix or name.startswith(prefix + ".")
            for prefix in BANNED_DEPENDENCY_PREFIXES
        ):
            fail(f"Restore dependency graph contains a forbidden runtime dependency: {name}.")

    first_party = sorted(name for name in library_names if name.startswith("CodingAgent."))
    if set(first_party) != EXPECTED_FIRST_PARTY_LIBRARIES or len(first_party) != len(set(first_party)):
        fail(
            "Restore dependency graph has an unexpected first-party closure: "
            f"expected={sorted(EXPECTED_FIRST_PARTY_LIBRARIES)}, observed={first_party}."
        )
    return first_party, len(library_names)


def validate_sql_payload(
    root: Path, identities: dict[Path, tuple[int, int, int, int]]
) -> str:
    sql_path = root / "sql" / SQL_FILE
    checksum_path = root / "sql" / f"{SQL_FILE}.sha256"
    if sql_path not in identities or checksum_path not in identities:
        fail("Restore SQL payload or checksum was not present during artifact enumeration.")
    sql_text = read_strict_text(
        sql_path,
        maximum_bytes=1024 * 1024,
        expected_identity=identities[sql_path],
    )
    normalized_sql = " ".join(sql_text.split())
    required_sql_contracts = (
        "CREATE ROLE coding_agent_event_archive_restore AUTHORIZATION dbo;",
        "CREATE ROLE coding_agent_event_archive_restore_recovery AUTHORIZATION dbo;",
        "GRANT SELECT ON OBJECT::agent.EventArchiveRestoreTarget TO coding_agent_event_archive_restore_recovery;",
        "GRANT SELECT ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;",
        "GRANT SELECT ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;",
        "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.EventArchiveRestoreTarget TO coding_agent_event_archive_restore_recovery;",
        "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;",
        "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;",
        "DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION, CREATE ROLE, CREATE USER, EXECUTE TO coding_agent_event_archive_restore;",
        "DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION, CREATE ROLE, CREATE USER, EXECUTE TO coding_agent_event_archive_restore_recovery;",
    )
    if "IMPERSONATE ANY USER" in normalized_sql:
        fail("Restore SQL payload contains the nonexistent database-wide IMPERSONATE ANY USER permission.")
    for required_contract in required_sql_contracts:
        if required_contract not in normalized_sql:
            fail(
                "Restore SQL payload is missing a required restore/recovery role contract: "
                f"{required_contract}"
            )
    checksum_text = read_strict_text(
        checksum_path,
        maximum_bytes=1024,
        expected_identity=identities[checksum_path],
    )
    match = re.fullmatch(rf"([0-9a-f]{{64}})  {re.escape(SQL_FILE)}\n", checksum_text)
    if match is None or not SHA256_HEX.fullmatch(match.group(1)):
        fail("Restore SQL checksum file has an invalid canonical format.")
    actual = sha256_file(sql_path, identities[sql_path])
    if not hmac.compare_digest(match.group(1), actual):
        fail("Restore SQL checksum does not match the published SQL payload.")
    return actual


def validate_artifact(root: Path, report_path: Path | None = None) -> dict[str, Any]:
    raw_root = absolute_without_resolving(root)
    require_physical_directory(raw_root, "Restore artifact root")
    root = raw_root.resolve(strict=True)
    require_physical_directory(root, "Restore artifact root")

    if report_path is None:
        fail("Validation report path is required.")
    raw_report_path = absolute_without_resolving(report_path)
    if raw_report_path.name != "validation-report.json":
        fail("Validation report must be the new validation-report.json file at the artifact root.")
    require_physical_directory(raw_report_path.parent, "Validation report parent")
    try:
        report_parent = raw_report_path.parent.resolve(strict=True)
    except OSError as error:
        raise ValidationError("Validation report parent is missing or unreadable.") from error
    if report_parent != root:
        fail("Validation report must be the new validation-report.json file at the artifact root.")
    report_path = root / "validation-report.json"
    if os.path.lexists(report_path):
        fail("Artifact validation report must not pre-exist; stale evidence is forbidden.")

    required = (
        root / f"{ENTRYPOINT}.dll",
        root / f"{ENTRYPOINT}.deps.json",
        root / f"{ENTRYPOINT}.runtimeconfig.json",
        root / "published-help.txt",
    )
    for path in required:
        require_regular_file(path, f"Required artifact file {path.name}")

    files, total_bytes, identities = enumerate_files(root, report_path)
    first_party_files = validate_file_tree(root, files)

    help_path = root / "published-help.txt"
    dependency_manifest_path = root / f"{ENTRYPOINT}.deps.json"
    entrypoint_path = root / f"{ENTRYPOINT}.dll"
    help_text = read_strict_text(
        help_path,
        maximum_bytes=64 * 1024,
        expected_identity=identities[help_path],
    )
    for required_phrase in (
        "CodingAgent isolated Event archive restore, evidence recovery, and evidence verifier",
        "Restore to a new File Job Store directory:",
        "Restore to an empty marker-bound isolated SQL Server database:",
        "Recover final evidence after target commit when only the prepared receipt remains:",
        "Verify authenticated restore evidence and its schema-matched sibling prepared receipt (read-only):",
        "--runtime-policy <strict-read-only-json>",
        "--runtime-observation <strict-dsse-json>",
        "--runtime-observation-trust-bundle <strict-json>",
        "--runtime-observation-trust-bundle-sha256 <64-lowercase-hex>",
        "--runtime-observation-min-sequence <positive-integer>",
        "--runtime-observation-min-trust-bundle-sequence <positive-integer>",
        "reads both the strict runtime policy and signed runtime observation three times",
        "authenticated v3 prepared receipt before commit",
        "publishing v4 final evidence",
        "Evidence recovery reads its current runtime policy and signed runtime observation twice.",
        "The observation is trusted only because a pinned organizational key signed the DSSE statement",
        "verification does not independently prove that the observer correctly read Kubernetes or that the cluster enforced the claimed controls",
        "A prepared receipt is never a success signal.",
        "cannot prove the original commit time",
        "SQL evidence recovery must use a separately provisioned SELECT-only identity",
        "coding_agent_event_archive_restore_recovery",
        "ApplicationIntent=ReadOnly is only a routing intent, not an authorization boundary",
    ):
        if required_phrase not in help_text:
            fail(f"Published restore help is missing a required contract phrase: {required_phrase}")

    first_party_libraries, library_count = validate_dependency_manifest(
        dependency_manifest_path, identities[dependency_manifest_path]
    )
    sql_sha256 = validate_sql_payload(root, identities)
    entrypoint_sha256 = sha256_file(entrypoint_path, identities[entrypoint_path])
    dependency_manifest_sha256 = sha256_file(
        dependency_manifest_path, identities[dependency_manifest_path]
    )
    require_unchanged_enumerated_tree(
        root, report_path, files, total_bytes, identities
    )

    return {
        "schema": SCHEMA,
        "validationPassed": True,
        "artifact": {
            "fileCount": len(files),
            "totalBytes": total_bytes,
            "entrypoint": f"{ENTRYPOINT}.dll",
            "entrypointSha256": entrypoint_sha256,
            "dependencyManifestSha256": dependency_manifest_sha256,
            "dependencyLibraryCount": library_count,
            "firstPartyFiles": first_party_files,
            "firstPartyLibraries": first_party_libraries,
            "sqlSha256": sql_sha256,
        },
    }


def write_report(path: Path, report: dict[str, Any]) -> None:
    path = absolute_without_resolving(path)
    if path.name != "validation-report.json":
        fail("Validation report output name must be validation-report.json.")
    require_physical_directory(path.parent, "Validation report parent")

    payload = (json.dumps(report, indent=2, sort_keys=True) + "\n").encode("utf-8")
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL
    for flag in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        if hasattr(os, flag):
            flags |= getattr(os, flag)
    try:
        descriptor = os.open(path, flags, 0o600)
    except FileExistsError as error:
        raise ValidationError("Validation report already exists; overwrite is forbidden.") from error
    with os.fdopen(descriptor, "wb") as stream:
        stream.write(payload)
        stream.flush()
        os.fsync(stream.fileno())


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("artifact", type=Path)
    parser.add_argument("--report", required=True, type=Path)
    args = parser.parse_args()
    try:
        report = validate_artifact(args.artifact, args.report)
        write_report(args.report, report)
        artifact = report["artifact"]
        print(
            "Event archive restore artifact isolation passed: "
            f"{artifact['fileCount']} files, {artifact['dependencyLibraryCount']} libraries, "
            f"SQL sha256={artifact['sqlSha256']}."
        )
        return 0
    except (OSError, ValidationError) as error:
        print(f"Event archive restore artifact isolation failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
