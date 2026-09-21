"""Injected Win32 ACL/token and staging failure paths; no live object mutations."""
from contextlib import ExitStack
import ctypes as C
import hashlib
import struct
import unittest
from unittest import mock

from tools.ci import local_runtime_acl as m
from tools.ci import local_runtime_staging as staging
from tools.ci.local_runtime_media import MediaPin, ISO_URL
from tools.ci.tests.test_local_runtime_acl import descriptor, sid, USER, OTHER, FULL
from tools.ci.tests.test_local_runtime_staging import NativeMemory, BODY, DIRECTORY, DEVICE
from tools.ci.tests.test_local_runtime_staging_native import Library


def out(pointer, kind, value):
    C.cast(pointer, C.POINTER(kind)).contents.value = value


class SecurityNativeTests(unittest.TestCase):
    def setUp(self):
        self.kernel, self.advapi = Library(), Library()
        self.error = 122
        self.api = m._WindowsSecurityApi(kernel=self.kernel, advapi=self.advapi,
                                         last_error=lambda: self.error)
        self.kernel.LocalFree.result = None
        self.descriptor = C.create_string_buffer(descriptor())
        def security(handle, kind, flags, owner, group, dacl, sacl, pointer):
            self.assertEqual((123, 1, 5, None, None, None, None),
                             (handle, kind, flags, owner, group, dacl, sacl))
            out(pointer, m.HANDLE, C.addressof(self.descriptor))
            return 0
        self.advapi.GetSecurityInfo.action = security
        self.advapi.GetSecurityDescriptorLength.result = len(self.descriptor) - 1
        def control(pointer, flags, revision):
            out(flags, C.c_uint16, 0x9004); out(revision, m.DWORD, 1)
            return 1
        self.advapi.GetSecurityDescriptorControl.action = control
        def open_thread(thread, access, as_self, handle):
            self.assertEqual((8, True), (access, as_self))
            out(handle, m.HANDLE, 456)
            return 1
        self.advapi.OpenThreadToken.action = open_thread
        self.token_data = sid(USER)
        self.token_pointer_delta = 16
        self.actual_delta = 0
        def token(handle, kind, buffer, size, needed):
            self.assertEqual(456, handle.value)
            self.assertEqual(1, kind)
            out(needed, m.DWORD, 16 + len(self.token_data) + (self.actual_delta if buffer else 0))
            if buffer is None:
                return 0
            C.memmove(C.addressof(buffer) + 16, self.token_data, len(self.token_data))
            m._TokenUser.from_buffer(buffer).Sid = C.addressof(buffer) + self.token_pointer_delta
            return 1
        self.advapi.GetTokenInformation.action = token

    def test_native_bindings_are_read_only_pointer_width_safe(self):
        self.assertEqual(16, C.sizeof(m._TokenUser))
        self.assertEqual(8, m._TokenUser.Attributes.offset)
        self.assertIs(m.DWORD, self.advapi.GetSecurityInfo.restype)
        self.assertIs(m.HANDLE, self.advapi.GetSecurityInfo.argtypes[0])
        self.assertIs(m.HANDLE, self.kernel.LocalFree.restype)
        self.assertEqual(8, len(self.advapi.GetSecurityInfo.argtypes))
        self.assertIs(m.BOOL, self.advapi.OpenThreadToken.argtypes[2])
        for forbidden in ('SetSecurityInfo', 'AdjustTokenPrivileges', 'SetThreadToken', 'ImpersonateSelf'):
            self.assertNotIn(forbidden, vars(self.advapi))

    def test_descriptor_is_read_by_handle_and_owned_buffer_is_freed(self):
        self.assertEqual(descriptor(), self.api.descriptor(123))
        self.assertEqual([(C.addressof(self.descriptor),)], self.kernel.LocalFree.calls)
        self.assertEqual(1, len(self.advapi.GetSecurityInfo.calls))

    def test_security_api_denial_is_terminal_without_retry(self):
        self.advapi.GetSecurityInfo.action = None
        self.advapi.GetSecurityInfo.result = 5
        with self.assertRaises(OSError): self.api.descriptor(123)
        self.assertEqual(1, len(self.advapi.GetSecurityInfo.calls))
        self.assertEqual([], self.kernel.LocalFree.calls)

    def test_missing_descriptor_cannot_be_copied_or_freed(self):
        self.advapi.GetSecurityInfo.action = lambda *args: 0
        with self.assertRaisesRegex(m.SecurityPolicyError, 'descriptor_missing'):
            self.api.descriptor(123)
        self.assertEqual([], self.advapi.IsValidSecurityDescriptor.calls)
        self.assertEqual([], self.kernel.LocalFree.calls)

    def test_invalid_absolute_or_oversized_native_descriptor_still_freed(self):
        for case in ('invalid', 'absolute', 'oversized', 'short', 'control_error'):
            with self.subTest(case=case):
                self.setUp()
                if case == 'invalid': self.advapi.IsValidSecurityDescriptor.result = 0
                elif case in ('absolute', 'control_error'):
                    def control(pointer, flags, revision):
                        out(flags, C.c_uint16, 4);out(revision, m.DWORD, 1)
                        return 0 if case == 'control_error' else 1
                    self.advapi.GetSecurityDescriptorControl.action = control
                else: self.advapi.GetSecurityDescriptorLength.result = 65537 if case == 'oversized' else 19
                with self.assertRaises((OSError, m.SecurityPolicyError)):
                    self.api.descriptor(123)
                self.assertEqual(1, len(self.kernel.LocalFree.calls))

    def test_release_failure_never_replaces_primary_descriptor_failure(self):
        self.advapi.IsValidSecurityDescriptor.result = 0
        self.kernel.LocalFree.result = 99
        with self.assertRaisesRegex(m.SecurityPolicyError, 'native_descriptor_invalid') as caught:
            self.api.descriptor(123)
        self.assertIn('descriptor cleanup failed', caught.exception.__notes__)
        self.advapi.IsValidSecurityDescriptor.result = 1
        with self.assertRaisesRegex(m.SecurityPolicyError, 'descriptor_release_failed'):
            self.api.descriptor(123)

    def test_thread_token_user_is_queried_without_process_identity_fallback(self):
        self.assertEqual(USER, self.api.caller_sid())
        self.assertEqual([], self.advapi.OpenProcessToken.calls)
        self.assertEqual([(456,)], self.kernel.CloseHandle.calls)
        self.assertEqual(2, len(self.advapi.GetTokenInformation.calls))

    def test_only_no_thread_token_allows_reading_process_token(self):
        self.advapi.OpenThreadToken.action = None
        self.advapi.OpenThreadToken.result = 0
        self.error = 1008
        def process(process, access, token):
            self.assertEqual(8, access)
            out(token, m.HANDLE, 456);self.error = 122
            return 1
        self.advapi.OpenProcessToken.action = process
        self.assertEqual(USER, self.api.caller_sid())
        self.assertEqual(1, len(self.advapi.OpenProcessToken.calls))
        self.assertEqual([(456,)], self.kernel.CloseHandle.calls)

    def test_thread_token_denial_never_switches_identity(self):
        for code in (5, 1347, 87):
            self.advapi.OpenThreadToken.action = None
            self.advapi.OpenThreadToken.result = 0
            self.error = code
            with self.assertRaises(OSError): self.api.caller_sid()
        self.assertEqual([], self.advapi.OpenProcessToken.calls)
        self.assertEqual([], self.advapi.GetTokenInformation.calls)
        self.assertEqual([], self.kernel.CloseHandle.calls)

    def test_process_token_denial_is_not_retried(self):
        self.advapi.OpenThreadToken.action = None
        self.advapi.OpenThreadToken.result = 0
        self.error = 1008
        self.advapi.OpenProcessToken.result = 0
        with self.assertRaises(OSError): self.api.caller_sid()
        self.assertEqual(1, len(self.advapi.OpenProcessToken.calls))
        self.assertEqual([], self.advapi.GetTokenInformation.calls)

    def test_token_size_result_and_allocation_are_bounded_before_second_read(self):
        for size, error, result in ((0, 122, 0), (23, 122, 0), (4097, 122, 0),
                                     (44, 5, 0), (44, 122, 1)):
            with self.subTest(size=size, error=error, result=result):
                self.setUp();self.error = error
                def token(handle, kind, buffer, capacity, needed):
                    out(needed, m.DWORD, size);return result
                self.advapi.GetTokenInformation.action = token
                with self.assertRaises(m.SecurityPolicyError): self.api.caller_sid()
                self.assertEqual(1, len(self.advapi.GetTokenInformation.calls))
                self.assertEqual([(456,)], self.kernel.CloseHandle.calls)

    def test_returned_token_length_and_sid_pointer_never_escape_owned_buffer(self):
        for delta in (-16, -1, 1, 12, 17, 40, 44, 4096):
            with self.subTest(delta=delta):
                self.setUp();self.token_pointer_delta = delta
                with self.assertRaises(m.SecurityPolicyError): self.api.caller_sid()
                self.assertEqual([(456,)], self.kernel.CloseHandle.calls)
        for delta in (-30, -1, 1):
            with self.subTest(length_delta=delta):
                self.setUp();self.actual_delta = delta
                with self.assertRaises(m.SecurityPolicyError): self.api.caller_sid()
                self.assertEqual([(456,)], self.kernel.CloseHandle.calls)

    def test_token_buffer_api_failure_and_malformed_sid_release_token(self):
        for data in (bytes([2, 4]) + sid(USER)[2:], bytes([1, 16]) + sid(USER)[2:]):
            self.setUp();self.token_data = data
            with self.assertRaises(m.SecurityPolicyError): self.api.caller_sid()
            self.assertEqual([(456,)], self.kernel.CloseHandle.calls)
        self.setUp()
        original = self.advapi.GetTokenInformation.action
        def fail_read(handle, kind, buffer, size, needed):
            return 0 if buffer is not None else original(handle, kind, buffer, size, needed)
        self.advapi.GetTokenInformation.action = fail_read
        with self.assertRaises(OSError): self.api.caller_sid()
        self.assertEqual([(456,)], self.kernel.CloseHandle.calls)

    def test_token_close_failure_is_reported_and_keeps_primary_error(self):
        self.kernel.CloseHandle.result = 0
        with self.assertRaises(OSError): self.api.caller_sid()
        self.actual_delta = 1
        with self.assertRaisesRegex(m.SecurityPolicyError, 'token_buffer_bound') as caught:
            self.api.caller_sid()
        self.assertIn('token cleanup failed', caught.exception.__notes__)

    def test_native_security_and_token_reads_integrate_without_exposing_sid(self):
        result = self.api.check_private(123, require_protected=True)
        self.assertEqual('caller', result.owner_role)
        self.assertNotIn(USER, repr(result))
        self.assertEqual(1, len(self.kernel.LocalFree.calls))
        self.assertEqual(1, len(self.kernel.CloseHandle.calls))

    def test_exact_runtime_directory_check_uses_the_same_held_handle(self):
        result = self.api.check_exact_runtime_directory(123)
        self.assertEqual('caller', result.owner_role)
        self.assertEqual(1, len(self.advapi.GetSecurityInfo.calls))
        self.assertEqual(1, len(self.kernel.LocalFree.calls))
        self.assertEqual(1, len(self.kernel.CloseHandle.calls))


class PrivateStagingTests(unittest.TestCase):
    def setUp(self):
        self.kernel, self.nt, self.security = Library(), Library(), mock.Mock()
        self.api = staging._PrivateWindowsApi(kernel=self.kernel, ntdll=self.nt, security=self.security)
        self.kernel.CreateFileW.result = 123
        def create(handle, access, attrs, status, *args):
            out(handle, staging.HANDLE, 456)
            iosb = C.cast(status, C.POINTER(staging._IoStatus)).contents
            iosb.Status, iosb.Information = 0, 2
            return 0
        self.nt.NtCreateFile.action = create

    def test_security_read_access_does_not_weaken_existing_sharing_or_create(self):
        self.api.open_directory(DIRECTORY, lock_writes=True)
        args = self.kernel.CreateFileW.calls[-1]
        self.assertEqual((0x200a0, 1, None, 3, 0x2200000, None), args[1:])
        self.api.create_relative(123, 'contract.partial')
        args = self.nt.NtCreateFile.calls[-1]
        self.assertEqual(0x130083, args[1])
        self.assertEqual((0, 2, 0x200060, None, 0), args[6:])
        self.assertEqual([mock.call(123, require_protected=True),
                          mock.call(123, require_protected=True),
                          mock.call(456, require_protected=False)], self.security.check_private.call_args_list)

    def test_private_directory_denial_closes_it_before_any_child_create(self):
        self.security.check_private.side_effect = m.SecurityPolicyError('dacl_not_protected')
        with self.assertRaises(m.SecurityPolicyError):
            self.api.open_directory(DIRECTORY, lock_writes=True)
        self.assertEqual([(123,)], self.kernel.CloseHandle.calls)
        self.assertEqual([], self.nt.NtCreateFile.calls)
        self.assertEqual({}, self.api._private_handles)

    def test_unknown_parent_or_changed_parent_acl_never_creates_child(self):
        with self.assertRaisesRegex(m.SecurityPolicyError, 'private_parent_required'):
            self.api.create_relative(123, 'contract.partial')
        self.api.open_directory(DIRECTORY, lock_writes=True)
        self.security.check_private.side_effect = m.SecurityPolicyError('untrusted_allow')
        with self.assertRaises(m.SecurityPolicyError):
            self.api.create_relative(123, 'contract.partial')
        self.assertEqual([], self.nt.NtCreateFile.calls)
        self.assertEqual([], self.kernel.WriteFile.calls)

    def test_bad_child_inheritance_closes_empty_child_without_writing_or_deleting(self):
        self.api.open_directory(DIRECTORY, lock_writes=True)
        self.security.check_private.side_effect = [None, m.SecurityPolicyError('untrusted_allow')]
        with self.assertRaises(m.SecurityPolicyError):
            self.api.create_relative(123, 'contract.partial')
        self.assertEqual([(456,)], self.kernel.CloseHandle.calls)
        self.assertEqual([], self.kernel.WriteFile.calls)
        self.assertEqual({123: True}, self.api._private_handles)
        self.assertNotIn('DeleteFileW', vars(self.kernel))

    def test_cleanup_failure_does_not_mask_permission_rule(self):
        self.security.check_private.side_effect = m.SecurityPolicyError('untrusted_allow')
        self.kernel.CloseHandle.result = 0
        with self.assertRaisesRegex(m.SecurityPolicyError, 'untrusted_allow') as caught:
            self.api.open_directory(DIRECTORY, lock_writes=True)
        self.assertIn('private staging handle cleanup failed', caught.exception.__notes__)

    def test_ancestors_are_pinned_without_demanding_volume_root_private_acl(self):
        self.api.open_directory('F:\\', lock_writes=False)
        self.security.check_private.assert_not_called()
        self.assertEqual((0xa0, 3), self.kernel.CreateFileW.calls[-1][1:3])
        self.assertEqual({}, self.api._private_handles)

    def test_held_directory_and_file_acls_are_rechecked_on_describe(self):
        self.api.open_directory(DIRECTORY, lock_writes=True)
        self.api.create_relative(123, 'contract.partial')
        self.security.check_private.reset_mock()
        with mock.patch.object(staging._WindowsApi, 'describe', return_value={'attributes': 128}):
            self.api.describe(123);self.api.describe(456);self.api.describe(789)
        self.assertEqual([mock.call(123, require_protected=True), mock.call(456, require_protected=False)],
                         self.security.check_private.call_args_list)
        self.api.close(456);self.api.close(123)
        self.assertEqual({}, self.api._private_handles)

    def test_full_staging_failure_closes_all_ancestors_and_poisoned_stage_cannot_write(self):
        for failure in ('directory', 'child', 'later'):
            with self.subTest(failure=failure), ExitStack() as stack:
                memory, security = NativeMemory(), mock.Mock()
                api = staging._PrivateWindowsApi(kernel=Library(), ntdll=Library(), security=security)
                for name in ('open_directory', 'describe', 'create_relative', 'close',
                             'write', 'flush', 'read', 'rewind', 'rename_relative'):
                    stack.enter_context(mock.patch.object(staging._WindowsApi, name, side_effect=getattr(memory, name)))
                def admit(handle, *, require_protected):
                    if failure == 'directory' or failure == 'child' and not require_protected:
                        raise m.SecurityPolicyError('untrusted_allow')
                security.check_private.side_effect = admit
                def open_stage():
                    return staging._open_staging(directory=DIRECTORY, leaf='contract.partial',
                        pin=MediaPin(ISO_URL, len(BODY), hashlib.sha256(BODY).hexdigest()), device=DEVICE,
                        volume_serial=1234, storage_check=lambda count: None, api=api, clock=lambda: 0.)
                if failure != 'later':
                    with self.assertRaises(staging.StagingError): open_stage()
                else:
                    with open_stage() as stage:
                        security.check_private.side_effect = m.SecurityPolicyError('untrusted_allow')
                        with self.assertRaises(staging.StagingError): stage.write(BODY)
                        with self.assertRaises(staging.StagingError): stage.write(BODY)
                        with self.assertRaises(staging.StagingError): stage.commit('verified.iso')
                self.assertEqual(set(memory.items), set(memory.closed))
                self.assertEqual(len(memory.items), len(memory.closed))
                self.assertEqual(b'', memory.data)
                self.assertEqual({}, api._private_handles)


class AdditionalDescriptorBounds(unittest.TestCase):
    def test_reserved_control_sacl_and_nonzero_acl_padding_fail_closed(self):
        base = descriptor()
        cases = [descriptor(control=0xd004)]
        for offset, fmt, value in ((1, '<B', 1), (12, '<I', 20)):
            data = bytearray(base);struct.pack_into(fmt, data, offset, value);cases.append(bytes(data))
        acl = struct.unpack_from('<I', base, 16)[0]
        data = bytearray(base + b'bad!');struct.pack_into('<H', data, acl + 2, len(data) - acl)
        cases.append(bytes(data))
        for data in cases:
            with self.assertRaises(m.SecurityPolicyError):m.evaluate_private_descriptor(data, USER)

    def test_owner_group_alias_allowed_but_other_overlap_rejected(self):
        base = bytearray(descriptor());struct.pack_into('<I', base, 8, 20)
        m.evaluate_private_descriptor(bytes(base), USER)
        struct.pack_into('<I', base, 8, 24)
        with self.assertRaises(m.SecurityPolicyError):m.evaluate_private_descriptor(bytes(base), USER)

    def test_deny_only_acl_is_not_misrepresented_as_runtime_access_grant(self):
        # Privacy is separate from usability: actual opens/writes still enforce access.
        result = m.evaluate_private_descriptor(descriptor(aces=[(1, 0, FULL, OTHER)]), USER)
        self.assertEqual(1, result.ace_count)
        self.assertFalse(hasattr(result, 'access_granted'))


if __name__ == '__main__':
    unittest.main()
