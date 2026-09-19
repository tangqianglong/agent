"""Frozen media-preparation integration tests; memory only, no runtime root/ISO."""
import contextlib
import hashlib
import importlib
import io
import json
import unittest
from unittest import mock

from tools.ci import local_runtime_media as media
from tools.ci import local_runtime_staging as staging
from tools.ci.tests.test_local_runtime_staging import NativeMemory, DEVICE, BODY
from tools.ci.tests.test_local_runtime_media import Response

ROOT = r"F:\kakou-agent-runtime"
GIB = 1024**3
ROLES = ("disks", "vm", "media", "state")


class Volume:
    def __init__(self):
        self.available = 200 * GIB
        self.mapping = DEVICE
        self.serial = 1234
        self.filesystem = "NTFS"
        self.flags = 8
        self.drive = 3
        self.calls = []

    def drive_type(self, root):
        self.calls.append(("drive", root)); return self.drive

    def device(self, drive):
        self.calls.append(("device", drive)); return self.mapping

    def volume(self, root):
        self.calls.append(("volume", root)); return self.filesystem, self.flags, self.serial

    def space(self, root):
        self.calls.append(("space", root)); return self.available, 300 * GIB, 250 * GIB


class Memory(NativeMemory):
    def __init__(self):
        super().__init__()
        self.ids = {"F:\\": 1, ROOT: 2, **{ROOT + "\\" + role: i + 3 for i, role in enumerate(ROLES)}}
        self.extra = {}
        self.usage_values = {}
        self.entry_hook = None
        self.after_write = None
        self.after_rename = None
        self.after_existing_open = None

    def open_directory(self, path, *, lock_writes):
        handle = super().open_directory(path, lock_writes=lock_writes)
        self.items[handle]["file_id"] = self.ids[path]
        return handle

    def entries(self, handle, check_time):
        self.operation("entries", handle); check_time()
        item = self.items[handle]
        path = "F:" + item["path"][len(DEVICE):]
        out = []
        if path == ROOT:
            out = [dict(name=role, attributes=16, file_id=self.ids[ROOT + "\\" + role],
                        size=0, allocated=0) for role in ROLES]
        elif path == ROOT + r"\media":
            for h, child in self.items.items():
                if child["attributes"] == 128 and h not in self.closed:
                    out.append(dict(name=child["path"].rsplit("\\", 1)[1], attributes=128,
                                    file_id=child["file_id"], size=len(self.data), allocated=len(self.data)))
        out.extend(self.extra.get(path, []))
        if self.entry_hook: self.entry_hook(path, out)
        return out

    def usage(self, handle, *, directory):
        self.operation("usage", handle)
        path = "F:" + self.items[handle]["path"][len(DEVICE):]
        return self.usage_values.get(path, 0 if directory else len(self.data))

    def write(self, handle, chunk):
        result = super().write(handle, chunk)
        if self.after_write: self.after_write()
        return result

    def open_existing_relative(self, parent, leaf):
        self.operation("open_existing_relative", parent, leaf)
        self.next_handle += 1
        handle = self.next_handle
        self.items[handle] = dict(path=self.items[parent]["path"] + "\\" + leaf,
                                  attributes=128, volume=1234, file_id=handle,
                                  size=len(self.data), links=1)
        if self.after_existing_open:
            self.after_existing_open(self.items[handle])
        return handle

    def rename_relative(self, handle, parent, leaf):
        super().rename_relative(handle, parent, leaf)
        if self.after_rename: self.after_rename()


class PreparationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.m = importlib.import_module("tools.ci.local_runtime_prepare")

    def setUp(self):
        self.api, self.volume = Memory(), Volume()
        self.pin = media.MediaPin(media.ISO_URL, len(BODY), hashlib.sha256(BODY).hexdigest())
        self.responses = []
        self.fetch_calls = 0
        self.before_fetch = None

    def fetch(self, stage, *, storage_check):
        self.fetch_calls += 1
        if self.before_fetch: self.before_fetch()
        storage_check(self.pin.size)
        response = Response(BODY, url=self.pin.url, chunk_size=7)
        self.responses.append(response)
        with response:
            return media._copy_verified_response(response, stage, self.pin,
                storage_check=storage_check, deadline=100, clock=lambda: 0)

    def run_prepare(self, **kwargs):
        options = dict(api=self.api, volume=self.volume, pin=self.pin,
                       fetch=self.fetch, clock=lambda: 0)
        options.update(kwargs)
        return self.m._prepare_media(**options)

    def run_validate(self, **kwargs):
        options = dict(api=self.api, volume=self.volume, pin=self.pin, clock=lambda: 0)
        options.update(kwargs)
        return self.m._validate_prepared_media(**options)

    def assert_closed(self):
        self.assertEqual(set(self.api.items), set(self.api.closed))
        self.assertEqual(len(self.api.closed), len(set(self.api.closed)))

    def test_actual_payload_staging_budget_pipeline_and_cleanup(self):
        result = self.run_prepare()
        self.assertEqual(ROOT + r"\media\ubuntu-24.04.5-live-server-amd64.iso", result.path)
        self.assertEqual((len(BODY), self.pin.sha256), (result.bytes_written, result.sha256))
        self.assertEqual(1, self.fetch_calls)
        self.assertTrue(self.responses[0].closed)
        names = [c[0] for c in self.api.calls]
        self.assertEqual(1, names.count("create_relative"))
        self.assertEqual(1, names.count("rename_relative"))
        self.assertLess(names.index("entries"), names.index("create_relative"))
        self.assertGreater(names.count("entries"), names.count("write"))
        self.assert_closed()

    def test_public_entry_uses_fixed_pin_private_api_and_real_fetch(self):
        with mock.patch.object(self.m, "_MediaWindowsApi", return_value=self.api), \
             mock.patch.object(self.m, "_WindowsReadOnly", return_value=self.volume), \
             mock.patch.object(self.m, "_prepare_media", return_value="receipt") as prepare:
            self.assertEqual("receipt", self.m.prepare_ubuntu_media())
        self.assertEqual(media.UBUNTU_ISO, prepare.call_args.kwargs["pin"])
        self.assertIs(media.fetch_verified_ubuntu_iso, prepare.call_args.kwargs["fetch"])

    def test_prepared_media_is_reopened_relative_rehashed_and_rebudgeted(self):
        self.api.data.extend(BODY)
        receipt = self.run_validate()
        self.assertEqual({
            "schema": "coding-agent-prepared-media/v1",
            "status": "passed",
            "path": ROOT + r"\media\ubuntu-24.04.5-live-server-amd64.iso",
            "bytes": len(BODY),
            "sha256": self.pin.sha256,
            "volumeSerial": 1234,
            "fileId": receipt["fileId"],
        }, receipt)
        self.assertIs(type(receipt["fileId"]), int)
        names = [call[0] for call in self.api.calls]
        self.assertEqual(1, names.count("open_existing_relative"))
        self.assertEqual(0, names.count("create_relative"))
        self.assertEqual(0, names.count("write"))
        self.assertGreaterEqual(names.count("read"), 2)
        self.assertEqual(set(self.api.items), set(self.api.closed))

    def test_prepared_media_hash_hardlink_and_namespace_changes_fail_closed(self):
        cases = ("hash", "hardlink", "unknown-entry")
        for case in cases:
            with self.subTest(case=case):
                self.setUp()
                self.api.data.extend(BODY if case != "hash" else b"X" * len(BODY))
                if case == "hardlink":
                    self.api.after_existing_open = lambda item: item.update(links=2)
                if case == "unknown-entry":
                    self.api.extra[ROOT + r"\state"] = [dict(
                        name="unexpected", attributes=128, file_id=999, size=0, allocated=0)]
                with self.assertRaises(self.m.PreparationError):
                    self.run_validate()
                self.assertEqual(set(self.api.items), set(self.api.closed))

    def test_quota_free_not_volume_free_before_creation_or_network(self):
        self.volume.available = 56 * GIB - 1
        with self.assertRaises(Exception): self.run_prepare()
        self.assertEqual(0, self.fetch_calls)
        self.assertFalse(any(c[0] == "create_relative" for c in self.api.calls))
        self.assert_closed()

    def test_low_space_after_first_chunk_stops_without_rename(self):
        self.api.after_write = lambda: setattr(self.volume, "available", 0)
        with self.assertRaises(Exception): self.run_prepare()
        self.assertEqual(7, len(self.api.data))
        self.assertFalse(any(c[0] == "rename_relative" for c in self.api.calls))
        self.assertTrue(self.responses[0].closed)
        self.assert_closed()

    def test_nonempty_other_roles_and_unknown_root_entry_fail_before_file(self):
        for role in ("disks", "vm", "state", "media", ""):
            with self.subTest(role=role):
                self.setUp()
                path = ROOT + ("\\" + role if role else "")
                self.api.extra[path] = [dict(name="unknown", attributes=128, file_id=99, size=0, allocated=0)]
                with self.assertRaises(Exception): self.run_prepare()
                self.assertEqual(0, self.fetch_calls)
                self.assertFalse(any(c[0] == "create_relative" for c in self.api.calls))
                self.assert_closed()

    def test_missing_duplicate_reparse_wrong_identity_root_roles_rejected(self):
        for case in ("missing", "duplicate", "reparse", "identity", "negative", "alias"):
            with self.subTest(case=case):
                self.setUp()
                def change(path, rows):
                    if path != ROOT: return
                    if case == "missing": rows.pop()
                    elif case == "duplicate": rows.append(dict(rows[0]))
                    elif case == "reparse": rows[0]["attributes"] |= 0x400
                    elif case == "identity": rows[0]["file_id"] = 999
                    elif case == "negative": rows[0]["allocated"] = -1
                    else: rows[0]["name"] = "DISKS"
                self.api.entry_hook = change
                with self.assertRaises(Exception): self.run_prepare()
                self.assertEqual(0, self.fetch_calls)
                self.assert_closed()

    def test_volume_mapping_serial_fs_and_persistent_acl_are_rechecked(self):
        for name, value in (("mapping", r"\Device\HarddiskVolume99"), ("serial", 999),
                            ("filesystem", "FAT32"), ("flags", 0), ("drive", 4)):
            with self.subTest(name=name):
                self.setUp()
                self.before_fetch = lambda: setattr(self.volume, name, value)
                with self.assertRaises(Exception): self.run_prepare()
                self.assertEqual(0, len(self.api.data))
                self.assert_closed()

    def test_private_directory_failure_cannot_fall_back_or_start_network(self):
        self.api.fail = "open_directory"
        with self.assertRaises(Exception): self.run_prepare()
        self.assertEqual(0, self.fetch_calls)
        self.assertEqual(1, len(self.api.calls))

    def test_scan_or_usage_error_is_not_zero(self):
        for failure in ("entries", "usage"):
            with self.subTest(failure=failure):
                self.setUp(); self.api.fail = failure
                with self.assertRaises(Exception): self.run_prepare()
                self.assertEqual(0, self.fetch_calls)
                self.assert_closed()

    def test_late_unexpected_file_blocks_promotion(self):
        self.api.after_write = lambda: self.api.extra.update({ROOT + r"\state": [dict(
            name="new", attributes=128, file_id=555, size=0, allocated=0)]})
        with self.assertRaises(Exception): self.run_prepare()
        self.assertEqual(7, len(self.api.data))
        self.assertFalse(any(c[0] == "rename_relative" for c in self.api.calls))
        self.assert_closed()

    def test_postrename_capacity_failure_returns_no_receipt_but_does_not_delete(self):
        self.api.after_rename = lambda: setattr(self.volume, "available", 0)
        with self.assertRaises(Exception): self.run_prepare()
        self.assertEqual(1, sum(c[0] == "rename_relative" for c in self.api.calls))
        self.assertEqual(BODY, bytes(self.api.data))
        self.assert_closed()

    def test_incorrect_fetch_receipt_cannot_promote(self):
        def wrong(stage, *, storage_check):
            self.fetch(stage, storage_check=storage_check)
            return media.VerifiedPayload(self.pin.size, "0" * 64)
        with self.assertRaises(Exception): self.run_prepare(fetch=wrong)
        self.assertFalse(any(c[0] == "rename_relative" for c in self.api.calls))
        self.assert_closed()

    def test_download_failure_releases_all_handles_and_keeps_primary_error(self):
        def failure(*args, **kwargs): raise RuntimeError("frozen-download-error")
        with self.assertRaisesRegex(RuntimeError, "frozen-download-error"):
            self.run_prepare(fetch=failure)
        self.assert_closed()

    def test_close_failure_prevents_success(self):
        self.api.after_rename = lambda: setattr(self.api, "fail", "close")
        with self.assertRaises(Exception): self.run_prepare()
        self.assertEqual(len(self.api.items), sum(c[0] == "close" for c in self.api.calls))

    def test_per_scan_and_total_deadlines_stop_and_close(self):
        now = [0.0]
        def expired(path, entries): now[0] += 6
        self.api.entry_hook = expired
        with self.assertRaises(Exception): self.run_prepare(clock=lambda: now[0])
        self.assertEqual(0, self.fetch_calls)
        self.assert_closed()

    def test_budget_exact_edges_and_aggregate_are_not_exclusions(self):
        check = self.m._check_capacity
        empty = dict.fromkeys(ROLES, 0)
        check(empty, 0, 0, 56 * GIB)
        check(empty, 0, 4 * GIB - 1, 60 * GIB)
        for used, overhead, remaining, free in (
            (empty, 0, 0, 56 * GIB - 1),
            (empty, 0, 4 * GIB, 60 * GIB),
            (dict(empty, media=4 * GIB), 0, 0, 60 * GIB),
            (dict(empty, disks=25 * GIB), 0, 0, 60 * GIB),
            (dict(empty, disks=24 * GIB, vm=8 * GIB, state=3 * GIB, media=3 * GIB),
             2 * GIB, 0, 60 * GIB),
        ):
            with self.subTest(used=used, overhead=overhead, remaining=remaining, free=free):
                with self.assertRaises(self.m.PreparationError): check(used, overhead, remaining, free)

    def test_invalid_budget_numbers_are_not_coerced(self):
        for value in (True, -1, 1.5, None, float("nan"), 2**63):
            with self.subTest(value=value):
                with self.assertRaises(self.m.PreparationError):
                    self.m._check_capacity(dict.fromkeys(ROLES, 0), 0, value, 60 * GIB)

    def test_held_directory_handles_have_private_locks_and_no_outside_inventory(self):
        self.run_prepare()
        for op, path, lock in (c for c in self.api.calls if c[0] == "open_directory"):
            self.assertIn(path, ("F:\\", ROOT, *(ROOT + "\\" + r for r in ROLES)))
            if path in (ROOT + "\\" + r for r in ROLES): self.assertTrue(lock)
        for c in self.api.calls:
            if c[0] == "entries": self.assertNotEqual(DEVICE + "\\", self.api.items[c[1]]["path"])


class PreparedMediaCliTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.m = importlib.import_module("tools.ci.local_runtime_prepare")

    def invoke(self, argv, result=None, error=None):
        output = io.StringIO()
        if error is not None:
            validator = mock.Mock(side_effect=error)
        else:
            validator = mock.Mock(return_value=result)
        with mock.patch.object(self.m, "validate_prepared_ubuntu_media", validator), \
                contextlib.redirect_stdout(output):
            code = self.m.main(argv)
        return code, output.getvalue(), validator

    def test_cli_requires_the_one_fixed_argument(self):
        for argv in ([], ["--validate-prepared-for-vm", "extra"], ["--prepare"]):
            with self.subTest(argv=argv):
                code, output, validator = self.invoke(argv)
                self.assertEqual(2, code)
                self.assertEqual({
                    "schema": "coding-agent-prepared-media/v1",
                    "status": "failed-stopped-no-retry",
                    "error": "fixed-validation-mode-required",
                }, json.loads(output))
                validator.assert_not_called()

    def test_cli_emits_the_success_receipt_as_one_json_line(self):
        receipt = {
            "schema": "coding-agent-prepared-media/v1", "status": "passed",
            "path": ROOT + r"\media\ubuntu-24.04.5-live-server-amd64.iso",
            "bytes": 4080486400,
            "sha256": "97f3d7ffb032c3eb3b23d2c8be9cc76e60c2c1f2c0146ba5ba9fe01cafae0fd8",
            "volumeSerial": 1234, "fileId": 5678,
        }
        code, output, validator = self.invoke(["--validate-prepared-for-vm"], result=receipt)
        self.assertEqual(0, code)
        self.assertEqual(receipt, json.loads(output))
        self.assertEqual(1, output.count("\n"))
        validator.assert_called_once_with()

    def test_cli_maps_any_internal_exception_without_leaking_text(self):
        private = "private path SID ACL provider text"
        code, output, validator = self.invoke(
            ["--validate-prepared-for-vm"], error=RuntimeError(private))
        self.assertEqual(1, code)
        self.assertEqual({
            "schema": "coding-agent-prepared-media/v1",
            "status": "failed-stopped-no-retry",
            "error": "prepared-media-validation-failed",
        }, json.loads(output))
        self.assertNotIn(private, output)
        validator.assert_called_once_with()


if __name__ == "__main__":
    unittest.main()
