#!/usr/bin/env python3
"""Fail closed when first-party repository text is not canonical UTF-8/LF."""

from __future__ import annotations

import argparse
import os
import stat
import sys
from pathlib import Path

MAX_TEXT_FILE_BYTES = 16 * 1024 * 1024
FORBIDDEN_ASCII_CONTROL_BYTES = frozenset(
    (*range(0x01, 0x09), 0x0B, 0x0C, *range(0x0E, 0x20), 0x7F)
)
FORBIDDEN_UNRESOLVED_PLACEHOLDERS = (b"$" + b"tuple",)
EXCLUDED_DIRECTORY_NAMES = frozenset(
    name.casefold()
    for name in (
        ".git",
        ".vs",
        ".idea",
        ".vscode",
        "bin",
        "obj",
        "artifacts",
        "TestResults",
        "node_modules",
        "packages",
        ".pytest_cache",
        "__pycache__",
    )
)
TEXT_SUFFIXES = frozenset(
    {
        ".cs",
        ".csproj",
        ".slnx",
        ".props",
        ".targets",
        ".json",
        ".js",
        ".mjs",
        ".cjs",
        ".md",
        ".py",
        ".ps1",
        ".sh",
        ".sql",
        ".yml",
        ".yaml",
        ".toml",
        ".config",
        ".editorconfig",
        ".gitattributes",
        ".gitignore",
        ".dockerignore",
        ".txt",
        ".xml",
    }
)
EXACT_TEXT_FILE_NAMES = frozenset(
    {
        ".dockerignore",
        ".editorconfig",
        ".gitattributes",
        ".gitignore",
        "CODEOWNERS",
        "Dockerfile",
        "LICENSE",
        "NOTICE",
    }
)


class RepositoryTextHygieneError(ValueError):
    """Raised when a repository input violates the text hygiene contract."""


def _relative_display(path: Path, root: Path) -> str:
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def _is_link_like(path: Path) -> bool:
    if path.is_symlink():
        return True
    is_junction = getattr(os.path, "isjunction", None)
    return bool(is_junction is not None and is_junction(path))


def _is_candidate(path: Path) -> bool:
    name = path.name
    return (
        name in EXACT_TEXT_FILE_NAMES
        or name.startswith("Dockerfile.")
        or path.suffix.casefold() in TEXT_SUFFIXES
    )


def _identity(metadata: os.stat_result) -> tuple[int, int, int, int, int]:
    return (
        metadata.st_dev,
        metadata.st_ino,
        metadata.st_mode,
        metadata.st_size,
        metadata.st_mtime_ns,
    )


def _read_regular_file(path: Path, root: Path) -> bytes:
    display = _relative_display(path, root)
    before = path.lstat()
    if stat.S_ISLNK(before.st_mode) or _is_link_like(path):
        raise RepositoryTextHygieneError(f"{display}: candidate must not be a symbolic link or junction.")
    if not stat.S_ISREG(before.st_mode):
        raise RepositoryTextHygieneError(f"{display}: candidate must be a regular file.")
    if before.st_size > MAX_TEXT_FILE_BYTES:
        raise RepositoryTextHygieneError(
            f"{display}: candidate exceeds the {MAX_TEXT_FILE_BYTES}-byte text limit."
        )

    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_CLOEXEC", 0)
    flags |= getattr(os, "O_NOFOLLOW", 0)
    descriptor = os.open(path, flags)
    try:
        opened = os.fstat(descriptor)
        if not stat.S_ISREG(opened.st_mode):
            raise RepositoryTextHygieneError(f"{display}: opened candidate is not a regular file.")
        if _identity(opened) != _identity(before):
            raise RepositoryTextHygieneError(f"{display}: candidate identity changed before it was read.")

        chunks: list[bytes] = []
        total = 0
        while True:
            chunk = os.read(descriptor, min(1024 * 1024, MAX_TEXT_FILE_BYTES + 1 - total))
            if not chunk:
                break
            chunks.append(chunk)
            total += len(chunk)
            if total > MAX_TEXT_FILE_BYTES:
                raise RepositoryTextHygieneError(
                    f"{display}: candidate exceeds the {MAX_TEXT_FILE_BYTES}-byte text limit."
                )
        content = b"".join(chunks)
    finally:
        os.close(descriptor)

    after = path.lstat()
    if _identity(after) != _identity(before) or _is_link_like(path):
        raise RepositoryTextHygieneError(f"{display}: candidate identity changed while it was read.")
    return content


def _validate_content(path: Path, root: Path, content: bytes) -> None:
    display = _relative_display(path, root)
    if content.startswith(b"\xef\xbb\xbf"):
        raise RepositoryTextHygieneError(f"{display}: UTF-8 BOM is forbidden.")
    if b"\x00" in content:
        raise RepositoryTextHygieneError(f"{display}: NUL bytes are forbidden.")
    if b"\r" in content:
        raise RepositoryTextHygieneError(
            f"{display}: carriage-return bytes are forbidden; repository text must be LF-only."
        )
    tab_offset = content.find(b"\t")
    if tab_offset >= 0:
        raise RepositoryTextHygieneError(
            f"{display}: horizontal-tab bytes are forbidden (byte offset {tab_offset}); use spaces."
        )
    for byte_value in FORBIDDEN_ASCII_CONTROL_BYTES:
        offset = content.find(bytes((byte_value,)))
        if offset >= 0:
            raise RepositoryTextHygieneError(
                f"{display}: ASCII control byte 0x{byte_value:02x} is forbidden "
                f"(byte offset {offset})."
            )
    for placeholder in FORBIDDEN_UNRESOLVED_PLACEHOLDERS:
        offset = content.find(placeholder)
        if offset >= 0:
            value = placeholder.decode("ascii")
            raise RepositoryTextHygieneError(
                f"{display}: unresolved repository placeholder {value!r} is forbidden "
                f"(byte offset {offset})."
            )
    try:
        content.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        raise RepositoryTextHygieneError(
            f"{display}: content is not strict UTF-8 (byte offset {error.start})."
        ) from error


def validate(repository_root: Path) -> int:
    """Validate candidate files and return the number of files checked."""

    root = repository_root.absolute()
    root_metadata = root.lstat()
    if stat.S_ISLNK(root_metadata.st_mode) or _is_link_like(root):
        raise RepositoryTextHygieneError("Repository root must not be a symbolic link or junction.")
    if not stat.S_ISDIR(root_metadata.st_mode):
        raise RepositoryTextHygieneError(f"Repository root is not a directory: {root}")

    checked = 0

    def fail_walk(error: OSError) -> None:
        raise error

    for directory, directory_names, file_names in os.walk(
        root,
        topdown=True,
        onerror=fail_walk,
        followlinks=False,
    ):
        current = Path(directory)
        retained_directories: list[str] = []
        for name in sorted(directory_names):
            if name.casefold() in EXCLUDED_DIRECTORY_NAMES:
                continue
            child = current / name
            if _is_link_like(child):
                display = _relative_display(child, root)
                raise RepositoryTextHygieneError(
                    f"{display}: traversed directories must not be symbolic links or junctions."
                )
            retained_directories.append(name)
        directory_names[:] = retained_directories

        for name in sorted(file_names):
            path = current / name
            if not _is_candidate(path):
                continue
            content = _read_regular_file(path, root)
            _validate_content(path, root, content)
            checked += 1

    return checked


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Validate strict UTF-8, no-BOM, no-NUL, LF-only first-party repository text."
    )
    parser.add_argument(
        "repository_root",
        nargs="?",
        type=Path,
        default=Path.cwd(),
        help="Repository root to validate (default: current directory).",
    )
    args = parser.parse_args()

    try:
        checked = validate(args.repository_root)
        print(f"Repository text hygiene gate passed: validated {checked} file(s).")
        return 0
    except (OSError, RepositoryTextHygieneError) as error:
        print(f"Repository text hygiene gate failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
