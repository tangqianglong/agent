#!/usr/bin/env python3
"""Fail-closed GitHub/Sigstore provenance contract for restricted-workspace live evidence."""
from __future__ import annotations

import datetime as dt
import hashlib
import json
import os
import re
import stat
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any, Callable, NamedTuple

POLICY_PATH = "deploy/observability/restricted-workspace-materialization-live-attestation-policy.json"
LIVE_POLICY_PATH = "deploy/observability/restricted-workspace-materialization-live-acceptance-policy.json"
SIGNER_WORKFLOW_PATH = ".github/workflows/attest-restricted-workspace-materialization-live-evidence.yml"
EVIDENCE_NAME = "restricted-workspace-materialization-live-evidence.json"
SIDECAR_NAME = EVIDENCE_NAME + ".sha256"
BUNDLE_NAME = "restricted-workspace-materialization-live-evidence.attestation-bundle.json"
POLICY_SCHEMA = "coding-agent-restricted-workspace-materialization-live-attestation-policy/v1"
GH_PATH = Path("/usr/local/bin/gh")
GH_VERSION = "2.97.0"
GH_SHA256 = "141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409"
OIDC_ISSUER = "https://token.actions.githubusercontent.com"
SIGNER_ENVIRONMENT = "production-restricted-workspace-materialization-live-evidence"
SIGNER_RUNNER = "ubuntu-24.04"
HARDENED_BASH_SHELL = "/usr/bin/bash --noprofile --norc -euo pipefail {0}"
HARDENED_BASH_JOB_BOUNDARY = (
    "    defaults:\n"
    "      run:\n"
    f"        shell: {HARDENED_BASH_SHELL}\n"
    "    env:\n"
    '      BASH_ENV: ""\n'
    '      ENV: ""\n'
    "    steps:\n"
)
PREDICATE_SUFFIX = "/attestations/restricted-workspace-materialization-live-evidence/v1"
MAX_EVIDENCE_BYTES = 2 * 1024 * 1024
MAX_BUNDLE_BYTES = 16 * 1024 * 1024
MAX_OUTPUT_BYTES = 2 * 1024 * 1024
MAX_STDERR_BYTES = 64 * 1024
STATUS = "repository/local contract passed; live production acceptance pending"
SHA256 = re.compile(r"^[0-9a-f]{64}$")
COMMIT = re.compile(r"^[0-9a-f]{40}$")
REPOSITORY = re.compile(r"^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}$")
REF = re.compile(r"^refs/(?:heads|tags)/[A-Za-z0-9][A-Za-z0-9._/-]{0,254}$")


class ProvenanceExpectations(NamedTuple):
    repository: str
    signer_workflow: str
    signer_digest: str
    source_ref: str
    source_digest: str
    predicate_type: str


class ContractError(ValueError):
    pass


def fail(message: str) -> None:
    raise ContractError(message)


def _object_pairs(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            fail(f"JSON contains duplicate key {key!r}.")
        result[key] = value
    return result


def parse_json(data: bytes | str, context: str) -> Any:
    if isinstance(data, bytes):
        try:
            source = data.decode("utf-8")
        except UnicodeDecodeError as error:
            raise ContractError(f"{context} must be UTF-8.") from error
    else:
        source = data
    if "\x00" in source:
        fail(f"{context} contains a NUL byte.")
    try:
        return json.loads(source, object_pairs_hook=_object_pairs)
    except json.JSONDecodeError as error:
        raise ContractError(f"{context} is not strict JSON: {error}.") from error


def object_value(value: Any, context: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{context} must be an object.")
    return value


def array_value(value: Any, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be an array.")
    return value


def exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    if set(value) != expected:
        fail(f"{context} keys drifted: expected {sorted(expected)}; observed {sorted(value)}.")


def exact(value: Any, expected: Any, context: str) -> None:
    if value != expected:
        fail(f"{context} drifted: expected {expected!r}; observed {value!r}.")


def bounded_text(value: Any, context: str, maximum: int = 4096) -> str:
    if not isinstance(value, str) or not value or len(value) > maximum:
        fail(f"{context} must be non-empty bounded text.")
    if any(ord(character) < 32 or ord(character) == 127 for character in value):
        fail(f"{context} contains control characters.")
    return value


def stable_file(path: Path, maximum: int, context: str) -> bytes:
    try:
        before = path.lstat()
    except OSError as error:
        raise ContractError(f"{context} metadata could not be read: {error}.") from error
    if stat.S_ISLNK(before.st_mode) or not stat.S_ISREG(before.st_mode):
        fail(f"{context} must be a regular non-symlink file.")
    if before.st_nlink != 1:
        fail(f"{context} must have exactly one hard link.")
    if before.st_size <= 0 or before.st_size > maximum:
        fail(f"{context} must be non-empty and no larger than {maximum} bytes.")
    data = path.read_bytes()
    after = path.lstat()
    identity_before = (before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns, before.st_nlink)
    identity_after = (after.st_dev, after.st_ino, after.st_size, after.st_mtime_ns, after.st_nlink)
    if identity_before != identity_after or len(data) != before.st_size:
        fail(f"{context} changed during validation.")
    return data


def validate_expectations(expected: ProvenanceExpectations) -> None:
    if not REPOSITORY.fullmatch(expected.repository):
        fail("expected repository must be an owner/repository slug.")
    workflow = f"{expected.repository}/{SIGNER_WORKFLOW_PATH}"
    exact(expected.signer_workflow, workflow, "expected signer workflow")
    if not COMMIT.fullmatch(expected.signer_digest):
        fail("expected signer digest must be a lowercase 40-character Git commit.")
    if not COMMIT.fullmatch(expected.source_digest):
        fail("expected source digest must be a lowercase 40-character Git commit.")
    exact(expected.signer_digest, expected.source_digest, "signer/source digest binding")
    if not REF.fullmatch(expected.source_ref) or "//" in expected.source_ref or expected.source_ref.endswith(('/', '.')):
        fail("expected source ref is not a canonical branch or tag ref.")
    predicate = f"https://github.com/{expected.repository}{PREDICATE_SUFFIX}"
    exact(expected.predicate_type, predicate, "expected predicate type")


def validate_signer_workflow(root: Path, expected_sha256: str) -> None:
    path = root / SIGNER_WORKFLOW_PATH
    source_bytes = stable_file(path, 256 * 1024, "signer workflow")
    if b"\r" in source_bytes or not source_bytes.endswith(b"\n"):
        fail("signer workflow must use LF endings and end with one newline.")
    observed_sha256 = hashlib.sha256(source_bytes).hexdigest()
    exact(observed_sha256, expected_sha256, "signer workflow SHA-256")
    source = source_bytes.decode("utf-8")
    if source.count(HARDENED_BASH_JOB_BOUNDARY) != 1:
        fail("signer workflow must contain exactly one reviewed job-level Bash startup hardening block.")
    lines = source.splitlines()
    if lines.count("    defaults:") != 1 or lines.count("    env:") != 1:
        fail("signer workflow job-level defaults or startup environment declaration drifted.")
    shell_declarations = [line for line in lines if line.lstrip().startswith("shell:")]
    if len(shell_declarations) != 1:
        fail("signer workflow must contain exactly one shell declaration and no step-level shell overrides.")
    if lines.count('      BASH_ENV: ""') != 1 or lines.count('      ENV: ""') != 1:
        fail("signer workflow Bash startup environment must be explicitly empty exactly once.")
    required_once = [
        "name: Attest restricted-workspace materialization live evidence\n",
        "  workflow_dispatch:\n",
        "  attest-live-evidence:\n",
        "    runs-on: ubuntu-24.04\n",
        "    timeout-minutes: 20\n",
        f"    environment: {SIGNER_ENVIRONMENT}\n",
        "  contents: read # Required only to resolve the exact checked-out signer source.\n",
        "concurrency:\n",
        "  group: restricted-workspace-materialization-live-evidence-${{ github.repository }}\n",
        "  cancel-in-progress: false\n",
        "      actions: read # Required only to download the immutable source artifact.\n",
        "      attestations: write # Required only to create the GitHub artifact attestation bundle.\n",
        "      contents: read # Required only to check out the exact signer commit.\n",
        "      id-token: write # Required only for GitHub-hosted Sigstore keyless signing.\n",
        "uses: actions/checkout@11d5960a326750d5838078e36cf38b85af677262",
        "uses: actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c",
        "uses: actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6",
        "uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
        "          artifact-ids: ${{ inputs.evidence_artifact_id }}\n",
        "          run-id: ${{ inputs.evidence_run_id }}\n",
        "          digest-mismatch: error\n",
        "          EXPECTED_SOURCE_COMMIT: ${{ inputs.expected_source_commit }}\n",
        "          EXPECTED_SOURCE_REF: ${{ inputs.expected_source_ref }}\n",
        '          test "${GITHUB_SHA}" = "${EXPECTED_SOURCE_COMMIT}"\n',
        '          test "${GITHUB_REF}" = "${EXPECTED_SOURCE_REF}"\n',
        "          subject-checksums: artifacts/restricted-workspace-materialization-live-evidence/subjects.sha256\n",
        "          predicate-type: ${{ github.server_url }}/${{ github.repository }}" + PREDICATE_SUFFIX + "\n",
        "          retention-days: 90\n",
    ]
    for fragment in required_once:
        if source.count(fragment) != 1:
            fail(f"signer workflow must contain exactly one reviewed fragment: {fragment.strip()!r}.")
    forbidden = (
        "self-hosted",
        "pull_request:",
        "pull_request_target:",
        "continue-on-error:",
        "persist-credentials: true",
        'test "${GITHUB_SHA}" = "${{ inputs.expected_source_commit }}"',
        'test "${GITHUB_REF}" = "${{ inputs.expected_source_ref }}"',
    )
    for fragment in forbidden:
        if fragment in source:
            fail(f"signer workflow contains forbidden fragment {fragment!r}.")
    if source.count("id-token: write") != 1 or source.count("attestations: write") != 1:
        fail("signer workflow must isolate OIDC and attestation writes to one job.")


def validate_policy(root: Path) -> dict[str, Any]:
    policy_path = root / POLICY_PATH
    policy = object_value(parse_json(stable_file(policy_path, 128 * 1024, "attestation policy"), "attestation policy"), "attestation policy")
    exact_keys(policy, {"schema", "policyId", "reviewedAsOf", "liveAcceptancePolicy", "evidence", "verifier", "signer", "interpretationConstraints"}, "attestation policy")
    exact(policy["schema"], POLICY_SCHEMA, "policy schema")
    exact(policy["policyId"], "restricted-workspace-materialization-live-attestation-provenance-fail-closed", "policy ID")
    exact(policy["reviewedAsOf"], "2026-09-04", "review date")
    exact(policy["liveAcceptancePolicy"], LIVE_POLICY_PATH, "live acceptance policy path")
    if not (root / LIVE_POLICY_PATH).is_file():
        fail("live acceptance policy is missing.")

    evidence = object_value(policy["evidence"], "evidence policy")
    exact_keys(evidence, {"evidenceFileName", "sha256SidecarFileName", "attestationBundleFileName", "exactDirectoryEntriesRequired", "subjectDigestAlgorithm", "maximumEvidenceBytes", "maximumBundleBytes"}, "evidence policy")
    exact(evidence["evidenceFileName"], EVIDENCE_NAME, "evidence file name")
    exact(evidence["sha256SidecarFileName"], SIDECAR_NAME, "sidecar file name")
    exact(evidence["attestationBundleFileName"], BUNDLE_NAME, "bundle file name")
    exact(evidence["exactDirectoryEntriesRequired"], True, "exact directory entries")
    exact(evidence["subjectDigestAlgorithm"], "sha256", "subject digest algorithm")
    exact(evidence["maximumEvidenceBytes"], MAX_EVIDENCE_BYTES, "maximum evidence bytes")
    exact(evidence["maximumBundleBytes"], MAX_BUNDLE_BYTES, "maximum bundle bytes")

    verifier = object_value(policy["verifier"], "verifier policy")
    exact_keys(verifier, {"executablePath", "version", "linuxAmd64Sha256", "oidcIssuer", "timeoutSeconds", "exactlyOneVerifiedAttestationRequired", "verifiedTimestampRequired", "denySelfHostedRunners", "requiredFlags"}, "verifier policy")
    exact(verifier["executablePath"], GH_PATH.as_posix(), "GitHub CLI path")
    exact(verifier["version"], GH_VERSION, "GitHub CLI version")
    exact(verifier["linuxAmd64Sha256"], GH_SHA256, "GitHub CLI SHA-256")
    exact(verifier["oidcIssuer"], OIDC_ISSUER, "OIDC issuer")
    exact(verifier["timeoutSeconds"], 30, "verifier timeout")
    exact(verifier["exactlyOneVerifiedAttestationRequired"], True, "single attestation requirement")
    exact(verifier["verifiedTimestampRequired"], True, "verified timestamp requirement")
    exact(verifier["denySelfHostedRunners"], True, "self-hosted runner denial")
    exact(verifier["requiredFlags"], ["--repo", "--bundle", "--signer-workflow", "--signer-digest", "--predicate-type", "--source-ref", "--source-digest", "--cert-oidc-issuer", "--deny-self-hosted-runners", "--format", "json"], "required verifier flags")

    signer = object_value(policy["signer"], "signer policy")
    exact_keys(signer, {"workflowPath", "workflowSha256", "workflowName", "jobId", "environment", "runner", "predicateTypeSuffix", "githubHostedCertificateRequired", "sourceDigestMustEqualEvidenceSourceCommit", "signerDigestMustEqualSourceDigest"}, "signer policy")
    exact(signer["workflowPath"], SIGNER_WORKFLOW_PATH, "signer workflow path")
    workflow_sha256 = bounded_text(signer["workflowSha256"], "signer workflow SHA-256", 64)
    if not SHA256.fullmatch(workflow_sha256):
        fail("signer workflow SHA-256 is invalid.")
    exact(signer["workflowName"], "Attest restricted-workspace materialization live evidence", "signer workflow name")
    exact(signer["jobId"], "attest-live-evidence", "signer job ID")
    exact(signer["environment"], SIGNER_ENVIRONMENT, "signer environment")
    exact(signer["runner"], SIGNER_RUNNER, "signer runner")
    exact(signer["predicateTypeSuffix"], PREDICATE_SUFFIX, "predicate suffix")
    exact(signer["githubHostedCertificateRequired"], True, "GitHub-hosted certificate requirement")
    exact(signer["sourceDigestMustEqualEvidenceSourceCommit"], True, "source digest binding")
    exact(signer["signerDigestMustEqualSourceDigest"], True, "signer digest binding")
    constraints = array_value(policy["interpretationConstraints"], "interpretation constraints")
    if len(constraints) != 5 or any(not isinstance(item, str) or not item for item in constraints):
        fail("interpretation constraints must contain the five reviewed statements.")
    validate_signer_workflow(root, workflow_sha256)
    return policy


def _timestamp(value: Any, context: str) -> None:
    if isinstance(value, dict):
        value = value.get("timestamp")
    if not isinstance(value, str) or not value.endswith("Z"):
        fail(f"{context} must be an RFC 3339 UTC timestamp.")
    try:
        parsed = dt.datetime.fromisoformat(value[:-1] + "+00:00")
    except ValueError as error:
        raise ContractError(f"{context} is invalid.") from error
    if parsed.tzinfo is None:
        fail(f"{context} must include UTC timezone information.")


def validate_verification_output(output: bytes, expected: ProvenanceExpectations, evidence_sha256: str) -> None:
    if len(output) == 0 or len(output) > MAX_OUTPUT_BYTES:
        fail("GitHub CLI JSON output must be non-empty and bounded.")
    results = array_value(parse_json(output, "GitHub CLI output"), "GitHub CLI output")
    if len(results) != 1:
        fail("GitHub CLI must return exactly one verified attestation result.")
    result = object_value(results[0], "verification result")
    verification = object_value(result.get("verificationResult"), "verificationResult")
    statement = object_value(verification.get("statement"), "verified statement")
    exact(statement.get("predicateType"), expected.predicate_type, "verified predicate type")
    subjects = array_value(statement.get("subject"), "verified subjects")
    if len(subjects) != 1:
        fail("verified statement must contain exactly one subject.")
    subject = object_value(subjects[0], "verified subject")
    exact(subject.get("name"), EVIDENCE_NAME, "verified subject name")
    digest_value = object_value(subject.get("digest"), "verified subject digest")
    exact_keys(digest_value, {"sha256"}, "verified subject digest")
    exact(digest_value["sha256"], evidence_sha256, "verified subject SHA-256")

    signature = object_value(verification.get("signature"), "verified signature")
    certificate = object_value(signature.get("certificate"), "verified certificate")
    build_signer_uri = f"https://github.com/{expected.signer_workflow}@{expected.source_ref}"
    certificate_checks = {
        "issuer": OIDC_ISSUER,
        "subjectAlternativeName": build_signer_uri,
        "githubWorkflowRepository": expected.repository,
        "githubWorkflowRef": expected.source_ref,
        "githubWorkflowSHA": expected.signer_digest,
        "buildSignerURI": build_signer_uri,
        "buildSignerDigest": expected.signer_digest,
        "runnerEnvironment": "github-hosted",
        "sourceRepositoryURI": f"https://github.com/{expected.repository}",
        "sourceRepositoryDigest": expected.source_digest,
        "sourceRepositoryRef": expected.source_ref,
    }
    for field, expected_value in certificate_checks.items():
        exact(certificate.get(field), expected_value, f"certificate {field}")

    timestamps = verification.get("verifiedTimestamps")
    if timestamps is None:
        timestamps = signature.get("verifiedTimestamps")
    if timestamps is None:
        timestamps = certificate.get("verifiedTimestamps")
    timestamps = array_value(timestamps, "verified timestamps")
    if not timestamps:
        fail("at least one cryptographically verified timestamp is required.")
    for index, value in enumerate(timestamps):
        _timestamp(value, f"verified timestamp {index}")


def _read_fd(fd: int, maximum: int) -> bytes:
    chunks: list[bytes] = []
    total = 0
    os.lseek(fd, 0, os.SEEK_SET)
    while True:
        chunk = os.read(fd, min(1024 * 1024, maximum + 1 - total))
        if not chunk:
            break
        total += len(chunk)
        if total > maximum:
            fail("GitHub CLI binary exceeds the reviewed size limit.")
        chunks.append(chunk)
    os.lseek(fd, 0, os.SEEK_SET)
    return b"".join(chunks)


def _run_process(runner: Callable[..., Any], command: list[str], *, cwd: str, env: dict[str, str], timeout: int, pass_fds: tuple[int, ...]) -> Any:
    return runner(
        command,
        cwd=cwd,
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        check=False,
        timeout=timeout,
        pass_fds=pass_fds,
        shell=False,
    )


def verify_attestation(
    evidence_bytes: bytes,
    bundle_bytes: bytes,
    expected: ProvenanceExpectations,
    *,
    gh_path: Path = GH_PATH,
    expected_gh_sha256: str = GH_SHA256,
    runner: Callable[..., Any] = subprocess.run,
    enforce_production_identity: bool = True,
) -> None:
    validate_expectations(expected)
    if hashlib.sha256(evidence_bytes).hexdigest() == hashlib.sha256(bundle_bytes).hexdigest():
        fail("evidence and attestation bundle must be distinct byte sequences.")
    if enforce_production_identity and os.name != "posix":
        fail("live attestation verification requires the reviewed Linux execution envelope.")
    if enforce_production_identity and gh_path != GH_PATH:
        fail("live attestation verification must use /usr/local/bin/gh.")
    try:
        metadata = gh_path.lstat()
    except OSError as error:
        raise ContractError(f"GitHub CLI metadata could not be read: {error}.") from error
    if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISREG(metadata.st_mode):
        fail("GitHub CLI must be a regular non-symlink file.")
    if metadata.st_nlink != 1:
        fail("GitHub CLI must have exactly one hard link.")
    if enforce_production_identity:
        if metadata.st_uid != 0 or metadata.st_gid != 0 or stat.S_IMODE(metadata.st_mode) != 0o755:
            fail("GitHub CLI must be root-owned root-group mode 0755.")
    flags = os.O_RDONLY | getattr(os, "O_CLOEXEC", 0) | getattr(os, "O_NOFOLLOW", 0)
    fd = os.open(gh_path, flags)
    try:
        opened = os.fstat(fd)
        path_identity = (metadata.st_dev, metadata.st_ino, metadata.st_size, metadata.st_mtime_ns, metadata.st_nlink)
        fd_identity = (opened.st_dev, opened.st_ino, opened.st_size, opened.st_mtime_ns, opened.st_nlink)
        if path_identity != fd_identity:
            fail("GitHub CLI changed between path inspection and open.")
        binary = _read_fd(fd, 256 * 1024 * 1024)
        exact(hashlib.sha256(binary).hexdigest(), expected_gh_sha256, "GitHub CLI binary SHA-256")
        if enforce_production_identity:
            executable = f"/proc/self/fd/{fd}"
            if not Path(executable).exists():
                fail("Linux procfs file-descriptor execution path is unavailable.")
        else:
            executable = str(gh_path)
        clean_env = {
            "HOME": "/tmp",
            "PATH": "/usr/bin:/bin",
            "LANG": "C.UTF-8",
            "LC_ALL": "C.UTF-8",
            "NO_COLOR": "1",
            "GH_NO_UPDATE_NOTIFIER": "1",
            "GH_PAGER": "cat",
            "PAGER": "cat",
        }
        with tempfile.TemporaryDirectory(prefix="coding-agent-live-attestation-") as temporary:
            temp = Path(temporary)
            evidence_path = temp / EVIDENCE_NAME
            bundle_path = temp / BUNDLE_NAME
            evidence_path.write_bytes(evidence_bytes)
            bundle_path.write_bytes(bundle_bytes)
            os.chmod(evidence_path, 0o600)
            os.chmod(bundle_path, 0o600)
            pass_fds = (fd,) if enforce_production_identity else ()
            version_result = _run_process(runner, [executable, "version"], cwd=temporary, env=clean_env, timeout=5, pass_fds=pass_fds)
            version_stdout = bytes(version_result.stdout or b"")
            version_stderr = bytes(version_result.stderr or b"")
            if version_result.returncode != 0 or version_stderr or not version_stdout.startswith(f"gh version {GH_VERSION} ".encode("ascii")):
                fail("GitHub CLI version command did not match the reviewed identity.")
            command = [
                executable, "attestation", "verify", EVIDENCE_NAME,
                "--repo", expected.repository,
                "--bundle", BUNDLE_NAME,
                "--signer-workflow", expected.signer_workflow,
                "--signer-digest", expected.signer_digest,
                "--predicate-type", expected.predicate_type,
                "--source-ref", expected.source_ref,
                "--source-digest", expected.source_digest,
                "--cert-oidc-issuer", OIDC_ISSUER,
                "--deny-self-hosted-runners",
                "--format", "json",
            ]
            result = _run_process(runner, command, cwd=temporary, env=clean_env, timeout=30, pass_fds=pass_fds)
            stdout = bytes(result.stdout or b"")
            stderr = bytes(result.stderr or b"")
            if len(stderr) > MAX_STDERR_BYTES:
                fail("GitHub CLI stderr exceeded the reviewed bound.")
            if result.returncode != 0:
                fail(f"GitHub CLI attestation verification failed with exit code {result.returncode}.")
            if stderr:
                fail("GitHub CLI attestation verification emitted unexpected stderr.")
            validate_verification_output(stdout, expected, hashlib.sha256(evidence_bytes).hexdigest())
    except subprocess.TimeoutExpired as error:
        raise ContractError("GitHub CLI attestation verification timed out.") from error
    finally:
        os.close(fd)


def validate_repository(root: Path) -> None:
    validate_policy(root)
    command = "python3 tools/ci/validate_restricted_workspace_materialization_live_attestation.py ."
    for relative in (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml"):
        source = stable_file(root / relative, 2 * 1024 * 1024, relative).decode("utf-8")
        if source.count(command) != 1:
            fail(f"{relative} must invoke the attestation repository validator exactly once.")
    for relative in ("README.md", "deploy/observability/README.md", "docs/production-deployment.md", "docs/operations-runbook.md", "docs/production-agent-reference-review.md", "docs/github-agent-comparison.md"):
        source = stable_file(root / relative, 2 * 1024 * 1024, relative).decode("utf-8")
        for fragment in (POLICY_PATH, SIGNER_WORKFLOW_PATH, STATUS):
            if fragment not in source:
                fail(f"{relative} must document {fragment!r}.")


def main() -> int:
    import argparse

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".", type=Path)
    args = parser.parse_args()
    try:
        validate_repository(args.repository_root.resolve())
    except (OSError, ContractError) as error:
        print(f"Restricted-workspace materialization live attestation contract failed: {error}", file=sys.stderr)
        return 1
    print("Restricted-workspace materialization live attestation repository contract passed; cryptographic live verification not performed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
