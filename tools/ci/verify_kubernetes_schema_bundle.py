#!/usr/bin/env python3
"""Verify the repository-vendored Kubernetes JSON schema bundle before kubeconform runs."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import stat
import sys
import uuid
from pathlib import Path
from typing import Any

BUNDLE_SCHEMA = "coding-agent-kubernetes-json-schema-bundle/v1"
EVIDENCE_SCHEMA = "coding-agent-kubernetes-json-schema-bundle-verification/v1"
SOURCE_REPOSITORY = "https://github.com/yannh/kubernetes-json-schema"
SOURCE_COMMIT = "c8f4e61c63bc529749125ac566bccc6986e08d45"
KUBERNETES_VERSION = "1.36.0"
SCHEMA_DIRECTORY = "v1.36.0-standalone-strict"
MANIFEST_SHA256 = "550b7bae217330e93e0398fc9ca452b200d3aa906b69038ac005a55256e0eba2"
README_LENGTH = 1419
README_SHA256 = "b89216e3d08b624ae29206b737525d43a1f37c6704c35e14d800b792f70269d3"
LICENSE_LENGTH = 652
LICENSE_SHA256 = "557176ee78f6a6e9c28ebc0f0037ab9acb887b3b5167e9494195109b05affc14"
SCHEMA_FILES: tuple[tuple[str, int, str], ...] = (
    ("configmap-v1.json", 17083, "e0eaddebd677c08aa092b2da2264d86ac4fc34eed112b9fac2945b3f00c1e9b1"),
    ("deployment-apps-v1.json", 691967, "3725782fb01e3f27d8be2da565e2d653d7b78bf6debe5440804cea993c87b8f9"),
    ("horizontalpodautoscaler-autoscaling-v2.json", 89826, "dae451f66e51f43b9c54255f4ed6684c22afc2e429b587d476bd057f1170e5e6"),
    ("job-batch-v1.json", 709299, "f49fee30367890a492146d63c3c433a7853e9088ebfe9e25cc792ec4b1400f18"),
    ("limitrange-v1.json", 20351, "de9bfabf9ea0bff36b71e5e686d3ecce5246b098061f39a70549f82f8f03acd7"),
    ("namespace-v1.json", 18892, "324fae677b98d1a6d54340db0c334d053e8ffbafceb3f73326e41de2610d5843"),
    ("networkpolicy-networking-v1.json", 47155, "f6324cc464f62228b0418f438d167208e4f86c7e3677ba30f608e79a8b26ba79"),
    ("persistentvolumeclaim-v1.json", 36227, "6136871ac0337f11a48da5231a2807407c7386967e3432f344141b902f6a538c"),
    ("poddisruptionbudget-policy-v1.json", 27302, "92b2b2cf7c193b9d10943e7785ebe6eefce439d9e1e34e5fd9e820155a657137"),
    ("priorityclass-scheduling-v1.json", 17058, "614e8878ac82099cccc0c55e90f487c09ced6057954cb1c5189f6cccc5799451"),
    ("resourcequota-v1.json", 20613, "9546ed313e622ea84a0ab1ec7ef7e683f05acfbfe97beb746f0b5be6407691df"),
    ("service-v1.json", 43682, "8bf019854daed511e7c174896a898173fa65d88ec5937c687a37303d4cc9351b"),
    ("serviceaccount-v1.json", 21064, "8193d6c3561475c6d3d5c44e1faedb1df53905373d904bc17015694326d659cf"),
)
MAX_MANIFEST_BYTES = 16 * 1024
MAX_SCHEMA_BYTES = 1024 * 1024


class ContractError(ValueError):
    """Raised when the vendored schema bundle violates its pinned contract."""


def fail(message: str) -> None:
    raise ContractError(message)


def sha256(payload: bytes) -> str:
    return hashlib.sha256(payload).hexdigest()


def has_reparse_point(path: Path) -> bool:
    metadata = path.lstat()
    attributes = getattr(metadata, "st_file_attributes", 0)
    return path.is_symlink() or bool(attributes & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0))


def require_regular_file(path: Path, context: str) -> None:
    if not path.is_file():
        fail(f"{context} is missing or is not a regular file: {path}")
    if has_reparse_point(path):
        fail(f"{context} must not be a symlink or reparse point: {path}")
    if path.lstat().st_nlink != 1:
        fail(f"{context} must have exactly one hard link: {path}")


def require_physical_directory(path: Path, context: str) -> None:
    if not path.is_dir():
        fail(f"{context} is missing or is not a directory: {path}")
    if has_reparse_point(path):
        fail(f"{context} must not be a symlink or reparse point: {path}")


def read_strict_utf8(path: Path, context: str, maximum_bytes: int) -> tuple[bytes, str]:
    require_regular_file(path, context)
    payload = path.read_bytes()
    if len(payload) > maximum_bytes:
        fail(f"{context} exceeds the {maximum_bytes}-byte limit: {path}")
    if payload.startswith(b"\xef\xbb\xbf"):
        fail(f"{context} must be UTF-8 without BOM: {path}")
    if b"\x00" in payload:
        fail(f"{context} contains a NUL byte: {path}")
    if b"\r" in payload:
        fail(f"{context} must be LF-only: {path}")
    try:
        text = payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        fail(f"{context} is not strict UTF-8: {path}: {error}")
    return payload, text


def reject_duplicate_pairs(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    value: dict[str, Any] = {}
    for name, item in pairs:
        if name in value:
            fail(f"JSON contains duplicate property {name!r}.")
        value[name] = item
    return value


def parse_json(text: str, context: str) -> Any:
    try:
        return json.loads(
            text,
            object_pairs_hook=reject_duplicate_pairs,
            parse_constant=lambda value: fail(f"{context} contains non-finite JSON value {value!r}."),
        )
    except ContractError:
        raise
    except (TypeError, ValueError, json.JSONDecodeError) as error:
        fail(f"{context} is not strict JSON: {error}")


def expected_manifest() -> dict[str, Any]:
    return {
        "schema": BUNDLE_SCHEMA,
        "sourceRepository": SOURCE_REPOSITORY,
        "sourceCommit": SOURCE_COMMIT,
        "kubernetesVersion": KUBERNETES_VERSION,
        "schemaDirectory": SCHEMA_DIRECTORY,
        "strict": True,
        "upstreamLicense": {
            "path": "LICENSE.upstream",
            "length": LICENSE_LENGTH,
            "sha256": LICENSE_SHA256,
        },
        "files": [
            {"path": path, "length": length, "sha256": digest}
            for path, length, digest in SCHEMA_FILES
        ],
    }


def validate_bundle(repository_root: Path) -> dict[str, Any]:
    root = repository_root.resolve(strict=True)
    bundle_root = root / "tools/ci/kubernetes-json-schema"
    if not bundle_root.is_dir() or has_reparse_point(bundle_root):
        fail(f"Kubernetes schema bundle root is missing or unsafe: {bundle_root}")

    expected_root_entries = {"LICENSE.upstream", "README.md", "schema-manifest.json", SCHEMA_DIRECTORY}
    observed_root_entries = {entry.name for entry in bundle_root.iterdir()}
    if observed_root_entries != expected_root_entries:
        fail(
            "Kubernetes schema bundle root entries do not match the reviewed set: "
            f"expected={sorted(expected_root_entries)} observed={sorted(observed_root_entries)}"
        )

    readme_path = bundle_root / "README.md"
    readme_payload, _ = read_strict_utf8(readme_path, "Kubernetes schema bundle README", MAX_MANIFEST_BYTES)
    if len(readme_payload) != README_LENGTH or sha256(readme_payload) != README_SHA256:
        fail("Kubernetes schema bundle README identity does not match the reviewed contract.")

    manifest_path = bundle_root / "schema-manifest.json"
    manifest_payload, manifest_text = read_strict_utf8(
        manifest_path,
        "Kubernetes schema bundle manifest",
        MAX_MANIFEST_BYTES,
    )
    observed_manifest_sha256 = sha256(manifest_payload)
    if observed_manifest_sha256 != MANIFEST_SHA256:
        fail(
            "Kubernetes schema bundle manifest SHA-256 mismatch: "
            f"expected={MANIFEST_SHA256} observed={observed_manifest_sha256}"
        )
    manifest = parse_json(manifest_text, "Kubernetes schema bundle manifest")
    if manifest != expected_manifest():
        fail("Kubernetes schema bundle manifest does not match the reviewed exact contract.")

    license_path = bundle_root / "LICENSE.upstream"
    license_payload, _ = read_strict_utf8(license_path, "upstream schema license", MAX_MANIFEST_BYTES)
    if len(license_payload) != LICENSE_LENGTH or sha256(license_payload) != LICENSE_SHA256:
        fail("Upstream Kubernetes schema license identity does not match the reviewed contract.")

    schema_root = bundle_root / SCHEMA_DIRECTORY
    if not schema_root.is_dir() or has_reparse_point(schema_root):
        fail(f"Kubernetes schema directory is missing or unsafe: {schema_root}")
    expected_names = {path for path, _, _ in SCHEMA_FILES}
    observed_names = {entry.name for entry in schema_root.iterdir()}
    if observed_names != expected_names:
        fail(
            "Kubernetes schema directory entries do not match the reviewed set: "
            f"expected={sorted(expected_names)} observed={sorted(observed_names)}"
        )

    verified_files: list[dict[str, Any]] = []
    total_bytes = 0
    for relative_path, expected_length, expected_sha256 in SCHEMA_FILES:
        schema_path = schema_root / relative_path
        payload, text = read_strict_utf8(schema_path, f"Kubernetes schema {relative_path}", MAX_SCHEMA_BYTES)
        observed_sha256 = sha256(payload)
        if len(payload) != expected_length or observed_sha256 != expected_sha256:
            fail(
                f"Kubernetes schema identity mismatch for {relative_path}: "
                f"expectedLength={expected_length} observedLength={len(payload)} "
                f"expectedSha256={expected_sha256} observedSha256={observed_sha256}"
            )
        schema = parse_json(text, f"Kubernetes schema {relative_path}")
        if not isinstance(schema, dict):
            fail(f"Kubernetes schema {relative_path} must contain a JSON object.")
        if schema.get("$schema") != "http://json-schema.org/schema#":
            fail(f"Kubernetes schema {relative_path} has an unexpected JSON Schema dialect.")
        if schema.get("type") != "object" or schema.get("additionalProperties") is not False:
            fail(f"Kubernetes schema {relative_path} is not a strict top-level object schema.")
        gvks = schema.get("x-kubernetes-group-version-kind")
        if not isinstance(gvks, list) or not gvks:
            fail(f"Kubernetes schema {relative_path} lacks group-version-kind identity.")
        total_bytes += len(payload)
        verified_files.append(
            {"path": relative_path, "length": len(payload), "sha256": observed_sha256}
        )

    return {
        "schema": EVIDENCE_SCHEMA,
        "sourceRepository": SOURCE_REPOSITORY,
        "sourceCommit": SOURCE_COMMIT,
        "kubernetesVersion": KUBERNETES_VERSION,
        "schemaDirectory": SCHEMA_DIRECTORY,
        "manifestSha256": observed_manifest_sha256,
        "schemaCount": len(verified_files),
        "schemaBytes": total_bytes,
        "files": verified_files,
    }


def write_evidence(path: Path, evidence: dict[str, Any]) -> None:
    output = Path(os.path.abspath(os.fspath(path)))
    output.parent.mkdir(parents=True, exist_ok=True)
    require_physical_directory(output.parent, "Kubernetes schema evidence parent")
    try:
        output.lstat()
    except FileNotFoundError:
        pass
    else:
        require_regular_file(output, "Kubernetes schema evidence output")
    temporary = output.with_name(f".{output.name}.{uuid.uuid4().hex}.tmp")
    payload = (json.dumps(evidence, ensure_ascii=False, indent=2, separators=(",", ": ")) + "\n").encode("utf-8")
    try:
        with temporary.open("xb") as stream:
            stream.write(payload)
            stream.flush()
            os.fsync(stream.fileno())
        require_regular_file(temporary, "temporary Kubernetes schema evidence output")
        require_physical_directory(output.parent, "Kubernetes schema evidence parent")
        os.replace(temporary, output)
        require_regular_file(output, "Kubernetes schema evidence output")
        if output.read_bytes() != payload:
            fail("Kubernetes schema evidence changed during atomic publication.")
    finally:
        try:
            temporary.unlink()
        except FileNotFoundError:
            pass


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repository-root", default=".")
    parser.add_argument("--evidence-output")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)
    try:
        evidence = validate_bundle(Path(args.repository_root))
        if args.evidence_output:
            write_evidence(Path(args.evidence_output), evidence)
    except (ContractError, OSError) as error:
        print(f"Kubernetes schema bundle verification failed: {error}", file=sys.stderr)
        return 1
    print(
        "Kubernetes schema bundle verification passed: "
        f"{evidence['schemaCount']} schemas, {evidence['schemaBytes']} bytes, "
        f"manifest sha256:{evidence['manifestSha256']}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
