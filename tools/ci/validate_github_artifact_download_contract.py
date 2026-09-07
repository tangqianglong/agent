#!/usr/bin/env python3
"""Validate exact, fail-closed GitHub Actions artifact downloads."""

from __future__ import annotations

import argparse
import os
import re
import stat
import sys
from dataclasses import dataclass
from pathlib import Path, PurePosixPath

DOWNLOAD_ACTION = "actions/download-artifact"
DOWNLOAD_USE = re.compile(
    r"^(?P<indent> +)uses: +actions/download-artifact@(?P<reference>\S+) *$",
    re.ASCII,
)
IMMUTABLE_REFERENCE = re.compile(r"^[0-9a-f]{40}$", re.ASCII)
MAPPING_KEY = re.compile(r"^(?P<indent> +)(?P<key>[A-Za-z0-9_-]+):(?P<value>.*)$", re.ASCII)
REQUIRED_WITH_VALUES = {
    "digest-mismatch": "error",
    "merge-multiple": "false",
}
CROSS_RUN_KEYS = frozenset({"github-token", "repository", "run-id"})
RUNNER_TEMP_PREFIX = "${{ runner.temp }}/"


class ArtifactDownloadContractError(ValueError):
    """Raised when a production workflow download violates the reviewed contract."""


@dataclass(frozen=True)
class ArtifactDownloadStep:
    workflow: str
    line: int
    step_name: str
    selector_key: str
    selector_value: str
    destination: str
    action_reference: str
    cross_run: bool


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
        raise ArtifactDownloadContractError(f"{display}: workflow must not be a symbolic link or junction.")
    if not stat.S_ISREG(before.st_mode):
        raise ArtifactDownloadContractError(f"{display}: workflow must be a regular file.")
    payload = path.read_bytes()
    after = path.lstat()
    identity = lambda value: (value.st_dev, value.st_ino, value.st_size, value.st_mtime_ns)
    if identity(before) != identity(after) or _is_link_like(path):
        raise ArtifactDownloadContractError(f"{display}: workflow identity changed while it was read.")
    if payload.startswith(b"\xef\xbb\xbf") or b"\x00" in payload or b"\r" in payload:
        raise ArtifactDownloadContractError(f"{display}: workflow must be canonical UTF-8/LF text.")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise ArtifactDownloadContractError(f"{display}: workflow is not strict UTF-8.") from error


def _indent(line: str) -> int:
    return len(line) - len(line.lstrip(" "))


def _step_bounds(lines: list[str], download_index: int, uses_indent: int, display: str) -> tuple[int, int]:
    step_indent = uses_indent - 2
    if step_indent < 0:
        raise ArtifactDownloadContractError(f"{display}:{download_index + 1}: download action has invalid indentation.")
    prefix = " " * step_indent + "- "
    start = download_index
    while start >= 0 and not lines[start].startswith(prefix):
        start -= 1
    if start < 0 or not lines[start].startswith(prefix + "name:"):
        raise ArtifactDownloadContractError(
            f"{display}:{download_index + 1}: download action must be inside an explicitly named step."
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
    lines: list[str], start: int, end: int, uses_indent: int, display: str
) -> dict[str, str]:
    with_indexes = [index for index in range(start, end) if lines[index] == " " * uses_indent + "with:"]
    if len(with_indexes) != 1:
        raise ArtifactDownloadContractError(
            f"{display}:{start + 1}: download action step must contain exactly one with mapping."
        )
    values: dict[str, str] = {}
    expected_indent = uses_indent + 2
    for index in range(with_indexes[0] + 1, end):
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
            raise ArtifactDownloadContractError(
                f"{display}:{index + 1}: download with entry is not a canonical scalar key."
            )
        key = match.group("key")
        value = match.group("value").strip()
        if key in values:
            raise ArtifactDownloadContractError(f"{display}:{index + 1}: duplicate download with key: {key}.")
        values[key] = value
    return values


def _require_scalar(value: str, context: str) -> None:
    if not value or value in {"|", ">", "|-", ">-"}:
        raise ArtifactDownloadContractError(f"{context} must be an explicit scalar.")


def _validate_destination(value: str, context: str) -> None:
    _require_scalar(value, f"{context}: download path")
    if "\\" in value or any(character in value for character in "*?["):
        raise ArtifactDownloadContractError(f"{context}: download path must not contain backslashes or glob syntax.")
    if value.startswith(RUNNER_TEMP_PREFIX):
        relative = value[len(RUNNER_TEMP_PREFIX):]
    elif value.startswith("artifacts/"):
        relative = value
    else:
        raise ArtifactDownloadContractError(
            f"{context}: download path must be beneath artifacts/ or the runner.temp directory."
        )
    if not relative or relative.endswith("/"):
        raise ArtifactDownloadContractError(f"{context}: download path must name a dedicated destination directory.")
    parts = PurePosixPath(relative).parts
    if any(part in {"", ".", ".."} for part in parts):
        raise ArtifactDownloadContractError(f"{context}: download path must not contain dot segments.")


def _validate_workflow(path: Path, root: Path) -> list[ArtifactDownloadStep]:
    display = _display(path, root)
    text = _read_workflow(path, root)
    if "\t" in text:
        raise ArtifactDownloadContractError(f"{display}: tabs are forbidden in workflow YAML.")
    lines = text.splitlines()
    raw_occurrences = text.count(f"{DOWNLOAD_ACTION}@")
    steps: list[ArtifactDownloadStep] = []
    destinations: set[str] = set()

    for index, line in enumerate(lines):
        match = DOWNLOAD_USE.fullmatch(line)
        if match is None:
            continue
        uses_indent = len(match.group("indent"))
        start, end = _step_bounds(lines, index, uses_indent, display)
        step_name = lines[start].split(":", 1)[1].strip()
        _require_scalar(step_name, f"{display}:{start + 1}: download step name")
        reference = match.group("reference")
        if IMMUTABLE_REFERENCE.fullmatch(reference) is None:
            raise ArtifactDownloadContractError(
                f"{display}:{index + 1}: {DOWNLOAD_ACTION} must use a lower-case 40-character commit SHA."
            )
        values = _parse_with_mapping(lines, start, end, uses_indent, display)
        if "pattern" in values:
            raise ArtifactDownloadContractError(
                f"{display}:{start + 1}: pattern-based artifact download is forbidden; select one exact artifact."
            )
        selectors = [key for key in ("artifact-ids", "name") if key in values]
        if len(selectors) != 1:
            raise ArtifactDownloadContractError(
                f"{display}:{start + 1}: download must select exactly one artifact with artifact-ids or name."
            )
        selector_key = selectors[0]
        selector_value = values[selector_key]
        _require_scalar(selector_value, f"{display}:{start + 1}: {selector_key}")
        if selector_key == "artifact-ids" and "," in selector_value:
            raise ArtifactDownloadContractError(
                f"{display}:{start + 1}: artifact-ids must resolve to exactly one immutable artifact ID."
            )
        for key, expected in REQUIRED_WITH_VALUES.items():
            if values.get(key) != expected:
                raise ArtifactDownloadContractError(
                    f"{display}:{start + 1}: download {key} must be explicitly {expected}."
                )
        destination = values.get("path", "")
        _validate_destination(destination, f"{display}:{start + 1}")
        if destination in destinations:
            raise ArtifactDownloadContractError(
                f"{display}:{start + 1}: duplicate download destination in one workflow: {destination}."
            )
        destinations.add(destination)

        present_cross_run = CROSS_RUN_KEYS.intersection(values)
        if present_cross_run and present_cross_run != CROSS_RUN_KEYS:
            missing = ", ".join(sorted(CROSS_RUN_KEYS - present_cross_run))
            raise ArtifactDownloadContractError(
                f"{display}:{start + 1}: cross-run download identity is incomplete; missing {missing}."
            )
        cross_run = bool(present_cross_run)
        if cross_run:
            if values["github-token"] != "${{ github.token }}":
                raise ArtifactDownloadContractError(
                    f"{display}:{start + 1}: cross-run github-token must be exactly ${{{{ github.token }}}}."
                )
            if values["repository"] != "${{ github.repository }}":
                raise ArtifactDownloadContractError(
                    f"{display}:{start + 1}: cross-run repository must be exactly ${{{{ github.repository }}}}."
                )
            _require_scalar(values["run-id"], f"{display}:{start + 1}: run-id")

        steps.append(
            ArtifactDownloadStep(
                workflow=display,
                line=start + 1,
                step_name=step_name,
                selector_key=selector_key,
                selector_value=selector_value,
                destination=destination,
                action_reference=reference,
                cross_run=cross_run,
            )
        )

    if len(steps) != raw_occurrences:
        raise ArtifactDownloadContractError(
            f"{display}: found {raw_occurrences} raw {DOWNLOAD_ACTION} use(s) but parsed "
            f"{len(steps)} canonical step(s)."
        )
    return steps


def validate(root: Path) -> tuple[int, int]:
    root = root.resolve()
    workflow_root = root / ".github" / "workflows"
    if _is_link_like(workflow_root) or not workflow_root.is_dir():
        raise ArtifactDownloadContractError(".github/workflows must be a real directory.")
    entries = sorted(workflow_root.iterdir(), key=lambda value: value.name)
    if not entries:
        raise ArtifactDownloadContractError(".github/workflows contains no workflow files.")
    workflow_count = 0
    download_count = 0
    for path in entries:
        if path.suffix not in {".yml", ".yaml"}:
            raise ArtifactDownloadContractError(
                f"{_display(path, root)}: unexpected non-workflow entry in .github/workflows."
            )
        steps = _validate_workflow(path, root)
        workflow_count += 1
        download_count += len(steps)
    if download_count == 0:
        raise ArtifactDownloadContractError("production workflows contain no artifact downloads to validate.")
    return workflow_count, download_count


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository", nargs="?", default=Path(__file__).resolve().parents[2])
    arguments = parser.parse_args(argv)
    try:
        workflow_count, download_count = validate(Path(arguments.repository))
    except (ArtifactDownloadContractError, OSError) as error:
        print(f"GitHub artifact download contract failed: {error}", file=sys.stderr)
        return 1
    print(
        f"GitHub artifact download contract passed: {download_count} download(s) "
        f"across {workflow_count} workflow file(s)."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())