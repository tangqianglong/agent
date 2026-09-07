#!/usr/bin/env python3
"""Fail-closed Bash startup contract for the production release workflow jobs."""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import re
import sys
from dataclasses import dataclass
from pathlib import Path

WORKFLOW = Path(".github/workflows/release-image.yml")
LINT_SCRIPT = Path("tools/ci/lint_github_actions.sh")
RELEASE_GATE = Path("tools/ci/validate_release_production_gate.py")
VALIDATOR = Path("tools/ci/validate_release_workflow_shell_contract.py")
VALIDATOR_TESTS = Path("tools/ci/tests/test_release_workflow_shell_contract.py")
SHELL_DECLARATION = "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}"
TARGET_JOBS = {
    "quality-gate": (75, 45),
    "publish": (90, 20),
    "pushed-sandbox-production-gate": (60, 11),
    "sign": (40, 8),
    "promote": (20, 3),
}
JOBS_ROOT = re.compile(r"(?m)^jobs:\s*$")
JOB_HEADER = re.compile(r"(?m)^  ([A-Za-z0-9_-]+):\s*$")
RUN_DECLARATION = re.compile(r"(?m)^        run:")
SHELL_LINE = re.compile(r"(?m)^        shell:\s*(.*?)\s*$")
BASH_ENV_LINE = re.compile(r"(?m)^\s+BASH_ENV:\s*(.*?)\s*$")
ENV_LINE = re.compile(r"(?m)^\s+ENV:\s*(.*?)\s*$")


class ReleaseWorkflowShellContractError(RuntimeError):
    pass


@dataclass(frozen=True)
class ReleaseWorkflowShellContractResult:
    workflow_sha256: str
    jobs_sha256: str
    run_step_count: int
    shell_declaration_count: int
    integration_file_count: int


def _display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _read_regular_text(path: Path, root: Path) -> tuple[bytes, str]:
    display = _display(path, root)
    if path.is_symlink() or not path.is_file():
        raise ReleaseWorkflowShellContractError(
            f"{display} must be a regular non-link file."
        )
    raw = path.read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        raise ReleaseWorkflowShellContractError(f"{display} must not contain a UTF-8 BOM.")
    if b"\r" in raw:
        raise ReleaseWorkflowShellContractError(f"{display} must not contain CR bytes.")
    if b"\x00" in raw:
        raise ReleaseWorkflowShellContractError(f"{display} must not contain NUL bytes.")
    if not raw.endswith(b"\n"):
        raise ReleaseWorkflowShellContractError(f"{display} must end with a final LF.")
    try:
        return raw, raw.decode("utf-8")
    except UnicodeDecodeError as error:
        raise ReleaseWorkflowShellContractError(
            f"{display} must be canonical UTF-8: {error}."
        ) from error


def _read_jobs(source: str) -> dict[str, str]:
    root = JOBS_ROOT.search(source)
    if root is None:
        raise ReleaseWorkflowShellContractError("release-image is missing the jobs mapping.")
    matches = list(JOB_HEADER.finditer(source, root.end()))
    jobs: dict[str, str] = {}
    for index, match in enumerate(matches):
        job_id = match.group(1)
        if job_id in jobs:
            raise ReleaseWorkflowShellContractError(
                f"release-image contains duplicate job {job_id!r}."
            )
        end = matches[index + 1].start() if index + 1 < len(matches) else len(source)
        jobs[job_id] = source[match.start():end]
    return jobs


def _require_once(source: str, fragment: str, message: str) -> None:
    if source.count(fragment) != 1:
        raise ReleaseWorkflowShellContractError(message)


def validate(root: Path) -> ReleaseWorkflowShellContractResult:
    root = root.resolve()
    paths = (WORKFLOW, LINT_SCRIPT, RELEASE_GATE, VALIDATOR, VALIDATOR_TESTS)
    contents = {relative: _read_regular_text(root / relative, root) for relative in paths}
    workflow_raw, workflow = contents[WORKFLOW]
    lint = contents[LINT_SCRIPT][1]
    release_gate = contents[RELEASE_GATE][1]
    jobs = _read_jobs(workflow)

    reviewed_blocks: list[str] = []
    total_runs = 0
    total_shells = 0
    for job_id, (timeout_minutes, expected_runs) in TARGET_JOBS.items():
        job = jobs.get(job_id)
        if job is None:
            raise ReleaseWorkflowShellContractError(
                f"release-image is missing required job {job_id!r}."
            )
        _require_once(
            job,
            "    runs-on: ubuntu-24.04\n",
            f"{job_id} must remain pinned to ubuntu-24.04.",
        )
        _require_once(
            job,
            f"    timeout-minutes: {timeout_minutes}\n"
            "    defaults:\n"
            "      run:\n"
            "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
            f"{job_id} must retain the reviewed no-profile/no-rc fail-fast Bash default.",
        )
        if job.count("    defaults:\n") != 1:
            raise ReleaseWorkflowShellContractError(
                f"{job_id} must contain exactly one job-level defaults mapping."
            )
        shells = SHELL_LINE.findall(job)
        if shells != ["/usr/bin/bash --noprofile --norc -euo pipefail {0}"]:
            raise ReleaseWorkflowShellContractError(
                f"{job_id} must have exactly one hardened job-level shell and no step override; found {shells!r}."
            )
        bash_env = BASH_ENV_LINE.findall(job)
        posix_env = ENV_LINE.findall(job)
        if bash_env != ['""'] or posix_env != ['""']:
            raise ReleaseWorkflowShellContractError(
                f"{job_id} must clear BASH_ENV and ENV exactly once at the job boundary."
            )
        if "continue-on-error:" in job:
            raise ReleaseWorkflowShellContractError(
                f"{job_id} must not weaken release enforcement with continue-on-error."
            )
        run_count = len(RUN_DECLARATION.findall(job))
        if run_count != expected_runs:
            raise ReleaseWorkflowShellContractError(
                f"{job_id} reviewed run-step count drifted: expected {expected_runs}, found {run_count}."
            )
        total_runs += run_count
        total_shells += len(shells)
        reviewed_blocks.append(job)

    _require_once(
        lint,
        'release_workflow_shell_validator="${repository_root}/tools/ci/validate_release_workflow_shell_contract.py"\n',
        "lint_github_actions must bind the release workflow shell validator exactly once.",
    )
    _require_once(
        lint,
        '"${python_binary}" "${release_workflow_shell_validator}" "${repository_root}" \\\n'
        '  || fail "release workflow Bash startup contract rejected the workflows"\n',
        "lint_github_actions must invoke the release workflow shell validator fail closed.",
    )
    _require_once(
        release_gate,
        'RELEASE_WORKFLOW_SHELL_VALIDATOR = "validate_release_workflow_shell_contract.py"\n',
        "release production gate must bind the release workflow shell validator exactly once.",
    )
    _require_once(
        release_gate,
        "        validate_release_workflow_shell_contract(args.workflow.resolve().parents[2])\n",
        "release production gate must invoke the release workflow shell contract fail closed.",
    )

    jobs_sha = hashlib.sha256("".join(reviewed_blocks).encode("utf-8")).hexdigest()
    return ReleaseWorkflowShellContractResult(
        workflow_sha256=hashlib.sha256(workflow_raw).hexdigest(),
        jobs_sha256=jobs_sha,
        run_step_count=total_runs,
        shell_declaration_count=total_shells,
        integration_file_count=len(paths),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", nargs="?", default=".", type=Path)
    args = parser.parse_args()
    try:
        result = validate(args.root)
    except (OSError, ValueError, ReleaseWorkflowShellContractError) as error:
        print(f"Release workflow Bash startup contract failed: {error}", file=sys.stderr)
        return 1
    print("Release workflow Bash startup contract passed.")
    print(f"runSteps={result.run_step_count}")
    print(f"shells={result.shell_declaration_count}")
    print(f"integrationFiles={result.integration_file_count}")
    print(f"jobsSha256={result.jobs_sha256}")
    print(f"workflowSha256={result.workflow_sha256}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
