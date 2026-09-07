#!/usr/bin/env python3
"""Validate the fail-closed Trivy installer and its five production workflow consumers."""

from __future__ import annotations

import argparse
import hashlib
import os
import re
import stat
from pathlib import Path

TRIVY_VERSION = "0.72.0"
TRIVY_ARCHIVE_SHA256 = "bbb64b9695866ce4a7a8f5c9592002c5961cab378577fa3f8a040df362b9b2ea"
TRIVY_BINARY_SHA256 = "0e69edd134a3c338baa1a6806920773615d682b18cbc6a0cba2a3b658ef9b63e"
TRIVY_BINARY_SIZE = "168431778"
EXTRACTOR_SHA256 = "c053fa468ac28351510189022c236e7b25d644f01027b8e76788bec43b9d8485"
INSTALLER_SHA256 = "a29d7d3eba9d436487e0c0989afea5980db28fe61e22ecf5d0fe68eaa2492607"
UPLOAD_ACTION = "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a"
DOWNLOAD_ACTION = "actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c"
CHECKOUT_ACTION = "actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1"

WORKFLOWS = (
    ".github/workflows/production-ci.yml",
    ".github/workflows/release-image.yml",
    ".github/workflows/release-csi-probe-image.yml",
    ".github/workflows/release-azure-key-vault-verifier-image.yml",
)


class TrivyInstallContractError(ValueError):
    """Raised when Trivy installation drifts from the reviewed contract."""


def _display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _read_regular_text(path: Path, root: Path) -> str:
    display = _display(path, root)
    before = path.lstat()
    if stat.S_ISLNK(before.st_mode) or not stat.S_ISREG(before.st_mode):
        raise TrivyInstallContractError(f"{display}: must be a regular non-symlink file.")
    payload = path.read_bytes()
    after = path.lstat()
    identity = lambda value: (value.st_dev, value.st_ino, value.st_size, value.st_mtime_ns)
    if identity(before) != identity(after):
        raise TrivyInstallContractError(f"{display}: identity changed while it was read.")
    if payload.startswith(b"\xef\xbb\xbf") or b"\r" in payload or b"\x00" in payload:
        raise TrivyInstallContractError(f"{display}: must be canonical UTF-8/LF text.")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise TrivyInstallContractError(f"{display}: is not strict UTF-8.") from error


def _require(text: str, needle: str, label: str) -> None:
    if needle not in text:
        raise TrivyInstallContractError(f"{label}: required contract fragment is missing: {needle!r}")


def _require_count(text: str, needle: str, count: int, label: str) -> None:
    observed = text.count(needle)
    if observed != count:
        raise TrivyInstallContractError(
            f"{label}: expected {count} occurrences of {needle!r}, observed {observed}."
        )


def _job_block(workflow: str, job: str, label: str) -> str:
    match = re.search(
        rf"(?ms)^  {re.escape(job)}:\n(?P<body>.*?)(?=^  [A-Za-z0-9_-]+:\n|\Z)",
        workflow,
    )
    if match is None:
        raise TrivyInstallContractError(f"{label}: job {job!r} is missing.")
    return match.group(0)


def _step_block(job: str, step_name: str, label: str) -> str:
    match = re.search(
        rf"(?ms)^      - name: {re.escape(step_name)}\n(?P<body>.*?)(?=^      - name: |\Z)",
        job,
    )
    if match is None:
        raise TrivyInstallContractError(f"{label}: step {step_name!r} is missing.")
    return match.group(0)


def validate(root: Path) -> None:
    root = root.resolve()
    installer_path = root / "tools/ci/install_verified_trivy.sh"
    extractor_path = root / "tools/ci/extract_verified_tool_archive.py"
    installer = _read_regular_text(installer_path, root)
    extractor = _read_regular_text(extractor_path, root)
    installer_digest = hashlib.sha256(installer.encode("utf-8")).hexdigest()
    extractor_digest = hashlib.sha256(extractor.encode("utf-8")).hexdigest()
    if installer_digest != INSTALLER_SHA256:
        raise TrivyInstallContractError(
            f"tools/ci/install_verified_trivy.sh: digest drifted: {installer_digest}."
        )
    if extractor_digest != EXTRACTOR_SHA256:
        raise TrivyInstallContractError(
            f"tools/ci/extract_verified_tool_archive.py: digest drifted: {extractor_digest}."
        )

    installer_fragments = (
        f'readonly TRIVY_VERSION="{TRIVY_VERSION}"',
        f'readonly TRIVY_ARCHIVE_SHA256="{TRIVY_ARCHIVE_SHA256}"',
        f'readonly TRIVY_BINARY_SHA256="{TRIVY_BINARY_SHA256}"',
        f'readonly TRIVY_BINARY_SIZE="{TRIVY_BINARY_SIZE}"',
        f'readonly VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256="{EXTRACTOR_SHA256}"',
        "--proto '=https'",
        "--proto-redir '=https'",
        "--tlsv1.2",
        "--max-redirs 5",
        "--retry-all-errors",
        "--connect-timeout 20",
        "--max-time 300",
        'sha256sum --check --strict --status -',
        "for python_candidate in python3 python; do",
        "sys.version_info.major == 3",
        '"${python_binary}" "${extractor}"',
        "--format tar-gzip",
        "--expected-member trivy",
        '--expected-member-size "${TRIVY_BINARY_SIZE}"',
        '[[ "${GITHUB_RUN_ID:-}" =~ ^[1-9][0-9]{0,19}$ ]]',
        'install_root="${RUNNER_TEMP%/}/coding-agent-trivy-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}-${GITHUB_JOB}"',
        'printf \'%s\\n\' "${install_bin}" >> "${GITHUB_PATH}"',
    )
    for fragment in installer_fragments:
        _require(installer, fragment, "Trivy installer")
    if "tar --extract" in installer or "unzip " in installer:
        raise TrivyInstallContractError("Trivy installer: raw archive extraction is forbidden.")
    if "/usr/local/bin" in installer or "sudo " in installer:
        raise TrivyInstallContractError("Trivy installer: global or elevated installation is forbidden.")
    if installer.index("sys.version_info.major == 3") > installer.index("curl \\"):
        raise TrivyInstallContractError("Trivy installer: Python 3 must be proven before download.")
    if installer.index("archive extractor digest mismatch") > installer.index("curl \\"):
        raise TrivyInstallContractError("Trivy installer: extractor identity must be proven before download.")

    extractor_fragments = (
        "MAX_MEMBER_BYTES = 128 * 1024 * 1024",
        "MAX_EXPECTED_MEMBER_BYTES = 256 * 1024 * 1024",
        "expected_member_size: int | None = None",
        "expected tool member size mismatch",
        'parser.add_argument("--expected-member-size", type=int)',
    )
    for fragment in extractor_fragments:
        _require(extractor, fragment, "Verified archive extractor")

    workflows = {name: _read_regular_text(root / name, root) for name in WORKFLOWS}
    combined = "\n".join(workflows.values())
    _require_count(combined, "run: bash tools/ci/install_verified_trivy.sh", 3, "production workflows")
    _require_count(combined, 'bash "${TRIVY_TOOLING_DIRECTORY}/install_verified_trivy.sh"', 2, "production workflows")
    if TRIVY_ARCHIVE_SHA256 in combined or "aquasecurity/trivy/releases/download" in combined:
        raise TrivyInstallContractError("production workflows: Trivy download details must remain centralized.")
    if re.search(r"(?m)^\s*tar\s+.*\btrivy\b", combined):
        raise TrivyInstallContractError("production workflows: raw Trivy tar extraction is forbidden.")

    direct_expectations = {
        ".github/workflows/production-ci.yml": 1,
        ".github/workflows/release-image.yml": 1,
        ".github/workflows/release-csi-probe-image.yml": 1,
        ".github/workflows/release-azure-key-vault-verifier-image.yml": 0,
    }
    for name, expected in direct_expectations.items():
        _require_count(
            workflows[name],
            "run: bash tools/ci/install_verified_trivy.sh",
            expected,
            name,
        )

    release = workflows[".github/workflows/release-image.yml"]
    azure = workflows[".github/workflows/release-azure-key-vault-verifier-image.yml"]
    artifact_specs = (
        (
            release,
            "release-image.yml",
            "publish",
            "sign",
            "release-trivy-tooling-${{ github.run_id }}-${{ github.run_attempt }}",
            "artifacts/release-trivy-tooling/",
            "${{ needs.publish.outputs.trivy_tooling_artifact_id }}",
            "${{ needs.publish.outputs.trivy_tooling_artifact_digest }}",
            "${{ runner.temp }}/release-trivy-tooling-${{ github.run_id }}-${{ github.run_attempt }}",
        ),
        (
            azure,
            "release-azure-key-vault-verifier-image.yml",
            "build_primary",
            "compare_scan",
            "azure-verifier-trivy-tooling-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}",
            "artifacts/azure-verifier-trivy-tooling/",
            "${{ needs.build_primary.outputs.trivy_tooling_artifact_id }}",
            "${{ needs.build_primary.outputs.trivy_tooling_artifact_digest }}",
            "${{ runner.temp }}/azure-verifier-trivy-tooling-${{ github.run_id }}-${{ github.run_attempt }}",
        ),
    )
    for workflow, label, producer_job, consumer_job, artifact_name, upload_path, artifact_id, artifact_digest, download_path in artifact_specs:
        producer = _job_block(workflow, producer_job, label)
        consumer = _job_block(workflow, consumer_job, label)
        upload_step = _step_block(producer, "Upload exact Trivy installer tooling", f"{label}:{producer_job}")
        prepare_step = _step_block(producer, "Prepare exact Trivy installer tooling artifact", f"{label}:{producer_job}")
        download_step = _step_block(consumer, "Download exact Trivy tooling artifact by ID", f"{label}:{consumer_job}")
        verify_step = _step_block(consumer, "Verify and run exact Trivy installer tooling", f"{label}:{consumer_job}")
        _require_count(upload_step, f"uses: {UPLOAD_ACTION}", 1, f"{label}:{producer_job}")
        for fragment in (
            f"name: {artifact_name}",
            f"path: {upload_path}",
            "if-no-files-found: error",
            "include-hidden-files: false",
            "overwrite: false",
            "retention-days: 1",
        ):
            _require(upload_step, fragment, f"{label}:{producer_job}")
        for fragment in (
            INSTALLER_SHA256,
            EXTRACTOR_SHA256,
            "cp --no-clobber -- tools/ci/install_verified_trivy.sh",
            "cp --no-clobber -- tools/ci/extract_verified_tool_archive.py",
        ):
            _require(prepare_step, fragment, f"{label}:{producer_job}")
        for fragment in (
            "trivy_tooling_artifact_id: ${{ steps.upload-trivy-tooling.outputs.artifact-id }}",
            "trivy_tooling_artifact_digest: ${{ steps.upload-trivy-tooling.outputs.artifact-digest }}",
        ):
            _require(producer, fragment, f"{label}:{producer_job}")
        _require_count(download_step, f"uses: {DOWNLOAD_ACTION}", 1, f"{label}:{consumer_job} Trivy tooling")
        for fragment in (
            f"artifact-ids: {artifact_id}",
            f"path: {download_path}",
            "merge-multiple: false",
            "digest-mismatch: error",
        ):
            _require(download_step, fragment, f"{label}:{consumer_job}")
        _require(consumer, "actions: read", f"{label}:{consumer_job}")
        for fragment in (
            f"TRIVY_TOOLING_ARTIFACT_DIGEST: {artifact_digest}",
            "set(entries) != set(expected)",
            "not stat.S_ISREG(metadata.st_mode)",
            "metadata.st_nlink != 1",
            "len(payload) > 131072",
            INSTALLER_SHA256,
            EXTRACTOR_SHA256,
        ):
            _require(verify_step, fragment, f"{label}:{consumer_job}")
        if CHECKOUT_ACTION in consumer or re.search(r"uses: actions/checkout@", consumer):
            raise TrivyInstallContractError(f"{label}:{consumer_job}: no-checkout isolation drifted.")
        if consumer.index("Download exact Trivy tooling artifact by ID") > consumer.index("Verify and run exact Trivy installer tooling"):
            raise TrivyInstallContractError(f"{label}:{consumer_job}: tooling must be downloaded before execution.")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".", type=Path)
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    try:
        validate(args.root)
    except (OSError, TrivyInstallContractError) as error:
        print(f"Trivy install contract failed: {error}", file=os.sys.stderr)
        return 1
    print("Trivy install contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
