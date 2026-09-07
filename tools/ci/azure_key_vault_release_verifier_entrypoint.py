#!/usr/bin/env python3
"""Fixed entrypoint for the isolated Azure Key Vault release verifier image."""

from __future__ import annotations

import argparse
import os
import re
import stat
import sys
from pathlib import Path

INPUT_ROOT = Path("/inputs")
MANIFEST_PATH = INPUT_ROOT / "rendered-release.yaml"
EXPECTATIONS_PATH = INPUT_ROOT / "release-expectations.json"
TOOLCHAIN_MANIFEST_PATH = INPUT_ROOT / "release-toolchain.json"
EXPECTED_INPUT_NAMES = frozenset(
    {
        MANIFEST_PATH.name,
        EXPECTATIONS_PATH.name,
        TOOLCHAIN_MANIFEST_PATH.name,
    }
)
VERIFIER_ROOT = Path("/opt/coding-agent-verifier")
VALIDATOR_PATH = VERIFIER_ROOT / "tools/ci/validate_azure_key_vault_release_manifest.py"
PYTHON_PATH = Path("/usr/local/bin/python3")
SHA256 = re.compile(r"^[0-9a-f]{64}$", re.ASCII)
SOURCE_COMMIT = re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$", re.ASCII)
CHANGE_ID = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}$", re.ASCII)
ZERO_SHA256 = "0" * 64


class EntrypointError(ValueError):
    """Raised when the protected verifier invocation is not canonical."""


def fail(message: str) -> None:
    raise EntrypointError(message)


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--expected-expectations-sha256", required=True)
    parser.add_argument("--expected-toolchain-manifest-sha256", required=True)
    parser.add_argument("--expected-source-commit", required=True)
    parser.add_argument("--expected-change-id", required=True)
    return parser.parse_args(argv)


def validate_approved_values(args: argparse.Namespace) -> None:
    for value, label in (
        (args.expected_expectations_sha256, "expectations SHA-256"),
        (args.expected_toolchain_manifest_sha256, "toolchain-manifest SHA-256"),
    ):
        if SHA256.fullmatch(value) is None or value == ZERO_SHA256:
            fail(f"Externally approved {label} is not canonical.")
    if (
        SOURCE_COMMIT.fullmatch(args.expected_source_commit) is None
        or set(args.expected_source_commit) == {"0"}
    ):
        fail("Externally approved source commit is not canonical.")
    if CHANGE_ID.fullmatch(args.expected_change_id) is None:
        fail("Externally approved change ID is not canonical.")


def validate_regular_file(
    path: Path,
    context: str,
    *,
    require_read_only: bool,
) -> None:
    try:
        metadata = path.lstat()
    except OSError as error:
        raise EntrypointError(f"{context} is missing or inaccessible.") from error
    if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISREG(metadata.st_mode):
        fail(f"{context} must be a regular non-symlink file.")
    if metadata.st_nlink != 1:
        fail(f"{context} must have exactly one hard link.")
    if metadata.st_size <= 0:
        fail(f"{context} must not be empty.")
    if require_read_only and os.access(path, os.W_OK):
        fail(f"{context} must not be writable by the verifier identity.")


def validate_input_directory(
    root: Path = INPUT_ROOT,
    *,
    require_read_only: bool = True,
) -> None:
    try:
        metadata = root.lstat()
    except OSError as error:
        raise EntrypointError("Verifier input directory is missing or inaccessible.") from error
    if stat.S_ISLNK(metadata.st_mode) or not stat.S_ISDIR(metadata.st_mode):
        fail("Verifier input root must be a non-symlink directory.")
    try:
        entries = list(os.scandir(root))
    except OSError as error:
        raise EntrypointError("Verifier input directory could not be enumerated.") from error
    observed = {entry.name for entry in entries}
    if len(entries) != len(EXPECTED_INPUT_NAMES) or observed != EXPECTED_INPUT_NAMES:
        fail("Verifier input directory must contain exactly the three reviewed input files.")
    for name, context in (
        (MANIFEST_PATH.name, "Rendered release manifest"),
        (EXPECTATIONS_PATH.name, "Release expectations"),
        (TOOLCHAIN_MANIFEST_PATH.name, "Release toolchain manifest"),
    ):
        validate_regular_file(
            root / name,
            context,
            require_read_only=require_read_only,
        )


def validate_image_toolchain() -> None:
    validate_regular_file(
        VALIDATOR_PATH,
        "Image-baked Azure release validator",
        require_read_only=True,
    )
    try:
        python_metadata = PYTHON_PATH.stat()
    except OSError as error:
        raise EntrypointError("Image-baked Python interpreter is missing.") from error
    if not stat.S_ISREG(python_metadata.st_mode):
        fail("Image-baked Python interpreter must resolve to a regular file.")
    if os.access(PYTHON_PATH, os.W_OK):
        fail("Image-baked Python interpreter must not be writable by the verifier identity.")


def sanitized_environment() -> dict[str, str]:
    return {
        "HOME": "/nonexistent",
        "LANG": "C.UTF-8",
        "LC_ALL": "C.UTF-8",
        "PATH": "/usr/local/bin:/usr/bin:/bin",
        "PYTHONHASHSEED": "0",
        "PYTHONNOUSERSITE": "1",
        "PYTHONDONTWRITEBYTECODE": "1",
        "PYTHONUNBUFFERED": "1",
    }


def validator_command(args: argparse.Namespace) -> list[str]:
    return [
        PYTHON_PATH.as_posix(),
        "-I",
        "-B",
        VALIDATOR_PATH.as_posix(),
        "--manifest",
        MANIFEST_PATH.as_posix(),
        "--expectations",
        EXPECTATIONS_PATH.as_posix(),
        "--toolchain-manifest",
        TOOLCHAIN_MANIFEST_PATH.as_posix(),
        "--expected-expectations-sha256",
        args.expected_expectations_sha256,
        "--expected-toolchain-manifest-sha256",
        args.expected_toolchain_manifest_sha256,
        "--expected-source-commit",
        args.expected_source_commit,
        "--expected-change-id",
        args.expected_change_id,
    ]


def main(argv: list[str] | None = None) -> int:
    try:
        args = parse_args(sys.argv[1:] if argv is None else argv)
        validate_approved_values(args)
        validate_input_directory()
        validate_image_toolchain()
        os.chdir(VERIFIER_ROOT)
        os.umask(0o077)
        command = validator_command(args)
        os.execve(os.fspath(PYTHON_PATH), command, sanitized_environment())
    except (EntrypointError, OSError) as error:
        print(f"Azure release verifier entrypoint failed: {error}", file=sys.stderr)
        return 1
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
