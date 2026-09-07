#!/usr/bin/env python3
"""Fail-closed restore provenance contract for first-party .NET builds."""

from __future__ import annotations

import argparse
import json
import re
import shlex
import stat
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path

NUGET_CONFIG = Path("NuGet.Config")
SOLUTION = Path("CodingAgent.slnx")
DIRECTORY_BUILD_PROPS = Path("Directory.Build.props")
FIRST_PARTY_MSBUILD_ROOTS = (Path("src"), Path("tests"), Path("tools"))
FIRST_PARTY_MSBUILD_SUFFIXES = frozenset({".csproj", ".props", ".targets"})
WARNING_AUTHORITY_PROPERTIES = ("TreatWarningsAsErrors", "MSBuildTreatWarningsAsErrors")
LOCK_AUTHORITY_PROPERTIES = ("RestorePackagesWithLockFile", "RestoreLockedMode")
LOCK_COMMAND_PROPERTY_NAMES = frozenset(name.casefold() for name in LOCK_AUTHORITY_PROPERTIES)
PACKAGE_VERSION_LITERAL_PATTERN = re.compile(
    r"(?:0|[1-9][0-9]*)(?:[.](?:0|[1-9][0-9]*)){1,3}"
)
FORBIDDEN_PACKAGE_DECLARATION_ELEMENTS = (
    "PackageVersion",
    "GlobalPackageReference",
    "PackageDownload",
    "VersionOverride",
    "ManagePackageVersionsCentrally",
    "CentralPackageTransitivePinningEnabled",
)
FORBIDDEN_PACKAGE_REFERENCE_ATTRIBUTES = frozenset(
    value.casefold() for value in ("Condition", "Update", "Remove", "VersionOverride")
)
WARNING_DOWNGRADE_PROPERTIES = (
    "NoWarn",
    "WarningsNotAsErrors",
    "MSBuildWarningsNotAsErrors",
    "MSBuildWarningsAsMessages",
)
WARNING_COMMAND_PROPERTY_NAMES = frozenset(
    name.casefold()
    for name in (*WARNING_AUTHORITY_PROPERTIES, *WARNING_DOWNGRADE_PROPERTIES)
)
WARNING_DOWNGRADE_SWITCHES = frozenset(
    {
        "--nowarn",
        "-nowarn",
        "/nowarn",
        "--warnnotaserror",
        "-warnnotaserror",
        "/warnnotaserror",
        "--warnasmessage",
        "-warnasmessage",
        "/warnasmessage",
    }
)
DOCKERIGNORE = Path(".dockerignore")
DOCKER_CONTEXT_TRANSIENT_WORKSPACE_EXCLUSION = ".tmp-*"
DOCKER_CONTEXT_NUGET_CACHE_EXCLUSION = ".coding-agent-nuget-*"
PRODUCTION_WORKFLOW = Path(".github/workflows/production-ci.yml")
WORKFLOW_DIRECTORY = Path(".github/workflows")
DOCKERFILES = (Path("Dockerfile"), Path("Dockerfile.sandbox"), Path("Dockerfile.csi-probe"))
EXPECTED_SOURCE_KEY = "nuget.org"
EXPECTED_SOURCE_URL = "https://api.nuget.org/v3/index.json"
EXPECTED_REPOSITORY_CERTIFICATES = (
    "0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d",
    "5a2901d6ada3d18260b9c6dfe2133c95d74b9eef6ae0e5dc334c8454d1477df4",
    "1f4b311d9acc115c8dc8018b5a49e00fce6da8e2855f9f014ca6f34570bc482d",
)
VALIDATOR_COMMAND = "python3 tools/ci/validate_nuget_restore_boundary.py ."
SIGNATURE_VERIFICATION_ENV = "DOTNET_NUGET_SIGNATURE_VERIFICATION"
CERT_REVOCATION_ENV = "NUGET_CERT_REVOCATION_MODE"
GLOBAL_PACKAGES_ENV = "NUGET_PACKAGES"
HTTP_CACHE_ENV = "NUGET_HTTP_CACHE_PATH"
WORKFLOW_FRESH_CACHE_STEP_NAME = "Prepare fresh NuGet restore caches"
WORKFLOW_FRESH_CACHE_STEP = """      - name: Prepare fresh NuGet restore caches
        shell: bash
        run: |
          set -euo pipefail
          cache_root="${NUGET_PACKAGES%/packages}"
          expected_root="${GITHUB_WORKSPACE}/.coding-agent-nuget-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}-${GITHUB_JOB}"
          if [[ "${cache_root}" != "${expected_root}" || "${NUGET_HTTP_CACHE_PATH}" != "${cache_root}/http-cache" ]]; then
            echo "NuGet cache paths do not match the required run/job-isolated root." >&2
            exit 1
          fi
          if [[ -e "${cache_root}" || -L "${cache_root}" ]]; then
            echo "NuGet cache root already exists; refusing ambient cache reuse: ${cache_root}" >&2
            exit 1
          fi
          install -d -m 0700 -- "${cache_root}"
          install -d -m 0700 -- "${NUGET_PACKAGES}" "${NUGET_HTTP_CACHE_PATH}"
          if [[ ! -d "${NUGET_PACKAGES}" || -L "${NUGET_PACKAGES}" || ! -d "${NUGET_HTTP_CACHE_PATH}" || -L "${NUGET_HTTP_CACHE_PATH}" ]]; then
            echo "NuGet cache paths must be private regular directories." >&2
            exit 1
          fi"""
WORKFLOW_FRESH_CACHE_STEP_JOB_DEFAULT = WORKFLOW_FRESH_CACHE_STEP.replace(
    "        shell: bash\n", ""
)
WORKFLOW_HARDENED_BASH_JOB_DEFAULT = """    defaults:
      run:
        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}
"""
WORKFLOW_EMPTY_BASH_STARTUP_ENV = re.compile(r'(?m)^      BASH_ENV: ""$')
WORKFLOW_EMPTY_POSIX_STARTUP_ENV = re.compile(r'(?m)^      ENV: ""$')
WORKFLOW_JOB_SHELL_DECLARATION = re.compile(r"(?m)^        shell:")
DOCKER_FRESH_CACHE_ROOT = "/tmp/coding-agent-nuget"
DOCKER_FRESH_CACHE_RUN_PREFIX = (
    'RUN test ! -e /tmp/coding-agent-nuget \\',
    '    && test ! -L /tmp/coding-agent-nuget \\',
    '    && install -d -m 0700 /tmp/coding-agent-nuget \\',
    '    && install -d -m 0700 "${NUGET_PACKAGES}" "${NUGET_HTTP_CACHE_PATH}" \\',
    '    && test -d "${NUGET_PACKAGES}" \\',
    '    && test ! -L "${NUGET_PACKAGES}" \\',
    '    && test -d "${NUGET_HTTP_CACHE_PATH}" \\',
    '    && test ! -L "${NUGET_HTTP_CACHE_PATH}" \\',
)
WORKFLOW_SIGNATURE_RUNTIME_LINES = (
    '  DOTNET_NUGET_SIGNATURE_VERIFICATION: "true"',
    "  NUGET_CERT_REVOCATION_MODE: online",
)
DOCKER_SIGNATURE_RUNTIME_LINES = (
    'ENV DOTNET_NUGET_SIGNATURE_VERIFICATION=true \\',
    '    NUGET_CERT_REVOCATION_MODE=online \\',
    '    NUGET_PACKAGES=/tmp/coding-agent-nuget/packages \\',
    '    NUGET_HTTP_CACHE_PATH=/tmp/coding-agent-nuget/http-cache',
)
BUILD_PUSH_ACTION_PATTERN = re.compile(
    r"(?mi)^\s*(?:-\s+)?uses:\s*docker/build-push-action@[^\s#]+\s*(?:#.*)?$"
)
DOCKER_BUILD_COMMAND_PATTERN = re.compile(
    r"(?<![A-Za-z0-9_.-])docker\s+(?:buildx\s+)?build(?=\s|\\|$)",
    flags=re.IGNORECASE,
)
FORBIDDEN_WORKFLOW_CONTAINER_BUILD_PATTERNS = (
    (re.compile(r"(?im)(?<![A-Za-z0-9_.-])docker\s+compose\s+build\b"), "docker compose build"),
    (re.compile(r"(?im)(?<![A-Za-z0-9_.-])docker-compose\s+build\b"), "docker-compose build"),
    (re.compile(r"(?im)(?<![A-Za-z0-9_.-])docker\s+buildx\s+bake\b"), "docker buildx bake"),
    (re.compile(r"(?im)(?<![A-Za-z0-9_.-])buildctl\s+build\b"), "buildctl build"),
    (re.compile(r"(?im)(?<![A-Za-z0-9_.-])podman\s+build\b"), "podman build"),
    (re.compile(r"(?im)(?<![A-Za-z0-9_.-])nerdctl\s+build\b"), "nerdctl build"),
    (re.compile(r"(?im)(?<![A-Za-z0-9_.-])buildah\s+bud\b"), "buildah bud"),
)



class NuGetRestoreBoundaryError(ValueError):
    """Raised when restore inputs can escape the repository-owned trust boundary."""


@dataclass(frozen=True)
class ValidationSummary:
    projects: int
    lock_files: int
    direct_package_declarations: int
    dockerfiles: int
    workflows: int
    restore_commands: int
    implicit_restore_disabled_commands: int
    no_cache_container_builds: int
    isolated_cache_contexts: int
    docker_context_transient_exclusions: int
    docker_context_cache_exclusions: int


def _read_regular_text(root: Path, relative: Path) -> str:
    path = root / relative
    try:
        metadata = path.lstat()
    except FileNotFoundError as error:
        raise NuGetRestoreBoundaryError(f"{relative.as_posix()} is required.") from error
    if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISREG(metadata.st_mode):
        raise NuGetRestoreBoundaryError(f"{relative.as_posix()} must be a regular file, not a link.")
    try:
        return path.read_text(encoding="utf-8")
    except UnicodeError as error:
        raise NuGetRestoreBoundaryError(f"{relative.as_posix()} must be strict UTF-8.") from error


def _parse_xml(root: Path, relative: Path) -> ET.Element:
    source = _read_regular_text(root, relative)
    if "<!DOCTYPE" in source.upper() or "<!ENTITY" in source.upper():
        raise NuGetRestoreBoundaryError(f"{relative.as_posix()} must not declare DTDs or entities.")
    try:
        return ET.fromstring(source)
    except ET.ParseError as error:
        raise NuGetRestoreBoundaryError(f"{relative.as_posix()} is not valid XML: {error}.") from error


def _children(element: ET.Element, name: str) -> list[ET.Element]:
    return [child for child in element if child.tag == name]


def _xml_local_name(element: ET.Element) -> str:
    tag = element.tag
    if not isinstance(tag, str):
        return ""
    return tag.rsplit("}", 1)[-1]


def _case_insensitive_elements(element: ET.Element, name: str) -> list[ET.Element]:
    expected = name.casefold()
    return [
        candidate
        for candidate in element.iter()
        if _xml_local_name(candidate).casefold() == expected
    ]


def _case_insensitive_children(element: ET.Element, name: str) -> list[ET.Element]:
    expected = name.casefold()
    return [
        child
        for child in element
        if _xml_local_name(child).casefold() == expected
    ]


def _require_single_section(configuration: ET.Element, name: str) -> ET.Element:
    sections = _children(configuration, name)
    if len(sections) != 1:
        raise NuGetRestoreBoundaryError(f"NuGet.Config must contain exactly one <{name}> section.")
    return sections[0]


def _validate_source_section(configuration: ET.Element, name: str) -> None:
    section = _require_single_section(configuration, name)
    children = list(section)
    if len(children) != 2 or children[0].tag != "clear" or children[1].tag != "add":
        raise NuGetRestoreBoundaryError(
            f"NuGet.Config <{name}> must clear inherited values and declare only nuget.org."
        )
    source = children[1]
    if source.attrib.get("key") != EXPECTED_SOURCE_KEY:
        raise NuGetRestoreBoundaryError(f"NuGet.Config <{name}> source key must be nuget.org.")
    if source.attrib.get("value") != EXPECTED_SOURCE_URL:
        raise NuGetRestoreBoundaryError(
            f"NuGet.Config <{name}> must use the canonical HTTPS nuget.org v3 endpoint."
        )
    unexpected = set(source.attrib) - {"key", "value", "protocolVersion"}
    if unexpected:
        raise NuGetRestoreBoundaryError(
            f"NuGet.Config <{name}> contains unsupported source attributes: {sorted(unexpected)}."
        )
    if name == "packageSources" and source.attrib.get("protocolVersion") != "3":
        raise NuGetRestoreBoundaryError("NuGet.Config nuget.org package source must require protocolVersion=3.")


def _validate_signature_policy(configuration: ET.Element) -> None:
    section = _require_single_section(configuration, "config")
    if section.attrib:
        raise NuGetRestoreBoundaryError("NuGet.Config <config> must not have attributes.")
    children = list(section)
    if len(children) != 2 or children[0].tag != "clear" or children[1].tag != "add":
        raise NuGetRestoreBoundaryError(
            "NuGet.Config <config> must clear inherited settings and require package signatures exactly once."
        )
    if children[0].attrib or list(children[0]):
        raise NuGetRestoreBoundaryError("NuGet.Config <config> clear entry must be empty.")
    if children[1].attrib != {"key": "signatureValidationMode", "value": "require"} or list(children[1]):
        raise NuGetRestoreBoundaryError(
            "NuGet.Config signatureValidationMode must be exactly require with no conditional or duplicate settings."
        )


def _validate_trusted_signers(configuration: ET.Element) -> None:
    section = _require_single_section(configuration, "trustedSigners")
    if section.attrib:
        raise NuGetRestoreBoundaryError("NuGet.Config <trustedSigners> must not have attributes.")
    signers = list(section)
    if len(signers) != 1 or signers[0].tag != "repository":
        raise NuGetRestoreBoundaryError(
            "NuGet.Config must trust exactly one repository signer and no author or additional signer."
        )
    repository = signers[0]
    if repository.attrib != {"name": EXPECTED_SOURCE_KEY, "serviceIndex": EXPECTED_SOURCE_URL}:
        raise NuGetRestoreBoundaryError(
            "NuGet.Config trusted nuget.org repository signer must use the canonical service index and no owners wildcard."
        )
    certificates = list(repository)
    if any(certificate.tag != "certificate" or list(certificate) for certificate in certificates):
        raise NuGetRestoreBoundaryError(
            "NuGet.Config trusted nuget.org repository signer may contain only empty certificate entries."
        )
    expected = {
        (fingerprint, "SHA256", "false")
        for fingerprint in EXPECTED_REPOSITORY_CERTIFICATES
    }
    observed = [
        (
            certificate.attrib.get("fingerprint", ""),
            certificate.attrib.get("hashAlgorithm", ""),
            certificate.attrib.get("allowUntrustedRoot", ""),
        )
        for certificate in certificates
    ]
    if any(set(certificate.attrib) != {"fingerprint", "hashAlgorithm", "allowUntrustedRoot"} for certificate in certificates):
        raise NuGetRestoreBoundaryError(
            "NuGet.Config repository certificates must declare only fingerprint, SHA256, and allowUntrustedRoot=false."
        )
    if len(observed) != len(expected) or len(set(observed)) != len(observed) or set(observed) != expected:
        raise NuGetRestoreBoundaryError(
            "NuGet.Config nuget.org repository certificate set must exactly match the reviewed SHA256 pins with trusted roots."
        )


def _validate_mapping(configuration: ET.Element) -> None:
    section = _require_single_section(configuration, "packageSourceMapping")
    children = list(section)
    if len(children) != 2 or children[0].tag != "clear" or children[1].tag != "packageSource":
        raise NuGetRestoreBoundaryError(
            "NuGet.Config packageSourceMapping must clear inherited mappings and map only nuget.org."
        )
    source = children[1]
    if source.attrib != {"key": EXPECTED_SOURCE_KEY}:
        raise NuGetRestoreBoundaryError("NuGet.Config packageSourceMapping key must be exactly nuget.org.")
    patterns = list(source)
    if len(patterns) != 1 or patterns[0].tag != "package" or patterns[0].attrib != {"pattern": "*"}:
        raise NuGetRestoreBoundaryError(
            "NuGet.Config must map every package ID to the sole trusted nuget.org source."
        )


def _validate_nuget_config(root: Path) -> None:
    configuration = _parse_xml(root, NUGET_CONFIG)
    if configuration.tag != "configuration":
        raise NuGetRestoreBoundaryError("NuGet.Config root element must be <configuration>.")
    _validate_signature_policy(configuration)
    _validate_source_section(configuration, "packageSources")
    _validate_source_section(configuration, "auditSources")
    _validate_mapping(configuration)
    _validate_trusted_signers(configuration)
    forbidden = {"packageSourceCredentials", "fallbackPackageFolders"}
    present = forbidden.intersection(child.tag for child in configuration)
    if present:
        raise NuGetRestoreBoundaryError(
            f"NuGet.Config must not contain repository credentials or fallback folders: {sorted(present)}."
        )


def _require_unconditional_true_property(props: ET.Element, name: str) -> None:
    all_nodes = _case_insensitive_elements(props, name)
    direct_matches = [
        (group, node)
        for group in _case_insensitive_children(props, "PropertyGroup")
        for node in _case_insensitive_children(group, name)
    ]
    valid = (
        len(all_nodes) == 1
        and len(direct_matches) == 1
        and _xml_local_name(direct_matches[0][0]) == "PropertyGroup"
        and _xml_local_name(direct_matches[0][1]) == name
        and not direct_matches[0][0].attrib
        and not direct_matches[0][1].attrib
        and (direct_matches[0][1].text or "").strip().casefold() == "true"
    )
    if not valid:
        raise NuGetRestoreBoundaryError(
            f"Directory.Build.props must set unconditional {name}=true exactly once."
        )


def _first_party_msbuild_files(root: Path) -> list[Path]:
    files: list[Path] = []
    for relative_root in FIRST_PARTY_MSBUILD_ROOTS:
        directory = root / relative_root
        try:
            metadata = directory.lstat()
        except FileNotFoundError as error:
            raise NuGetRestoreBoundaryError(
                f"First-party MSBuild root {relative_root.as_posix()} is required."
            ) from error
        if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISDIR(metadata.st_mode):
            raise NuGetRestoreBoundaryError(
                f"First-party MSBuild root {relative_root.as_posix()} must be a directory, not a link."
            )
        for path in directory.rglob("*"):
            relative = path.relative_to(root)
            if any(part.casefold() in {"bin", "obj"} for part in relative.parts):
                continue
            if path.suffix.casefold() in FIRST_PARTY_MSBUILD_SUFFIXES:
                files.append(relative)
    return sorted(set(files), key=lambda value: value.as_posix().casefold())


def _validate_repository_lock_policy(root: Path, props: ET.Element) -> None:
    for name in LOCK_AUTHORITY_PROPERTIES:
        _require_unconditional_true_property(props, name)

    for relative in _first_party_msbuild_files(root):
        project = _parse_xml(root, relative)
        for name in LOCK_AUTHORITY_PROPERTIES:
            if _case_insensitive_elements(project, name):
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()} must not override repository lock authority through {name}."
                )


def _validate_repository_warning_policy(root: Path, props: ET.Element) -> None:
    for name in WARNING_AUTHORITY_PROPERTIES:
        _require_unconditional_true_property(props, name)

    for name in WARNING_DOWNGRADE_PROPERTIES:
        if _case_insensitive_elements(props, name):
            raise NuGetRestoreBoundaryError(
                f"Directory.Build.props must not downgrade repository warnings through {name}."
            )

    for relative in _first_party_msbuild_files(root):
        project = _parse_xml(root, relative)
        for name in (*WARNING_AUTHORITY_PROPERTIES, *WARNING_DOWNGRADE_PROPERTIES):
            if _case_insensitive_elements(project, name):
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()} must not override repository warning authority through {name}."
                )


def _contains_msbuild_expression(value: str) -> bool:
    return any(token in value for token in ("$(", "@(", "%(", "$["))


def _reject_central_package_management(root: Path) -> None:
    central_files = [
        entry.name
        for entry in root.iterdir()
        if entry.name.casefold() == "directory.packages.props"
    ]
    if central_files:
        raise NuGetRestoreBoundaryError(
            "Directory.Packages.props is forbidden until a locked-restore migration can preserve "
            "all repository lock-file bytes."
        )


def _project_direct_package_declarations(
    root: Path,
    relative: Path,
    project: ET.Element,
) -> dict[str, tuple[str, str]]:
    parent_by_child = {
        child: parent
        for parent in project.iter()
        for child in parent
    }
    references = _case_insensitive_elements(project, "PackageReference")
    declarations: dict[str, tuple[str, str]] = {}
    for reference in references:
        if _xml_local_name(reference) != "PackageReference":
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} package declarations must use canonical PackageReference casing."
            )
        parent = parent_by_child.get(reference)
        if parent is None or _xml_local_name(parent) != "ItemGroup":
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} PackageReference must be a direct child of ItemGroup."
            )

        candidate: ET.Element | None = reference
        while candidate is not None:
            condition_attributes = [
                name for name in candidate.attrib if name.casefold() == "condition"
            ]
            if condition_attributes:
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()} PackageReference declarations must be unconditional."
                )
            candidate = parent_by_child.get(candidate)

        forbidden_attributes = sorted(
            name
            for name in reference.attrib
            if name.casefold() in FORBIDDEN_PACKAGE_REFERENCE_ATTRIBUTES
        )
        if forbidden_attributes:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} PackageReference contains forbidden attributes: "
                f"{forbidden_attributes}."
            )
        if "Include" not in reference.attrib or "Version" not in reference.attrib:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} PackageReference must declare literal Include and Version attributes."
            )
        case_drifted_authority = [
            name
            for name in reference.attrib
            if name.casefold() in {"include", "version"} and name not in {"Include", "Version"}
        ]
        if case_drifted_authority:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} PackageReference must use canonical Include and Version casing."
            )

        package_id = reference.attrib["Include"]
        version = reference.attrib["Version"]
        if (
            not package_id
            or package_id != package_id.strip()
            or _contains_msbuild_expression(package_id)
        ):
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} PackageReference Include must be a non-empty literal package ID."
            )
        if (
            version != version.strip()
            or _contains_msbuild_expression(version)
            or PACKAGE_VERSION_LITERAL_PATTERN.fullmatch(version) is None
        ):
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} PackageReference {package_id} Version must be a stable numeric literal, "
                "not a range, floating version, prerelease, or MSBuild expression."
            )

        forbidden_children = sorted(
            _xml_local_name(child)
            for child in reference
            if _xml_local_name(child).casefold() in {"version", "versionoverride"}
        )
        if forbidden_children:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} PackageReference {package_id} must not declare child version metadata."
            )
        for value in reference.attrib.values():
            if _contains_msbuild_expression(value):
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()} PackageReference {package_id} attributes must not use MSBuild expressions."
                )

        normalized_id = package_id.casefold()
        if normalized_id in declarations:
            prior_id = declarations[normalized_id][0]
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} contains duplicate PackageReference package ID {package_id}; "
                f"already declared as {prior_id}."
            )
        declarations[normalized_id] = (package_id, version)
    return declarations


def _load_lock_file(root: Path, relative: Path) -> dict[str, object]:
    source = _read_regular_text(root, relative)

    def reject_duplicate_keys(pairs: list[tuple[str, object]]) -> dict[str, object]:
        result: dict[str, object] = {}
        folded: set[str] = set()
        for key, value in pairs:
            normalized = key.casefold()
            if normalized in folded:
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()} contains duplicate or case-drifted JSON member {key}."
                )
            folded.add(normalized)
            result[key] = value
        return result

    try:
        document = json.loads(source, object_pairs_hook=reject_duplicate_keys)
    except json.JSONDecodeError as error:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} is not valid JSON: {error}."
        ) from error
    if not isinstance(document, dict):
        raise NuGetRestoreBoundaryError(f"{relative.as_posix()} must contain a JSON object.")
    return document


def _validate_direct_package_lock_parity(
    root: Path,
    project_paths: list[Path],
) -> int:
    _reject_central_package_management(root)
    project_set = set(project_paths)
    scanned_files = set(_first_party_msbuild_files(root)) | {DIRECTORY_BUILD_PROPS}
    for relative in sorted(scanned_files, key=lambda value: value.as_posix().casefold()):
        document = _parse_xml(root, relative)
        for name in FORBIDDEN_PACKAGE_DECLARATION_ELEMENTS:
            if _case_insensitive_elements(document, name):
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()} must not declare hidden or competing NuGet package authority through {name}."
                )
        if relative not in project_set and _case_insensitive_elements(document, "PackageReference"):
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} must not inject PackageReference items outside solution project files."
            )

    total_declarations = 0
    for project_path in project_paths:
        project = _parse_xml(root, project_path)
        declarations = _project_direct_package_declarations(root, project_path, project)
        total_declarations += len(declarations)
        lock_path = project_path.parent / "packages.lock.json"
        lock = _load_lock_file(root, lock_path)
        if set(lock) != {"version", "dependencies"} or lock.get("version") != 1:
            raise NuGetRestoreBoundaryError(
                f"{lock_path.as_posix()} must use canonical lock schema version 1 with only version and dependencies."
            )
        frameworks = lock.get("dependencies")
        if not isinstance(frameworks, dict) or not frameworks:
            raise NuGetRestoreBoundaryError(
                f"{lock_path.as_posix()} dependencies must contain at least one framework object."
            )
        for framework, packages in frameworks.items():
            if not isinstance(framework, str) or not framework or not isinstance(packages, dict):
                raise NuGetRestoreBoundaryError(
                    f"{lock_path.as_posix()} contains malformed framework dependency data."
                )
            lock_direct: dict[str, tuple[str, dict[str, object]]] = {}
            for package_id, metadata in packages.items():
                if not isinstance(package_id, str) or not package_id or not isinstance(metadata, dict):
                    raise NuGetRestoreBoundaryError(
                        f"{lock_path.as_posix()} framework {framework} contains malformed package metadata."
                    )
                package_type = metadata.get("type")
                if package_type == "Direct":
                    normalized_id = package_id.casefold()
                    if normalized_id in lock_direct:
                        raise NuGetRestoreBoundaryError(
                            f"{lock_path.as_posix()} framework {framework} contains duplicate direct package ID {package_id}."
                        )
                    lock_direct[normalized_id] = (package_id, metadata)
            declared_ids = set(declarations)
            locked_ids = set(lock_direct)
            if declared_ids != locked_ids:
                missing = sorted(declarations[value][0] for value in declared_ids - locked_ids)
                extra = sorted(lock_direct[value][0] for value in locked_ids - declared_ids)
                raise NuGetRestoreBoundaryError(
                    f"{project_path.as_posix()} direct package declarations do not match "
                    f"{lock_path.as_posix()} framework {framework}; missing={missing}, extra={extra}."
                )
            for normalized_id, (declared_id, version) in declarations.items():
                locked_id, metadata = lock_direct[normalized_id]
                if locked_id != declared_id:
                    raise NuGetRestoreBoundaryError(
                        f"{lock_path.as_posix()} framework {framework} direct package casing for {locked_id} "
                        f"must match declaration {declared_id}."
                    )
                expected_requested = f"[{version}, )"
                if metadata.get("type") != "Direct":
                    raise NuGetRestoreBoundaryError(
                        f"{lock_path.as_posix()} framework {framework} package {declared_id} must be Direct."
                    )
                if metadata.get("requested") != expected_requested:
                    raise NuGetRestoreBoundaryError(
                        f"{lock_path.as_posix()} framework {framework} package {declared_id} requested range "
                        f"must be {expected_requested}."
                    )
                if metadata.get("resolved") != version:
                    raise NuGetRestoreBoundaryError(
                        f"{lock_path.as_posix()} framework {framework} package {declared_id} resolved version "
                        f"must equal declared literal {version}."
                    )
    return total_declarations


def _validate_lock_files(root: Path) -> tuple[int, int, int]:
    props = _parse_xml(root, DIRECTORY_BUILD_PROPS)

    required_properties = {
        "NuGetAudit": "true",
        "NuGetAuditMode": "all",
        "NuGetAuditLevel": "low",
    }
    for name, expected in required_properties.items():
        nodes = list(props.iter(name))
        values = [node.text.strip().casefold() for node in nodes if node.text]
        if len(nodes) != 1 or nodes[0].attrib or values != [expected]:
            raise NuGetRestoreBoundaryError(
                f"Directory.Build.props must set unconditional {name}={expected} exactly once."
            )

    warning_nodes = list(props.iter("WarningsAsErrors"))
    if len(warning_nodes) != 1 or warning_nodes[0].attrib or not warning_nodes[0].text:
        raise NuGetRestoreBoundaryError(
            "Directory.Build.props must define unconditional NuGet audit WarningsAsErrors exactly once."
        )
    warning_codes = {value.strip().upper() for value in warning_nodes[0].text.split(";") if value.strip()}
    required_warning_codes = {f"NU190{number}" for number in range(6)}
    if not required_warning_codes.issubset(warning_codes):
        raise NuGetRestoreBoundaryError(
            "Directory.Build.props must fail closed on NuGet audit warnings NU1900-NU1905."
        )
    for name in ("NoWarn", "WarningsNotAsErrors"):
        for node in props.iter(name):
            value = (node.text or "").upper()
            if any(code in value for code in required_warning_codes):
                raise NuGetRestoreBoundaryError(
                    f"Directory.Build.props must not suppress NuGet audit warnings through {name}."
                )

    _validate_repository_warning_policy(root, props)
    _validate_repository_lock_policy(root, props)

    solution = _parse_xml(root, SOLUTION)
    project_paths = [Path(node.attrib["Path"]) for node in solution.iter("Project") if "Path" in node.attrib]
    if not project_paths:
        raise NuGetRestoreBoundaryError("CodingAgent.slnx must contain at least one project.")
    missing_projects = [path.as_posix() for path in project_paths if not (root / path).is_file()]
    if missing_projects:
        raise NuGetRestoreBoundaryError(f"Solution project files are missing: {missing_projects}.")
    missing_locks = [
        (path.parent / "packages.lock.json").as_posix()
        for path in project_paths
        if not (root / path.parent / "packages.lock.json").is_file()
    ]
    if missing_locks:
        raise NuGetRestoreBoundaryError(f"Solution projects are missing lock files: {missing_locks}.")
    direct_package_declarations = _validate_direct_package_lock_parity(root, project_paths)
    return len(project_paths), len(project_paths), direct_package_declarations


def _restore_commands(relative: Path, source: str) -> list[tuple[int, str]]:
    return [
        (line_number, command)
        for line_number, verb, command in _dotnet_command_blocks(relative, source)
        if verb == "restore"
    ]


def _validate_restore_command(relative: Path, line_number: int, command: str) -> None:
    tokens = _active_shell_tokens(relative, line_number, command)
    _reject_warning_policy_command_override(relative, line_number, tokens)
    _reject_lock_policy_command_override(relative, line_number, tokens)
    lowered = [token.casefold() for token in tokens]
    if lowered.count("--locked-mode") != 1:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} explicit restore must use exactly one "
            "--locked-mode argv token."
        )

    no_http_cache_tokens = [token for token in lowered if token.startswith("--no-http-cache")]
    if no_http_cache_tokens != ["--no-http-cache"] or re.search(
        r"[\"']--no-http-cache[\"']", command
    ):
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} explicit restore must use exactly one literal "
            "--no-http-cache argv token; missing, assigned, quoted, indirect, or duplicate values are forbidden."
        )

    config_positions = [index for index, token in enumerate(lowered) if token == "--configfile"]
    inline_configs = [token for token in lowered if token.startswith("--configfile=")]
    if (
        len(config_positions) != 1
        or inline_configs
        or config_positions[0] + 1 >= len(tokens)
        or tokens[config_positions[0] + 1] != NUGET_CONFIG.as_posix()
    ):
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} explicit restore must use exactly "
            "--configfile NuGet.Config argv tokens."
        )

    forbidden_flags = {
        "--source",
        "-s",
        "--ignore-failed-sources",
        "--force",
        "--force-evaluate",
        "--packages",
    }
    for token in lowered:
        if token in forbidden_flags or any(token.startswith(flag + "=") for flag in forbidden_flags):
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()}:{line_number} contains forbidden restore override for explicit restore {token}."
            )

        property_prefix = next(
            (prefix for prefix in _PROPERTY_PREFIXES if token.startswith(prefix)),
            None,
        )
        if property_prefix is None:
            continue
        for assignment in token[len(property_prefix):].split(";"):
            name, separator, _ = assignment.partition("=")
            if separator and name.strip() in _EXPLICIT_RESTORE_PROPERTY_NAMES:
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()}:{line_number} contains forbidden restore override for explicit restore {token}."
                )


IMPLICIT_RESTORE_VERBS = ("build", "test", "publish", "pack", "run", "format")
_DOTNET_VERBS = frozenset((*IMPLICIT_RESTORE_VERBS, "restore", "msbuild"))
_DOTNET_EXECUTABLE_PATTERN = re.compile(
    r"""(?ix)
    (?<![-\w])
    (?:
        (?P<quote>['"])
        (?P<quoted_executable>[^'"\r\n]*?(?:[\\/])?dotnet(?:\.exe)?)
        (?P=quote)
        |
        (?P<unquoted_executable>(?:[^\s'";&|]*[\\/])?dotnet(?:\.exe)?)
    )
    (?=\s|\\|$)
    """
)
_INDIRECT_EXECUTABLE_PATTERN = re.compile(
    r"""(?x)
    (?<![^\s;&|])
    (?:
        (?P<indirect_quote>['"])
        (?P<quoted_indirect_executable>
            [^'"\r\n]*(?:[$]|%[A-Za-z_][A-Za-z0-9_]*%)[^'"\r\n]*
        )
        (?P=indirect_quote)
        |
        (?P<backtick_indirect_executable>`[^`\r\n]+`)
        |
        (?P<command_substitution_indirect_executable>[$]\([^()\r\n]+\))
        |
        (?P<unquoted_indirect_executable>
            [^\s'";&|]*(?:[$]|%[A-Za-z_][A-Za-z0-9_]*%)[^\s'";&|]*
        )
    )
    (?=\s|\\|$)
    """
)
_DOTNET_INVOCATION_WRAPPERS = frozenset({"command", "env", "exec", "sudo"})
_CONTINUED_INDIRECT_EXECUTABLE_LAUNCHERS = frozenset(
    {
        "chpst",
        "chroot",
        "chrt",
        "command",
        "doas",
        "dumb-init",
        "env",
        "exec",
        "gosu",
        "ionice",
        "nice",
        "nohup",
        "nsenter",
        "numactl",
        "prlimit",
        "runuser",
        "setpriv",
        "setsid",
        "stdbuf",
        "su-exec",
        "sudo",
        "systemd-run",
        "taskset",
        "time",
        "timeout",
        "tini",
        "unshare",
        "xargs",
    }
)
_CONTINUED_LAUNCHER_NONEXECUTION_SWITCHES = {
    "chrt": frozenset({"-p", "--pid"}),
    "doas": frozenset({"-C"}),
}
_CONTINUED_NESTED_EXECUTION_SUBCOMMANDS = {
    "buildah": frozenset({"run"}),
    "crictl": frozenset({"exec"}),
    "docker": frozenset({"exec", "run"}),
    "kubectl": frozenset({"exec"}),
    "nerdctl": frozenset({"exec", "run"}),
    "oc": frozenset({"exec"}),
    "podman": frozenset({"exec", "run"}),
}
_SHELL_EVALUATOR_EXECUTABLE_PATTERN = re.compile(
    r"""(?ix)
    (?<![-\w])
    (?:
        (?P<shell_quote>['"])
        (?P<quoted_shell_evaluator>
            [^'"\r\n]*?(?:[\\/])?
            (?:bash|cmd|dash|eval|ksh|powershell|pwsh|sh|zsh)(?:\.exe)?
        )
        (?P=shell_quote)
        |
        (?P<unquoted_shell_evaluator>
            (?:[^\s'";&|]*[\\/])?
            (?:bash|cmd|dash|eval|ksh|powershell|pwsh|sh|zsh)(?:\.exe)?
        )
    )
    (?=\s|\\|$)
    """
)
_POSIX_SHELL_EVALUATORS = frozenset({"bash", "dash", "ksh", "sh", "zsh"})
_POWERSHELL_EVALUATORS = frozenset({"powershell", "pwsh"})
_POWERSHELL_COMMAND_SWITCHES = frozenset(
    {"c", "command", "e", "ec", "enc", "encodedcommand"}
)
_EXPLICIT_RESTORE_PROPERTY_NAMES = frozenset(
    {
        "restoresources",
        "restoreadditionalprojectsources",
        "restorefallbackfolders",
        "restoreconfigfile",
        "restorelockedmode",
        "restorepackageswithlockfile",
        "restoreforce",
        "restoreforceevaluate",
        "restoreignorefailedsources",
        "nugetaudit",
        "nugetauditmode",
        "nugetauditlevel",
        "warningsaserrors",
        "warningsnotaserrors",
        "nowarn",
        "restorepackagespath",
    }
)
_OPTION_LINE_PATTERN = re.compile(r"^(?:--?[A-Za-z]|/[A-Za-z])")
_SHELL_OPERATOR_CHARACTERS = frozenset(";&|")
_RESTORE_PROPERTY_NAMES = frozenset({"restore", "restoreforce", "restoreforceevaluate"})
_PROPERTY_PREFIXES = ("--property:", "-property:", "/property:", "-p:", "/p:")
_TARGET_PREFIXES = ("--target:", "-target:", "/target:", "-t:", "/t:")


def _active_shell_segment(
    relative: Path,
    line_number: int,
    command: str,
) -> str:
    quote: str | None = None
    escaped = False
    for index, character in enumerate(command):
        if escaped:
            escaped = False
            continue
        if quote == "'":
            if character == "'":
                quote = None
            continue
        if quote == '"':
            if character == "\\":
                escaped = True
            elif character == '"':
                quote = None
            continue
        if character == "\\":
            escaped = True
        elif character in {"'", '"'}:
            quote = character
        elif character in _SHELL_OPERATOR_CHARACTERS:
            return command[:index]
        elif character == "#" and (index == 0 or command[index - 1].isspace()):
            return command[:index]
    if quote is not None:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains malformed shell quoting."
        )
    return command


def _active_shell_tokens(
    relative: Path,
    line_number: int,
    command: str,
) -> list[str]:
    active_segment = _active_shell_segment(relative, line_number, command)
    try:
        return shlex.split(active_segment, comments=False, posix=True)
    except ValueError as error:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains malformed shell quoting."
        ) from error


def _warning_policy_command_override(tokens: list[str]) -> str | None:
    for token in tokens:
        normalized = token.casefold()
        property_prefix = next(
            (prefix for prefix in _PROPERTY_PREFIXES if normalized.startswith(prefix)),
            None,
        )
        if property_prefix is not None:
            for assignment in normalized[len(property_prefix):].split(";"):
                name, separator, _ = assignment.partition("=")
                if separator and name.strip().casefold() in WARNING_COMMAND_PROPERTY_NAMES:
                    return token

        switch = re.split(r"[:=]", normalized, maxsplit=1)[0]
        if switch in WARNING_DOWNGRADE_SWITCHES:
            return token
    return None


def _reject_warning_policy_command_override(
    relative: Path,
    line_number: int,
    tokens: list[str],
) -> None:
    override = _warning_policy_command_override(tokens)
    if override is not None:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains forbidden command-line warning "
            f"policy override {override}."
        )


def _lock_policy_command_override(tokens: list[str]) -> str | None:
    for token in tokens:
        normalized = token.casefold()
        property_prefix = next(
            (prefix for prefix in _PROPERTY_PREFIXES if normalized.startswith(prefix)),
            None,
        )
        if property_prefix is None:
            continue
        for assignment in normalized[len(property_prefix):].split(";"):
            name, separator, _ = assignment.partition("=")
            if separator and name.strip().casefold() in LOCK_COMMAND_PROPERTY_NAMES:
                return token
    return None


def _reject_lock_policy_command_override(
    relative: Path,
    line_number: int,
    tokens: list[str],
) -> None:
    override = _lock_policy_command_override(tokens)
    if override is not None:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains forbidden command-line lock "
            f"policy override {override}."
        )


def _restore_enabling_token(tokens: list[str]) -> str | None:
    for token in tokens:
        normalized = token.casefold()
        if normalized in {
            "--force",
            "--force-evaluate",
            "--restore",
            "-restore",
            "/restore",
            "-restore:true",
            "/restore:true",
            "-restore:1",
            "/restore:1",
        }:
            return token
        if normalized in {
            "--force=true",
            "--force:true",
            "--force-evaluate=true",
            "--force-evaluate:true",
        }:
            return token

        target_prefix = next((prefix for prefix in _TARGET_PREFIXES if normalized.startswith(prefix)), None)
        if target_prefix is not None:
            targets = re.split(r"[;,]", normalized[len(target_prefix):])
            if any(target.strip() == "restore" for target in targets):
                return token

        property_prefix = next((prefix for prefix in _PROPERTY_PREFIXES if normalized.startswith(prefix)), None)
        if property_prefix is not None:
            assignments = normalized[len(property_prefix):].split(";")
            for assignment in assignments:
                name, separator, value = assignment.partition("=")
                if (
                    separator
                    and name.strip() in _RESTORE_PROPERTY_NAMES
                    and value.strip() in {"true", "1"}
                ):
                    return token
    return None


def _shell_command_start_before_position(line: str, position: int) -> int | None:
    prefix = line[:position]
    quote: str | None = None
    escaped = False
    command_start = 0
    for index, character in enumerate(prefix):
        if escaped:
            escaped = False
            continue
        if quote == "'":
            if character == "'":
                quote = None
            continue
        if quote == '"':
            if character == "\\":
                escaped = True
            elif character == '"':
                quote = None
            continue
        if character == "\\":
            escaped = True
        elif character in {"'", '"'}:
            quote = character
        elif character in _SHELL_OPERATOR_CHARACTERS:
            command_start = index + 1
        elif character == "#" and (index == 0 or prefix[index - 1].isspace()):
            return None
    if quote is not None:
        return None
    return command_start


def _is_dotnet_command_position(
    relative: Path,
    line_number: int,
    line: str,
    executable_start: int,
) -> bool:
    command_start = _shell_command_start_before_position(line, executable_start)
    if command_start is None:
        return False
    command_prefix = line[command_start:executable_start].strip()
    if (
        relative in DOCKERFILES
        and command_prefix.casefold() == "run --network=none"
    ):
        return True
    command_prefix = re.sub(
        r"^-?\s*run:?\s*",
        "",
        command_prefix,
        count=1,
        flags=re.IGNORECASE,
    )
    if not command_prefix:
        return True
    try:
        prefix_tokens = shlex.split(command_prefix, comments=False, posix=True)
    except ValueError:
        return False

    first_command_token = next(
        (
            token
            for token in prefix_tokens
            if re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*=.*", token) is None
        ),
        None,
    )
    if first_command_token is None:
        return bool(prefix_tokens)
    if first_command_token.casefold() in _DOTNET_INVOCATION_WRAPPERS:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains an unsupported dotnet invocation wrapper "
            f"{first_command_token}; invoke dotnet directly so restore policy remains statically verifiable."
        )
    return False


def _continued_dotnet_fragment(lines: list[str], line_index: int, fragment: str) -> str:
    original_fragment = fragment.strip()
    fragments = [original_fragment.rstrip("\\").strip()]
    previous = original_fragment
    next_index = line_index + 1
    while next_index < len(lines):
        candidate = lines[next_index].strip()
        if not candidate or _DOTNET_EXECUTABLE_PATTERN.search(candidate):
            break
        if previous.rstrip().endswith("\\") or _OPTION_LINE_PATTERN.match(candidate):
            fragments.append(candidate.rstrip("\\").strip())
            previous = lines[next_index]
            next_index += 1
            continue
        break
    return " ".join(fragments)


def _reject_noncanonical_restore_capable_dotnet_position(
    relative: Path,
    line_number: int,
    line: str,
    executable_start: int,
    command: str,
) -> None:
    command_start = _shell_command_start_before_position(line, executable_start)
    if command_start is None:
        return
    command_prefix = line[command_start:executable_start].strip()
    try:
        prefix_tokens = shlex.split(command_prefix, comments=False, posix=True)
    except ValueError:
        prefix_tokens = []
    if prefix_tokens and prefix_tokens[-1].casefold() in {"--entrypoint", "--entrypoint="}:
        return
    tokens = _active_shell_tokens(relative, line_number, command)
    if len(tokens) < 2:
        return
    verb_token = tokens[1]
    if verb_token.casefold() not in _DOTNET_VERBS and not any(
        marker in verb_token for marker in ("$", "`", "%")
    ):
        return
    raise NuGetRestoreBoundaryError(
        f"{relative.as_posix()}:{line_number} contains a noncanonical dotnet command position "
        f"before {verb_token}; invoke dotnet directly so restore policy remains statically verifiable."
    )


def _next_logical_shell_token(
    relative: Path,
    line_number: int,
    lines: list[str],
    line_index: int,
    tail: str,
) -> str | None:
    fragments: list[str] = []
    candidate = tail
    next_index = line_index + 1
    while True:
        stripped = candidate.strip()
        continued = stripped.endswith("\\")
        fragments.append(stripped[:-1].rstrip() if continued else stripped)
        if not continued or next_index >= len(lines):
            break
        candidate = lines[next_index]
        next_index += 1
    lexer = shlex.shlex(" ".join(fragments), posix=True)
    lexer.whitespace_split = True
    lexer.commenters = ""
    try:
        return next(lexer, None)
    except ValueError as error:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains malformed shell quoting."
        ) from error


def _logical_shell_prefix_before_position(
    lines: list[str],
    line_index: int,
    line: str,
    position: int,
) -> str:
    first_index = line_index
    while first_index > 0 and lines[first_index - 1].rstrip().endswith("\\"):
        first_index -= 1
    fragments = [
        lines[index].strip()[:-1].rstrip()
        for index in range(first_index, line_index)
    ]
    fragments.append(line[:position].strip())
    return " ".join(fragment for fragment in fragments if fragment)


def _is_continued_indirect_command_or_launcher_position(
    relative: Path,
    line_number: int,
    lines: list[str],
    line_index: int,
    line: str,
    executable_start: int,
) -> bool:
    logical_prefix = _logical_shell_prefix_before_position(
        lines, line_index, line, executable_start
    )
    command_start = _shell_command_start_before_position(
        logical_prefix, len(logical_prefix)
    )
    if command_start is None:
        return False
    command_prefix = logical_prefix[command_start:].strip()
    command_prefix = re.sub(
        r"^-?\s*run:?\s*",
        "",
        command_prefix,
        count=1,
        flags=re.IGNORECASE,
    )
    try:
        prefix_tokens = shlex.split(command_prefix, comments=False, posix=True)
    except ValueError as error:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains malformed shell quoting."
        ) from error

    while prefix_tokens and (
        prefix_tokens[0].startswith("--")
        or re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*=.*", prefix_tokens[0]) is not None
    ):
        prefix_tokens.pop(0)
    if not prefix_tokens:
        return True

    command_name = re.split(r"[\\/]", prefix_tokens[0])[-1].casefold()
    if command_name.endswith(".exe"):
        command_name = command_name[:-4]
    if command_name in _CONTINUED_INDIRECT_EXECUTABLE_LAUNCHERS:
        nonexecution_switches = _CONTINUED_LAUNCHER_NONEXECUTION_SWITCHES.get(
            command_name
        )
        if nonexecution_switches is not None and any(
            token in nonexecution_switches
            or any(
                switch.startswith("--") and token.startswith(f"{switch}=")
                for switch in nonexecution_switches
            )
            for token in prefix_tokens[1:]
        ):
            return False
        return True
    nested_subcommands = _CONTINUED_NESTED_EXECUTION_SUBCOMMANDS.get(command_name)
    return nested_subcommands is not None and any(
        token.casefold() in nested_subcommands for token in prefix_tokens[1:]
    )


def _reject_indirect_executable_identity(
    relative: Path,
    line_number: int,
    lines: list[str],
    line_index: int,
    line: str,
    executable_start: int,
    executable_end: int,
) -> None:
    verb_token = _next_logical_shell_token(
        relative,
        line_number,
        lines,
        line_index,
        line[executable_end:],
    )
    if verb_token is None:
        return
    executable_token = line[executable_start:executable_end]
    if (
        line_index > 0
        and lines[line_index - 1].rstrip().endswith("\\")
        and "dotnet" not in executable_token.casefold()
        and not _is_continued_indirect_command_or_launcher_position(
            relative,
            line_number,
            lines,
            line_index,
            line,
            executable_start,
        )
    ):
        return
    if verb_token.casefold() not in _DOTNET_VERBS:
        if not any(marker in verb_token for marker in ("$", "`", "%")):
            return
        if "dotnet" not in executable_token.casefold() and not _is_dotnet_command_position(
            relative,
            line_number,
            line,
            executable_start,
        ):
            return
    raise NuGetRestoreBoundaryError(
        f"{relative.as_posix()}:{line_number} contains an indirect executable identity "
        f"before {verb_token}; invoke literal dotnet directly so restore policy remains "
        "statically verifiable."
    )


def _logical_shell_fragment(lines: list[str], line_index: int, fragment: str) -> str:
    fragments: list[str] = []
    candidate = fragment
    next_index = line_index + 1
    while True:
        stripped = candidate.strip()
        continued = stripped.endswith("\\")
        fragments.append(stripped[:-1].rstrip() if continued else stripped)
        if not continued or next_index >= len(lines):
            break
        candidate = lines[next_index]
        next_index += 1
    return " ".join(fragments)


def _shell_evaluator_name(token: str) -> str:
    normalized = token.replace("\\", "/").rsplit("/", 1)[-1].casefold()
    return normalized.removesuffix(".exe")


def _uses_shell_command_evaluation(evaluator: str, tokens: list[str]) -> bool:
    return _shell_evaluator_payload(evaluator, tokens) is not None


def _shell_evaluator_payload(
    evaluator: str,
    tokens: list[str],
) -> tuple[str, str, bool] | None:
    if evaluator == "eval":
        if len(tokens) <= 1:
            return None
        return "eval", " ".join(tokens[1:]), False
    if evaluator in _POSIX_SHELL_EVALUATORS:
        for index, token in enumerate(tokens[1:], start=1):
            if token.startswith("-") and not token.startswith("--") and "c" in token[1:]:
                return token, " ".join(tokens[index + 1:]), False
        return None
    if evaluator in _POWERSHELL_EVALUATORS:
        for index, token in enumerate(tokens[1:], start=1):
            if not token.startswith(("-", "/")):
                continue
            normalized = token.lstrip("-/").casefold()
            if normalized not in _POWERSHELL_COMMAND_SWITCHES:
                continue
            encoded = normalized in {"e", "ec", "enc", "encodedcommand"}
            return token, " ".join(tokens[index + 1:]), encoded
        return None
    if evaluator == "cmd":
        for index, token in enumerate(tokens[1:], start=1):
            if token.casefold() in {"/c", "/k"}:
                return token, " ".join(tokens[index + 1:]), False
    return None


def _indirect_shell_evaluator_name(executable_token: str) -> str | None:
    normalized = executable_token.casefold()
    if re.search(r"(?<![a-z0-9_])(?:powershell|pwsh)(?![a-z0-9_])", normalized):
        return "pwsh"
    if "comspec" in normalized or re.search(
        r"(?<![a-z0-9_])cmd(?:[.]exe)?(?![a-z0-9_])", normalized
    ):
        return "cmd"
    if "shell" in normalized:
        return "sh"
    match = re.search(
        r"(?<![a-z0-9_])(?:bash|dash|ksh|zsh|sh)(?![a-z0-9_])",
        normalized,
    )
    if match is not None:
        return match.group(0)
    return None


def _reject_indirect_shell_evaluator_identity(
    relative: Path,
    line_number: int,
    lines: list[str],
    line_index: int,
    line: str,
    executable_start: int,
    executable_end: int,
) -> None:
    executable_token = line[executable_start:executable_end]
    evaluator = _indirect_shell_evaluator_name(executable_token)
    if evaluator is None:
        return
    try:
        in_command_position = _is_dotnet_command_position(
            relative, line_number, line, executable_start
        )
    except NuGetRestoreBoundaryError as error:
        if "unsupported dotnet invocation wrapper" not in str(error):
            raise
        in_command_position = True
    if not in_command_position:
        return

    fragment = _logical_shell_fragment(lines, line_index, line[executable_end:])
    try:
        arguments = shlex.split(fragment, comments=False, posix=True)
    except ValueError as error:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains malformed shell quoting."
        ) from error
    tokens = [evaluator, *arguments]
    if not _uses_shell_command_evaluation(evaluator, tokens):
        return
    raise NuGetRestoreBoundaryError(
        f"{relative.as_posix()}:{line_number} contains an indirect shell evaluator identity "
        f"through {executable_token}; invoke literal dotnet directly so restore policy remains "
        "statically verifiable."
    )


def _is_command_position_or_supported_wrapper(
    relative: Path,
    line_number: int,
    line: str,
    executable_start: int,
) -> bool:
    try:
        return _is_dotnet_command_position(relative, line_number, line, executable_start)
    except NuGetRestoreBoundaryError as error:
        if "unsupported dotnet invocation wrapper" not in str(error):
            raise
        return True


def _payload_crosses_restore_capable_dotnet_boundary(
    relative: Path,
    line_number: int,
    payload: str,
) -> bool:
    payload_lines = [payload]
    for match in _DOTNET_EXECUTABLE_PATTERN.finditer(payload):
        if not _is_command_position_or_supported_wrapper(
            relative, line_number, payload, match.start()
        ):
            continue
        command = _continued_dotnet_fragment(payload_lines, 0, payload[match.start():])
        tokens = _active_shell_tokens(relative, line_number, command)
        if len(tokens) < 2:
            continue
        verb_token = tokens[1]
        if verb_token.casefold() in _DOTNET_VERBS or any(
            marker in verb_token for marker in ("$", "`", "%")
        ):
            return True

    for match in _INDIRECT_EXECUTABLE_PATTERN.finditer(payload):
        if not _is_command_position_or_supported_wrapper(
            relative, line_number, payload, match.start()
        ):
            continue
        verb_token = _next_logical_shell_token(
            relative,
            line_number,
            payload_lines,
            0,
            payload[match.end():],
        )
        if verb_token is not None and (
            verb_token.casefold() in _DOTNET_VERBS
            or any(marker in verb_token for marker in ("$", "`", "%"))
        ):
            return True
    return False


def _reject_opaque_indirect_evaluator_payload(
    relative: Path,
    line_number: int,
    lines: list[str],
    line_index: int,
    line: str,
    executable_start: int,
    executable_end: int,
) -> None:
    executable_token = line[executable_start:executable_end]
    if _indirect_shell_evaluator_name(executable_token) is not None:
        return
    if not _is_command_position_or_supported_wrapper(
        relative, line_number, line, executable_start
    ):
        return

    fragment = _logical_shell_fragment(lines, line_index, line[executable_end:])
    try:
        arguments = shlex.split(fragment, comments=False, posix=True)
    except ValueError as error:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains malformed shell quoting."
        ) from error

    for index, switch in enumerate(arguments):
        normalized = switch.lstrip("-/").casefold()
        is_encoded_command = switch.startswith(("-", "/")) and normalized == "encodedcommand"
        is_command_switch = (
            switch.casefold() in {"-c", "-lc", "-cl", "/c", "/k"}
            or (
                switch.startswith(("-", "/"))
                and normalized == "command"
            )
        )
        if not is_encoded_command and not is_command_switch:
            continue
        payload = " ".join(arguments[index + 1:])
        if not is_encoded_command and not _payload_crosses_restore_capable_dotnet_boundary(
            relative, line_number, payload
        ):
            continue
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains an opaque indirect evaluator payload "
            f"through {executable_token} {switch}; invoke literal dotnet directly so restore "
            "policy remains statically verifiable."
        )


def _reject_shell_evaluator_command_boundary(
    relative: Path,
    line_number: int,
    lines: list[str],
    line_index: int,
    line: str,
) -> None:
    indirect_spans = [
        (candidate.start(), candidate.end())
        for candidate in _INDIRECT_EXECUTABLE_PATTERN.finditer(line)
    ]
    for match in _SHELL_EVALUATOR_EXECUTABLE_PATTERN.finditer(line):
        if any(start <= match.start() and match.end() <= end for start, end in indirect_spans):
            continue
        command_start = _shell_command_start_before_position(line, match.start())
        if command_start is None:
            continue
        try:
            in_command_position = _is_dotnet_command_position(
                relative, line_number, line, match.start()
            )
        except NuGetRestoreBoundaryError as error:
            if "unsupported dotnet invocation wrapper" not in str(error):
                raise
            in_command_position = True
        fragment = _logical_shell_fragment(lines, line_index, line[match.start():])
        try:
            tokens = shlex.split(fragment, comments=False, posix=True)
        except ValueError as error:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()}:{line_number} contains malformed shell quoting."
            ) from error
        if not tokens:
            continue
        evaluator = _shell_evaluator_name(tokens[0])
        evaluation = _shell_evaluator_payload(evaluator, tokens)
        if evaluation is None:
            continue
        switch, payload, encoded = evaluation
        if in_command_position:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()}:{line_number} crosses the shell evaluator command boundary "
                f"through {evaluator}; invoke literal dotnet directly so restore policy remains "
                "statically verifiable."
            )
        if not encoded and not _payload_crosses_restore_capable_dotnet_boundary(
            relative, line_number, payload
        ):
            continue
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains a noncanonical shell evaluator payload "
            f"through {evaluator} {switch}; invoke literal dotnet directly so restore policy "
            "remains statically verifiable."
        )


def _dotnet_command_blocks(relative: Path, source: str) -> list[tuple[int, str, str]]:
    lines = source.splitlines()
    commands: list[tuple[int, str, str]] = []
    for index, line in enumerate(lines):
        _reject_shell_evaluator_command_boundary(
            relative, index + 1, lines, index, line
        )
        for indirect_match in _INDIRECT_EXECUTABLE_PATTERN.finditer(line):
            _reject_indirect_shell_evaluator_identity(
                relative,
                index + 1,
                lines,
                index,
                line,
                indirect_match.start(),
                indirect_match.end(),
            )
            _reject_opaque_indirect_evaluator_payload(
                relative,
                index + 1,
                lines,
                index,
                line,
                indirect_match.start(),
                indirect_match.end(),
            )
            _reject_indirect_executable_identity(
                relative,
                index + 1,
                lines,
                index,
                line,
                indirect_match.start(),
                indirect_match.end(),
            )
        matches = []
        for match in _DOTNET_EXECUTABLE_PATTERN.finditer(line):
            if _is_dotnet_command_position(relative, index + 1, line, match.start()):
                matches.append(match)
                continue
            command = _continued_dotnet_fragment(lines, index, line[match.start():])
            _reject_noncanonical_restore_capable_dotnet_position(
                relative,
                index + 1,
                line,
                match.start(),
                command,
            )
        for match_index, match in enumerate(matches):
            end = matches[match_index + 1].start() if match_index + 1 < len(matches) else len(line)
            command = _continued_dotnet_fragment(lines, index, line[match.start():end])
            tokens = _active_shell_tokens(relative, index + 1, command)
            if len(tokens) < 2:
                continue
            verb_token = tokens[1]
            verb = verb_token.casefold()
            if verb in _DOTNET_VERBS:
                commands.append((index + 1, verb, command))
                continue
            if any(marker in verb_token for marker in ("$", "`", "%")):
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()}:{index + 1} contains an indirect dotnet verb; "
                    "restore-capable command identity must be static."
                )
    return commands


def _validate_no_implicit_restore_command(
    relative: Path,
    line_number: int,
    verb: str,
    command: str,
) -> None:
    tokens = _active_shell_tokens(relative, line_number, command)
    _reject_warning_policy_command_override(relative, line_number, tokens)
    _reject_lock_policy_command_override(relative, line_number, tokens)
    restore_enabling_token = _restore_enabling_token(tokens)
    if verb == "msbuild":
        if restore_enabling_token is not None:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()}:{line_number} contains a forbidden dotnet msbuild restore invocation."
            )
        return

    no_restore_count = sum(token.casefold() == "--no-restore" for token in tokens)
    if no_restore_count != 1:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} dotnet {verb} must disable implicit restore "
            "with exactly one --no-restore argv token."
        )
    if restore_enabling_token is not None:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} contains forbidden restore-enabling override "
            f"{restore_enabling_token}."
        )


def _validate_implicit_restore_boundary(root: Path) -> int:
    validated = 0
    for relative in [*_workflow_files(root), *DOCKERFILES]:
        source = _read_regular_text(root, relative)
        for line_number, verb, command in _dotnet_command_blocks(relative, source):
            if verb == "restore":
                continue
            _validate_no_implicit_restore_command(relative, line_number, verb, command)
            if verb != "msbuild":
                validated += 1
    if validated == 0:
        raise NuGetRestoreBoundaryError(
            "No restore-capable dotnet build/test/publish/pack/run/format commands were found."
        )
    return validated

def _workflow_files(root: Path) -> list[Path]:
    directory = root / WORKFLOW_DIRECTORY
    workflows = sorted(
        path.relative_to(root)
        for path in directory.iterdir()
        if path.suffix.casefold() in {".yml", ".yaml"} and path.is_file()
    )
    if not workflows:
        raise NuGetRestoreBoundaryError("No GitHub Actions workflow files were found.")
    return workflows


def _workflow_step_block(lines: list[str], line_index: int) -> tuple[int, list[str]]:
    start = line_index
    step_indent: int | None = None
    while start >= 0:
        match = re.match(r"^(?P<indent>\s*)-\s+(?:name|uses):\s+", lines[start])
        if match:
            step_indent = len(match.group("indent"))
            break
        start -= 1
    if step_indent is None:
        raise NuGetRestoreBoundaryError(
            f"Unable to determine GitHub Actions step boundary at line {line_index + 1}."
        )
    end = start + 1
    next_step = re.compile(rf"^\s{{{step_indent}}}-\s+")
    while end < len(lines) and not next_step.match(lines[end]):
        end += 1
    return start, lines[start:end]


def _validate_build_push_action_no_cache(relative: Path, source: str) -> int:
    lines = source.splitlines()
    count = 0
    for match in BUILD_PUSH_ACTION_PATTERN.finditer(source):
        line_index = source.count("\n", 0, match.start())
        step_start, step_lines = _workflow_step_block(lines, line_index)
        step = "\n".join(step_lines)
        declarations = re.findall(r"(?mi)^\s+no-cache:\s*([^#\r\n]*?)\s*(?:#.*)?$", step)
        with_indexes = [
            index for index, candidate in enumerate(step_lines)
            if re.match(r"^\s+with:\s*$", candidate)
        ]
        with_declarations: list[str] = []
        if len(with_indexes) == 1:
            with_index = with_indexes[0]
            with_indent = len(step_lines[with_index]) - len(step_lines[with_index].lstrip())
            end = with_index + 1
            while end < len(step_lines):
                candidate = step_lines[end]
                if candidate.strip():
                    indent = len(candidate) - len(candidate.lstrip())
                    if indent <= with_indent:
                        break
                end += 1
            with_block = "\n".join(step_lines[with_index + 1:end])
            with_declarations = re.findall(
                rf"(?m)^\s{{{with_indent + 2}}}no-cache:\s*([^#\r\n]*?)\s*(?:#.*)?$",
                with_block,
            )
        if declarations != ["true"] or with_declarations != ["true"]:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()}:{step_start + 1} docker/build-push-action must declare "
                "exactly one literal no-cache: true input inside its unique with block; missing, false, "
                "expression-based, quoted, misplaced, or duplicate values are forbidden."
            )
        context_declarations = re.findall(
            r"(?mi)^\s+context:\s*([^#\r\n]*?)\s*(?:#.*)?$",
            step,
        )
        with_context_declarations: list[str] = []
        if len(with_indexes) == 1:
            with_context_declarations = re.findall(
                rf"(?m)^\s{{{with_indent + 2}}}context:\s*([^#\r\n]*?)\s*(?:#.*)?$",
                with_block,
            )
        if context_declarations != ["."] or with_context_declarations != ["."]:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()}:{step_start + 1} docker/build-push-action must declare "
                "exactly one literal repository-root context: . input inside its unique with block; "
                "remote, expression-based, quoted, misplaced, or duplicate contexts are forbidden."
            )
        file_declarations = re.findall(
            r"(?mi)^\s+file:\s*([^#\r\n]*?)\s*(?:#.*)?$",
            step,
        )
        with_file_declarations: list[str] = []
        if len(with_indexes) == 1:
            with_file_declarations = re.findall(
                rf"(?m)^\s{{{with_indent + 2}}}file:\s*([^#\r\n]*?)\s*(?:#.*)?$",
                with_block,
            )
        root_dockerfile = re.compile(r"Dockerfile(?:\.[A-Za-z0-9][A-Za-z0-9._-]*)?")
        if (
            len(file_declarations) != 1
            or file_declarations != with_file_declarations
            or root_dockerfile.fullmatch(file_declarations[0]) is None
        ):
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()}:{step_start + 1} docker/build-push-action must declare exactly "
                "one literal root-level Dockerfile name inside its unique with block; nested, indirect, "
                "quoted, missing, misplaced, or duplicate Dockerfiles are forbidden."
            )
        if re.search(r"(?mi)^\s+build-contexts:\s*", step):
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()}:{step_start + 1} docker/build-push-action must not declare "
                "additional named build-contexts that bypass the repository-root .dockerignore boundary."
            )
        count += 1
    return count


def _validate_cli_docker_build_no_cache(relative: Path, source: str) -> int:
    lines = source.splitlines()
    count = 0
    for line_index, line in enumerate(lines):
        for match in DOCKER_BUILD_COMMAND_PATTERN.finditer(line):
            command = _logical_shell_fragment(lines, line_index, line[match.start():])
            tokens = _active_shell_tokens(relative, line_index + 1, command)
            no_cache_tokens = [token for token in tokens if token.casefold().startswith("--no-cache")]
            if no_cache_tokens != ["--no-cache"]:
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()}:{line_index + 1} docker build must use exactly one literal "
                    "--no-cache argv token; missing, false, assigned, indirect, or duplicate values are forbidden."
                )
            if tokens[-1:] != ["."] or tokens.count(".") != 1:
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()}:{line_index + 1} docker build must end with exactly one literal "
                    "repository-root context '.'; remote, indirect, stdin, alternate, or duplicate contexts are forbidden."
                )
            if any(
                token.casefold() == "--build-context"
                or token.casefold().startswith("--build-context=")
                for token in tokens
            ):
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()}:{line_index + 1} docker build must not declare additional named "
                    "build contexts that bypass the repository-root .dockerignore boundary."
                )
            dockerfile_values: list[str] = []
            for index, token in enumerate(tokens):
                normalized = token.casefold()
                if normalized in {"--file", "-f"}:
                    if index + 1 >= len(tokens):
                        dockerfile_values.append("")
                    else:
                        dockerfile_values.append(tokens[index + 1])
                elif normalized.startswith("--file=") or normalized.startswith("-f="):
                    dockerfile_values.append(token.split("=", 1)[1])
                elif normalized.startswith("-f") and normalized != "-f":
                    dockerfile_values.append(token[2:])
            root_dockerfile = re.compile(r"Dockerfile(?:\.[A-Za-z0-9][A-Za-z0-9._-]*)?")
            if len(dockerfile_values) > 1 or any(
                root_dockerfile.fullmatch(value) is None for value in dockerfile_values
            ):
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()}:{line_index + 1} docker build may use at most one literal "
                    "root-level Dockerfile name; nested, indirect, empty, or duplicate --file values are forbidden."
                )
            count += 1
    return count


def _validate_container_build_cache_boundary(root: Path) -> int:
    validated = 0
    for relative in _workflow_files(root):
        source = _read_regular_text(root, relative)
        for pattern, command in FORBIDDEN_WORKFLOW_CONTAINER_BUILD_PATTERNS:
            match = pattern.search(source)
            if match:
                line_number = source.count("\n", 0, match.start()) + 1
                raise NuGetRestoreBoundaryError(
                    f"{relative.as_posix()}:{line_number} uses forbidden alternate container builder "
                    f"{command!r}; use a statically verified no-cache docker build path."
                )
        validated += _validate_build_push_action_no_cache(relative, source)
        validated += _validate_cli_docker_build_no_cache(relative, source)
    if validated == 0:
        raise NuGetRestoreBoundaryError("No statically verifiable workflow container builds were found.")
    return validated


def _validate_docker_context_exclusions(root: Path) -> tuple[int, int]:
    source = _read_regular_text(root, DOCKERIGNORE)
    active_rules: list[tuple[int, str, str]] = []
    for line_number, raw_line in enumerate(source.splitlines(), start=1):
        stripped = raw_line.strip()
        if not stripped or stripped.startswith("#"):
            continue
        active_rules.append((line_number, raw_line, stripped))

    canonical_rules = (
        (DOCKER_CONTEXT_TRANSIENT_WORKSPACE_EXCLUSION, "transient workspace"),
        (DOCKER_CONTEXT_NUGET_CACHE_EXCLUSION, "NuGet cache"),
    )
    for canonical_rule, description in canonical_rules:
        canonical = [rule for rule in active_rules if rule[1] == canonical_rule]
        if len(canonical) != 1:
            raise NuGetRestoreBoundaryError(
                f"{DOCKERIGNORE.as_posix()} must contain exactly one exact {canonical_rule!r} "
                f"{description} rule; missing, indented, suffixed, alternate, or duplicate spellings are forbidden."
            )

    ambiguous_transient = [
        (line_number, raw_line)
        for line_number, raw_line, stripped in active_rules
        if ".tmp-" in stripped.casefold()
        and raw_line != DOCKER_CONTEXT_TRANSIENT_WORKSPACE_EXCLUSION
    ]
    if ambiguous_transient:
        line_number, raw_line = ambiguous_transient[0]
        raise NuGetRestoreBoundaryError(
            f"{DOCKERIGNORE.as_posix()}:{line_number} contains non-canonical transient workspace rule "
            f"{raw_line!r}; only {DOCKER_CONTEXT_TRANSIENT_WORKSPACE_EXCLUSION!r} is allowed."
        )

    ambiguous_cache = [
        (line_number, raw_line)
        for line_number, raw_line, stripped in active_rules
        if "coding-agent-nuget" in stripped.casefold()
        and raw_line != DOCKER_CONTEXT_NUGET_CACHE_EXCLUSION
    ]
    if ambiguous_cache:
        line_number, raw_line = ambiguous_cache[0]
        raise NuGetRestoreBoundaryError(
            f"{DOCKERIGNORE.as_posix()}:{line_number} contains non-canonical NuGet cache rule "
            f"{raw_line!r}; only {DOCKER_CONTEXT_NUGET_CACHE_EXCLUSION!r} is allowed."
        )

    active_values = [rule[1] for rule in active_rules]
    transient_index = active_values.index(DOCKER_CONTEXT_TRANSIENT_WORKSPACE_EXCLUSION)
    cache_index = active_values.index(DOCKER_CONTEXT_NUGET_CACHE_EXCLUSION)
    if cache_index != transient_index + 1:
        raise NuGetRestoreBoundaryError(
            f"{DOCKERIGNORE.as_posix()} must keep {DOCKER_CONTEXT_TRANSIENT_WORKSPACE_EXCLUSION!r} "
            f"immediately before {DOCKER_CONTEXT_NUGET_CACHE_EXCLUSION!r} as one adjacent canonical pair."
        )

    later_negations = [
        (line_number, raw_line)
        for line_number, raw_line, stripped in active_rules[cache_index + 1 :]
        if stripped.startswith("!")
    ]
    if later_negations:
        line_number, raw_line = later_negations[0]
        raise NuGetRestoreBoundaryError(
            f"{DOCKERIGNORE.as_posix()}:{line_number} contains later negation {raw_line!r} after the "
            "transient-workspace/NuGet-cache exclusion pair; later re-inclusion rules are forbidden."
        )

    dockerfile_specific = sorted(
        path.relative_to(root).as_posix()
        for path in root.glob("*.dockerignore") if path.name != DOCKERIGNORE.name
    )
    if dockerfile_specific:
        raise NuGetRestoreBoundaryError(
            "Dockerfile-specific ignore files are forbidden because they take precedence over the root "
            f".dockerignore context exclusions: {', '.join(dockerfile_specific)}"
        )
    return 1, 1


def _validate_adjacent_workflow_validator(relative: Path, source: str, line_number: int) -> None:
    lines = source.splitlines()
    restore_index = line_number - 1
    step_starts = [
        index for index, line in enumerate(lines[: restore_index + 1])
        if re.match(r"^\s*-\s+name:\s+", line)
    ]
    if len(step_starts) < 2:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} must have an adjacent NuGet boundary validator step."
        )
    current_step = step_starts[-1]
    previous_step = step_starts[-2]
    previous_block = "\n".join(lines[previous_step:current_step])
    if previous_block.count(VALIDATOR_COMMAND) != 1:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} must have an adjacent NuGet boundary validator step."
        )


def _runtime_control_occurrences(source: str, name: str) -> int:
    return len(re.findall(re.escape(name), source, flags=re.IGNORECASE))


def _workflow_job_block(
    relative: Path,
    lines: list[str],
    line_number: int,
) -> tuple[str, int, int]:
    line_index = line_number - 1
    jobs = [index for index, line in enumerate(lines) if line == "jobs:"]
    if len(jobs) != 1:
        raise NuGetRestoreBoundaryError(f"{relative.as_posix()} must contain exactly one jobs block.")
    headers = [
        (index, match.group("job"))
        for index, line in enumerate(lines)
        if index > jobs[0]
        and (match := re.fullmatch(r"  (?P<job>[A-Za-z0-9_-]+):", line)) is not None
    ]
    candidates = [(index, job) for index, job in headers if index < line_index]
    if not candidates:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} restore must be inside a statically identifiable job."
        )
    start, job = candidates[-1]
    end = next((index for index, _ in headers if index > start), len(lines))
    if line_index >= end:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} restore is outside the identified job block."
        )
    return job, start, end


def _validate_adjacent_workflow_cache_preflight(
    relative: Path,
    source: str,
    line_number: int,
) -> None:
    lines = source.splitlines()
    restore_index = line_number - 1
    step_starts = [
        index for index, line in enumerate(lines[: restore_index + 1])
        if re.match(r"^\s*-\s+name:\s+", line)
    ]
    if len(step_starts) < 3:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} must have an adjacent canonical fresh NuGet cache preflight."
        )
    current_step = step_starts[-1]
    validator_step = step_starts[-2]
    preflight_step = step_starts[-3]
    validator_block = "\n".join(lines[validator_step:current_step])
    preflight_block = "\n".join(lines[preflight_step:validator_step]).rstrip()
    _, job_start, job_end = _workflow_job_block(relative, lines, line_number)
    job_block = "\n".join(lines[job_start:job_end])
    declares_job_run_defaults = "\n    defaults:\n" in "\n" + job_block
    has_hardened_job_default = (
        job_block.count(WORKFLOW_HARDENED_BASH_JOB_DEFAULT) == 1
        and job_block.count("    defaults:\n") == 1
        and len(WORKFLOW_JOB_SHELL_DECLARATION.findall(job_block)) == 1
        and len(WORKFLOW_EMPTY_BASH_STARTUP_ENV.findall(job_block)) == 1
        and len(WORKFLOW_EMPTY_POSIX_STARTUP_ENV.findall(job_block)) == 1
    )
    explicit_step_shell = (
        preflight_block == WORKFLOW_FRESH_CACHE_STEP
        and not declares_job_run_defaults
    )
    hardened_job_default = (
        preflight_block == WORKFLOW_FRESH_CACHE_STEP_JOB_DEFAULT
        and has_hardened_job_default
    )
    if validator_block.count(VALIDATOR_COMMAND) != 1 or not (
        explicit_step_shell or hardened_job_default
    ):
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()}:{line_number} must have an adjacent canonical fresh NuGet cache preflight "
            "using either its explicit reviewed shell or the hardened job-level Bash startup boundary "
            "immediately before its NuGet boundary validator."
        )


def _validate_workflow_cache_isolation(
    relative: Path,
    source: str,
    commands: list[tuple[int, str]],
) -> int:
    lines = source.splitlines()
    jobs: dict[str, tuple[int, int]] = {}
    for line_number, _ in commands:
        job, start, end = _workflow_job_block(relative, lines, line_number)
        jobs[job] = (start, end)
        _validate_adjacent_workflow_cache_preflight(relative, source, line_number)

    expected_declarations: list[str] = []
    for job, (start, end) in sorted(jobs.items(), key=lambda item: item[1][0]):
        root = (
            "${{ github.workspace }}/.coding-agent-nuget-"
            f"${{{{ github.run_id }}}}-${{{{ github.run_attempt }}}}-{job}"
        )
        package_line = f"      {GLOBAL_PACKAGES_ENV}: {root}/packages"
        http_line = f"      {HTTP_CACHE_ENV}: {root}/http-cache"
        expected_declarations.extend((package_line, http_line))
        block = lines[start:end]
        env_indexes = [index for index, line in enumerate(block) if line == "    env:"]
        if len(env_indexes) != 1:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} job {job} must contain exactly one job-level env block for isolated NuGet caches."
            )
        env_index = env_indexes[0]
        next_job_key = next(
            (
                index
                for index in range(env_index + 1, len(block))
                if re.match(r"^    [A-Za-z0-9_-]+:\s*", block[index])
            ),
            len(block),
        )
        env_block = block[env_index + 1:next_job_key]
        if env_block.count(package_line) != 1 or env_block.count(http_line) != 1:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} job {job} must pin NUGET_PACKAGES and NUGET_HTTP_CACHE_PATH "
                "to its exact run-id/run-attempt/job-isolated workspace root."
            )

    actual_declarations = [
        line
        for line in lines
        if re.match(r"^\s+(?:NUGET_PACKAGES|NUGET_HTTP_CACHE_PATH):", line)
    ]
    if actual_declarations != expected_declarations:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} isolated NuGet cache declarations must appear exactly once in each restore job; "
            "top-level/step shadowing, alternate values, duplicates, and non-restore declarations are forbidden."
        )

    for name in (GLOBAL_PACKAGES_ENV, HTTP_CACHE_ENV):
        forbidden_assignment = re.search(
            rf"(?im)(?:^|[;&|])\s*(?:(?:export|env)\s+)?{re.escape(name)}\s*=",
            source,
        )
        forbidden_unset = re.search(rf"(?im)\bunset\s+{re.escape(name)}\b", source)
        github_env_write = any(
            name.casefold() in line.casefold() and "GITHUB_ENV" in line
            for line in lines
        )
        if forbidden_assignment or forbidden_unset or github_env_write:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} must not shadow, assign, unset, or rewrite {name} outside its canonical job env declaration."
            )
    return len(jobs)


def _validate_docker_cache_isolation(
    relative: Path,
    source: str,
    first_restore_line: int,
) -> None:
    lines = source.splitlines()
    matching_starts = [
        index
        for index in range(len(lines) - len(DOCKER_FRESH_CACHE_RUN_PREFIX) + 1)
        if tuple(lines[index:index + len(DOCKER_FRESH_CACHE_RUN_PREFIX)])
        == DOCKER_FRESH_CACHE_RUN_PREFIX
    ]
    expected_restore_index = (
        matching_starts[0] + len(DOCKER_FRESH_CACHE_RUN_PREFIX)
        if len(matching_starts) == 1
        else -1
    )
    if len(matching_starts) != 1 or expected_restore_index != first_restore_line - 1 or not lines[
        expected_restore_index
    ].startswith("    && dotnet restore "):
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} must prove the isolated {DOCKER_FRESH_CACHE_ROOT} root absent, reject dangling links, "
            "and create private NuGet cache directories in the same RUN immediately before its first restore."
        )
    if re.search(r"(?i)--mount\s*=\s*type\s*=\s*cache", source):
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} must not use Docker cache mounts in a trusted NuGet restore context."
        )
    for name in (GLOBAL_PACKAGES_ENV, HTTP_CACHE_ENV):
        assignments = len(re.findall(rf"(?i)(?<![A-Za-z0-9_]){re.escape(name)}\s*=", source))
        if assignments != 1:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} must assign {name} exactly once in its canonical restore-stage ENV block; "
                "ARG, inline, duplicate, and alternate cache overrides are forbidden."
            )


def _validate_workflow_signature_runtime(relative: Path, source: str) -> None:
    lines = source.splitlines()
    top_level_env = [index for index, line in enumerate(lines) if line == "env:"]
    if len(top_level_env) != 1:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} must contain exactly one top-level env block for NuGet signature runtime controls."
        )
    jobs = [index for index, line in enumerate(lines) if line == "jobs:"]
    if len(jobs) != 1 or top_level_env[0] >= jobs[0]:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} must declare NuGet signature runtime controls in top-level env before jobs."
        )

    expected_start = top_level_env[0] + 1
    expected_end = expected_start + len(WORKFLOW_SIGNATURE_RUNTIME_LINES)
    if tuple(lines[expected_start:expected_end]) != WORKFLOW_SIGNATURE_RUNTIME_LINES:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} top-level env must begin with "
            'DOTNET_NUGET_SIGNATURE_VERIFICATION="true" and NUGET_CERT_REVOCATION_MODE=online.'
        )

    for name in (SIGNATURE_VERIFICATION_ENV, CERT_REVOCATION_ENV):
        occurrences = _runtime_control_occurrences(source, name)
        if occurrences != 1:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} must declare {name} exactly once at top level; "
                "job/step shadowing, shell overrides, GITHUB_ENV writes, unset operations, and duplicates are forbidden."
            )


def _validate_docker_signature_runtime(
    relative: Path, source: str, first_restore_line: int
) -> None:
    lines = source.splitlines()
    restore_index = first_restore_line - 1
    stage_starts = [
        index for index, line in enumerate(lines[:restore_index]) if line.startswith("FROM ")
    ]
    if not stage_starts:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} must have a build stage before its first dotnet restore."
        )

    matching_starts = [
        index
        for index in range(max(0, restore_index - 1))
        if tuple(lines[index:index + len(DOCKER_SIGNATURE_RUNTIME_LINES)])
        == DOCKER_SIGNATURE_RUNTIME_LINES
    ]
    if len(matching_starts) != 1:
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} must declare exactly one canonical Docker ENV block with signature verification, "
            "online revocation, and isolated NUGET_PACKAGES/NUGET_HTTP_CACHE_PATH before restore."
        )
    runtime_index = matching_starts[0]
    if not (stage_starts[-1] < runtime_index < restore_index):
        raise NuGetRestoreBoundaryError(
            f"{relative.as_posix()} NuGet signature runtime controls must be inside the restore build stage before its first dotnet restore."
        )

    for name in (SIGNATURE_VERIFICATION_ENV, CERT_REVOCATION_ENV):
        occurrences = _runtime_control_occurrences(source, name)
        if occurrences != 1:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} must declare {name} exactly once; "
                "ARG/ENV duplicates, inline command overrides, and unset operations are forbidden."
            )


def _validate_restore_commands(root: Path) -> tuple[int, int, int]:
    workflow_count = 0
    restore_count = 0
    isolated_cache_contexts = 0
    for relative in _workflow_files(root):
        source = _read_regular_text(root, relative)
        commands = _restore_commands(relative, source)
        if not commands:
            continue
        _validate_workflow_signature_runtime(relative, source)
        isolated_cache_contexts += _validate_workflow_cache_isolation(relative, source, commands)
        workflow_count += 1
        for line_number, command in commands:
            _validate_restore_command(relative, line_number, command)
            _validate_adjacent_workflow_validator(relative, source, line_number)
            restore_count += 1

    for relative in DOCKERFILES:
        source = _read_regular_text(root, relative)
        commands = _restore_commands(relative, source)
        if not commands:
            raise NuGetRestoreBoundaryError(f"{relative.as_posix()} must contain a dotnet restore command.")
        _validate_docker_signature_runtime(relative, source, commands[0][0])
        _validate_docker_cache_isolation(relative, source, commands[0][0])
        isolated_cache_contexts += 1
        for line_number, command in commands:
            _validate_restore_command(relative, line_number, command)
            restore_count += 1

    if workflow_count == 0:
        raise NuGetRestoreBoundaryError("At least one production workflow must restore .NET dependencies.")
    return workflow_count, restore_count, isolated_cache_contexts

def _validate_docker_context(root: Path) -> None:
    for relative in DOCKERFILES:
        source = _read_regular_text(root, relative)
        restore_index = source.find("dotnet restore")
        copy_matches = list(
            re.finditer(r"(?mi)^COPY\s+([^\r\n]+)$", source)
        )
        copied_before_restore = any(
            match.start() < restore_index
            and "NuGet.Config" in match.group(1).split()
            for match in copy_matches
        )
        if restore_index < 0 or not copied_before_restore:
            raise NuGetRestoreBoundaryError(
                f"{relative.as_posix()} must COPY NuGet.Config before its first dotnet restore."
            )


def _validate_ci_invocation(root: Path) -> None:
    workflow = _read_regular_text(root, PRODUCTION_WORKFLOW)
    hygiene_index = workflow.find("python3 tools/ci/validate_repository_text_hygiene.py .")
    validator_index = workflow.find(VALIDATOR_COMMAND)
    restore_index = workflow.find("dotnet restore CodingAgent.slnx")
    if min(hygiene_index, validator_index, restore_index) < 0 or not (
        hygiene_index < validator_index < restore_index
    ):
        raise NuGetRestoreBoundaryError(
            "production-ci.yml must validate text, then restore provenance, before package restore."
        )

def validate(root: Path) -> ValidationSummary:
    root = root.resolve(strict=True)
    _validate_nuget_config(root)
    projects, lock_files, direct_package_declarations = _validate_lock_files(root)
    workflows, restore_commands, isolated_cache_contexts = _validate_restore_commands(root)
    implicit_restore_disabled_commands = _validate_implicit_restore_boundary(root)
    no_cache_container_builds = _validate_container_build_cache_boundary(root)
    docker_context_transient_exclusions, docker_context_cache_exclusions = (
        _validate_docker_context_exclusions(root)
    )
    _validate_docker_context(root)
    _validate_ci_invocation(root)
    return ValidationSummary(
        projects,
        lock_files,
        direct_package_declarations,
        len(DOCKERFILES),
        workflows,
        restore_commands,
        implicit_restore_disabled_commands,
        no_cache_container_builds,
        isolated_cache_contexts,
        docker_context_transient_exclusions,
        docker_context_cache_exclusions,
    )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".", type=Path)
    arguments = parser.parse_args()
    try:
        summary = validate(arguments.root)
    except (OSError, NuGetRestoreBoundaryError) as error:
        print(f"NuGet restore boundary gate failed: {error}", file=sys.stderr)
        return 1
    print(
        "NuGet restore boundary gate passed: "
        f"{summary.projects} solution projects, {summary.lock_files} lock files, "
        f"{summary.direct_package_declarations} literal direct package declarations, "
        f"{summary.dockerfiles} Docker restore contexts, {summary.workflows} workflow files, "
        f"{summary.restore_commands} restore commands, "
        f"{summary.implicit_restore_disabled_commands} implicit-restore-disabled commands, "
        f"{summary.no_cache_container_builds} no-cache repository-root workflow container builds, "
        f"{summary.isolated_cache_contexts} fresh isolated NuGet cache contexts, "
        f"{summary.docker_context_transient_exclusions} canonical Docker-context transient-workspace exclusion, "
        f"{summary.docker_context_cache_exclusions} canonical Docker-context cache exclusion."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

