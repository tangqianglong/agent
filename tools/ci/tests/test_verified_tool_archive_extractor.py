from __future__ import annotations

import importlib.util
import io
import os
import stat
import sys
import tarfile
import tempfile
import unittest
import warnings
import zipfile
from pathlib import Path
from types import ModuleType
from unittest import mock

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]


def load_module() -> ModuleType:
    path = REPOSITORY_ROOT / "tools/ci/extract_verified_tool_archive.py"
    spec = importlib.util.spec_from_file_location("verified_tool_archive_extractor", path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Could not load module from {path}.")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


extractor = load_module()


class VerifiedToolArchiveExtractorTests(unittest.TestCase):
    @staticmethod
    def write_tar(
        path: Path,
        entries: list[tuple[str, bytes, bytes]],
        mode: str = "w:gz",
    ) -> None:
        with tarfile.open(path, mode=mode) as archive:
            for name, kind, data in entries:
                info = tarfile.TarInfo(name)
                info.mtime = 0
                if kind == b"file":
                    info.size = len(data)
                    info.mode = 0o755
                    archive.addfile(info, io.BytesIO(data))
                elif kind == b"directory":
                    info.type = tarfile.DIRTYPE
                    info.size = 0
                    archive.addfile(info)
                elif kind == b"directory-data":
                    info.type = tarfile.DIRTYPE
                    info.size = len(data)
                    archive.addfile(info, io.BytesIO(data))
                elif kind == b"symlink":
                    info.type = tarfile.SYMTYPE
                    info.linkname = "tool"
                    archive.addfile(info)
                elif kind == b"hardlink":
                    info.type = tarfile.LNKTYPE
                    info.linkname = "tool"
                    archive.addfile(info)
                elif kind == b"fifo":
                    info.type = tarfile.FIFOTYPE
                    archive.addfile(info)
                else:
                    raise AssertionError(f"Unknown test entry kind: {kind!r}")

    @staticmethod
    def write_zip(path: Path, entries: list[tuple[zipfile.ZipInfo | str, bytes]]) -> None:
        with zipfile.ZipFile(path, mode="w", compression=zipfile.ZIP_DEFLATED) as archive:
            with warnings.catch_warnings():
                warnings.simplefilter("ignore", UserWarning)
                for name, data in entries:
                    archive.writestr(name, data)

    def test_extracts_valid_tar_gzip_and_sanitizes_permissions(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.tar.gz"
            destination = root / "output"
            self.write_tar(
                archive,
                [("docs", b"directory", b""), ("docs/LICENSE", b"file", b"license"), ("tool", b"file", b"binary")],
            )

            extractor.extract("tar-gzip", archive, destination, "tool")

            self.assertEqual(b"binary", (destination / "tool").read_bytes())
            self.assertEqual(b"license", (destination / "docs/LICENSE").read_bytes())
            if os.name != "nt":
                self.assertEqual(0o700, stat.S_IMODE((destination / "tool").stat().st_mode))
                self.assertEqual(0o600, stat.S_IMODE((destination / "docs/LICENSE").stat().st_mode))

    def test_extracts_valid_tar_xz_and_sanitizes_permissions(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.tar.xz"
            destination = root / "output"
            self.write_tar(
                archive,
                [
                    ("shellcheck-v0.11.0", b"directory", b""),
                    ("shellcheck-v0.11.0/LICENSE", b"file", b"license"),
                    ("shellcheck-v0.11.0/shellcheck", b"file", b"binary"),
                ],
                mode="w:xz",
            )

            extractor.extract(
                "tar-xz",
                archive,
                destination,
                "shellcheck-v0.11.0/shellcheck",
            )

            tool = destination / "shellcheck-v0.11.0/shellcheck"
            license_file = destination / "shellcheck-v0.11.0/LICENSE"
            self.assertEqual(b"binary", tool.read_bytes())
            self.assertEqual(b"license", license_file.read_bytes())
            if os.name != "nt":
                self.assertEqual(0o700, stat.S_IMODE(tool.stat().st_mode))
                self.assertEqual(0o600, stat.S_IMODE(license_file.stat().st_mode))

    def test_tar_xz_reuses_fail_closed_member_policy(self) -> None:
        cases = (
            (
                [("../shellcheck", b"file", b"binary")],
                "../shellcheck",
                "path|absolute",
            ),
            (
                [("shellcheck", b"file", b"binary"), ("link", b"symlink", b"")],
                "shellcheck",
                "regular file or directory",
            ),
            (
                [("shellcheck", b"file", b"one"), ("ShellCheck", b"file", b"two")],
                "shellcheck",
                "duplicate|colliding",
            ),
            (
                [("other", b"file", b"binary")],
                "shellcheck",
                "expected tool member",
            ),
        )
        for entries, expected_member, error_pattern in cases:
            with self.subTest(entries=entries), tempfile.TemporaryDirectory() as raw_directory:
                root = Path(raw_directory)
                archive = root / "tool.tar.xz"
                destination = root / "output"
                self.write_tar(archive, entries, mode="w:xz")

                with self.assertRaisesRegex(extractor.ArchiveSafetyError, error_pattern):
                    extractor.extract("tar-xz", archive, destination, expected_member)

                self.assertFalse(destination.exists())

    def test_extracts_valid_zip(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            self.write_zip(archive, [("tool.exe", b"binary"), ("LICENSE", b"license")])

            extractor.extract("zip", archive, destination, "tool.exe")

            self.assertEqual(b"binary", (destination / "tool.exe").read_bytes())
            self.assertEqual(b"license", (destination / "LICENSE").read_bytes())

    def test_rejects_path_traversal_and_absolute_paths(self) -> None:
        cases = ("../tool", "/tool", "nested\\tool", "C:tool", "nested//tool")
        for member_name in cases:
            with self.subTest(member_name=member_name), tempfile.TemporaryDirectory() as raw_directory:
                root = Path(raw_directory)
                archive = root / "tool.tar.gz"
                destination = root / "output"
                self.write_tar(archive, [(member_name, b"file", b"binary")])

                with self.assertRaisesRegex(extractor.ArchiveSafetyError, "path|absolute"):
                    extractor.extract("tar-gzip", archive, destination, member_name)

                self.assertFalse(destination.exists())

    def test_rejects_tar_links_and_special_files(self) -> None:
        for kind in (b"symlink", b"hardlink", b"fifo"):
            with self.subTest(kind=kind), tempfile.TemporaryDirectory() as raw_directory:
                root = Path(raw_directory)
                archive = root / "tool.tar.gz"
                destination = root / "output"
                self.write_tar(archive, [("tool", b"file", b"binary"), ("unsafe", kind, b"")])

                with self.assertRaisesRegex(extractor.ArchiveSafetyError, "regular file or directory"):
                    extractor.extract("tar-gzip", archive, destination, "tool")

                self.assertFalse(destination.exists())

    def test_rejects_directory_entries_with_data_or_conflicting_metadata(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.tar.gz"
            destination = root / "output"
            self.write_tar(
                archive,
                [("tool", b"file", b"binary"), ("unsafe", b"directory-data", b"payload")],
            )
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "directory member contains data"):
                extractor.extract("tar-gzip", archive, destination, "tool")
            self.assertFalse(destination.exists())

        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            conflicting = zipfile.ZipInfo("unsafe/")
            conflicting.create_system = 3
            conflicting.external_attr = (stat.S_IFREG | 0o644) << 16
            self.write_zip(archive, [("tool.exe", b"binary"), (conflicting, b"")])
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "metadata disagrees"):
                extractor.extract("zip", archive, destination, "tool.exe")
            self.assertFalse(destination.exists())

    def test_rejects_zip_symlink_metadata(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            symlink = zipfile.ZipInfo("unsafe")
            symlink.create_system = 3
            symlink.external_attr = (stat.S_IFLNK | 0o777) << 16
            self.write_zip(archive, [("tool.exe", b"binary"), (symlink, b"tool.exe")])

            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "regular file or directory"):
                extractor.extract("zip", archive, destination, "tool.exe")

            self.assertFalse(destination.exists())

    def test_rejects_duplicate_and_case_colliding_members(self) -> None:
        cases = (("tool.exe", "tool.exe"), ("Tool.exe", "tool.exe"))
        for first, second in cases:
            with self.subTest(first=first, second=second), tempfile.TemporaryDirectory() as raw_directory:
                root = Path(raw_directory)
                archive = root / "tool.zip"
                destination = root / "output"
                self.write_zip(archive, [(first, b"one"), (second, b"two")])

                with self.assertRaisesRegex(extractor.ArchiveSafetyError, "duplicate|colliding"):
                    extractor.extract("zip", archive, destination, "tool.exe")

                self.assertFalse(destination.exists())

    def test_rejects_missing_or_directory_expected_member(self) -> None:
        cases = (
            [("other", b"file", b"binary")],
            [("tool", b"directory", b"")],
        )
        for entries in cases:
            with self.subTest(entries=entries), tempfile.TemporaryDirectory() as raw_directory:
                root = Path(raw_directory)
                archive = root / "tool.tar.gz"
                destination = root / "output"
                self.write_tar(archive, entries)

                with self.assertRaisesRegex(extractor.ArchiveSafetyError, "expected tool member"):
                    extractor.extract("tar-gzip", archive, destination, "tool")

                self.assertFalse(destination.exists())

    def test_enforces_member_count_size_and_total_expansion_bounds(self) -> None:
        members = [extractor.Member(f"file-{index}", 1, False, object()) for index in range(3)]
        with mock.patch.object(extractor, "MAX_ENTRIES", 2):
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "more than 2 members"):
                extractor.validate_members(members, "file-0")
        with mock.patch.object(extractor, "MAX_MEMBER_BYTES", 0):
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "member size"):
                extractor.validate_members(members[:1], "file-0")
        with mock.patch.object(extractor, "MAX_TOTAL_BYTES", 2):
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "expands beyond 2 bytes"):
                extractor.validate_members(members, "file-0")

    def test_expected_member_size_allows_a_pinned_large_tool_without_relaxing_other_members(self) -> None:
        members = [
            extractor.Member("docs", 5, False, object()),
            extractor.Member("tool", 6, False, object()),
        ]
        with (
            mock.patch.object(extractor, "MAX_MEMBER_BYTES", 5),
            mock.patch.object(extractor, "MAX_EXPECTED_MEMBER_BYTES", 8),
        ):
            validated = extractor.validate_members(members, "tool", expected_member_size=6)
            self.assertEqual(members, validated)
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "size mismatch"):
                extractor.validate_members(members, "tool", expected_member_size=7)
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "no greater than 8 bytes"):
                extractor.validate_members(members, "tool", expected_member_size=9)
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "positive"):
                extractor.validate_members(members, "tool", expected_member_size=0)

    def test_expected_member_size_does_not_relax_non_tool_member_limit(self) -> None:
        members = [
            extractor.Member("docs", 6, False, object()),
            extractor.Member("tool", 6, False, object()),
        ]
        with (
            mock.patch.object(extractor, "MAX_MEMBER_BYTES", 5),
            mock.patch.object(extractor, "MAX_EXPECTED_MEMBER_BYTES", 8),
        ):
            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "member size"):
                extractor.validate_members(members, "tool", expected_member_size=6)

    def test_rejects_nonportable_names(self) -> None:
        for name in ("CON", "tool. ", "bad\x01name", "cafe\u0301"):
            with self.subTest(name=name):
                with self.assertRaisesRegex(extractor.ArchiveSafetyError, "portable|control|canonical"):
                    extractor.canonical_member_name(name)

    def test_rejects_hardlinked_archive(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.tar.gz"
            linked = root / "tool-linked.tar.gz"
            destination = root / "output"
            self.write_tar(archive, [("tool", b"file", b"binary")])
            try:
                os.link(archive, linked)
            except OSError as error:
                self.skipTest(f"hardlinks unavailable: {error}")

            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "hardlinked"):
                extractor.extract("tar-gzip", archive, destination, "tool")

            self.assertFalse(destination.exists())

    def test_rejects_preexisting_destination_without_modifying_it(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            destination.mkdir()
            sentinel = destination / "sentinel"
            sentinel.write_text("preserve", encoding="utf-8")
            self.write_zip(archive, [("tool.exe", b"binary")])

            with self.assertRaisesRegex(extractor.ArchiveSafetyError, "must not already exist"):
                extractor.extract("zip", archive, destination, "tool.exe")

            self.assertEqual("preserve", sentinel.read_text(encoding="utf-8"))

    def test_cleans_destination_after_corrupt_archive_failure_and_allows_retry(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            archive.write_bytes(b"not-a-zip")

            with self.assertRaises(zipfile.BadZipFile):
                extractor.extract("zip", archive, destination, "tool.exe")

            self.assertFalse(destination.exists())
            self.write_zip(archive, [("tool.exe", b"binary")])

            extractor.extract("zip", archive, destination, "tool.exe")

            self.assertEqual(b"binary", (destination / "tool.exe").read_bytes())

    def test_reports_cleanup_failure_without_hiding_the_extraction_failure(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            archive.write_bytes(b"not-a-zip")
            cleanup_error = PermissionError("destination is locked")

            with (
                mock.patch.object(extractor.shutil, "rmtree", side_effect=cleanup_error),
                self.assertRaises(extractor.ArchiveCleanupError) as caught,
            ):
                extractor.extract("zip", archive, destination, "tool.exe")

            self.assertIsInstance(caught.exception.extraction_error, zipfile.BadZipFile)
            self.assertIs(caught.exception.cleanup_error, cleanup_error)
            self.assertIs(caught.exception.__cause__, cleanup_error)
            self.assertIn("BadZipFile", str(caught.exception))
            self.assertIn("destination is locked", str(caught.exception))
            self.assertTrue(destination.exists())

    def test_rejects_cleanup_that_returns_before_the_root_disappears(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            archive.write_bytes(b"not-a-zip")

            with (
                mock.patch.object(extractor.shutil, "rmtree", return_value=None),
                self.assertRaisesRegex(
                    extractor.ArchiveCleanupError,
                    "returned before the destination disappeared",
                ) as caught,
            ):
                extractor.extract("zip", archive, destination, "tool.exe")

            self.assertIsInstance(caught.exception.extraction_error, zipfile.BadZipFile)
            self.assertTrue(destination.exists())

    def test_fails_closed_when_destination_absence_probe_is_indeterminate(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            archive.write_bytes(b"not-a-zip")
            probe_error = PermissionError("destination metadata is inaccessible")

            with (
                mock.patch.object(
                    extractor,
                    "destination_is_absent",
                    side_effect=(False, probe_error),
                ),
                mock.patch.object(extractor.shutil, "rmtree", return_value=None),
                self.assertRaises(extractor.ArchiveCleanupError) as caught,
            ):
                extractor.extract("zip", archive, destination, "tool.exe")

            self.assertIs(caught.exception.cleanup_error, probe_error)
            self.assertIs(caught.exception.__cause__, probe_error)
            self.assertTrue(destination.exists())

    def test_treats_concurrent_root_disappearance_as_successful_cleanup(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            archive = root / "tool.zip"
            destination = root / "output"
            archive.write_bytes(b"not-a-zip")
            real_rmtree = extractor.shutil.rmtree

            def remove_then_report_missing(path: Path) -> None:
                real_rmtree(path)
                raise FileNotFoundError(path)

            with (
                mock.patch.object(
                    extractor.shutil,
                    "rmtree",
                    side_effect=remove_then_report_missing,
                ),
                self.assertRaises(zipfile.BadZipFile),
            ):
                extractor.extract("zip", archive, destination, "tool.exe")

            self.assertFalse(os.path.lexists(destination))


if __name__ == "__main__":
    unittest.main()
