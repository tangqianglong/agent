#!/usr/bin/env python3
"""Fail-closed contract for the required C# CodeQL production SAST job."""

from __future__ import annotations

import argparse
import hashlib
import re
import sys
from dataclasses import dataclass
from pathlib import Path

WORKFLOW_DIRECTORY = Path(".github/workflows")
WORKFLOW = WORKFLOW_DIRECTORY / "production-ci.yml"
EXPECTED_WORKFLOW_FILES = (
    "attest-restricted-workspace-materialization-live-evidence.yml",
    "production-ci.yml",
    "publish-evaluation-fixture-registry.yml",
    "release-azure-key-vault-verifier-image.yml",
    "release-csi-probe-image.yml",
    "release-image.yml",
    "verify-azure-key-vault-release.yml",
)
CODEQL_SHA = "cdf488f595d80d6e07e03d4674febd5ab45fa938"
CODEQL_JOB_ID = "codeql-analysis"
REQUIRED_JOB_ID = "repository-production-gate"
EXPECTED_CODEQL_JOB = '''  codeql-analysis:
    name: CodeQL security analysis
    permissions:
      actions: read # Read workflow metadata required by CodeQL.
      contents: read # Check out the exact source revision only.
      security-events: write # Upload CodeQL SARIF results only.
    runs-on: ubuntu-24.04
    timeout-minutes: 45
    defaults:
      run:
        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}
    env:
      BASH_ENV: ""
      ENV: ""
      NUGET_PACKAGES: ${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-codeql-analysis/packages
      NUGET_HTTP_CACHE_PATH: ${{ github.workspace }}/.coding-agent-nuget-${{ github.run_id }}-${{ github.run_attempt }}-codeql-analysis/http-cache
    steps:
      - name: Check out source without credential persistence for CodeQL
        uses: actions/checkout@11d5960a326750d5838078e36cf38b85af677262
        with:
          persist-credentials: false

      - name: Validate repository text hygiene for CodeQL
        run: python3 tools/ci/validate_repository_text_hygiene.py .

      - name: Validate deterministic .NET SDK identity
        run: python3 tools/ci/validate_dotnet_sdk_identity.py .

      - name: Install .NET SDK for CodeQL
        uses: actions/setup-dotnet@67a3573c9a986a3f9c594539f4ab511d57bb3ce9
        with:
          global-json-file: global.json

      # v4.37.9, pinned to the immutable release commit published 2026-08-26.
      - name: Initialize CodeQL for C sharp
        uses: github/codeql-action/init@cdf488f595d80d6e07e03d4674febd5ab45fa938
        with:
          languages: csharp
          build-mode: manual
          queries: security-extended

      - name: Prepare fresh NuGet restore caches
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
          fi

      - name: Validate NuGet restore invocation boundary
        run: python3 tools/ci/validate_nuget_restore_boundary.py .

      - name: Restore for CodeQL
        run: dotnet restore CodingAgent.slnx --nologo --configfile NuGet.Config --locked-mode --no-http-cache

      - name: Build instrumented solution for CodeQL
        run: dotnet build CodingAgent.slnx --configuration Release --no-restore --nologo

      - name: Analyze and upload CodeQL SARIF
        uses: github/codeql-action/analyze@cdf488f595d80d6e07e03d4674febd5ab45fa938
        with:
          category: "/language:csharp"
          upload: true

'''
JOBS_ROOT = re.compile(r"(?m)^jobs:\s*$")
JOB_HEADER = re.compile(r"(?m)^  ([A-Za-z0-9_-]+):\s*$")
CODEQL_REFERENCE = re.compile(
    r"(?m)^\s*uses:\s*github/codeql-action/([^@\s]+)@([^\s#]+)\s*$"
)


class CodeQLContractError(RuntimeError):
    pass


@dataclass(frozen=True)
class CodeQLContractResult:
    workflow_sha256: str
    codeql_job_sha256: str
    codeql_sha: str
    workflow_file_count: int
    action_reference_count: int
    security_events_write_count: int


def _display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _is_link(path: Path) -> bool:
    if path.is_symlink():
        return True
    is_junction = getattr(path, "is_junction", None)
    return bool(is_junction and is_junction())


def _read_regular_text(path: Path, root: Path) -> tuple[bytes, str]:
    for candidate in (root / ".github", root / WORKFLOW_DIRECTORY, path):
        if _is_link(candidate):
            raise CodeQLContractError(
                f"{_display(candidate, root)}: links are forbidden in the CodeQL authority path."
            )
    if not path.is_file():
        raise CodeQLContractError(f"{_display(path, root)}: required regular file is missing.")
    raw = path.read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        raise CodeQLContractError(f"{_display(path, root)}: UTF-8 BOM is forbidden.")
    if b"\r" in raw:
        raise CodeQLContractError(f"{_display(path, root)}: CR bytes are forbidden.")
    if b"\x00" in raw:
        raise CodeQLContractError(f"{_display(path, root)}: NUL bytes are forbidden.")
    if not raw.endswith(b"\n"):
        raise CodeQLContractError(f"{_display(path, root)}: final LF is required.")
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as error:
        raise CodeQLContractError(f"{_display(path, root)}: workflow must be strict UTF-8.") from error
    for number, line in enumerate(text.splitlines(), 1):
        if "\t" in line:
            raise CodeQLContractError(f"{_display(path, root)}:{number}: tabs are forbidden.")
        if line.rstrip(" ") != line:
            raise CodeQLContractError(f"{_display(path, root)}:{number}: trailing spaces are forbidden.")
    return raw, text


def _read_jobs(workflow: str) -> dict[str, str]:
    roots = list(JOBS_ROOT.finditer(workflow))
    if len(roots) != 1:
        raise CodeQLContractError(
            f"production-ci must contain exactly one jobs root; observed {len(roots)}."
        )
    jobs_source = workflow[roots[0].end() + 1 :]
    unexpected_root = re.search(r"(?m)^[^\s#].*$", jobs_source)
    if unexpected_root:
        raise CodeQLContractError(
            f"production-ci contains a top-level key after jobs: {unexpected_root.group(0)!r}."
        )
    matches = list(JOB_HEADER.finditer(jobs_source))
    if not matches:
        raise CodeQLContractError("production-ci contains no jobs.")
    jobs: dict[str, str] = {}
    for index, match in enumerate(matches):
        end = matches[index + 1].start() if index + 1 < len(matches) else len(jobs_source)
        job_id = match.group(1)
        if job_id in jobs:
            raise CodeQLContractError(f"production-ci contains duplicate job {job_id!r}.")
        jobs[job_id] = jobs_source[match.start() : end]
    return jobs


def validate(root: Path) -> CodeQLContractResult:
    root = root.resolve()
    workflow_directory = root / WORKFLOW_DIRECTORY
    if _is_link(workflow_directory) or not workflow_directory.is_dir():
        raise CodeQLContractError(".github/workflows must be a regular non-link directory.")

    workflow_paths = sorted(
        (
            path
            for path in workflow_directory.iterdir()
            if path.suffix in {".yml", ".yaml"}
        ),
        key=lambda path: path.name,
    )
    observed_names = tuple(path.name for path in workflow_paths)
    if observed_names != EXPECTED_WORKFLOW_FILES:
        raise CodeQLContractError(
            "workflow inventory drifted; expected "
            f"{EXPECTED_WORKFLOW_FILES!r}, observed {observed_names!r}."
        )

    contents: dict[Path, tuple[bytes, str]] = {
        path: _read_regular_text(path, root) for path in workflow_paths
    }
    production_path = root / WORKFLOW
    production_raw, production = contents[production_path]
    jobs = _read_jobs(production)

    codeql_job = jobs.get(CODEQL_JOB_ID)
    if codeql_job is None:
        raise CodeQLContractError("production-ci is missing the required codeql-analysis job.")
    if codeql_job != EXPECTED_CODEQL_JOB:
        raise CodeQLContractError(
            "codeql-analysis does not exactly match the reviewed fail-closed manual-build contract."
        )

    references: list[tuple[str, str, str]] = []
    security_events_write_count = 0
    for path, (_, text) in contents.items():
        for action, reference in CODEQL_REFERENCE.findall(text):
            references.append((_display(path, root), action, reference))
        security_events_write_count += len(
            re.findall(r"(?m)^\s*security-events:\s*write(?:\s*#.*)?$", text)
        )
    expected_references = [
        (WORKFLOW.as_posix(), "init", CODEQL_SHA),
        (WORKFLOW.as_posix(), "analyze", CODEQL_SHA),
    ]
    if references != expected_references:
        raise CodeQLContractError(
            "repository CodeQL action references must be exactly immutable init/analyze references "
            f"in production-ci; observed {references!r}."
        )
    if "github/codeql-action/autobuild@" in "\n".join(text for _, text in contents.values()):
        raise CodeQLContractError("CodeQL autobuild is forbidden; the reviewed build must remain manual.")
    if security_events_write_count != 1:
        raise CodeQLContractError(
            "security-events: write must occur exactly once repository-wide inside codeql-analysis; "
            f"observed {security_events_write_count}."
        )
    if codeql_job.count("      security-events: write # Upload CodeQL SARIF results only.\n") != 1:
        raise CodeQLContractError("CodeQL SARIF upload permission escaped the reviewed job boundary.")

    required_job = jobs.get(REQUIRED_JOB_ID)
    if required_job is None:
        raise CodeQLContractError("production-ci is missing repository-production-gate.")
    required_fragments = (
        "      - codeql-analysis\n",
        "          CODEQL_ANALYSIS_RESULT: ${{ needs.codeql-analysis.result }}\n",
        "          if [[ \"${CODEQL_ANALYSIS_RESULT}\" != 'success' ]]; then\n",
        "            echo \"CodeQL security analysis must succeed; observed '${CODEQL_ANALYSIS_RESULT}'.\" >&2\n",
    )
    for fragment in required_fragments:
        if required_job.count(fragment) != 1:
            raise CodeQLContractError(
                "repository-production-gate must depend on and fail closed on CodeQL success; "
                f"invalid fragment {fragment.strip()!r}."
            )

    return CodeQLContractResult(
        workflow_sha256=hashlib.sha256(production_raw).hexdigest(),
        codeql_job_sha256=hashlib.sha256(codeql_job.encode("utf-8")).hexdigest(),
        codeql_sha=CODEQL_SHA,
        workflow_file_count=len(workflow_paths),
        action_reference_count=len(references),
        security_events_write_count=security_events_write_count,
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        result = validate(args.repository_root)
    except (OSError, CodeQLContractError) as error:
        print(f"GitHub CodeQL contract failed: {error}", file=sys.stderr)
        return 1
    print(
        "GitHub CodeQL contract passed: "
        f"actionSha={result.codeql_sha}; actions={result.action_reference_count}; "
        f"securityEventsWrite={result.security_events_write_count}; "
        f"workflowFiles={result.workflow_file_count}; "
        f"codeqlJobSha256={result.codeql_job_sha256}; "
        f"workflowSha256={result.workflow_sha256}."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
