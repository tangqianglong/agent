#!/usr/bin/env python3
"""Fail-closed, parser-differential-resistant contract for Dependabot updates."""

from __future__ import annotations

import argparse
import hashlib
import os
import re
import stat
import sys
from dataclasses import dataclass
from pathlib import Path

CONFIG = Path(".github/dependabot.yml")
MAX_CONFIG_BYTES = 64 * 1024
EXPECTED_CONFIG = '''version: 2
updates:
  - package-ecosystem: nuget
    directory: "/"
    rebase-strategy: disabled
    cooldown:
      default-days: 7
    schedule:
      interval: weekly
      day: monday
      time: "02:00"
      timezone: Asia/Shanghai
    open-pull-requests-limit: 10
    labels: ["dependencies", "security-review"]

  - package-ecosystem: github-actions
    directory: "/"
    rebase-strategy: disabled
    cooldown:
      default-days: 7
    schedule:
      interval: weekly
      day: monday
      time: "02:30"
      timezone: Asia/Shanghai
    open-pull-requests-limit: 5
    labels: ["dependencies", "ci", "security-review"]

  - package-ecosystem: docker
    directory: "/"
    rebase-strategy: disabled
    cooldown:
      default-days: 7
    schedule:
      interval: weekly
      day: monday
      time: "03:00"
      timezone: Asia/Shanghai
    open-pull-requests-limit: 5
    labels: ["dependencies", "container", "security-review"]
'''
EXPECTED_UPDATES = {
    "nuget": {
        "directory": '"/"',
        "rebase-strategy": "disabled",
        "cooldown": {"default-days": "7"},
        "schedule": {
            "interval": "weekly",
            "day": "monday",
            "time": '"02:00"',
            "timezone": "Asia/Shanghai",
        },
        "open-pull-requests-limit": "10",
        "labels": '["dependencies", "security-review"]',
    },
    "github-actions": {
        "directory": '"/"',
        "rebase-strategy": "disabled",
        "cooldown": {"default-days": "7"},
        "schedule": {
            "interval": "weekly",
            "day": "monday",
            "time": '"02:30"',
            "timezone": "Asia/Shanghai",
        },
        "open-pull-requests-limit": "5",
        "labels": '["dependencies", "ci", "security-review"]',
    },
    "docker": {
        "directory": '"/"',
        "rebase-strategy": "disabled",
        "cooldown": {"default-days": "7"},
        "schedule": {
            "interval": "weekly",
            "day": "monday",
            "time": '"03:00"',
            "timezone": "Asia/Shanghai",
        },
        "open-pull-requests-limit": "5",
        "labels": '["dependencies", "container", "security-review"]',
    },
}
EXPECTED_ECOSYSTEMS = tuple(EXPECTED_UPDATES)
TOP_LEVEL_KEY = re.compile(r"^(?P<key>[A-Za-z0-9_-]+):(?P<value>.*)$", re.ASCII)
UPDATE_START = re.compile(r"^  - package-ecosystem: (?P<value>[^\s#]+)$", re.ASCII)
UPDATE_KEY = re.compile(r"^    (?P<key>[A-Za-z0-9_-]+):(?P<value>.*)$", re.ASCII)
NESTED_KEY = re.compile(r"^      (?P<key>[A-Za-z0-9_-]+):(?P<value>.*)$", re.ASCII)
FORBIDDEN_OPTIONS = frozenset(
    {
        "registries",
        "ignore",
        "allow",
        "groups",
        "target-branch",
        "insecure-external-code-execution",
        "vendor",
    }
)
APPROVED_UPDATE_KEYS = frozenset(
    {
        "package-ecosystem",
        "directory",
        "rebase-strategy",
        "cooldown",
        "schedule",
        "open-pull-requests-limit",
        "labels",
    }
)
APPROVED_NESTED_KEYS = {
    "cooldown": frozenset({"default-days"}),
    "schedule": frozenset({"interval", "day", "time", "timezone"}),
}


class DependabotContractError(RuntimeError):
    """Raised when .github/dependabot.yml leaves the reviewed policy."""


@dataclass(frozen=True)
class DependabotContractResult:
    config_sha256: str
    ecosystems: tuple[str, ...]
    config_bytes: int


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


def _identity(value: os.stat_result) -> tuple[int, int, int, int]:
    return value.st_dev, value.st_ino, value.st_size, value.st_mtime_ns


def _read_regular_text(path: Path, root: Path) -> tuple[bytes, str]:
    github_directory = root / ".github"
    for candidate in (github_directory, path):
        try:
            before = candidate.lstat()
        except FileNotFoundError as error:
            raise DependabotContractError(
                f"{_display(candidate, root)}: required Dependabot authority path is missing."
            ) from error
        if stat.S_ISLNK(before.st_mode) or _is_link_like(candidate):
            raise DependabotContractError(
                f"{_display(candidate, root)}: symbolic links and junctions are forbidden."
            )
        if candidate == github_directory and not stat.S_ISDIR(before.st_mode):
            raise DependabotContractError(".github: authority parent must be a real directory.")
        if candidate == path and not stat.S_ISREG(before.st_mode):
            raise DependabotContractError(
                f"{_display(path, root)}: config must be a regular non-link file."
            )

    before = path.lstat()
    raw = path.read_bytes()
    after = path.lstat()
    if _identity(before) != _identity(after) or _is_link_like(path):
        raise DependabotContractError(
            f"{_display(path, root)}: config identity changed while it was read."
        )
    if not raw or len(raw) > MAX_CONFIG_BYTES:
        raise DependabotContractError(
            f"{_display(path, root)}: config size must be 1..{MAX_CONFIG_BYTES} bytes."
        )
    if raw.startswith(b"\xef\xbb\xbf"):
        raise DependabotContractError(f"{_display(path, root)}: UTF-8 BOM is forbidden.")
    if b"\r" in raw:
        raise DependabotContractError(f"{_display(path, root)}: CR bytes are forbidden; use LF only.")
    if b"\x00" in raw:
        raise DependabotContractError(f"{_display(path, root)}: NUL bytes are forbidden.")
    if not raw.endswith(b"\n"):
        raise DependabotContractError(f"{_display(path, root)}: final LF is required.")
    try:
        text = raw.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise DependabotContractError(
            f"{_display(path, root)}: config must be strict UTF-8."
        ) from error
    for number, line in enumerate(text.splitlines(), 1):
        if "\t" in line:
            raise DependabotContractError(f"{_display(path, root)}:{number}: tabs are forbidden.")
        if line.rstrip(" ") != line:
            raise DependabotContractError(
                f"{_display(path, root)}:{number}: trailing spaces are forbidden."
            )
    return raw, text


def _scalar(value: str, context: str) -> str:
    if not value.startswith(" ") or value.startswith("  ") or value[1:] == "":
        raise DependabotContractError(f"{context}: scalar requires exactly one separating space.")
    scalar = value[1:]
    if any(token in scalar for token in ("${{", "}}", "&", "*", "!", "<<:")):
        raise DependabotContractError(
            f"{context}: expressions, aliases, anchors, tags, and merge keys are forbidden."
        )
    return scalar


def _parse(text: str) -> dict[str, dict[str, object]]:
    lines = text.splitlines()
    if len(lines) < 3:
        raise DependabotContractError("Dependabot config is incomplete.")

    top_keys: set[str] = set()
    for number, line in enumerate(lines, 1):
        if not line or line.startswith(" "):
            continue
        match = TOP_LEVEL_KEY.fullmatch(line)
        if match is None:
            raise DependabotContractError(f"line {number}: invalid top-level YAML surface.")
        key = match.group("key")
        if key in top_keys:
            raise DependabotContractError(f"line {number}: duplicate YAML key {key!r}.")
        top_keys.add(key)
        if key not in {"version", "updates"}:
            raise DependabotContractError(f"line {number}: unknown top-level key {key!r}.")
    if top_keys != {"version", "updates"}:
        raise DependabotContractError("top-level keys must be exactly version and updates.")
    if lines[0] != "version: 2" or lines[1] != "updates:":
        raise DependabotContractError("version must be integer 2 followed by the updates sequence.")

    updates: dict[str, dict[str, object]] = {}
    index = 2
    while index < len(lines):
        if lines[index] == "":
            index += 1
            continue
        start = UPDATE_START.fullmatch(lines[index])
        if start is None:
            raise DependabotContractError(
                f"line {index + 1}: update entries must start with canonical package-ecosystem."
            )
        ecosystem = start.group("value")
        if ecosystem in updates:
            raise DependabotContractError(
                f"line {index + 1}: duplicate package ecosystem {ecosystem!r}."
            )
        if ecosystem not in EXPECTED_UPDATES:
            raise DependabotContractError(
                f"line {index + 1}: unreviewed package ecosystem {ecosystem!r}."
            )
        entry: dict[str, object] = {"package-ecosystem": ecosystem}
        update_keys = {"package-ecosystem"}
        index += 1
        while index < len(lines) and lines[index] != "" and UPDATE_START.fullmatch(lines[index]) is None:
            match = UPDATE_KEY.fullmatch(lines[index])
            if match is None:
                raise DependabotContractError(f"line {index + 1}: invalid update mapping surface.")
            key = match.group("key")
            if key in update_keys:
                raise DependabotContractError(f"line {index + 1}: duplicate YAML key {key!r}.")
            update_keys.add(key)
            if key in FORBIDDEN_OPTIONS:
                raise DependabotContractError(
                    f"line {index + 1}: unreviewed Dependabot option {key!r} is forbidden."
                )
            if key not in APPROVED_UPDATE_KEYS:
                raise DependabotContractError(f"line {index + 1}: unknown update key {key!r}.")
            if key in APPROVED_NESTED_KEYS:
                if match.group("value") != "":
                    raise DependabotContractError(
                        f"line {index + 1}: {key} must be a canonical nested mapping."
                    )
                nested: dict[str, str] = {}
                index += 1
                while index < len(lines):
                    nested_match = NESTED_KEY.fullmatch(lines[index])
                    if nested_match is None:
                        break
                    nested_key = nested_match.group("key")
                    if nested_key in nested:
                        raise DependabotContractError(
                            f"line {index + 1}: duplicate YAML key {nested_key!r}."
                        )
                    if nested_key not in APPROVED_NESTED_KEYS[key]:
                        raise DependabotContractError(
                            f"line {index + 1}: unknown {key} key {nested_key!r}."
                        )
                    nested[nested_key] = _scalar(
                        nested_match.group("value"), f"line {index + 1}"
                    )
                    index += 1
                entry[key] = nested
                continue
            entry[key] = _scalar(match.group("value"), f"line {index + 1}")
            index += 1
        updates[ecosystem] = entry

    if tuple(updates) != EXPECTED_ECOSYSTEMS:
        raise DependabotContractError(
            "package ecosystems must appear exactly once in reviewed nuget, github-actions, docker order."
        )
    for ecosystem, expected in EXPECTED_UPDATES.items():
        observed = dict(updates[ecosystem])
        observed.pop("package-ecosystem", None)
        if observed != expected:
            raise DependabotContractError(
                f"{ecosystem}: directory, disabled rebase strategy, seven-day cooldown, schedule, "
                "pull-request limit, or mandatory security-review label parity drifted from reviewed policy."
            )
    return updates


def validate(root: Path) -> DependabotContractResult:
    root = root.resolve()
    raw, text = _read_regular_text(root / CONFIG, root)
    updates = _parse(text)
    if text != EXPECTED_CONFIG:
        raise DependabotContractError(
            ".github/dependabot.yml must exactly match the reviewed canonical policy; "
            "comments, alternate YAML spellings, key reordering, and implicit defaults are forbidden."
        )
    return DependabotContractResult(
        config_sha256=hashlib.sha256(raw).hexdigest(),
        ecosystems=tuple(updates),
        config_bytes=len(raw),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        result = validate(args.repository_root)
    except (OSError, DependabotContractError) as error:
        print(f"GitHub Dependabot contract failed: {error}", file=sys.stderr)
        return 1
    print(
        "GitHub Dependabot contract passed: "
        f"ecosystems={','.join(result.ecosystems)}; bytes={result.config_bytes}; "
        f"sha256={result.config_sha256}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())