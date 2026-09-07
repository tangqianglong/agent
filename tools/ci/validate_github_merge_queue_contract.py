#!/usr/bin/env python3
"""Fail-closed GitHub merge-queue and required-check aggregation contract."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from dataclasses import dataclass
from pathlib import Path

WORKFLOW_DIRECTORY = Path(".github/workflows")
WORKFLOW = WORKFLOW_DIRECTORY / "production-ci.yml"
EXPECTED_TRIGGER = '''on:
  push:
    branches: ["**"]
  pull_request:
  merge_group:
    types: [checks_requested]
  workflow_dispatch:
'''
EXPECTED_CONCURRENCY = '''concurrency:
  group: production-ci-${{ github.ref }}
  cancel-in-progress: ${{ github.event_name != 'merge_group' }}
'''
VALIDATION_JOB_ID = "test-build-scan"
VALIDATION_JOB_NAME = "Repository production validation"
REQUIRED_JOB_ID = "repository-production-gate"
REQUIRED_JOB_NAME = "Repository production gate"
EXPECTED_REQUIRED_JOB = '''  repository-production-gate:
    name: Repository production gate
    needs:
      - test-build-scan
      - codeql-analysis
      - dependency-review
      - dependency-license-admission
    if: ${{ always() }}
    permissions: {}
    runs-on: ubuntu-24.04
    timeout-minutes: 5
    steps:
      - name: Enforce production result matrix
        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}
        env:
          BASH_ENV: ""
          ENV: ""
          EVENT_NAME: ${{ github.event_name }}
          TEST_BUILD_SCAN_RESULT: ${{ needs.test-build-scan.result }}
          CODEQL_ANALYSIS_RESULT: ${{ needs.codeql-analysis.result }}
          DEPENDENCY_REVIEW_RESULT: ${{ needs.dependency-review.result }}
          DEPENDENCY_LICENSE_ADMISSION_RESULT: ${{ needs.dependency-license-admission.result }}
        run: |
          set -euo pipefail
          if [[ "${TEST_BUILD_SCAN_RESULT}" != 'success' ]]; then
            echo "Repository production validation must succeed; observed '${TEST_BUILD_SCAN_RESULT}'." >&2
            exit 1
          fi
          if [[ "${CODEQL_ANALYSIS_RESULT}" != 'success' ]]; then
            echo "CodeQL security analysis must succeed; observed '${CODEQL_ANALYSIS_RESULT}'." >&2
            exit 1
          fi
          case "${EVENT_NAME}" in
            pull_request)
              expected_dependency_review_result='success'
              expected_dependency_license_admission_result='success'
              ;;
            push|merge_group|workflow_dispatch)
              expected_dependency_review_result='skipped'
              expected_dependency_license_admission_result='skipped'
              ;;
            *)
              echo "Unsupported production-ci event '${EVENT_NAME}'." >&2
              exit 1
              ;;
          esac
          if [[ "${DEPENDENCY_REVIEW_RESULT}" != "${expected_dependency_review_result}" ]]; then
            echo "Dependency Review must be '${expected_dependency_review_result}' for '${EVENT_NAME}'; observed '${DEPENDENCY_REVIEW_RESULT}'." >&2
            exit 1
          fi
          if [[ "${DEPENDENCY_LICENSE_ADMISSION_RESULT}" != "${expected_dependency_license_admission_result}" ]]; then
            echo "Dependency license admission must be '${expected_dependency_license_admission_result}' for '${EVENT_NAME}'; observed '${DEPENDENCY_LICENSE_ADMISSION_RESULT}'." >&2
            exit 1
          fi
          echo "Production result matrix accepted for '${EVENT_NAME}'."

'''
JOBS_ROOT = re.compile(r"(?m)^jobs:\s*$")
JOB_HEADER = re.compile(r"(?m)^  ([A-Za-z0-9_-]+):\s*$")
TOP_LEVEL = re.compile(r"(?m)^(?P<name>[A-Za-z_][A-Za-z0-9_-]*):(?:\s.*)?$")


class MergeQueueContractError(RuntimeError):
    pass


@dataclass(frozen=True)
class MergeQueueContractResult:
    workflow_sha256: str
    required_job_sha256: str
    required_job_name: str
    workflow_file_count: int
    job_name_count: int


def _display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _read_regular_text(path: Path, root: Path) -> tuple[bytes, str]:
    for candidate in (root / ".github", root / ".github/workflows", path):
        if candidate.is_symlink():
            raise MergeQueueContractError(
                f"{_display(candidate, root)}: symlinks are forbidden in the merge-queue authority path."
            )
    if not path.is_file():
        raise MergeQueueContractError(
            f"{_display(path, root)}: required workflow must be a regular non-symlink file."
        )
    raw = path.read_bytes()
    if not raw or len(raw) > 2 * 1024 * 1024:
        raise MergeQueueContractError(
            f"{_display(path, root)}: workflow size is outside the accepted boundary."
        )
    if raw.startswith(b"\xef\xbb\xbf"):
        raise MergeQueueContractError(f"{_display(path, root)}: UTF-8 BOM is forbidden.")
    if b"\r" in raw:
        raise MergeQueueContractError(f"{_display(path, root)}: CR bytes are forbidden.")
    if b"\x00" in raw:
        raise MergeQueueContractError(f"{_display(path, root)}: NUL bytes are forbidden.")
    if not raw.endswith(b"\n"):
        raise MergeQueueContractError(f"{_display(path, root)}: final LF is required.")
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as error:
        raise MergeQueueContractError(
            f"{_display(path, root)}: workflow must be strict UTF-8."
        ) from error
    for number, line in enumerate(text.splitlines(), 1):
        if "\t" in line:
            raise MergeQueueContractError(
                f"{_display(path, root)}:{number}: tabs are forbidden."
            )
        if line.rstrip(" ") != line:
            raise MergeQueueContractError(
                f"{_display(path, root)}:{number}: trailing spaces are forbidden."
            )
    return raw, text


def _top_level_block(workflow: str, name: str) -> str:
    matches = list(TOP_LEVEL.finditer(workflow))
    selected = [index for index, match in enumerate(matches) if match.group("name") == name]
    if len(selected) != 1:
        raise MergeQueueContractError(
            f"production-ci must contain exactly one top-level {name!r} block; observed {len(selected)}."
        )
    index = selected[0]
    end = matches[index + 1].start() if index + 1 < len(matches) else len(workflow)
    return workflow[matches[index].start() : end].rstrip("\n") + "\n"


def _read_jobs(workflow: str, label: str = "production-ci") -> dict[str, str]:
    roots = list(JOBS_ROOT.finditer(workflow))
    if len(roots) != 1:
        raise MergeQueueContractError(
            f"{label} must contain exactly one jobs root; observed {len(roots)}."
        )
    source = workflow[roots[0].end() + 1 :]
    unexpected_root = re.search(r"(?m)^[^\s#].*$", source)
    if unexpected_root:
        raise MergeQueueContractError(
            f"{label} contains a top-level key after jobs: {unexpected_root.group(0)!r}."
        )
    matches = list(JOB_HEADER.finditer(source))
    jobs: dict[str, str] = {}
    for index, match in enumerate(matches):
        end = matches[index + 1].start() if index + 1 < len(matches) else len(source)
        name = match.group(1)
        if name in jobs:
            raise MergeQueueContractError(f"{label} contains duplicate job {name!r}.")
        jobs[name] = source[match.start() : end]
    return jobs


def _workflow_files(root: Path) -> list[Path]:
    directory = root / WORKFLOW_DIRECTORY
    if directory.is_symlink() or not directory.is_dir():
        raise MergeQueueContractError(
            f"{_display(directory, root)}: workflow directory must be a regular non-symlink directory."
        )
    files: list[Path] = []
    for candidate in sorted(directory.iterdir(), key=lambda item: item.name):
        if candidate.suffix.lower() not in {".yml", ".yaml"}:
            continue
        if candidate.is_symlink() or not candidate.is_file():
            raise MergeQueueContractError(
                f"{_display(candidate, root)}: workflow authorities must be regular non-symlink files."
            )
        files.append(candidate)
    if not files:
        raise MergeQueueContractError("the repository must contain at least one workflow file.")
    return files


def _static_job_display_name(job_id: str, job: str, label: str) -> str:
    matches = re.findall(r"(?m)^    name:\s*(.*?)\s*$", job)
    if not matches:
        return job_id
    if len(matches) != 1:
        raise MergeQueueContractError(
            f"{label} job {job_id!r} must contain at most one job-level name."
        )
    scalar = matches[0]
    if not scalar:
        raise MergeQueueContractError(f"{label} job {job_id!r} has an empty job name.")
    if "${{" in scalar:
        raise MergeQueueContractError(
            f"{label} job {job_id!r} uses a dynamic job name; repository-wide required-check uniqueness requires a static literal."
        )
    if scalar.startswith("'"):
        if len(scalar) < 2 or not scalar.endswith("'"):
            raise MergeQueueContractError(f"{label} job {job_id!r} has a malformed quoted job name.")
        value = scalar[1:-1].replace("''", "'")
    elif scalar.startswith('"'):
        try:
            value = json.loads(scalar)
        except json.JSONDecodeError as error:
            raise MergeQueueContractError(
                f"{label} job {job_id!r} has a malformed quoted job name."
            ) from error
        if not isinstance(value, str):
            raise MergeQueueContractError(f"{label} job {job_id!r} must use a string job name.")
    else:
        if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9 ._()/+:,@-]*", scalar):
            raise MergeQueueContractError(
                f"{label} job {job_id!r} uses an ambiguous job-name scalar; use a static plain or quoted string."
            )
        value = scalar
    if not value or "\n" in value or "\r" in value:
        raise MergeQueueContractError(f"{label} job {job_id!r} has an invalid job name.")
    return value


def _validate_required_name_repository_wide(root: Path) -> tuple[int, int]:
    observations: list[tuple[str, str]] = []
    workflow_files = _workflow_files(root)
    job_name_count = 0
    for path in workflow_files:
        _, workflow = _read_regular_text(path, root)
        label = _display(path, root)
        jobs = _read_jobs(workflow, label)
        for job_id, job in jobs.items():
            job_name_count += 1
            display_name = _static_job_display_name(job_id, job, label)
            if display_name == REQUIRED_JOB_NAME:
                observations.append((label, job_id))
    expected = [(WORKFLOW.as_posix(), REQUIRED_JOB_ID)]
    if observations != expected:
        rendered = ", ".join(f"{path}:{job_id}" for path, job_id in observations) or "none"
        raise MergeQueueContractError(
            f"the required-check name {REQUIRED_JOB_NAME!r} must be globally unique across all workflow jobs and owned only by {expected[0][0]}:{expected[0][1]}; observed {rendered}."
        )
    return len(workflow_files), job_name_count


def _validate_repository_validation_job(job: str) -> None:
    job_name_matches = re.findall(r"(?m)^    name:\s*(.*?)\s*$", job)
    if job_name_matches != [VALIDATION_JOB_NAME]:
        raise MergeQueueContractError(
            "the repository validation job must expose its reviewed non-required name exactly once."
        )
    for pattern, label in (
        (r"(?m)^    if:", "job-level if"),
        (r"(?m)^    continue-on-error:", "job-level continue-on-error"),
    ):
        if re.search(pattern, job):
            raise MergeQueueContractError(
                f"the repository validation job contains forbidden event gating or error suppression: {label}."
            )
    for forbidden in (
        "github.event.pull_request",
        "github.head_ref",
        "github.base_ref",
    ):
        if forbidden in job:
            raise MergeQueueContractError(
                f"the repository validation job contains PR-only context: {forbidden!r}."
            )
    permission_blocks = re.findall(r"(?m)^    permissions:\n((?:^      [^\n]*\n)+)", job)
    if permission_blocks != ["      contents: read\n"]:
        raise MergeQueueContractError(
            "the repository validation job must retain exactly one contents: read permission block."
        )
    if len(re.findall(r"(?m)^    runs-on: ubuntu-24\.04$", job)) != 1:
        raise MergeQueueContractError(
            "the repository validation job must use ubuntu-24.04 exactly once."
        )
    if len(re.findall(r"(?m)^    timeout-minutes: 75$", job)) != 1:
        raise MergeQueueContractError(
            "the repository validation job must retain the 75-minute hard timeout."
        )


def validate(root: Path) -> MergeQueueContractResult:
    root = root.resolve()
    raw, workflow = _read_regular_text(root / WORKFLOW, root)

    if "pull_request_target:" in workflow:
        raise MergeQueueContractError("pull_request_target is forbidden in production-ci.")
    if _top_level_block(workflow, "on") != EXPECTED_TRIGGER:
        raise MergeQueueContractError(
            "production-ci triggers must exactly enable push, pull_request, merge_group/checks_requested, and workflow_dispatch."
        )
    if _top_level_block(workflow, "concurrency") != EXPECTED_CONCURRENCY:
        raise MergeQueueContractError(
            "production-ci concurrency must cancel superseded ordinary runs but never cancel an in-progress merge_group run."
        )

    jobs = _read_jobs(workflow)
    validation_job = jobs.get(VALIDATION_JOB_ID)
    if validation_job is None:
        raise MergeQueueContractError(
            f"production-ci is missing repository validation job {VALIDATION_JOB_ID!r}."
        )
    _validate_repository_validation_job(validation_job)

    required_job = jobs.get(REQUIRED_JOB_ID)
    if required_job is None:
        raise MergeQueueContractError(f"production-ci is missing required job {REQUIRED_JOB_ID!r}.")
    if required_job != EXPECTED_REQUIRED_JOB:
        raise MergeQueueContractError(
            "the aggregate required job must exactly preserve reviewed needs, always execution, empty permissions, local result matrix, runner, and timeout."
        )
    if workflow.count(f"    name: {REQUIRED_JOB_NAME}\n") != 1:
        raise MergeQueueContractError(
            "the stable aggregate required-check name must appear exactly once in production-ci."
        )

    workflow_file_count, job_name_count = _validate_required_name_repository_wide(root)

    dependency_review = jobs.get("dependency-review", "")
    if dependency_review.count("    if: github.event_name == 'pull_request'\n") != 1:
        raise MergeQueueContractError(
            "dependency-review must remain exactly pull_request-only when merge_group is enabled."
        )

    return MergeQueueContractResult(
        workflow_sha256=hashlib.sha256(raw).hexdigest(),
        required_job_sha256=hashlib.sha256(required_job.encode("utf-8")).hexdigest(),
        required_job_name=REQUIRED_JOB_NAME,
        workflow_file_count=workflow_file_count,
        job_name_count=job_name_count,
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        result = validate(args.repository_root)
    except (OSError, MergeQueueContractError) as error:
        print(f"GitHub merge queue contract failed: {error}", file=sys.stderr)
        return 1
    print(
        "GitHub merge queue contract passed: "
        f"requiredJob={result.required_job_name}; "
        f"requiredJobSha256={result.required_job_sha256}; "
        f"workflowFiles={result.workflow_file_count}; "
        f"jobNames={result.job_name_count}; "
        f"workflowSha256={result.workflow_sha256}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
