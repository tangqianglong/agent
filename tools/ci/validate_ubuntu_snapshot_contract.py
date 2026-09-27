#!/usr/bin/env python3
"""Fail-closed static contract for immutable Ubuntu snapshot package inputs."""

from __future__ import annotations

import argparse
import hashlib
import re
import sys
from pathlib import Path

UBUNTU_SNAPSHOT = "20260819T000000Z"
BASE_SOURCES_SHA256 = "9a4af756e974a7a6b0a447705d1d12366cfa4d860d8722b652d69d8e1b44e34f"
CA_CERTIFICATES_VERSION = "20260601~24.04.1"
GIT_VERSION = "1:2.43.0-1ubuntu7.3"
UTIL_LINUX_VERSION = "2.39.3-9ubuntu6.5"
INSTALLER = "tools/container/install-ubuntu-snapshot-packages.sh"
MANIFEST = "/usr/share/coding-agent/manifests/ubuntu-packages.tsv"
ACTIONLINT_LINT = "tools/ci/lint_github_actions.sh"
WORKFLOW_TOOL_ARCHIVE_EXTRACTOR = "tools/ci/extract_verified_tool_archive.py"
WORKFLOW_TOOL_ARCHIVE_EXTRACTOR_SHA256 = "c053fa468ac28351510189022c236e7b25d644f01027b8e76788bec43b9d8485"
ATTESTATION_CLI_VALIDATOR = "tools/ci/validate_github_attestation_cli_contract.py"
ACTIONLINT_VERSION = "1.7.12"
ACTIONLINT_LINUX_X86_64_SHA256 = "8aca8db96f1b94770f1b0d72b6dddcb1ebb8123cb3712530b08cc387b349a3d8"
ACTIONLINT_WINDOWS_X86_64_SHA256 = "6e7241b51e6817ea6a047693d8e6fed13b31819c9a0dd6c5a726e1592d22f6e9"
ZIZMOR_VERSION = "1.29.0"
ZIZMOR_LINUX_X86_64_SHA256 = "dd96df044a6e8538d5f423790f453bdd03d49e5b2bcc38214acc41a2f1297839"
ZIZMOR_WINDOWS_X86_64_SHA256 = "68a6bc6888f10bf0d53658c75885e7c1b7a0588d4c1fbc3f0ca280ad7324bf06"
SHELL_LINT = "tools/ci/lint_shell_scripts.sh"
SHELLCHECK_VERSION = "0.11.0"
SHELLCHECK_LINUX_X86_64_SHA256 = "8c3be12b05d5c177a04c29e3c78ce89ac86f1595681cab149b65b97c4e227198"
SHELLCHECK_WINDOWS_X86_64_SHA256 = "8a4e35ab0b331c85d73567b12f2a444df187f483e5079ceffa6bda1faa2e740e"


def fail(message: str) -> None:
    raise ValueError(message)


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def reject(source: str, fragment: str, context: str) -> None:
    if fragment in source:
        fail(f"{context} contains forbidden fragment: {fragment}")


def require_count(source: str, fragment: str, expected: int, context: str) -> None:
    observed = source.count(fragment)
    if observed != expected:
        fail(f"{context} must contain {expected} occurrence(s) of {fragment!r}; observed {observed}.")


def require_before(source: str, first: str, second: str, context: str) -> None:
    first_index = source.find(first)
    second_index = source.find(second)
    if first_index < 0:
        fail(f"{context} is missing required fragment: {first}")
    if second_index < 0:
        fail(f"{context} is missing required fragment: {second}")
    if first_index >= second_index:
        fail(f"{context} must place {first!r} before {second!r}.")


def read_argument(source: str, name: str, context: str) -> str:
    matches = re.findall(rf"(?m)^ARG {re.escape(name)}=([^\s]+)\s*$", source)
    if len(matches) != 1:
        fail(f"{context} must define exactly one defaulted ARG {name}; observed {len(matches)}.")
    return matches[0]


def validate_snapshot_installer_context(root: Path) -> None:
    """Require the reviewed narrow allowlist, not a partial Docker glob interpreter.

    Parent re-inclusion enables traversal, the next rule excludes every sibling,
    and only the pinned installer is re-included. The exact remaining suffix keeps
    later rules from hiding the installer or reopening transient/cache/App_Data.
    A different suffix requires an explicit contract review rather than guessing
    that an arbitrary Docker ignore expression is harmless.
    """
    context = "snapshot installer context"
    path = root / ".dockerignore"
    if path.is_symlink() or not path.is_file():
        fail(f"{context} requires a regular non-symlink .dockerignore.")
    for dockerfile in ("Dockerfile", "Dockerfile.sandbox"):
        override = root / f"{dockerfile}.dockerignore"
        if override.exists() or override.is_symlink():
            fail(f"{context} forbids Dockerfile-specific ignore overrides.")
    rules = [
        line.strip()
        for line in path.read_text(encoding="utf-8").splitlines()
        if line.strip() and not line.lstrip().startswith("#")
    ]
    exception = ["!tools/container/", "tools/container/*", f"!{INSTALLER}"]
    suffix = exception + [
        ".tmp-*", ".coding-agent-nuget-*", "**/App_Data", "**/App_Data/**"
    ]
    if any(rules.count(rule) != 1 for rule in exception) or rules[-len(suffix):] != suffix:
        fail(f"{context} must end with the unique narrow installer allowlist and protected exclusions.")


def validate(root: Path) -> None:
    validate_snapshot_installer_context(root)
    app_path = root / "Dockerfile"
    sandbox_path = root / "Dockerfile.sandbox"
    installer_path = root / INSTALLER
    actionlint_lint_path = root / ACTIONLINT_LINT
    workflow_tool_archive_extractor_path = root / WORKFLOW_TOOL_ARCHIVE_EXTRACTOR
    shell_lint_path = root / SHELL_LINT
    attributes_path = root / ".gitattributes"
    workflow_path = root / ".github/workflows/release-image.yml"
    production_workflow_path = root / ".github/workflows/production-ci.yml"
    app = app_path.read_text(encoding="utf-8")
    sandbox = sandbox_path.read_text(encoding="utf-8")
    installer_bytes = installer_path.read_bytes()
    actionlint_lint_bytes = actionlint_lint_path.read_bytes()
    if workflow_tool_archive_extractor_path.is_symlink() or not workflow_tool_archive_extractor_path.is_file():
        fail("verified workflow-tool archive extractor must be a regular non-symlink file.")
    workflow_tool_archive_extractor_bytes = workflow_tool_archive_extractor_path.read_bytes()
    shell_lint_bytes = shell_lint_path.read_bytes()
    installer = installer_bytes.decode("utf-8")
    actionlint_lint = actionlint_lint_bytes.decode("utf-8")
    workflow_tool_archive_extractor = workflow_tool_archive_extractor_bytes.decode("utf-8")
    shell_lint = shell_lint_bytes.decode("utf-8")
    attributes = attributes_path.read_text(encoding="utf-8")
    workflow = workflow_path.read_text(encoding="utf-8")
    production_workflow = production_workflow_path.read_text(encoding="utf-8")

    for content, context in (
        (installer_bytes, "Ubuntu snapshot installer"),
        (actionlint_lint_bytes, "GitHub Actions workflow quality gate"),
        (workflow_tool_archive_extractor_bytes, "verified workflow-tool archive extractor"),
        (shell_lint_bytes, "shell script quality gate"),
    ):
        if b"\r" in content:
            fail(f"{context} must be LF-only and contain no carriage-return bytes.")

    require(attributes, "*.sh text eol=lf", ".gitattributes")
    observed_extractor_sha256 = hashlib.sha256(workflow_tool_archive_extractor_bytes).hexdigest()
    if observed_extractor_sha256 != WORKFLOW_TOOL_ARCHIVE_EXTRACTOR_SHA256:
        fail(
            "verified workflow-tool archive extractor SHA-256 must be exactly "
            f"{WORKFLOW_TOOL_ARCHIVE_EXTRACTOR_SHA256}; observed {observed_extractor_sha256}."
        )
    for fragment in (
        "MAX_ENTRIES = 64",
        "MAX_MEMBER_BYTES = 128 * 1024 * 1024",
        "MAX_TOTAL_BYTES = 256 * 1024 * 1024",
        'if archive_path.stat().st_nlink != 1:',
        'if info.flag_bits & 0x1:',
        'file_type not in (0, stat.S_IFREG, stat.S_IFDIR)',
        'elif info.isreg():',
        'fail(f"tar archive member is not a regular file or directory:',
        'portable_name = name.casefold()',
        'with destination.open("xb") as output:',
        'class ArchiveCleanupError(OSError):',
        'def destination_is_absent(destination: Path) -> bool:',
        'os.lstat(destination)',
        'except FileNotFoundError:',
        'def remove_failed_destination(destination: Path) -> None:',
        'shutil.rmtree(destination)',
        'if not destination_is_absent(destination):',
        'raise ArchiveCleanupError(',
        'if archive_format in ("tar-gzip", "tar-xz"):',
        'tar_mode = "r:gz" if archive_format == "tar-gzip" else "r:xz"',
        'choices=("tar-gzip", "tar-xz", "zip")',
    ):
        require(
            workflow_tool_archive_extractor,
            fragment,
            "verified workflow-tool archive extractor",
        )
    for forbidden_fragment in (
        "ignore_errors=True",
        "os.path.lexists",
    ):
        reject(
            workflow_tool_archive_extractor,
            forbidden_fragment,
            "verified workflow-tool archive extractor",
        )

    for dockerfile, context in ((app, "application Dockerfile"), (sandbox, "sandbox Dockerfile")):
        if read_argument(dockerfile, "UBUNTU_SNAPSHOT", context) != UBUNTU_SNAPSHOT:
            fail(f"{context} Ubuntu snapshot must be exactly {UBUNTU_SNAPSHOT}.")
        if read_argument(dockerfile, "UBUNTU_BASE_SOURCES_SHA256", context) != BASE_SOURCES_SHA256:
            fail(f"{context} base ubuntu.sources SHA-256 must be exactly {BASE_SOURCES_SHA256}.")
        require_count(dockerfile, "ARG UBUNTU_SNAPSHOT\n", 1, context)
        require_count(dockerfile, "ARG UBUNTU_BASE_SOURCES_SHA256\n", 1, context)
        require(
            dockerfile,
            f"RUN --mount=type=bind,source={INSTALLER},target=/usr/local/libexec/install-ubuntu-snapshot-packages.sh,readonly",
            context,
        )
        require(dockerfile, MANIFEST, context)
        require(dockerfile, 'io.coding-agent.build.ubuntu-snapshot="${UBUNTU_SNAPSHOT}"', context)
        reject(dockerfile, "apt-get update", context)
        reject(dockerfile, "archive.ubuntu.com", context)
        reject(dockerfile, "security.ubuntu.com", context)
        reject(dockerfile, "trusted=yes", context)
        reject(dockerfile, "Check-Valid-Until=false", context)

    if read_argument(app, "CA_CERTIFICATES_VERSION", "application Dockerfile") != CA_CERTIFICATES_VERSION:
        fail("Application ca-certificates version drifted.")
    if read_argument(app, "GIT_VERSION", "application Dockerfile") != GIT_VERSION:
        fail("Application git version drifted.")
    require_count(app, "ARG CA_CERTIFICATES_VERSION\n", 1, "application Dockerfile")
    require_count(app, "ARG GIT_VERSION\n", 1, "application Dockerfile")
    require(app, '"ca-certificates=${CA_CERTIFICATES_VERSION}"', "application Dockerfile")
    require(app, '"git=${GIT_VERSION}"', "application Dockerfile")

    if read_argument(sandbox, "UTIL_LINUX_VERSION", "sandbox Dockerfile") != UTIL_LINUX_VERSION:
        fail("Sandbox util-linux version drifted.")
    require_count(sandbox, "ARG UTIL_LINUX_VERSION\n", 1, "sandbox Dockerfile")
    require(sandbox, '"util-linux=${UTIL_LINUX_VERSION}"', "sandbox Dockerfile")

    require(installer, "set -Eeuo pipefail", "Ubuntu snapshot installer")
    require(installer, 'actual_base_sources_sha256="$(sha256sum', "Ubuntu snapshot installer")
    require(installer, 'if [[ "${actual_base_sources_sha256}" != "${base_sources_sha256}" ]]', "Ubuntu snapshot installer")
    require(installer, 'snapshot_uri="https://snapshot.ubuntu.com/ubuntu/${snapshot}/"', "Ubuntu snapshot installer")
    require(installer, "Suites: noble noble-updates noble-security", "Ubuntu snapshot installer")
    require(installer, "Components: main", "Ubuntu snapshot installer")
    require(installer, "Signed-By: ${ubuntu_keyring}", "Ubuntu snapshot installer")
    require(installer, 'Acquire::AllowInsecureRepositories "false";', "Ubuntu snapshot installer")
    require(installer, 'Acquire::AllowDowngradeToInsecureRepositories "false";', "Ubuntu snapshot installer")
    require(installer, 'Acquire::Check-Valid-Until "true";', "Ubuntu snapshot installer")
    require(installer, 'Acquire::https::Verify-Peer "true";', "Ubuntu snapshot installer")
    require(installer, 'Acquire::https::Verify-Host "true";', "Ubuntu snapshot installer")
    require(installer, 'APT::Get::AllowUnauthenticated "false";', "Ubuntu snapshot installer")
    require(installer, 'apt-get install --yes --no-install-recommends --no-remove "${requested_specs[@]}"', "Ubuntu snapshot installer")
    require(installer, "coding-agent-ubuntu-package-manifest/v1", "Ubuntu snapshot installer")
    require(installer, "dpkg-query --show", "Ubuntu snapshot installer")
    require(installer, "LC_ALL=C sort", "Ubuntu snapshot installer")
    reject(installer, 'Acquire::Check-Valid-Until "false";', "Ubuntu snapshot installer")
    reject(installer, 'APT::Get::AllowUnauthenticated "true";', "Ubuntu snapshot installer")
    reject(installer, 'Acquire::AllowInsecureRepositories "true";', "Ubuntu snapshot installer")
    reject(installer, "trusted=yes", "Ubuntu snapshot installer")
    reject(installer, "noble-backports", "Ubuntu snapshot installer")

    require(
        actionlint_lint,
        f'ACTIONLINT_VERSION="{ACTIONLINT_VERSION}"',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        f'ACTIONLINT_LINUX_X86_64_SHA256="{ACTIONLINT_LINUX_X86_64_SHA256}"',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        f'ACTIONLINT_WINDOWS_X86_64_SHA256="{ACTIONLINT_WINDOWS_X86_64_SHA256}"',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        f'ZIZMOR_VERSION="{ZIZMOR_VERSION}"',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        f'ZIZMOR_LINUX_X86_64_SHA256="{ZIZMOR_LINUX_X86_64_SHA256}"',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        f'ZIZMOR_WINDOWS_X86_64_SHA256="{ZIZMOR_WINDOWS_X86_64_SHA256}"',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        f'attestation_cli_validator="${{repository_root}}/{ATTESTATION_CLI_VALIDATOR}"',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        'for python_candidate in python3 python; do',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        'python_candidate_path="$(type -P "${python_candidate}" || true)"',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        'sys.version_info.major == 3',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        '"${python_binary}" "${attestation_cli_validator}" "${repository_root}"',
        "GitHub Actions workflow quality gate",
    )
    require(actionlint_lint, "Linux)", "GitHub Actions workflow quality gate")
    require(actionlint_lint, "MINGW*|MSYS*|CYGWIN*)", "GitHub Actions workflow quality gate")
    require(
        actionlint_lint,
        'actionlint_${ACTIONLINT_VERSION}_linux_amd64.tar.gz',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        'actionlint_${ACTIONLINT_VERSION}_windows_amd64.zip',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        'https://github.com/rhysd/actionlint/releases/download/v${ACTIONLINT_VERSION}/${actionlint_archive}',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        'zizmor-x86_64-unknown-linux-gnu.tar.gz',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        'zizmor-x86_64-pc-windows-msvc.zip',
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        'https://github.com/zizmorcore/zizmor/releases/download/v${ZIZMOR_VERSION}/${zizmor_archive}',
        "GitHub Actions workflow quality gate",
    )
    for fragment in (
        "--proto '=https'",
        "--proto-redir '=https'",
        "--tlsv1.2",
        "sha256sum --check --status -",
        'find -P "${workflow_directory}" -mindepth 1 -maxdepth 1 -print0',
        'LC_ALL=C sort -z "${raw_entries}"',
        "mapfile -d '' workflow_entries",
        '"${repository_root}/.github/actionlint.yaml"',
        '"${repository_root}/.github/actionlint.yml"',
        '"${repository_root}/.github/zizmor.yml"',
        '"${repository_root}/zizmor.yml"',
        "-no-color",
        "-shellcheck=",
        "-pyflakes=",
        "--offline",
        "--no-config",
        "--no-ignores",
        "--collect workflows",
        "--strict-collection",
        "--persona auditor",
        "--min-severity low",
        "--min-confidence high",
        "--format plain",
        "--color never",
        "--render-links never",
        "--show-audit-urls never",
        "--no-progress",
    ):
        require(actionlint_lint, fragment, "GitHub Actions workflow quality gate")
    require_count(
        actionlint_lint,
        "--proto-redir '=https'",
        1,
        "GitHub Actions workflow quality gate",
    )
    require(
        actionlint_lint,
        f'verified_tool_archive_extractor="${{repository_root}}/{WORKFLOW_TOOL_ARCHIVE_EXTRACTOR}"',
        "GitHub Actions workflow quality gate",
    )
    for fragment in (
        '"${python_binary}" "${verified_tool_archive_extractor}"',
        '--format "${archive_format}"',
        '--archive "${archive_path}"',
        '--destination "${destination}"',
        '--expected-member "${expected_member}"',
        'extract_verified_archive "${actionlint_archive_format}" "${actionlint_archive_path}" "${actionlint_directory}" "${actionlint_binary_relative}"',
        'extract_verified_archive "${zizmor_archive_format}" "${zizmor_archive_path}" "${zizmor_directory}" "${zizmor_binary_relative}"',
    ):
        require(actionlint_lint, fragment, "GitHub Actions workflow quality gate")
    reject(actionlint_lint, "tar --extract", "GitHub Actions workflow quality gate")
    reject(actionlint_lint, "unzip -q", "GitHub Actions workflow quality gate")
    require_before(
        actionlint_lint,
        "for python_candidate in python3 python; do",
        'download_and_verify "${actionlint_url}"',
        "GitHub Actions workflow quality gate",
    )
    require_before(
        actionlint_lint,
        'download_and_verify "${actionlint_url}"',
        'extract_verified_archive "${actionlint_archive_format}"',
        "GitHub Actions workflow quality gate",
    )
    require(
        shell_lint,
        '"tools/ci/lint_github_actions.sh"',
        "shell script quality gate",
    )

    require(shell_lint, f'SHELLCHECK_VERSION="{SHELLCHECK_VERSION}"', "shell script quality gate")
    require(
        shell_lint,
        f'SHELLCHECK_LINUX_X86_64_SHA256="{SHELLCHECK_LINUX_X86_64_SHA256}"',
        "shell script quality gate",
    )
    require(
        shell_lint,
        f'SHELLCHECK_WINDOWS_X86_64_SHA256="{SHELLCHECK_WINDOWS_X86_64_SHA256}"',
        "shell script quality gate",
    )
    require(shell_lint, 'Linux)', "shell script quality gate")
    require(shell_lint, 'MINGW*|MSYS*|CYGWIN*)', "shell script quality gate")
    require(shell_lint, 'shellcheck-v${SHELLCHECK_VERSION}.linux.x86_64.tar.xz', "shell script quality gate")
    require(shell_lint, 'shellcheck-v${SHELLCHECK_VERSION}.zip', "shell script quality gate")
    require(
        shell_lint,
        'https://github.com/koalaman/shellcheck/releases/download/v${SHELLCHECK_VERSION}/${shellcheck_archive}',
        "shell script quality gate",
    )
    require(
        shell_lint,
        f'VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256="{WORKFLOW_TOOL_ARCHIVE_EXTRACTOR_SHA256}"',
        "shell script quality gate",
    )
    require(
        shell_lint,
        f'verified_tool_archive_extractor="${{repository_root}}/{WORKFLOW_TOOL_ARCHIVE_EXTRACTOR}"',
        "shell script quality gate",
    )
    for fragment in (
        'if [[ -n "${python_candidate_path}" ]]',
        'sys.version_info.major == 3',
        '"${VERIFIED_TOOL_ARCHIVE_EXTRACTOR_SHA256}" "${verified_tool_archive_extractor}"',
        '"${python_binary}" "${verified_tool_archive_extractor}"',
        '--format "${archive_format}"',
        '--archive "${archive_path}"',
        '--destination "${destination}"',
        '--expected-member "${expected_member}"',
        'shellcheck_directory="${work_directory}/shellcheck"',
    ):
        require(shell_lint, fragment, "shell script quality gate")
    extract_call = "\nextract_verified_archive " + "\\"
    require_count(shell_lint, extract_call, 1, "shell script quality gate")
    require_count(shell_lint, "--proto-redir '=https'", 1, "shell script quality gate")
    reject(shell_lint, "tar --extract", "shell script quality gate")
    reject(shell_lint, "unzip -q", "shell script quality gate")
    require_before(
        shell_lint,
        "for python_candidate in python3 python; do",
        'download_and_verify "${shellcheck_url}"',
        "shell script quality gate",
    )
    require_before(
        shell_lint,
        'download_and_verify "${shellcheck_url}"',
        extract_call,
        "shell script quality gate",
    )
    require(shell_lint, "--proto '=https'", "shell script quality gate")
    require(shell_lint, "--tlsv1.2", "shell script quality gate")
    require(shell_lint, "sha256sum --check --status -", "shell script quality gate")
    require(shell_lint, "grep --line-number $'\\r'", "shell script quality gate")
    require(shell_lint, "bash -n", "shell script quality gate")
    require(shell_lint, "--severity=warning", "shell script quality gate")
    require(shell_lint, '"tools/ci/lint_shell_scripts.sh"', "shell script quality gate")
    require(shell_lint, f'"{INSTALLER}"', "shell script quality gate")

    actionlint_command = f"run: bash {ACTIONLINT_LINT} ."
    lint_command = f"run: bash {SHELL_LINT} ."
    snapshot_command = "run: python3 tools/ci/validate_ubuntu_snapshot_contract.py ."
    for candidate_workflow, context in (
        (workflow, "release workflow"),
        (production_workflow, "production CI workflow"),
    ):
        require_count(candidate_workflow, actionlint_command, 1, context)
        require_count(candidate_workflow, lint_command, 1, context)
        require_count(candidate_workflow, snapshot_command, 1, context)
        require_before(candidate_workflow, actionlint_command, lint_command, context)
        require_before(candidate_workflow, lint_command, snapshot_command, context)

    expected_env = {
        "UBUNTU_SNAPSHOT": UBUNTU_SNAPSHOT,
        "UBUNTU_BASE_SOURCES_SHA256": BASE_SOURCES_SHA256,
        "CA_CERTIFICATES_VERSION": CA_CERTIFICATES_VERSION,
        "GIT_VERSION": GIT_VERSION,
        "UTIL_LINUX_VERSION": UTIL_LINUX_VERSION,
    }
    for name, value in expected_env.items():
        require_count(workflow, f'{name}: "{value}"', 1, "release workflow")

    require_count(workflow, "UBUNTU_SNAPSHOT=${{ env.UBUNTU_SNAPSHOT }}", 4, "release workflow")
    require_count(workflow, "UBUNTU_BASE_SOURCES_SHA256=${{ env.UBUNTU_BASE_SOURCES_SHA256 }}", 4, "release workflow")
    require_count(workflow, "CA_CERTIFICATES_VERSION=${{ env.CA_CERTIFICATES_VERSION }}", 2, "release workflow")
    require_count(workflow, "GIT_VERSION=${{ env.GIT_VERSION }}", 2, "release workflow")
    require_count(workflow, "UTIL_LINUX_VERSION=${{ env.UTIL_LINUX_VERSION }}", 2, "release workflow")
    require_count(workflow, "io.coding-agent.build.ubuntu-snapshot=${{ env.UBUNTU_SNAPSHOT }}", 4, "release workflow")
    require_count(workflow, "io.coding-agent.build.ubuntu-packages=", 4, "release workflow")
    require(workflow, '"schema": "coding-agent-build-reproducibility/v2"', "release workflow")
    require(workflow, '"schema": "coding-agent-published-image-subjects/v4"', "release workflow")
    require_count(workflow, '"snapshot": os.environ["UBUNTU_SNAPSHOT"]', 2, "release workflow")
    require_count(workflow, '"baseSourcesSha256": os.environ["UBUNTU_BASE_SOURCES_SHA256"]', 2, "release workflow")
    require(workflow, "Verify fixed Ubuntu snapshot package manifests in pushed images", "release workflow")
    require_count(workflow, "tools/ci/validate_ubuntu_package_manifest.py", 2, "release workflow")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", nargs="?", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        validate(args.root.resolve())
        print("Immutable Ubuntu snapshot contract passed.")
        return 0
    except (OSError, ValueError) as error:
        print(f"Immutable Ubuntu snapshot contract failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
