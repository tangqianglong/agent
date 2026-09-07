from __future__ import annotations

import argparse
import errno
import hashlib
import importlib.util
import os
import stat
import sys
import unittest
from pathlib import Path
from unittest import mock

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
MODULE_PATH = REPOSITORY_ROOT / "tools/ci/release_artifact_custody.py"
SPEC = importlib.util.spec_from_file_location("coding_agent_release_artifact_custody", MODULE_PATH)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError(f"Could not load {MODULE_PATH}")
custody = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = custody
SPEC.loader.exec_module(custody)


def file_status(*, inode: int = 7, size: int = 3, links: int = 1, mode: int = stat.S_IFREG | 0o600):
    return os.stat_result((mode, inode, 9, links, 1000, 1000, size, 0, 0, 0))


def directory_status(*, inode: int = 3, device: int = 9, mode: int = stat.S_IFDIR | 0o500):
    return os.stat_result((mode, inode, device, 1, 1000, 1000, 0, 0, 0, 0))


class ReleaseArtifactCustodyTests(unittest.TestCase):
    def args(self, **changes: object) -> argparse.Namespace:
        values: dict[str, object] = {
            "contract": "pushed-image-v1",
            "artifact_name": "release-pushed-image-evidence-123-1",
            "source_commit": "a" * 40,
            "run_id": "123",
            "run_attempt": "1",
            "workspace": Path("/home/runner/work/repository/repository"),
            "evidence_dir": Path("artifacts/published-images"),
        }
        values.update(changes)
        return argparse.Namespace(**values)

    def test_pushed_image_contract_has_exact_bounded_membership(self) -> None:
        expected = custody.CONTRACT_FILES["pushed-image-v1"]
        self.assertEqual(22, len(expected))
        self.assertEqual(tuple(sorted(expected)), expected)
        self.assertEqual(len(expected), len(set(expected)))
        self.assertIn("subjects.json", expected)
        self.assertIn("buildkit-primary-final.json", expected)
        self.assertIn("buildkit-repro-final.log", expected)
        self.assertNotIn(custody.MANIFEST_NAME, expected)

    def test_canonical_manifest_is_deterministic_lf_only_and_context_bound(self) -> None:
        files = [{"path": "a.txt", "sha256": "b" * 64, "size": 3}]
        first = custody.canonical_manifest(self.args(), files)
        second = custody.canonical_manifest(self.args(), files)
        self.assertEqual(first, second)
        self.assertTrue(first.endswith(b"\n"))
        self.assertNotIn(b"\r", first)
        self.assertIn(b'"schema":"coding-agent-release-artifact-custody/v1"', first)
        self.assertIn(b'"sourceCommit":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"', first)
        self.assertIn(b'"runId":"123"', first)

    def test_argument_validation_fails_closed(self) -> None:
        cases = (
            {"contract": "unknown"},
            {"artifact_name": "../escape"},
            {"source_commit": "A" * 40},
            {"run_id": "0"},
            {"run_attempt": "01"},
        )
        for changes in cases:
            with self.subTest(changes=changes), self.assertRaises(custody.CustodyError):
                custody.validate_arguments(self.args(**changes))

    def test_hash_stable_file_uses_no_follow_fd_hashing_and_locks_member(self) -> None:
        before = file_status()
        locked = file_status(mode=stat.S_IFREG | 0o400)
        calls = [before, before, locked]
        with (
            mock.patch.object(custody.os, "O_NOFOLLOW", 0x20000, create=True),
            mock.patch.object(custody.os, "O_CLOEXEC", 0x80000, create=True),
            mock.patch.object(custody.os, "fchmod", create=True) as chmod_file,
            mock.patch.object(custody.os, "open", return_value=31) as open_file,
            mock.patch.object(custody.os, "read", side_effect=[b"abc", b""]) as read_file,
            mock.patch.object(custody.os, "fstat", side_effect=calls),
            mock.patch.object(custody.os, "stat", side_effect=[before, locked]) as stat_file,
            mock.patch.object(custody.os, "close") as close_file,
        ):
            result = custody.hash_stable_file(17, "evidence.json")
        self.assertEqual(hashlib.sha256(b"abc").hexdigest(), result["sha256"])
        self.assertEqual(3, result["size"])
        flags = open_file.call_args.args[1]
        self.assertTrue(flags & 0x20000)
        self.assertEqual(17, open_file.call_args.kwargs["dir_fd"])
        self.assertEqual(2, stat_file.call_count)
        stat_file.assert_has_calls([mock.call("evidence.json", dir_fd=17, follow_symlinks=False)] * 2)
        chmod_file.assert_called_once_with(31, 0o400)
        close_file.assert_called_once_with(31)
        self.assertEqual(2, read_file.call_count)

    def test_hash_stable_file_rejects_aggregate_overflow_before_reading(self) -> None:
        oversized = file_status(size=4)
        with (
            mock.patch.object(custody.os, "O_NOFOLLOW", 0x20000, create=True),
            mock.patch.object(custody.os, "O_CLOEXEC", 0x80000, create=True),
            mock.patch.object(custody.os, "open", return_value=31),
            mock.patch.object(custody.os, "fstat", return_value=oversized),
            mock.patch.object(custody.os, "read") as read_file,
            mock.patch.object(custody.os, "close") as close_file,
            self.assertRaisesRegex(custody.CustodyError, "aggregate size bound"),
        ):
            custody.hash_stable_file(17, "evidence.json", remaining_total_bytes=3)
        read_file.assert_not_called()
        close_file.assert_called_once_with(31)

    def test_hash_stable_file_rejects_growth_past_remaining_aggregate_budget(self) -> None:
        before = file_status(size=3)
        with (
            mock.patch.object(custody.os, "O_NOFOLLOW", 0x20000, create=True),
            mock.patch.object(custody.os, "O_CLOEXEC", 0x80000, create=True),
            mock.patch.object(custody.os, "open", return_value=31),
            mock.patch.object(custody.os, "fstat", return_value=before),
            mock.patch.object(custody.os, "read", side_effect=[b"abc", b"d"]) as read_file,
            mock.patch.object(custody.os, "close"),
            self.assertRaisesRegex(custody.CustodyError, "aggregate size bound"),
        ):
            custody.hash_stable_file(17, "evidence.json", remaining_total_bytes=3)
        self.assertEqual([mock.call(31, 4), mock.call(31, 1)], read_file.call_args_list)

    def test_hash_contract_files_threads_decreasing_aggregate_budget(self) -> None:
        rows = [
            {"path": "a", "sha256": "a" * 64, "size": 5},
            {"path": "b", "sha256": "b" * 64, "size": 7},
        ]
        with mock.patch.object(custody, "hash_stable_file", side_effect=rows) as hash_file:
            self.assertEqual(rows, custody.hash_contract_files(17, ("a", "b")))
        self.assertEqual(
            [
                mock.call(17, "a", remaining_total_bytes=custody.MAX_TOTAL_BYTES),
                mock.call(17, "b", remaining_total_bytes=custody.MAX_TOTAL_BYTES - 5),
            ],
            hash_file.call_args_list,
        )

    def test_hash_stable_file_rejects_hardlink_and_identity_drift(self) -> None:
        for label, before, linked in (
            ("hardlink", file_status(links=2), file_status(links=2)),
            ("identity", file_status(inode=7), file_status(inode=8)),
        ):
            with self.subTest(label=label), mock.patch.object(
                custody.os, "O_NOFOLLOW", 0x20000, create=True
            ), mock.patch.object(
                custody.os, "O_CLOEXEC", 0x80000, create=True
            ), mock.patch.object(
                custody.os, "open", return_value=31
            ), mock.patch.object(
                custody.os, "read", side_effect=[b"abc", b""]
            ), mock.patch.object(
                custody.os, "fstat", side_effect=[before, before]
            ), mock.patch.object(
                custody.os, "stat", return_value=linked
            ), mock.patch.object(custody.os, "close"), self.assertRaises(custody.CustodyError):
                custody.hash_stable_file(17, "evidence.json")

    def test_manifest_creation_is_no_replace(self) -> None:
        collision = OSError(errno.EEXIST, "exists")
        with (
            mock.patch.object(custody.os, "O_NOFOLLOW", 0x20000, create=True),
            mock.patch.object(custody.os, "O_CLOEXEC", 0x80000, create=True),
            mock.patch.object(custody.os, "open", side_effect=collision),
            mock.patch.object(custody.os, "close"),
            self.assertRaisesRegex(custody.CustodyError, "Refusing to replace"),
        ):
            custody.write_manifest(17, b"{}\n")

    def test_finalize_locks_then_terminally_reconciles_manifest_members_and_path_identity(self) -> None:
        args = self.args()
        expected = custody.CONTRACT_FILES[args.contract]
        rows = [{"path": name, "sha256": "a" * 64, "size": 1} for name in expected]
        payload = custody.canonical_manifest(args, rows)
        final_members = [*expected, custody.MANIFEST_NAME]
        events = mock.Mock()
        with (
            mock.patch.object(custody, "open_existing_directory", return_value=17),
            mock.patch.object(
                custody.os,
                "listdir",
                side_effect=[list(expected), final_members, final_members],
            ) as list_directory,
            mock.patch.object(custody, "hash_contract_files", side_effect=[rows, rows]) as hash_files,
            mock.patch.object(custody, "write_manifest") as write_manifest,
            mock.patch.object(custody.os, "fchmod", create=True) as chmod_directory,
            mock.patch.object(custody.os, "fstat", return_value=directory_status()),
            mock.patch.object(custody.os, "fsync") as fsync_directory,
            mock.patch.object(custody, "read_stable_bytes", return_value=payload) as read_manifest,
            mock.patch.object(custody, "validate_reopened_directory_identity") as validate_identity,
            mock.patch.object(custody.os, "close") as close_directory,
        ):
            for name, child in (
                ("listdir", list_directory),
                ("hash", hash_files),
                ("write", write_manifest),
                ("chmod", chmod_directory),
                ("fsync", fsync_directory),
                ("read", read_manifest),
                ("identity", validate_identity),
            ):
                events.attach_mock(child, name)
            custody.finalize(args)
        self.assertEqual(2, hash_files.call_count)
        write_manifest.assert_called_once_with(17, payload)
        chmod_directory.assert_called_once_with(17, 0o500)
        fsync_directory.assert_called_once_with(17)
        read_manifest.assert_called_once_with(17, custody.MANIFEST_NAME, custody.MAX_MANIFEST_BYTES)
        validate_identity.assert_called_once_with(args.workspace, args.evidence_dir, 17)
        close_directory.assert_called_once_with(17)
        ordered = [call[0] for call in events.mock_calls]
        self.assertLess(ordered.index("write"), ordered.index("chmod"))
        self.assertLess(ordered.index("chmod"), ordered.index("fsync"))
        self.assertLess(ordered.index("fsync"), ordered.index("read"))
        self.assertLess(ordered.index("read"), max(index for index, name in enumerate(ordered) if name == "hash"))
        self.assertLess(max(index for index, name in enumerate(ordered) if name == "hash"), ordered.index("identity"))

    def test_finalize_rejects_terminal_manifest_or_member_drift(self) -> None:
        args = self.args()
        expected = custody.CONTRACT_FILES[args.contract]
        rows = [{"path": name, "sha256": "a" * 64, "size": 1} for name in expected]
        payload = custody.canonical_manifest(args, rows)
        changed = [dict(item) for item in rows]
        changed[0]["sha256"] = "b" * 64
        members = [*expected, custody.MANIFEST_NAME]
        cases = (
            ("manifest bytes drifted", payload + b" ", [rows]),
            ("bytes drifted during terminal reconciliation", payload, [rows, changed]),
        )
        for message, terminal_payload, hashes in cases:
            with (
                self.subTest(message=message),
                mock.patch.object(custody, "open_existing_directory", return_value=17),
                mock.patch.object(
                    custody.os,
                    "listdir",
                    side_effect=[list(expected), members, members],
                ),
                mock.patch.object(custody, "hash_contract_files", side_effect=hashes),
                mock.patch.object(custody, "write_manifest"),
                mock.patch.object(custody.os, "fchmod", create=True),
                mock.patch.object(custody.os, "fstat", return_value=directory_status()),
                mock.patch.object(custody.os, "fsync"),
                mock.patch.object(custody, "read_stable_bytes", return_value=terminal_payload),
                mock.patch.object(custody, "validate_reopened_directory_identity") as validate_identity,
                mock.patch.object(custody.os, "close"),
                self.assertRaisesRegex(custody.CustodyError, message),
            ):
                custody.finalize(args)
            validate_identity.assert_not_called()

    def test_reopened_directory_identity_rejects_path_replacement(self) -> None:
        args = self.args()
        with (
            mock.patch.object(custody, "open_existing_directory", return_value=19) as reopen,
            mock.patch.object(
                custody.os,
                "fstat",
                side_effect=[directory_status(inode=3), directory_status(inode=4)],
            ),
            mock.patch.object(custody.os, "close") as close_directory,
            self.assertRaisesRegex(custody.CustodyError, "path identity drifted"),
        ):
            custody.validate_reopened_directory_identity(args.workspace, args.evidence_dir, 17)
        reopen.assert_called_once_with(args.workspace, args.evidence_dir)
        close_directory.assert_called_once_with(19)

    def test_finalize_rejects_missing_or_extra_members_without_writing_manifest(self) -> None:
        args = self.args()
        expected = list(custody.CONTRACT_FILES[args.contract])
        for observed in (expected[:-1], [*expected, "unreviewed.txt"]):
            with self.subTest(observed_count=len(observed)), mock.patch.object(
                custody, "open_existing_directory", return_value=17
            ), mock.patch.object(
                custody.os, "listdir", return_value=observed
            ), mock.patch.object(
                custody, "write_manifest"
            ) as write_manifest, mock.patch.object(custody.os, "close"), self.assertRaisesRegex(
                custody.CustodyError, "membership differs"
            ):
                custody.finalize(args)
            write_manifest.assert_not_called()


    def test_downloaded_manifest_validation_is_canonical_and_context_bound(self) -> None:
        args = self.args()
        expected = custody.CONTRACT_FILES[args.contract]
        files = [{"path": name, "sha256": hashlib.sha256(name.encode()).hexdigest(), "size": len(name)} for name in expected]
        payload = custody.canonical_manifest(args, files)
        self.assertEqual(files, custody.validate_manifest(payload, args, expected))
        altered = payload.replace(b'"runId":"123"', b'"runId":"124"')
        with self.assertRaisesRegex(custody.CustodyError, "context mismatch"):
            custody.validate_manifest(altered, args, expected)
        duplicate = b'{"schema":"a","schema":"b"}\n'
        with self.assertRaisesRegex(custody.CustodyError, "duplicate key"):
            custody.validate_manifest(duplicate, args, expected)
        with self.assertRaisesRegex(custody.CustodyError, "canonical byte form"):
            custody.validate_manifest(payload.rstrip(b"\n") + b" \n", args, expected)

    def test_downloaded_manifest_rejects_aggregate_size_overflow(self) -> None:
        args = self.args()
        expected = custody.CONTRACT_FILES[args.contract]
        files = [{"path": name, "sha256": "a" * 64, "size": custody.MAX_FILE_BYTES} for name in expected]
        payload = custody.canonical_manifest(args, files)
        with self.assertRaisesRegex(custody.CustodyError, "aggregate size bound"):
            custody.validate_manifest(payload, args, expected)

    def test_verify_rehashes_before_and_after_directory_lock_against_manifest(self) -> None:
        args = self.args()
        expected = custody.CONTRACT_FILES[args.contract]
        rows = [{"path": name, "sha256": hashlib.sha256(name.encode()).hexdigest(), "size": len(name)} for name in expected]
        payload = custody.canonical_manifest(args, rows)
        final_members = [*expected, custody.MANIFEST_NAME]
        with (
            mock.patch.object(custody, "open_existing_directory", return_value=17),
            mock.patch.object(custody.os, "listdir", side_effect=[final_members, final_members, final_members]),
            mock.patch.object(custody, "read_stable_bytes", side_effect=[payload, payload]) as read_manifest,
            mock.patch.object(custody, "hash_stable_file", side_effect=[*rows, *rows]) as hash_file,
            mock.patch.object(custody.os, "fchmod", create=True) as chmod_directory,
            mock.patch.object(custody.os, "fstat", return_value=directory_status()),
            mock.patch.object(custody.os, "fsync") as fsync_directory,
            mock.patch.object(custody, "validate_reopened_directory_identity") as validate_identity,
            mock.patch.object(custody.os, "close") as close_directory,
        ):
            custody.verify(args)
        self.assertEqual(
            [mock.call(17, custody.MANIFEST_NAME, custody.MAX_MANIFEST_BYTES)] * 2,
            read_manifest.call_args_list,
        )
        self.assertEqual(2 * len(expected), hash_file.call_count)
        expected_first = mock.call(17, expected[0], remaining_total_bytes=custody.MAX_TOTAL_BYTES)
        expected_last = mock.call(
            17,
            expected[-1],
            remaining_total_bytes=custody.MAX_TOTAL_BYTES - sum(row["size"] for row in rows[:-1]),
        )
        self.assertEqual(expected_first, hash_file.call_args_list[0])
        self.assertEqual(expected_last, hash_file.call_args_list[len(expected) - 1])
        self.assertEqual(expected_first, hash_file.call_args_list[len(expected)])
        self.assertEqual(expected_last, hash_file.call_args_list[-1])
        chmod_directory.assert_called_once_with(17, 0o500)
        fsync_directory.assert_called_once_with(17)
        validate_identity.assert_called_once_with(args.workspace, args.evidence_dir, 17)
        close_directory.assert_called_once_with(17)

    def test_verify_rejects_downloaded_byte_drift(self) -> None:
        args = self.args()
        expected = custody.CONTRACT_FILES[args.contract]
        rows = [{"path": name, "sha256": hashlib.sha256(name.encode()).hexdigest(), "size": len(name)} for name in expected]
        changed = [dict(item) for item in rows]
        changed[0]["sha256"] = "f" * 64
        payload = custody.canonical_manifest(args, rows)
        members = [*expected, custody.MANIFEST_NAME]
        with (
            mock.patch.object(custody, "open_existing_directory", return_value=17),
            mock.patch.object(custody.os, "listdir", return_value=members),
            mock.patch.object(custody, "read_stable_bytes", return_value=payload),
            mock.patch.object(custody, "hash_stable_file", side_effect=changed),
            mock.patch.object(custody.os, "close"),
            self.assertRaisesRegex(custody.CustodyError, "bytes differ"),
        ):
            custody.verify(args)


if __name__ == "__main__":
    unittest.main()

