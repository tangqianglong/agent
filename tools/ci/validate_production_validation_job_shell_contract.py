#!/usr/bin/env python3
"""Fail-closed Bash startup contract for the production validation artifact producer job."""

from __future__ import annotations

import argparse
import hashlib
import re
import sys
from dataclasses import dataclass
from pathlib import Path

WORKFLOW = Path(".github/workflows/production-ci.yml")
LINT_SCRIPT = Path("tools/ci/lint_github_actions.sh")
RELEASE_GATE = Path("tools/ci/validate_release_production_gate.py")
VALIDATOR = Path("tools/ci/validate_production_validation_job_shell_contract.py")
VALIDATOR_TESTS = Path("tools/ci/tests/test_production_validation_job_shell_contract.py")
JOB_ID = "test-build-scan"
HARDENED_JOB_BOUNDARY = '''    timeout-minutes: 75
    defaults:
      run:
        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}
    env:
      BASH_ENV: ""
      ENV: ""
      NUGET_PACKAGES: ${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-test-build-scan/packages
'''
VALIDATION_STEP = '''      - name: Validate production validation Bash startup contract
        run: |
          python3 tools/ci/validate_production_validation_job_shell_contract.py .
          python3 -m unittest tools.ci.tests.test_production_validation_job_shell_contract
'''
JOBS_ROOT = re.compile(r"(?m)^jobs:\s*$")
JOB_HEADER = re.compile(r"(?m)^  ([A-Za-z0-9_-]+):\s*$")
SHELL_DECLARATION = "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}"


class ProductionValidationShellContractError(RuntimeError):
    pass


@dataclass(frozen=True)
class ProductionValidationShellContractResult:
    workflow_sha256: str
    job_sha256: str
    run_step_count: int
    shell_declaration_count: int
    integration_file_count: int


def _display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _is_link(path: Path) -> bool:
    return path.is_symlink()


def _read_regular_text(path: Path, root: Path) -> tuple[bytes, str]:
    display = _display(path, root)
    if _is_link(path) or not path.is_file():
        raise ProductionValidationShellContractError(
            f"{display} must be a regular non-link file."
        )
    raw = path.read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        raise ProductionValidationShellContractError(f"{display} must not contain a UTF-8 BOM.")
    if b"\r" in raw:
        raise ProductionValidationShellContractError(f"{display} must not contain CR bytes.")
    if b"\x00" in raw:
        raise ProductionValidationShellContractError(f"{display} must not contain NUL bytes.")
    if not raw.endswith(b"\n"):
        raise ProductionValidationShellContractError(f"{display} must end with a final LF.")
    try:
        return raw, raw.decode("utf-8")
    except UnicodeDecodeError as error:
        raise ProductionValidationShellContractError(
            f"{display} must be canonical UTF-8: {error}."
        ) from error


def _read_jobs(source: str) -> dict[str, str]:
    root = JOBS_ROOT.search(source)
    if root is None:
        raise ProductionValidationShellContractError("production-ci is missing the jobs mapping.")
    matches = list(JOB_HEADER.finditer(source, root.end()))
    jobs: dict[str, str] = {}
    for index, match in enumerate(matches):
        job_id = match.group(1)
        if job_id in jobs:
            raise ProductionValidationShellContractError(
                f"production-ci contains duplicate job {job_id!r}."
            )
        end = matches[index + 1].start() if index + 1 < len(matches) else len(source)
        jobs[job_id] = source[match.start():end]
    return jobs


def _require_once(source: str, fragment: str, message: str) -> None:
    if source.count(fragment) != 1:
        raise ProductionValidationShellContractError(message)


def validate(root: Path) -> ProductionValidationShellContractResult:
    root = root.resolve()
    paths = (WORKFLOW, LINT_SCRIPT, RELEASE_GATE, VALIDATOR, VALIDATOR_TESTS)
    contents: dict[Path, tuple[bytes, str]] = {
        relative: _read_regular_text(root / relative, root) for relative in paths
    }
    workflow_raw, workflow = contents[WORKFLOW]
    lint = contents[LINT_SCRIPT][1]
    release_gate = contents[RELEASE_GATE][1]
    jobs = _read_jobs(workflow)
    job = jobs.get(JOB_ID)
    if job is None:
        raise ProductionValidationShellContractError(
            "production-ci is missing the required test-build-scan job."
        )

    _require_once(
        job,
        "    permissions:\n      contents: read\n    outputs:\n",
        "test-build-scan permissions must remain the reviewed contents-read-only boundary.",
    )
    _require_once(
        job,
        "    runs-on: ubuntu-24.04\n",
        "test-build-scan must remain pinned to ubuntu-24.04.",
    )
    _require_once(
        job,
        HARDENED_JOB_BOUNDARY,
        "test-build-scan must keep the exact no-profile/no-rc Bash startup boundary before its environment.",
    )
    if job.count("    defaults:\n") != 1:
        raise ProductionValidationShellContractError(
            "test-build-scan must declare exactly one job-level run default."
        )
    shell_declarations = re.findall(r"(?m)^\s+shell:\s*.*$", job)
    if shell_declarations != [SHELL_DECLARATION]:
        raise ProductionValidationShellContractError(
            "test-build-scan must have exactly one hardened job-level shell declaration and no step-level overrides; "
            f"observed {shell_declarations!r}."
        )
    startup_environment = re.findall(r'(?m)^\s+(?:BASH_ENV|ENV):.*$', job)
    if startup_environment != ['      BASH_ENV: ""', '      ENV: ""']:
        raise ProductionValidationShellContractError(
            "test-build-scan must clear BASH_ENV and ENV exactly once at job scope with no step override; "
            f"observed {startup_environment!r}."
        )
    if re.search(r"(?m)^    continue-on-error:", job):
        raise ProductionValidationShellContractError(
            "test-build-scan must not suppress job failure with continue-on-error."
        )
    _require_once(
        job,
        VALIDATION_STEP,
        "test-build-scan must execute the shell contract validator and its mutation suite.",
    )
    run_step_count = len(re.findall(r"(?m)^        run:", job))
    if run_step_count < 60:
        raise ProductionValidationShellContractError(
            f"test-build-scan unexpectedly contains only {run_step_count} repository-controlled run steps."
        )

    lint_fragments = (
        'production_validation_shell_validator="${repository_root}/tools/ci/validate_production_validation_job_shell_contract.py"\n',
        '[[ -f "${production_validation_shell_validator}" && ! -L "${production_validation_shell_validator}" ]] \\\n  || fail "production validation job shell validator must be a regular non-symlink file"\n',
        '"${python_binary}" "${production_validation_shell_validator}" "${repository_root}" \\\n  || fail "production validation job Bash startup contract rejected the workflows"\n',
    )
    for fragment in lint_fragments:
        _require_once(
            lint,
            fragment,
            "lint_github_actions.sh must fail closed through the production validation shell validator.",
        )

    release_fragments = (
        'PRODUCTION_VALIDATION_SHELL_VALIDATOR = "validate_production_validation_job_shell_contract.py"\n',
        "def validate_production_validation_shell_contract(root: Path) -> None:\n",
        "        validate_production_validation_shell_contract(args.workflow.resolve().parents[2])\n",
        "Production validation job shell contract rejected production-ci",
    )
    for fragment in release_fragments:
        _require_once(
            release_gate,
            fragment,
            "validate_release_production_gate.py must fail closed through the production validation shell contract.",
        )

    return ProductionValidationShellContractResult(
        workflow_sha256=hashlib.sha256(workflow_raw).hexdigest(),
        job_sha256=hashlib.sha256(job.encode("utf-8")).hexdigest(),
        run_step_count=run_step_count,
        shell_declaration_count=len(shell_declarations),
        integration_file_count=len(paths),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        result = validate(args.repository_root)
    except (OSError, ProductionValidationShellContractError) as error:
        print(f"Production validation job Bash startup contract failed: {error}", file=sys.stderr)
        return 1
    print(
        "Production validation job Bash startup contract passed: "
        f"runSteps={result.run_step_count}; shells={result.shell_declaration_count}; "
        f"integrationFiles={result.integration_file_count}; jobSha256={result.job_sha256}; "
        f"workflowSha256={result.workflow_sha256}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
