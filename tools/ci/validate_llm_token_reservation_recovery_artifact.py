#!/usr/bin/env python3
"""Fail-closed validation for the isolated LLM token reservation recovery artifact."""

from __future__ import annotations

import argparse
import base64
import binascii
import hashlib
import json
import os
import stat
import sys
from pathlib import Path
from typing import Any

SCHEMA = "coding-agent-llm-token-reservation-recovery-artifact-validation/v1"
ENTRYPOINT = "CodingAgent.LlmTokenReservationRecovery"
EXPECTED_TARGET = ".NETCoreApp,Version=v10.0"
MAX_FILES = 64
MAX_TOTAL_BYTES = 64 * 1024 * 1024
MAX_HELP_BYTES = 64 * 1024
MAX_DEPS_BYTES = 4 * 1024 * 1024
MAX_DEPENDENCY_DIAGNOSTIC_BYTES = 32 * 1024

REVIEWED_FILES = frozenset(
    {
        "CodingAgent.LlmTokenReservationRecovery.deps.json",
        "CodingAgent.LlmTokenReservationRecovery.dll",
        "CodingAgent.LlmTokenReservationRecovery.pdb",
        "CodingAgent.LlmTokenReservationRecovery.runtimeconfig.json",
        "Microsoft.Bcl.Cryptography.dll",
        "Microsoft.Data.SqlClient.Extensions.Abstractions.dll",
        "Microsoft.Data.SqlClient.Internal.Logging.dll",
        "Microsoft.Data.SqlClient.dll",
        "Microsoft.Extensions.Caching.Abstractions.dll",
        "Microsoft.Extensions.Caching.Memory.dll",
        "Microsoft.Extensions.DependencyInjection.Abstractions.dll",
        "Microsoft.Extensions.Logging.Abstractions.dll",
        "Microsoft.Extensions.Options.dll",
        "Microsoft.Extensions.Primitives.dll",
        "Microsoft.IdentityModel.Abstractions.dll",
        "Microsoft.IdentityModel.JsonWebTokens.dll",
        "Microsoft.IdentityModel.Logging.dll",
        "Microsoft.IdentityModel.Protocols.OpenIdConnect.dll",
        "Microsoft.IdentityModel.Protocols.dll",
        "Microsoft.IdentityModel.Tokens.dll",
        "Microsoft.SqlServer.Server.dll",
        "System.Configuration.ConfigurationManager.dll",
        "System.Diagnostics.EventLog.dll",
        "System.IdentityModel.Tokens.Jwt.dll",
        "System.Security.Cryptography.Pkcs.dll",
        "System.Security.Cryptography.ProtectedData.dll",
        "cs/Microsoft.Data.SqlClient.resources.dll",
        "de/Microsoft.Data.SqlClient.resources.dll",
        "es/Microsoft.Data.SqlClient.resources.dll",
        "fr/Microsoft.Data.SqlClient.resources.dll",
        "it/Microsoft.Data.SqlClient.resources.dll",
        "ja/Microsoft.Data.SqlClient.resources.dll",
        "ko/Microsoft.Data.SqlClient.resources.dll",
        "pl/Microsoft.Data.SqlClient.resources.dll",
        "pt-BR/Microsoft.Data.SqlClient.resources.dll",
        "published-help.txt",
        "ru/Microsoft.Data.SqlClient.resources.dll",
        "runtimes/unix/lib/net9.0/Microsoft.Data.SqlClient.dll",
        "runtimes/win-arm64/native/Microsoft.Data.SqlClient.SNI.dll",
        "runtimes/win-x64/native/Microsoft.Data.SqlClient.SNI.dll",
        "runtimes/win-x86/native/Microsoft.Data.SqlClient.SNI.dll",
        "runtimes/win/lib/net9.0/Microsoft.Data.SqlClient.dll",
        "runtimes/win/lib/net9.0/System.Diagnostics.EventLog.Messages.dll",
        "runtimes/win/lib/net9.0/System.Diagnostics.EventLog.dll",
        "runtimes/win/lib/net9.0/System.Security.Cryptography.Pkcs.dll",
        "tr/Microsoft.Data.SqlClient.resources.dll",
        "zh-Hans/Microsoft.Data.SqlClient.resources.dll",
        "zh-Hant/Microsoft.Data.SqlClient.resources.dll",
    }
)
REVIEWED_DIRECTORIES = frozenset(
    parent.as_posix()
    for relative in REVIEWED_FILES
    for parent in Path(relative).parents
    if parent != Path(".")
)
EXPECTED_FIRST_PARTY_FILES = frozenset(
    relative for relative in REVIEWED_FILES if Path(relative).name.startswith("CodingAgent.")
)
EXPECTED_LIBRARY_TYPES = {
    "CodingAgent.LlmTokenReservationRecovery/1.0.0": "project",
    "Microsoft.Bcl.Cryptography/9.0.13": "package",
    "Microsoft.Data.SqlClient.Extensions.Abstractions/7.0.2": "package",
    "Microsoft.Data.SqlClient.Internal.Logging/7.0.2": "package",
    "Microsoft.Data.SqlClient.SNI.runtime/6.0.2": "package",
    "Microsoft.Data.SqlClient/7.0.2": "package",
    "Microsoft.Extensions.Caching.Abstractions/9.0.13": "package",
    "Microsoft.Extensions.Caching.Memory/9.0.13": "package",
    "Microsoft.Extensions.DependencyInjection.Abstractions/10.0.0": "package",
    "Microsoft.Extensions.Logging.Abstractions/10.0.0": "package",
    "Microsoft.Extensions.Options/9.0.13": "package",
    "Microsoft.Extensions.Primitives/9.0.13": "package",
    "Microsoft.IdentityModel.Abstractions/8.16.0": "package",
    "Microsoft.IdentityModel.JsonWebTokens/8.16.0": "package",
    "Microsoft.IdentityModel.Logging/8.16.0": "package",
    "Microsoft.IdentityModel.Protocols.OpenIdConnect/8.16.0": "package",
    "Microsoft.IdentityModel.Protocols/8.16.0": "package",
    "Microsoft.IdentityModel.Tokens/8.16.0": "package",
    "Microsoft.SqlServer.Server/1.0.0": "package",
    "System.Configuration.ConfigurationManager/9.0.13": "package",
    "System.Diagnostics.EventLog/9.0.13": "package",
    "System.IdentityModel.Tokens.Jwt/8.16.0": "package",
    "System.Security.Cryptography.Pkcs/9.0.13": "package",
    "System.Security.Cryptography.ProtectedData/9.0.13": "package",
}
EXPECTED_DEPS_KEYS = frozenset(
    {"runtimeTarget", "compilationOptions", "targets", "libraries"}
)
# Single reviewed ubuntu-24.04 / SDK 10.0.400 producer graph, not host autodetection.
# See docs/RECOVERY_DEPENDENCY_PRODUCER_CONTRACT.md; Windows/mixed graphs fail closed.
EXPECTED_TARGET_GRAPH_SHA256 = "4b921a41153ea123e728d1bbcde3dae3fa306cec0d2b1e82bc1160df5fd780b1"
EXPECTED_LIBRARY_METADATA_SHA256 = "4c3705b72c1941c85959d180fe893532f07499cf7f10b468210b3994c3d638b4"
ROOT_LIBRARY_IDENTITY = f"{ENTRYPOINT}/1.0.0"
BANNED_DEPENDENCY_PREFIXES = (
    "Azure.AI.OpenAI",
    "CodingAgent.Api",
    "CodingAgent.Application",
    "CodingAgent.EventArchive",
    "CodingAgent.EventRetention",
    "CodingAgent.Infrastructure",
    "CodingAgent.Worker",
    "Microsoft.AspNetCore",
    "Microsoft.SemanticKernel",
    "OpenAI",
    "OpenTelemetry",
)
REQUIRED_HELP_PHRASES = (
    "Production LLM token reservation recovery (dry-run by default)",
    "--approval-envelope <absolute-canonical-json-path>",
    "--approval-envelope-sha256 <lowercase-sha256>",
    "--publisher-attestation <absolute-canonical-json-path>",
    "--apply --evidence <absolute-new-json-path>",
    "Apply requires a canonical github-protected-workflow/v1 publisher attestation.",
    "A local/v1 publisher is never authorized for apply.",
    "Without --apply, no connection string is read and no database command is created.",
    "Apply uses only CODING_AGENT_LLM_TOKEN_RESERVATION_RECOVERY_CONNECTION_STRING.",
    "Apply publishes evidence only to a new path after the database result is validated.",
    "Exit codes: 0 success, 2 usage, 3 source, 4 conflict, 5 policy, 6 database, 7 publication.",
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
            lowered_parts = tuple(part.lower() for part in Path(relative).parts)
            if metadata_has_reparse_point(candidate, metadata):
                fail(
                    "Artifact contains a symlinked or Windows reparse-point/junction "
                    f"directory: {relative}."
                )
            if not stat.S_ISDIR(metadata.st_mode):
                fail(f"Artifact contains a non-directory path in its directory tree: {relative}.")
            if "app_data" in lowered_parts:
                fail(f"Artifact contains forbidden App_Data content: {relative}.")
            if any("staticwebassets" in part for part in lowered_parts):
                fail(f"Artifact contains forbidden static web assets: {relative}.")
            if relative not in REVIEWED_DIRECTORIES:
                fail(f"Artifact contains an unreviewed directory: {relative}.")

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
    observed = {path.relative_to(root).as_posix() for path in files}
    for relative in sorted(observed):
        path = Path(relative)
        lowered_parts = tuple(part.lower() for part in path.parts)
        lowered_name = path.name.lower()

        if path.suffix.lower() == ".exe" or path.name == ENTRYPOINT:
            fail(f"Artifact contains a forbidden executable/apphost: {relative}.")
        if lowered_name.startswith("appsettings") or "app_data" in lowered_parts:
            fail(f"Artifact contains forbidden runtime configuration or App_Data: {relative}.")
        if "staticwebassets" in lowered_name or any(
            "staticwebassets" in part for part in lowered_parts
        ):
            fail(f"Artifact contains forbidden static web assets: {relative}.")
        if lowered_name.endswith(".deps.json") and path.name != f"{ENTRYPOINT}.deps.json":
            fail(f"Artifact contains a sibling dependency manifest: {relative}.")
        if (
            lowered_name.endswith(".runtimeconfig.json")
            and path.name != f"{ENTRYPOINT}.runtimeconfig.json"
        ):
            fail(f"Artifact contains a sibling runtime configuration: {relative}.")
        if path.name.startswith("CodingAgent.") and relative not in EXPECTED_FIRST_PARTY_FILES:
            fail(f"Artifact contains an unexpected first-party file: {relative}.")
        if relative not in REVIEWED_FILES:
            fail(f"Artifact contains an unreviewed file: {relative}.")

    missing = sorted(REVIEWED_FILES.difference(observed))
    unexpected = sorted(observed.difference(REVIEWED_FILES))
    if missing or unexpected:
        fail(
            "Artifact reviewed file closure drifted: "
            f"missing={missing}, unexpected={unexpected}."
        )
    return sorted(EXPECTED_FIRST_PARTY_FILES)


def read_strict_utf8(
    path: Path,
    *,
    label: str,
    maximum_bytes: int,
    require_lf_only: bool,
    require_final_lf: bool,
    expected_identity: tuple[int, int, int, int] | None = None,
) -> tuple[bytes, str]:
    payload = read_stable_bytes(
        path,
        label=label,
        maximum_bytes=maximum_bytes,
        expected_identity=expected_identity,
    )
    if payload.startswith(b"\xef\xbb\xbf"):
        fail(f"{label} must be strict UTF-8 without BOM.")
    if b"\x00" in payload:
        fail(f"{label} contains a forbidden NUL byte.")
    if require_lf_only and b"\r" in payload:
        fail(f"{label} must use LF-only line endings.")
    try:
        text = payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise ValidationError(f"{label} is not strict UTF-8.") from error
    if require_final_lf and not payload.endswith(b"\n"):
        fail(f"{label} must end with LF.")
    return payload, text


def validate_help(
    path: Path, expected_identity: tuple[int, int, int, int] | None = None
) -> str:
    payload, text = read_strict_utf8(
        path,
        label="Published recovery help",
        maximum_bytes=MAX_HELP_BYTES,
        require_lf_only=True,
        require_final_lf=True,
        expected_identity=expected_identity,
    )
    for phrase in REQUIRED_HELP_PHRASES:
        if phrase not in text:
            fail(f"Published recovery help is missing a required contract phrase: {phrase}")
    return hashlib.sha256(payload).hexdigest()


def validate_runtime_config(
    path: Path, expected_identity: tuple[int, int, int, int] | None = None
) -> str:
    payload, text = read_strict_utf8(
        path,
        label="Recovery runtime configuration",
        maximum_bytes=64 * 1024,
        require_lf_only=False,
        require_final_lf=False,
        expected_identity=expected_identity,
    )
    document = strict_json_loads(text, "Recovery runtime configuration")
    if not isinstance(document, dict) or set(document) != {"runtimeOptions"}:
        fail("Recovery runtime configuration top-level contract drifted.")
    runtime_options = document["runtimeOptions"]
    expected_runtime_option_keys = {"tfm", "framework", "configProperties"}
    if not isinstance(runtime_options, dict) or set(runtime_options) != expected_runtime_option_keys:
        fail(
            "Recovery runtime configuration runtimeOptions contract drifted; "
            "additionalProbingPaths, rollForward, startupHooks, and all other additions are forbidden."
        )
    if runtime_options.get("tfm") != "net10.0" or not isinstance(
        runtime_options.get("tfm"), str
    ):
        fail("Recovery runtime configuration TFM must be exactly net10.0.")

    framework = runtime_options.get("framework")
    if not isinstance(framework, dict) or set(framework) != {"name", "version"}:
        fail("Recovery runtime configuration framework contract drifted.")
    if framework.get("name") != "Microsoft.NETCore.App" or framework.get("version") != "10.0.0":
        fail(
            "Recovery runtime configuration framework must be exactly "
            "Microsoft.NETCore.App/10.0.0."
        )
    if not isinstance(framework.get("name"), str) or not isinstance(
        framework.get("version"), str
    ):
        fail("Recovery runtime configuration framework name/version types drifted.")

    expected_config_properties = {
        "System.Globalization.Invariant",
        "System.Reflection.Metadata.MetadataUpdater.IsSupported",
        "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization",
    }
    config_properties = runtime_options.get("configProperties")
    if not isinstance(config_properties, dict) or set(config_properties) != expected_config_properties:
        fail("Recovery runtime configuration configProperties contract drifted.")
    for property_name in sorted(expected_config_properties):
        if type(config_properties[property_name]) is not bool or config_properties[property_name] is not False:
            fail(
                "Recovery runtime configuration property must be the boolean false: "
                f"{property_name}."
            )
    return hashlib.sha256(payload).hexdigest()


def validate_asset_path(value: Any, label: str) -> None:
    if not isinstance(value, str) or not value:
        fail(f"{label} must be a non-empty relative path string.")
    if "\x00" in value:
        fail(f"{label} contains a forbidden NUL byte.")
    if "\\" in value:
        fail(f"{label} must use forward slashes only.")
    if value.startswith("/") or (
        len(value) >= 2 and value[0].isalpha() and value[1] == ":"
    ):
        fail(f"{label} must not be absolute.")
    parts = value.split("/")
    if any(part in {"", ".", ".."} for part in parts):
        fail(f"{label} contains an empty, dot, or dot-dot path segment.")


def split_library_identity(identity: Any) -> tuple[str, str]:
    if not isinstance(identity, str) or "/" not in identity:
        fail("Recovery dependency manifest contains an invalid library identity.")
    name, version = identity.rsplit("/", maxsplit=1)
    if not name or not version:
        fail("Recovery dependency manifest contains an empty library name or version.")
    return name, version


def is_banned_dependency(name: str) -> bool:
    return any(
        name == prefix or name.startswith(prefix + ".")
        for prefix in BANNED_DEPENDENCY_PREFIXES
    )


def canonical_json_sha256(value: Any) -> str:
    payload = json.dumps(
        value, ensure_ascii=False, separators=(",", ":"), sort_keys=True
    ).encode("utf-8")
    return hashlib.sha256(payload).hexdigest()


def _dependency_graph_drift_diagnostic(
    target_graph: dict[str, Any], observed_graph_sha256: str
) -> str:
    """Fingerprint rejected input after closure, shape and file mapping checks.

    Emit only reviewed labels and digests, never input metadata values, unknown
    member names or raw asset paths. This helper cannot authorize a new graph.
    """
    summary = {
        "schema": "coding-agent-recovery-dependency-drift/v1",
        "expectedGraphSha256": EXPECTED_TARGET_GRAPH_SHA256,
        "observedGraphSha256": observed_graph_sha256,
        "detail": "summary",
    }
    libraries: list[dict[str, str]] = []
    asset_metadata_by_output: dict[str, dict[str, Any]] = {}
    for identity in sorted(EXPECTED_LIBRARY_TYPES):
        node = target_graph[identity]
        libraries.append({"identity": identity, "sha256": canonical_json_sha256(node)})
        for member in ("runtime", "resources", "runtimeTargets"):
            for asset_path, metadata in node.get(member, {}).items():
                asset_metadata_by_output[published_asset_path(member, asset_path)] = metadata

    assets: list[dict[str, Any]] = []
    for output_path in sorted(path for path in REVIEWED_FILES if path.endswith(".dll")):
        metadata = asset_metadata_by_output[output_path]
        assets.append({
            "publishedPath": output_path,
            "sha256": canonical_json_sha256(metadata),
            "fields": {
                field: canonical_json_sha256(metadata[field])
                for field in ("assemblyVersion", "fileVersion", "locale", "rid", "assetType")
                if field in metadata
            },
        })
    detailed = dict(summary, detail="assets", libraries=libraries, assets=assets)
    payload = json.dumps(detailed, separators=(",", ":"), sort_keys=True)
    if len(payload.encode("utf-8")) > MAX_DEPENDENCY_DIAGNOSTIC_BYTES:
        return json.dumps(summary, separators=(",", ":"), sort_keys=True)
    return payload


def validate_package_sha512(value: Any, identity: str) -> None:
    if not isinstance(value, str) or not value.startswith("sha512-"):
        fail(f"Recovery dependency package hash metadata drifted: {identity}.")
    encoded = value.removeprefix("sha512-")
    try:
        decoded = base64.b64decode(encoded, validate=True)
    except (binascii.Error, ValueError) as error:
        raise ValidationError(
            f"Recovery dependency package hash metadata is not canonical base64: {identity}."
        ) from error
    if len(decoded) != 64 or base64.b64encode(decoded).decode("ascii") != encoded:
        fail(f"Recovery dependency package hash metadata is not a SHA-512 digest: {identity}.")


def published_asset_path(member: str, asset_path: str) -> str:
    if member in {"runtime", "resources"} and asset_path.startswith("lib/"):
        parts = asset_path.split("/")
        if len(parts) < 3 or not parts[1]:
            fail(f"Recovery dependency asset path has no target framework segment: {asset_path}.")
        return "/".join(parts[2:])
    return asset_path


def validate_dependency_manifest(
    path: Path, expected_identity: tuple[int, int, int, int] | None = None
) -> tuple[list[dict[str, str]], list[str], str]:
    dependency_payload, text = read_strict_utf8(
        path,
        label="Recovery dependency manifest",
        maximum_bytes=MAX_DEPS_BYTES,
        require_lf_only=False,
        require_final_lf=False,
        expected_identity=expected_identity,
    )
    payload = strict_json_loads(text, "Recovery dependency manifest")
    if not isinstance(payload, dict):
        fail("Recovery dependency manifest must contain a JSON object.")
    if set(payload) != EXPECTED_DEPS_KEYS:
        fail(
            "Recovery dependency manifest top-level contract drifted: "
            f"expected={sorted(EXPECTED_DEPS_KEYS)}, observed={sorted(payload)}."
        )

    runtime_target = payload.get("runtimeTarget")
    if not isinstance(runtime_target, dict) or set(runtime_target) != {"name", "signature"}:
        fail("Recovery dependency manifest runtimeTarget contract drifted.")
    if runtime_target.get("name") != EXPECTED_TARGET or runtime_target.get("signature") != "":
        fail("Recovery dependency manifest runtime target identity drifted.")
    if payload.get("compilationOptions") != {}:
        fail("Recovery dependency manifest compilation options must remain empty.")

    targets = payload.get("targets")
    if not isinstance(targets, dict) or list(targets) != [EXPECTED_TARGET]:
        fail("Recovery dependency manifest must contain exactly the reviewed target graph.")
    target_graph = targets[EXPECTED_TARGET]
    if not isinstance(target_graph, dict):
        fail("Recovery dependency manifest target graph must be a JSON object.")

    libraries = payload.get("libraries")
    if not isinstance(libraries, dict) or not libraries:
        fail("Recovery dependency manifest has no library graph.")

    for identity in libraries:
        name, _ = split_library_identity(identity)
        if name.startswith("CodingAgent.") and identity not in EXPECTED_LIBRARY_TYPES:
            fail(f"Recovery dependency graph contains forbidden first-party drift: {identity}.")
        if is_banned_dependency(name):
            fail(f"Recovery dependency graph contains a forbidden runtime dependency: {name}.")

    expected_identities = set(EXPECTED_LIBRARY_TYPES)
    observed_identities = set(libraries)
    if observed_identities != expected_identities:
        fail(
            "Recovery dependency library identity/version closure drifted: "
            f"missing={sorted(expected_identities - observed_identities)}, "
            f"unexpected={sorted(observed_identities - expected_identities)}."
        )

    observed_types: dict[str, str] = {}
    for identity, metadata in libraries.items():
        name, _ = split_library_identity(identity)
        if name.startswith("CodingAgent.") and identity not in EXPECTED_LIBRARY_TYPES:
            fail(f"Recovery dependency graph contains forbidden first-party drift: {identity}.")
        if is_banned_dependency(name):
            fail(f"Recovery dependency graph contains a forbidden runtime dependency: {name}.")
        if not isinstance(metadata, dict) or not isinstance(metadata.get("type"), str):
            fail(f"Recovery dependency library metadata/type is invalid: {identity}.")
        observed_types[identity] = metadata["type"]
        expected_metadata_keys = (
            {"type", "serviceable", "sha512"}
            if metadata["type"] == "project"
            else {"type", "serviceable", "sha512", "path", "hashPath"}
        )
        if set(metadata) != expected_metadata_keys:
            fail(f"Recovery dependency library metadata members drifted: {identity}.")
        if metadata["type"] == "project":
            if metadata.get("serviceable") is not False or metadata.get("sha512") != "":
                fail(f"Recovery dependency project metadata drifted: {identity}.")
        else:
            if metadata.get("serviceable") is not True:
                fail(f"Recovery dependency package serviceability drifted: {identity}.")
            validate_package_sha512(metadata.get("sha512"), identity)
            package_path = metadata.get("path")
            hash_path = metadata.get("hashPath")
            validate_asset_path(package_path, f"Dependency package path for {identity}")
            validate_asset_path(hash_path, f"Dependency hash path for {identity}")
            _, version = split_library_identity(identity)
            expected_package_path = f"{name.lower()}/{version.lower()}"
            expected_hash_path = f"{name.lower()}.{version.lower()}.nupkg.sha512"
            if package_path != expected_package_path or hash_path != expected_hash_path:
                fail(f"Recovery dependency package path metadata drifted: {identity}.")

    for identity, expected_type in EXPECTED_LIBRARY_TYPES.items():
        observed_type = observed_types[identity]
        if observed_type != expected_type:
            fail(
                "Recovery dependency library type drifted: "
                f"{identity} expected={expected_type}, observed={observed_type}."
            )

    target_identities = set(target_graph)
    if target_identities != expected_identities:
        fail(
            "Recovery dependency target graph closure drifted: "
            f"missing={sorted(expected_identities - target_identities)}, "
            f"unexpected={sorted(target_identities - expected_identities)}."
        )
    allowed_target_members = {"dependencies", "runtime", "resources", "runtimeTargets"}
    asset_members = {"runtime", "resources", "runtimeTargets"}
    dependency_edges: dict[str, set[str]] = {identity: set() for identity in expected_identities}
    published_assets: dict[str, str] = {}
    for identity, metadata in target_graph.items():
        if not isinstance(metadata, dict):
            fail(f"Recovery dependency target entry must be a JSON object: {identity}.")
        unexpected_members = set(metadata).difference(allowed_target_members)
        if unexpected_members:
            fail(
                "Recovery dependency target entry contains unreviewed members: "
                f"{identity} -> {sorted(unexpected_members)}."
            )
        dependencies = metadata.get("dependencies")
        if dependencies is not None:
            if not isinstance(dependencies, dict):
                fail(f"Recovery dependency target dependencies must be an object: {identity}.")
            for dependency_name, dependency_version in dependencies.items():
                if (
                    not isinstance(dependency_name, str)
                    or not dependency_name
                    or "/" in dependency_name
                    or not isinstance(dependency_version, str)
                    or not dependency_version
                ):
                    fail(f"Recovery dependency edge is invalid: {identity}.")
                if is_banned_dependency(dependency_name):
                    fail(
                        "Recovery dependency graph contains a forbidden dependency edge: "
                        f"{identity} -> {dependency_name}."
                    )
                dependency_identity = f"{dependency_name}/{dependency_version}"
                if dependency_identity not in expected_identities:
                    fail(
                        "Recovery dependency graph contains a dangling or version-drifted edge: "
                        f"{identity} -> {dependency_identity}."
                    )
                dependency_edges[identity].add(dependency_identity)
        for member in asset_members.intersection(metadata):
            assets = metadata[member]
            if not isinstance(assets, dict):
                fail(f"Recovery dependency asset collection must be an object: {identity}/{member}.")
            for asset_path, asset_metadata in assets.items():
                validate_asset_path(
                    asset_path,
                    f"Dependency asset path for {identity}/{member}",
                )
                if not isinstance(asset_metadata, dict):
                    fail(
                        "Recovery dependency asset metadata must be a JSON object: "
                        f"{identity}/{member}/{asset_path}."
                    )
                output_path = published_asset_path(member, asset_path)
                previous = published_assets.setdefault(output_path, f"{identity}/{member}/{asset_path}")
                if previous != f"{identity}/{member}/{asset_path}":
                    fail(f"Recovery dependency assets collide at published path: {output_path}.")

    reachable = {ROOT_LIBRARY_IDENTITY}
    pending = [ROOT_LIBRARY_IDENTITY]
    while pending:
        current = pending.pop()
        for dependency in dependency_edges[current]:
            if dependency not in reachable:
                reachable.add(dependency)
                pending.append(dependency)
    if reachable != expected_identities:
        fail(
            "Recovery dependency graph contains unreachable libraries: "
            f"{sorted(expected_identities - reachable)}."
        )

    expected_dll_files = {relative for relative in REVIEWED_FILES if relative.endswith(".dll")}
    if set(published_assets) != expected_dll_files:
        fail(
            "Recovery dependency asset-to-file mapping drifted: "
            f"missing={sorted(expected_dll_files - set(published_assets))}, "
            f"unexpected={sorted(set(published_assets) - expected_dll_files)}."
        )
    observed_graph_sha256 = canonical_json_sha256(target_graph)
    if observed_graph_sha256 != EXPECTED_TARGET_GRAPH_SHA256:
        fail(
            "Recovery dependency edge, asset, or asset metadata graph drifted from review."
            " diagnostic=" + _dependency_graph_drift_diagnostic(target_graph, observed_graph_sha256)
        )
    if canonical_json_sha256(libraries) != EXPECTED_LIBRARY_METADATA_SHA256:
        fail("Recovery dependency package metadata closure drifted from review.")

    reviewed_libraries = [
        {"identity": identity, "type": EXPECTED_LIBRARY_TYPES[identity]}
        for identity in sorted(EXPECTED_LIBRARY_TYPES)
    ]
    first_party_libraries = sorted(
        identity for identity in EXPECTED_LIBRARY_TYPES if identity.startswith("CodingAgent.")
    )
    return (
        reviewed_libraries,
        first_party_libraries,
        hashlib.sha256(dependency_payload).hexdigest(),
    )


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


def validate_artifact(root: Path, report_path: Path | None = None) -> dict[str, Any]:
    raw_root = absolute_without_resolving(root)
    require_physical_directory(raw_root, "Recovery artifact root")
    root = raw_root.resolve(strict=True)
    require_physical_directory(root, "Recovery artifact root")

    if report_path is None:
        fail("Validation report path is required.")
    raw_report_path = absolute_without_resolving(report_path)
    if raw_report_path.name != "validation-report.json":
        fail("Validation report must be the new validation-report.json file at the artifact root.")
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
    runtime_config_path = root / f"{ENTRYPOINT}.runtimeconfig.json"
    dependency_manifest_path = root / f"{ENTRYPOINT}.deps.json"
    entrypoint_path = root / f"{ENTRYPOINT}.dll"

    help_sha256 = validate_help(help_path, identities[help_path])
    runtime_config_sha256 = validate_runtime_config(
        runtime_config_path, identities[runtime_config_path]
    )
    libraries, first_party_libraries, dependency_manifest_sha256 = (
        validate_dependency_manifest(
            dependency_manifest_path, identities[dependency_manifest_path]
        )
    )
    entrypoint_sha256 = sha256_file(entrypoint_path, identities[entrypoint_path])
    require_unchanged_enumerated_tree(
        root, report_path, files, total_bytes, identities
    )

    return {
        "schema": SCHEMA,
        "validationPassed": True,
        "artifact": {
            "entrypoint": f"{ENTRYPOINT}.dll",
            "entrypointSha256": entrypoint_sha256,
            "dependencyManifest": f"{ENTRYPOINT}.deps.json",
            "dependencyManifestSha256": dependency_manifest_sha256,
            "runtimeConfig": f"{ENTRYPOINT}.runtimeconfig.json",
            "runtimeConfigSha256": runtime_config_sha256,
            "help": "published-help.txt",
            "helpSha256": help_sha256,
            "fileCount": len(files),
            "totalBytes": total_bytes,
            "libraryCount": len(libraries),
            "firstPartyFiles": first_party_files,
            "firstPartyLibraries": first_party_libraries,
            "libraries": libraries,
            "reviewedFiles": sorted(REVIEWED_FILES),
        },
    }


def write_report(path: Path, report: dict[str, Any]) -> None:
    path = absolute_without_resolving(path)
    if path.name != "validation-report.json":
        fail("Validation report output name must be validation-report.json.")
    require_physical_directory(path.parent, "Validation report parent")

    payload = (json.dumps(report, indent=2, sort_keys=True) + "\n").encode("utf-8")
    try:
        descriptor = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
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
            "LLM token reservation recovery artifact isolation passed: "
            f"{artifact['fileCount']} files, {artifact['libraryCount']} libraries, "
            f"entrypoint sha256={artifact['entrypointSha256']}."
        )
        return 0
    except (OSError, ValidationError) as error:
        print(
            f"LLM token reservation recovery artifact isolation failed: {error}",
            file=sys.stderr,
        )
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
