"""Private staging ACL contracts: synthetic descriptors only, no live ACL edits."""
import importlib
import struct
import unittest
from unittest import mock

USER = 'S-1-5-21-1-2-3-1000'
OTHER = 'S-1-5-21-1-2-3-1001'
SYSTEM = 'S-1-5-18'
ADMIN = 'S-1-5-32-544'
EVERYONE = 'S-1-1-0'
CREATOR = 'S-1-3-0'
FULL = 0x1f01ff


def sid(value):
    parts = [int(x) for x in value.split('-')[1:]]
    return bytes([parts[0], len(parts) - 2]) + parts[1].to_bytes(6, 'big') + b''.join(
        struct.pack('<I', x) for x in parts[2:])


def descriptor(*, owner=USER, aces=None, control=0x9004, null_dacl=False, revision=1):
    if aces is None:
        aces = [(0, 3, FULL, USER), (0, 3, FULL, SYSTEM), (0, 3, FULL, ADMIN)]
    body = bytearray()
    for kind, flags, mask, principal in aces:
        principal = sid(principal)
        body += struct.pack('<BBHI', kind, flags, 8 + len(principal), mask) + principal
    acl = struct.pack('<BBHHH', 2, 0, 8 + len(body), len(aces), 0) + body
    owner = sid(owner)
    return struct.pack('<BBHIIII', revision, 0, control, 20, 0, 0,
                       0 if null_dacl else 20 + len(owner)) + owner + acl


class LocalRuntimeAclTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.m = importlib.import_module('tools.ci.local_runtime_acl')

    def evaluate(self, data=None, *, directory=True, caller=USER):
        return self.m.evaluate_private_descriptor(descriptor() if data is None else data,
                                                   caller, require_protected=directory)

    def evaluate_exact(self, data=None, *, caller=USER):
        return self.m.evaluate_exact_runtime_directory_descriptor(
            descriptor() if data is None else data, caller)

    def test_protected_private_directory_accepts_only_trusted_principals(self):
        result = self.evaluate()
        self.assertEqual('caller', result.owner_role)
        self.assertTrue(result.dacl_protected)
        self.assertEqual(3, result.ace_count)
        self.assertNotIn(USER, repr(result))

    def test_exact_runtime_directory_matches_the_initializer_contract(self):
        for data in (descriptor(), descriptor(aces=[
                (0, 3, FULL, ADMIN), (0, 3, FULL, USER), (0, 3, FULL, SYSTEM)])):
            with self.subTest(data=data):
                result = self.evaluate_exact(data)
                self.assertEqual('caller', result.owner_role)
                self.assertTrue(result.dacl_protected)
                self.assertEqual(3, result.ace_count)

    def test_exact_runtime_directory_rejects_any_nonidentical_acl_with_one_code(self):
        variants = (
            descriptor(owner=SYSTEM),
            descriptor(owner=ADMIN),
            descriptor(owner=OTHER),
            descriptor(control=0x8004),
            descriptor(aces=[(0, 3, FULL, USER), (0, 3, FULL, SYSTEM)]),
            descriptor(aces=[(0, 3, FULL, USER), (0, 3, FULL, SYSTEM),
                             (0, 3, FULL, ADMIN), (0, 3, FULL, ADMIN)]),
            descriptor(aces=[(0, 0, FULL, USER), (0, 3, FULL, SYSTEM),
                             (0, 3, FULL, ADMIN)]),
            descriptor(aces=[(0, 3, 1, USER), (0, 3, FULL, SYSTEM),
                             (0, 3, FULL, ADMIN)]),
            descriptor(aces=[(1, 3, FULL, USER), (0, 3, FULL, SYSTEM),
                             (0, 3, FULL, ADMIN)]),
        )
        for data in variants:
            with self.subTest(data=data):
                with self.assertRaisesRegex(self.m.SecurityPolicyError,
                                            'runtime_directory_acl_not_exact'):
                    self.evaluate_exact(data)
    def test_system_and_admin_owners_are_the_only_other_trusted_owners(self):
        for owner, role in ((SYSTEM, 'system'), (ADMIN, 'administrators')):
            self.assertEqual(role, self.evaluate(descriptor(owner=owner)).owner_role)
        with self.assertRaises(self.m.SecurityPolicyError):
            self.evaluate(descriptor(owner=OTHER))

    def test_missing_null_and_empty_dacls_are_not_admitted(self):
        for data in (descriptor(control=0x9000), descriptor(null_dacl=True), descriptor(aces=[])):
            with self.subTest(data=data):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.evaluate(data)

    def test_private_directory_must_not_inherit_mutable_parent_permissions(self):
        with self.assertRaisesRegex(self.m.SecurityPolicyError, 'not_protected'):
            self.evaluate(descriptor(control=0x8004))
        # Created files may inherit from the already-protected private parent.
        result = self.evaluate(descriptor(control=0x8404), directory=False)
        self.assertFalse(result.dacl_protected)

    def test_read_only_allow_to_everyone_or_other_user_still_breaks_privacy(self):
        for principal in (EVERYONE, OTHER, 'S-1-5-11', 'S-1-5-32-545'):
            with self.subTest(principal=principal):
                with self.assertRaisesRegex(self.m.SecurityPolicyError, 'untrusted_allow'):
                    self.evaluate(descriptor(aces=[(0, 0, 1, principal)]))

    def test_deny_before_untrusted_allow_is_not_used_to_justify_net_permissions(self):
        with self.assertRaisesRegex(self.m.SecurityPolicyError, 'untrusted_allow'):
            self.evaluate(descriptor(aces=[(1, 0, FULL, EVERYONE), (0, 0, FULL, EVERYONE),
                                           (0, 0, FULL, USER)]))

    def test_inherit_only_untrusted_allow_is_checked_before_any_child_creation(self):
        with self.assertRaisesRegex(self.m.SecurityPolicyError, 'untrusted_allow'):
            self.evaluate(descriptor(aces=[(0, 0, FULL, USER), (0, 11, FULL, EVERYONE)]))

    def test_creator_owner_is_only_accepted_as_an_inheritable_directory_template(self):
        self.evaluate(descriptor(aces=[(0, 0, FULL, USER), (0, 11, FULL, CREATOR)]))
        for flags, directory in ((0, True), (8, True), (11, False)):
            with self.subTest(flags=flags, directory=directory):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.evaluate(descriptor(aces=[(0, 0, FULL, USER), (0, flags, FULL, CREATOR)]),
                                  directory=directory)

    def test_file_inheritance_cannot_leave_an_untrusted_effective_allow(self):
        self.evaluate(descriptor(control=0x8404, aces=[(0, 16, FULL, USER)]), directory=False)
        with self.assertRaises(self.m.SecurityPolicyError):
            self.evaluate(descriptor(control=0x8404, aces=[(0, 16, FULL, OTHER)]), directory=False)

    def test_callback_object_audit_or_unknown_ace_is_not_interpreted_as_safe(self):
        for kind in (2, 5, 6, 9, 10, 17, 255):
            with self.subTest(kind=kind):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.evaluate(descriptor(aces=[(kind, 0, FULL, USER)]))

    def test_unsupported_flags_and_access_bits_are_not_ignored(self):
        for flags, mask in ((32, FULL), (64, FULL), (128, FULL), (0, 0x02000000), (0, 0x200)):
            with self.subTest(flags=flags, mask=mask):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.evaluate(descriptor(aces=[(0, flags, mask, USER)]))

    def test_trusted_generic_permissions_are_supported_but_not_unknown_effective_templates(self):
        self.evaluate(descriptor(aces=[(0, 3, 0x10000000, USER)]))
        with self.assertRaises(self.m.SecurityPolicyError):
            self.evaluate(descriptor(aces=[(0, 3, 0x10000000, 'S-1-3-4')]))

    def test_descriptor_revision_absolute_format_and_types_are_rejected(self):
        for data in (None, '', bytearray(descriptor()), b'', descriptor(revision=2),
                     descriptor(control=0x1004), descriptor()[:19], b'x' * 65537):
            with self.subTest(kind=type(data).__name__):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.m.evaluate_private_descriptor(data, USER, require_protected=True)

    def test_owner_offsets_are_bounded_aligned_and_cannot_alias_the_dacl(self):
        for offset in (0, 4, 21, 0xffffffff, 48):
            data = bytearray(descriptor());struct.pack_into('<I', data, 4, offset)
            with self.subTest(offset=offset):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.evaluate(bytes(data))

    def test_dacl_offsets_sizes_and_ace_counts_are_bounded(self):
        base = descriptor();acl = struct.unpack_from('<I', base, 16)[0]
        for offset, fmt, value in ((16, '<I', 21), (16, '<I', len(base)),
                                    (acl + 2, '<H', 7), (acl + 2, '<H', 65535),
                                    (acl + 4, '<H', 129), (acl + 4, '<H', 30)):
            data = bytearray(base);struct.pack_into(fmt, data, offset, value)
            with self.subTest(offset=offset, value=value):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.evaluate(bytes(data))

    def test_ace_lengths_sid_revision_and_sid_subauthority_count_are_bounded(self):
        base = descriptor();ace = struct.unpack_from('<I', base, 16)[0] + 8
        for offset, fmt, value in ((ace + 2, '<H', 0), (ace + 2, '<H', 7),
                                    (ace + 2, '<H', 65532), (ace + 2, '<H', 35),
                                    (ace + 8, '<B', 2), (ace + 9, '<B', 16),
                                    (ace + 9, '<B', 15)):
            data = bytearray(base);struct.pack_into(fmt, data, offset, value)
            with self.subTest(offset=offset, value=value):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.evaluate(bytes(data))

    def test_caller_sid_must_be_canonical_not_an_alias_or_injected_group(self):
        for caller in ('', 'BA', 'SY', 'S-01-5-18', 'S-1-5', 'S-1-5-4294967296', None):
            with self.subTest(caller=caller):
                with self.assertRaises(self.m.SecurityPolicyError):
                    self.evaluate(caller=caller)

    def test_public_staging_factory_uses_private_api_not_unchecked_file_api(self):
        from tools.ci import local_runtime_staging as staging
        fake = mock.Mock()
        with mock.patch.object(staging, '_PrivateWindowsApi', return_value=fake) as private:
            with mock.patch.object(staging, '_open_staging', return_value='sentinel') as core:
                result = staging.open_media_staging(directory=r'F:\approved\media', leaf='image.partial',
                                                     device=r'\Device\HarddiskVolume7', volume_serial=1,
                                                     storage_check=lambda count: None)
        self.assertEqual('sentinel', result)
        private.assert_called_once_with()
        self.assertIs(fake, core.call_args.kwargs['api'])


if __name__ == '__main__':
    unittest.main()
