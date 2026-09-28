#!/usr/bin/env python3
"""Fail-closed preflight for the local native release profile.

This proves only that a canonical manifest is independently pinned and matches a
stable regular-file tree. It never signs, installs, starts services, reads keys,
or claims cryptographic or live production acceptance.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import stat
import sys
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path, PurePosixPath
from typing import Any, Iterable, NoReturn, Sequence

SCHEMA = "coding-agent-local-release/v1"
TREE_SCHEMA = "coding-agent-local-release-tree/v1"
WRITER_SCHEMA = "coding-agent-writer-artifact/v1"
SCHEMA_PATH = Path(__file__).with_name("local-native-release-v1.schema.json")
MAX_MANIFEST_BYTES = 2 * 1024 * 1024
MAX_MEMBERS = 16_384
MAX_MEMBER_BYTES = 4 * 1024 * 1024 * 1024
MAX_TOTAL_BYTES = 8 * 1024 * 1024 * 1024
MAX_WRITER_TOTAL_BYTES = 4 * 1024 * 1024 * 1024
MAX_VALIDITY = timedelta(days=7)
MAX_EVIDENCE_AGE = timedelta(days=7)
SHA256 = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
COMMIT = re.compile(r"^[0-9a-f]{40}$", re.ASCII)
CHANGE_ID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.:/-]{0,127}$", re.ASCII)
NAME = re.compile(r"^[a-z0-9][a-z0-9_.-]{0,63}$", re.ASCII)
VERSION = re.compile(r"^[A-Za-z0-9][A-Za-z0-9+_.:~-]{0,127}$", re.ASCII)
TIMESTAMP = re.compile(r"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$", re.ASCII)
# An explicit registry port belongs to the authority before the first slash,
# never to a mutable image tag. Keep canonical decimal TCP ports and the
# existing tagless, lower-case repository and SHA-256 restrictions.
REGISTRY_HOST = r"[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)*"
REGISTRY_PORT = (
    r"(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|"
    r"655[0-2][0-9]|6553[0-5])"
)
IMAGE_NAME = (
    rf"(?:{REGISTRY_HOST}:{REGISTRY_PORT}/)?"
    r"[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*"
)
IMAGE_REF = re.compile(
    rf"^(?P<name>{IMAGE_NAME})@(?P<digest>sha256:[0-9a-f]{{64}})$", re.ASCII)
MANDATORY_TOOLS = (
    "aspnetcore-runtime", "cosign", "docker-cli", "dotnet-sdk", "git", "python",
    "shellcheck", "sqlcmd", "trivy",
)
MANDATORY_GATES = (
    "azure-verifier-contract", "build", "dotnet-tests", "kubernetes-production-contract",
    "license-audit", "locked-restore", "nuget-restore-boundary",
    "nuget-vulnerability-direct", "nuget-vulnerability-transitive",
    "production-validation-shell", "python-tests", "release-production-gate",
    "release-workflow-shell", "replay-preflight", "repository-text-hygiene",
    "reproducible-build", "sandbox-lifecycle", "sbom", "sdk-identity",
    "sql-integration", "vulnerability-scan",
)

class ContractError(ValueError):
    """The candidate fails the reviewed local release contract."""

@dataclass(frozen=True)
class FileSnapshot:
    device: int
    inode: int
    size: int
    modified_ns: int
    mode: int
    links: int

def fail(message: str) -> NoReturn:
    raise ContractError(message)

def exact_dict(value: Any, keys: Iterable[str], label: str) -> dict[str, Any]:
    if type(value) is not dict:
        fail(f"{label} must be an object.")
    expected, observed = set(keys), set(value)
    if observed != expected:
        fail(f"{label} fields differ: missing={sorted(expected-observed)!r}, unknown={sorted(observed-expected)!r}.")
    return value

def exact_list(value: Any, label: str) -> list[Any]:
    if type(value) is not list:
        fail(f"{label} must be an array.")
    return value

def exact_string(value: Any, label: str) -> str:
    if type(value) is not str:
        fail(f"{label} must be a string.")
    return value

def exact_integer(value: Any, label: str, minimum: int = 0) -> int:
    if type(value) is not int or value < minimum:
        fail(f"{label} must be an integer greater than or equal to {minimum}.")
    return value

def exact_sha256(value: Any, label: str) -> str:
    text = exact_string(value, label)
    if SHA256.fullmatch(text) is None:
        fail(f"{label} must be an exact lowercase SHA-256 value.")
    return text

def parse_timestamp(value: Any, label: str) -> datetime:
    text = exact_string(value, label)
    if TIMESTAMP.fullmatch(text) is None:
        fail(f"{label} must use canonical UTC second precision.")
    try:
        return datetime.strptime(text, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
    except ValueError as error:
        raise ContractError(f"{label} is not a real UTC timestamp.") from error

def parse_cli_timestamp(value: str) -> datetime:
    try:
        return parse_timestamp(value, "--validation-time")
    except ContractError as error:
        raise argparse.ArgumentTypeError(str(error)) from error

def reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            fail(f"Manifest contains duplicate key {key!r}.")
        result[key] = value
    return result

def reject_nonfinite_number(value: str) -> NoReturn:
    fail(f"Manifest contains non-finite JSON number {value!r}.")

def canonical_json(value: Any) -> bytes:
    return (json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")) + "\n").encode("utf-8")

def read_manifest(path: Path, expected_sha256: str) -> tuple[dict[str, Any], str]:
    if not path.is_absolute():
        fail("Manifest path must be absolute.")
    try:
        raw = path.read_bytes()
    except OSError as error:
        raise ContractError(f"Cannot read manifest: {error}.") from error
    if not raw or len(raw) > MAX_MANIFEST_BYTES or raw.startswith(b"\xef\xbb\xbf"):
        fail("Manifest must be non-empty, bounded UTF-8 without BOM.")
    observed_sha256 = hashlib.sha256(raw).hexdigest()
    if observed_sha256 != expected_sha256:
        fail("Manifest digest is not the independently approved digest.")
    try:
        value = json.loads(raw.decode("utf-8", errors="strict"), object_pairs_hook=reject_duplicate_keys, parse_constant=reject_nonfinite_number)
    except ContractError:
        raise
    except (UnicodeError, json.JSONDecodeError) as error:
        raise ContractError("Manifest is not strict UTF-8 JSON.") from error
    if canonical_json(value) != raw:
        fail("Manifest is not in canonical JSON byte form.")
    if type(value) is not dict:
        fail("Manifest root must be an object.")
    return value, observed_sha256

def validate_relative_path(value: Any, label: str) -> str:
    text = exact_string(value, label)
    if not text or len(text.encode("utf-8")) > 4096 or "\\" in text:
        fail(f"{label} is not a bounded canonical POSIX path.")
    path = PurePosixPath(text)
    if not path.parts or path.is_absolute() or any(part in ("", ".", "..") for part in path.parts):
        fail(f"{label} must be a canonical repository-relative POSIX path.")
    if text != path.as_posix() or any("\n" in part or "\r" in part for part in path.parts):
        fail(f"{label} must be a canonical repository-relative POSIX path.")
    return text
def member_tree_sha256(members: Sequence[dict[str, Any]]) -> str:
    digest = hashlib.sha256()
    digest.update(TREE_SCHEMA.encode("ascii") + b"\0")
    for member in members:
        path = member["path"].encode("utf-8")
        digest.update(len(path).to_bytes(4, "big"))
        digest.update(path)
        digest.update(member["size"].to_bytes(8, "big"))
        digest.update(bytes.fromhex(member["sha256"]))
    digest.update(len(members).to_bytes(4, "big"))
    digest.update(sum(member["size"] for member in members).to_bytes(8, "big"))
    return digest.hexdigest()

def writer_artifact_sha256(members: Sequence[dict[str, Any]]) -> str:
    digest = hashlib.sha256()

    def append_bytes(value: bytes) -> None:
        digest.update(len(value).to_bytes(4, "big", signed=True))
        digest.update(value)

    append_bytes(WRITER_SCHEMA.encode("ascii"))
    total_size = 0
    for member in members:
        size = member["size"]
        total_size += size
        if total_size > MAX_WRITER_TOTAL_BYTES:
            fail("Member inventory exceeds the writer artifact identity content bound.")
        append_bytes(member["path"].encode("utf-8"))
        digest.update(size.to_bytes(8, "big", signed=True))
        append_bytes(bytes.fromhex(member["sha256"]))
    digest.update(len(members).to_bytes(4, "big", signed=True))
    digest.update(total_size.to_bytes(8, "big", signed=True))
    return digest.hexdigest()


def validate_manifest_contract(
    manifest: dict[str, Any], *, expected_source_sha: str, expected_change_id: str,
    approved_sequence: int, approved_rollback: str, validation_time: datetime,
) -> tuple[list[dict[str, Any]], str]:
    root = exact_dict(manifest, (
        "schema", "sourceSha", "changeId", "target", "release", "tools",
        "members", "writerTree", "sandbox", "builds", "gates", "rollback",
    ), "manifest")
    if root["schema"] != SCHEMA:
        fail(f"manifest.schema must be {SCHEMA!r}.")
    source_sha = exact_string(root["sourceSha"], "sourceSha")
    if COMMIT.fullmatch(source_sha) is None or source_sha != expected_source_sha:
        fail("sourceSha is not the independently expected source commit.")
    change_id = exact_string(root["changeId"], "changeId")
    if CHANGE_ID.fullmatch(change_id) is None or change_id != expected_change_id:
        fail("changeId is not the independently expected change identity.")

    target = exact_dict(root["target"], ("os", "architecture", "framework", "deploymentMode"), "target")
    expected_target = {"os": "ubuntu-24.04", "architecture": "x86_64", "framework": "net10.0", "deploymentMode": "framework-dependent"}
    if target != expected_target:
        fail(f"target must equal the reviewed local profile {expected_target!r}.")

    release = exact_dict(root["release"], ("sequence", "issuedAt", "expiresAt"), "release")
    sequence = exact_integer(release["sequence"], "release.sequence", 1)
    if sequence != approved_sequence:
        fail("release.sequence is not independently approved.")
    issued_at = parse_timestamp(release["issuedAt"], "release.issuedAt")
    expires_at = parse_timestamp(release["expiresAt"], "release.expiresAt")
    if expires_at <= issued_at or expires_at - issued_at > MAX_VALIDITY:
        fail("Release validity must be positive and no longer than seven days.")
    if validation_time < issued_at or validation_time >= expires_at:
        fail("Release manifest is not valid at the supplied independent validation time.")

    tools = exact_list(root["tools"], "tools")
    tool_names: list[str] = []
    for index, item in enumerate(tools):
        tool = exact_dict(item, ("name", "version", "sha256"), f"tools[{index}]")
        name = exact_string(tool["name"], f"tools[{index}].name")
        version = exact_string(tool["version"], f"tools[{index}].version")
        if NAME.fullmatch(name) is None or VERSION.fullmatch(version) is None:
            fail("Tool name or version is not canonical.")
        exact_sha256(tool["sha256"], f"tools[{index}].sha256")
        tool_names.append(name)
    if tool_names != sorted(tool_names) or len(tool_names) != len(set(tool_names)):
        fail("Tool identities must be uniquely sorted by name.")
    if tuple(tool_names) != MANDATORY_TOOLS:
        fail(f"Tool inventory must equal the reviewed set {MANDATORY_TOOLS!r}.")

    members = exact_list(root["members"], "members")
    if not members or len(members) > MAX_MEMBERS:
        fail("Member inventory must be non-empty and within the member bound.")
    paths: list[str] = []
    total_size = 0
    for index, item in enumerate(members):
        member = exact_dict(item, ("path", "size", "sha256"), f"members[{index}]")
        path = validate_relative_path(member["path"], f"members[{index}].path")
        size = exact_integer(member["size"], f"members[{index}].size")
        if size > MAX_MEMBER_BYTES:
            fail("Member exceeds the per-file size bound.")
        total_size += size
        if total_size > MAX_TOTAL_BYTES:
            fail("Member inventory exceeds the aggregate size bound.")
        exact_sha256(member["sha256"], f"members[{index}].sha256")
        paths.append(path)
    if paths != sorted(paths) or len(paths) != len(set(paths)):
        fail("Member paths must be uniquely bytewise sorted.")

    writer = exact_dict(root["writerTree"], ("schema", "sha256"), "writerTree")
    if writer["schema"] != WRITER_SCHEMA:
        fail(f"writerTree.schema must be {WRITER_SCHEMA!r}.")
    writer_sha = exact_sha256(writer["sha256"], "writerTree.sha256")
    expected_writer_sha = writer_artifact_sha256(members)
    if writer_sha != expected_writer_sha:
        fail("writerTree.sha256 must equal the production writer artifact identity of members.")

    sandbox = exact_dict(root["sandbox"], ("image", "ociDigest", "pullPolicy"), "sandbox")
    image = exact_string(sandbox["image"], "sandbox.image")
    match = IMAGE_REF.fullmatch(image)
    if match is None or sandbox["ociDigest"] != match.group("digest"):
        fail("Sandbox image must be canonical name@sha256 and match ociDigest.")
    if sandbox["pullPolicy"] != "Never":
        fail("sandbox.pullPolicy must be 'Never'.")

    expected_tree = member_tree_sha256(members)
    builds = exact_list(root["builds"], "builds")
    if len(builds) != 2:
        fail("Exactly two independent build records are required.")
    build_ids: list[str] = []
    build_trees: list[str] = []
    for index, item in enumerate(builds):
        build = exact_dict(item, ("id", "sourceSha", "treeSha256", "evidenceSha256"), f"builds[{index}]")
        build_id = exact_string(build["id"], f"builds[{index}].id")
        if build["sourceSha"] != source_sha:
            fail("Every build must bind the expected sourceSha.")
        tree_sha = exact_sha256(build["treeSha256"], f"builds[{index}].treeSha256")
        exact_sha256(build["evidenceSha256"], f"builds[{index}].evidenceSha256")
        build_ids.append(build_id)
        build_trees.append(tree_sha)
    if build_ids != ["primary", "repro"]:
        fail("Build records must be ordered primary then repro.")
    if len(set(build_trees)) != 1 or build_trees[0] != expected_tree:
        fail("Independent build trees must equal each other and the declared member tree.")
    gates = exact_list(root["gates"], "gates")
    gate_names: list[str] = []
    for index, item in enumerate(gates):
        gate = exact_dict(item, ("name", "status", "evidenceSha256", "completedAt"), f"gates[{index}]")
        name = exact_string(gate["name"], f"gates[{index}].name")
        if NAME.fullmatch(name) is None or gate["status"] != "passed":
            fail("Every reviewed gate must have a canonical name and status 'passed'.")
        exact_sha256(gate["evidenceSha256"], f"gates[{index}].evidenceSha256")
        completed = parse_timestamp(gate["completedAt"], f"gates[{index}].completedAt")
        if completed > issued_at or issued_at - completed > MAX_EVIDENCE_AGE:
            fail("Gate evidence must predate issuance by no more than seven days.")
        gate_names.append(name)
    if tuple(gate_names) != MANDATORY_GATES:
        fail(f"Gate inventory must equal the reviewed mandatory set {MANDATORY_GATES!r}.")

    rollback = exact_dict(root["rollback"], ("mode", "targetSequence", "manifestSha256"), "rollback")
    rollback_mode = exact_string(rollback["mode"], "rollback.mode")
    rollback_sequence = exact_integer(rollback["targetSequence"], "rollback.targetSequence")
    rollback_digest = rollback["manifestSha256"]
    if rollback_mode == "clean-stop":
        if rollback_sequence != 0 or rollback_digest is not None:
            fail("clean-stop rollback must use sequence 0 and null manifestSha256.")
        observed_rollback = "clean-stop:0"
    elif rollback_mode == "previous-release":
        digest = exact_sha256(rollback_digest, "rollback.manifestSha256")
        if rollback_sequence < 1 or rollback_sequence >= sequence:
            fail("Previous-release rollback sequence must precede this release.")
        observed_rollback = f"previous-release:{rollback_sequence}:{digest}"
    else:
        fail("rollback.mode is not reviewed.")
    if observed_rollback != approved_rollback:
        fail("Rollback target is not independently approved.")
    return members, expected_tree

def is_reparse_point(status: os.stat_result) -> bool:
    attributes = getattr(status, "st_file_attributes", 0)
    return bool(attributes & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400))

def regular_file_snapshot(status: os.stat_result, label: str) -> FileSnapshot:
    if is_reparse_point(status) or not stat.S_ISREG(status.st_mode):
        fail(f"Artifact member is not a regular non-link file: {label!r}.")
    links = int(getattr(status, "st_nlink", 1))
    if links != 1:
        fail(f"Artifact member must not be hard-linked: {label!r}.")
    return FileSnapshot(int(status.st_dev), int(status.st_ino), int(status.st_size), int(status.st_mtime_ns), int(status.st_mode), links)

def snapshot(path: Path, label: str) -> FileSnapshot:
    try:
        status = path.lstat()
    except OSError as error:
        raise ContractError(f"Cannot inspect {label}: {error}.") from error
    if path.is_symlink():
        fail(f"Artifact member is not a regular non-link file: {label!r}.")
    return regular_file_snapshot(status, label)

def ensure_directory(path: Path, label: str) -> None:
    try:
        status = path.lstat()
    except OSError as error:
        raise ContractError(f"Cannot inspect {label}: {error}.") from error
    if path.is_symlink() or is_reparse_point(status) or not stat.S_ISDIR(status.st_mode):
        fail(f"Artifact path contains a linked or non-directory component: {label!r}.")

def ensure_root_chain(root: Path) -> None:
    if not root.is_absolute():
        fail("Artifact root must be absolute.")
    current = Path(root.anchor)
    ensure_directory(current, str(current))
    for component in root.parts[1:]:
        current /= component
        ensure_directory(current, str(current))

def enumerate_tree(root: Path) -> list[tuple[str, Path]]:
    ensure_root_chain(root)
    pending = [root]
    result: list[tuple[str, Path]] = []
    entries_seen = 0
    while pending:
        directory = pending.pop()
        ensure_directory(directory, str(directory))
        try:
            entries = list(os.scandir(directory))
        except OSError as error:
            raise ContractError(f"Cannot enumerate artifact directory {directory}: {error}.") from error
        for entry in entries:
            entries_seen += 1
            if entries_seen > MAX_MEMBERS * 2:
                fail("Artifact tree exceeds the total entry bound.")
            path = Path(entry.path)
            try:
                status = entry.stat(follow_symlinks=False)
            except OSError as error:
                raise ContractError(f"Cannot inspect artifact entry {path}: {error}.") from error
            if entry.is_symlink() or is_reparse_point(status):
                fail(f"Artifact tree must not contain links or reparse points: {path!s}.")
            if stat.S_ISDIR(status.st_mode):
                pending.append(path)
            elif stat.S_ISREG(status.st_mode):
                relative = path.relative_to(root).as_posix()
                result.append((validate_relative_path(relative, "artifact member path"), path))
            else:
                fail(f"Artifact tree contains a non-regular entry: {path!s}.")
            if len(result) > MAX_MEMBERS:
                fail("Artifact tree exceeds the member bound.")
    result.sort(key=lambda item: item[0])
    return result

def hash_file(path: Path, label: str, expected_size: int) -> tuple[dict[str, Any], FileSnapshot]:
    before = snapshot(path, label)
    if before.size != expected_size:
        fail(f"Artifact member size differs from manifest: {label!r}.")
    flags = os.O_RDONLY
    for flag_name in ("O_BINARY", "O_CLOEXEC", "O_NOFOLLOW"):
        flags |= int(getattr(os, flag_name, 0))
    descriptor = -1
    digest = hashlib.sha256()
    try:
        descriptor = os.open(path, flags)
        opened = regular_file_snapshot(os.fstat(descriptor), label)
        if opened != before:
            fail(f"Artifact member identity drifted while opening: {label!r}.")
        with os.fdopen(descriptor, "rb", closefd=True) as stream:
            descriptor = -1
            while chunk := stream.read(128 * 1024):
                digest.update(chunk)
            after_read = regular_file_snapshot(os.fstat(stream.fileno()), label)
            if after_read != opened:
                fail(f"Artifact member drifted while hashing: {label!r}.")
    except ContractError:
        raise
    except OSError as error:
        raise ContractError(f"Cannot securely hash artifact member {label!r}: {error}.") from error
    finally:
        if descriptor >= 0:
            os.close(descriptor)
    after = snapshot(path, label)
    if after != before:
        fail(f"Artifact member drifted while hashing: {label!r}.")
    return {"path": label, "size": before.size, "sha256": digest.hexdigest()}, after

def validate_artifact_tree(root: Path, members: Sequence[dict[str, Any]]) -> str:
    first = enumerate_tree(root)
    if [relative for relative, _ in first] != [member["path"] for member in members]:
        fail("Artifact tree membership differs from the manifest.")
    hashed = [hash_file(path, relative, member["size"]) for (relative, path), member in zip(first, members, strict=True)]
    observed = [member for member, _ in hashed]
    if observed != list(members):
        fail("Artifact tree bytes differ from the manifest.")
    hashed_snapshots = [(relative, file_snapshot) for (relative, _), (_, file_snapshot) in zip(first, hashed, strict=True)]
    final = enumerate_tree(root)
    if [relative for relative, _ in final] != [relative for relative, _ in first]:
        fail("Artifact tree identity drifted during validation.")
    # Rehash the final paths rather than trusting metadata alone. Some supported
    # filesystems can preserve inode, size and a coarse mtime across a same-length
    # replacement after the first hash.
    final_hashed = [
        hash_file(path, relative, member["size"])
        for (relative, path), member in zip(final, members, strict=True)
    ]
    final_observed = [member for member, _ in final_hashed]
    final_snapshots = [
        (relative, file_snapshot)
        for (relative, _), (_, file_snapshot) in zip(final, final_hashed, strict=True)
    ]
    if final_observed != observed or final_snapshots != hashed_snapshots:
        fail("Artifact tree identity drifted during validation.")
    return member_tree_sha256(observed)
def schema_sha256() -> str:
    try:
        raw = SCHEMA_PATH.read_bytes()
    except OSError as error:
        raise ContractError(f"Cannot read local release schema: {error}.") from error
    if not raw or raw.startswith(b"\xef\xbb\xbf"):
        fail("Local release schema must be non-empty UTF-8 without BOM.")
    try:
        value = json.loads(raw.decode("utf-8", errors="strict"), object_pairs_hook=reject_duplicate_keys, parse_constant=reject_nonfinite_number)
    except (UnicodeError, json.JSONDecodeError) as error:
        raise ContractError("Local release schema is not strict JSON.") from error
    if canonical_json(value) != raw:
        fail("Local release schema is not canonical JSON.")
    return hashlib.sha256(raw).hexdigest()

def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, required=True)
    parser.add_argument("--artifact-root", type=Path, required=True)
    parser.add_argument("--expected-manifest-sha256", required=True)
    parser.add_argument("--expected-source-sha", required=True)
    parser.add_argument("--expected-change-id", required=True)
    parser.add_argument("--approved-sequence", type=int, required=True)
    parser.add_argument("--approved-rollback", required=True)
    parser.add_argument("--validation-time", type=parse_cli_timestamp, required=True)
    return parser

def run(args: argparse.Namespace) -> dict[str, Any]:
    if SHA256.fullmatch(args.expected_manifest_sha256) is None:
        fail("--expected-manifest-sha256 must be lowercase SHA-256.")
    if COMMIT.fullmatch(args.expected_source_sha) is None:
        fail("--expected-source-sha must be a lowercase 40-character commit.")
    if CHANGE_ID.fullmatch(args.expected_change_id) is None:
        fail("--expected-change-id is not canonical.")
    if type(args.approved_sequence) is not int or args.approved_sequence < 1:
        fail("--approved-sequence must be positive.")
    manifest, manifest_sha = read_manifest(args.manifest, args.expected_manifest_sha256)
    members, declared_tree = validate_manifest_contract(
        manifest, expected_source_sha=args.expected_source_sha,
        expected_change_id=args.expected_change_id, approved_sequence=args.approved_sequence,
        approved_rollback=args.approved_rollback, validation_time=args.validation_time,
    )
    observed_tree = validate_artifact_tree(args.artifact_root, members)
    if observed_tree != declared_tree:
        fail("Observed artifact tree identity differs from the manifest contract.")
    return {
        "schema": "coding-agent-local-release-preflight-receipt/v1",
        "status": "contract-preflight-passed",
        "profile": "local-native-v1",
        "manifestSha256": manifest_sha,
        "memberTreeSha256": observed_tree,
        "writerArtifactSchema": WRITER_SCHEMA,
        "writerArtifactSha256": manifest["writerTree"]["sha256"],
        "members": len(members),
        "sourceSha": manifest["sourceSha"],
        "releaseSequence": manifest["release"]["sequence"],
        "schemaSha256": schema_sha256(),
        "cryptographicAcceptance": "pending",
        "liveProductionAcceptance": "pending",
    }

def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        receipt = run(args)
    except ContractError as error:
        print(f"local-native-v1 preflight failed: {error}", file=sys.stderr)
        return 1
    print(json.dumps(receipt, sort_keys=True, separators=(",", ":")))
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
