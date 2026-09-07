#!/usr/bin/env python3
"""Validate metadata-bound, least-privilege GitHub Actions artifact deletion jobs."""

from __future__ import annotations

import argparse
import hashlib
import os
import re
import stat
import sys
from dataclasses import dataclass
from pathlib import Path

WORKFLOW = Path(".github/workflows/production-ci.yml")
JOB_HEADER = re.compile(r"^  [A-Za-z0-9_-]+:\s*$", re.ASCII)
CANONICAL_SHA256 = re.compile(r"^[0-9a-f]{64}$", re.ASCII)


class ArtifactCleanupContractError(ValueError):
    """Raised when a destructive artifact cleanup job drifts from review."""


@dataclass(frozen=True)
class CleanupSpec:
    job: str
    attestation_job: str
    step_name: str
    id_output: str
    digest_output: str
    prefix: str
    permission_comment: str
    job_sha256: str


SPECS = (
    CleanupSpec(
        job="cleanup-event-archive-restore-staging",
        attestation_job="attest-event-archive-restore",
        step_name="Verify metadata and delete Event archive restore staging artifact",
        id_output="event_archive_restore_staging_artifact_id",
        digest_output="event_archive_restore_staging_artifact_digest",
        prefix="event-archive-restore-staging",
        permission_comment="Delete only the metadata-bound event-archive restore staging artifact.",
        job_sha256="cad1e777198fb93407f43646d7efb2f75a0bb66700d73ec0c38ec2f1680c1c49",
    ),
    CleanupSpec(
        job="cleanup-llm-token-reservation-recovery-staging",
        attestation_job="attest-llm-token-reservation-recovery",
        step_name="Verify metadata and delete LLM recovery staging artifact",
        id_output="llm_token_reservation_recovery_staging_artifact_id",
        digest_output="llm_token_reservation_recovery_staging_artifact_digest",
        prefix="llm-token-reservation-recovery-staging",
        permission_comment="Delete only the metadata-bound token-reservation recovery staging artifact.",
        job_sha256="8cd6fc36eb736e89d50c54ce3d9ab4784cfd795d0e593cabebc49efff18cf446",
    ),
)


def _is_link_like(path: Path) -> bool:
    if path.is_symlink():
        return True
    is_junction = getattr(os.path, "isjunction", None)
    return bool(is_junction is not None and is_junction(path))


def _read_regular_utf8_lf(path: Path, root: Path) -> str:
    display = path.relative_to(root).as_posix()
    before = path.lstat()
    if stat.S_ISLNK(before.st_mode) or _is_link_like(path):
        raise ArtifactCleanupContractError(f"{display}: workflow must not be a symbolic link or junction.")
    if not stat.S_ISREG(before.st_mode):
        raise ArtifactCleanupContractError(f"{display}: workflow must be a regular file.")
    payload = path.read_bytes()
    after = path.lstat()
    identity = lambda value: (value.st_dev, value.st_ino, value.st_size, value.st_mtime_ns)
    if identity(before) != identity(after) or _is_link_like(path):
        raise ArtifactCleanupContractError(f"{display}: workflow identity changed while it was read.")
    if not payload or len(payload) > 2_000_000:
        raise ArtifactCleanupContractError(f"{display}: workflow is empty or exceeds the reviewed size ceiling.")
    if payload.startswith(b"\xef\xbb\xbf") or b"\x00" in payload or b"\r" in payload:
        raise ArtifactCleanupContractError(f"{display}: workflow must be canonical UTF-8/LF text without BOM or NUL.")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise ArtifactCleanupContractError(f"{display}: workflow is not strict UTF-8.") from error


def _extract_job(workflow: str, job_name: str) -> str:
    header = f"  {job_name}:\n"
    if workflow.count(header) != 1:
        raise ArtifactCleanupContractError(f"{WORKFLOW.as_posix()}: expected exactly one {job_name} job.")
    start = workflow.index(header)
    search_start = start + len(header)
    end = len(workflow)
    offset = search_start
    for line in workflow[search_start:].splitlines(keepends=True):
        if JOB_HEADER.fullmatch(line.rstrip("\n")):
            end = offset
            break
        offset += len(line)
    return workflow[start:end]


def _require_once(source: str, fragment: str, context: str) -> None:
    count = source.count(fragment)
    if count != 1:
        raise ArtifactCleanupContractError(f"{context}: expected exactly one reviewed fragment: {fragment!r}; found {count}.")


def _reject(source: str, fragment: str, context: str) -> None:
    if fragment in source:
        raise ArtifactCleanupContractError(f"{context}: forbidden fragment present: {fragment!r}.")


def _validate_job(job: str, spec: CleanupSpec) -> None:
    context = f"{WORKFLOW.as_posix()}:{spec.job}"
    observed_sha256 = hashlib.sha256(job.encode("utf-8")).hexdigest()
    if CANONICAL_SHA256.fullmatch(spec.job_sha256) is None or observed_sha256 != spec.job_sha256:
        raise ArtifactCleanupContractError(
            f"{context}: reviewed full-job SHA-256 drifted; expected {spec.job_sha256}, observed {observed_sha256}."
        )

    required = (
        f"  {spec.job}:\n",
        f"      - {spec.attestation_job}\n",
        f"      needs.test-build-scan.outputs.{spec.id_output} != '' &&\n",
        f"      needs.test-build-scan.outputs.{spec.digest_output} != ''\n",
        "    runs-on: ubuntu-24.04\n",
        "    timeout-minutes: 5\n",
        f"      actions: write # {spec.permission_comment}\n",
        f"      - name: {spec.step_name}\n",
        "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
        "          BASH_ENV: \"\"\n",
        "          ENV: \"\"\n",
        "          GH_TOKEN: ${{ github.token }}\n",
        f"          STAGING_ARTIFACT_ID: ${{{{ needs.test-build-scan.outputs.{spec.id_output} }}}}\n",
        f"          STAGING_ARTIFACT_DIGEST: ${{{{ needs.test-build-scan.outputs.{spec.digest_output} }}}}\n",
        f"          EXPECTED_ARTIFACT_PREFIX: {spec.prefix}\n",
        "          /usr/bin/python3 -I -S - <<'PY'\n",
        '          if api_url != "https://api.github.com":\n',
        '          if re.fullmatch(r"[1-9][0-9]{0,19}", artifact_id) is None:\n',
        '          if re.fullmatch(r"[0-9a-f]{64}", artifact_digest) is None:\n',
        "          opener = build_opener(ProxyHandler({}), HTTPSHandler(context=tls_context), NoRedirectHandler())\n",
        '          metadata_request = Request(endpoint, headers=headers, method="GET")\n',
        '              metadata = json.loads(body.decode("utf-8"), object_pairs_hook=reject_duplicate_members)\n',
        '              or metadata["id"] != int(artifact_id)\n',
        '              or metadata.get("name") != expected_name\n',
        '              or metadata.get("digest") != expected_digest\n',
        '              or workflow_run["id"] != int(run_id)\n',
        '              or workflow_run.get("head_sha") != source_sha\n',
        '              or workflow_run["repository_id"] != int(repository_id)\n',
        '              or workflow_run["head_repository_id"] != int(repository_id)\n',
        '          delete_request = Request(endpoint, headers=headers, method="DELETE")\n',
        "                  if response.status != 204 or response.read(1):\n",
        "          PY\n",
    )
    for fragment in required:
        _require_once(job, fragment, context)

    if job.count("      - name: ") != 1:
        raise ArtifactCleanupContractError(f"{context}: destructive cleanup job must contain exactly one named step.")
    if job.count("method=\"DELETE\"") != 1 or job.count("method=\"GET\"") != 1:
        raise ArtifactCleanupContractError(f"{context}: cleanup must perform one metadata GET before one DELETE.")
    if job.index('method="GET"') >= job.index('method="DELETE"'):
        raise ArtifactCleanupContractError(f"{context}: metadata GET must precede DELETE.")
    run_index = job.index("        run: |\n")
    run_block = job[run_index:]
    _reject(run_block, "${{", context)
    for forbidden in (
        "uses:",
        "continue-on-error:",
        "contents: read",
        "id-token: write",
        "attestations: write",
        "secrets.",
        "--request DELETE",
        "curl ",
        "ProxyHandler()",
        "ssl._create_unverified_context",
    ):
        _reject(job, forbidden, context)


def validate(repository_root: Path) -> tuple[int, int]:
    root = repository_root.resolve(strict=True)
    if _is_link_like(repository_root) or not root.is_dir():
        raise ArtifactCleanupContractError("repository root must be a real non-link directory.")
    workflow_directory = root / ".github" / "workflows"
    if _is_link_like(workflow_directory) or not workflow_directory.is_dir():
        raise ArtifactCleanupContractError(".github/workflows must be a real non-link directory.")
    entries = sorted(workflow_directory.iterdir(), key=lambda value: value.name)
    if not entries:
        raise ArtifactCleanupContractError("workflow directory contains no files.")
    workflows: dict[Path, str] = {}
    for path in entries:
        if path.suffix not in {".yml", ".yaml"}:
            raise ArtifactCleanupContractError(f"unexpected workflow entry: {path.name}.")
        workflows[path] = _read_regular_utf8_lf(path, root)

    production_path = root / WORKFLOW
    if production_path not in workflows:
        raise ArtifactCleanupContractError(f"required workflow is missing: {WORKFLOW.as_posix()}.")
    production = workflows[production_path]
    jobs = {spec.job: _extract_job(production, spec.job) for spec in SPECS}
    for spec in SPECS:
        _validate_job(jobs[spec.job], spec)

    all_workflows = "\n".join(workflows.values())
    if all_workflows.count("      actions: write") != len(SPECS):
        raise ArtifactCleanupContractError("actions: write must exist only in the two reviewed cleanup jobs.")
    if all_workflows.count('method="DELETE"') != len(SPECS):
        raise ArtifactCleanupContractError("artifact DELETE operations must exist only in the two reviewed cleanup jobs.")
    outside = production
    for job in jobs.values():
        outside = outside.replace(job, "", 1)
    for forbidden in ("      actions: write", 'method="DELETE"', "--request DELETE"):
        if forbidden in outside:
            raise ArtifactCleanupContractError(f"unreviewed destructive workflow operation found: {forbidden!r}.")
    return len(workflows), len(jobs)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path.cwd())
    arguments = parser.parse_args()
    try:
        workflow_count, cleanup_count = validate(arguments.repository_root)
    except (ArtifactCleanupContractError, OSError) as error:
        print(f"GitHub artifact cleanup contract failed: {error}", file=sys.stderr)
        return 1
    print(
        f"GitHub artifact cleanup contract passed: {cleanup_count} metadata-bound destructive job(s) "
        f"across {workflow_count} workflow file(s)."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
