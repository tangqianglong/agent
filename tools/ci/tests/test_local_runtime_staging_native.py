"""ABI and injected-native contracts; no Windows file or DLL use in these tests."""
import ctypes as C
import hashlib
import unittest
from unittest import mock

from tools.ci import local_runtime_staging as m
from tools.ci import local_runtime_media as media
from tools.ci.tests.test_local_runtime_staging import BODY, DIRECTORY, DEVICE, NativeMemory


class Function:
    def __init__(self, result=1):
        self.calls, self.result, self.action = [], result, None

    def __call__(self, *args):
        self.calls.append(args)
        return self.action(*args) if self.action else self.result


class Library:
    def __getattr__(self, name):
        function = Function()
        setattr(self, name, function)
        return function


class StagingNativeContracts(unittest.TestCase):
    def setUp(self):
        self.kernel, self.nt = Library(), Library()
        self.api = m._WindowsApi(kernel=self.kernel, ntdll=self.nt)

    def test_64bit_windows_structure_sizes_and_offsets(self):
        self.assertEqual(16, C.sizeof(m._UnicodeString))
        self.assertEqual(8, m._UnicodeString.Buffer.offset)
        self.assertEqual(48, C.sizeof(m._ObjectAttributes))
        self.assertEqual((8, 16, 24, 32, 40), tuple(getattr(m._ObjectAttributes, n).offset
                         for n in ('RootDirectory', 'ObjectName', 'Attributes',
                                   'SecurityDescriptor', 'SecurityQualityOfService')))
        self.assertEqual(16, C.sizeof(m._IoStatus))
        self.assertEqual(8, m._IoStatus.Information.offset)
        self.assertEqual(52, C.sizeof(m._FileInformation))
        self.assertEqual(24, C.sizeof(m._RenameInfo))
        self.assertEqual((0, 8, 16, 20), tuple(getattr(m._RenameInfo, n).offset
                         for n in ('Flags', 'RootDirectory', 'FileNameLength', 'FileName')))

    def test_bindings_use_pointer_width_handles_and_32bit_status(self):
        self.assertIs(m.HANDLE, self.kernel.CreateFileW.restype)
        self.assertIs(C.c_int32, self.nt.NtCreateFile.restype)
        self.assertEqual(11, len(self.nt.NtCreateFile.argtypes))
        self.assertIs(m.HANDLE, self.kernel.CloseHandle.argtypes[0])
        self.assertIs(C.c_int64, self.kernel.SetFilePointerEx.argtypes[1])
        self.assertIs(m.DWORD, self.kernel.ReadFile.argtypes[2])
        self.assertIs(m.DWORD, self.nt.NtSetInformationFile.argtypes[3])

    def test_directory_open_never_requests_write_or_delete_share(self):
        self.kernel.CreateFileW.result = 123
        for lock, share in ((False, 3), (True, 1)):
            self.assertEqual(123, self.api.open_directory(DIRECTORY, lock_writes=lock))
            self.assertEqual((DIRECTORY, 0xa0, share, None, 3, 0x2200000, None),
                             self.kernel.CreateFileW.calls[-1])
        for invalid in (None, 0, C.c_void_p(-1).value):
            self.kernel.CreateFileW.result = invalid
            with self.assertRaises(OSError):
                self.api.open_directory(DIRECTORY, lock_writes=True)

    def test_ntcreate_is_exclusive_relative_create_not_open_or_overwrite(self):
        def create(handle, access, attrs, iosb, allocation, flags, share, disposition, options, ea, ea_len):
            attrs = C.cast(attrs, C.POINTER(m._ObjectAttributes)).contents
            name = attrs.ObjectName.contents
            self.assertEqual(456, attrs.RootDirectory)
            self.assertEqual(C.sizeof(m._ObjectAttributes), attrs.Length)
            self.assertEqual(0x1040, attrs.Attributes)
            self.assertIsNone(attrs.SecurityDescriptor)
            self.assertEqual('contract.partial', C.string_at(name.Buffer, name.Length).decode('utf-16-le'))
            self.assertEqual(32, name.Length)
            self.assertEqual(34, name.MaximumLength)
            self.assertEqual(0x110083, access)
            self.assertEqual((None, 0x80, 0, 2, 0x200060, None, 0),
                             (allocation, flags, share, disposition, options, ea, ea_len))
            C.cast(handle, C.POINTER(m.HANDLE)).contents.value = 789
            state = C.cast(iosb, C.POINTER(m._IoStatus)).contents
            state.Status, state.Information = 0, 2
            return 0
        self.nt.NtCreateFile.action = create
        self.assertEqual(789, self.api.create_relative(456, 'contract.partial'))
        self.assertEqual([], self.kernel.CreateFileW.calls)
        self.assertEqual([], self.kernel.CloseHandle.calls)

    def test_ntopen_existing_is_relative_readonly_share_read_and_never_creates(self):
        def open_existing(handle, access, attrs, iosb, allocation, flags, share, disposition,
                          options, ea, ea_len):
            attrs = C.cast(attrs, C.POINTER(m._ObjectAttributes)).contents
            name = attrs.ObjectName.contents
            self.assertEqual(456, attrs.RootDirectory)
            self.assertEqual(0x1040, attrs.Attributes)
            self.assertEqual('contract.verified',
                             C.string_at(name.Buffer, name.Length).decode('utf-16-le'))
            self.assertEqual(0x100081, access)
            self.assertEqual((None, 0x80, 1, 1, 0x200060, None, 0),
                             (allocation, flags, share, disposition, options, ea, ea_len))
            C.cast(handle, C.POINTER(m.HANDLE)).contents.value = 789
            state = C.cast(iosb, C.POINTER(m._IoStatus)).contents
            state.Status, state.Information = 0, 1
            return 0
        self.nt.NtCreateFile.action = open_existing
        self.assertEqual(789, self.api.open_existing_relative(456, 'contract.verified'))
        self.assertEqual([], self.kernel.CreateFileW.calls)
        self.assertEqual([], self.kernel.CloseHandle.calls)

    def test_ntopen_existing_unexpected_create_status_closes_and_stops(self):
        def wrong_status(handle, access, attrs, iosb, *args):
            C.cast(handle, C.POINTER(m.HANDLE)).contents.value = 789
            state = C.cast(iosb, C.POINTER(m._IoStatus)).contents
            state.Status, state.Information = 0, 2
            return 0
        self.nt.NtCreateFile.action = wrong_status
        with self.assertRaisesRegex(m.StagingError, 'existing synchronous'):
            self.api.open_existing_relative(456, 'contract.verified')
        self.assertEqual([(789,)], self.kernel.CloseHandle.calls)

    def test_ntcreate_collision_or_denial_is_not_retried(self):
        for status in (-1073741771, -1073741790, 259):
            self.nt.NtCreateFile.result = status
            with self.assertRaisesRegex(m.StagingError, 'NTSTATUS'):
                self.api.create_relative(456, 'contract.partial')
        self.assertEqual(3, len(self.nt.NtCreateFile.calls))
        self.assertEqual([], self.kernel.CreateFileW.calls)
        self.assertEqual([], self.kernel.CloseHandle.calls)

    def test_success_with_unexpected_io_status_releases_handle(self):
        def create(handle, access, attrs, iosb, *args):
            C.cast(handle, C.POINTER(m.HANDLE)).contents.value = 789
            state = C.cast(iosb, C.POINTER(m._IoStatus)).contents
            state.Status, state.Information = 0, 1  # OPENED is not CREATED.
            return 0
        self.nt.NtCreateFile.action = create
        with self.assertRaisesRegex(m.StagingError, 'new synchronous'):
            self.api.create_relative(456, 'contract.partial')
        self.assertEqual([(789,)], self.kernel.CloseHandle.calls)

    def test_handle_relative_rename_uses_nt_information_class_without_win32_fallback(self):
        # Frozen from the real-host ERROR_INVALID_PARAMETER (87) at the Win32
        # adapter. Keep the parent handle and no-replace semantics; never fall
        # back to a DOS path or another identity after a native rejection.
        self.kernel.SetFileInformationByHandle.result = 0
        self.nt.NtSetInformationFile.result = 0
        self.api.rename_relative(789, 456, 'contract.verified')
        self.assertEqual(1, len(self.nt.NtSetInformationFile.calls))
        self.assertEqual(10, self.nt.NtSetInformationFile.calls[0][-1])
        self.assertEqual([], self.kernel.SetFileInformationByHandle.calls)

    def test_in_place_rename_keeps_parent_lock_without_reopening_a_write_target(self):
        # RootDirectory+relative name makes the I/O manager open a write target,
        # conflicting with the intentionally held deny-write directory handle.
        # A NULL root plus a validated simple leaf renames only within the file's
        # current directory; it neither resolves an absolute path nor drops locks.
        def rename(handle, iosb, buffer, size, kind):
            info = m._RenameInfo.from_buffer(buffer)
            self.assertIsNone(info.RootDirectory)
            self.assertEqual(0, info.Flags)
            self.assertEqual('contract.verified', C.string_at(
                C.addressof(buffer) + m._RenameInfo.FileName.offset,
                info.FileNameLength).decode('utf-16-le'))
            return 0
        self.nt.NtSetInformationFile.action = rename
        self.api.rename_relative(789, 456, 'contract.verified')
        self.assertEqual([], self.kernel.CreateFileW.calls)
        self.assertEqual([], self.kernel.CloseHandle.calls)

    def test_rename_uses_parent_handle_utf16_byte_count_and_no_replace(self):
        def rename(handle, iosb, buffer, size, kind):
            info = m._RenameInfo.from_buffer(buffer)
            self.assertEqual((789, 10, 0, None, 34),
                             (handle, kind, info.Flags, info.RootDirectory, info.FileNameLength))
            self.assertGreaterEqual(size, 20 + 34)
            self.assertEqual('contract.verified', C.string_at(
                C.addressof(buffer) + 20, info.FileNameLength).decode('utf-16-le'))
            C.cast(iosb, C.POINTER(m._IoStatus)).contents.Status = 0
            return 0
        self.nt.NtSetInformationFile.action = rename
        self.api.rename_relative(789, 456, 'contract.verified')
        self.assertEqual([], self.kernel.CreateFileW.calls)

    def test_rename_failure_has_no_retry_or_alternative(self):
        self.nt.NtSetInformationFile.result = -1073741771
        with self.assertRaisesRegex(m.StagingError, 'NTSTATUS=0xc0000035'):
            self.api.rename_relative(789, 456, 'contract.verified')
        self.assertEqual(1, len(self.nt.NtSetInformationFile.calls))
        self.assertEqual([], self.kernel.SetFileInformationByHandle.calls)
        self.assertEqual([], self.kernel.CloseHandle.calls)

    def test_native_leaf_rejects_paths_before_create_and_rename(self):
        for leaf in ('../escape', r'..\escape', 'F:escape', 'con', 'bad ', 'a:b'):
            with self.assertRaises(m.StagingError):
                self.api.create_relative(456, leaf)
            with self.assertRaises(m.StagingError):
                self.api.rename_relative(789, 456, leaf)
        self.assertEqual([], self.nt.NtCreateFile.calls)
        self.assertEqual([], self.nt.NtSetInformationFile.calls)

    def test_native_describe_uses_normalized_nt_path_and_64bit_size_identity(self):
        def describe(handle, pointer):
            info = C.cast(pointer, C.POINTER(m._FileInformation)).contents
            info.Attributes, info.Volume, info.Links = 128, 1234, 1
            info.SizeHigh, info.SizeLow, info.IndexHigh, info.IndexLow = 1, 7, 2, 9
            return 1
        def path(handle, buffer, length, flags):
            self.assertEqual((789, 32768, 2), (handle, length, flags))
            buffer.value = DEVICE + r'\contract.partial'
            return len(buffer.value)
        self.kernel.GetFileInformationByHandle.action = describe
        self.kernel.GetFinalPathNameByHandleW.action = path
        self.assertEqual(dict(path=DEVICE + r'\contract.partial', attributes=128, volume=1234,
                              file_id=(2 << 32) | 9, size=(1 << 32) | 7, links=1),
                         self.api.describe(789))
        self.kernel.GetFileType.result = 2
        with self.assertRaises(m.StagingError):
            self.api.describe(789)
        self.assertEqual(1, len(self.kernel.GetFileInformationByHandle.calls))

    def test_native_describe_rejects_failed_and_truncated_path(self):
        for result in (0, 32768, 40000):
            self.kernel.GetFinalPathNameByHandleW.result = result
            with self.assertRaises((OSError, m.StagingError)):
                self.api.describe(789)

    def test_binary_write_uses_explicit_length_not_c_string_termination(self):
        body = b'a\x00z'
        def write(handle, buffer, count, actual, overlapped):
            self.assertEqual((789, 3, None), (handle, count, overlapped))
            self.assertEqual(body, C.string_at(buffer, count))
            C.cast(actual, C.POINTER(m.DWORD)).contents.value = count
            return 1
        self.kernel.WriteFile.action = write
        self.assertEqual(3, self.api.write(789, body))

    def test_read_bound_and_native_failure_are_explicit(self):
        for count in (0, -1, True, m.CHUNK_BYTES + 1):
            with self.assertRaises(m.StagingError):
                self.api.read(789, count)
        self.assertEqual([], self.kernel.ReadFile.calls)
        def oversize(handle, buffer, count, actual, overlapped):
            C.cast(actual, C.POINTER(m.DWORD)).contents.value = count + 1
            return 1
        self.kernel.ReadFile.action = oversize
        with self.assertRaises(m.StagingError):
            self.api.read(789, 3)
        self.kernel.ReadFile.action, self.kernel.ReadFile.result = None, 0
        with self.assertRaises(OSError):
            self.api.read(789, 3)

    def test_native_rewind_checks_actual_offset(self):
        def wrong(handle, offset, actual, origin):
            self.assertEqual((789, 0, 0), (handle, offset, origin))
            C.cast(actual, C.POINTER(C.c_int64)).contents.value = 1
            return 1
        self.kernel.SetFilePointerEx.action = wrong
        with self.assertRaises(m.StagingError):
            self.api.rewind(789)

    def test_flush_and_close_errors_are_not_ignored(self):
        self.kernel.FlushFileBuffers.result = self.kernel.CloseHandle.result = 0
        with self.assertRaises(OSError):
            self.api.flush(789)
        with self.assertRaises(OSError):
            self.api.close(789)
        self.assertEqual(1, len(self.kernel.CloseHandle.calls))


class StagingIntegrationContracts(unittest.TestCase):
    def test_media_reader_integrates_with_same_handle_staging_without_disk_or_network(self):
        import io
        from email.message import Message
        api = NativeMemory()
        pin = media.MediaPin(media.ISO_URL, len(BODY), hashlib.sha256(BODY).hexdigest())
        response = io.BytesIO(BODY)
        response.status, response.headers = 200, Message()
        response.headers['Content-Length'] = str(len(BODY))
        response.geturl = lambda: media.ISO_URL
        storage = mock.Mock()
        with m._open_staging(directory=DIRECTORY, leaf='contract.partial', pin=pin, device=DEVICE,
                             volume_serial=1234, storage_check=storage, api=api, clock=lambda: 0) as stage:
            receipt = media._copy_verified_response(response, stage, pin, storage_check=storage,
                                                     deadline=1800, clock=lambda: 0)
            committed = stage.commit('contract.verified')
            self.assertEqual(receipt.sha256, committed.sha256)
        self.assertEqual(BODY, bytes(api.data))
        self.assertEqual(1, sum(x[0] == 'create_relative' for x in api.calls))
        self.assertEqual(1, sum(x[0] == 'rename_relative' for x in api.calls))

    def test_created_file_with_bad_metadata_closes_every_handle(self):
        api = NativeMemory()
        create = api.create_relative
        def changed(parent, leaf):
            handle = create(parent, leaf)
            api.items[handle]['links'] = 2
            return handle
        api.create_relative = changed
        pin = media.MediaPin(media.ISO_URL, len(BODY), hashlib.sha256(BODY).hexdigest())
        with self.assertRaises(m.StagingError):
            m._open_staging(directory=DIRECTORY, leaf='contract.partial', pin=pin, device=DEVICE,
                            volume_serial=1234, storage_check=lambda count: None, api=api, clock=lambda: 0)
        self.assertEqual(6, len(api.closed))
        self.assertFalse(any(x[0] in ('write', 'rename_relative') for x in api.calls))


if __name__ == '__main__':
    unittest.main()
