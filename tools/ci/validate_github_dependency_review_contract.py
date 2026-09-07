#!/usr/bin/env python3
"""Fail-closed contract for pull-request dependency vulnerability and license review."""

from __future__ import annotations

import argparse
import hashlib
import re
import sys
from dataclasses import dataclass
from pathlib import Path

WORKFLOW = Path(".github/workflows/production-ci.yml")
ACTION_SHA = "a1d282b36b6f3519aa1f3fc636f609c47dddb294"
ACTION_REFERENCE = f"actions/dependency-review-action@{ACTION_SHA}"
EXPECTED_ACTION_JOB = f'''  dependency-review:
    name: Reject vulnerable dependency additions
    if: github.event_name == 'pull_request'
    runs-on: ubuntu-24.04
    timeout-minutes: 10
    permissions:
      contents: read # Query only dependency metadata for the pull request.
    outputs:
      invalid-license-changes: ${{{{ steps.dependency_review.outputs.invalid-license-changes }}}}
    steps:
      # v5.0.0, pinned to an immutable commit; this job never executes pull-request code.
      - name: Review pull request dependency changes
        id: dependency_review
        uses: actions/dependency-review-action@a1d282b36b6f3519aa1f3fc636f609c47dddb294
        with:
          repo-token: ${{{{ github.token }}}}
          vulnerability-check: true
          license-check: true
          allow-licenses: Apache-2.0, MIT
          fail-on-severity: low
          fail-on-scopes: unknown, runtime, development
          warn-only: false
          comment-summary-in-pr: never
          retry-on-snapshot-warnings: false
          show-openssf-scorecard: false

'''
EXPECTED_LICENSE_JOB = '''  dependency-license-admission:
    name: Reject missing or unresolved dependency licenses
    needs: dependency-review
    if: >-
      github.event_name == 'pull_request' &&
      needs.dependency-review.result == 'success'
    permissions: {}
    runs-on: ubuntu-24.04
    timeout-minutes: 5
    steps:
      - name: Enforce dependency license admission
        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}
        env:
          BASH_ENV: ""
          ENV: ""
          INVALID_LICENSE_CHANGES: ${{ needs.dependency-review.outputs.invalid-license-changes }}
        run: |
          /usr/bin/python3 -I -S - <<'PY'
          import json
          import os

          raw = os.environ.get("INVALID_LICENSE_CHANGES")
          if raw is None or raw == "":
              raise SystemExit("Dependency Review did not emit invalid-license-changes.")
          if len(raw.encode("utf-8")) > 262144:
              raise SystemExit("Dependency Review invalid-license-changes exceeds 262144 bytes.")
          def reject_duplicate_members(pairs):
              seen = set()
              result = {}
              for name, value in pairs:
                  if name in seen:
                      raise ValueError("duplicate JSON member")
                  seen.add(name)
                  result[name] = value
              return result

          try:
              payload = json.loads(raw, object_pairs_hook=reject_duplicate_members)
          except (json.JSONDecodeError, ValueError):
              raise SystemExit("Dependency Review emitted malformed or duplicate-member invalid-license-changes JSON.")
          expected = {"unlicensed", "unresolved", "forbidden"}
          if type(payload) is not dict or set(payload) != expected:
              raise SystemExit("Dependency Review invalid-license-changes must contain exactly unlicensed, unresolved, and forbidden arrays.")
          populated = []
          for category in ("unlicensed", "unresolved", "forbidden"):
              changes = payload[category]
              if type(changes) is not list:
                  raise SystemExit(f"Dependency Review invalid-license-changes field {category!r} must be an array.")
              if changes:
                  populated.append(f"{category}={len(changes)}")
          if populated:
              raise SystemExit("Dependency Review rejected dependency license changes: " + ", ".join(populated))
          print("Dependency Review license admission passed with no invalid license changes.")
          PY

'''
JOBS_ROOT = re.compile(r"(?m)^jobs:\s*$")
JOB_HEADER = re.compile(r"(?m)^  ([A-Za-z0-9_-]+):\s*$")


class DependencyReviewContractError(RuntimeError):
    pass


@dataclass(frozen=True)
class DependencyReviewContractResult:
    workflow_sha256: str
    action_job_sha256: str
    license_job_sha256: str
    action_sha: str


def _display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _read_regular_text(path: Path, root: Path) -> tuple[bytes, str]:
    for candidate in (root / ".github", root / ".github/workflows", path):
        if candidate.is_symlink():
            raise DependencyReviewContractError(
                f"{_display(candidate, root)}: symlinks are forbidden in the dependency-review authority path."
            )
    if not path.is_file():
        raise DependencyReviewContractError(
            f"{_display(path, root)}: required workflow must be a regular non-symlink file."
        )
    raw = path.read_bytes()
    if not raw or len(raw) > 2 * 1024 * 1024:
        raise DependencyReviewContractError(
            f"{_display(path, root)}: workflow size is outside the accepted boundary."
        )
    if raw.startswith(b"\xef\xbb\xbf"):
        raise DependencyReviewContractError(f"{_display(path, root)}: UTF-8 BOM is forbidden.")
    if b"\r" in raw:
        raise DependencyReviewContractError(f"{_display(path, root)}: CR bytes are forbidden.")
    if b"\x00" in raw:
        raise DependencyReviewContractError(f"{_display(path, root)}: NUL bytes are forbidden.")
    if not raw.endswith(b"\n"):
        raise DependencyReviewContractError(f"{_display(path, root)}: final LF is required.")
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as error:
        raise DependencyReviewContractError(
            f"{_display(path, root)}: workflow must be strict UTF-8."
        ) from error
    for number, line in enumerate(text.splitlines(), 1):
        if "\t" in line:
            raise DependencyReviewContractError(
                f"{_display(path, root)}:{number}: tabs are forbidden."
            )
        if line.rstrip(" ") != line:
            raise DependencyReviewContractError(
                f"{_display(path, root)}:{number}: trailing spaces are forbidden."
            )
    return raw, text


def _read_jobs(workflow: str) -> dict[str, str]:
    roots = list(JOBS_ROOT.finditer(workflow))
    if len(roots) != 1:
        raise DependencyReviewContractError(
            f"production-ci must contain exactly one jobs root; observed {len(roots)}."
        )
    jobs_source = workflow[roots[0].end() + 1 :]
    unexpected_root = re.search(r"(?m)^[^\s#].*$", jobs_source)
    if unexpected_root:
        raise DependencyReviewContractError(
            f"production-ci contains a top-level key after jobs: {unexpected_root.group(0)!r}."
        )
    matches = list(JOB_HEADER.finditer(jobs_source))
    if not matches:
        raise DependencyReviewContractError("production-ci contains no jobs.")
    jobs: dict[str, str] = {}
    for index, match in enumerate(matches):
        end = matches[index + 1].start() if index + 1 < len(matches) else len(jobs_source)
        name = match.group(1)
        if name in jobs:
            raise DependencyReviewContractError(f"production-ci contains duplicate job {name!r}.")
        jobs[name] = jobs_source[match.start() : end]
    return jobs


def validate(root: Path) -> DependencyReviewContractResult:
    root = root.resolve()
    workflow_path = root / WORKFLOW
    raw, workflow = _read_regular_text(workflow_path, root)

    if len(re.findall(r"(?m)^  pull_request:\s*$", workflow)) != 1:
        raise DependencyReviewContractError(
            "production-ci must expose exactly one pull_request trigger for dependency review."
        )
    if re.search(r"(?m)^  pull_request_target:\s*$", workflow):
        raise DependencyReviewContractError(
            "pull_request_target is forbidden for the dependency-review authority."
        )

    jobs = _read_jobs(workflow)
    action_job = jobs.get("dependency-review")
    if action_job is None:
        raise DependencyReviewContractError("production-ci is missing the dependency-review job.")
    if action_job != EXPECTED_ACTION_JOB:
        raise DependencyReviewContractError(
            "dependency-review producer job does not exactly match the reviewed fail-closed contract."
        )
    license_job = jobs.get("dependency-license-admission")
    if license_job is None:
        raise DependencyReviewContractError(
            "production-ci is missing the dependency-license-admission job."
        )
    if license_job != EXPECTED_LICENSE_JOB:
        raise DependencyReviewContractError(
            "dependency-license-admission consumer job does not exactly match the reviewed isolated fail-closed contract."
        )

    references = re.findall(
        r"(?m)^\s*uses:\s*(actions/dependency-review-action@[^\s#]+)\s*$",
        workflow,
    )
    if references != [ACTION_REFERENCE]:
        raise DependencyReviewContractError(
            "production-ci must contain exactly one immutable dependency-review action reference."
        )

    return DependencyReviewContractResult(
        workflow_sha256=hashlib.sha256(raw).hexdigest(),
        action_job_sha256=hashlib.sha256(action_job.encode("utf-8")).hexdigest(),
        license_job_sha256=hashlib.sha256(license_job.encode("utf-8")).hexdigest(),
        action_sha=ACTION_SHA,
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        result = validate(args.repository_root)
    except (OSError, DependencyReviewContractError) as error:
        print(f"GitHub dependency review contract failed: {error}", file=sys.stderr)
        return 1
    print(
        "GitHub dependency review contract passed: "
        f"action={result.action_sha}; actionJobSha256={result.action_job_sha256}; "
        f"licenseJobSha256={result.license_job_sha256}; "
        f"workflowSha256={result.workflow_sha256}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
