#!/usr/bin/env python3
"""Safely extract a checksum-verified CI tool archive into a new directory."""

from __future__ import annotations

import argparse
import os
import shutil
import stat
import tarfile
import unicodedata
import zipfile
from dataclasses import dataclass
from pathlib import Path, PurePosixPath
from typing import BinaryIO, Iterable

MAX_ENTRIES = 64
MAX_MEMBER_BYTES = 128 * 1024 * 1024
MAX_EXPECTED_MEMBER_BYTES = 256 * 1024 * 1024
MAX_TOTAL_BYTES = 256 * 1024 * 1024
MAX_PATH_BYTES = 240
MAX_PATH_DEPTH = 8
COPY_BUFFER_BYTES = 1024 * 1024
WINDOWS_RESERVED_NAMES = {
    "con", "prn", "aux", "nul",
    *(f"com{index}" for index in range(1, 10)),
    *(f"lpt{index}" for index in range(1, 10)),
}


class ArchiveSafetyError(ValueError):
    """Raised when an archive violates the extraction policy."""


class ArchiveCleanupError(OSError):
    """Raised when a failed extraction cannot prove destination cleanup."""

    def __init__(
        self,
        destination: Path,
        extraction_error: Exception,
        cleanup_error: Exception,
    ) -> None:
        self.destination = destination
        self.extraction_error = extraction_error
        self.cleanup_error = cleanup_error
        super().__init__(
            "archive extraction failed with "
            f"{type(extraction_error).__name__}: {extraction_error}; "
            f"cleanup could not remove {destination}: "
            f"{type(cleanup_error).__name__}: {cleanup_error}"
        )


@dataclass(frozen=True)
class Member:
    name: str
    size: int
    is_directory: bool
    source: object


def fail(message: str) -> None:
    raise ArchiveSafetyError(message)


def canonical_member_name(raw_name: str) -> str:
    if not raw_name or "\\" in raw_name or "\x00" in raw_name:
        fail(f"archive member has an unsafe path: {raw_name!r}")
    if raw_name.startswith("/") or ":" in raw_name:
        fail(f"archive member has an absolute or platform-specific path: {raw_name!r}")

    trimmed = raw_name[:-1] if raw_name.endswith("/") else raw_name
    parts = PurePosixPath(trimmed).parts
    if not parts or any(part in ("", ".", "..") for part in parts):
        fail(f"archive member has a non-canonical path: {raw_name!r}")
    for part in parts:
        if any(ord(character) < 32 or ord(character) == 127 for character in part):
            fail(f"archive member path contains control characters: {raw_name!r}")
        if part.endswith((" ", ".")) or part.split(".", 1)[0].casefold() in WINDOWS_RESERVED_NAMES:
            fail(f"archive member path is not portable: {raw_name!r}")
    if len(parts) > MAX_PATH_DEPTH or len(trimmed.encode("utf-8")) > MAX_PATH_BYTES:
        fail(f"archive member path exceeds policy bounds: {raw_name!r}")
    canonical = "/".join(parts)
    if canonical != trimmed or unicodedata.normalize("NFC", canonical) != canonical:
        fail(f"archive member path is not canonical: {raw_name!r}")
    return canonical


def validate_members(
    members: Iterable[Member],
    expected_member: str,
    expected_member_size: int | None = None,
) -> list[Member]:
    expected = canonical_member_name(expected_member)
    if expected_member_size is not None and not 0 < expected_member_size <= MAX_EXPECTED_MEMBER_BYTES:
        fail(
            "expected tool member size must be positive and no greater than "
            f"{MAX_EXPECTED_MEMBER_BYTES} bytes"
        )
    observed: list[Member] = []
    names: set[str] = set()
    portable_names: set[str] = set()
    total_bytes = 0
    expected_count = 0

    for member in members:
        name = canonical_member_name(member.name)
        portable_name = name.casefold()
        if name in names or portable_name in portable_names:
            fail(f"archive contains a duplicate or non-portable colliding member: {name}")
        names.add(name)
        portable_names.add(portable_name)
        if len(names) > MAX_ENTRIES:
            fail(f"archive contains more than {MAX_ENTRIES} members")
        member_limit = MAX_MEMBER_BYTES
        if name == expected and expected_member_size is not None:
            if member.size != expected_member_size:
                fail(
                    f"expected tool member size mismatch for {name}: "
                    f"expected {expected_member_size}, observed {member.size}"
                )
            member_limit = expected_member_size
        if member.size < 0 or member.size > member_limit:
            fail(f"archive member size exceeds policy bounds: {name}")
        if member.is_directory and member.size != 0:
            fail(f"archive directory member contains data: {name}")
        if not member.is_directory:
            total_bytes += member.size
            if total_bytes > MAX_TOTAL_BYTES:
                fail(f"archive expands beyond {MAX_TOTAL_BYTES} bytes")
        if name == expected:
            if member.is_directory:
                fail(f"expected tool member is a directory: {name}")
            expected_count += 1
        observed.append(Member(name, member.size, member.is_directory, member.source))

    if expected_count != 1:
        fail(f"archive must contain exactly one expected tool member {expected!r}; observed {expected_count}")
    return observed


def tar_members(archive: tarfile.TarFile) -> list[Member]:
    result: list[Member] = []
    for info in archive.getmembers():
        if info.isdir():
            result.append(Member(info.name, info.size, True, info))
        elif info.isreg():
            result.append(Member(info.name, info.size, False, info))
        else:
            fail(f"tar archive member is not a regular file or directory: {info.name!r}")
    return result


def zip_members(archive: zipfile.ZipFile) -> list[Member]:
    result: list[Member] = []
    for info in archive.infolist():
        if info.flag_bits & 0x1:
            fail(f"zip archive contains an encrypted member: {info.filename!r}")
        unix_mode = (info.external_attr >> 16) & 0xFFFF
        file_type = stat.S_IFMT(unix_mode)
        is_directory = info.is_dir()
        if file_type not in (0, stat.S_IFREG, stat.S_IFDIR):
            fail(f"zip archive member is not a regular file or directory: {info.filename!r}")
        if (file_type == stat.S_IFDIR and not is_directory) or (
            is_directory and file_type not in (0, stat.S_IFDIR)
        ):
            fail(f"zip directory metadata disagrees with its path: {info.filename!r}")
        if info.file_size > 0 and info.compress_size == 0:
            fail(f"zip member has an invalid zero compressed size: {info.filename!r}")
        result.append(Member(info.filename, info.file_size, is_directory, info))
    return result


def copy_exact(
    source: BinaryIO,
    destination: Path,
    advertised_size: int,
    maximum_size: int,
) -> None:
    written = 0
    with destination.open("xb") as output:
        while True:
            chunk = source.read(COPY_BUFFER_BYTES)
            if not chunk:
                break
            written += len(chunk)
            if written > advertised_size or written > maximum_size:
                fail(f"archive member expanded beyond its advertised size: {destination.name}")
            output.write(chunk)
        output.flush()
        os.fsync(output.fileno())
    if written != advertised_size:
        fail(
            f"archive member size mismatch for {destination.name}: "
            f"expected {advertised_size}, extracted {written}"
        )


def ensure_directory(root: Path, relative: str) -> Path:
    current = root
    for part in PurePosixPath(relative).parts:
        current = current / part
        if current.exists():
            if current.is_symlink() or not current.is_dir():
                fail(f"archive extraction path collides with a non-directory: {relative}")
        else:
            current.mkdir(mode=0o700)
    return current


def extract_members(
    members: list[Member],
    destination: Path,
    expected_member: str,
    expected_member_size: int | None,
    opener,
) -> None:
    expected = canonical_member_name(expected_member)
    for member in members:
        target = destination.joinpath(*PurePosixPath(member.name).parts)
        if member.is_directory:
            ensure_directory(destination, member.name)
            continue
        parent_name = str(PurePosixPath(member.name).parent)
        if parent_name != ".":
            ensure_directory(destination, parent_name)
        maximum_size = (
            expected_member_size
            if member.name == expected and expected_member_size is not None
            else MAX_MEMBER_BYTES
        )
        with opener(member.source) as source:
            copy_exact(source, target, member.size, maximum_size)
        os.chmod(target, 0o700 if member.name == expected else 0o600)


def validate_archive_path(archive_path: Path) -> None:
    if archive_path.is_symlink() or not archive_path.is_file():
        fail("archive must be a regular non-symlink file")
    if archive_path.stat().st_nlink != 1:
        fail("archive must not be hardlinked")


def create_destination(destination: Path) -> None:
    if destination.exists() or destination.is_symlink():
        fail("extraction destination must not already exist")
    parent = destination.parent
    if parent.is_symlink() or not parent.is_dir():
        fail("extraction destination parent must be a real directory")
    destination.mkdir(mode=0o700)


def destination_is_absent(destination: Path) -> bool:
    """Prove namespace absence without swallowing an indeterminate probe."""
    try:
        os.lstat(destination)
    except FileNotFoundError:
        return True
    except OSError as error:
        raise OSError(
            f"could not verify archive extraction destination absence: {destination}"
        ) from error
    return False


def remove_failed_destination(destination: Path) -> None:
    """Remove a partial extraction and prove the root path disappeared."""
    if destination_is_absent(destination):
        return
    try:
        shutil.rmtree(destination)
    except FileNotFoundError:
        if not destination_is_absent(destination):
            raise
    if not destination_is_absent(destination):
        raise OSError(
            "archive extraction cleanup returned before the destination "
            f"disappeared: {destination}"
        )


def extract(
    archive_format: str,
    archive_path: Path,
    destination: Path,
    expected_member: str,
    expected_member_size: int | None = None,
) -> None:
    validate_archive_path(archive_path)
    create_destination(destination)
    try:
        if archive_format in ("tar-gzip", "tar-xz"):
            tar_mode = "r:gz" if archive_format == "tar-gzip" else "r:xz"
            with tarfile.open(archive_path, mode=tar_mode) as archive:
                members = validate_members(
                    tar_members(archive), expected_member, expected_member_size
                )
                extract_members(
                    members,
                    destination,
                    expected_member,
                    expected_member_size,
                    lambda source: archive.extractfile(source),
                )
        elif archive_format == "zip":
            with zipfile.ZipFile(archive_path, mode="r") as archive:
                members = validate_members(
                    zip_members(archive), expected_member, expected_member_size
                )
                extract_members(
                    members,
                    destination,
                    expected_member,
                    expected_member_size,
                    lambda source: archive.open(source, mode="r"),
                )
        else:
            fail(f"unsupported archive format: {archive_format}")
    except Exception as extraction_error:
        try:
            remove_failed_destination(destination)
        except Exception as cleanup_error:
            raise ArchiveCleanupError(
                destination,
                extraction_error,
                cleanup_error,
            ) from cleanup_error
        raise


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--format", required=True, choices=("tar-gzip", "tar-xz", "zip"))
    parser.add_argument("--archive", required=True, type=Path)
    parser.add_argument("--destination", required=True, type=Path)
    parser.add_argument("--expected-member", required=True)
    parser.add_argument("--expected-member-size", type=int)
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    try:
        extract(
            args.format,
            args.archive,
            args.destination,
            args.expected_member,
            args.expected_member_size,
        )
    except (ArchiveSafetyError, OSError, tarfile.TarError, zipfile.BadZipFile, EOFError) as error:
        print(f"Verified tool archive extraction failed: {error}", file=os.sys.stderr)
        return 1
    print(f"Verified tool archive extracted safely: {args.expected_member}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
