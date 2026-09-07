#!/usr/bin/env python3
"""Validate, prepare, finalize, and verify protected evaluation registry publications."""

from __future__ import annotations

import argparse
import base64
import binascii
import errno
import hashlib
import hmac
import json
import os
import re
import stat
import struct
import sys
import zipfile
from datetime import datetime, timezone
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

SOURCE_SCHEMA = "coding-agent-evaluation-fixture-source/v3"
PREDICATE_SCHEMA = "coding-agent-evaluation-fixture-registry-publication-predicate/v5"
PUBLICATION_SCHEMA = "coding-agent-evaluation-fixture-registry-publication/v5"
REGISTRY_SCHEMA = "coding-agent-evaluation-fixture-registry/v1"
FIXTURE_SET_SCHEMA = "coding-agent-evaluation-fixture-set/v1"
EXTRACTION_SCHEMA = "coding-agent-evaluation-fixture-extraction/v4"
PREDICATE_SUFFIX = "/attestations/evaluation-fixture-registry-publication/v5"
WORKFLOW_ACTION_DEPENDENCY_SCHEMA = "coding-agent-evaluation-fixture-source-workflow-action-dependencies/v1"
IN_TOTO_STATEMENT_TYPE = "https://in-toto.io/Statement/v1"
IN_TOTO_PAYLOAD_TYPE = "application/vnd.in-toto+json"
SIGSTORE_BUNDLE_MEDIA_TYPE = "application/vnd.dev.sigstore.bundle.v0.3+json"
ENVIRONMENT = "production-evaluation-registry-publisher"
WORKFLOW_PATH = ".github/workflows/publish-evaluation-fixture-registry.yml"
REGISTRY_DIRECTORY = "registry"
SOURCE_FILE = "source-artifact.json"
EXTRACTION_FILE = "source-extraction.json"
PUBLISHER_MANIFEST_FILE = "publisher-bundle-manifest.sha256"
SUBJECTS_MANIFEST = "subjects.sha256"
PREDICATE_FILE = "publication-predicate.json"
BUNDLE_FILE = "attestation-bundle.json"
PUBLICATION_FILE = "publication.json"
MAX_REGISTRY_BYTES = 4 * 1024 * 1024
MAX_JSON_BYTES = 2 * 1024 * 1024
MAX_BUNDLE_BYTES = 16 * 1024 * 1024
MAX_MANIFEST_BYTES = 2 * 1024 * 1024
MAX_WORKFLOW_BYTES = 1024 * 1024
MAX_WORKFLOW_ACTION_DEPENDENCIES = 256
MAX_PUBLISHER_FILES = 4096
MAX_PUBLISHER_BYTES = 512 * 1024 * 1024
MAX_FIXTURE_FILES = 10_000
MAX_FIXTURE_FILE_BYTES = 64 * 1024 * 1024
MAX_FIXTURE_TOTAL_BYTES = 2 * 1024 * 1024 * 1024
MAX_FIXTURE_DEPTH = 16
MAX_FIXTURE_PATH_BYTES = 512
MAX_SOURCE_ARCHIVE_BYTES = MAX_FIXTURE_TOTAL_BYTES + MAX_REGISTRY_BYTES
MAX_SOURCE_ARCHIVE_ENTRIES = MAX_FIXTURE_FILES * 2
ARCHIVE_CHUNK_BYTES = 1024 * 1024
ALLOWED_ZIP_COMPRESSION = {zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED}
SHA256_PREFIXED = re.compile(r"^sha256:[0-9a-f]{64}$")
GIT_SHA = re.compile(r"^[0-9a-f]{40}$")
IDENTIFIER = re.compile(r"^[a-z0-9][a-z0-9._-]{0,127}$")
REPOSITORY = re.compile(r"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")
WORKFLOW_FILE = re.compile(r"^\.github/workflows/[A-Za-z0-9][A-Za-z0-9._-]*\.ya?ml$")
REMOTE_ACTION_REFERENCE = re.compile(
    r"^(?P<owner>[A-Za-z0-9_.-]{1,100})/(?P<repository>[A-Za-z0-9_.-]{1,100})"
    r"(?P<path>/[A-Za-z0-9_.+@=-]+(?:/[A-Za-z0-9_.+@=-]+)*)?@(?P<sha>[0-9a-f]{40})$"
)
WORKFLOW_USES_LINE = re.compile(r"^ *(?:- +)?uses *: *(?P<reference>.*)$")
WORKFLOW_BLOCK_SCALAR = re.compile(
    r"^(?P<indent> *)(?P<sequence>- +)?[A-Za-z_][A-Za-z0-9_-]* *: *"
    r"[|>](?:(?:[1-9][+-]?)|(?:[+-][1-9]?))? *$"
)
WORKFLOW_QUOTED_KEY = re.compile(
    r"(?:^|[\s,\[{?-])(?:'(?:[^']|'')*'|\"(?:[^\"\\]|\\.)*\") *:\s*"
)
WORKFLOW_EXPLICIT_KEY = re.compile(r"(^|[\s,\[{])\?(?=\s)")
WORKFLOW_AMBIGUOUS_USES = re.compile(r'(^|[\s,{\[])(?:uses|[\'"]uses[\'"]) *:\s*')
WORKFLOW_COMPOSITION_TOKEN = re.compile(
    r"(^|[\s:,\[{\-])[&*](?![&*])[^\s,\[\]{}&*]+(?=$|[\s,}\]])"
)
SAFE_SEGMENT = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._+@=-]*$")
SAFE_ATTESTATION_ID = re.compile(r"^[A-Za-z0-9_-]{1,256}$")
SAFE_ARTIFACT_NAME = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,255}$")
UTC_TIMESTAMP = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")


class PublicationError(ValueError):
    """A fail-closed publication validation error safe to print in CI."""


def fail(message: str) -> None:
    raise PublicationError(message)


def require_exact_keys(value: dict[str, Any], expected: set[str], label: str) -> None:
    if set(value) != expected:
        fail(f"{label} contains unexpected or missing fields.")


def strict_json_loads(payload: str, label: str) -> Any:
    def reject_duplicates(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                fail(f"{label} contains a duplicate JSON member: {key}.")
            result[key] = value
        return result

    try:
        return json.loads(payload, object_pairs_hook=reject_duplicates)
    except json.JSONDecodeError as error:
        raise PublicationError(f"{label} contains invalid JSON.") from error


def require_directory(path: Path, label: str) -> Path:
    try:
        metadata = path.lstat()
    except OSError as error:
        raise PublicationError(f"{label} is not readable.") from error
    if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISDIR(metadata.st_mode):
        fail(f"{label} must be an existing non-symlink directory.")
    return path.resolve(strict=True)


def require_file(path: Path, label: str, maximum_bytes: int | None = None) -> os.stat_result:
    try:
        metadata = path.lstat()
    except OSError as error:
        raise PublicationError(f"{label} is not readable.") from error
    if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISREG(metadata.st_mode):
        fail(f"{label} must be a regular non-symlink file.")
    if metadata.st_nlink != 1:
        fail(f"{label} must not be hard-linked.")
    if maximum_bytes is not None and metadata.st_size > maximum_bytes:
        fail(f"{label} exceeds its bounded size of {maximum_bytes} bytes.")
    return metadata


def stable_read(path: Path, label: str, maximum_bytes: int) -> bytes:
    before = require_file(path, label, maximum_bytes)
    flags = os.O_RDONLY
    for name in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        if hasattr(os, name):
            flags |= getattr(os, name)
    try:
        descriptor = os.open(path, flags)
    except OSError as error:
        raise PublicationError(f"{label} could not be opened without following links.") from error
    try:
        opened = os.fstat(descriptor)
        if (
            not stat.S_ISREG(opened.st_mode)
            or opened.st_nlink != 1
            or (opened.st_dev, opened.st_ino) != (before.st_dev, before.st_ino)
        ):
            fail(f"{label} changed identity while being opened.")
        chunks: list[bytes] = []
        total = 0
        while True:
            remaining = maximum_bytes + 1 - total
            chunk = os.read(descriptor, min(1024 * 1024, remaining))
            if not chunk:
                break
            chunks.append(chunk)
            total += len(chunk)
            if total > maximum_bytes:
                fail(f"{label} changed beyond its bounded size while being read.")
        opened_after = os.fstat(descriptor)
    finally:
        os.close(descriptor)
    after = require_file(path, label, maximum_bytes)
    identities = {
        (item.st_dev, item.st_ino, item.st_size, item.st_mtime_ns, item.st_nlink)
        for item in (before, opened, opened_after, after)
    }
    if len(identities) != 1:
        fail(f"{label} changed while it was read.")
    return b"".join(chunks)


def stable_read_twice(path: Path, label: str, maximum_bytes: int) -> bytes:
    first = stable_read(path, label, maximum_bytes)
    second = stable_read(path, label, maximum_bytes)
    if not hmac.compare_digest(hashlib.sha256(first).digest(), hashlib.sha256(second).digest()):
        fail(f"{label} changed between stable reads.")
    return first


def canonical_text(payload: bytes, label: str) -> str:
    if not payload or payload.startswith(b"\xef\xbb\xbf") or b"\x00" in payload:
        fail(f"{label} is not canonical strict UTF-8 text.")
    if b"\r" in payload or not payload.endswith(b"\n"):
        fail(f"{label} must use LF-only lines and end with LF.")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise PublicationError(f"{label} is not strict UTF-8.") from error


def read_json(path: Path, label: str, maximum_bytes: int = MAX_JSON_BYTES) -> dict[str, Any]:
    value = strict_json_loads(canonical_text(stable_read_twice(path, label, maximum_bytes), label), label)
    if not isinstance(value, dict):
        fail(f"{label} must contain a JSON object.")
    return value


def write_new(path: Path, payload: bytes) -> None:
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL
    if hasattr(os, "O_BINARY"):
        flags |= os.O_BINARY
    descriptor = os.open(path, flags, 0o600)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(payload)
            stream.flush()
            os.fsync(stream.fileno())
    except BaseException:
        try:
            path.unlink(missing_ok=True)
        except OSError:
            pass
        raise


def canonical_json(value: dict[str, Any]) -> bytes:
    return (json.dumps(value, indent=2, sort_keys=True, ensure_ascii=True) + "\n").encode("utf-8")


def write_json(path: Path, value: dict[str, Any]) -> None:
    write_new(path, canonical_json(value))


def copy_new(source: Path, destination: Path, label: str, maximum_bytes: int) -> bytes:
    payload = stable_read_twice(source, label, maximum_bytes)
    write_new(destination, payload)
    copied = stable_read_twice(destination, label, maximum_bytes)
    if not hmac.compare_digest(hashlib.sha256(payload).digest(), hashlib.sha256(copied).digest()):
        fail(f"{label} changed during publication copy.")
    return payload


def validate_repository(value: str) -> str:
    if REPOSITORY.fullmatch(value) is None:
        fail("GitHub repository must use canonical owner/name form.")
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


def positive_integer(value: str, label: str) -> int:
    if not value.isascii() or not value.isdecimal() or int(value) <= 0:
        fail(f"{label} must be a positive decimal integer.")
    return int(value)


def git_sha(value: str, label: str) -> str:
    if GIT_SHA.fullmatch(value) is None:
        fail(f"{label} must be a lowercase 40-character Git SHA.")
    return value


def digest(value: str, label: str) -> str:
    if SHA256_PREFIXED.fullmatch(value) is None:
        fail(f"{label} must be canonical sha256:<lowercase-hex>.")
    return value


def safe_string(value: Any, label: str, maximum: int = 1024) -> str:
    if not isinstance(value, str) or not value or len(value) > maximum or any(ord(char) < 0x20 for char in value):
        fail(f"{label} is missing, contains controls, or exceeds its bound.")
    return value


def safe_branch(value: str, label: str) -> str:
    value = safe_string(value, label, 255)
    if value.startswith("/") or value.endswith("/") or ".." in value or "\\" in value:
        fail(f"{label} is not a canonical branch name.")
    return value


def artifact_name(value: Any, label: str) -> str:
    value = safe_string(value, label, 256)
    if SAFE_ARTIFACT_NAME.fullmatch(value) is None:
        fail(f"{label} must use a conservative GitHub artifact name.")
    return value


def utc_timestamp(value: Any, label: str) -> tuple[str, datetime]:
    value = safe_string(value, label, 32)
    if UTC_TIMESTAMP.fullmatch(value) is None:
        fail(f"{label} must be canonical whole-second UTC RFC 3339 text.")
    try:
        parsed = datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
    except ValueError as error:
        raise PublicationError(f"{label} is not a valid UTC timestamp.") from error
    return value, parsed


def api_integer(value: Any, label: str) -> int:
    if not isinstance(value, int) or isinstance(value, bool) or value <= 0:
        fail(f"{label} must be a positive integer.")
    return value


def non_negative_integer(value: Any, label: str) -> int:
    if not isinstance(value, int) or isinstance(value, bool) or value < 0:
        fail(f"{label} must be a non-negative integer.")
    return value


def api_object(value: Any, label: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{label} must be a JSON object.")
    return value


def strip_yaml_comment(line: str) -> str:
    single_quoted = False
    double_quoted = False
    escaped = False
    index = 0
    while index < len(line):
        character = line[index]
        if double_quoted:
            if escaped:
                escaped = False
            elif character == "\\":
                escaped = True
            elif character == '"':
                double_quoted = False
        elif single_quoted:
            if character == "'":
                if index + 1 < len(line) and line[index + 1] == "'":
                    index += 1
                else:
                    single_quoted = False
        elif character == '"':
            double_quoted = True
        elif character == "'":
            single_quoted = True
        elif character == "#" and (index == 0 or line[index - 1].isspace()):
            return line[:index].rstrip()
        index += 1
    return line.rstrip()


def action_dependency_record(reference: str, line_number: int) -> dict[str, Any]:
    matched = REMOTE_ACTION_REFERENCE.fullmatch(reference)
    if matched is None:
        fail(
            "Source workflow uses must reference an external action pinned to a full lowercase "
            "40-character commit SHA. Local, reusable, Docker, mutable tag, branch, and expression uses are forbidden."
        )
    action_path = matched.group("path") or ""
    if action_path == "/.github/workflows" or action_path.startswith("/.github/workflows/"):
        fail("Source workflow reusable workflow uses are forbidden, including commit-pinned remote reusable workflows.")
    return {
        "line": line_number,
        "reference": reference,
        "repository": f"{matched.group('owner')}/{matched.group('repository')}",
        "actionPath": action_path[1:] if action_path else ".",
        "commitSha": matched.group("sha"),
    }


def workflow_action_dependency_digest(workflow_digest: str, dependencies: list[dict[str, Any]]) -> str:
    commitment = hashlib.sha256()
    commitment.update((WORKFLOW_ACTION_DEPENDENCY_SCHEMA + "\0").encode("utf-8"))
    commitment.update(bytes.fromhex(workflow_digest[7:]))
    commitment.update(struct.pack(">i", len(dependencies)))
    for dependency in dependencies:
        commitment.update(struct.pack(">i", dependency["line"]))
        for field in ("reference", "repository", "actionPath", "commitSha"):
            payload = dependency[field].encode("utf-8")
            commitment.update(struct.pack(">i", len(payload)))
            commitment.update(payload)
    return "sha256:" + commitment.hexdigest()


def scan_source_workflow_action_dependencies(payload: bytes, workflow_digest: str) -> dict[str, Any]:
    text = canonical_text(payload, "Approved source workflow file")
    dependencies: list[dict[str, Any]] = []
    block_parent_indent: int | None = None
    for line_number, raw_line in enumerate(text.splitlines(), start=1):
        if "\t" in raw_line:
            fail("Source workflow action dependency policy forbids tab characters.")
        if not raw_line.strip():
            continue
        indentation = len(raw_line) - len(raw_line.lstrip(" "))
        if block_parent_indent is not None:
            if indentation > block_parent_indent:
                continue
            block_parent_indent = None

        structural = strip_yaml_comment(raw_line)
        if not structural.strip():
            continue
        expression_free = re.sub(r"\$\{\{.*?\}\}", "", structural)
        if "{" in expression_free or "}" in expression_free:
            fail("Source workflow action dependency policy forbids flow-style YAML mappings.")
        if WORKFLOW_QUOTED_KEY.search(structural) is not None or WORKFLOW_EXPLICIT_KEY.search(structural) is not None:
            fail("Source workflow action dependency policy forbids quoted or explicit YAML mapping keys.")
        if "<<:" in structural or WORKFLOW_COMPOSITION_TOKEN.search(structural) is not None:
            fail("Source workflow action dependency policy forbids YAML anchors, aliases, and merge keys.")

        uses = WORKFLOW_USES_LINE.fullmatch(structural)
        if uses is not None:
            reference = uses.group("reference").strip()
            dependencies.append(action_dependency_record(reference, line_number))
            if len(dependencies) > MAX_WORKFLOW_ACTION_DEPENDENCIES:
                fail("Source workflow action dependency count exceeds the supported bound.")
        elif WORKFLOW_AMBIGUOUS_USES.search(structural) is not None:
            fail("Source workflow contains an ambiguous or unsupported uses mapping.")

        block_scalar = WORKFLOW_BLOCK_SCALAR.fullmatch(structural)
        if block_scalar is not None:
            block_parent_indent = len(block_scalar.group("indent")) + len(block_scalar.group("sequence") or "")

    return {
        "schema": WORKFLOW_ACTION_DEPENDENCY_SCHEMA,
        "digest": workflow_action_dependency_digest(workflow_digest, dependencies),
        "references": dependencies,
    }


def validate_workflow_action_dependencies(value: Any, workflow_digest: str) -> dict[str, Any]:
    policy = api_object(value, "Source receipt workflow action dependencies")
    require_exact_keys(policy, {"schema", "digest", "references"}, "Source receipt workflow action dependencies")
    if policy.get("schema") != WORKFLOW_ACTION_DEPENDENCY_SCHEMA:
        fail("Source receipt workflow action dependency schema is invalid.")
    digest(str(policy.get("digest", "")), "Source receipt workflow action dependency digest")
    references = policy.get("references")
    if not isinstance(references, list) or len(references) > MAX_WORKFLOW_ACTION_DEPENDENCIES:
        fail("Source receipt workflow action dependency count is invalid.")
    validated: list[dict[str, Any]] = []
    previous_line = 0
    for index, item in enumerate(references):
        dependency = api_object(item, f"Source receipt workflow action dependency {index}")
        require_exact_keys(
            dependency,
            {"line", "reference", "repository", "actionPath", "commitSha"},
            f"Source receipt workflow action dependency {index}",
        )
        line_number = api_integer(dependency.get("line"), f"Source receipt workflow action dependency {index} line")
        if line_number <= previous_line:
            fail("Source receipt workflow action dependencies are not in strict source-line order.")
        previous_line = line_number
        expected = action_dependency_record(str(dependency.get("reference", "")), line_number)
        if dependency != expected:
            fail("Source receipt workflow action dependency evidence is inconsistent.")
        validated.append(expected)
    expected_digest = workflow_action_dependency_digest(workflow_digest, validated)
    if not hmac.compare_digest(str(policy.get("digest", "")), expected_digest):
        fail("Source receipt workflow action dependency digest is inconsistent.")
    return policy


def validate_source_receipt(value: dict[str, Any]) -> dict[str, Any]:
    require_exact_keys(value, {"schema", "serverUrl", "repository", "repositoryId", "artifact", "workflowRun", "checks"}, "Source receipt")
    if value.get("schema") != SOURCE_SCHEMA:
        fail("Source receipt schema is invalid.")
    server_url = normalize_server_url(str(value.get("serverUrl", "")))
    repository = validate_repository(str(value.get("repository", "")))
    api_integer(value.get("repositoryId"), "Source receipt repository ID")
    artifact = api_object(value.get("artifact"), "Source receipt artifact")
    require_exact_keys(artifact, {"id", "name", "digest", "sizeInBytes", "createdAt", "expiresAt"}, "Source receipt artifact")
    api_integer(artifact.get("id"), "Source receipt artifact ID")
    artifact_name(artifact.get("name"), "Source receipt artifact name")
    digest(str(artifact.get("digest", "")), "Source receipt artifact digest")
    api_integer(artifact.get("sizeInBytes"), "Source receipt artifact size")
    _, created_at = utc_timestamp(artifact.get("createdAt"), "Source receipt artifact creation time")
    _, expires_at = utc_timestamp(artifact.get("expiresAt"), "Source receipt artifact expiry time")
    if expires_at <= created_at:
        fail("Source receipt artifact expiry must be later than creation time.")
    run = api_object(value.get("workflowRun"), "Source receipt workflow run")
    require_exact_keys(run, {"id", "attempt", "event", "path", "fileSha256", "actionDependencies", "headBranch", "headSha", "htmlUrl"}, "Source receipt workflow run")
    run_id = api_integer(run.get("id"), "Source receipt run ID")
    api_integer(run.get("attempt"), "Source receipt run attempt")
    if run.get("event") not in {"push", "workflow_dispatch"}:
        fail("Source receipt workflow event is not approved.")
    if WORKFLOW_FILE.fullmatch(str(run.get("path", ""))) is None:
        fail("Source receipt workflow path is not canonical.")
    workflow_digest = digest(str(run.get("fileSha256", "")), "Source receipt workflow file digest")
    validate_workflow_action_dependencies(run.get("actionDependencies"), workflow_digest)
    safe_branch(str(run.get("headBranch", "")), "Source receipt head branch")
    git_sha(str(run.get("headSha", "")), "Source receipt head SHA")
    expected_run_url = f"{server_url}/{repository}/actions/runs/{run_id}"
    if run.get("htmlUrl") != expected_run_url:
        fail("Source receipt run URL is not canonical for the repository and run ID.")
    if value.get("checks") != {
        "artifactMetadataMatched": True,
        "artifactNameMatched": True,
        "artifactTimestampsValid": True,
        "runCompletedSuccessfully": True,
        "runAttemptMatched": True,
        "runUsedDefaultBranch": True,
        "runUsedApprovedWorkflowPath": True,
        "workflowFileDigestMatched": True,
        "workflowActionDependencyPolicyVerified": True,
        "workflowExternalActionsPinnedByCommit": True,
        "workflowReusableLocalAndDockerActionsForbidden": True,
        "runReportedNoReusableWorkflows": True,
        "runUrlsMatched": True,
        "artifactBelongedToRun": True,
        "artifactWasNotExpired": True,
    }:
        fail("Source receipt checks are incomplete.")
    return value


def validate_extraction_receipt(
    value: dict[str, Any],
    *,
    source_receipt: dict[str, Any] | None = None,
    source_receipt_sha256: str | None = None,
    require_fd_relative: bool = False,
) -> dict[str, Any]:
    require_exact_keys(
        value,
        {"schema", "sourceReceiptSha256", "artifact", "archive", "extraction", "checks"},
        "Source extraction receipt",
    )
    if value.get("schema") != EXTRACTION_SCHEMA:
        fail("Source extraction receipt schema is invalid.")
    receipt_sha256 = digest(
        str(value.get("sourceReceiptSha256", "")),
        "Source extraction receipt source receipt digest",
    )

    artifact = api_object(value.get("artifact"), "Source extraction receipt artifact")
    require_exact_keys(artifact, {"id", "name", "digest", "sizeInBytes"}, "Source extraction receipt artifact")
    api_integer(artifact.get("id"), "Source extraction receipt artifact ID")
    artifact_name(artifact.get("name"), "Source extraction receipt artifact name")
    digest(str(artifact.get("digest", "")), "Source extraction receipt artifact digest")
    api_integer(artifact.get("sizeInBytes"), "Source extraction receipt artifact size")

    archive = api_object(value.get("archive"), "Source extraction receipt archive")
    require_exact_keys(archive, {"fileName", "digest", "sizeInBytes"}, "Source extraction receipt archive")
    artifact_name(archive.get("fileName"), "Source extraction receipt archive file name")
    digest(str(archive.get("digest", "")), "Source extraction receipt archive digest")
    api_integer(archive.get("sizeInBytes"), "Source extraction receipt archive size")
    if archive.get("digest") != artifact.get("digest") or archive.get("sizeInBytes") != artifact.get("sizeInBytes"):
        fail("Source extraction receipt archive is not bound to the source artifact.")

    extraction = api_object(value.get("extraction"), "Source extraction receipt extraction evidence")
    require_exact_keys(
        extraction,
        {"entries", "files", "directories", "totalBytes", "fixtureDigest", "fdRelative", "fdRelativeWasRequired"},
        "Source extraction receipt extraction evidence",
    )
    entries = api_integer(extraction.get("entries"), "Source extraction receipt archive entry count")
    files = api_integer(extraction.get("files"), "Source extraction receipt file count")
    non_negative_integer(extraction.get("directories"), "Source extraction receipt directory count")
    non_negative_integer(extraction.get("totalBytes"), "Source extraction receipt total byte count")
    digest(str(extraction.get("fixtureDigest", "")), "Source extraction receipt fixture-set digest")
    if files > entries:
        fail("Source extraction receipt file count exceeds its archive entry count.")
    if not isinstance(extraction.get("fdRelative"), bool) or not isinstance(
        extraction.get("fdRelativeWasRequired"), bool
    ):
        fail("Source extraction receipt fd-relative evidence must be boolean.")
    if require_fd_relative and (
        extraction.get("fdRelative") is not True
        or extraction.get("fdRelativeWasRequired") is not True
    ):
        fail("Source extraction receipt does not prove required fd-relative extraction.")

    expected_checks = {
        "archiveWasUniqueRegularFile": True,
        "archiveDigestMatched": True,
        "archiveSizeMatched": True,
        "archiveStayedStable": True,
        "pathsWereCanonicalAscii": True,
        "caseInsensitivePathsWereUnique": True,
        "entriesWereRegularFilesOrDirectories": True,
        "compressionMethodsWereApproved": True,
        "filesWereCreatedExclusively": True,
        "destinationStayedStable": True,
        "terminalInventoryWasRehashed": True,
        "partialDestinationCleanupWasConfigured": True,
    }
    if value.get("checks") != expected_checks:
        fail("Source extraction receipt checks are incomplete.")

    if source_receipt_sha256 is not None and not hmac.compare_digest(
        receipt_sha256,
        digest(source_receipt_sha256, "Expected source artifact receipt digest"),
    ):
        fail("Source extraction receipt is not bound to the exact source artifact receipt.")
    if source_receipt is not None:
        validate_source_receipt(source_receipt)
        source_artifact = source_receipt["artifact"]
        expected_artifact = {
            "id": source_artifact["id"],
            "name": source_artifact["name"],
            "digest": source_artifact["digest"],
            "sizeInBytes": source_artifact["sizeInBytes"],
        }
        if artifact != expected_artifact:
            fail("Source extraction receipt artifact evidence does not match the source receipt.")
    return value


def validate_extraction_registry_binding(
    extraction_receipt: dict[str, Any],
    registry: dict[str, Any],
) -> None:
    extraction = extraction_receipt["extraction"]
    if (
        extraction["files"] != registry["totalFiles"]
        or extraction["totalBytes"] != registry["totalBytes"]
    ):
        fail("Source extraction receipt inventory does not match the published registry.")
    if not hmac.compare_digest(extraction["fixtureDigest"], registry["fixtureDigest"]):
        fail("Source extraction receipt file-set commitment does not match the published registry.")


def validate_source(args: argparse.Namespace) -> dict[str, Any]:
    server_url = normalize_server_url(args.server_url)
    repository = validate_repository(args.repository)
    repository_id = positive_integer(args.repository_id, "Repository ID")
    expected_run_id = positive_integer(args.source_run_id, "Source run ID")
    expected_run_attempt = positive_integer(args.source_run_attempt, "Source run attempt")
    expected_artifact_id = positive_integer(args.source_artifact_id, "Source artifact ID")
    expected_artifact_name = artifact_name(args.source_artifact_name, "Source artifact name")
    expected_digest = digest(args.source_artifact_digest, "Source artifact digest")
    expected_sha = git_sha(args.source_commit_sha, "Source commit SHA")
    expected_workflow_digest = digest(args.source_workflow_sha256, "Source workflow file digest")
    default_branch = safe_branch(args.default_branch, "Default branch")
    if WORKFLOW_FILE.fullmatch(args.source_workflow_path) is None:
        fail("Source workflow path must be a canonical .github/workflows YAML path.")

    workflow_payload = stable_read_twice(args.workflow_file, "Approved source workflow file", MAX_WORKFLOW_BYTES)
    canonical_text(workflow_payload, "Approved source workflow file")
    actual_workflow_digest = "sha256:" + hashlib.sha256(workflow_payload).hexdigest()
    if not hmac.compare_digest(actual_workflow_digest, expected_workflow_digest):
        fail("Source workflow file digest does not match the approved workflow digest.")
    action_dependencies = scan_source_workflow_action_dependencies(workflow_payload, actual_workflow_digest)

    artifact = read_json(args.artifact_metadata, "GitHub artifact metadata")
    run = read_json(args.run_metadata, "GitHub workflow run metadata")
    artifact_run = api_object(artifact.get("workflow_run"), "Artifact workflow_run")
    run_repository = api_object(run.get("repository"), "Workflow run repository")
    head_repository = api_object(run.get("head_repository"), "Workflow run head_repository")

    if api_integer(artifact.get("id"), "Artifact metadata ID") != expected_artifact_id:
        fail("Artifact metadata ID does not match the approved source artifact ID.")
    if artifact_name(artifact.get("name"), "Artifact name") != expected_artifact_name:
        fail("Artifact metadata name does not match the approved source artifact name.")
    if artifact.get("digest") != expected_digest:
        fail("Artifact metadata digest does not match the approved source digest.")
    if artifact.get("expired") is not False:
        fail("Source artifact is expired or has ambiguous expiry state.")
    size = api_integer(artifact.get("size_in_bytes"), "Artifact size")
    if size > MAX_FIXTURE_TOTAL_BYTES + MAX_REGISTRY_BYTES:
        fail("Source artifact exceeds the evaluation fixture byte bound.")
    created_text, created_at = utc_timestamp(artifact.get("created_at"), "Artifact creation time")
    expires_text, expires_at = utc_timestamp(artifact.get("expires_at"), "Artifact expiry time")
    if expires_at <= created_at:
        fail("Source artifact expiry must be later than creation time.")
    if api_integer(artifact_run.get("id"), "Artifact workflow run ID") != expected_run_id:
        fail("Source artifact does not belong to the approved workflow run.")
    if artifact_run.get("head_sha") != expected_sha or artifact_run.get("head_branch") != default_branch:
        fail("Artifact workflow metadata is not bound to the approved default-branch commit.")
    if api_integer(artifact_run.get("repository_id"), "Artifact repository ID") != repository_id:
        fail("Source artifact repository ID does not match the publishing repository.")
    if api_integer(artifact_run.get("head_repository_id"), "Artifact head repository ID") != repository_id:
        fail("Source artifact must not originate from a fork head repository.")

    if api_integer(run.get("id"), "Workflow run ID") != expected_run_id:
        fail("Workflow run metadata ID does not match the approved source run ID.")
    if api_integer(run.get("run_attempt"), "Workflow run attempt") != expected_run_attempt:
        fail("Workflow run attempt does not match the approved source run attempt.")
    if run.get("status") != "completed" or run.get("conclusion") != "success":
        fail("Source workflow run must be completed successfully.")
    if run.get("head_sha") != expected_sha or run.get("head_branch") != default_branch:
        fail("Source workflow run is not bound to the approved default-branch commit.")
    if run.get("path") != args.source_workflow_path:
        fail("Source workflow run path does not match the approved workflow path.")
    if run.get("event") not in {"push", "workflow_dispatch"}:
        fail("Source workflow run event is not approved.")
    if run.get("referenced_workflows") != []:
        fail("Source workflow run must report no reusable workflows under the single-workflow producer policy.")
    if api_integer(run_repository.get("id"), "Workflow repository ID") != repository_id:
        fail("Source workflow repository ID does not match the publishing repository.")
    if run_repository.get("full_name") != repository:
        fail("Source workflow repository name does not match the publishing repository.")
    if api_integer(head_repository.get("id"), "Workflow head repository ID") != repository_id:
        fail("Source workflow must not execute from a fork head repository.")
    if head_repository.get("full_name") != repository:
        fail("Source workflow head repository name does not match the publishing repository.")
    expected_run_url = f"{server_url}/{repository}/actions/runs/{expected_run_id}"
    if run.get("html_url") != expected_run_url:
        fail("Source workflow run URL does not match the canonical repository run URL.")

    result = {
        "schema": SOURCE_SCHEMA,
        "serverUrl": server_url,
        "repository": repository,
        "repositoryId": repository_id,
        "artifact": {
            "id": expected_artifact_id,
            "name": expected_artifact_name,
            "digest": expected_digest,
            "sizeInBytes": size,
            "createdAt": created_text,
            "expiresAt": expires_text,
        },
        "workflowRun": {
            "id": expected_run_id,
            "attempt": expected_run_attempt,
            "event": run["event"],
            "path": args.source_workflow_path,
            "fileSha256": expected_workflow_digest,
            "actionDependencies": action_dependencies,
            "headBranch": default_branch,
            "headSha": expected_sha,
            "htmlUrl": expected_run_url,
        },
        "checks": {
            "artifactMetadataMatched": True,
            "artifactNameMatched": True,
            "artifactTimestampsValid": True,
            "runCompletedSuccessfully": True,
            "runAttemptMatched": True,
            "runUsedDefaultBranch": True,
            "runUsedApprovedWorkflowPath": True,
            "workflowFileDigestMatched": True,
            "workflowActionDependencyPolicyVerified": True,
            "workflowExternalActionsPinnedByCommit": True,
            "workflowReusableLocalAndDockerActionsForbidden": True,
            "runReportedNoReusableWorkflows": True,
            "runUrlsMatched": True,
            "artifactBelongedToRun": True,
            "artifactWasNotExpired": True,
        },
    }
    validate_source_receipt(result)
    write_json(args.output, result)
    return result


def validate_relative_path(value: str, label: str) -> str:
    if not value or value.startswith(("/", "\\")) or "\\" in value or ":" in value:
        fail(f"{label} is not a canonical relative path.")
    if len(value.encode("utf-8")) > MAX_FIXTURE_PATH_BYTES:
        fail(f"{label} exceeds its UTF-8 byte bound.")
    parts = value.split("/")
    if len(parts) > MAX_FIXTURE_DEPTH:
        fail(f"{label} exceeds the fixture depth bound.")
    for part in parts:
        if len(part) > 128 or re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]*", part) is None:
            fail(f"{label} contains an unsafe path component.")
    return value


def hash_open_stream(stream: Any) -> str:
    stream.seek(0)
    hasher = hashlib.sha256()
    while True:
        chunk = stream.read(ARCHIVE_CHUNK_BYTES)
        if not chunk:
            break
        hasher.update(chunk)
    stream.seek(0)
    return "sha256:" + hasher.hexdigest()


def validate_zip_members(infos: list[zipfile.ZipInfo]) -> tuple[list[tuple[str, zipfile.ZipInfo]], set[str], int]:
    if not infos:
        fail("Source artifact archive is empty.")
    if len(infos) > MAX_SOURCE_ARCHIVE_ENTRIES:
        fail("Source artifact archive exceeds the entry-count bound.")

    files: list[tuple[str, zipfile.ZipInfo]] = []
    directories: set[str] = set()
    kinds: dict[str, str] = {}
    folded_paths: dict[str, str] = {}
    total_bytes = 0

    for index, info in enumerate(infos):
        raw_name = info.orig_filename
        if not raw_name or not raw_name.isascii() or "\x00" in raw_name:
            fail(f"Archive entry {index} path must be non-empty canonical ASCII text.")
        if info.flag_bits & 0x41:
            fail(f"Archive entry {index} is encrypted.")
        if info.compress_type not in ALLOWED_ZIP_COMPRESSION:
            fail(f"Archive entry {index} uses an unsupported compression method.")

        is_directory = info.is_dir()
        canonical_name = raw_name[:-1] if is_directory else raw_name
        if raw_name != canonical_name + ("/" if is_directory else ""):
            fail(f"Archive entry {index} path is not canonical.")
        canonical_name = validate_relative_path(canonical_name, f"Archive entry {index} path")

        unix_mode = (info.external_attr >> 16) & 0xFFFF
        file_type = stat.S_IFMT(unix_mode)
        if file_type not in (0, stat.S_IFREG, stat.S_IFDIR):
            fail(f"Archive entry {index} is a symlink, device, FIFO, socket, or other special file.")
        if is_directory and file_type == stat.S_IFREG:
            fail(f"Archive entry {index} has conflicting regular-file metadata.")
        if not is_directory and file_type == stat.S_IFDIR:
            fail(f"Archive entry {index} has conflicting directory metadata.")

        parts = canonical_name.split("/")
        for depth in range(1, len(parts) + 1):
            prefix = "/".join(parts[:depth])
            folded = prefix.lower()
            previous = folded_paths.get(folded)
            if previous is not None and previous != prefix:
                fail("Source artifact archive contains a case-insensitive path collision.")
            folded_paths[folded] = prefix
        if canonical_name in kinds:
            fail("Source artifact archive contains a duplicate path.")
        kinds[canonical_name] = "directory" if is_directory else "file"

        for depth in range(1, len(parts)):
            directories.add("/".join(parts[:depth]))
        if is_directory:
            if info.file_size != 0 or info.compress_size != 0:
                fail(f"Archive directory entry {index} must not contain data.")
            directories.add(canonical_name)
            continue

        if info.file_size < 0 or info.file_size > MAX_FIXTURE_FILE_BYTES:
            fail(f"Archive entry {index} exceeds the per-file byte bound.")
        if info.compress_size < 0 or info.compress_size > MAX_SOURCE_ARCHIVE_BYTES:
            fail(f"Archive entry {index} has an invalid compressed byte count.")
        files.append((canonical_name, info))
        if len(files) > MAX_FIXTURE_FILES:
            fail("Source artifact archive exceeds the fixture file-count bound.")
        total_bytes += info.file_size
        if total_bytes > MAX_FIXTURE_TOTAL_BYTES:
            fail("Source artifact archive exceeds the total uncompressed byte bound.")

    file_names = {name for name, _ in files}
    for name in kinds:
        parts = name.split("/")
        for depth in range(1, len(parts)):
            if "/".join(parts[:depth]) in file_names:
                fail("Source artifact archive nests an entry beneath a regular file.")
    if not files:
        fail("Source artifact archive contains no fixture files.")
    return files, directories, total_bytes


def stable_node_identity(metadata: os.stat_result) -> tuple[int, int]:
    return metadata.st_dev, metadata.st_ino


def stable_file_identity(metadata: os.stat_result) -> tuple[int, int, int, int, int]:
    return (
        metadata.st_dev,
        metadata.st_ino,
        metadata.st_size,
        metadata.st_mtime_ns,
        metadata.st_nlink,
    )


def secure_extraction_dirfd_supported() -> bool:
    required_dir_fd_operations = (os.mkdir, os.open, os.rmdir, os.stat, os.unlink)
    required_open_flags = ("O_CLOEXEC", "O_DIRECTORY", "O_NOFOLLOW")
    return (
        os.name == "posix"
        and all(operation in os.supports_dir_fd for operation in required_dir_fd_operations)
        and os.scandir in os.supports_fd
        and os.stat in os.supports_follow_symlinks
        and hasattr(os, "fchmod")
        and all(hasattr(os, flag) for flag in required_open_flags)
    )


def extraction_directory_open_flags() -> int:
    flags = os.O_RDONLY
    for name in ("O_CLOEXEC", "O_DIRECTORY", "O_NOFOLLOW"):
        if hasattr(os, name):
            flags |= getattr(os, name)
    return flags


def extraction_regular_read_flags() -> int:
    flags = os.O_RDONLY
    for name in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        if hasattr(os, name):
            flags |= getattr(os, name)
    return flags


def extraction_regular_create_flags() -> int:
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL
    for name in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        if hasattr(os, name):
            flags |= getattr(os, name)
    return flags


def open_extraction_directory_at(
    parent_descriptor: int,
    name: str,
    label: str,
) -> tuple[int, os.stat_result]:
    descriptor = -1
    try:
        path_metadata = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
        if not stat.S_ISDIR(path_metadata.st_mode):
            fail(f"{label} is not a directory.")
        descriptor = os.open(
            name,
            extraction_directory_open_flags(),
            dir_fd=parent_descriptor,
        )
        opened = os.fstat(descriptor)
        if (
            not stat.S_ISDIR(opened.st_mode)
            or stable_node_identity(opened) != stable_node_identity(path_metadata)
        ):
            fail(f"{label} changed identity while being opened.")
        return descriptor, opened
    except BaseException:
        if descriptor >= 0:
            os.close(descriptor)
        raise


def open_extraction_parent(path: Path) -> tuple[int, os.stat_result]:
    path_metadata = path.lstat()
    descriptor = -1
    try:
        descriptor = os.open(path, extraction_directory_open_flags())
        opened = os.fstat(descriptor)
        current_uid = os.geteuid() if hasattr(os, "geteuid") else getattr(opened, "st_uid", 0)
        if (
            not stat.S_ISDIR(opened.st_mode)
            or stable_node_identity(opened) != stable_node_identity(path_metadata)
            or stat.S_IMODE(opened.st_mode) & 0o022
            or getattr(opened, "st_uid", current_uid) != current_uid
        ):
            fail("Fixture extraction destination parent must be stable, owned, and not group/world writable.")
        return descriptor, opened
    except BaseException:
        if descriptor >= 0:
            os.close(descriptor)
        raise


def ensure_extraction_directory(root: Path, relative_path: str) -> Path:
    current = root
    if not relative_path:
        return current
    for part in relative_path.split("/"):
        current = current / part
        try:
            os.mkdir(current, 0o700)
        except FileExistsError:
            pass
        try:
            metadata = current.lstat()
        except OSError as error:
            raise PublicationError("Fixture extraction directory could not be verified.") from error
        if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISDIR(metadata.st_mode):
            fail("Fixture extraction encountered a non-directory path component.")
    return current


def ensure_extraction_directory_at(root_descriptor: int, relative_path: str) -> int:
    descriptor = os.dup(root_descriptor)
    try:
        if not relative_path:
            return descriptor
        for part in relative_path.split("/"):
            try:
                os.mkdir(part, 0o700, dir_fd=descriptor)
                os.fsync(descriptor)
            except FileExistsError:
                pass
            child_descriptor, _ = open_extraction_directory_at(
                descriptor,
                part,
                "Fixture extraction directory",
            )
            os.fchmod(child_descriptor, 0o700)
            os.close(descriptor)
            descriptor = child_descriptor
        return descriptor
    except BaseException:
        os.close(descriptor)
        raise


def write_all(descriptor: int, payload: bytes) -> None:
    offset = 0
    while offset < len(payload):
        written = os.write(descriptor, payload[offset:])
        if written <= 0:
            raise OSError(errno.EIO, "short extraction write")
        offset += written


def write_extracted_file(
    archive: zipfile.ZipFile,
    info: zipfile.ZipInfo,
    destination: Path,
    label: str,
) -> tuple[int, str]:
    descriptor = -1
    try:
        descriptor = os.open(destination, extraction_regular_create_flags(), 0o600)
    except OSError as error:
        raise PublicationError(f"{label} could not be created exclusively.") from error

    length = 0
    hasher = hashlib.sha256()
    try:
        with archive.open(info, "r") as source:
            while True:
                chunk = source.read(ARCHIVE_CHUNK_BYTES)
                if not chunk:
                    break
                length += len(chunk)
                if length > info.file_size or length > MAX_FIXTURE_FILE_BYTES:
                    fail(f"{label} expanded beyond its declared byte bound.")
                write_all(descriptor, chunk)
                hasher.update(chunk)
        if hasattr(os, "fchmod"):
            os.fchmod(descriptor, 0o600)
        else:
            os.chmod(destination, 0o600)
        os.fsync(descriptor)
        opened = os.fstat(descriptor)
    except BaseException:
        os.close(descriptor)
        descriptor = -1
        try:
            destination.unlink(missing_ok=True)
        except OSError:
            pass
        raise
    finally:
        if descriptor >= 0:
            os.close(descriptor)

    metadata = require_file(destination, label, MAX_FIXTURE_FILE_BYTES)
    if (
        length != info.file_size
        or metadata.st_size != info.file_size
        or stable_file_identity(metadata) != stable_file_identity(opened)
        or (os.name == "posix" and stat.S_IMODE(metadata.st_mode) != 0o600)
    ):
        fail(f"{label} length, mode, or identity does not match the archive extraction.")
    return length, "sha256:" + hasher.hexdigest()


def write_extracted_file_at(
    archive: zipfile.ZipFile,
    info: zipfile.ZipInfo,
    parent_descriptor: int,
    name: str,
    label: str,
) -> tuple[int, str]:
    descriptor = -1
    opened: os.stat_result | None = None
    try:
        descriptor = os.open(
            name,
            extraction_regular_create_flags(),
            0o600,
            dir_fd=parent_descriptor,
        )
        with archive.open(info, "r") as source:
            length = 0
            hasher = hashlib.sha256()
            while True:
                chunk = source.read(ARCHIVE_CHUNK_BYTES)
                if not chunk:
                    break
                length += len(chunk)
                if length > info.file_size or length > MAX_FIXTURE_FILE_BYTES:
                    fail(f"{label} expanded beyond its declared byte bound.")
                write_all(descriptor, chunk)
                hasher.update(chunk)
        os.fchmod(descriptor, 0o600)
        os.fsync(descriptor)
        opened = os.fstat(descriptor)
        path_metadata = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
        if (
            not stat.S_ISREG(opened.st_mode)
            or opened.st_nlink != 1
            or length != info.file_size
            or opened.st_size != info.file_size
            or stat.S_IMODE(opened.st_mode) != 0o600
            or stable_file_identity(opened) != stable_file_identity(path_metadata)
        ):
            fail(f"{label} length, mode, or identity does not match the archive extraction.")
        os.fsync(parent_descriptor)
        return length, "sha256:" + hasher.hexdigest()
    except BaseException:
        if descriptor >= 0:
            try:
                opened = os.fstat(descriptor)
                path_metadata = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
                if stable_node_identity(opened) == stable_node_identity(path_metadata):
                    os.unlink(name, dir_fd=parent_descriptor)
                    os.fsync(parent_descriptor)
            except OSError:
                pass
        raise
    finally:
        if descriptor >= 0:
            os.close(descriptor)


def hash_extracted_file_at(
    parent_descriptor: int,
    name: str,
    label: str,
) -> tuple[int, str]:
    path_before = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
    if not stat.S_ISREG(path_before.st_mode) or path_before.st_nlink != 1:
        fail(f"{label} is not a single-link regular file during terminal verification.")
    descriptor = os.open(
        name,
        extraction_regular_read_flags(),
        dir_fd=parent_descriptor,
    )
    try:
        opened_before = os.fstat(descriptor)
        if stable_file_identity(opened_before) != stable_file_identity(path_before):
            fail(f"{label} changed identity while being reopened.")
        hasher = hashlib.sha256()
        length = 0
        while True:
            chunk = os.read(descriptor, ARCHIVE_CHUNK_BYTES)
            if not chunk:
                break
            length += len(chunk)
            if length > MAX_FIXTURE_FILE_BYTES:
                fail(f"{label} exceeds the terminal verification byte bound.")
            hasher.update(chunk)
        opened_after = os.fstat(descriptor)
    finally:
        os.close(descriptor)
    path_after = os.stat(name, dir_fd=parent_descriptor, follow_symlinks=False)
    if len({stable_file_identity(item) for item in (path_before, opened_before, opened_after, path_after)}) != 1:
        fail(f"{label} changed during terminal verification.")
    return length, "sha256:" + hasher.hexdigest()


def scan_extracted_tree_at(root_descriptor: int) -> tuple[list[dict[str, Any]], set[str]]:
    files: list[dict[str, Any]] = []
    directories: set[str] = set()
    entry_count = 0

    def visit(descriptor: int, prefix: str) -> None:
        nonlocal entry_count
        before = os.fstat(descriptor)
        if not stat.S_ISDIR(before.st_mode):
            fail("Fixture extraction terminal scan encountered a non-directory handle.")
        with os.scandir(descriptor) as entries:
            names = sorted(entry.name for entry in entries)
        for name in names:
            if not name.isascii() or SAFE_SEGMENT.fullmatch(name) is None:
                fail("Fixture extraction terminal scan encountered an unsafe entry name.")
            relative_path = f"{prefix}/{name}" if prefix else name
            validate_relative_path(relative_path, "Extracted fixture terminal path")
            entry_count += 1
            if entry_count > MAX_SOURCE_ARCHIVE_ENTRIES:
                fail("Fixture extraction terminal scan exceeds the entry-count bound.")
            metadata = os.stat(name, dir_fd=descriptor, follow_symlinks=False)
            if stat.S_ISDIR(metadata.st_mode):
                directories.add(relative_path)
                child_descriptor, opened = open_extraction_directory_at(
                    descriptor,
                    name,
                    f"Extracted fixture directory {relative_path}",
                )
                try:
                    if stable_node_identity(opened) != stable_node_identity(metadata):
                        fail("Extracted fixture directory changed during terminal verification.")
                    visit(child_descriptor, relative_path)
                finally:
                    os.close(child_descriptor)
            elif stat.S_ISREG(metadata.st_mode):
                length, file_digest = hash_extracted_file_at(
                    descriptor,
                    name,
                    f"Extracted fixture {relative_path}",
                )
                files.append({"path": relative_path, "length": length, "sha256": file_digest})
                if len(files) > MAX_FIXTURE_FILES:
                    fail("Fixture extraction terminal scan exceeds the fixture file-count bound.")
            else:
                fail("Fixture extraction terminal scan encountered a link or special entry.")
        after = os.fstat(descriptor)
        if stable_file_identity(after) != stable_file_identity(before):
            fail("Fixture extraction directory changed during terminal verification.")

    visit(root_descriptor, "")
    return sorted(files, key=lambda item: item["path"]), directories


def scan_extracted_tree_path(root: Path) -> tuple[list[dict[str, Any]], set[str]]:
    files: list[dict[str, Any]] = []
    directories: set[str] = set()
    entry_count = 0
    for current, child_directories, child_files in os.walk(root, topdown=True, followlinks=False):
        current_path = Path(current)
        child_directories.sort()
        child_files.sort()
        for name in child_directories:
            entry_count += 1
            candidate = current_path / name
            relative_path = candidate.relative_to(root).as_posix()
            validate_relative_path(relative_path, "Extracted fixture terminal path")
            metadata = candidate.lstat()
            if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISDIR(metadata.st_mode):
                fail("Fixture extraction terminal scan encountered a non-directory entry.")
            directories.add(relative_path)
        for name in child_files:
            entry_count += 1
            candidate = current_path / name
            relative_path = candidate.relative_to(root).as_posix()
            validate_relative_path(relative_path, "Extracted fixture terminal path")
            metadata = require_file(candidate, f"Extracted fixture {relative_path}", MAX_FIXTURE_FILE_BYTES)
            payload = stable_read(candidate, f"Extracted fixture {relative_path}", MAX_FIXTURE_FILE_BYTES)
            files.append(
                {
                    "path": relative_path,
                    "length": metadata.st_size,
                    "sha256": "sha256:" + hashlib.sha256(payload).hexdigest(),
                }
            )
        if entry_count > MAX_SOURCE_ARCHIVE_ENTRIES:
            fail("Fixture extraction terminal scan exceeds the entry-count bound.")
    return sorted(files, key=lambda item: item["path"]), directories


def require_exact_extraction_inventory(
    observed_files: list[dict[str, Any]],
    observed_directories: set[str],
    expected_files: list[dict[str, Any]],
    expected_directories: set[str],
) -> None:
    if observed_files != sorted(expected_files, key=lambda item: item["path"]):
        fail("Fixture extraction terminal file inventory does not match written bytes.")
    if observed_directories != expected_directories:
        fail("Fixture extraction terminal directory inventory does not match the archive.")


def cleanup_extraction_tree_at(
    parent_descriptor: int,
    root_name: str,
    root_descriptor: int,
    allowed_files: set[str],
    allowed_directories: set[str],
) -> None:
    def visit(descriptor: int, prefix: str) -> None:
        with os.scandir(descriptor) as entries:
            names = sorted(entry.name for entry in entries)
        for name in names:
            relative_path = f"{prefix}/{name}" if prefix else name
            metadata = os.stat(name, dir_fd=descriptor, follow_symlinks=False)
            if stat.S_ISDIR(metadata.st_mode):
                if relative_path not in allowed_directories:
                    fail("Partial fixture destination contains an unexpected directory and was preserved.")
                child_descriptor, _ = open_extraction_directory_at(
                    descriptor,
                    name,
                    "Partial fixture extraction directory",
                )
                try:
                    visit(child_descriptor, relative_path)
                    os.rmdir(name, dir_fd=descriptor)
                    if os.fstat(child_descriptor).st_nlink != 0:
                        fail("Partial fixture directory removal did not detach the verified directory.")
                    os.fsync(descriptor)
                finally:
                    os.close(child_descriptor)
            elif stat.S_ISREG(metadata.st_mode) and metadata.st_nlink == 1:
                if relative_path not in allowed_files:
                    fail("Partial fixture destination contains an unexpected file and was preserved.")
                file_descriptor = os.open(
                    name,
                    extraction_regular_read_flags(),
                    dir_fd=descriptor,
                )
                try:
                    opened = os.fstat(file_descriptor)
                    if stable_file_identity(opened) != stable_file_identity(metadata):
                        fail("Partial fixture file changed before cleanup.")
                    os.unlink(name, dir_fd=descriptor)
                    if os.fstat(file_descriptor).st_nlink != 0:
                        fail("Partial fixture file removal did not detach the verified file.")
                    os.fsync(descriptor)
                finally:
                    os.close(file_descriptor)
            else:
                fail("Partial fixture destination contains a link or special entry and was preserved.")

    root_metadata = os.fstat(root_descriptor)
    visit(root_descriptor, "")
    path_metadata = os.stat(root_name, dir_fd=parent_descriptor, follow_symlinks=False)
    if stable_node_identity(root_metadata) != stable_node_identity(path_metadata):
        fail("Partial fixture destination root changed before cleanup.")
    os.rmdir(root_name, dir_fd=parent_descriptor)
    if os.fstat(root_descriptor).st_nlink != 0:
        fail("Partial fixture destination root removal did not detach the verified directory.")
    os.fsync(parent_descriptor)


def cleanup_extraction_tree_path(
    root: Path,
    root_metadata: os.stat_result,
    allowed_files: set[str],
    allowed_directories: set[str],
) -> None:
    current_root = root.lstat()
    if (
        stat.S_ISLNK(current_root.st_mode)
        or not stat.S_ISDIR(current_root.st_mode)
        or stable_node_identity(current_root) != stable_node_identity(root_metadata)
    ):
        fail("Partial fixture destination root changed and was preserved.")
    files: list[Path] = []
    directories: list[Path] = []
    for current, child_directories, child_files in os.walk(root, topdown=False, followlinks=False):
        current_path = Path(current)
        for name in child_files:
            candidate = current_path / name
            relative_path = candidate.relative_to(root).as_posix()
            metadata = candidate.lstat()
            if (
                relative_path not in allowed_files
                or stat.S_ISLNK(metadata.st_mode)
                or not stat.S_ISREG(metadata.st_mode)
                or metadata.st_nlink != 1
            ):
                fail("Partial fixture destination contains an unexpected or unsafe file and was preserved.")
            files.append(candidate)
        for name in child_directories:
            candidate = current_path / name
            relative_path = candidate.relative_to(root).as_posix()
            metadata = candidate.lstat()
            if (
                relative_path not in allowed_directories
                or stat.S_ISLNK(metadata.st_mode)
                or not stat.S_ISDIR(metadata.st_mode)
            ):
                fail("Partial fixture destination contains an unexpected or unsafe directory and was preserved.")
            directories.append(candidate)
    for candidate in sorted(files, key=lambda item: len(item.parts), reverse=True):
        candidate.unlink()
    for candidate in sorted(directories, key=lambda item: len(item.parts), reverse=True):
        candidate.rmdir()
    root.rmdir()


def extract_zip_with_dirfd(
    archive: zipfile.ZipFile,
    files: list[tuple[str, zipfile.ZipInfo]],
    directories: set[str],
    destination_parent: Path,
    destination_name: str,
) -> tuple[list[dict[str, Any]], os.stat_result, os.stat_result]:
    parent_descriptor, parent_metadata = open_extraction_parent(destination_parent)
    root_descriptor = -1
    root_created = False
    allowed_files = {name for name, _ in files}
    try:
        os.mkdir(destination_name, 0o700, dir_fd=parent_descriptor)
        os.fsync(parent_descriptor)
        root_created = True
        root_descriptor, root_metadata = open_extraction_directory_at(
            parent_descriptor,
            destination_name,
            "Fixture extraction destination",
        )
        os.fchmod(root_descriptor, 0o700)
        extracted_files: list[dict[str, Any]] = []
        for directory in sorted(directories, key=lambda item: (item.count("/"), item)):
            directory_descriptor = ensure_extraction_directory_at(root_descriptor, directory)
            os.close(directory_descriptor)
        for relative_path, info in sorted(files, key=lambda item: item[0]):
            parent_path, _, file_name = relative_path.rpartition("/")
            directory_descriptor = ensure_extraction_directory_at(root_descriptor, parent_path)
            try:
                length, file_digest = write_extracted_file_at(
                    archive,
                    info,
                    directory_descriptor,
                    file_name,
                    f"Extracted fixture {relative_path}",
                )
            finally:
                os.close(directory_descriptor)
            extracted_files.append({"path": relative_path, "length": length, "sha256": file_digest})
        observed_files, observed_directories = scan_extracted_tree_at(root_descriptor)
        require_exact_extraction_inventory(
            observed_files,
            observed_directories,
            extracted_files,
            directories,
        )
        destination_after = os.stat(
            destination_name,
            dir_fd=parent_descriptor,
            follow_symlinks=False,
        )
        parent_after = destination_parent.lstat()
        if (
            stable_node_identity(destination_after) != stable_node_identity(root_metadata)
            or stable_node_identity(parent_after) != stable_node_identity(parent_metadata)
            or stable_node_identity(os.fstat(parent_descriptor)) != stable_node_identity(parent_metadata)
        ):
            fail("Fixture extraction destination or parent changed identity during extraction.")
        return extracted_files, root_metadata, destination_after
    except BaseException as extraction_error:
        if root_created:
            if root_descriptor < 0:
                raise PublicationError(
                    "Fixture extraction failed before the partial destination could be safely rebound; it was preserved."
                ) from extraction_error
            try:
                cleanup_extraction_tree_at(
                    parent_descriptor,
                    destination_name,
                    root_descriptor,
                    allowed_files,
                    directories,
                )
            except BaseException as cleanup_error:
                raise PublicationError(
                    "Fixture extraction failed and the partial destination could not be safely removed; it was preserved."
                ) from cleanup_error
        raise
    finally:
        if root_descriptor >= 0:
            os.close(root_descriptor)
        os.close(parent_descriptor)


def extract_zip_with_paths(
    archive: zipfile.ZipFile,
    files: list[tuple[str, zipfile.ZipInfo]],
    directories: set[str],
    destination: Path,
) -> tuple[list[dict[str, Any]], os.stat_result, os.stat_result]:
    root_created = False
    root_metadata: os.stat_result | None = None
    allowed_files = {name for name, _ in files}
    try:
        os.mkdir(destination, 0o700)
        root_created = True
        root_metadata = destination.lstat()
        extracted_files: list[dict[str, Any]] = []
        for directory in sorted(directories, key=lambda item: (item.count("/"), item)):
            ensure_extraction_directory(destination, directory)
        for relative_path, info in sorted(files, key=lambda item: item[0]):
            parent_path, _, file_name = relative_path.rpartition("/")
            parent = ensure_extraction_directory(destination, parent_path)
            length, file_digest = write_extracted_file(
                archive,
                info,
                parent / file_name,
                f"Extracted fixture {relative_path}",
            )
            extracted_files.append({"path": relative_path, "length": length, "sha256": file_digest})
        observed_files, observed_directories = scan_extracted_tree_path(destination)
        require_exact_extraction_inventory(
            observed_files,
            observed_directories,
            extracted_files,
            directories,
        )
        destination_after = destination.lstat()
        if stable_node_identity(destination_after) != stable_node_identity(root_metadata):
            fail("Fixture extraction destination changed identity during extraction.")
        return extracted_files, root_metadata, destination_after
    except BaseException as extraction_error:
        if root_created:
            if root_metadata is None:
                raise PublicationError(
                    "Fixture extraction failed before the partial destination identity could be verified; it was preserved."
                ) from extraction_error
            try:
                cleanup_extraction_tree_path(
                    destination,
                    root_metadata,
                    allowed_files,
                    directories,
                )
            except BaseException as cleanup_error:
                raise PublicationError(
                    "Fixture extraction failed and the partial destination could not be safely removed; it was preserved."
                ) from cleanup_error
        raise

def extract_source_archive(args: argparse.Namespace) -> dict[str, Any]:
    source_payload = stable_read_twice(args.source_receipt, "Source receipt", MAX_JSON_BYTES)
    source_receipt_value = strict_json_loads(canonical_text(source_payload, "Source receipt"), "Source receipt")
    if not isinstance(source_receipt_value, dict):
        fail("Source receipt must contain a JSON object.")
    source_receipt = validate_source_receipt(source_receipt_value)
    source_receipt_sha256 = "sha256:" + hashlib.sha256(source_payload).hexdigest()
    artifact = source_receipt["artifact"]
    expected_size = artifact["sizeInBytes"]
    expected_digest = artifact["digest"]

    archive_root = require_directory(args.archive_root, "Source archive quarantine root")
    quarantine_entries = list(archive_root.iterdir())
    if len(quarantine_entries) != 1:
        fail("Source archive quarantine root must contain exactly one entry.")
    archive_path = quarantine_entries[0]
    archive_metadata = require_file(archive_path, "Downloaded source artifact archive", MAX_SOURCE_ARCHIVE_BYTES)
    archive_name = artifact_name(archive_path.name, "Downloaded source artifact archive name")
    if archive_metadata.st_size != expected_size:
        fail("Downloaded source artifact archive size does not match GitHub metadata.")

    destination_argument = args.destination
    if destination_argument.name in ("", ".", "..") or SAFE_SEGMENT.fullmatch(destination_argument.name) is None:
        fail("Fixture extraction destination name is not canonical.")
    destination_parent = require_directory(destination_argument.parent, "Fixture extraction destination parent")
    destination = destination_parent / destination_argument.name
    try:
        destination.lstat()
    except FileNotFoundError:
        pass
    except OSError as error:
        raise PublicationError("Fixture extraction destination could not be checked.") from error
    else:
        fail("Fixture extraction destination must not already exist.")

    use_dirfd = secure_extraction_dirfd_supported()
    if getattr(args, "require_fd_relative", False) and not use_dirfd:
        fail("Fixture extraction requires complete POSIX dirfd, fd-scan, no-follow, and close-on-exec support.")

    flags = extraction_regular_read_flags()
    try:
        descriptor = os.open(archive_path, flags)
    except OSError as error:
        raise PublicationError("Downloaded source artifact archive could not be opened without following links.") from error

    extracted_files: list[dict[str, Any]] = []
    directory_count = 0
    try:
        opened_before = os.fstat(descriptor)
        if (
            not stat.S_ISREG(opened_before.st_mode)
            or opened_before.st_nlink != 1
            or stable_node_identity(opened_before) != stable_node_identity(archive_metadata)
        ):
            fail("Downloaded source artifact archive changed identity while being opened.")
        with os.fdopen(descriptor, "rb") as stream:
            descriptor = -1
            actual_digest = hash_open_stream(stream)
            if not hmac.compare_digest(actual_digest, expected_digest):
                fail("Downloaded source artifact archive digest does not match GitHub metadata.")
            try:
                with zipfile.ZipFile(stream, "r") as archive:
                    archive_infos = archive.infolist()
                    files, directories, expected_total_bytes = validate_zip_members(archive_infos)
                    archive_entry_count = len(archive_infos)
                    if use_dirfd:
                        extracted_files, destination_before, destination_after = extract_zip_with_dirfd(
                            archive,
                            files,
                            directories,
                            destination_parent,
                            destination_argument.name,
                        )
                    else:
                        extracted_files, destination_before, destination_after = extract_zip_with_paths(
                            archive,
                            files,
                            directories,
                            destination,
                        )
                    directory_count = len(directories)
            except (zipfile.BadZipFile, zipfile.LargeZipFile, NotImplementedError, RuntimeError) as error:
                raise PublicationError("Source artifact is not a supported, structurally valid ZIP archive.") from error

            second_digest = hash_open_stream(stream)
            if not hmac.compare_digest(actual_digest, second_digest):
                fail("Downloaded source artifact archive changed while it was extracted.")
            opened_after = os.fstat(stream.fileno())
    finally:
        if descriptor >= 0:
            os.close(descriptor)

    archive_after = require_file(archive_path, "Downloaded source artifact archive", MAX_SOURCE_ARCHIVE_BYTES)
    archive_identities = {
        stable_file_identity(item)
        for item in (archive_metadata, opened_before, opened_after, archive_after)
    }
    if len(archive_identities) != 1:
        fail("Downloaded source artifact archive changed during verification or extraction.")
    if (
        stat.S_ISLNK(destination_before.st_mode)
        or not stat.S_ISDIR(destination_before.st_mode)
        or stable_node_identity(destination_before) != stable_node_identity(destination_after)
    ):
        fail("Fixture extraction destination changed identity during extraction.")
    total_bytes = sum(item["length"] for item in extracted_files)
    if total_bytes != expected_total_bytes:
        fail("Extracted fixture byte count does not match the validated archive inventory.")

    result = {
        "schema": EXTRACTION_SCHEMA,
        "sourceReceiptSha256": source_receipt_sha256,
        "artifact": {
            "id": artifact["id"],
            "name": artifact["name"],
            "digest": expected_digest,
            "sizeInBytes": expected_size,
        },
        "archive": {
            "fileName": archive_name,
            "digest": actual_digest,
            "sizeInBytes": archive_metadata.st_size,
        },
        "extraction": {
            "entries": archive_entry_count,
            "files": len(extracted_files),
            "directories": directory_count,
            "totalBytes": total_bytes,
            "fixtureDigest": fixture_set_digest(sorted(extracted_files, key=lambda item: item["path"])),
            "fdRelative": use_dirfd,
            "fdRelativeWasRequired": bool(getattr(args, "require_fd_relative", False)),
        },
        "checks": {
            "archiveWasUniqueRegularFile": True,
            "archiveDigestMatched": True,
            "archiveSizeMatched": True,
            "archiveStayedStable": True,
            "pathsWereCanonicalAscii": True,
            "caseInsensitivePathsWereUnique": True,
            "entriesWereRegularFilesOrDirectories": True,
            "compressionMethodsWereApproved": True,
            "filesWereCreatedExclusively": True,
            "destinationStayedStable": True,
            "terminalInventoryWasRehashed": True,
            "partialDestinationCleanupWasConfigured": True,
        },
    }
    validate_extraction_receipt(
        result,
        source_receipt=source_receipt,
        source_receipt_sha256=source_receipt_sha256,
        require_fd_relative=bool(getattr(args, "require_fd_relative", False)),
    )
    write_json(args.output, result)
    return result


def length_prefixed(value: bytes) -> bytes:
    return struct.pack(">i", len(value)) + value


def fixture_set_digest(fixtures: list[dict[str, Any]]) -> str:
    commitment = hashlib.sha256()
    commitment.update((FIXTURE_SET_SCHEMA + "\0").encode("utf-8"))
    commitment.update(struct.pack(">i", len(fixtures)))
    for fixture in fixtures:
        commitment.update(length_prefixed(fixture["path"].encode("utf-8")))
        commitment.update(length_prefixed(b"file"))
        commitment.update(struct.pack(">q", fixture["length"]))
        commitment.update(bytes.fromhex(fixture["sha256"][7:]))
    return "sha256:" + commitment.hexdigest()


def validate_registry(path: Path) -> tuple[dict[str, Any], bytes]:
    payload = stable_read_twice(path, "Published fixture registry", MAX_REGISTRY_BYTES)
    registry = strict_json_loads(canonical_text(payload, "Published fixture registry"), "Published fixture registry")
    if not isinstance(registry, dict):
        fail("Published fixture registry must contain a JSON object.")
    require_exact_keys(
        registry,
        {"schemaVersion", "registryId", "registryVersion", "suiteId", "suiteVersion", "totalFiles", "totalBytes", "fixtureDigest", "fixtures"},
        "Published fixture registry",
    )
    if registry.get("schemaVersion") != REGISTRY_SCHEMA:
        fail("Published fixture registry schema is invalid.")
    for field in ("registryId", "registryVersion", "suiteId", "suiteVersion"):
        if IDENTIFIER.fullmatch(str(registry.get(field, ""))) is None:
            fail(f"Published fixture registry {field} is not canonical.")
    fixtures = registry.get("fixtures")
    if not isinstance(fixtures, list) or not 1 <= len(fixtures) <= MAX_FIXTURE_FILES:
        fail("Published fixture registry fixture count is outside the supported bound.")
    normalized: list[dict[str, Any]] = []
    names: list[str] = []
    total = 0
    for index, item in enumerate(fixtures):
        if not isinstance(item, dict):
            fail("Published fixture registry contains a non-object fixture entry.")
        require_exact_keys(item, {"path", "kind", "length", "sha256"}, f"Fixture entry {index}")
        name = validate_relative_path(str(item.get("path", "")), f"Fixture entry {index} path")
        if item.get("kind") != "file":
            fail("Published fixture registry entries must have kind file.")
        length = item.get("length")
        if not isinstance(length, int) or isinstance(length, bool) or not 0 <= length <= MAX_FIXTURE_FILE_BYTES:
            fail("Published fixture registry contains an invalid fixture length.")
        file_digest = str(item.get("sha256", ""))
        digest(file_digest, "Fixture entry digest")
        normalized.append({"path": name, "kind": "file", "length": length, "sha256": file_digest})
        names.append(name)
        total += length
        if total > MAX_FIXTURE_TOTAL_BYTES:
            fail("Published fixture registry exceeds the total byte bound.")
    if names != sorted(names) or len(names) != len(set(names)):
        fail("Published fixture registry paths must be unique and ordinal-sorted.")
    if registry.get("totalFiles") != len(normalized) or registry.get("totalBytes") != total:
        fail("Published fixture registry totals are inconsistent.")
    computed = fixture_set_digest(normalized)
    if registry.get("fixtureDigest") != computed:
        fail("Published fixture registry fixture-set commitment is inconsistent.")
    return registry, payload


def validate_subject_name(name: str) -> None:
    parts = name.split("/")
    if any(part in ("", ".", "..") or SAFE_SEGMENT.fullmatch(part) is None for part in parts):
        fail(f"Subject path contains a non-portable segment: {name!r}.")


def parse_manifest_payload(payload: bytes, label: str, maximum_files: int) -> list[tuple[str, str]]:
    text = canonical_text(payload, label)
    records: list[tuple[str, str]] = []
    seen: set[str] = set()
    for line in text.splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})  (.+)", line)
        if match is None:
            fail(f"{label} is not in canonical sha256sum format.")
        file_digest, name = match.groups()
        validate_subject_name(name)
        if name in seen:
            fail(f"{label} contains a duplicate path: {name}.")
        seen.add(name)
        records.append((name, file_digest))
        if len(records) > maximum_files:
            fail(f"{label} exceeds its file count bound.")
    if not records or [name for name, _ in records] != sorted(name for name, _ in records):
        fail(f"{label} must contain canonically sorted paths.")
    return records


def walk_regular_files(root: Path, label: str) -> dict[str, Path]:
    files: dict[str, Path] = {}
    for current, directories, names in os.walk(root, topdown=True, followlinks=False):
        current_path = Path(current)
        directories.sort()
        names.sort()
        for directory in directories:
            candidate = current_path / directory
            metadata = candidate.lstat()
            if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISDIR(metadata.st_mode):
                fail(f"{label} contains a symlinked or non-directory entry.")
            validate_subject_name(candidate.relative_to(root).as_posix())
        for name in names:
            candidate = current_path / name
            relative = candidate.relative_to(root).as_posix()
            validate_subject_name(relative)
            require_file(candidate, f"{label} file {relative}")
            files[relative] = candidate
            if len(files) > MAX_PUBLISHER_FILES:
                fail(f"{label} exceeds its file count bound.")
    return files


def create_publisher_manifest(args: argparse.Namespace) -> dict[str, Any]:
    root = require_directory(args.bundle_root, "Publisher bundle root")
    output = args.output.resolve(strict=False)
    if output.parent != root or output.name != PUBLISHER_MANIFEST_FILE:
        fail(f"Publisher manifest must be the direct {PUBLISHER_MANIFEST_FILE} child of the bundle root.")
    if output.exists() or output.is_symlink():
        fail("Publisher bundle manifest must not pre-exist.")
    observed = walk_regular_files(root, "Publisher bundle")
    if "CodingAgent.Evaluation.dll" not in observed:
        fail("Publisher bundle is missing CodingAgent.Evaluation.dll.")
    records: list[tuple[str, str]] = []
    total = 0
    for name in sorted(observed):
        payload = stable_read_twice(observed[name], f"Publisher bundle file {name}", MAX_PUBLISHER_BYTES)
        total += len(payload)
        if total > MAX_PUBLISHER_BYTES:
            fail("Publisher bundle exceeds its total byte bound.")
        records.append((name, hashlib.sha256(payload).hexdigest()))
    manifest = "".join(f"{file_digest}  {name}\n" for name, file_digest in records).encode("utf-8")
    if len(manifest) > MAX_MANIFEST_BYTES:
        fail("Publisher bundle manifest exceeds its byte bound.")
    write_new(output, manifest)
    reread = stable_read_twice(output, "Publisher bundle manifest", MAX_MANIFEST_BYTES)
    if manifest != reread:
        fail("Publisher bundle manifest changed after publication.")
    return {
        "files": len(records),
        "bytes": total,
        "manifestSha256": "sha256:" + hashlib.sha256(manifest).hexdigest(),
    }

def verify_publisher_bundle(args: argparse.Namespace) -> dict[str, Any]:
    root = require_directory(args.bundle_root, "Publisher bundle root")
    payload = stable_read_twice(args.manifest, "Publisher bundle manifest", MAX_MANIFEST_BYTES)
    expected_manifest_digest = digest(args.expected_manifest_sha256, "Expected publisher manifest digest")
    actual_manifest_digest = "sha256:" + hashlib.sha256(payload).hexdigest()
    if not hmac.compare_digest(expected_manifest_digest, actual_manifest_digest):
        fail("Publisher bundle manifest digest does not match the preflight output.")
    records = parse_manifest_payload(payload, "Publisher bundle manifest", MAX_PUBLISHER_FILES)
    observed = walk_regular_files(root, "Publisher bundle")
    manifest_relative = args.manifest.resolve(strict=True).relative_to(root).as_posix()
    observed.pop(manifest_relative, None)
    if set(observed) != {name for name, _ in records}:
        fail("Publisher bundle file set does not match its manifest.")
    total = 0
    for name, expected in records:
        payload_file = stable_read_twice(observed[name], f"Publisher bundle file {name}", MAX_PUBLISHER_BYTES)
        total += len(payload_file)
        if total > MAX_PUBLISHER_BYTES:
            fail("Publisher bundle exceeds its total byte bound.")
        if not hmac.compare_digest(hashlib.sha256(payload_file).hexdigest(), expected):
            fail(f"Publisher bundle digest mismatch: {name}.")
    if "CodingAgent.Evaluation.dll" not in observed:
        fail("Publisher bundle is missing CodingAgent.Evaluation.dll.")
    return {"files": len(records), "bytes": total, "manifestSha256": actual_manifest_digest}


def publication_context(args: argparse.Namespace) -> dict[str, Any]:
    repository = validate_repository(args.repository)
    repository_id = positive_integer(args.repository_id, "Repository ID")
    commit_sha = git_sha(args.commit_sha, "Publication commit SHA")
    workflow_sha = git_sha(args.workflow_sha, "Publication workflow SHA")
    default_branch = safe_branch(args.default_branch, "Default branch")
    if commit_sha != workflow_sha:
        fail("Protected publisher workflow SHA must equal the checked-out source commit SHA.")
    expected_ref = f"refs/heads/{default_branch}"
    if args.ref != expected_ref:
        fail("Protected publisher must run from the repository default branch.")
    expected_workflow_ref = f"{repository}/{WORKFLOW_PATH}@{expected_ref}"
    if args.workflow_ref != expected_workflow_ref:
        fail("Protected publisher workflow ref is not bound to the canonical workflow and default branch.")
    if args.environment != ENVIRONMENT:
        fail(f"Protected publisher must use the {ENVIRONMENT} environment.")
    if args.runner_environment != "github-hosted" or args.runner_os != "Linux" or args.runner_arch != "X64":
        fail("Protected publisher requires a GitHub-hosted Linux X64 runner.")
    return {
        "serverUrl": normalize_server_url(args.server_url),
        "repository": repository,
        "repositoryId": repository_id,
        "commitSha": commit_sha,
        "ref": expected_ref,
        "defaultBranch": default_branch,
        "runId": positive_integer(args.run_id, "Publication run ID"),
        "runAttempt": positive_integer(args.run_attempt, "Publication run attempt"),
        "workflowRef": expected_workflow_ref,
        "workflowSha": workflow_sha,
        "environment": ENVIRONMENT,
        "runner": {"environment": "github-hosted", "os": "Linux", "arch": "X64"},
    }


def registry_subject(publication_root: Path) -> tuple[Path, str]:
    registry_root = require_directory(publication_root / REGISTRY_DIRECTORY, "Registry directory")
    entries = list(registry_root.iterdir())
    if len(entries) != 1:
        fail("Registry directory must contain exactly one registry artifact.")
    registry = entries[0]
    require_file(registry, "Published fixture registry", MAX_REGISTRY_BYTES)
    relative = registry.relative_to(publication_root).as_posix()
    validate_subject_name(relative)
    return registry, relative


def prepare(args: argparse.Namespace) -> dict[str, Any]:
    root = require_directory(args.publication_root, "Publication root")
    registry_path, registry_relative = registry_subject(root)
    context = publication_context(args)
    expected_name = f"evaluation-fixture-registry-{context['commitSha']}-{context['runId']}-{context['runAttempt']}.json"
    if registry_path.name != expected_name:
        fail("Registry output path is not bound to the publication commit, run, and attempt.")
    if {entry.name for entry in root.iterdir()} != {REGISTRY_DIRECTORY}:
        fail("Publication root contains unexpected entries before preparation.")
    for name in (
        SOURCE_FILE,
        EXTRACTION_FILE,
        PUBLISHER_MANIFEST_FILE,
        SUBJECTS_MANIFEST,
        PREDICATE_FILE,
        BUNDLE_FILE,
        PUBLICATION_FILE,
    ):
        candidate = root / name
        if candidate.exists() or candidate.is_symlink():
            fail(f"Publication output must not pre-exist: {name}.")

    registry, registry_payload = validate_registry(registry_path)
    source_payload = copy_new(args.source_receipt, root / SOURCE_FILE, "Source artifact receipt", MAX_JSON_BYTES)
    source = strict_json_loads(canonical_text(source_payload, "Source artifact receipt"), "Source artifact receipt")
    if not isinstance(source, dict):
        fail("Source artifact receipt must contain a JSON object.")
    validate_source_receipt(source)
    if (
        source.get("serverUrl") != context["serverUrl"]
        or source.get("repository") != context["repository"]
        or source.get("repositoryId") != context["repositoryId"]
    ):
        fail("Source receipt repository context does not match the protected publisher context.")
    source_receipt_sha256 = "sha256:" + hashlib.sha256(source_payload).hexdigest()

    extraction_payload = copy_new(
        args.extraction_receipt,
        root / EXTRACTION_FILE,
        "Source extraction receipt",
        MAX_JSON_BYTES,
    )
    extraction = strict_json_loads(
        canonical_text(extraction_payload, "Source extraction receipt"),
        "Source extraction receipt",
    )
    if not isinstance(extraction, dict):
        fail("Source extraction receipt must contain a JSON object.")
    validate_extraction_receipt(
        extraction,
        source_receipt=source,
        source_receipt_sha256=source_receipt_sha256,
        require_fd_relative=True,
    )
    validate_extraction_registry_binding(extraction, registry)

    publisher_manifest = copy_new(
        args.publisher_manifest,
        root / PUBLISHER_MANIFEST_FILE,
        "Publisher bundle manifest",
        MAX_MANIFEST_BYTES,
    )
    publisher_manifest_sha = "sha256:" + hashlib.sha256(publisher_manifest).hexdigest()
    if publisher_manifest_sha != digest(args.publisher_manifest_sha256, "Publisher manifest digest"):
        fail("Publisher manifest digest changed after protected bundle verification.")
    publisher_artifact = {
        "id": positive_integer(args.publisher_artifact_id, "Publisher bundle artifact ID"),
        "digest": digest(args.publisher_artifact_digest, "Publisher bundle artifact digest"),
        "manifest": PUBLISHER_MANIFEST_FILE,
        "manifestSha256": publisher_manifest_sha,
        "tool": "CodingAgent.Evaluation.dll",
    }
    predicate_type = normalize_server_url(args.server_url) + f"/{context['repository']}" + PREDICATE_SUFFIX
    registry_digest = "sha256:" + hashlib.sha256(registry_payload).hexdigest()
    manifest_payload = f"{registry_digest[7:]}  {registry_relative}\n".encode("utf-8")
    write_new(root / SUBJECTS_MANIFEST, manifest_payload)
    predicate = {
        "schema": PREDICATE_SCHEMA,
        "predicateType": predicate_type,
        "publication": context,
        "registry": {
            "path": registry_relative,
            "artifactSha256": registry_digest,
            "schemaVersion": registry["schemaVersion"],
            "registryId": registry["registryId"],
            "registryVersion": registry["registryVersion"],
            "suiteId": registry["suiteId"],
            "suiteVersion": registry["suiteVersion"],
            "fixtureDigest": registry["fixtureDigest"],
            "totalFiles": registry["totalFiles"],
            "totalBytes": registry["totalBytes"],
        },
        "sourceArtifact": {
            "receipt": SOURCE_FILE,
            "receiptSha256": source_receipt_sha256,
            **source,
        },
        "sourceExtraction": {
            "receipt": EXTRACTION_FILE,
            "receiptSha256": "sha256:" + hashlib.sha256(extraction_payload).hexdigest(),
            **extraction,
        },
        "publisherBundle": publisher_artifact,
        "localChecks": {
            "sourceArtifactMetadataVerified": True,
            "sourceRunCompletedSuccessfully": True,
            "sourceWorkflowActionDependencyPolicyVerified": True,
            "sourceRepositoryMatchedPublisher": True,
            "sourceExtractionReceiptVerified": True,
            "sourceExtractionBoundToSourceReceipt": True,
            "fdRelativeExtractionRequiredAndUsed": True,
            "terminalExtractedInventoryRehashed": True,
            "extractionInventoryMatchedRegistry": True,
            "extractionFileSetCommitmentMatchedRegistry": True,
            "fullDownloadedFixtureRootPublished": True,
            "registryCanonicalContractVerified": True,
            "registryArtifactRereadStable": True,
            "publisherBundleManifestVerified": True,
            "attemptUniqueOutputVerified": True,
        },
    }
    write_json(root / PREDICATE_FILE, predicate)
    return predicate


def decode_base64(value: Any, label: str) -> bytes:
    if not isinstance(value, str) or not value:
        fail(f"{label} must be non-empty base64.")
    try:
        decoded = base64.b64decode(value, validate=True)
    except (binascii.Error, ValueError) as error:
        raise PublicationError(f"{label} is not valid base64.") from error
    if not decoded:
        fail(f"{label} must decode to non-empty bytes.")
    return decoded


def extract_statement(bundle: dict[str, Any]) -> dict[str, Any]:
    if bundle.get("mediaType") != SIGSTORE_BUNDLE_MEDIA_TYPE:
        fail("Attestation bundle uses an unsupported media type.")
    envelope = bundle.get("dsseEnvelope")
    if not isinstance(envelope, dict) or envelope.get("payloadType") != IN_TOTO_PAYLOAD_TYPE:
        fail("Attestation bundle does not contain a supported DSSE envelope.")
    signatures = envelope.get("signatures")
    if not isinstance(signatures, list) or len(signatures) != 1 or not isinstance(signatures[0], dict):
        fail("Attestation bundle must contain exactly one DSSE signature.")
    decode_base64(signatures[0].get("sig"), "DSSE signature")
    verification = bundle.get("verificationMaterial")
    if not isinstance(verification, dict):
        fail("Attestation bundle is missing verification material.")
    values: list[Any] = []
    certificate = verification.get("certificate")
    if isinstance(certificate, dict):
        values.append(certificate.get("rawBytes"))
    chain = verification.get("x509CertificateChain")
    if isinstance(chain, dict) and isinstance(chain.get("certificates"), list):
        values.extend(item.get("rawBytes") for item in chain["certificates"] if isinstance(item, dict))
    public_key = verification.get("publicKey")
    if isinstance(public_key, dict):
        values.append(public_key.get("rawBytes"))
    if not any(values):
        fail("Attestation bundle has no usable signing verification material.")
    for index, value in enumerate(item for item in values if item):
        decode_base64(value, f"Signing verification material {index}")
    statement_payload = decode_base64(envelope.get("payload"), "DSSE payload")
    if len(statement_payload) > MAX_JSON_BYTES:
        fail("Attestation statement exceeds its bounded size.")
    try:
        statement = strict_json_loads(statement_payload.decode("utf-8", errors="strict"), "Attestation statement")
    except UnicodeDecodeError as error:
        raise PublicationError("Attestation statement is not strict UTF-8 JSON.") from error
    if not isinstance(statement, dict):
        fail("Attestation statement must be a JSON object.")
    return statement


def manifest_records(root: Path) -> list[tuple[str, str]]:
    payload = stable_read_twice(root / SUBJECTS_MANIFEST, "Subject manifest", MAX_MANIFEST_BYTES)
    records = parse_manifest_payload(payload, "Subject manifest", 1)
    registry_path, registry_relative = registry_subject(root)
    actual = hashlib.sha256(stable_read_twice(registry_path, "Published fixture registry", MAX_REGISTRY_BYTES)).hexdigest()
    if records != [(registry_relative, actual)]:
        fail("Subject manifest does not exactly match the registry artifact.")
    return records


def validate_predicate(root: Path, records: list[tuple[str, str]]) -> dict[str, Any]:
    predicate = read_json(root / PREDICATE_FILE, "Publication predicate")
    require_exact_keys(
        predicate,
        {
            "schema",
            "predicateType",
            "publication",
            "registry",
            "sourceArtifact",
            "sourceExtraction",
            "publisherBundle",
            "localChecks",
        },
        "Publication predicate",
    )
    if predicate.get("schema") != PREDICATE_SCHEMA:
        fail("Publication predicate schema is invalid.")
    publication = api_object(predicate.get("publication"), "Publication predicate context")
    expected_type = publication.get("serverUrl", "") + f"/{publication.get('repository', '')}" + PREDICATE_SUFFIX
    if predicate.get("predicateType") != expected_type:
        fail("Publication predicate type is not bound to its repository.")
    registry_path, registry_relative = registry_subject(root)
    registry, registry_payload = validate_registry(registry_path)
    expected_registry = {
        "path": registry_relative,
        "artifactSha256": "sha256:" + hashlib.sha256(registry_payload).hexdigest(),
        "schemaVersion": registry["schemaVersion"],
        "registryId": registry["registryId"],
        "registryVersion": registry["registryVersion"],
        "suiteId": registry["suiteId"],
        "suiteVersion": registry["suiteVersion"],
        "fixtureDigest": registry["fixtureDigest"],
        "totalFiles": registry["totalFiles"],
        "totalBytes": registry["totalBytes"],
    }
    if predicate.get("registry") != expected_registry:
        fail("Publication predicate registry evidence is inconsistent.")
    source_payload = stable_read_twice(root / SOURCE_FILE, "Source artifact receipt", MAX_JSON_BYTES)
    source = strict_json_loads(canonical_text(source_payload, "Source artifact receipt"), "Source artifact receipt")
    if not isinstance(source, dict):
        fail("Source artifact receipt must contain an object.")
    validate_source_receipt(source)
    publication_context_value = api_object(predicate.get("publication"), "Publication predicate context")
    if (
        source.get("serverUrl") != publication_context_value.get("serverUrl")
        or source.get("repository") != publication_context_value.get("repository")
        or source.get("repositoryId") != publication_context_value.get("repositoryId")
    ):
        fail("Publication predicate source repository context is inconsistent.")
    source_receipt_sha256 = "sha256:" + hashlib.sha256(source_payload).hexdigest()
    if predicate.get("sourceArtifact") != {
        "receipt": SOURCE_FILE,
        "receiptSha256": source_receipt_sha256,
        **source,
    }:
        fail("Publication predicate source artifact evidence is inconsistent.")

    extraction_payload = stable_read_twice(root / EXTRACTION_FILE, "Source extraction receipt", MAX_JSON_BYTES)
    extraction = strict_json_loads(
        canonical_text(extraction_payload, "Source extraction receipt"),
        "Source extraction receipt",
    )
    if not isinstance(extraction, dict):
        fail("Source extraction receipt must contain an object.")
    validate_extraction_receipt(
        extraction,
        source_receipt=source,
        source_receipt_sha256=source_receipt_sha256,
        require_fd_relative=True,
    )
    validate_extraction_registry_binding(extraction, registry)
    if predicate.get("sourceExtraction") != {
        "receipt": EXTRACTION_FILE,
        "receiptSha256": "sha256:" + hashlib.sha256(extraction_payload).hexdigest(),
        **extraction,
    }:
        fail("Publication predicate source extraction evidence is inconsistent.")

    publisher = api_object(predicate.get("publisherBundle"), "Publication predicate publisher bundle")
    require_exact_keys(publisher, {"id", "digest", "manifest", "manifestSha256", "tool"}, "Publisher bundle evidence")
    api_integer(publisher.get("id"), "Publisher bundle artifact ID")
    digest(str(publisher.get("digest", "")), "Publisher bundle artifact digest")
    if publisher.get("manifest") != PUBLISHER_MANIFEST_FILE or publisher.get("tool") != "CodingAgent.Evaluation.dll":
        fail("Publication predicate publisher bundle paths are invalid.")
    manifest_payload = stable_read_twice(root / PUBLISHER_MANIFEST_FILE, "Publisher bundle manifest", MAX_MANIFEST_BYTES)
    if publisher.get("manifestSha256") != "sha256:" + hashlib.sha256(manifest_payload).hexdigest():
        fail("Publication predicate publisher manifest digest is inconsistent.")
    if predicate.get("localChecks") != {
        "sourceArtifactMetadataVerified": True,
        "sourceRunCompletedSuccessfully": True,
        "sourceWorkflowActionDependencyPolicyVerified": True,
        "sourceRepositoryMatchedPublisher": True,
        "sourceExtractionReceiptVerified": True,
        "sourceExtractionBoundToSourceReceipt": True,
        "fdRelativeExtractionRequiredAndUsed": True,
        "terminalExtractedInventoryRehashed": True,
        "extractionInventoryMatchedRegistry": True,
        "extractionFileSetCommitmentMatchedRegistry": True,
        "fullDownloadedFixtureRootPublished": True,
        "registryCanonicalContractVerified": True,
        "registryArtifactRereadStable": True,
        "publisherBundleManifestVerified": True,
        "attemptUniqueOutputVerified": True,
    }:
        fail("Publication predicate local checks are incomplete.")
    if records != [(registry_relative, hashlib.sha256(registry_payload).hexdigest())]:
        fail("Publication predicate registry subject is inconsistent.")
    return predicate


def validate_bundle(bundle: dict[str, Any], predicate: dict[str, Any], records: list[tuple[str, str]]) -> None:
    statement = extract_statement(bundle)
    require_exact_keys(statement, {"_type", "subject", "predicateType", "predicate"}, "Attestation statement")
    expected_subjects = [{"name": name, "digest": {"sha256": file_digest}} for name, file_digest in records]
    if statement.get("_type") != IN_TOTO_STATEMENT_TYPE:
        fail("Attestation statement is not in-toto Statement v1.")
    if statement.get("subject") != expected_subjects:
        fail("Attestation subject does not exactly match the registry manifest.")
    if statement.get("predicateType") != predicate.get("predicateType") or statement.get("predicate") != predicate:
        fail("Attestation predicate does not exactly match the prepared predicate.")


def finalize(args: argparse.Namespace) -> dict[str, Any]:
    root = require_directory(args.publication_root, "Publication root")
    for name in (BUNDLE_FILE, PUBLICATION_FILE):
        if (root / name).exists() or (root / name).is_symlink():
            fail(f"Final publication output must not pre-exist: {name}.")
    records = manifest_records(root)
    predicate = validate_predicate(root, records)
    bundle_payload = stable_read_twice(args.bundle, "Generated attestation bundle", MAX_BUNDLE_BYTES)
    bundle = strict_json_loads(canonical_text(bundle_payload, "Generated attestation bundle"), "Generated attestation bundle")
    if not isinstance(bundle, dict):
        fail("Generated attestation bundle must contain a JSON object.")
    validate_bundle(bundle, predicate, records)
    if SAFE_ATTESTATION_ID.fullmatch(args.attestation_id) is None:
        fail("GitHub attestation ID is invalid.")
    context = predicate["publication"]
    expected_url = f"{context['serverUrl']}/{context['repository']}/attestations/{args.attestation_id}"
    if args.attestation_url != expected_url:
        fail("GitHub attestation URL is not bound to the expected repository and ID.")
    write_new(root / BUNDLE_FILE, bundle_payload)
    result = {
        "schema": PUBLICATION_SCHEMA,
        "attestation": {
            "id": args.attestation_id,
            "url": expected_url,
            "bundle": BUNDLE_FILE,
            "bundleSha256": "sha256:" + hashlib.sha256(bundle_payload).hexdigest(),
            "mediaType": SIGSTORE_BUNDLE_MEDIA_TYPE,
            "signatureVerifiedByPublicationScript": False,
        },
        "publication": context,
        "registry": predicate["registry"],
        "sourceArtifact": predicate["sourceArtifact"],
        "sourceExtraction": predicate["sourceExtraction"],
        "publisherBundle": predicate["publisherBundle"],
        "subjects": {
            "manifest": SUBJECTS_MANIFEST,
            "manifestSha256": "sha256:" + hashlib.sha256(stable_read_twice(root / SUBJECTS_MANIFEST, "Subject manifest", MAX_MANIFEST_BYTES)).hexdigest(),
            "count": 1,
        },
        "predicate": {
            "file": PREDICATE_FILE,
            "type": predicate["predicateType"],
            "sha256": "sha256:" + hashlib.sha256(stable_read_twice(root / PREDICATE_FILE, "Publication predicate", MAX_JSON_BYTES)).hexdigest(),
        },
        "localChecks": {
            "bundleSubjectSetMatchesManifest": True,
            "bundlePredicateMatchesPublicationPredicate": True,
            "signatureVerifiedByGitHubCliRequired": True,
            "fixtureBytesExcludedFromPublication": True,
        },
    }
    write_json(root / PUBLICATION_FILE, result)
    return result


def validate_root_entries(root: Path) -> None:
    files = {
        SOURCE_FILE,
        EXTRACTION_FILE,
        PUBLISHER_MANIFEST_FILE,
        SUBJECTS_MANIFEST,
        PREDICATE_FILE,
        BUNDLE_FILE,
        PUBLICATION_FILE,
    }
    observed_files: set[str] = set()
    observed_directories: set[str] = set()
    for entry in root.iterdir():
        metadata = entry.lstat()
        if stat.S_ISLNK(metadata.st_mode):
            fail("Publication root contains a symlinked entry.")
        if stat.S_ISREG(metadata.st_mode):
            observed_files.add(entry.name)
        elif stat.S_ISDIR(metadata.st_mode):
            observed_directories.add(entry.name)
        else:
            fail("Publication root contains a non-regular entry.")
    if observed_files != files or observed_directories != {REGISTRY_DIRECTORY}:
        fail("Publication root contains an unexpected or missing top-level entry.")


def verify(args: argparse.Namespace) -> dict[str, Any]:
    root = require_directory(args.publication_root, "Publication root")
    validate_root_entries(root)
    records = manifest_records(root)
    predicate = validate_predicate(root, records)
    bundle = read_json(root / BUNDLE_FILE, "Attestation bundle", MAX_BUNDLE_BYTES)
    validate_bundle(bundle, predicate, records)
    metadata = read_json(root / PUBLICATION_FILE, "Publication metadata", MAX_JSON_BYTES)
    require_exact_keys(
        metadata,
        {
            "schema",
            "attestation",
            "publication",
            "registry",
            "sourceArtifact",
            "sourceExtraction",
            "publisherBundle",
            "subjects",
            "predicate",
            "localChecks",
        },
        "Publication metadata",
    )
    if metadata.get("schema") != PUBLICATION_SCHEMA:
        fail("Publication metadata schema is invalid.")
    attestation = api_object(metadata.get("attestation"), "Publication attestation metadata")
    attestation_id = str(attestation.get("id", ""))
    if SAFE_ATTESTATION_ID.fullmatch(attestation_id) is None:
        fail("Publication metadata attestation ID is invalid.")
    context = predicate["publication"]
    bundle_payload = stable_read_twice(root / BUNDLE_FILE, "Attestation bundle", MAX_BUNDLE_BYTES)
    if attestation != {
        "id": attestation_id,
        "url": f"{context['serverUrl']}/{context['repository']}/attestations/{attestation_id}",
        "bundle": BUNDLE_FILE,
        "bundleSha256": "sha256:" + hashlib.sha256(bundle_payload).hexdigest(),
        "mediaType": SIGSTORE_BUNDLE_MEDIA_TYPE,
        "signatureVerifiedByPublicationScript": False,
    }:
        fail("Publication attestation metadata is inconsistent.")
    expected_subjects = {
        "manifest": SUBJECTS_MANIFEST,
        "manifestSha256": "sha256:" + hashlib.sha256(stable_read_twice(root / SUBJECTS_MANIFEST, "Subject manifest", MAX_MANIFEST_BYTES)).hexdigest(),
        "count": 1,
    }
    expected_predicate = {
        "file": PREDICATE_FILE,
        "type": predicate["predicateType"],
        "sha256": "sha256:" + hashlib.sha256(stable_read_twice(root / PREDICATE_FILE, "Publication predicate", MAX_JSON_BYTES)).hexdigest(),
    }
    if metadata.get("publication") != context or metadata.get("registry") != predicate["registry"]:
        fail("Publication workflow or registry metadata is inconsistent.")
    if (
        metadata.get("sourceArtifact") != predicate["sourceArtifact"]
        or metadata.get("sourceExtraction") != predicate["sourceExtraction"]
        or metadata.get("publisherBundle") != predicate["publisherBundle"]
    ):
        fail("Publication source, extraction, or publisher metadata is inconsistent.")
    if metadata.get("subjects") != expected_subjects or metadata.get("predicate") != expected_predicate:
        fail("Publication subject or predicate inventory is inconsistent.")
    if metadata.get("localChecks") != {
        "bundleSubjectSetMatchesManifest": True,
        "bundlePredicateMatchesPublicationPredicate": True,
        "signatureVerifiedByGitHubCliRequired": True,
        "fixtureBytesExcludedFromPublication": True,
    }:
        fail("Publication metadata local checks are incomplete.")
    expected_source_workflow_path = args.expected_source_workflow_path
    if expected_source_workflow_path is not None and WORKFLOW_FILE.fullmatch(expected_source_workflow_path) is None:
        fail("Expected source workflow path is not canonical.")
    expectations = [
        (args.expected_repository, context.get("repository"), "repository"),
        (args.expected_commit_sha, context.get("commitSha"), "commit SHA"),
        (args.expected_workflow_sha, context.get("workflowSha"), "workflow SHA"),
        (positive_integer(args.expected_source_run_id, "Expected source run ID") if args.expected_source_run_id else None, predicate["sourceArtifact"]["workflowRun"]["id"], "source run ID"),
        (positive_integer(args.expected_source_run_attempt, "Expected source run attempt") if args.expected_source_run_attempt else None, predicate["sourceArtifact"]["workflowRun"]["attempt"], "source run attempt"),
        (positive_integer(args.expected_source_artifact_id, "Expected source artifact ID") if args.expected_source_artifact_id else None, predicate["sourceArtifact"]["artifact"]["id"], "source artifact ID"),
        (artifact_name(args.expected_source_artifact_name, "Expected source artifact name") if args.expected_source_artifact_name else None, predicate["sourceArtifact"]["artifact"]["name"], "source artifact name"),
        (digest(args.expected_source_artifact_digest, "Expected source artifact digest") if args.expected_source_artifact_digest else None, predicate["sourceArtifact"]["artifact"]["digest"], "source artifact digest"),
        (git_sha(args.expected_source_commit_sha, "Expected source commit SHA") if args.expected_source_commit_sha else None, predicate["sourceArtifact"]["workflowRun"]["headSha"], "source commit SHA"),
        (expected_source_workflow_path, predicate["sourceArtifact"]["workflowRun"]["path"], "source workflow path"),
        (digest(args.expected_source_workflow_sha256, "Expected source workflow digest") if args.expected_source_workflow_sha256 else None, predicate["sourceArtifact"]["workflowRun"]["fileSha256"], "source workflow digest"),
        (positive_integer(args.expected_publisher_artifact_id, "Expected publisher artifact ID") if args.expected_publisher_artifact_id else None, predicate["publisherBundle"]["id"], "publisher artifact ID"),
        (digest(args.expected_publisher_artifact_digest, "Expected publisher artifact digest") if args.expected_publisher_artifact_digest else None, predicate["publisherBundle"]["digest"], "publisher artifact digest"),
    ]
    for expected, actual, label in expectations:
        if expected is not None and not hmac.compare_digest(str(expected), str(actual)):
            fail(f"Publication {label} does not match the expected workflow context.")
    return metadata


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser()
    subparsers = parser.add_subparsers(dest="command", required=True)

    source = subparsers.add_parser("validate-source")
    source.add_argument("--artifact-metadata", required=True, type=Path)
    source.add_argument("--run-metadata", required=True, type=Path)
    source.add_argument("--workflow-file", required=True, type=Path)
    source.add_argument("--output", required=True, type=Path)
    for name in ("server-url", "repository", "repository-id", "source-run-id", "source-run-attempt", "source-artifact-id", "source-artifact-name", "source-artifact-digest", "source-commit-sha", "default-branch", "source-workflow-path", "source-workflow-sha256"):
        source.add_argument(f"--{name}", required=True)

    extraction = subparsers.add_parser("extract-source-archive")
    extraction.add_argument("--archive-root", required=True, type=Path)
    extraction.add_argument("--source-receipt", required=True, type=Path)
    extraction.add_argument("--destination", required=True, type=Path)
    extraction.add_argument("--output", required=True, type=Path)
    extraction.add_argument("--require-fd-relative", action="store_true")

    create_bundle = subparsers.add_parser("create-publisher-manifest")
    create_bundle.add_argument("--bundle-root", required=True, type=Path)
    create_bundle.add_argument("--output", required=True, type=Path)
    bundle = subparsers.add_parser("verify-publisher-bundle")
    bundle.add_argument("--bundle-root", required=True, type=Path)
    bundle.add_argument("--manifest", required=True, type=Path)
    bundle.add_argument("--expected-manifest-sha256", required=True)

    prepare_parser = subparsers.add_parser("prepare")
    prepare_parser.add_argument("--publication-root", required=True, type=Path)
    prepare_parser.add_argument("--source-receipt", required=True, type=Path)
    prepare_parser.add_argument("--extraction-receipt", required=True, type=Path)
    prepare_parser.add_argument("--publisher-manifest", required=True, type=Path)
    for name in ("server-url", "repository", "repository-id", "commit-sha", "ref", "default-branch", "run-id", "run-attempt", "workflow-ref", "workflow-sha", "environment", "runner-environment", "runner-os", "runner-arch", "publisher-artifact-id", "publisher-artifact-digest", "publisher-manifest-sha256"):
        prepare_parser.add_argument(f"--{name}", required=True)

    finalize_parser = subparsers.add_parser("finalize")
    finalize_parser.add_argument("--publication-root", required=True, type=Path)
    finalize_parser.add_argument("--bundle", required=True, type=Path)
    finalize_parser.add_argument("--attestation-id", required=True)
    finalize_parser.add_argument("--attestation-url", required=True)

    verify_parser = subparsers.add_parser("verify")
    verify_parser.add_argument("--publication-root", required=True, type=Path)
    for name in ("expected-repository", "expected-commit-sha", "expected-workflow-sha", "expected-source-run-id", "expected-source-run-attempt", "expected-source-artifact-id", "expected-source-artifact-name", "expected-source-artifact-digest", "expected-source-commit-sha", "expected-source-workflow-path", "expected-source-workflow-sha256", "expected-publisher-artifact-id", "expected-publisher-artifact-digest"):
        verify_parser.add_argument(f"--{name}")
    return parser


def main() -> int:
    args = build_parser().parse_args()
    try:
        if args.command == "validate-source":
            result = validate_source(args)
            print(f"Evaluation fixture source verified: artifact={result['artifact']['id']}, run={result['workflowRun']['id']}.")
        elif args.command == "extract-source-archive":
            result = extract_source_archive(args)
            print(
                "Evaluation fixture archive safely extracted: "
                f"{result['extraction']['files']} files, "
                f"{result['extraction']['totalBytes']} bytes."
            )
        elif args.command == "create-publisher-manifest":
            result = create_publisher_manifest(args)
            print(f"Evaluation registry publisher manifest created: {result['files']} files, sha256={result['manifestSha256']}.")
        elif args.command == "verify-publisher-bundle":
            result = verify_publisher_bundle(args)
            print(f"Evaluation registry publisher bundle verified: {result['files']} files, sha256={result['manifestSha256']}.")
        elif args.command == "prepare":
            result = prepare(args)
            print(f"Evaluation registry publication prepared: {result['registry']['artifactSha256']}.")
        elif args.command == "finalize":
            result = finalize(args)
            print(f"Evaluation registry publication finalized: attestation={result['attestation']['id']}.")
        else:
            result = verify(args)
            print(f"Evaluation registry publication integrity passed: {result['registry']['artifactSha256']}. Cryptographic trust must also pass GitHub CLI verification.")
        return 0
    except (OSError, PublicationError) as error:
        print(f"Evaluation registry publication failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
