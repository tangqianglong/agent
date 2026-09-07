#!/usr/bin/env python3
"""Prepare, finalize, and verify the attested Event archive restore publication."""

from __future__ import annotations

import argparse
import base64
import binascii
import hashlib
import hmac
import importlib.util
import json
import os
import re
import stat
import sys
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

_VALIDATOR_PATH = Path(__file__).resolve().with_name("validate_event_archive_restore_artifact.py")
_VALIDATOR_SPEC = importlib.util.spec_from_file_location(
    "coding_agent_event_archive_restore_artifact_validator", _VALIDATOR_PATH
)
if _VALIDATOR_SPEC is None or _VALIDATOR_SPEC.loader is None:
    raise RuntimeError("Could not load the Event archive restore artifact validator.")
artifact_validator = importlib.util.module_from_spec(_VALIDATOR_SPEC)
_VALIDATOR_SPEC.loader.exec_module(artifact_validator)

PREDICATE_SCHEMA = "coding-agent-event-archive-restore-publication-predicate/v1"
PUBLICATION_SCHEMA = "coding-agent-event-archive-restore-publication/v1"
PREDICATE_SUFFIX = "/attestations/event-archive-restore-publication/v1"
IN_TOTO_STATEMENT_TYPE = "https://in-toto.io/Statement/v1"
IN_TOTO_PAYLOAD_TYPE = "application/vnd.in-toto+json"
SIGSTORE_BUNDLE_MEDIA_TYPE = "application/vnd.dev.sigstore.bundle.v0.3+json"
ARTIFACT_DIRECTORY = "event-archive-restore"
VALIDATION_REPORT = "validation-report.json"
SUBJECTS_MANIFEST = "subjects.sha256"
PREDICATE_FILE = "publication-predicate.json"
BUNDLE_FILE = "attestation-bundle.json"
PUBLICATION_FILE = "publication.json"
MAX_SUBJECTS = 1024
MAX_MANIFEST_BYTES = 512 * 1024
MAX_PREDICATE_BYTES = 1024 * 1024
MAX_BUNDLE_BYTES = 16 * 1024 * 1024
MAX_PUBLICATION_BYTES = 1024 * 1024
SHA256_HEX = re.compile(r"^[0-9a-f]{64}$")
GIT_SHA = re.compile(r"^[0-9a-f]{40}$")
REPOSITORY_ID = re.compile(r"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")
SAFE_SEGMENT = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._+@=-]*$")
SAFE_ATTESTATION_ID = re.compile(r"^[A-Za-z0-9_-]{1,256}$")


class PublicationError(ValueError):
    """A safe fail-closed publication validation error."""


def fail(message: str) -> None:
    raise PublicationError(message)


def require_exact_keys(value: dict[str, Any], expected: set[str], label: str) -> None:
    if set(value) != expected:
        fail(f"{label} contains unexpected or missing fields.")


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
        raise PublicationError(f"{label} contains invalid JSON.") from error


def raise_walk_error(error: OSError) -> None:
    raise PublicationError("Restore publication could not enumerate the complete artifact tree.") from error


def metadata_has_reparse_point(metadata: os.stat_result) -> bool:
    attributes = getattr(metadata, "st_file_attributes", 0)
    marker = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
    return stat.S_ISLNK(metadata.st_mode) or bool(attributes & marker)


def require_directory(path: Path, label: str) -> Path:
    try:
        metadata = path.lstat()
    except OSError as error:
        raise PublicationError(f"{label} is not readable.") from error
    if metadata_has_reparse_point(metadata) or not stat.S_ISDIR(metadata.st_mode):
        fail(f"{label} must be an existing physical non-reparse directory.")
    resolved = path.resolve(strict=True)
    try:
        resolved_metadata = resolved.lstat()
    except OSError as error:
        raise PublicationError(f"{label} canonical path is not readable.") from error
    if metadata_has_reparse_point(resolved_metadata) or not stat.S_ISDIR(resolved_metadata.st_mode):
        fail(f"{label} canonical path must remain a physical non-reparse directory.")
    return resolved


def require_file(path: Path, label: str, maximum_bytes: int | None = None) -> os.stat_result:
    try:
        metadata = path.lstat()
    except OSError as error:
        raise PublicationError(f"{label} is not readable.") from error
    if metadata_has_reparse_point(metadata) or not stat.S_ISREG(metadata.st_mode):
        fail(f"{label} must be a regular physical non-reparse file.")
    link_count = getattr(metadata, "st_nlink", None)
    if isinstance(link_count, int) and link_count > 1:
        fail(f"{label} must not be hard-linked; observed link count {link_count}.")
    if maximum_bytes is not None and metadata.st_size > maximum_bytes:
        fail(f"{label} exceeds its bounded size of {maximum_bytes} bytes.")
    return metadata


def stable_identity(metadata: os.stat_result) -> tuple[int, int, int, int]:
    return (metadata.st_dev, metadata.st_ino, metadata.st_size, metadata.st_mtime_ns)


def read_bytes(path: Path, label: str, maximum_bytes: int) -> bytes:
    before = require_file(path, label, maximum_bytes)
    before_identity = stable_identity(before)
    flags = os.O_RDONLY
    for flag in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        if hasattr(os, flag):
            flags |= getattr(os, flag)
    try:
        descriptor = os.open(path, flags)
    except OSError as error:
        raise PublicationError(f"{label} could not be opened without following links.") from error
    try:
        opened = os.fstat(descriptor)
        opened_link_count = getattr(opened, "st_nlink", None)
        if (
            metadata_has_reparse_point(opened)
            or not stat.S_ISREG(opened.st_mode)
            or (isinstance(opened_link_count, int) and opened_link_count > 1)
            or stable_identity(opened) != before_identity
        ):
            fail(f"{label} changed identity while being opened.")
        with os.fdopen(descriptor, "rb", closefd=True) as stream:
            descriptor = -1
            data = stream.read(maximum_bytes + 1)
            opened_after = os.fstat(stream.fileno())
    finally:
        if descriptor >= 0:
            os.close(descriptor)
    if len(data) > maximum_bytes:
        fail(f"{label} changed beyond its bounded size while being read.")
    after = require_file(path, label, maximum_bytes)
    if len({stable_identity(item) for item in (before, opened, opened_after, after)}) != 1:
        fail(f"{label} changed while it was read.")
    if len(data) != before.st_size:
        fail(f"{label} size changed while it was read.")
    return data


def read_text(path: Path, label: str, maximum_bytes: int) -> str:
    data = read_bytes(path, label, maximum_bytes)
    if data.startswith(b"\xef\xbb\xbf") or b"\x00" in data:
        fail(f"{label} is not canonical strict UTF-8 text.")
    if b"\r" in data:
        fail(f"{label} must use LF-only line endings.")
    try:
        text = data.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise PublicationError(f"{label} is not strict UTF-8.") from error
    if not text.endswith("\n"):
        fail(f"{label} must end with LF.")
    return text


def read_json(path: Path, label: str, maximum_bytes: int) -> dict[str, Any]:
    value = strict_json_loads(read_text(path, label, maximum_bytes), label)
    if not isinstance(value, dict):
        fail(f"{label} must contain a JSON object.")
    return value


def write_new(path: Path, payload: bytes) -> None:
    require_directory(path.parent, f"Output parent for {path.name}")
    if os.path.lexists(path):
        fail(f"Publication output already exists and must not be overwritten: {path.name}.")
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL
    for flag in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        if hasattr(os, flag):
            flags |= getattr(os, flag)
    try:
        descriptor = os.open(path, flags, 0o600)
    except FileExistsError as error:
        raise PublicationError(
            f"Publication output already exists and must not be overwritten: {path.name}."
        ) from error
    opened = os.fstat(descriptor)
    opened_link_count = getattr(opened, "st_nlink", None)
    if (
        metadata_has_reparse_point(opened)
        or not stat.S_ISREG(opened.st_mode)
        or (isinstance(opened_link_count, int) and opened_link_count > 1)
    ):
        os.close(descriptor)
        fail(f"New publication output did not open as a unique physical file: {path.name}.")
    opened_object = (opened.st_dev, opened.st_ino)
    try:
        with os.fdopen(descriptor, "wb", closefd=True) as stream:
            descriptor = -1
            stream.write(payload)
            stream.flush()
            os.fsync(stream.fileno())
            committed = os.fstat(stream.fileno())
    except BaseException:
        if descriptor >= 0:
            os.close(descriptor)
        try:
            current = path.lstat()
            if (
                not metadata_has_reparse_point(current)
                and stat.S_ISREG(current.st_mode)
                and (current.st_dev, current.st_ino) == opened_object
            ):
                path.unlink()
        except OSError:
            pass
        raise
    after = require_file(path, f"New publication output {path.name}")
    if stable_identity(after) != stable_identity(committed) or after.st_size != len(payload):
        fail(f"Publication output changed while it was committed: {path.name}.")


def write_json(path: Path, value: dict[str, Any]) -> None:
    write_new(path, (json.dumps(value, indent=2, sort_keys=True) + "\n").encode("utf-8"))


def sha256_file(path: Path, label: str) -> str:
    before = require_file(path, label)
    before_identity = stable_identity(before)
    flags = os.O_RDONLY
    for flag in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        if hasattr(os, flag):
            flags |= getattr(os, flag)
    digest = hashlib.sha256()
    try:
        descriptor = os.open(path, flags)
    except OSError as error:
        raise PublicationError(f"{label} could not be opened without following links.") from error
    try:
        opened = os.fstat(descriptor)
        opened_link_count = getattr(opened, "st_nlink", None)
        if (
            metadata_has_reparse_point(opened)
            or not stat.S_ISREG(opened.st_mode)
            or (isinstance(opened_link_count, int) and opened_link_count > 1)
            or stable_identity(opened) != before_identity
        ):
            fail(f"{label} changed identity while being opened.")
        with os.fdopen(descriptor, "rb", closefd=True) as stream:
            descriptor = -1
            while chunk := stream.read(1024 * 1024):
                digest.update(chunk)
            opened_after = os.fstat(stream.fileno())
    finally:
        if descriptor >= 0:
            os.close(descriptor)
    after = require_file(path, label)
    if len({stable_identity(item) for item in (before, opened, opened_after, after)}) != 1:
        fail(f"{label} changed while its digest was calculated.")
    return digest.hexdigest()


def require_json_string(value: Any, label: str, *, allow_empty: bool = False) -> str:
    if type(value) is not str or (not allow_empty and not value):
        fail(f"{label} must be a JSON string{'' if allow_empty else ' and must not be empty'}.")
    return value


def require_positive_json_integer(value: Any, label: str) -> int:
    if type(value) is not int or value <= 0:
        fail(f"{label} must be a positive JSON integer.")
    return value


def normalize_server_url(value: str) -> str:
    parsed = urlsplit(value)
    if (
        parsed.scheme != "https"
        or not parsed.netloc
        or parsed.username is not None
        or parsed.password is not None
        or parsed.query
        or parsed.fragment
        or parsed.path not in ("", "/")
    ):
        fail("GitHub server URL must be an origin-only HTTPS URL.")
    return f"https://{parsed.netloc}"


def validate_repository(value: str) -> str:
    if REPOSITORY_ID.fullmatch(value) is None:
        fail("GitHub repository must use the canonical owner/name form.")
    return value


def validate_digest(value: str, label: str) -> str:
    if SHA256_HEX.fullmatch(value) is None:
        fail(f"{label} must be a lowercase SHA-256 digest.")
    return value


def validate_git_sha(value: str, label: str) -> str:
    if GIT_SHA.fullmatch(value) is None:
        fail(f"{label} must be a lowercase 40-character Git commit SHA.")
    return value


def positive_integer(value: str, label: str) -> int:
    if not value.isascii() or not value.isdecimal() or int(value) <= 0:
        fail(f"{label} must be a positive decimal integer.")
    return int(value)


def artifact_digest(value: str) -> str:
    return f"sha256:{validate_digest(value.removeprefix('sha256:'), 'Source artifact digest')}"


def validate_branch(event_name: str, ref: str, default_branch: str) -> None:
    if event_name != "push":
        fail("Restore publication is restricted to push events.")
    if not default_branch or any(ord(character) < 0x20 for character in default_branch):
        fail("Default branch is invalid.")
    if ref != f"refs/heads/{default_branch}":
        fail("Restore publication is restricted to the repository default branch.")


def predicate_type(server_url: str, repository: str) -> str:
    return f"{server_url}/{repository}{PREDICATE_SUFFIX}"


def validate_subject_name(name: str) -> None:
    if not name or name.startswith("/") or "\\" in name:
        fail(f"Subject path is not canonical: {name!r}.")
    parts = name.split("/")
    if any(part in ("", ".", "..") or SAFE_SEGMENT.fullmatch(part) is None for part in parts):
        fail(f"Subject path contains a non-portable segment: {name!r}.")


def subject_files(publication_root: Path, artifact_root: Path) -> list[tuple[str, Path]]:
    subjects: list[tuple[str, Path]] = []
    for current, directories, names in os.walk(
        artifact_root, topdown=True, followlinks=False, onerror=raise_walk_error
    ):
        current_path = Path(current)
        directories.sort()
        names.sort()
        for directory in directories:
            candidate = current_path / directory
            try:
                metadata = candidate.lstat()
            except OSError as error:
                raise PublicationError(
                    "Restore publication contains an unreadable directory entry."
                ) from error
            if metadata_has_reparse_point(metadata) or not stat.S_ISDIR(metadata.st_mode):
                fail(
                    "Restore publication contains a non-directory or reparse-point directory."
                )
            validate_subject_name(candidate.relative_to(publication_root).as_posix())
        for name in names:
            candidate = current_path / name
            relative = candidate.relative_to(publication_root).as_posix()
            validate_subject_name(relative)
            require_file(candidate, f"Subject {relative}")
            subjects.append((relative, candidate))
            if len(subjects) > MAX_SUBJECTS:
                fail(f"Restore publication exceeds the {MAX_SUBJECTS}-subject attestation bound.")
    subjects.sort(key=lambda item: item[0])
    if not subjects:
        fail("Restore publication contains no subjects.")
    return subjects


def create_manifest(publication_root: Path, artifact_root: Path) -> tuple[list[tuple[str, str]], bytes]:
    records = [
        (name, sha256_file(path, f"Subject {name}"))
        for name, path in subject_files(publication_root, artifact_root)
    ]
    payload = "".join(f"{digest}  {name}\n" for name, digest in records).encode("utf-8")
    if len(payload) > MAX_MANIFEST_BYTES:
        fail("Restore publication subject manifest exceeds its bounded size.")
    return records, payload


def parse_manifest(path: Path) -> list[tuple[str, str]]:
    records: list[tuple[str, str]] = []
    seen: set[str] = set()
    for line in read_text(path, "Subject manifest", MAX_MANIFEST_BYTES).splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})  (.+)", line)
        if match is None:
            fail("Subject manifest is not in canonical sha256sum format.")
        digest, name = match.groups()
        validate_subject_name(name)
        if name in seen:
            fail(f"Subject manifest contains a duplicate path: {name}.")
        seen.add(name)
        records.append((name, digest))
        if len(records) > MAX_SUBJECTS:
            fail(f"Subject manifest exceeds the {MAX_SUBJECTS}-subject bound.")
    if not records or [name for name, _ in records] != sorted(name for name, _ in records):
        fail("Subject manifest must contain canonically sorted subjects.")
    return records


def verify_manifest(publication_root: Path, artifact_root: Path) -> list[tuple[str, str]]:
    records = parse_manifest(publication_root / SUBJECTS_MANIFEST)
    observed = {name: path for name, path in subject_files(publication_root, artifact_root)}
    if {name for name, _ in records} != set(observed):
        fail("Subject manifest file set does not match the restore artifact file set.")
    for name, expected in records:
        if not hmac.compare_digest(sha256_file(observed[name], f"Subject {name}"), expected):
            fail(f"Subject digest does not match the manifest: {name}.")
    return records


def prepare(args: argparse.Namespace) -> dict[str, Any]:
    publication_root = require_directory(args.publication_root, "Publication root")
    artifact_root = require_directory(args.artifact, "Restore artifact root")
    if artifact_root.parent != publication_root or artifact_root.name != ARTIFACT_DIRECTORY:
        fail(f"Restore artifact must be the direct {ARTIFACT_DIRECTORY} child of the publication root.")
    for name in (SUBJECTS_MANIFEST, PREDICATE_FILE, BUNDLE_FILE, PUBLICATION_FILE):
        candidate = publication_root / name
        if os.path.lexists(candidate):
            fail(f"Publication output must not pre-exist: {name}.")

    repository = validate_repository(args.repository)
    server_url = normalize_server_url(args.server_url)
    commit_sha = validate_git_sha(args.commit_sha, "Commit SHA")
    workflow_sha = validate_git_sha(args.workflow_sha, "Workflow SHA")
    run_id = positive_integer(args.run_id, "Workflow run ID")
    run_attempt = positive_integer(args.run_attempt, "Workflow run attempt")
    source_id = positive_integer(args.source_artifact_id, "Source artifact ID")
    source_digest = artifact_digest(args.source_artifact_digest)
    validate_branch(args.event_name, args.ref, args.default_branch)
    if args.environment != "production-artifact":
        fail("Restore publication must use the production-artifact environment.")
    expected_workflow_ref = (
        f"{repository}/.github/workflows/production-ci.yml@{args.ref}"
    )
    if args.workflow_ref != expected_workflow_ref:
        fail("Workflow ref does not exactly identify production-ci.yml at the publishing ref.")
    if workflow_sha != commit_sha:
        fail("Workflow SHA must equal the source commit SHA for a default-branch push publication.")

    report_path = artifact_root / VALIDATION_REPORT
    staging_report = read_json(report_path, "Staging validation report", MAX_PREDICATE_BYTES)
    if staging_report.get("schema") != artifact_validator.SCHEMA or staging_report.get("validationPassed") is not True:
        fail("Staging artifact does not contain a successful canonical validation report.")
    staging_report_digest = sha256_file(report_path, "Staging validation report")
    report_path.unlink()
    report = artifact_validator.validate_artifact(artifact_root, report_path)
    artifact_validator.write_report(report_path, report)
    report_digest = sha256_file(report_path, "Revalidated artifact report")
    if not hmac.compare_digest(staging_report_digest, report_digest):
        fail("Downloaded staging validation report does not match isolated revalidation evidence.")

    records, manifest_payload = create_manifest(publication_root, artifact_root)
    manifest_path = publication_root / SUBJECTS_MANIFEST
    write_new(manifest_path, manifest_payload)
    manifest_digest = hashlib.sha256(manifest_payload).hexdigest()
    predicate = {
        "schema": PREDICATE_SCHEMA,
        "predicateType": predicate_type(server_url, repository),
        "publication": {
            "serverUrl": server_url,
            "repository": repository,
            "commitSha": commit_sha,
            "ref": args.ref,
            "eventName": args.event_name,
            "defaultBranch": args.default_branch,
            "runId": run_id,
            "runAttempt": run_attempt,
            "workflowRef": args.workflow_ref,
            "workflowSha": workflow_sha,
            "environment": args.environment,
        },
        "sourceArtifact": {"id": source_id, "digest": source_digest},
        "subjects": {
            "root": ARTIFACT_DIRECTORY,
            "manifest": SUBJECTS_MANIFEST,
            "manifestSha256": manifest_digest,
            "count": len(records),
        },
        "validation": {
            "schema": artifact_validator.SCHEMA,
            "report": f"{ARTIFACT_DIRECTORY}/{VALIDATION_REPORT}",
            "reportSha256": report_digest,
        },
    }
    write_json(publication_root / PREDICATE_FILE, predicate)
    return predicate

def decode_base64(value: Any, label: str) -> bytes:
    if not isinstance(value, str) or not value:
        fail(f"{label} must be a non-empty base64 string.")
    try:
        decoded = base64.b64decode(value, validate=True)
    except (binascii.Error, ValueError) as error:
        raise PublicationError(f"{label} is not valid base64.") from error
    if not decoded:
        fail(f"{label} must decode to non-empty bytes.")
    return decoded


def extract_statement(bundle: dict[str, Any]) -> dict[str, Any]:
    if bundle.get("mediaType") != SIGSTORE_BUNDLE_MEDIA_TYPE:
        fail("Attestation bundle uses an unsupported Sigstore bundle media type.")
    envelope = bundle.get("dsseEnvelope")
    if not isinstance(envelope, dict) or envelope.get("payloadType") != IN_TOTO_PAYLOAD_TYPE:
        fail("Attestation bundle does not contain a supported DSSE envelope.")
    signatures = envelope.get("signatures")
    if not isinstance(signatures, list) or len(signatures) != 1:
        fail("Attestation bundle must contain exactly one DSSE signature.")
    for index, signature in enumerate(signatures):
        if not isinstance(signature, dict):
            fail("Attestation bundle contains an invalid DSSE signature entry.")
        decode_base64(signature.get("sig"), f"DSSE signature {index}")

    verification = bundle.get("verificationMaterial")
    if not isinstance(verification, dict):
        fail("Attestation bundle does not contain verification material.")
    verifier_values: list[tuple[Any, str]] = []
    certificate = verification.get("certificate")
    if isinstance(certificate, dict):
        verifier_values.append((certificate.get("rawBytes"), "Signing certificate"))
    chain = verification.get("x509CertificateChain")
    if isinstance(chain, dict) and isinstance(chain.get("certificates"), list):
        verifier_values.extend(
            (item.get("rawBytes") if isinstance(item, dict) else None, f"Certificate chain entry {index}")
            for index, item in enumerate(chain["certificates"])
        )
    public_key = verification.get("publicKey")
    if isinstance(public_key, dict):
        verifier_values.append((public_key.get("rawBytes"), "Signing public key"))
    usable = [(value, label) for value, label in verifier_values if value]
    if not usable:
        fail("Attestation bundle does not contain usable signing verification material.")
    for value, label in usable:
        decode_base64(value, label)

    payload = decode_base64(envelope.get("payload"), "DSSE payload")
    if len(payload) > MAX_PREDICATE_BYTES:
        fail("Attestation statement exceeds its bounded size.")
    try:
        statement = strict_json_loads(
            payload.decode("utf-8", errors="strict"), "Attestation DSSE payload"
        )
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise PublicationError("Attestation DSSE payload is not strict UTF-8 JSON.") from error
    if not isinstance(statement, dict):
        fail("Attestation statement must be a JSON object.")
    return statement


def expected_subjects(records: list[tuple[str, str]]) -> list[dict[str, Any]]:
    return [{"name": name, "digest": {"sha256": digest}} for name, digest in records]


def validate_bundle(
    bundle: dict[str, Any], predicate: dict[str, Any], records: list[tuple[str, str]]
) -> None:
    statement = extract_statement(bundle)
    require_exact_keys(
        statement, {"_type", "subject", "predicateType", "predicate"}, "Attestation statement"
    )
    if statement.get("_type") != IN_TOTO_STATEMENT_TYPE:
        fail("Attestation statement is not an in-toto Statement v1.")
    if statement.get("predicateType") != predicate.get("predicateType"):
        fail("Attestation predicate type does not match the publication predicate.")
    if statement.get("predicate") != predicate:
        fail("Attestation predicate does not match the prepared publication predicate.")
    if statement.get("subject") != expected_subjects(records):
        fail("Attestation subject set does not exactly match the canonical subject manifest.")


def validate_predicate(
    publication_root: Path,
    records: list[tuple[str, str]],
    expected_repository: str | None = None,
    expected_commit_sha: str | None = None,
    expected_workflow_sha: str | None = None,
    expected_source_artifact_id: str | None = None,
    expected_source_artifact_digest: str | None = None,
) -> dict[str, Any]:
    predicate = read_json(
        publication_root / PREDICATE_FILE, "Publication predicate", MAX_PREDICATE_BYTES
    )
    require_exact_keys(
        predicate,
        {"schema", "predicateType", "publication", "sourceArtifact", "subjects", "validation"},
        "Publication predicate",
    )
    if predicate.get("schema") != PREDICATE_SCHEMA:
        fail("Publication predicate schema is invalid.")
    require_json_string(predicate.get("predicateType"), "Publication predicate type")
    publication = predicate.get("publication")
    source = predicate.get("sourceArtifact")
    subjects = predicate.get("subjects")
    validation = predicate.get("validation")
    if not all(isinstance(value, dict) for value in (publication, source, subjects, validation)):
        fail("Publication predicate is missing required structured evidence.")
    assert isinstance(publication, dict)
    assert isinstance(source, dict)
    assert isinstance(subjects, dict)
    assert isinstance(validation, dict)
    require_exact_keys(
        publication,
        {
            "serverUrl", "repository", "commitSha", "ref", "eventName", "defaultBranch",
            "runId", "runAttempt", "workflowRef", "workflowSha", "environment",
        },
        "Publication predicate workflow context",
    )
    require_exact_keys(source, {"id", "digest"}, "Publication predicate source artifact")
    require_exact_keys(
        subjects, {"root", "manifest", "manifestSha256", "count"}, "Publication predicate subjects"
    )
    require_exact_keys(
        validation, {"schema", "report", "reportSha256"}, "Publication predicate validation"
    )

    server_url = normalize_server_url(
        require_json_string(publication.get("serverUrl"), "Predicate server URL")
    )
    repository = validate_repository(
        require_json_string(publication.get("repository"), "Predicate repository")
    )
    if predicate.get("predicateType") != predicate_type(server_url, repository):
        fail("Publication predicate type is not bound to its repository identity.")
    commit_sha = validate_git_sha(
        require_json_string(publication.get("commitSha"), "Predicate commit SHA"),
        "Predicate commit SHA",
    )
    workflow_sha = validate_git_sha(
        require_json_string(publication.get("workflowSha"), "Predicate workflow SHA"),
        "Predicate workflow SHA",
    )
    if workflow_sha != commit_sha:
        fail("Publication predicate workflow SHA is not bound to its source commit SHA.")
    event_name = require_json_string(publication.get("eventName"), "Predicate event name")
    ref = require_json_string(publication.get("ref"), "Predicate ref")
    default_branch = require_json_string(
        publication.get("defaultBranch"), "Predicate default branch"
    )
    validate_branch(event_name, ref, default_branch)
    workflow_ref = require_json_string(
        publication.get("workflowRef"), "Predicate workflow ref"
    )
    environment = require_json_string(
        publication.get("environment"), "Predicate environment"
    )
    expected_workflow_ref = f"{repository}/.github/workflows/production-ci.yml@{ref}"
    if workflow_ref != expected_workflow_ref:
        fail("Publication predicate workflow ref is not bound to its repository and source ref.")
    if environment != "production-artifact":
        fail("Publication predicate does not identify the production-artifact environment.")
    require_positive_json_integer(publication.get("runId"), "Predicate run ID")
    require_positive_json_integer(publication.get("runAttempt"), "Predicate run attempt")
    require_positive_json_integer(source.get("id"), "Predicate source artifact ID")
    source_digest = require_json_string(source.get("digest"), "Predicate source artifact digest")
    if source_digest != artifact_digest(source_digest):
        fail("Predicate source artifact digest is not canonical.")

    subject_root = require_json_string(subjects.get("root"), "Predicate subject root")
    subject_manifest = require_json_string(subjects.get("manifest"), "Predicate subject manifest")
    subject_manifest_sha = validate_digest(
        require_json_string(subjects.get("manifestSha256"), "Predicate subject manifest digest"),
        "Predicate subject manifest digest",
    )
    subject_count = require_positive_json_integer(subjects.get("count"), "Predicate subject count")
    validation_schema = require_json_string(
        validation.get("schema"), "Predicate validation schema"
    )
    validation_report = require_json_string(
        validation.get("report"), "Predicate validation report"
    )
    validation_report_sha = validate_digest(
        require_json_string(validation.get("reportSha256"), "Predicate validation report digest"),
        "Predicate validation report digest",
    )

    manifest_payload = read_bytes(
        publication_root / SUBJECTS_MANIFEST, "Subject manifest", MAX_MANIFEST_BYTES
    )
    if {
        "root": subject_root,
        "manifest": subject_manifest,
        "manifestSha256": subject_manifest_sha,
        "count": subject_count,
    } != {
        "root": ARTIFACT_DIRECTORY,
        "manifest": SUBJECTS_MANIFEST,
        "manifestSha256": hashlib.sha256(manifest_payload).hexdigest(),
        "count": len(records),
    }:
        fail("Publication predicate subject evidence does not match the manifest.")
    report_digest = next(
        (digest for name, digest in records if name == f"{ARTIFACT_DIRECTORY}/{VALIDATION_REPORT}"),
        None,
    )
    if {
        "schema": validation_schema,
        "report": validation_report,
        "reportSha256": validation_report_sha,
    } != {
        "schema": artifact_validator.SCHEMA,
        "report": f"{ARTIFACT_DIRECTORY}/{VALIDATION_REPORT}",
        "reportSha256": report_digest,
    }:
        fail("Publication predicate validation evidence does not match the signed report subject.")

    expectations = [
        (expected_repository, repository, "repository"),
        (expected_commit_sha, publication.get("commitSha"), "commit SHA"),
        (expected_workflow_sha, publication.get("workflowSha"), "workflow SHA"),
        (
            positive_integer(expected_source_artifact_id, "Expected source artifact ID")
            if expected_source_artifact_id is not None
            else None,
            source.get("id"),
            "source artifact ID",
        ),
        (
            artifact_digest(expected_source_artifact_digest)
            if expected_source_artifact_digest is not None
            else None,
            source.get("digest"),
            "source artifact digest",
        ),
    ]
    for expected, actual, label in expectations:
        if expected is None:
            continue
        matches = (
            hmac.compare_digest(expected, actual)
            if isinstance(expected, str) and isinstance(actual, str)
            else expected == actual
        )
        if not matches:
            fail(f"Publication predicate {label} does not match the expected workflow context.")
    return predicate


def finalize(args: argparse.Namespace) -> dict[str, Any]:
    publication_root = require_directory(args.publication_root, "Publication root")
    artifact_root = require_directory(
        publication_root / ARTIFACT_DIRECTORY, "Restore artifact root"
    )
    for name in (BUNDLE_FILE, PUBLICATION_FILE):
        candidate = publication_root / name
        if os.path.lexists(candidate):
            fail(f"Final publication output must not pre-exist: {name}.")

    records = verify_manifest(publication_root, artifact_root)
    predicate = validate_predicate(publication_root, records)
    bundle_payload = read_bytes(args.bundle, "Generated attestation bundle", MAX_BUNDLE_BYTES)
    if (
        bundle_payload.startswith(b"\xef\xbb\xbf")
        or b"\x00" in bundle_payload
        or b"\r" in bundle_payload
        or not bundle_payload.endswith(b"\n")
    ):
        fail("Generated attestation bundle must be strict UTF-8 with canonical LF-only text.")
    try:
        bundle = strict_json_loads(
            bundle_payload.decode("utf-8", errors="strict"), "Generated attestation bundle"
        )
    except UnicodeDecodeError as error:
        raise PublicationError("Generated attestation bundle is not strict UTF-8 JSON.") from error
    if not isinstance(bundle, dict):
        fail("Generated attestation bundle must contain a JSON object.")
    validate_bundle(bundle, predicate, records)

    if SAFE_ATTESTATION_ID.fullmatch(args.attestation_id) is None:
        fail("GitHub attestation ID is invalid.")
    context = predicate["publication"]
    expected_url = f"{context['serverUrl']}/{context['repository']}/attestations/{args.attestation_id}"
    if args.attestation_url != expected_url:
        fail("GitHub attestation URL is not bound to the expected repository and ID.")

    write_new(publication_root / BUNDLE_FILE, bundle_payload)
    result = {
        "schema": PUBLICATION_SCHEMA,
        "attestation": {
            "id": args.attestation_id,
            "url": args.attestation_url,
            "bundle": BUNDLE_FILE,
            "bundleSha256": hashlib.sha256(bundle_payload).hexdigest(),
            "mediaType": SIGSTORE_BUNDLE_MEDIA_TYPE,
            "signatureVerifiedByPublicationScript": False,
        },
        "publication": context,
        "sourceArtifact": predicate["sourceArtifact"],
        "subjects": {
            "root": ARTIFACT_DIRECTORY,
            "manifest": SUBJECTS_MANIFEST,
            "manifestSha256": sha256_file(publication_root / SUBJECTS_MANIFEST, "Subject manifest"),
            "count": len(records),
        },
        "predicate": {
            "file": PREDICATE_FILE,
            "type": predicate["predicateType"],
            "sha256": sha256_file(publication_root / PREDICATE_FILE, "Publication predicate"),
        },
        "localChecks": {
            "artifactRevalidatedAfterDownload": True,
            "manifestMatchesPayload": True,
            "bundleSubjectSetMatchesManifest": True,
            "bundlePredicateMatchesPublicationPredicate": True,
        },
    }
    write_json(publication_root / PUBLICATION_FILE, result)
    return result

def validate_root_entries(publication_root: Path) -> None:
    expected_files = {SUBJECTS_MANIFEST, PREDICATE_FILE, BUNDLE_FILE, PUBLICATION_FILE}
    observed_files: set[str] = set()
    observed_directories: set[str] = set()
    for entry in publication_root.iterdir():
        metadata = entry.lstat()
        if metadata_has_reparse_point(metadata):
            fail("Publication root contains a symlinked or reparse-point entry.")
        if stat.S_ISREG(metadata.st_mode):
            require_file(entry, f"Publication root file {entry.name}")
            observed_files.add(entry.name)
        elif stat.S_ISDIR(metadata.st_mode):
            require_directory(entry, f"Publication root directory {entry.name}")
            observed_directories.add(entry.name)
        else:
            fail("Publication root contains a non-regular entry.")
    if observed_files != expected_files or observed_directories != {ARTIFACT_DIRECTORY}:
        fail("Publication root contains an unexpected or missing top-level entry.")


def enumerate_physical_publication_tree(
    publication_root: Path,
) -> dict[str, tuple[str, tuple[int, int, int, int]]]:
    entries: dict[str, tuple[str, tuple[int, int, int, int]]] = {}
    root_metadata = publication_root.lstat()
    if metadata_has_reparse_point(root_metadata) or not stat.S_ISDIR(root_metadata.st_mode):
        fail("Publication root changed into a non-physical directory.")
    entries["."] = ("directory", stable_identity(root_metadata))
    for current, directories, names in os.walk(
        publication_root, topdown=True, followlinks=False, onerror=raise_walk_error
    ):
        current_path = Path(current)
        directories.sort()
        names.sort()
        for directory in directories:
            candidate = current_path / directory
            relative = candidate.relative_to(publication_root).as_posix()
            metadata = candidate.lstat()
            if metadata_has_reparse_point(metadata) or not stat.S_ISDIR(metadata.st_mode):
                fail(f"Publication tree contains a non-physical directory: {relative}.")
            entries[relative] = ("directory", stable_identity(metadata))
        for name in names:
            candidate = current_path / name
            relative = candidate.relative_to(publication_root).as_posix()
            metadata = require_file(candidate, f"Publication tree file {relative}")
            entries[relative] = ("file", stable_identity(metadata))
        if len(entries) > MAX_SUBJECTS + 16:
            fail("Publication tree exceeds its bounded entry count.")
    return entries


def require_unchanged_publication_tree(
    publication_root: Path,
    expected: dict[str, tuple[str, tuple[int, int, int, int]]],
) -> None:
    if enumerate_physical_publication_tree(publication_root) != expected:
        fail("Publication tree changed while it was verified.")


def verify(args: argparse.Namespace) -> dict[str, Any]:
    publication_root = require_directory(args.publication_root, "Publication root")
    validate_root_entries(publication_root)
    initial_tree = enumerate_physical_publication_tree(publication_root)
    artifact_root = require_directory(
        publication_root / ARTIFACT_DIRECTORY, "Restore artifact root"
    )
    records = verify_manifest(publication_root, artifact_root)
    predicate = validate_predicate(
        publication_root,
        records,
        args.expected_repository,
        args.expected_commit_sha,
        args.expected_workflow_sha,
        args.expected_source_artifact_id,
        args.expected_source_artifact_digest,
    )
    bundle = read_json(publication_root / BUNDLE_FILE, "Attestation bundle", MAX_BUNDLE_BYTES)
    validate_bundle(bundle, predicate, records)
    metadata = read_json(
        publication_root / PUBLICATION_FILE, "Publication metadata", MAX_PUBLICATION_BYTES
    )
    require_exact_keys(
        metadata,
        {"schema", "attestation", "publication", "sourceArtifact", "subjects", "predicate", "localChecks"},
        "Publication metadata",
    )
    if metadata.get("schema") != PUBLICATION_SCHEMA:
        fail("Publication metadata schema is invalid.")
    attestation = metadata.get("attestation")
    if not isinstance(attestation, dict):
        fail("Publication metadata is missing attestation evidence.")
    attestation_id = attestation.get("id")
    if not isinstance(attestation_id, str) or SAFE_ATTESTATION_ID.fullmatch(attestation_id) is None:
        fail("Publication metadata contains an invalid attestation ID.")
    context = predicate["publication"]
    expected_attestation = {
        "id": attestation_id,
        "url": f"{context['serverUrl']}/{context['repository']}/attestations/{attestation_id}",
        "bundle": BUNDLE_FILE,
        "bundleSha256": sha256_file(publication_root / BUNDLE_FILE, "Attestation bundle"),
        "mediaType": SIGSTORE_BUNDLE_MEDIA_TYPE,
        "signatureVerifiedByPublicationScript": False,
    }
    if attestation != expected_attestation:
        fail("Publication metadata attestation evidence is inconsistent.")
    if metadata.get("publication") != context or metadata.get("sourceArtifact") != predicate["sourceArtifact"]:
        fail("Publication metadata workflow or source artifact evidence is inconsistent.")
    if metadata.get("subjects") != {
        "root": ARTIFACT_DIRECTORY,
        "manifest": SUBJECTS_MANIFEST,
        "manifestSha256": sha256_file(publication_root / SUBJECTS_MANIFEST, "Subject manifest"),
        "count": len(records),
    }:
        fail("Publication metadata subject evidence is inconsistent.")
    if metadata.get("predicate") != {
        "file": PREDICATE_FILE,
        "type": predicate["predicateType"],
        "sha256": sha256_file(publication_root / PREDICATE_FILE, "Publication predicate"),
    }:
        fail("Publication metadata predicate evidence is inconsistent.")
    if metadata.get("localChecks") != {
        "artifactRevalidatedAfterDownload": True,
        "manifestMatchesPayload": True,
        "bundleSubjectSetMatchesManifest": True,
        "bundlePredicateMatchesPublicationPredicate": True,
    }:
        fail("Publication metadata local validation evidence is inconsistent.")
    require_unchanged_publication_tree(publication_root, initial_tree)
    return metadata


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser()
    subparsers = parser.add_subparsers(dest="command", required=True)

    prepare_parser = subparsers.add_parser("prepare")
    prepare_parser.add_argument("--publication-root", required=True, type=Path)
    prepare_parser.add_argument("--artifact", required=True, type=Path)
    for name in (
        "server-url",
        "repository",
        "commit-sha",
        "ref",
        "event-name",
        "default-branch",
        "run-id",
        "run-attempt",
        "workflow-ref",
        "workflow-sha",
        "environment",
        "source-artifact-id",
        "source-artifact-digest",
    ):
        prepare_parser.add_argument(f"--{name}", required=True)

    finalize_parser = subparsers.add_parser("finalize")
    finalize_parser.add_argument("--publication-root", required=True, type=Path)
    finalize_parser.add_argument("--bundle", required=True, type=Path)
    finalize_parser.add_argument("--attestation-id", required=True)
    finalize_parser.add_argument("--attestation-url", required=True)

    verify_parser = subparsers.add_parser("verify")
    verify_parser.add_argument("--publication-root", required=True, type=Path)
    for name in (
        "expected-repository",
        "expected-commit-sha",
        "expected-workflow-sha",
        "expected-source-artifact-id",
        "expected-source-artifact-digest",
    ):
        verify_parser.add_argument(f"--{name}")
    return parser


def main() -> int:
    args = build_parser().parse_args()
    try:
        if args.command == "prepare":
            result = prepare(args)
            print(
                "Event archive restore publication prepared: "
                f"{result['subjects']['count']} subjects, "
                f"manifest sha256={result['subjects']['manifestSha256']}."
            )
        elif args.command == "finalize":
            result = finalize(args)
            print(
                "Event archive restore publication finalized: "
                f"attestation={result['attestation']['id']}, "
                f"bundle sha256={result['attestation']['bundleSha256']}."
            )
        else:
            result = verify(args)
            print(
                "Event archive restore publication integrity passed: "
                f"{result['subjects']['count']} subjects. "
                "Cryptographic trust must also be verified with GitHub CLI."
            )
        return 0
    except (OSError, PublicationError, artifact_validator.ValidationError) as error:
        print(f"Event archive restore publication failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
