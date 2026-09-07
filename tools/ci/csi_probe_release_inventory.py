#!/usr/bin/env python3
"""Create and validate the immutable release inventory for the staging-only CSI probe image."""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import re
import stat
import sys
from pathlib import Path
from typing import Any

SCHEMA = "coding-agent-csi-probe-release-inventory/v1"
STATUS = "attested"
SIGNER_WORKFLOW = ".github/workflows/release-csi-probe-image.yml"
PROVENANCE_PREDICATE = "https://slsa.dev/provenance/v1"
SBOM_PREDICATE = "https://cyclonedx.org/bom"
MAX_INVENTORY_BYTES = 32 * 1024
MAX_EVIDENCE_BYTES = 64 * 1024 * 1024
SHA256 = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
OCI_DIGEST = re.compile(r"^sha256:[0-9a-f]{64}$", re.ASCII)
COMMIT = re.compile(r"^[0-9a-f]{40}$", re.ASCII)
REPOSITORY = re.compile(r"^ghcr\.io/[a-z0-9](?:[a-z0-9._/-]{0,253}[a-z0-9])?-csi-probe$", re.ASCII)
RELEASE_REF = re.compile(
    r"^refs/tags/v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
    r"(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
    re.ASCII,
)
RELEASE_VERSION = re.compile(
    r"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
    r"(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
    re.ASCII,
)
UTC_SECONDS = re.compile(r"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$", re.ASCII)
EXPECTED_KEYS = {
    "schema",
    "status",
    "imageRepository",
    "imageDigest",
    "imageReference",
    "platform",
    "sourceCommit",
    "sourceRef",
    "sourceCreatedAtUtc",
    "releaseVersion",
    "signerWorkflow",
    "provenancePredicateType",
    "sbomPredicateType",
    "sbomSha256",
    "vulnerabilityReportSha256",
    "provenanceBundleSha256",
    "sbomBundleSha256",
}


class InventoryError(ValueError):
    pass


def fail(message: str) -> None:
    raise InventoryError(message)


def strict_json_bytes(content: bytes) -> object:
    if not content or len(content) > MAX_INVENTORY_BYTES:
        fail("CSI probe release inventory is empty or exceeds the reviewed byte limit.")
    if content.startswith(b"\xef\xbb\xbf") or b"\r" in content or b"\x00" in content:
        fail("CSI probe release inventory must be UTF-8, LF-only, BOM-free, and NUL-free.")

    def reject_duplicates(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                fail(f"CSI probe release inventory contains duplicate property {key!r}.")
            result[key] = value
        return result

    try:
        return json.loads(
            content.decode("utf-8"),
            object_pairs_hook=reject_duplicates,
            parse_constant=lambda value: fail(f"Non-finite JSON value {value!r} is forbidden."),
        )
    except (UnicodeError, json.JSONDecodeError) as error:
        raise InventoryError("CSI probe release inventory is not strict UTF-8 JSON.") from error


def exact_mapping(value: object) -> dict[str, Any]:
    if not isinstance(value, dict) or set(value) != EXPECTED_KEYS:
        observed = sorted(value) if isinstance(value, dict) else type(value).__name__
        fail(f"CSI probe release inventory keys differ from the reviewed schema: {observed}.")
    return value


def parse_utc(value: object) -> None:
    if not isinstance(value, str) or not UTC_SECONDS.fullmatch(value):
        fail("sourceCreatedAtUtc must be canonical UTC with second precision.")
    try:
        parsed = dt.datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=dt.timezone.utc)
    except ValueError as error:
        raise InventoryError("sourceCreatedAtUtc is not a valid UTC timestamp.") from error
    if parsed.year < 2020:
        fail("sourceCreatedAtUtc is outside the reviewed release epoch.")


def require_sha(value: object, label: str) -> str:
    if not isinstance(value, str) or not SHA256.fullmatch(value):
        fail(f"{label} must be a lower-case SHA-256 hex digest.")
    return value


def validate_document(
    document: object,
    *,
    expected_image_reference: str | None = None,
    expected_source_commit: str | None = None,
    expected_source_ref: str | None = None,
) -> dict[str, Any]:
    root = exact_mapping(document)
    if root["schema"] != SCHEMA or root["status"] != STATUS:
        fail("CSI probe release inventory schema or status differs from the reviewed contract.")
    repository = root["imageRepository"]
    digest = root["imageDigest"]
    reference = root["imageReference"]
    if not isinstance(repository, str) or not REPOSITORY.fullmatch(repository):
        fail("CSI probe image repository must be a bounded lower-case GHCR -csi-probe repository.")
    if not isinstance(digest, str) or not OCI_DIGEST.fullmatch(digest):
        fail("CSI probe image digest must be an exact lower-case sha256 OCI digest.")
    if reference != f"{repository}@{digest}":
        fail("CSI probe imageReference does not exactly bind imageRepository and imageDigest.")
    if root["platform"] != "linux/amd64":
        fail("CSI probe release inventory platform must remain linux/amd64.")
    commit = root["sourceCommit"]
    source_ref = root["sourceRef"]
    release_version = root["releaseVersion"]
    if not isinstance(commit, str) or not COMMIT.fullmatch(commit):
        fail("CSI probe sourceCommit must be a lower-case 40-character Git commit.")
    if not isinstance(source_ref, str) or not RELEASE_REF.fullmatch(source_ref):
        fail("CSI probe sourceRef must be a protected semantic-version tag ref.")
    if not isinstance(release_version, str) or not RELEASE_VERSION.fullmatch(release_version):
        fail("CSI probe releaseVersion must be a bounded semantic version.")
    if source_ref != f"refs/tags/v{release_version}":
        fail("CSI probe sourceRef and releaseVersion differ.")
    parse_utc(root["sourceCreatedAtUtc"])
    if root["signerWorkflow"] != SIGNER_WORKFLOW:
        fail("CSI probe signerWorkflow differs from the reviewed release workflow.")
    if root["provenancePredicateType"] != PROVENANCE_PREDICATE:
        fail("CSI probe provenance predicate type differs from the reviewed contract.")
    if root["sbomPredicateType"] != SBOM_PREDICATE:
        fail("CSI probe SBOM predicate type differs from the reviewed contract.")
    for key, label in (
        ("sbomSha256", "SBOM digest"),
        ("vulnerabilityReportSha256", "vulnerability report digest"),
        ("provenanceBundleSha256", "provenance attestation bundle digest"),
        ("sbomBundleSha256", "SBOM attestation bundle digest"),
    ):
        require_sha(root[key], label)
    if expected_image_reference is not None and reference != expected_image_reference:
        fail("CSI probe image reference differs from the protected expected reference.")
    if expected_source_commit is not None and commit != expected_source_commit:
        fail("CSI probe source commit differs from the protected expected commit.")
    if expected_source_ref is not None and source_ref != expected_source_ref:
        fail("CSI probe source ref differs from the protected expected ref.")
    return root


def evidence_identity(metadata: os.stat_result) -> tuple[int, int, int, int, int]:
    return (
        metadata.st_dev,
        metadata.st_ino,
        metadata.st_mode,
        metadata.st_size,
        metadata.st_mtime_ns,
    )


def sha256_regular_file(path: Path, label: str) -> str:
    if not path.is_absolute():
        fail(f"{label} path must be absolute.")
    if path != path.resolve(strict=False):
        fail(f"{label} path must be canonical and contain no symlinked components.")

    before = path.stat(follow_symlinks=False)
    if not stat.S_ISREG(before.st_mode) or path.is_symlink() or before.st_nlink != 1:
        fail(f"{label} must be a single-link regular file.")
    if before.st_size <= 0 or before.st_size > MAX_EVIDENCE_BYTES:
        fail(f"{label} is empty or exceeds the reviewed byte limit.")

    flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_BINARY", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor = os.open(path, flags)
    try:
        opened = os.fstat(descriptor)
        if evidence_identity(opened) != evidence_identity(before) or opened.st_nlink != 1:
            fail(f"{label} changed before it could be opened safely.")
        digest = hashlib.sha256()
        with os.fdopen(descriptor, "rb", closefd=False) as stream:
            while chunk := stream.read(1024 * 1024):
                digest.update(chunk)
        after_open = os.fstat(descriptor)
        after_path = path.stat(follow_symlinks=False)
        if (
            evidence_identity(after_open) != evidence_identity(opened)
            or after_open.st_nlink != 1
            or evidence_identity(after_path) != evidence_identity(opened)
            or after_path.st_nlink != 1
        ):
            fail(f"{label} changed while it was hashed.")
        return digest.hexdigest()
    finally:
        os.close(descriptor)


def build_document(args: argparse.Namespace) -> dict[str, object]:
    document: dict[str, object] = {
        "schema": SCHEMA,
        "status": STATUS,
        "imageRepository": args.image_repository,
        "imageDigest": args.image_digest,
        "imageReference": f"{args.image_repository}@{args.image_digest}",
        "platform": "linux/amd64",
        "sourceCommit": args.source_commit,
        "sourceRef": args.source_ref,
        "sourceCreatedAtUtc": args.source_created_at_utc,
        "releaseVersion": args.release_version,
        "signerWorkflow": SIGNER_WORKFLOW,
        "provenancePredicateType": PROVENANCE_PREDICATE,
        "sbomPredicateType": SBOM_PREDICATE,
        "sbomSha256": sha256_regular_file(args.sbom, "CSI probe SBOM"),
        "vulnerabilityReportSha256": sha256_regular_file(
            args.vulnerability_report, "CSI probe vulnerability report"
        ),
        "provenanceBundleSha256": sha256_regular_file(
            args.provenance_bundle, "CSI probe provenance bundle"
        ),
        "sbomBundleSha256": sha256_regular_file(args.sbom_bundle, "CSI probe SBOM bundle"),
    }
    return validate_document(
        document,
        expected_image_reference=f"{args.image_repository}@{args.image_digest}",
        expected_source_commit=args.source_commit,
        expected_source_ref=args.source_ref,
    )


def write_new_file(path: Path, content: bytes) -> None:
    parent = path.parent.resolve()
    if not parent.is_dir() or parent.is_symlink():
        fail("CSI probe inventory output parent must be an existing real directory.")
    target = (parent / path.name).resolve(strict=False)
    if target.parent != parent:
        fail("CSI probe inventory output escapes its reviewed parent directory.")
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_CLOEXEC", 0)
    if hasattr(os, "O_NOFOLLOW"):
        flags |= os.O_NOFOLLOW
    descriptor = os.open(target, flags, 0o600)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            descriptor = -1
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
        target.chmod(0o600)
        if os.name == "posix":
            directory_descriptor = os.open(
                parent,
                os.O_RDONLY | getattr(os, "O_DIRECTORY", 0) | getattr(os, "O_CLOEXEC", 0),
            )
            try:
                os.fsync(directory_descriptor)
            finally:
                os.close(directory_descriptor)
    finally:
        if descriptor >= 0:
            os.close(descriptor)


def create_inventory(args: argparse.Namespace) -> None:
    document = build_document(args)
    content = (json.dumps(document, indent=2, sort_keys=True, ensure_ascii=True) + "\n").encode("utf-8")
    write_new_file(args.output, content)
    parsed = strict_json_bytes(args.output.read_bytes())
    validate_document(
        parsed,
        expected_image_reference=f"{args.image_repository}@{args.image_digest}",
        expected_source_commit=args.source_commit,
        expected_source_ref=args.source_ref,
    )


def validate_inventory(args: argparse.Namespace) -> None:
    document = strict_json_bytes(args.inventory.read_bytes())
    validate_document(
        document,
        expected_image_reference=args.expected_image_reference,
        expected_source_commit=args.expected_source_commit,
        expected_source_ref=args.expected_source_ref,
    )


def parser() -> argparse.ArgumentParser:
    value = argparse.ArgumentParser(description=__doc__)
    commands = value.add_subparsers(dest="command", required=True)
    create = commands.add_parser("create")
    create.add_argument("--output", required=True, type=Path)
    create.add_argument("--image-repository", required=True)
    create.add_argument("--image-digest", required=True)
    create.add_argument("--source-commit", required=True)
    create.add_argument("--source-ref", required=True)
    create.add_argument("--source-created-at-utc", required=True)
    create.add_argument("--release-version", required=True)
    create.add_argument("--sbom", required=True, type=Path)
    create.add_argument("--vulnerability-report", required=True, type=Path)
    create.add_argument("--provenance-bundle", required=True, type=Path)
    create.add_argument("--sbom-bundle", required=True, type=Path)
    create.set_defaults(handler=create_inventory)

    validate = commands.add_parser("validate")
    validate.add_argument("--inventory", required=True, type=Path)
    validate.add_argument("--expected-image-reference", required=True)
    validate.add_argument("--expected-source-commit", required=True)
    validate.add_argument("--expected-source-ref", required=True)
    validate.set_defaults(handler=validate_inventory)
    return value


def main() -> int:
    args = parser().parse_args()
    try:
        args.handler(args)
    except (InventoryError, OSError, UnicodeError, ValueError) as error:
        print(f"CSI probe release inventory failed: {error}", file=sys.stderr)
        return 1
    print("CSI probe release inventory contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
