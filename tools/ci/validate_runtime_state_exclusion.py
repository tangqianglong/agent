#!/usr/bin/env python3
"""Fail closed when application runtime state can enter source, build, publish, or image inputs."""

from __future__ import annotations

import argparse
import os
import stat
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path

API_PROJECT = Path("src/CodingAgent.Api/CodingAgent.Api.csproj")
RUNTIME_STATE_DIRECTORY = Path("src/CodingAgent.Api/App_Data")
MSBUILD_RUNTIME_GLOB = r"App_Data\**\*"
GITIGNORE_RULE = "**/App_Data/"
DOCKERIGNORE_RULES = ("**/App_Data", "**/App_Data/**")
REQUIRED_MSBUILD_ITEMS = ("Content", "None")


class RuntimeStateExclusionError(ValueError):
    """Raised when runtime state is not excluded from repository or publication surfaces."""


@dataclass(frozen=True)
class RuntimeStateExclusionResult:
    gitignore_rules: int
    dockerignore_rules: int
    msbuild_items: int
    runtime_payload_files: int


def _display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _is_link_like(path: Path) -> bool:
    if path.is_symlink():
        return True
    is_junction = getattr(os.path, "isjunction", None)
    return bool(is_junction is not None and is_junction(path))


def _read_regular_text(path: Path, root: Path) -> str:
    display = _display(path, root)
    try:
        before = path.lstat()
    except FileNotFoundError as error:
        raise RuntimeStateExclusionError(f"{display}: required contract file is missing.") from error
    if stat.S_ISLNK(before.st_mode) or _is_link_like(path):
        raise RuntimeStateExclusionError(f"{display}: contract file must not be a symbolic link or junction.")
    if not stat.S_ISREG(before.st_mode):
        raise RuntimeStateExclusionError(f"{display}: contract file must be a regular file.")
    raw = path.read_bytes()
    after = path.lstat()
    identity = lambda item: (item.st_dev, item.st_ino, item.st_mode, item.st_size, item.st_mtime_ns)
    if identity(before) != identity(after) or _is_link_like(path):
        raise RuntimeStateExclusionError(f"{display}: contract file identity changed while it was read.")
    if raw.startswith(b"\xef\xbb\xbf"):
        raise RuntimeStateExclusionError(f"{display}: UTF-8 BOM is forbidden.")
    if b"\x00" in raw:
        raise RuntimeStateExclusionError(f"{display}: NUL bytes are forbidden.")
    if b"\r" in raw:
        raise RuntimeStateExclusionError(f"{display}: contract text must use LF line endings.")
    try:
        return raw.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise RuntimeStateExclusionError(f"{display}: contract text is not strict UTF-8.") from error


def _rules(text: str, display: str) -> list[str]:
    rules: list[str] = []
    for line_number, line in enumerate(text.splitlines(), start=1):
        if line != line.rstrip():
            raise RuntimeStateExclusionError(f"{display}:{line_number}: trailing whitespace is forbidden.")
        stripped = line.strip()
        if not stripped or stripped.startswith("#"):
            continue
        rules.append(stripped)
    return rules


def _validate_gitignore(root: Path) -> int:
    path = root / ".gitignore"
    rules = _rules(_read_regular_text(path, root), ".gitignore")
    runtime_rules = [rule for rule in rules if "app_data" in rule.casefold()]
    if runtime_rules != [GITIGNORE_RULE]:
        raise RuntimeStateExclusionError(
            f".gitignore: runtime-state rules must be exactly {GITIGNORE_RULE!r}; got {runtime_rules!r}."
        )
    if not rules or rules[-1] != GITIGNORE_RULE:
        raise RuntimeStateExclusionError(
            ".gitignore: the recursive App_Data exclusion must be the final rule so a later negation cannot re-include state."
        )
    return len(runtime_rules)


def _validate_dockerignore(root: Path) -> int:
    path = root / ".dockerignore"
    rules = _rules(_read_regular_text(path, root), ".dockerignore")
    runtime_rules = [rule for rule in rules if "app_data" in rule.casefold()]
    if runtime_rules != list(DOCKERIGNORE_RULES):
        raise RuntimeStateExclusionError(
            ".dockerignore: runtime-state rules must be the canonical directory and recursive-content exclusions."
        )
    if rules[-len(DOCKERIGNORE_RULES):] != list(DOCKERIGNORE_RULES):
        raise RuntimeStateExclusionError(
            ".dockerignore: App_Data exclusions must be the final rules so later negations cannot re-include state."
        )
    return len(runtime_rules)


def _local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def _validate_project(root: Path) -> int:
    path = root / API_PROJECT
    text = _read_regular_text(path, root)
    try:
        document = ET.fromstring(text)
    except ET.ParseError as error:
        raise RuntimeStateExclusionError(f"{API_PROJECT.as_posix()}: project XML is invalid: {error}.") from error

    runtime_items = []
    for element in document.iter():
        if any("app_data" in value.casefold() for value in element.attrib.values()):
            runtime_items.append(element)
    if len(runtime_items) != len(REQUIRED_MSBUILD_ITEMS):
        raise RuntimeStateExclusionError(
            f"{API_PROJECT.as_posix()}: expected exactly {len(REQUIRED_MSBUILD_ITEMS)} App_Data item contracts."
        )

    seen: set[str] = set()
    for element in runtime_items:
        item_name = _local_name(element.tag)
        if item_name not in REQUIRED_MSBUILD_ITEMS or item_name in seen:
            raise RuntimeStateExclusionError(
                f"{API_PROJECT.as_posix()}: App_Data must have one Content and one None exclusion item."
            )
        seen.add(item_name)
        if element.attrib.get("Update") != MSBUILD_RUNTIME_GLOB:
            raise RuntimeStateExclusionError(
                f"{API_PROJECT.as_posix()}: {item_name} must Update {MSBUILD_RUNTIME_GLOB!r}."
            )
        if element.attrib.get("CopyToOutputDirectory") != "Never":
            raise RuntimeStateExclusionError(
                f"{API_PROJECT.as_posix()}: {item_name} must set CopyToOutputDirectory=Never."
            )
        if element.attrib.get("CopyToPublishDirectory") != "Never":
            raise RuntimeStateExclusionError(
                f"{API_PROJECT.as_posix()}: {item_name} must set CopyToPublishDirectory=Never."
            )
    if seen != set(REQUIRED_MSBUILD_ITEMS):
        raise RuntimeStateExclusionError(f"{API_PROJECT.as_posix()}: App_Data item coverage is incomplete.")
    return len(runtime_items)


def _validate_runtime_directory(root: Path) -> int:
    runtime_root = root / RUNTIME_STATE_DIRECTORY
    if not runtime_root.exists() and not runtime_root.is_symlink():
        return 0
    if _is_link_like(runtime_root) or not runtime_root.is_dir():
        raise RuntimeStateExclusionError(
            f"{RUNTIME_STATE_DIRECTORY.as_posix()}: runtime-state root must be a real directory when present."
        )

    stack = [runtime_root]
    files = 0
    while stack:
        current = stack.pop()
        try:
            entries = sorted(os.scandir(current), key=lambda entry: entry.name)
        except OSError as error:
            raise RuntimeStateExclusionError(
                f"{_display(current, root)}: runtime-state directory could not be enumerated."
            ) from error
        for entry in entries:
            path = Path(entry.path)
            if entry.is_symlink() or _is_link_like(path):
                raise RuntimeStateExclusionError(
                    f"{_display(path, root)}: runtime state must not contain symbolic links or junctions."
                )
            if entry.is_dir(follow_symlinks=False):
                stack.append(path)
                continue
            if entry.is_file(follow_symlinks=False):
                files += 1
                raise RuntimeStateExclusionError(
                    f"{_display(path, root)}: source runtime payloads are forbidden; use an external runtime volume/store."
                )
            raise RuntimeStateExclusionError(
                f"{_display(path, root)}: runtime state must contain only real directories during repository validation."
            )
    return files


def validate(root: Path) -> RuntimeStateExclusionResult:
    root = root.resolve()
    if _is_link_like(root) or not root.is_dir():
        raise RuntimeStateExclusionError("repository root must be a real non-symlink directory.")
    return RuntimeStateExclusionResult(
        gitignore_rules=_validate_gitignore(root),
        dockerignore_rules=_validate_dockerignore(root),
        msbuild_items=_validate_project(root),
        runtime_payload_files=_validate_runtime_directory(root),
    )


def _parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(sys.argv[1:] if argv is None else argv)
    try:
        result = validate(Path(args.repository_root))
        print(
            "Runtime state exclusion contract passed: "
            f"gitignore={result.gitignore_rules}, dockerignore={result.dockerignore_rules}, "
            f"msbuild={result.msbuild_items}, source-payloads={result.runtime_payload_files}."
        )
        return 0
    except (OSError, RuntimeStateExclusionError) as error:
        print(f"Runtime state exclusion contract failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
