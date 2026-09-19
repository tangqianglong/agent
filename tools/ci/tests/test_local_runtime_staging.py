"""Memory-only staging contracts; native and live-file checks are separate evidence."""
import hashlib
import importlib
import ntpath
import unittest
from unittest import mock


DEVICE = r"\Device\HarddiskVolume7"
DIRECTORY = r"F:\kakou\artifacts\current\tmp"
BODY = b"bounded staging contract\n"


class NativeMemory:
    def __init__(self):
        self.next_handle = 10
        self.items = {}
        self.closed = []
        self.calls = []
        self.position = 0
        self.data = bytearray()
        self.after_open = None
        self.fail = None

    def operation(self, op, *args):
        self.calls.append((op, *args))
        if self.fail == op:
            raise OSError("simulated native failure: " + op)

    def open_directory(self, path, *, lock_writes):
        self.operation("open_directory", path, lock_writes)
        self.next_handle += 1
        h = self.next_handle
        self.items[h] = dict(path=DEVICE + path[2:], attributes=16, volume=1234,
                             file_id=h, size=0, links=1)
        if self.after_open:
            self.after_open(self.items[h])
        return h

    def describe(self, handle):
        self.operation("describe", handle)
        result = dict(self.items[handle])
        if result["attributes"] == 128:
            result["size"] = len(self.data)
        return result

    def create_relative(self, parent, leaf):
        self.operation("create_relative", parent, leaf)
        self.next_handle += 1
        h = self.next_handle
        self.items[h] = dict(path=self.items[parent]["path"] + "\\" + leaf,
                             attributes=128, volume=1234, file_id=h, size=0, links=1)
        return h

    def write(self, handle, chunk):
        self.operation("write", handle, len(chunk))
        self.data.extend(chunk)
        return len(chunk)

    def flush(self, handle):
        self.operation("flush", handle)

    def rewind(self, handle):
        self.operation("rewind", handle)
        self.position = 0

    def read(self, handle, count):
        self.operation("read", handle, count)
        chunk = bytes(self.data[self.position:self.position + count])
        self.position += len(chunk)
        return chunk

    def rename_relative(self, handle, parent, leaf):
        self.operation("rename_relative", handle, parent, leaf)
        self.items[handle]["path"] = self.items[parent]["path"] + "\\" + leaf

    def close(self, handle):
        self.operation("close", handle)
        self.closed.append(handle)


class LocalRuntimeStagingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.m = importlib.import_module("tools.ci.local_runtime_staging")
        cls.media = importlib.import_module("tools.ci.local_runtime_media")

    def setUp(self):
        self.api = NativeMemory()
        self.storage = mock.Mock()
        self.pin = self.media.MediaPin(self.media.ISO_URL, len(BODY), hashlib.sha256(BODY).hexdigest())

    def open(self, **kwargs):
        options = dict(directory=DIRECTORY, leaf="contract.partial", pin=self.pin,
                       device=DEVICE, volume_serial=1234, storage_check=self.storage,
                       api=self.api, clock=lambda: 0.0)
        options.update(kwargs)
        return self.m._open_staging(**options)

    def test_exact_file_is_flushed_reread_and_renamed_relative_without_reopening(self):
        with self.open() as staging:
            self.assertEqual(len(BODY), staging.write(BODY))
            result = staging.commit("contract.verified")
            self.assertEqual(self.pin.sha256, result.sha256)
            self.assertEqual(len(BODY), result.bytes_written)
            self.assertEqual(DIRECTORY + r"\contract.verified", result.path)
            with self.assertRaises(self.m.StagingError):
                staging.write(b"x")
        names = [x[0] for x in self.api.calls]
        self.assertEqual(1, names.count("create_relative"))
        self.assertEqual(1, names.count("rename_relative"))
        self.assertGreaterEqual(names.count("flush"), 2)
        self.assertLess(names.index("flush"), names.index("rewind"))
        self.assertLess(names.index("read"), names.index("rename_relative"))
        created = [x for x in self.api.calls if x[0] == "open_directory"]
        self.assertEqual(["F:\\", r"F:\kakou", r"F:\kakou\artifacts",
                          r"F:\kakou\artifacts\current", DIRECTORY], [x[1] for x in created])
        self.assertEqual([False, False, False, False, True], [x[2] for x in created])
        self.assertEqual(list(reversed(list(self.api.items))), self.api.closed)

    def test_invalid_directories_or_leaf_names_fail_before_any_native_call(self):
        for directory in (r"C:\other", r"F:relative", r"\\server\share", DIRECTORY + "\\..",
                          DIRECTORY + "\\", DIRECTORY + " ", r"F:\con", r"F:\x:y"):
            with self.subTest(directory=directory):
                with self.assertRaises(self.m.StagingError):
                    self.open(directory=directory)
        for leaf in ("", ".", "..", "a/b", r"a\b", "a:b", "a.", "a ", "con.txt", "NUL", "lpt9.txt"):
            with self.subTest(leaf=leaf):
                with self.assertRaises(self.m.StagingError):
                    self.open(leaf=leaf)
        self.assertEqual([], self.api.calls)

    def test_missing_capacity_guard_and_invalid_volume_identity_do_not_open(self):
        for options in (dict(storage_check=None), dict(volume_serial=-1), dict(volume_serial=True),
                        dict(device=r"\??\F:"), dict(device=""), dict(pin=None)):
            with self.subTest(options=options):
                with self.assertRaises(self.m.StagingError):
                    self.open(**options)
        self.assertEqual([], self.api.calls)

    def test_capacity_denial_precedes_directory_or_file_creation(self):
        self.storage.side_effect = OSError("capacity denied")
        with self.assertRaises(self.m.StagingError):
            self.open()
        self.assertEqual([], self.api.calls)

    def test_parent_link_wrong_volume_or_wrong_canonical_identity_closes_and_stops(self):
        for patch in (dict(attributes=16 | 1024), dict(attributes=0), dict(volume=5678),
                      dict(path=r"\Device\HarddiskVolume8\elsewhere"), dict(file_id=0)):
            with self.subTest(patch=patch):
                self.setUp()
                self.api.after_open = lambda item: item.update(patch)
                with self.assertRaises(self.m.StagingError):
                    self.open()
                self.assertEqual(1, len(self.api.closed))
                self.assertNotIn("create_relative", [x[0] for x in self.api.calls])

    def test_create_failure_never_retries_and_releases_held_directories(self):
        self.api.fail = "create_relative"
        with self.assertRaises(self.m.StagingError):
            self.open()
        self.assertEqual(1, sum(x[0] == "create_relative" for x in self.api.calls))
        self.assertEqual(5, len(self.api.closed))

    def test_invalid_chunk_or_overrun_poison_staging_without_write(self):
        for chunk in (b"", "text", b"x" * (len(BODY) + 1)):
            with self.subTest(chunk_type=type(chunk).__name__):
                self.setUp()
                with self.open() as staging:
                    with self.assertRaises(self.m.StagingError):
                        staging.write(chunk)
                    with self.assertRaises(self.m.StagingError):
                        staging.commit("contract.verified")
                self.assertNotIn("write", [x[0] for x in self.api.calls])
                self.assertNotIn("rename_relative", [x[0] for x in self.api.calls])

    def test_capacity_denial_before_each_write_never_promotes(self):
        with self.open() as staging:
            self.storage.side_effect = OSError("capacity denied")
            with self.assertRaises(self.m.StagingError):
                staging.write(BODY)
            with self.assertRaises(self.m.StagingError):
                staging.commit("contract.verified")
        self.assertEqual(b"", bytes(self.api.data))

    def test_short_write_fault_retains_partial_data_but_never_promotes(self):
        with self.open() as staging:
            def short(handle, chunk):
                self.api.data.extend(chunk[:-1])
                return len(chunk) - 1
            self.api.write = short
            with self.assertRaises(self.m.StagingError):
                staging.write(BODY)
            with self.assertRaises(self.m.StagingError):
                staging.commit("contract.verified")
        self.assertEqual(BODY[:-1], bytes(self.api.data))
        self.assertNotIn("rename_relative", [x[0] for x in self.api.calls])

    def test_wrong_length_or_disk_digest_is_not_promoted(self):
        for body in (BODY[:-1], b"X" + BODY[1:]):
            with self.subTest(body=body):
                self.setUp()
                with self.open() as staging:
                    staging.write(body)
                    with self.assertRaises(self.m.StagingError):
                        staging.commit("contract.verified")
                self.assertNotIn("rename_relative", [x[0] for x in self.api.calls])

    def test_native_failure_at_flush_read_or_rename_faults_without_retry(self):
        for op in ("flush", "rewind", "read", "rename_relative"):
            with self.subTest(op=op):
                self.setUp()
                with self.open() as staging:
                    staging.write(BODY)
                    self.api.fail = op
                    with self.assertRaises(self.m.StagingError):
                        staging.commit("contract.verified")
                    with self.assertRaises(self.m.StagingError):
                        staging.commit("contract.verified")
                self.assertEqual(1, sum(x[0] == op for x in self.api.calls))

    def test_drifted_file_identity_extra_link_or_reparse_is_rejected(self):
        for patch in (dict(file_id=777), dict(links=2), dict(attributes=128 | 1024), dict(volume=1)):
            with self.subTest(patch=patch):
                self.setUp()
                with self.open() as staging:
                    staging.write(BODY)
                    self.api.items[max(self.api.items)].update(patch)
                    with self.assertRaises(self.m.StagingError):
                        staging.commit("contract.verified")
                self.assertNotIn("rename_relative", [x[0] for x in self.api.calls])

    def test_invalid_or_same_final_leaf_is_not_a_move_to_another_directory(self):
        for leaf in ("contract.partial", r"..\outside.iso", r"F:\elsewhere.iso", "other:stream", "aux.iso"):
            with self.subTest(leaf=leaf):
                self.setUp()
                with self.open() as staging:
                    staging.write(BODY)
                    with self.assertRaises(self.m.StagingError):
                        staging.commit(leaf)
                self.assertNotIn("rename_relative", [x[0] for x in self.api.calls])

    def test_post_rename_validation_failure_never_returns_acceptance(self):
        with self.open() as staging:
            staging.write(BODY)
            rename = self.api.rename_relative
            def changed(handle, parent, leaf):
                rename(handle, parent, leaf)
                self.api.items[handle]["path"] = DEVICE + r"\wrong\contract.verified"
            self.api.rename_relative = changed
            with self.assertRaises(self.m.StagingError):
                staging.commit("contract.verified")
        self.assertEqual(1, sum(x[0] == "rename_relative" for x in self.api.calls))

    def test_closed_staging_cannot_flush_write_or_commit(self):
        staging = self.open()
        staging.close()
        for call in (lambda: staging.write(BODY), staging.flush, lambda: staging.commit("contract.verified")):
            with self.assertRaises(self.m.StagingError):
                call()
        count = len(self.api.closed)
        staging.close()
        self.assertEqual(count, len(self.api.closed))

    def test_expired_deadline_prevents_creation_and_writes(self):
        with self.assertRaises(self.m.StagingError):
            self.open(clock=mock.Mock(side_effect=[0.0, 1801.0]))
        self.assertEqual([], self.api.calls)
        self.setUp()
        now = [0.0]
        with self.open(clock=lambda: now[0]) as staging:
            now[0] = 1801.0
            with self.assertRaises(self.m.StagingError):
                staging.write(BODY)
        self.assertNotIn("write", [x[0] for x in self.api.calls])

    def test_close_attempts_all_owned_handles_and_never_deletes(self):
        staging = self.open()
        self.api.fail = "close"
        with self.assertRaises(self.m.StagingError):
            staging.close()
        self.assertEqual(6, sum(x[0] == "close" for x in self.api.calls))
        self.assertFalse(any("delete" in x[0] for x in self.api.calls))

    def test_primary_body_failure_preserved_when_close_also_fails(self):
        with self.assertRaisesRegex(ValueError, "primary") as error:
            with self.open():
                self.api.fail = "close"
                raise ValueError("primary")
        self.assertTrue(any("close" in x for x in error.exception.__notes__))


if __name__ == "__main__":
    unittest.main()
