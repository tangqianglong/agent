#!/usr/bin/env python3
"""Validate immutable, rerun-isolated, retention- and path-bounded artifact uploads."""

from __future__ import annotations

import argparse
import os
import re
import stat
import sys
from dataclasses import dataclass
from pathlib import Path

UPLOAD_ACTION = "actions/upload-artifact"
UPLOAD_USE = re.compile(
    r"^(?P<indent> +)uses: +actions/upload-artifact@(?P<reference>\S+) *$",
    re.ASCII,
)
IMMUTABLE_REFERENCE = re.compile(r"^[0-9a-f]{40}$", re.ASCII)
MAPPING_KEY = re.compile(r"^(?P<indent> +)(?P<key>[A-Za-z0-9_-]+):(?P<value>.*)$", re.ASCII)
REQUIRED_WITH_VALUES = {
    "if-no-files-found": "error",
    "include-hidden-files": "false",
    "overwrite": "false",
}
RUN_ID_EXPRESSION = "${{ github.run_id }}"
RUN_ATTEMPT_EXPRESSION = "${{ github.run_attempt }}"
APPROVED_RETENTION_DAYS = frozenset({"1", "14", "30", "90"})
REPOSITORY_ARTIFACT_PREFIX = "artifacts/"
RUNNER_TEMP_PREFIX = "${{ runner.temp }}/"
CANONICAL_PATH_BLOCK = "|"
BLOCK_SCALAR_MARKERS = frozenset({"|", "|-", ">", ">-"})
SAFE_PATH_SEGMENT = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*$", re.ASCII)
MAX_UPLOAD_PATHS = 16
MAX_UPLOAD_PATH_LENGTH = 240


class ArtifactUploadContractError(ValueError):
    """Raised when a production workflow upload violates the reviewed contract."""


@dataclass(frozen=True)
class ArtifactUploadStep:
    workflow: str
    line: int
    step_name: str
    artifact_name: str
    action_reference: str
    retention_days: int
    artifact_paths: tuple[str, ...]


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


def _read_workflow(path: Path, root: Path) -> str:
    display = _display(path, root)
    before = path.lstat()
    if stat.S_ISLNK(before.st_mode) or _is_link_like(path):
        raise ArtifactUploadContractError(f"{display}: workflow must not be a symbolic link or junction.")
    if not stat.S_ISREG(before.st_mode):
        raise ArtifactUploadContractError(f"{display}: workflow must be a regular file.")
    payload = path.read_bytes()
    after = path.lstat()
    identity = lambda value: (value.st_dev, value.st_ino, value.st_size, value.st_mtime_ns)
    if identity(before) != identity(after) or _is_link_like(path):
        raise ArtifactUploadContractError(f"{display}: workflow identity changed while it was read.")
    if payload.startswith(b"\xef\xbb\xbf") or b"\x00" in payload or b"\r" in payload:
        raise ArtifactUploadContractError(f"{display}: workflow must be canonical UTF-8/LF text.")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise ArtifactUploadContractError(f"{display}: workflow is not strict UTF-8.") from error


def _indent(line: str) -> int:
    return len(line) - len(line.lstrip(" "))


def _step_bounds(lines: list[str], upload_index: int, uses_indent: int, display: str) -> tuple[int, int]:
    step_indent = uses_indent - 2
    if step_indent < 0:
        raise ArtifactUploadContractError(f"{display}:{upload_index + 1}: upload action has invalid indentation.")
    prefix = " " * step_indent + "- "
    start = upload_index
    while start >= 0 and not lines[start].startswith(prefix):
        start -= 1
    if start < 0:
        raise ArtifactUploadContractError(f"{display}:{upload_index + 1}: upload action is not inside a named step.")
    if not lines[start].startswith(prefix + "name:"):
        raise ArtifactUploadContractError(
            f"{display}:{upload_index + 1}: upload action step must have an explicit name before uses."
        )

    end = start + 1
    while end < len(lines):
        stripped = lines[end].strip()
        if stripped:
            indentation = _indent(lines[end])
            if indentation < step_indent or (indentation == step_indent and lines[end].startswith(prefix)):
                break
        end += 1
    return start, end


def _parse_with_mapping(
    lines: list[str],
    start: int,
    end: int,
    uses_indent: int,
    display: str,
) -> dict[str, str]:
    with_indexes = [
        index
        for index in range(start, end)
        if lines[index] == " " * uses_indent + "with:"
    ]
    if len(with_indexes) != 1:
        raise ArtifactUploadContractError(
            f"{display}:{start + 1}: upload action step must contain exactly one with mapping."
        )
    with_index = with_indexes[0]
    values: dict[str, str] = {}
    expected_indent = uses_indent + 2
    for index in range(with_index + 1, end):
        line = lines[index]
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        indentation = _indent(line)
        if indentation <= uses_indent:
            break
        if indentation != expected_indent:
            continue
        match = MAPPING_KEY.fullmatch(line)
        if match is None:
            raise ArtifactUploadContractError(
                f"{display}:{index + 1}: upload with entry is not a canonical scalar key."
            )
        key = match.group("key")
        value = match.group("value").strip()
        if key in values:
            raise ArtifactUploadContractError(f"{display}:{index + 1}: duplicate upload with key: {key}.")
        values[key] = value
    return values


def _validate_upload_path_entry(value: str, display: str, line: int) -> str:
    if not value or value != value.strip():
        raise ArtifactUploadContractError(
            f"{display}:{line}: upload path entries must be non-empty canonical scalars without edge whitespace."
        )
    if len(value) > MAX_UPLOAD_PATH_LENGTH:
        raise ArtifactUploadContractError(
            f"{display}:{line}: upload path exceeds the reviewed {MAX_UPLOAD_PATH_LENGTH}-character limit."
        )
    if value.startswith(REPOSITORY_ARTIFACT_PREFIX):
        suffix = value[len(REPOSITORY_ARTIFACT_PREFIX):]
    elif value.startswith(RUNNER_TEMP_PREFIX):
        suffix = value[len(RUNNER_TEMP_PREFIX):]
    else:
        raise ArtifactUploadContractError(
            f"{display}:{line}: upload path must be scoped beneath artifacts/ or ${{{{ runner.temp }}}}/."
        )
    if suffix.endswith("/"):
        suffix = suffix[:-1]
    if not suffix:
        raise ArtifactUploadContractError(
            f"{display}:{line}: upload path must name a bounded child beneath its approved root."
        )
    segments = suffix.split("/")
    if any(SAFE_PATH_SEGMENT.fullmatch(segment) is None for segment in segments):
        raise ArtifactUploadContractError(
            f"{display}:{line}: upload path contains traversal, glob, expression, hidden, or noncanonical segments."
        )
    return value


def _parse_upload_paths(
    lines: list[str],
    start: int,
    end: int,
    uses_indent: int,
    display: str,
    values: dict[str, str],
) -> tuple[str, ...]:
    path_value = values.get("path")
    if path_value is None:
        raise ArtifactUploadContractError(f"{display}:{start + 1}: upload path is required.")
    expected_indent = uses_indent + 2
    path_prefix = " " * expected_indent + "path:"
    path_indexes = [
        index for index in range(start, end)
        if lines[index].startswith(path_prefix)
        and MAPPING_KEY.fullmatch(lines[index]) is not None
        and MAPPING_KEY.fullmatch(lines[index]).group("key") == "path"
    ]
    if len(path_indexes) != 1:
        raise ArtifactUploadContractError(f"{display}:{start + 1}: upload must contain exactly one path key.")
    path_index = path_indexes[0]
    path_line = path_index + 1
    if lines[path_index] != f"{path_prefix} {path_value}":
        raise ArtifactUploadContractError(
            f"{display}:{path_line}: upload path declaration must use one canonical space and no trailing whitespace."
        )
    entries: list[str]
    if path_value == CANONICAL_PATH_BLOCK:
        entries = []
        content_indent = expected_indent + 2
        cursor = path_index + 1
        while cursor < end:
            line = lines[cursor]
            if not line.strip():
                raise ArtifactUploadContractError(
                    f"{display}:{cursor + 1}: upload path literal block must not contain blank lines."
                )
            indentation = _indent(line)
            if indentation <= expected_indent:
                break
            if indentation != content_indent or line.lstrip().startswith("#"):
                raise ArtifactUploadContractError(
                    f"{display}:{cursor + 1}: upload path literal block entries require exact canonical indentation."
                )
            entries.append(line[content_indent:])
            cursor += 1
        if not entries:
            raise ArtifactUploadContractError(f"{display}:{path_line}: upload path literal block must not be empty.")
    elif path_value in BLOCK_SCALAR_MARKERS or not path_value:
        raise ArtifactUploadContractError(
            f"{display}:{path_line}: upload path must be a scalar or canonical literal block using |."
        )
    else:
        entries = [path_value]
        cursor = path_index + 1
        while cursor < end:
            line = lines[cursor]
            if not line.strip():
                cursor += 1
                continue
            if _indent(line) > expected_indent:
                raise ArtifactUploadContractError(
                    f"{display}:{cursor + 1}: scalar upload path must not have nested content."
                )
            break
    if len(entries) > MAX_UPLOAD_PATHS:
        raise ArtifactUploadContractError(
            f"{display}:{path_line}: upload path list exceeds the reviewed {MAX_UPLOAD_PATHS}-entry limit."
        )
    validated = tuple(_validate_upload_path_entry(entry, display, path_line) for entry in entries)
    if len(set(validated)) != len(validated):
        raise ArtifactUploadContractError(f"{display}:{path_line}: duplicate upload path entry.")
    roots = {
        REPOSITORY_ARTIFACT_PREFIX if entry.startswith(REPOSITORY_ARTIFACT_PREFIX) else RUNNER_TEMP_PREFIX
        for entry in validated
    }
    if len(roots) != 1:
        raise ArtifactUploadContractError(
            f"{display}:{path_line}: one upload must not mix repository artifacts and runner.temp paths."
        )
    normalized = [entry.rstrip("/") for entry in validated]
    if len(set(normalized)) != len(normalized):
        raise ArtifactUploadContractError(
            f"{display}:{path_line}: duplicate upload path entry after trailing-slash normalization."
        )
    for left_index, left in enumerate(normalized):
        for right in normalized[left_index + 1:]:
            if left.startswith(f"{right}/") or right.startswith(f"{left}/"):
                raise ArtifactUploadContractError(
                    f"{display}:{path_line}: upload path entries must not overlap as ancestor and descendant."
                )
    return validated


def _validate_workflow(path: Path, root: Path) -> list[ArtifactUploadStep]:
    display = _display(path, root)
    text = _read_workflow(path, root)
    if "\t" in text:
        raise ArtifactUploadContractError(f"{display}: tabs are forbidden in workflow YAML.")
    lines = text.splitlines()
    raw_occurrences = text.count(f"{UPLOAD_ACTION}@")
    steps: list[ArtifactUploadStep] = []
    artifact_names: set[str] = set()

    for index, line in enumerate(lines):
        match = UPLOAD_USE.fullmatch(line)
        if match is None:
            continue
        uses_indent = len(match.group("indent"))
        start, end = _step_bounds(lines, index, uses_indent, display)
        step_name = lines[start].split(":", 1)[1].strip()
        if not step_name or step_name in {"|", ">", "|-", ">-"}:
            raise ArtifactUploadContractError(f"{display}:{start + 1}: upload step name must be a scalar.")
        reference = match.group("reference")
        if IMMUTABLE_REFERENCE.fullmatch(reference) is None:
            raise ArtifactUploadContractError(
                f"{display}:{index + 1}: {UPLOAD_ACTION} must use a lower-case 40-character commit SHA."
            )
        values = _parse_with_mapping(lines, start, end, uses_indent, display)
        artifact_name = values.get("name", "")
        if not artifact_name or artifact_name in {"|", ">", "|-", ">-"}:
            raise ArtifactUploadContractError(
                f"{display}:{start + 1}: upload artifact name must be an explicit scalar."
            )
        if artifact_name.count(RUN_ID_EXPRESSION) != 1:
            raise ArtifactUploadContractError(
                f"{display}:{start + 1}: artifact name must bind github.run_id exactly once."
            )
        if artifact_name.count(RUN_ATTEMPT_EXPRESSION) != 1:
            raise ArtifactUploadContractError(
                f"{display}:{start + 1}: artifact name must bind github.run_attempt exactly once for rerun isolation."
            )
        if artifact_name in artifact_names:
            raise ArtifactUploadContractError(
                f"{display}:{start + 1}: duplicate upload artifact name in one workflow: {artifact_name}."
            )
        artifact_names.add(artifact_name)
        for key, expected in REQUIRED_WITH_VALUES.items():
            if values.get(key) != expected:
                raise ArtifactUploadContractError(
                    f"{display}:{start + 1}: upload {key} must be explicitly {expected}."
                )
        retention_value = values.get("retention-days", "")
        if retention_value not in APPROVED_RETENTION_DAYS:
            approved = ", ".join(sorted(APPROVED_RETENTION_DAYS, key=int))
            raise ArtifactUploadContractError(
                f"{display}:{start + 1}: upload retention-days must be one of the reviewed tiers: {approved}."
            )
        artifact_paths = _parse_upload_paths(lines, start, end, uses_indent, display, values)
        steps.append(
            ArtifactUploadStep(
                workflow=display,
                line=start + 1,
                step_name=step_name,
                artifact_name=artifact_name,
                action_reference=reference,
                retention_days=int(retention_value),
                artifact_paths=artifact_paths,
            )
        )

    if len(steps) != raw_occurrences:
        raise ArtifactUploadContractError(
            f"{display}: found {raw_occurrences} upload-artifact occurrence(s) but parsed {len(steps)} canonical step(s)."
        )
    return steps


def validate(repository_root: Path) -> tuple[int, int]:
    root = repository_root.resolve(strict=True)
    if _is_link_like(repository_root) or not root.is_dir():
        raise ArtifactUploadContractError("Repository root must be a non-link directory.")
    workflow_root = root / ".github" / "workflows"
    if _is_link_like(workflow_root) or not workflow_root.is_dir():
        raise ArtifactUploadContractError(".github/workflows must be a non-link directory.")
    workflows = sorted((*workflow_root.glob("*.yml"), *workflow_root.glob("*.yaml")))
    if not workflows:
        raise ArtifactUploadContractError("No GitHub Actions workflow files were found.")

    uploads: list[ArtifactUploadStep] = []
    for workflow in workflows:
        uploads.extend(_validate_workflow(workflow, root))
    if not uploads:
        raise ArtifactUploadContractError("No actions/upload-artifact steps were found.")
    return len(workflows), len(uploads)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Validate immutable, run-attempt-isolated, retention- and path-bounded upload-artifact steps in every workflow."
    )
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path.cwd())
    args = parser.parse_args()
    try:
        workflow_count, upload_count = validate(args.repository_root)
        print(
            "GitHub artifact upload contract passed: "
            f"{upload_count} upload(s) across {workflow_count} workflow file(s)."
        )
        return 0
    except (OSError, ArtifactUploadContractError) as error:
        print(f"GitHub artifact upload contract failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())