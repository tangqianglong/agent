"""Injected Win32 ABI/error boundaries; no DLL, live directory or payload writes."""
import ctypes as C
import hashlib
import unittest
from unittest import mock

from tools.ci import local_runtime_prepare as m
from tools.ci import local_runtime_staging as staging
from tools.ci.tests.test_local_runtime_staging_native import Library
from tools.ci.tests.test_local_runtime_prepare import Memory, Volume, ROOT, BODY
from tools.ci.local_runtime_media import MediaPin, ISO_URL


def packed(kind, name, *, next_record=0, **fields):
    encoded = name.encode("utf-16-le")
    length = max(C.sizeof(kind), (kind.Name.offset + len(encoded) + 7) // 8 * 8)
    buffer = C.create_string_buffer(length)
    row = kind.from_buffer(buffer)
    row.Next, row.NameLength = next_record, len(encoded)
    for key, value in fields.items(): setattr(row, key, value)
    C.memmove(C.addressof(buffer) + kind.Name.offset, encoded, len(encoded))
    return buffer.raw


def directory(name="media", **fields):
    values = dict(Attributes=16, Identity=77, Size=0, Allocated=0)
    values.update(fields)
    return packed(m._DirectoryInfo, name, **values)


def stream(name="::$DATA", **fields):
    values = dict(Size=25, Allocated=4096)
    values.update(fields)
    return packed(m._StreamInfo, name, **values)


class InventoryTests(unittest.TestCase):
    def setUp(self):
        self.kernel = Library()
        self.code = 0
        self.clears = 0
        def clear(): self.code = 0; self.clears += 1
        self.api = m._Inventory(kernel=self.kernel, last_error=lambda: self.code, clear_error=clear)
        self.responses = []
        def query(handle, kind, buffer, size):
            expected_kind, ok, error, data = self.responses.pop(0)
            self.assertEqual(expected_kind, kind)
            self.assertEqual(123, handle)
            self.assertGreaterEqual(size, len(data))
            self.code = error
            if data: C.memmove(buffer, data, len(data))
            return ok
        self.kernel.GetFileInformationByHandleEx.action = query

    def standard(self, **kwargs):
        values = dict(Allocated=4096, Size=25, Links=1, DeletePending=0, Directory=0)
        values.update(kwargs)
        value = m._StandardInfo(**values)
        return bytes(value)

    def test_abi_offsets_sizes_and_pointer_safe_readonly_binding(self):
        self.assertEqual((112, 96, 104, 70), (C.sizeof(m._DirectoryInfo),
            m._DirectoryInfo.Identity.offset, m._DirectoryInfo.Name.offset, m._DirectoryInfo.ShortName.offset))
        self.assertEqual((32, 24), (C.sizeof(m._StreamInfo), m._StreamInfo.Name.offset))
        self.assertEqual((24, 20, 21), (C.sizeof(m._StandardInfo),
            m._StandardInfo.DeletePending.offset, m._StandardInfo.Directory.offset))
        self.assertEqual([m.HANDLE, C.c_int, C.c_void_p, m.DWORD], self.kernel.GetFileInformationByHandleEx.argtypes)
        self.assertEqual({"GetFileInformationByHandleEx"}, set(vars(self.kernel)))

    def test_directory_restart_continue_and_only_no_more_is_terminal(self):
        self.responses = [(11, 1, 0, directory()), (10, 1, 0, directory("state", Identity=78)),
                          (10, 0, 18, b"")]
        checks = mock.Mock()
        rows = self.api.entries(123, checks)
        self.assertEqual(["media", "state"], [r["name"] for r in rows])
        self.assertEqual(3, self.clears)
        self.assertGreaterEqual(checks.call_count, 3)

    def test_empty_directory_is_an_explicit_no_more_result(self):
        self.responses = [(11, 0, 18, b"")]
        self.assertEqual([], self.api.entries(123, lambda: None))

    def test_directory_access_invalid_parameter_and_more_data_do_not_retry(self):
        for error in (5, 2, 38, 87, 234, 0):
            with self.subTest(error=error):
                self.setUp(); self.responses = [(11, 0, error, b"")]
                with self.assertRaises(m.PreparationError): self.api.entries(123, lambda: None)
                self.assertEqual(1, len(self.kernel.GetFileInformationByHandleEx.calls))

    def test_directory_duplicates_reparse_negative_sizes_and_bad_ids_reject(self):
        for first, second in ((directory(), directory()), (directory(Attributes=0x410), None),
                              (directory(Identity=0), None), (directory(Allocated=-1), None),
                              (directory(Size=-1), None), (directory("..", Attributes=128), None)):
            with self.subTest(first=first):
                self.setUp(); self.responses = [(11, 1, 0, first)]
                if second: self.responses.append((10, 1, 0, second))
                with self.assertRaises(m.PreparationError): self.api.entries(123, lambda: None)

    def test_only_real_dot_directories_are_ignored(self):
        first = directory(".")
        first = directory(".", next_record=len(first))
        self.responses = [(11, 1, 0, first + directory("..", Identity=76)), (10, 0, 18, b"")]
        self.assertEqual([], self.api.entries(123, lambda: None))

    def test_page_limit_is_incomplete_not_success(self):
        self.responses = [(11 if i == 0 else 10, 1, 0, directory(str(i), Identity=i+1)) for i in range(4)]
        with self.assertRaisesRegex(m.PreparationError, "page limit"):
            self.api.entries(123, lambda: None)
        self.assertEqual(4, len(self.kernel.GetFileInformationByHandleEx.calls))

    def test_per_record_limit_cannot_hide_extra_page_entries(self):
        names = [directory(str(i), Identity=i+1) for i in range(65)]
        raw = b"".join(directory(str(i), Identity=i+1, next_record=len(names[i]) if i < 64 else 0)
                       for i in range(65))
        self.responses = [(11, 1, 0, raw)]
        with self.assertRaisesRegex(m.PreparationError, "record bound"):
            self.api.entries(123, lambda: None)

    def test_malformed_record_lengths_offsets_and_utf16_are_bounded(self):
        original = directory()
        for case in ("short", "empty", "odd", "huge", "overlap", "alignment", "outside", "surrogate", "nul"):
            with self.subTest(case=case):
                data = bytearray(original)
                row = m._DirectoryInfo.from_buffer(data)
                if case == "short": data = data[:10]
                elif case == "empty": row.NameLength = 0
                elif case == "odd": row.NameLength = 3
                elif case == "huge": row.NameLength = 512
                elif case == "overlap": row.Next = 8
                elif case == "alignment": row.Next = 121
                elif case == "outside": row.Next = 65536
                elif case == "surrogate": data[104:106] = b"\x00\xd8"
                else: data[104:106] = b"\x00\x00"
                with self.assertRaises(m.PreparationError): m._records(bytes(data), m._DirectoryInfo)

    def test_usage_uses_maximum_of_logical_and_allocated_stream_bytes(self):
        self.responses = [(1, 1, 0, self.standard()), (7, 1, 0, stream(Allocated=8192))]
        self.assertEqual(8192, self.api.usage(123, directory=False))
        self.assertEqual(2, self.clears)

    def test_no_streams_eof_is_accepted_only_for_directories(self):
        for ok in (0, 1):
            with self.subTest(ok=ok):
                self.setUp()
                self.responses = [
                    (1, 1, 0, self.standard(Directory=1, Size=0, Allocated=8192)),
                    (7, ok, 38, b""),
                ]
                self.assertEqual(8192, self.api.usage(123, directory=True))
        self.setUp()
        self.responses = [(1, 1, 0, self.standard()), (7, 0, 38, b"")]
        with self.assertRaisesRegex(m.PreparationError, "missing its unnamed data stream"):
            self.api.usage(123, directory=False)

    def test_stale_eof_is_cleared_before_stream_query(self):
        def query(handle, kind, buffer, size):
            if kind == 1:
                C.memmove(buffer, self.standard(), C.sizeof(m._StandardInfo)); self.code = 38
            else:
                self.assertEqual(0, self.code); C.memmove(buffer, stream(), len(stream()))
            return 1
        self.kernel.GetFileInformationByHandleEx.action = query
        self.assertEqual(4096, self.api.usage(123, directory=False))

    def test_payload_missing_stream_and_any_named_stream_are_rejected(self):
        for payload, error in ((b"", 38), (stream(":hidden:$DATA"), 0), (stream(Size=26), 0),
                               (stream(Allocated=-1), 0)):
            with self.subTest(payload=payload):
                self.setUp(); self.responses = [(1, 1, 0, self.standard()), (7, 1, error, payload)]
                with self.assertRaises(m.PreparationError): self.api.usage(123, directory=False)

    def test_directory_data_stream_cannot_escape_aggregate_accounting(self):
        self.responses = [(1, 1, 0, self.standard(Directory=1)), (7, 1, 0, stream())]
        with self.assertRaises(m.PreparationError): self.api.usage(123, directory=True)

    def test_multiple_streams_are_rejected_even_if_zero_length(self):
        first = stream(Size=0, Allocated=0)
        payload = stream(Size=0, Allocated=0, next_record=len(first)) + stream(":ads:$DATA", Size=0, Allocated=0)
        self.responses = [(1, 1, 0, self.standard(Size=0)), (7, 1, 0, payload)]
        with self.assertRaises(m.PreparationError): self.api.usage(123, directory=False)

    def test_standard_deleted_hardlinked_wrong_type_and_negative_size_fail(self):
        for delta in (dict(DeletePending=1), dict(Links=2), dict(Links=0), dict(Directory=1),
                      dict(Directory=2), dict(Size=-1), dict(Allocated=-1)):
            with self.subTest(delta=delta):
                self.setUp(); self.responses = [(1, 1, 0, self.standard(**delta))]
                with self.assertRaises(m.PreparationError): self.api.usage(123, directory=False)
                self.assertEqual(1, len(self.kernel.GetFileInformationByHandleEx.calls))

    def test_usage_api_failures_do_not_return_zero_or_retry(self):
        for kind in (1, 7):
            with self.subTest(kind=kind):
                self.setUp(); self.responses = [] if kind == 1 else [(1, 1, 0, self.standard())]
                self.responses.append((kind, 0, 5, b""))
                with self.assertRaises(m.PreparationError): self.api.usage(123, directory=False)
                self.assertEqual(1 if kind == 1 else 2, len(self.kernel.GetFileInformationByHandleEx.calls))


class PrivateApiTests(unittest.TestCase):
    def setUp(self):
        self.kernel, self.nt, self.security, self.inventory = Library(), Library(), mock.Mock(), mock.Mock()
        self.api = m._MediaWindowsApi(kernel=self.kernel, ntdll=self.nt,
                                      security=self.security, inventory=self.inventory)

    def test_private_inventory_directory_has_list_and_readcontrol_not_write_or_delete(self):
        self.kernel.CreateFileW.result = 123
        self.assertEqual(123, self.api.open_directory(ROOT, lock_writes=True))
        self.assertEqual((ROOT, 0x200a1, 1, None, 3, 0x2200000, None), self.kernel.CreateFileW.calls[-1])
        self.security.check_exact_runtime_directory.assert_called_once_with(123)
        self.security.check_private.assert_not_called()
        self.assertIs(self.api._private_handles[123], True)

    def test_existing_media_requires_private_parent_and_rechecks_file_acl(self):
        self.api._private_handles[456] = True
        def opened(handle, access, attrs, iosb, *args):
            C.cast(handle, C.POINTER(m.HANDLE)).contents.value = 789
            state = C.cast(iosb, C.POINTER(staging._IoStatus)).contents
            state.Status, state.Information = 0, 1
            return 0
        self.nt.NtCreateFile.action = opened
        self.assertEqual(789, self.api.open_existing_relative(456, m.FINAL_LEAF))
        self.assertEqual(0x120081, self.nt.NtCreateFile.calls[-1][1])
        self.security.check_exact_runtime_directory.assert_called_once_with(456)
        self.security.check_private.assert_called_once_with(789, require_protected=False)
        self.assertIs(self.api._private_handles[789], False)

    def test_new_media_rechecks_exact_parent_before_admitting_empty_child(self):
        self.api._private_handles[456] = True
        def created(handle, access, attrs, iosb, *args):
            C.cast(handle, C.POINTER(m.HANDLE)).contents.value = 789
            state = C.cast(iosb, C.POINTER(staging._IoStatus)).contents
            state.Status, state.Information = 0, 2
            return 0
        self.nt.NtCreateFile.action = created
        self.assertEqual(789, self.api.create_relative(456, m.PARTIAL_LEAF))
        self.security.check_exact_runtime_directory.assert_called_once_with(456)
        self.security.check_private.assert_called_once_with(789, require_protected=False)
        self.assertIs(self.api._private_handles[789], False)

    def test_held_media_directories_use_exact_acl_on_describe(self):
        self.api._private_handles.update({123: True, 789: False})
        with mock.patch.object(staging._WindowsApi, 'describe', return_value={'attributes': 128}):
            self.api.describe(123)
            self.api.describe(789)
            self.api.describe(999)
        self.security.check_exact_runtime_directory.assert_called_once_with(123)
        self.security.check_private.assert_called_once_with(789, require_protected=False)

    def test_existing_media_never_opens_beneath_nonprivate_parent(self):
        with self.assertRaisesRegex(Exception, 'private_parent_required'):
            self.api.open_existing_relative(456, m.FINAL_LEAF)
        self.assertEqual([], self.nt.NtCreateFile.calls)
        self.security.check_exact_runtime_directory.assert_not_called()
        self.security.check_private.assert_not_called()

    def test_nonprivate_ancestor_cannot_be_enumerated(self):
        self.kernel.CreateFileW.result = 123
        self.api.open_directory("F:\\", lock_writes=False)
        self.assertEqual(0xa0, self.kernel.CreateFileW.calls[-1][1])
        with self.assertRaises(m.PreparationError): self.api.entries(123, lambda: None)
        with self.assertRaises(m.PreparationError): self.api.usage(123, directory=True)
        self.security.check_exact_runtime_directory.assert_not_called()
        self.security.check_private.assert_not_called()
        self.inventory.entries.assert_not_called()

    def test_failed_acl_closes_handle_without_inventory_fallback(self):
        self.kernel.CreateFileW.result = 123
        self.security.check_exact_runtime_directory.side_effect = RuntimeError("acl-denied")
        with self.assertRaisesRegex(RuntimeError, "acl-denied"): self.api.open_directory(ROOT, lock_writes=True)
        self.assertEqual([(123,)], self.kernel.CloseHandle.calls)
        self.inventory.entries.assert_not_called()

    def test_null_zero_and_invalid_native_directory_handles_never_reach_acl(self):
        for handle in (None, 0, C.c_void_p(-1).value):
            with self.subTest(handle=handle):
                self.setUp(); self.kernel.CreateFileW.result = handle
                with self.assertRaises(OSError): self.api.open_directory(ROOT, lock_writes=True)
                self.security.check_exact_runtime_directory.assert_not_called()
                self.security.check_private.assert_not_called()


class AdditionalIntegrationTests(unittest.TestCase):
    def setUp(self):
        self.api, self.volume = Memory(), Volume()
        self.pin = MediaPin(ISO_URL, len(BODY), hashlib.sha256(BODY).hexdigest())

    def test_budget_callback_rejects_wrong_remaining_even_with_abundant_disk(self):
        with m._MediaBudget(self.api, self.volume, self.pin, lambda: 0) as budget:
            for remaining in (0, self.pin.size - 1, self.pin.size + 1, True):
                with self.subTest(remaining=remaining):
                    with self.assertRaises(m.PreparationError): budget.check(remaining)

    def test_total_deadline_is_distinct_from_per_scan_deadline(self):
        now = [0]
        with m._MediaBudget(self.api, self.volume, self.pin, lambda: now[0]) as budget:
            now[0] = m.TOTAL_SECONDS
            with self.assertRaisesRegex(m.PreparationError, "deadline"): budget.check(self.pin.size)
        self.assertEqual(set(self.api.items), set(self.api.closed))

    def test_readonly_volume_is_rejected_before_any_directory_or_payload_open(self):
        self.volume.flags |= 0x80000
        with self.assertRaises(m.PreparationError):
            m._MediaBudget(self.api, self.volume, self.pin, lambda: 0)
        self.assertEqual([], self.api.calls)

    def test_root_allocation_counts_toward_aggregate(self):
        self.api.usage_values[ROOT] = 40 * 1024**3
        with self.assertRaisesRegex(m.PreparationError, "aggregate"):
            m._MediaBudget(self.api, self.volume, self.pin, lambda: 0)
        self.assertEqual(set(self.api.items), set(self.api.closed))

    def test_invalid_clock_cannot_open_any_directory(self):
        for clock in (lambda: float("nan"), lambda: True, lambda: float("inf")):
            with self.subTest(clock=clock):
                with self.assertRaises(m.PreparationError): m._MediaBudget(self.api, self.volume, self.pin, clock)
                self.assertEqual([], self.api.calls)

    def test_primary_failure_preserved_when_all_budget_closes_fail(self):
        with self.assertRaisesRegex(RuntimeError, "original") as captured:
            with m._MediaBudget(self.api, self.volume, self.pin, lambda: 0):
                self.api.fail = "close"
                raise RuntimeError("original")
        self.assertIn("runtime budget handle release also failed", captured.exception.__notes__)
        self.assertEqual(len(self.api.items), sum(c[0] == "close" for c in self.api.calls))


if __name__ == "__main__":
    unittest.main()
