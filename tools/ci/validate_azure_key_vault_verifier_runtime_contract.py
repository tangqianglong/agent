#!/usr/bin/env python3
"""Fail-closed static contract for the protected Azure release verifier runtime."""

from __future__ import annotations

import argparse
import re
import stat
import sys
from pathlib import Path

DOCKERFILE_PATH = Path("Dockerfile.azure-key-vault-release-verifier")
ENTRYPOINT_PATH = Path("tools/ci/azure_key_vault_release_verifier_entrypoint.py")
RUNTIME_WORKFLOW_PATH = Path(".github/workflows/verify-azure-key-vault-release.yml")
RELEASE_WORKFLOW_PATH = Path(
    ".github/workflows/release-azure-key-vault-verifier-image.yml"
)
PRODUCTION_CI_PATH = Path(".github/workflows/production-ci.yml")
MAX_FILE_BYTES = 512 * 1024
EXPECTED_DOCKERFILE_SYNTAX = "# syntax=docker/dockerfile:1.7.1@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e"
PYTHON_BASE = (
    "python:3.12.11-slim-bookworm@"
    "sha256:519591d6871b7bc437060736b9f7456b8731f1499a57e22e6c285135ae657bf7"
)
CHECKOUT_ACTION = "actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1"
DOWNLOAD_ACTION = "actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c"
UPLOAD_ACTION = "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a"
LOGIN_ACTION = "docker/login-action@c94ce9fb468520275223c153574b00df6fe4bcc9"
BUILDX_ACTION = "docker/setup-buildx-action@8d2750c68a42422c14e847fe6c8ac0403b4cbd6f"
REMOTE_BUILDKIT_HELPER_PATH = Path("tools/ci/remote_buildkit_boundary.py")
BOUNDED_BUILDKIT_COLLECTOR_PATH = Path("tools/ci/bounded_verifier_process.py")
BUILD_PUSH_ACTION = "docker/build-push-action@10e90e3645eae34f1e60eeb005ba3a3d33f178e8"
ATTEST_ACTION = "actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6"
COSIGN_ACTION = "sigstore/cosign-installer@6f9f17788090df1f26f669e9d70d6ae9567deba6"
STEP_HEADER = re.compile(r"(?m)^      - name: ([^\r\n]+?)\s*$")
STEP_ITEM = re.compile(r"(?m)^      -(?:\s|$)")
GH_VERSION = "2.97.0"
GH_LINUX_AMD64_SHA256 = "a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112"
GH_LINUX_AMD64_BINARY_SHA256 = "141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409"
GH_INSTALL_STEP = "Install checksum-pinned GitHub CLI for attestation verification"


class ContractError(ValueError):
    """Raised when the protected verifier contract drifts."""


def fail(message: str) -> None:
    raise ContractError(message)


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def reject(source: str, fragment: str, context: str) -> None:
    if fragment in source:
        fail(f"{context} contains forbidden fragment: {fragment}")


def require_count(source: str, fragment: str, count: int, context: str) -> None:
    observed = source.count(fragment)
    if observed != count:
        fail(
            f"{context} must contain {count} occurrence(s) of {fragment!r}; "
            f"observed {observed}."
        )


def require_before(source: str, first: str, second: str, context: str) -> None:
    first_index = source.find(first)
    second_index = source.find(second)
    if first_index < 0 or second_index < 0 or first_index >= second_index:
        fail(f"{context} must place {first!r} before {second!r}.")


def require_immutable_upload_artifact(
    source: str,
    context: str,
    upload_count: int = 1,
) -> None:
    require_count(source, f"uses: {UPLOAD_ACTION}", upload_count, context)
    require_count(source, "if-no-files-found: error", upload_count, context)
    require_count(source, "include-hidden-files: false", upload_count, context)
    require_count(source, "overwrite: false", upload_count, context)
    require_count(source, "retention-days: 90", 1, context)


def read_text(root: Path, relative: Path) -> str:
    path = root / relative
    try:
        before = path.lstat()
    except OSError as error:
        raise ContractError(f"Required contract file is missing: {relative}") from error
    if stat.S_ISLNK(before.st_mode) or not stat.S_ISREG(before.st_mode):
        fail(f"Contract file must be a regular non-symlink file: {relative}")
    if before.st_nlink != 1 or before.st_size <= 0 or before.st_size > MAX_FILE_BYTES:
        fail(f"Contract file has an invalid link count or bounded size: {relative}")
    payload = path.read_bytes()
    after = path.lstat()
    identity_before = (
        before.st_dev,
        before.st_ino,
        before.st_mode,
        before.st_nlink,
        before.st_size,
        before.st_mtime_ns,
    )
    identity_after = (
        after.st_dev,
        after.st_ino,
        after.st_mode,
        after.st_nlink,
        after.st_size,
        after.st_mtime_ns,
    )
    if identity_before != identity_after or len(payload) != before.st_size:
        fail(f"Contract file changed while it was read: {relative}")
    if payload.startswith(b"\xef\xbb\xbf") or b"\r" in payload or b"\x00" in payload:
        fail(f"Contract file must be strict BOM-free, NUL-free LF text: {relative}")
    if not payload.endswith(b"\n"):
        fail(f"Contract file must end in a final LF: {relative}")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise ContractError(f"Contract file is not strict UTF-8: {relative}") from error


def extract_job(workflow: str, name: str) -> str:
    match = re.search(rf"^  {re.escape(name)}:\n", workflow, flags=re.MULTILINE)
    if match is None:
        fail(f"Workflow is missing reviewed job {name!r}.")
    next_job = re.search(r"^  [A-Za-z0-9_-]+:\n", workflow[match.end() :], re.MULTILINE)
    end = len(workflow) if next_job is None else match.end() + next_job.start()
    return workflow[match.start() : end]


def extract_step(job: str, name: str, context: str) -> str:
    matches = [match for match in STEP_HEADER.finditer(job) if match.group(1) == name]
    if len(matches) != 1:
        fail(f"{context} must contain exactly one step named {name!r}; observed {len(matches)}.")
    match = matches[0]
    next_step = STEP_ITEM.search(job, match.end())
    end = len(job) if next_step is None else next_step.start()
    return job[match.start() : end]


def extract_run_script(step: str, context: str) -> str:
    matches = list(re.finditer(r"(?m)^        run:[^\n]*$", step))
    if len(matches) != 1:
        fail(f"{context} must contain exactly one step-level run block; observed {len(matches)}.")
    return step[matches[0].end() :]


def require_adjacent_steps(job: str, first: str, second: str, context: str) -> None:
    first_matches = [match for match in STEP_HEADER.finditer(job) if match.group(1) == first]
    second_matches = [match for match in STEP_HEADER.finditer(job) if match.group(1) == second]
    if len(first_matches) != 1 or len(second_matches) != 1:
        fail(f"{context} must contain one reviewed step named {first!r} and one named {second!r}.")
    next_step = STEP_ITEM.search(job, first_matches[0].end())
    if next_step is None or next_step.start() != second_matches[0].start():
        fail(f"{context} must place {first!r} immediately before {second!r}.")


def validate_github_cli_attestation_boundary(
    job: str,
    verifier_step_name: str,
    context: str,
) -> None:
    installer = extract_step(job, GH_INSTALL_STEP, context)
    verifier = extract_step(job, verifier_step_name, context)
    for fragment in (
        "set -euo pipefail",
        f'version="{GH_VERSION}"',
        'archive="gh_${version}_linux_amd64.tar.gz"',
        f'archive_expected="{GH_LINUX_AMD64_SHA256}"',
        f'binary_expected="{GH_LINUX_AMD64_BINARY_SHA256}"',
        'https://github.com/cli/cli/releases/download/v${version}/${archive}',
        "--proto '=https'",
        "--proto-redir '=https'",
        "--tlsv1.2",
        'echo "${archive_expected}  ${archive}" | sha256sum --check --strict',
        'echo "${binary_expected}  gh_${version}_linux_amd64/bin/gh" | sha256sum --check --strict',
        'sudo install --mode 0755 "gh_${version}_linux_amd64/bin/gh" /usr/local/bin/gh',
        'echo "${binary_expected}  /usr/local/bin/gh" | sha256sum --check --strict',
        'test "$(stat --format=\'%u:%g:%a:%F\' /usr/local/bin/gh)" = "0:0:755:regular file"',
        '/usr/local/bin/gh version | grep --fixed-strings "gh version ${version} "',
        'printf \'%s\\n\' \'/usr/local/bin\' >> "${GITHUB_PATH}"',
    ):
        require(installer, fragment, f"{context} GitHub CLI installer")
    require_count(installer, "sha256sum --check --strict", 3, f"{context} GitHub CLI installer")
    reject(installer, "        if:", f"{context} GitHub CLI installer")
    reject(installer, "continue-on-error:", f"{context} GitHub CLI installer")

    for fragment in (
        "set -euo pipefail",
        f'echo "{GH_LINUX_AMD64_BINARY_SHA256}  /usr/local/bin/gh" | sha256sum --check --strict',
        'test "$(stat --format=\'%u:%g:%a:%F\' /usr/local/bin/gh)" = "0:0:755:regular file"',
        f'/usr/local/bin/gh version | grep --fixed-strings "gh version {GH_VERSION} "',
    ):
        require(verifier, fragment, f"{context} GitHub attestation verifier")
    require_count(verifier, "sha256sum --check --strict", 1, f"{context} GitHub attestation verifier")
    reject(verifier, "        if:", f"{context} GitHub attestation verifier")
    reject(verifier, "continue-on-error:", f"{context} GitHub attestation verifier")
    require_adjacent_steps(job, GH_INSTALL_STEP, verifier_step_name, context)


def validate_dockerfile(source: str) -> None:
    context = "Azure verifier Dockerfile"
    syntax_lines = [
        line
        for line in source.splitlines()
        if re.match(r"(?i)^#\s*syntax\s*=", line.strip())
    ]
    if not source.startswith(EXPECTED_DOCKERFILE_SYNTAX + "\n") or syntax_lines != [
        EXPECTED_DOCKERFILE_SYNTAX
    ]:
        fail(
            f"{context} frontend must be the sole first-line parser directive "
            f"{EXPECTED_DOCKERFILE_SYNTAX!r}; got {syntax_lines!r}"
        )
    reject(source, "ARG BUILDKIT_SYNTAX", context)
    reject(source, "ARG PYTHON_IMAGE", context)
    reject(source, "FROM ${", context)
    reject(source, "FROM $", context)
    require(source, f"FROM {PYTHON_BASE} AS verifier", context)
    require(
        source,
        "RUN --network=none python3 -I -B -c 'import re,sys; value=sys.argv[1]",
        context,
    )
    require_count(source, "--network=none", 1, context)
    reject(source, "RUN --network=default", context)
    reject(source, "RUN --network=host", context)
    require_count(source, "COPY --chown=0:0 ", 3, context)
    require(
        source,
        "COPY --chown=0:0 tools/ci/validate_azure_key_vault_release_manifest.py tools/ci/validate_azure_key_vault_release_manifest.py",
        context,
    )
    require(
        source,
        "COPY --chown=0:0 tools/ci/validate_azure_key_vault_overlay.py tools/ci/validate_azure_key_vault_overlay.py",
        context,
    )
    require(
        source,
        "COPY --chown=0:0 tools/ci/azure_key_vault_release_verifier_entrypoint.py azure_key_vault_release_verifier_entrypoint.py",
        context,
    )
    require(source, "find /opt/coding-agent-verifier -type d -exec chmod 0555", context)
    require(source, "find /opt/coding-agent-verifier -type f -exec chmod 0444", context)
    require(source, "USER 65532:65532", context)
    require(
        source,
        'ENTRYPOINT ["/usr/local/bin/python3", "-I", "-B", "/opt/coding-agent-verifier/azure_key_vault_release_verifier_entrypoint.py"]',
        context,
    )
    require_before(source, "USER 65532:65532", "ENTRYPOINT [", context)
    for fragment in (
        "COPY .",
        "ADD ",
        "apt-get",
        "apt ",
        "apk ",
        "curl ",
        "wget ",
        "pip install",
        "CMD [",
        "VOLUME ",
        "USER 0",
        ":latest",
    ):
        reject(source, fragment, context)


def validate_entrypoint(source: str) -> None:
    context = "Azure verifier image entrypoint"
    for fragment in (
        'INPUT_ROOT = Path("/inputs")',
        'MANIFEST_PATH = INPUT_ROOT / "rendered-release.yaml"',
        'EXPECTATIONS_PATH = INPUT_ROOT / "release-expectations.json"',
        'TOOLCHAIN_MANIFEST_PATH = INPUT_ROOT / "release-toolchain.json"',
        'VERIFIER_ROOT = Path("/opt/coding-agent-verifier")',
        'VALIDATOR_PATH = VERIFIER_ROOT / "tools/ci/validate_azure_key_vault_release_manifest.py"',
        'PYTHON_PATH = Path("/usr/local/bin/python3")',
        "allow_abbrev=False",
        "validate_input_directory()",
        "validate_image_toolchain()",
        "os.chdir(VERIFIER_ROOT)",
        "os.umask(0o077)",
        "os.execve(os.fspath(PYTHON_PATH), command, sanitized_environment())",
        '"PYTHONNOUSERSITE": "1"',
        '"PYTHONDONTWRITEBYTECODE": "1"',
    ):
        require(source, fragment, context)
    require_count(source, "parser.add_argument(", 4, context)
    require_count(source, "os.execve(", 1, context)
    require_before(source, "validate_input_directory()", "os.execve(", context)
    require_before(source, "validate_image_toolchain()", "os.execve(", context)
    for fragment in (
        "subprocess",
        "os.system",
        "shell=True",
        "eval(",
        "exec(",
        "importlib",
        "socket",
        "urllib",
        "requests",
        "http.client",
        "PYTHONPATH",
        "sitecustomize",
    ):
        reject(source, fragment, context)


def validate_runtime_workflow(source: str) -> None:
    context = "checkout-independent Azure verifier workflow"
    job = extract_job(source, "verify")
    require(source, "name: verify-azure-key-vault-release", context)
    require(source, "workflow_dispatch:", context)
    require(
        source,
        "      evidence_artifact_id:\n"
        "        description: Immutable numeric artifact ID containing only the three reviewed input files\n"
        "        required: true\n"
        "        type: string\n",
        context,
    )
    for legacy_artifact_selector in (
        "evidence_artifact_name",
        "EVIDENCE_ARTIFACT_NAME",
        "evidenceArtifactName",
    ):
        reject(source, legacy_artifact_selector, context)
    require(job, "environment: production-azure-key-vault-release-verification", context)
    require(job, "actions: read", context)
    require(job, "contents: read", context)
    require(job, "packages: read", context)
    reject(job, "id-token: write", context)
    reject(job, "attestations: write", context)
    reject(job, "packages: write", context)
    reject(job, "actions/checkout@", context)
    reject(job, "github.workspace", context)
    reject(job, "GITHUB_WORKSPACE", context)
    require(
        job,
        "VERIFIER_IMAGE: ${{ vars.AZURE_KEY_VAULT_RELEASE_VERIFIER_IMAGE }}",
        context,
    )
    require(
        job,
        "VERIFIER_CERTIFICATE_IDENTITY: ${{ vars.AZURE_KEY_VAULT_RELEASE_VERIFIER_CERTIFICATE_IDENTITY }}",
        context,
    )
    require(
        job,
        "VERIFIER_SOURCE_COMMIT: ${{ vars.AZURE_KEY_VAULT_RELEASE_VERIFIER_SOURCE_COMMIT }}",
        context,
    )
    require(
        job,
        "VERIFIER_SOURCE_REF: ${{ vars.AZURE_KEY_VAULT_RELEASE_VERIFIER_SOURCE_REF }}",
        context,
    )
    require_count(job, f"uses: {DOWNLOAD_ACTION}", 1, context)
    download_step = extract_step(
        job,
        "Download reviewed release evidence by immutable artifact ID without checking out repository code",
        context,
    )
    for fragment in (
        f"uses: {DOWNLOAD_ACTION}",
        "artifact-ids: ${{ inputs.evidence_artifact_id }}",
        "path: ${{ runner.temp }}/azure-key-vault-release-inputs",
        "merge-multiple: false",
        "digest-mismatch: error",
        "github-token: ${{ github.token }}",
        "repository: ${{ github.repository }}",
        "run-id: ${{ inputs.evidence_run_id }}",
    ):
        require(download_step, fragment, f"{context} evidence download")
    require_count(download_step, "artifact-ids:", 1, f"{context} evidence download")
    for mutable_selector in ("\n          name:", "\n          pattern:"):
        reject(download_step, mutable_selector, f"{context} evidence download")
    require_count(job, f"uses: {LOGIN_ACTION}", 1, context)
    require_count(job, f"uses: {COSIGN_ACTION}", 1, context)
    require_immutable_upload_artifact(job, context)
    for fragment in (
        "github-token: ${{ github.token }}",
        "repository: ${{ github.repository }}",
        "run-id: ${{ inputs.evidence_run_id }}",
        "EVIDENCE_RUN_ID: ${{ inputs.evidence_run_id }}",
        "EVIDENCE_ARTIFACT_ID: ${{ inputs.evidence_artifact_id }}",
        "artifact_id='^[1-9][0-9]{0,19}$'",
        '[[ "${EVIDENCE_RUN_ID}" =~ ${artifact_id} ]]',
        '[[ "${EVIDENCE_ARTIFACT_ID}" =~ ${artifact_id} ]]',
        'cosign-release: "v3.1.3"',
        '--certificate-oidc-issuer "https://token.actions.githubusercontent.com"',
        '--certificate-identity "${VERIFIER_CERTIFICATE_IDENTITY}"',
        'expected_identity="https://github.com/${GITHUB_REPOSITORY}/.github/workflows/release-azure-key-vault-verifier-image.yml@${VERIFIER_SOURCE_REF}"',
        'expected_source_url="${GITHUB_SERVER_URL}/${GITHUB_REPOSITORY}"',
        'verifier_release_version="${VERIFIER_SOURCE_REF#refs/tags/azure-verifier-v}"',
        '[[ "${VERIFIER_CERTIFICATE_IDENTITY}" == "${expected_identity}" ]]',
        "printf 'VERIFIER_EXPECTED_SOURCE_URL=%s\\n' \"${expected_source_url}\" >> \"${GITHUB_ENV}\"",
        "printf 'VERIFIER_RELEASE_VERSION=%s\\n' \"${verifier_release_version}\" >> \"${GITHUB_ENV}\"",
        'signer_workflow="${GITHUB_SERVER_URL#https://}/${GITHUB_REPOSITORY}/.github/workflows/release-azure-key-vault-verifier-image.yml"',
        '/usr/local/bin/gh attestation verify "oci://${VERIFIER_IMAGE}"',
        "--bundle-from-oci",
        '--predicate-type "${predicate}"',
        '--signer-workflow "${signer_workflow}"',
        '--source-ref "${VERIFIER_SOURCE_REF}"',
        '--source-digest "${VERIFIER_SOURCE_COMMIT}"',
        "--deny-self-hosted-runners",
        'verify_attestation provenance "https://slsa.dev/provenance/v1"',
        'verify_attestation sbom "https://cyclonedx.org/bom"',
        'docker pull "${VERIFIER_IMAGE}"',
        'docker image inspect "${VERIFIER_IMAGE}" > "${inspect_path}"',
        'expected_image = os.environ["VERIFIER_IMAGE"]',
        'if image.get("Os") != "linux" or image.get("Architecture") != "amd64":',
        'or repo_digests != [expected_image]',
        'if config.get("User") != "65532:65532":',
        'if config.get("Entrypoint") != expected_entrypoint:',
        'or cmd[:2] in (["/bin/sh", "-c"], ["/bin/bash", "-c"])',
        'if declared_volumes not in (None, {}):',
        '"org.opencontainers.image.source": os.environ["VERIFIER_EXPECTED_SOURCE_URL"]',
        '"org.opencontainers.image.revision": os.environ["VERIFIER_SOURCE_COMMIT"]',
        '"org.opencontainers.image.version": os.environ["VERIFIER_RELEASE_VERSION"]',
        '"schema": "coding-agent-azure-key-vault-release-verifier-image-metadata/v1"',
        '"schema": "coding-agent-azure-key-vault-release-verifier-runtime/v2"',
        '"evidenceRunId": os.environ["EVIDENCE_RUN_ID"]',
        '"evidenceArtifactId": os.environ["EVIDENCE_ARTIFACT_ID"]',
        '"verifierImageContentBindingVerified": True',
        '"verifierImageMetadata": verifier_image_metadata',
        "docker run --rm --pull=never",
        "--network none",
        "--read-only",
        "--cap-drop ALL",
        "--security-opt no-new-privileges:true",
        "--pids-limit 64",
        "--memory 256m",
        "--memory-swap 256m",
        "--cpus 1.0",
        "--user 65532:65532",
        '--volume "${INPUT_DIRECTORY}:/inputs:ro"',
        '"${VERIFIER_IMAGE}"',
        '--expected-expectations-sha256 "${EXPECTED_EXPECTATIONS_SHA256}"',
        '--expected-toolchain-manifest-sha256 "${EXPECTED_TOOLCHAIN_MANIFEST_SHA256}"',
        '--expected-source-commit "${EXPECTED_SOURCE_COMMIT}"',
        '--expected-change-id "${EXPECTED_CHANGE_ID}"',
        '"workspaceCheckout": False',
        '"network": "none"',
        '"readOnlyRootFilesystem": True',
        '"provenanceAttestationVerified": True',
        '"sbomAttestationVerified": True',
    ):
        require(job, fragment, context)
    validate_github_cli_attestation_boundary(
        job,
        "Verify registry-published verifier provenance and SBOM attestations",
        context,
    )
    require_count(job, "release-expectations.json", 2, context)
    require_count(job, "release-toolchain.json", 2, context)
    require_count(job, "rendered-release.yaml", 2, context)
    require_before(job, "cosign verify", '/usr/local/bin/gh attestation verify "oci://${VERIFIER_IMAGE}"', context)
    require_before(job, '/usr/local/bin/gh attestation verify "oci://${VERIFIER_IMAGE}"', 'docker pull "${VERIFIER_IMAGE}"', context)
    require_before(job, 'docker pull "${VERIFIER_IMAGE}"', 'docker image inspect "${VERIFIER_IMAGE}"', context)
    require_before(job, 'docker image inspect "${VERIFIER_IMAGE}"', "docker run --rm", context)
    require_before(job, "verifier-image-metadata.json", "docker run --rm", context)
    require_before(job, "docker run --rm", "runtime-evidence.json", context)
    reject(
        job,
        'coding-agent-azure-key-vault-release-verifier-runtime/v1',
        context,
    )
    for fragment in (
        "--privileged",
        "--network host",
        "/var/run/docker.sock",
        ":/workspace",
        "${{ inputs.verifier_image }}",
        "continue-on-error: true",
        "cosign verify --insecure-ignore-tlog",
        "--certificate-identity-regexp",
    ):
        reject(job, fragment, context)


def validate_release_build_job(job: str, role: str) -> None:
    context = f"protected Azure verifier {role} build job"
    title = "primary" if role == "primary" else "verification"
    job_name = f"build_{role}"
    build_id = f"build-{role}"
    upload_id = f"upload-{role}"
    require(job, "needs: source_contract", context)
    require(job, "runs-on: ubuntu-24.04", context)
    require(job, "contents: read", context)
    require(job, "packages: write", context)
    require(job, 'BUILDX_NO_DEFAULT_ATTESTATIONS: "1"', context)
    require(job, "RUNNER_ENVIRONMENT: ${{ runner.environment }}", context)
    require(job, f'[[ "${{GITHUB_JOB}}" == "{job_name}" ]]', context)
    require(job, '[[ "${RUNNER_ENVIRONMENT}" == "github-hosted" ]]', context)
    require(job, '[[ "${RUNNER_OS}" == "Linux" ]]', context)
    require(job, '[[ "${RUNNER_ARCH}" == "X64" ]]', context)
    require_count(job, f"uses: {CHECKOUT_ACTION}", 1, context)
    require(
        job,
        "ref: ${{ needs.source_contract.outputs.source_commit }}",
        context,
    )
    require(job, '"${commit}" == "${SOURCE_COMMIT}"', context)
    require(job, '"${commit}" == "${GITHUB_SHA}"', context)
    require(job, '"${SOURCE_REF}" == "${GITHUB_REF}"', context)
    require(job, '"${GITHUB_REF_PROTECTED}" == "true"', context)
    require_count(job, f"uses: {BUILDX_ACTION}", 1, context)
    validate_remote_buildkit_job(job, role, context)
    require_count(job, f"uses: {BUILD_PUSH_ACTION}", 1, context)
    require_count(job, f"uses: {LOGIN_ACTION}", 1, context)
    require_immutable_upload_artifact(job, context, upload_count=2 if role == "primary" else 1)
    require(job, f"id: {build_id}", context)
    require(job, f"id: {upload_id}", context)
    require(job, f"azure-verifier-{title}-${{{{ github.run_id }}}}-${{{{ github.run_attempt }}}}", context)
    require(job, "file: Dockerfile.azure-key-vault-release-verifier", context)
    require(job, "push-by-digest=true", context)
    require(job, "name-canonical=true", context)
    require(job, "rewrite-timestamp=true", context)
    require(job, "oci-mediatypes=true", context)
    require(job, "platforms: linux/amd64", context)
    require(job, "pull: true", context)
    require(job, "no-cache: true", context)
    require(job, "provenance: false", context)
    require(job, "sbom: false", context)
    require(job, "coding-agent-azure-key-vault-release-verifier-build-evidence/v1", context)
    require(job, f'"role": "{role}"', context)
    require(job, '"job": os.environ["GITHUB_JOB"]', context)
    require(job, '"environment": os.environ["RUNNER_ENVIRONMENT"]', context)
    require(job, '"imageDigest": digest', context)
    require(job, "sha256sum artifacts/azure-verifier-", context)
    require(job, "build-evidence.json", context)
    require(job, "artifact-digest", context)
    reject(job, "id-token: write", context)
    reject(job, "attestations: write", context)
    reject(job, "actions: write", context)
    reject(job, "continue-on-error: true", context)


def validate_remote_buildkit_job(source: str, role: str, context: str) -> None:
    identity = "primary" if role == "primary" else "verification"
    slug = f"azure-verifier-{identity}"
    for forbidden in (
        "driver: docker-container",
        "driver-opts:",
        "buildkitd-flags:",
        "buildkitd-config:",
        "buildkitd-config-inline:",
        "config-inline:",
        "append:",
        "allow:",
        "allow-insecure-entitlement",
        "network.host",
        "security.insecure",
        "cache-binary: true",
        "cleanup: false",
    ):
        reject(source, forbidden, context)
    for fragment in (
        "driver: remote",
        f"endpoint: docker-container://${{{{ steps.buildkit-{identity}.outputs.container }}}}",
        "use: false",
        "install: false",
        "cache-binary: false",
        "cleanup: true",
        f"python3 tools/ci/remote_buildkit_boundary.py start",
        f"python3 tools/ci/remote_buildkit_boundary.py verify",
        f"python3 tools/ci/remote_buildkit_boundary.py capture",
        f"python3 tools/ci/remote_buildkit_boundary.py cleanup",
        f"{slug}-buildkit-${{{{ github.run_id }}}}-${{{{ github.run_attempt }}}}",
        f"Verify {'primary' if role == 'primary' else 'independent'} protected verifier remote BuildKit entitlement boundary",
        "if: always()",
        '--workspace "${GITHUB_WORKSPACE}"',
    ):
        require(source, fragment, context)
    require_count(source, "driver: remote", 1, context)
    require_count(source, "endpoint: docker-container://", 1, context)
    require_count(source, '--container "${BUILDKIT_CONTAINER}"', 4, context)
    reject(source, '--container "${{ env.BUILDKIT_CONTAINER }}"', context)
    require_count(source, "if: always()", 4, context)
    require_count(source, '--workspace "${GITHUB_WORKSPACE}"', 2, context)

    verify_title = (
        "Verify primary protected verifier remote BuildKit entitlement boundary"
        if role == "primary"
        else "Verify independent protected verifier remote BuildKit entitlement boundary"
    )
    verify_step = extract_step(source, verify_title, context)
    require(
        verify_step,
        "        env:\n"
        f"          BUILDKIT_CONTAINER: ${{{{ steps.buildkit-{identity}.outputs.container }}}}\n"
        f"          BUILDX_BUILDER: ${{{{ steps.buildx-{identity}.outputs.name }}}}\n"
        "        run:",
        f"{verify_title} trusted environment binding",
    )
    verify_script = extract_run_script(verify_step, verify_title)
    require(verify_script, '--container "${BUILDKIT_CONTAINER}"', verify_title)
    require(verify_script, '--builder "${BUILDX_BUILDER}"', verify_title)
    reject(verify_script, "${{", f"{verify_title} shell script")


def validate_remote_buildkit_helper(source: str, collector: str) -> None:
    context = "remote BuildKit boundary helper"
    for fragment in (
        'BUILDKIT_COMMAND = ("--log-format=text",)',
        '"run",\n            "--detach",\n            "--pull=always"',
        '"--privileged"',
        '"--network",\n            "bridge"',
        '"--restart=no"',
        '"Config.Cmd": list(BUILDKIT_COMMAND)',
        '"HostConfig.Privileged": True',
        '"HostConfig.NetworkMode": "bridge"',
        '"State.Running": True',
        're.search(r"(?m)^Driver:\\s+remote\\s*$", inspect_text)',
        'run(("docker", "buildx", "rm", builder))',
        'run(("docker", "container", "rm", "--force", container))',
        'sys.platform != "linux"',
        'workspace.anchor != "/"',
        'os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC',
        'os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC',
        'dir_fd=current_fd',
        'follow_symlinks=False',
        'value.st_nlink != 1',
        'os.fsync(file_fd)',
        'os.fsync(directory_fd)',
        'Refusing to replace pre-existing BuildKit evidence',
        'result = run_bounded(',
        'MAX_COMMAND_OUTPUT_BYTES = 4 * 1024 * 1024',
        'COMMAND_TIMEOUT_SECONDS = 300',
        'timeout=COMMAND_TIMEOUT_SECONDS, maximum=MAX_COMMAND_OUTPUT_BYTES',
        'result = run(BUILDER_INVENTORY if builder else CONTAINER_INVENTORY, check=False)',
        'return name in inventory_names(result.stdout, builder=builder)',
    ):
        require(source, fragment, context)
    cleanup = source.partition("def cleanup(")[2].partition("\ndef parse_args(")[0]
    for fragment in (
        'failures: list[str] = []',
        'failures.append("builder cleanup")',
        'failures.append("container cleanup")',
        'failures.append("builder absence verification")',
        'failures.append("container absence verification")',
        'failures.append(f"Remote Buildx builder survived explicit cleanup: {builder}")',
        'failures.append(f"Explicit BuildKit container survived cleanup: {container}")',
        'if failures:',
        'raise BoundaryError("Remote BuildKit cleanup failed: " + "; ".join(failures)) from None',
    ):
        require(cleanup, fragment, context)
    require_count(cleanup, 'except (BoundaryError, OSError, subprocess.SubprocessError):\n        failures.append(', 4, context)
    require_count(cleanup, 'if resource_exists(("docker", "buildx", "inspect", builder)):', 2, context)
    require_count(cleanup, 'if resource_exists(("docker", "container", "inspect", container)):', 2, context)
    require_count(cleanup, 'raise BoundaryError(', 1, context)
    require_before(cleanup, 'failures.append("container absence verification")', 'if failures:', context)
    reject(cleanup, 'return', context)
    reject(source, "--allow-insecure-entitlement=", context)
    reject(source, "subprocess.run(", context)
    for fragment in (
        "shell=False", "stdin=subprocess.DEVNULL", "close_fds=True",
        "if len(data) > self.maximum - len(self.buffers[fd]):",
        "raise BoundedProcessError(capture.reason)",
        "deadline = loop.time() + timeout", "if loop.time() >= deadline:",
        "transport.close()",
        "cleanup_deadline = loop.time() + CLEANUP_TIMEOUT_SECONDS",
        "max(0, cleanup_deadline - loop.time())",
        "if loop.time() >= cleanup_deadline:\n                    raise BoundedProcessError(FailureReason.CLEANUP) from None",
    ):
        require(collector, fragment, "remote BuildKit bounded subprocess collector")


def validate_release_workflow(source: str) -> None:
    context = "protected Azure verifier image release workflow"
    expected_jobs = {
        "source_contract",
        "build_primary",
        "build_verification",
        "compare_scan",
        "attest_sign",
    }
    jobs_source = source.split("jobs:\n", 1)[1]
    observed_jobs = set(re.findall(r"^  ([A-Za-z0-9_-]+):\n", jobs_source, re.MULTILINE))
    if observed_jobs != expected_jobs:
        fail(
            f"{context} jobs must match the independent-runner topology exactly; "
            f"expected={sorted(expected_jobs)}, observed={sorted(observed_jobs)}."
        )

    source_job = extract_job(source, "source_contract")
    primary = extract_job(source, "build_primary")
    verification = extract_job(source, "build_verification")
    compare = extract_job(source, "compare_scan")
    attest = extract_job(source, "attest_sign")

    require(source, "name: release-azure-key-vault-verifier-image", context)
    require(source, '- "azure-verifier-v*"', context)
    require(source_job, "runs-on: ubuntu-24.04", context)
    require(source_job, "contents: read", context)
    require(source_job, "RUNNER_ENVIRONMENT: ${{ runner.environment }}", context)
    require(source_job, '[[ "${RUNNER_ENVIRONMENT}" == "github-hosted" ]]', context)
    require_count(source_job, f"uses: {CHECKOUT_ACTION}", 1, context)
    require(source_job, '"${GITHUB_REF_PROTECTED}" != "true"', context)
    require(
        source_job,
        "python3 tools/ci/validate_azure_key_vault_verifier_runtime_contract.py .",
        context,
    )
    require(source_job, "ghcr.io/${GITHUB_REPOSITORY,,}-azure-key-vault-release-verifier", context)
    reject(source_job, "packages: write", context)
    reject(source_job, "id-token: write", context)
    reject(source_job, "attestations: write", context)

    validate_release_build_job(primary, "primary")
    validate_release_build_job(verification, "verification")
    require(primary, "id: build-primary", context)
    require(verification, "id: build-verification", context)
    require(primary, "id: buildx-primary", context)
    require(verification, "id: buildx-verification", context)
    reject(primary, "build_verification", context)
    reject(verification, "build_primary", context)

    require(
        compare,
        "needs:\n      - source_contract\n      - build_primary\n      - build_verification",
        context,
    )
    require(compare, "runs-on: ubuntu-24.04", context)
    require(compare, "actions: read", context)
    require(compare, "packages: read", context)
    reject(compare, "contents: write", context)
    reject(compare, "packages: write", context)
    reject(compare, "id-token: write", context)
    reject(compare, "attestations: write", context)
    reject(compare, "actions/checkout@", context)
    require(compare, "RUNNER_ENVIRONMENT: ${{ runner.environment }}", context)
    require(compare, '"${RUNNER_ENVIRONMENT}" == "github-hosted"', context)
    require(compare, "PRIMARY_DIGEST: ${{ needs.build_primary.outputs.digest }}", context)
    require(compare, "VERIFICATION_DIGEST: ${{ needs.build_verification.outputs.digest }}", context)
    require(
        compare,
        "PRIMARY_ARTIFACT_ID: ${{ needs.build_primary.outputs.evidence_artifact_id }}",
        context,
    )
    require(
        compare,
        "VERIFICATION_ARTIFACT_ID: ${{ needs.build_verification.outputs.evidence_artifact_id }}",
        context,
    )
    require(compare, 'if [[ "${VERIFICATION_DIGEST}" != "${PRIMARY_DIGEST}" ]]; then', context)
    require_count(compare, f"uses: {DOWNLOAD_ACTION}", 3, context)
    require_count(compare, "digest-mismatch: error", 3, context)
    require(
        compare,
        "artifact-ids: ${{ needs.build_primary.outputs.evidence_artifact_id }}",
        context,
    )
    require(
        compare,
        "artifact-ids: ${{ needs.build_verification.outputs.evidence_artifact_id }}",
        context,
    )
    require_count(compare, "sha256sum --check --strict SHA256SUMS", 1, context)
    require(compare, 'load("primary", "build_primary", os.environ["PRIMARY_DIGEST"])', context)
    require(
        compare,
        'load("verification", "build_verification", os.environ["VERIFICATION_DIGEST"])',
        context,
    )
    require(compare, 'runner["environment"] != "github-hosted"', context)
    require(compare, 'primary["job"] == verification["job"]', context)
    require(compare, "coding-agent-azure-key-vault-release-verifier-reproducibility/v1", context)
    require(compare, '"runnerBoundary": "distinct-github-hosted-jobs"', context)
    require(compare, '"digestsEqual": os.environ["PRIMARY_DIGEST"] == os.environ["VERIFICATION_DIGEST"]', context)
    require(compare, "primary-build-evidence.json", context)
    require(compare, "verification-build-evidence.json", context)
    require_count(compare, f"uses: {LOGIN_ACTION}", 1, context)
    require_immutable_upload_artifact(compare, context)
    require(compare, "--severity HIGH,CRITICAL", context)
    require(compare, "--exit-code 1", context)
    require(compare, "--format cyclonedx", context)
    require(compare, "continue-on-error: true", context)
    require_before(
        compare,
        "Upload immutable compared verifier scan",
        "Enforce protected verifier vulnerability scan",
        context,
    )
    require_before(compare, "Download primary build evidence", "Revalidate independent build evidence", context)
    require_before(compare, "Download verification build evidence", "Revalidate independent build evidence", context)
    require_before(compare, "Revalidate independent build evidence", "Scan exact protected verifier digest", context)

    require(attest, "needs: compare_scan", context)
    require(attest, "environment: production-azure-verifier-image-release", context)
    require(attest, "actions: read", context)
    require(attest, "packages: write", context)
    require(attest, "id-token: write", context)
    require(attest, "attestations: write", context)
    reject(attest, "actions/checkout@", context)
    validate_github_cli_attestation_boundary(
        attest,
        "Verify current and registry-published protected verifier attestations",
        context,
    )
    require(
        attest,
        "artifact-ids: ${{ needs.compare_scan.outputs.evidence_artifact_id }}",
        context,
    )
    require(
        attest,
        "artifact-ids: ${{ needs.compare_scan.outputs.primary_build_artifact_id }}",
        context,
    )
    require(
        attest,
        "artifact-ids: ${{ needs.compare_scan.outputs.verification_build_artifact_id }}",
        context,
    )
    require_count(attest, "digest-mismatch: error", 3, context)
    require(
        attest,
        "CANDIDATE_ARTIFACT_ID: ${{ needs.compare_scan.outputs.evidence_artifact_id }}",
        context,
    )
    require(
        attest,
        "CANDIDATE_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.evidence_artifact_digest }}",
        context,
    )
    require(
        attest,
        "PRIMARY_BUILD_ARTIFACT_ID: ${{ needs.compare_scan.outputs.primary_build_artifact_id }}",
        context,
    )
    require(
        attest,
        "PRIMARY_BUILD_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.primary_build_artifact_digest }}",
        context,
    )
    require(
        attest,
        "VERIFICATION_BUILD_ARTIFACT_ID: ${{ needs.compare_scan.outputs.verification_build_artifact_id }}",
        context,
    )
    require(
        attest,
        "VERIFICATION_BUILD_ARTIFACT_DIGEST: ${{ needs.compare_scan.outputs.verification_build_artifact_digest }}",
        context,
    )
    require(attest, "attestation-upstream/primary", context)
    require(attest, "attestation-upstream/verification", context)
    require(attest, "if len(set(artifact_ids)) != len(artifact_ids):", context)
    require(attest, "Candidate and independent build artifacts must have distinct IDs.", context)
    require(attest, "def load_build_evidence(role, expected_job, relative_path):", context)
    require(attest, "primary_raw, primary = load_build_evidence(", context)
    require(attest, '"../attestation-upstream/primary/build-evidence.json"', context)
    require(attest, "verification_raw, verification = load_build_evidence(", context)
    require(attest, '"../attestation-upstream/verification/build-evidence.json"', context)
    require(attest, 'runner["environment"] != "github-hosted"', context)
    require(
        attest,
        "if candidate_primary_raw != primary_raw or candidate_verification_raw != verification_raw:",
        context,
    )
    require(attest, "Candidate build evidence copies differ from original immutable artifacts.", context)
    require(attest, "ARTIFACT_API_TOKEN: ${{ github.token }}", context)
    require(attest, 'api_url = os.environ["GITHUB_API_URL"]', context)
    require(attest, 'repository_id = os.environ["GITHUB_REPOSITORY_ID"]', context)
    require(attest, 'if api_url != "https://api.github.com":', context)
    require(attest, 'endpoint = f"{api_url}/repos/{repository}/actions/artifacts/{artifact_id}"', context)
    require(attest, 'archive_endpoint = f"{endpoint}/zip"', context)
    require(attest, '"Accept": "application/vnd.github+json"', context)
    require(attest, '"Authorization": f"Bearer {api_token}"', context)
    require(attest, '"User-Agent": "coding-agent-azure-verifier-release"', context)
    require(attest, '"X-GitHub-Api-Version": "2026-03-10"', context)
    require(attest, 'method="GET"', context)
    require(attest, 'request.get_method() != "GET"', context)
    require(attest, "request.data is not None", context)
    require(attest, "observed_request_headers != expected_request_headers", context)
    require(attest, "artifact metadata request shape drifted.", context)
    require(attest, "class NoRedirectHandler(HTTPRedirectHandler):", context)
    require(attest, "GitHub Artifact API redirects are forbidden.", context)
    require(attest, "default_verify_paths = ssl.get_default_verify_paths()", context)
    require(attest, '"SSLKEYLOGFILE",', context)
    require(attest, "default_verify_paths.openssl_cafile_env", context)
    require(attest, "default_verify_paths.openssl_capath_env", context)
    require(
        attest,
        "if any(name and os.environ.get(name) for name in trust_environment_names):",
        context,
    )
    require(attest, "Artifact metadata TLS environment overrides are forbidden.", context)
    require(
        attest,
        "tls_context = ssl.create_default_context(purpose=ssl.Purpose.SERVER_AUTH)",
        context,
    )
    require(attest, "tls_context.minimum_version = ssl.TLSVersion.TLSv1_2", context)
    require(attest, "tls_context.verify_mode != ssl.CERT_REQUIRED", context)
    require(attest, "not tls_context.check_hostname", context)
    require(attest, "tls_context.keylog_filename is not None", context)
    require(attest, "not tls_context.get_ca_certs()", context)
    require(attest, "Artifact metadata TLS context is not fail-closed.", context)
    require(
        attest,
        "artifact_opener = build_opener(\n"
        "              ProxyHandler({}),\n"
        "              NoRedirectHandler(),\n"
        "              HTTPSHandler(context=tls_context),\n"
        "          )",
        context,
    )
    require(attest, "with artifact_opener.open(request, timeout=15) as response:", context)
    require(attest, "if response.geturl() != endpoint:", context)
    require(attest, 'content_type_values = response.headers.get_all("Content-Type") or []', context)
    require(attest, 'content_encoding_values = response.headers.get_all("Content-Encoding") or []', context)
    require(attest, 'content_length_values = response.headers.get_all("Content-Length") or []', context)
    require(attest, 'transfer_encoding_values = response.headers.get_all("Transfer-Encoding") or []', context)
    require(attest, "len(content_type_values) != 1", context)
    require(
        attest,
        'response.headers.get_content_type() not in {"application/json", "application/vnd.github+json"}',
        context,
    )
    require(attest, 'response.headers.get_content_charset() not in (None, "utf-8")', context)
    require(attest, "artifact metadata response media type is invalid.", context)
    require(attest, "len(content_encoding_values) > 1", context)
    require(
        attest,
        'content_encoding_values[0].strip().lower() != "identity"',
        context,
    )
    require(attest, "artifact metadata response content encoding is invalid.", context)
    require(attest, "len(content_length_values) > 1", context)
    require(attest, "len(transfer_encoding_values) > 1", context)
    require(attest, "content_length_values and transfer_encoding_values", context)
    require(
        attest,
        'transfer_encoding_values[0].strip().lower() != "chunked"',
        context,
    )
    require(attest, "artifact metadata response framing is invalid.", context)
    require(
        attest,
        'if re.fullmatch(r"(?:0|[1-9][0-9]*)", declared_length_text) is None:',
        context,
    )
    require(attest, "if declared_length > 65536:", context)
    require(attest, "body = response.read(65537)", context)
    require(attest, "if not body or len(body) > 65536:", context)
    require(attest, "if declared_length is not None and len(body) != declared_length:", context)
    require(attest, "artifact metadata response length does not match Content-Length.", context)
    require(attest, 'metadata.get("digest") != expected_digest', context)
    require(attest, 'metadata.get("name") != expected_name', context)
    require(attest, 'metadata.get("url") != endpoint', context)
    require(attest, 'metadata.get("archive_download_url") != archive_endpoint', context)
    require(attest, 'metadata.get("expired") is not False', context)
    require(attest, 'workflow_run["id"] != int(run_id)', context)
    require(attest, 'workflow_run.get("head_sha") != os.environ["SOURCE_COMMIT"]', context)
    require(attest, 'workflow_run["repository_id"] != int(repository_id)', context)
    require(attest, 'workflow_run["head_repository_id"] != int(repository_id)', context)
    require(attest, "f\"azure-verifier-release-candidate-{os.environ['GITHUB_SHA']}-{run_id}-{run_attempt}\"", context)
    require(attest, "f\"azure-verifier-primary-build-{os.environ['GITHUB_SHA']}-{run_id}-{run_attempt}\"", context)
    require(attest, "f\"azure-verifier-verification-build-{os.environ['GITHUB_SHA']}-{run_id}-{run_attempt}\"", context)
    require(attest, "coding-agent-azure-key-vault-release-verifier-artifact-metadata/v1", context)
    require(attest, 'metadata_output = Path("artifact-metadata.json")', context)
    require(attest, "expected_reproducibility = {", context)
    require(attest, "coding-agent-azure-key-vault-release-verifier-reproducibility/v1", context)
    require(attest, '"artifactId": os.environ["PRIMARY_BUILD_ARTIFACT_ID"]', context)
    require(attest, '"artifactDigest": os.environ["PRIMARY_BUILD_ARTIFACT_DIGEST"]', context)
    require(attest, '"artifactId": os.environ["VERIFICATION_BUILD_ARTIFACT_ID"]', context)
    require(attest, '"artifactDigest": os.environ["VERIFICATION_BUILD_ARTIFACT_DIGEST"]', context)
    require(attest, '"digestsEqual": True', context)
    require(attest, '"runnerBoundary": "distinct-github-hosted-jobs"', context)
    require(attest, "if reproducibility != expected_reproducibility:", context)
    require(
        attest,
        "Downloaded reproducibility evidence differs from independent build outputs.",
        context,
    )
    require_count(attest, f"uses: {ATTEST_ACTION}", 2, context)
    require_count(attest, f"uses: {COSIGN_ACTION}", 1, context)
    require(attest, "cosign sign --yes", context)
    require(attest, "cosign sign-blob --yes", context)
    require(attest, "cosign verify-blob", context)
    require_count(
        attest,
        'identity="https://github.com/${GITHUB_REPOSITORY}/.github/workflows/release-azure-key-vault-verifier-image.yml@${GITHUB_REF}"',
        2,
        context,
    )
    require_count(attest, 'issuer="https://token.actions.githubusercontent.com"', 2, context)
    require_count(attest, '--certificate-oidc-issuer "${issuer}"', 2, context)
    require_count(attest, '--certificate-identity "${identity}"', 2, context)
    require(attest, 'bundle="${root}/release-inventory.cosign.bundle.json"', context)
    require(attest, 'signature="${root}/release-inventory.cosign.signature.txt"', context)
    require(attest, 'verification="${root}/release-inventory.cosign-verification.txt"', context)
    require_count(
        attest,
        "sha256sum --check --strict release-inventory.json.sha256",
        2,
        context,
    )
    require(attest, "--bundle-from-oci", context)
    require(attest, '--bundle "${bundle}"', context)
    require_count(attest, '--predicate-type "${predicate}"', 2, context)
    require_count(attest, '--signer-workflow "${signer_workflow}"', 2, context)
    require_count(attest, '--source-ref "${SOURCE_REF}"', 2, context)
    require_count(attest, '--source-digest "${SOURCE_COMMIT}"', 2, context)
    require_count(attest, "--deny-self-hosted-runners", 2, context)
    require(attest, 'verify provenance "https://slsa.dev/provenance/v1"', context)
    require(attest, 'verify sbom "https://cyclonedx.org/bom"', context)
    require(attest, "coding-agent-azure-key-vault-release-verifier-inventory/v1", context)
    require_count(attest, f"uses: {DOWNLOAD_ACTION}", 3, context)
    require_count(attest, "sha256sum --check --strict SHA256SUMS", 2, context)
    require_count(attest, f"uses: {LOGIN_ACTION}", 1, context)
    require_immutable_upload_artifact(attest, context)
    require_before(
        attest,
        "if any(name and os.environ.get(name) for name in trust_environment_names):",
        "tls_context = ssl.create_default_context(purpose=ssl.Purpose.SERVER_AUTH)",
        context,
    )
    require_before(
        attest,
        "tls_context = ssl.create_default_context(purpose=ssl.Purpose.SERVER_AUTH)",
        "artifact_opener = build_opener(",
        context,
    )
    require_before(
        attest,
        "artifact_opener = build_opener(",
        "with artifact_opener.open(request, timeout=15) as response:",
        context,
    )
    require_before(
        attest,
        'request.get_method() != "GET"',
        "with artifact_opener.open(request, timeout=15) as response:",
        context,
    )
    require_before(
        attest,
        'content_type_values = response.headers.get_all("Content-Type") or []',
        "body = response.read(65537)",
        context,
    )
    require_before(
        attest,
        "body = response.read(65537)",
        "if declared_length is not None and len(body) != declared_length:",
        context,
    )
    require_before(
        attest,
        "if declared_length is not None and len(body) != declared_length:",
        'metadata = json.loads(body.decode("utf-8"), object_pairs_hook=pairs)',
        context,
    )
    require_before(
        attest,
        "sha256sum --check --strict SHA256SUMS",
        "Attest exact protected verifier build provenance",
        context,
    )
    require_before(
        attest,
        "Candidate build evidence copies differ from original immutable artifacts.",
        "Attest exact protected verifier build provenance",
        context,
    )
    require_before(
        attest,
        "Downloaded reproducibility evidence differs from independent build outputs.",
        "Attest exact protected verifier build provenance",
        context,
    )
    require_before(
        attest,
        'metadata_output = Path("artifact-metadata.json")',
        "Attest exact protected verifier build provenance",
        context,
    )
    require_before(
        attest,
        "cosign sign --yes",
        "Create immutable protected verifier release inventory",
        context,
    )
    require_before(
        attest,
        "Create immutable protected verifier release inventory",
        "Sign and verify immutable protected verifier release inventory",
        context,
    )
    require_before(
        attest,
        "Sign and verify immutable protected verifier release inventory",
        "Upload attested protected verifier inventory and release evidence",
        context,
    )

def validate_production_ci(source: str) -> None:
    context = "production CI"
    command = "python3 tools/ci/validate_azure_key_vault_verifier_runtime_contract.py ."
    require_count(source, command, 1, context)
    require(
        source,
        "- name: Validate protected Azure release verifier runtime contract\n"
        f"        run: {command}",
        context,
    )


def validate(repository_root: Path) -> None:
    root = repository_root.resolve()
    validate_dockerfile(read_text(root, DOCKERFILE_PATH))
    validate_entrypoint(read_text(root, ENTRYPOINT_PATH))
    validate_runtime_workflow(read_text(root, RUNTIME_WORKFLOW_PATH))
    validate_release_workflow(read_text(root, RELEASE_WORKFLOW_PATH))
    validate_remote_buildkit_helper(
        read_text(root, REMOTE_BUILDKIT_HELPER_PATH),
        read_text(root, BOUNDED_BUILDKIT_COLLECTOR_PATH),
    )
    validate_production_ci(read_text(root, PRODUCTION_CI_PATH))


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path("."))
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)
    try:
        validate(args.repository_root)
    except (OSError, UnicodeError, ValueError) as error:
        print(f"Protected Azure release verifier runtime contract failed: {error}", file=sys.stderr)
        return 1
    print("Protected Azure release verifier runtime contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
