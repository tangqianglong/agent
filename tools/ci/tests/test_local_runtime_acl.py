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
HYPERV_GROUP = 'S-1-5-83-0'
HYPERV_CAPABILITY = ('S-1-15-3-1024-2268835264-3721307629-241982045-'
                       '173645152-1490879176-104643441-2915960892-1612460704')
VM_SID = 'S-1-5-83-1-3345590328-1122529397-774293652-2693915592'
FULL = 0x1f01ff
GENERIC_ALL = 0x10000000

HYPERV_CONTRACTS = {
    'role-directory': (USER, True, [
        (0, 0x0b, GENERIC_ALL, CREATOR),
        (0, 0x03, FULL, SYSTEM),
        (0, 0x03, FULL, ADMIN),
        (0, 0x00, 0x0012008f, HYPERV_GROUP),
        (0, 0x0a, 0x80000006, HYPERV_GROUP),
        (0, 0x03, FULL, USER),
        (0, 0x0b, GENERIC_ALL, HYPERV_CAPABILITY),
        (0, 0x00, FULL, HYPERV_CAPABILITY),
    ]),
    'vm-root-directory': (ADMIN, False, [
        (0, 0x0b, GENERIC_ALL, CREATOR),
        (0, 0x0a, 0x80000006, HYPERV_GROUP),
        (0, 0x00, 0x0012008f, HYPERV_GROUP),
        (0, 0x0b, GENERIC_ALL, HYPERV_CAPABILITY),
        (0, 0x00, FULL, HYPERV_CAPABILITY),
        (0, 0x10, FULL, HYPERV_CAPABILITY),
        (0, 0x1b, GENERIC_ALL, HYPERV_CAPABILITY),
        (0, 0x10, FULL, ADMIN),
        (0, 0x1b, GENERIC_ALL, CREATOR),
        (0, 0x10, 0x0012008f, HYPERV_GROUP),
        (0, 0x1a, 0x80000006, HYPERV_GROUP),
        (0, 0x13, FULL, SYSTEM),
        (0, 0x1b, FULL, ADMIN),
        (0, 0x13, FULL, USER),
    ]),
    'vm-child-directory': (ADMIN, False, [
        (0, 0x10, FULL, HYPERV_CAPABILITY),
        (0, 0x1b, GENERIC_ALL, HYPERV_CAPABILITY),
        (0, 0x10, FULL, ADMIN),
        (0, 0x1b, GENERIC_ALL, CREATOR),
        (0, 0x10, 0x0012008f, HYPERV_GROUP),
        (0, 0x1a, 0x80000006, HYPERV_GROUP),
        (0, 0x13, FULL, SYSTEM),
        (0, 0x1b, FULL, ADMIN),
        (0, 0x13, FULL, USER),
    ]),
    'vm-config-file': (SYSTEM, False, [
        (0, 0x10, FULL, HYPERV_CAPABILITY),
        (0, 0x10, FULL, SYSTEM),
        (0, 0x10, FULL, ADMIN),
        (0, 0x10, FULL, USER),
    ]),
    'vm-active-state-file': (SYSTEM, False, [
        (0, 0x00, FULL, HYPERV_CAPABILITY),
        (0, 0x00, FULL, VM_SID),
        (0, 0x10, FULL, HYPERV_CAPABILITY),
        (0, 0x10, FULL, SYSTEM),
        (0, 0x10, FULL, ADMIN),
        (0, 0x10, FULL, USER),
    ]),
    'vhd-file': (ADMIN, False, [
        (0, 0x00, 0x0012019f, VM_SID),
        (0, 0x00, 0x0012019f, HYPERV_CAPABILITY),
        (0, 0x10, FULL, ADMIN),
        (0, 0x10, FULL, HYPERV_CAPABILITY),
        (0, 0x10, FULL, SYSTEM),
        (0, 0x10, FULL, USER),
    ]),
    'iso-retained-file': (USER, False, [
        (0, 0x00, 0x00120089, HYPERV_CAPABILITY),
        (0, 0x10, FULL, SYSTEM),
        (0, 0x10, FULL, ADMIN),
        (0, 0x10, FULL, USER),
    ]),
    'iso-file': (USER, False, [
        (0, 0x00, 0x00120089, VM_SID),
        (0, 0x00, 0x00120089, HYPERV_CAPABILITY),
        (0, 0x10, FULL, SYSTEM),
        (0, 0x10, FULL, ADMIN),
        (0, 0x10, FULL, USER),
    ]),
}
OWNER_ROLES = {USER: 'caller', SYSTEM: 'system', ADMIN: 'administrators'}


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

    def test_exact_runtime_file_requires_protected_caller_owned_three_grants(self):
        aces = [(0, 0, FULL, principal) for principal in (USER, SYSTEM, ADMIN)]
        for ordered in (aces, list(reversed(aces))):
            result = self.m.evaluate_exact_runtime_file_descriptor(descriptor(aces=ordered), USER)
            self.assertEqual('caller', result.owner_role)
            self.assertTrue(result.dacl_protected)
            self.assertEqual(3, result.ace_count)

    def test_exact_runtime_file_rejects_nonexact_owners_protection_and_grants(self):
        aces = [(0, 0, FULL, principal) for principal in (USER, SYSTEM, ADMIN)]
        cases = [descriptor(owner=SYSTEM, aces=aces), descriptor(owner=ADMIN, aces=aces),
                 descriptor(owner=OTHER, aces=aces), descriptor(control=0x8004, aces=aces),
                 descriptor(aces=aces, null_dacl=True), descriptor(aces=[]),
                 descriptor(aces=aces[:-1]), descriptor(aces=aces + [aces[0]]),
                 descriptor(aces=[aces[0], aces[0], aces[2]]),
                 descriptor(aces=aces + [(0, 0, 1, EVERYONE)]),
                 descriptor(aces=aces + [(1, 0, 1, OTHER)]),
                 descriptor(aces=aces + [(0, 0, FULL, VM_SID)])]
        for field, values in ((0, (1,)), (1, (3, 0x10, 8)), (2, (1, GENERIC_ALL)),
                              (3, (OTHER, SYSTEM, CREATOR))):
            for value in values:
                changed = list(aces[0]); changed[field] = value
                cases.append(descriptor(aces=[tuple(changed)] + aces[1:]))
        for data in cases:
            with self.subTest(data=data.hex()):
                with self.assertRaisesRegex(self.m.SecurityPolicyError, 'runtime_file_acl_not_exact'):
                    self.m.evaluate_exact_runtime_file_descriptor(data, USER)

    def test_exact_runtime_file_native_wrapper_uses_held_descriptor(self):
        api = object.__new__(self.m._WindowsSecurityApi)
        api.caller_sid = mock.Mock(return_value=USER)
        data = descriptor(aces=[(0, 0, FULL, principal) for principal in (USER, SYSTEM, ADMIN)])
        api.descriptor = mock.Mock(return_value=data)
        self.assertEqual('caller', api.check_exact_runtime_file(123).owner_role)
        api.descriptor.assert_called_once_with(123)
        api.caller_sid.assert_called_once_with()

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

    def hyperv_descriptor(self, contract, *, owner=None, protected=None, aces=None):
        expected_owner, expected_protected, expected_aces = HYPERV_CONTRACTS[contract]
        if owner is None:
            owner = expected_owner
        if protected is None:
            protected = expected_protected
        if aces is None:
            aces = expected_aces
        return descriptor(owner=owner, control=0x9004 if protected else 0x8004,
                          aces=aces)

    def test_each_hyperv_shape_accepts_only_its_observed_fixed_contract(self):
        for contract, (owner, protected, aces) in HYPERV_CONTRACTS.items():
            with self.subTest(contract=contract):
                result = self.m.evaluate_hyperv_runtime_descriptor(
                    self.hyperv_descriptor(contract), USER,
                    contract=contract, vm_sid=VM_SID)
                self.assertEqual(OWNER_ROLES[owner], result.owner_role)
                self.assertIs(protected, result.dacl_protected)
                self.assertEqual(len(aces), result.ace_count)
                self.assertNotIn(USER, repr(result))

    def test_each_hyperv_shape_rejects_owner_protection_and_ace_drift(self):
        for contract, (_, protected, expected) in HYPERV_CONTRACTS.items():
            changed_flags = list(expected)
            kind, flags, mask, principal = changed_flags[0]
            changed_flags[0] = (kind, flags ^ 1, mask, principal)
            changed_mask = list(expected)
            kind, flags, mask, principal = changed_mask[0]
            changed_mask[0] = (kind, flags, mask ^ 1, principal)
            changed_principal = list(expected)
            kind, flags, mask, _ = changed_principal[0]
            changed_principal[0] = (kind, flags, mask, OTHER)
            variants = (
                self.hyperv_descriptor(contract, owner=OTHER),
                self.hyperv_descriptor(contract, protected=not protected),
                self.hyperv_descriptor(contract, aces=expected[:-1]),
                self.hyperv_descriptor(contract, aces=expected + [expected[0]]),
                self.hyperv_descriptor(contract, aces=changed_flags),
                self.hyperv_descriptor(contract, aces=changed_mask),
                self.hyperv_descriptor(contract, aces=changed_principal),
            )
            for variant in variants:
                with self.subTest(contract=contract, variant=variants.index(variant)):
                    with self.assertRaisesRegex(
                            self.m.SecurityPolicyError,
                            '^hyperv_runtime_acl_not_exact$'):
                        self.m.evaluate_hyperv_runtime_descriptor(
                            variant, USER, contract=contract, vm_sid=VM_SID)

    def test_hyperv_file_contracts_bind_the_exact_vm_sid(self):
        other_vm = 'S-1-5-83-1-1-2-3-4'
        for contract in ('vm-active-state-file', 'vhd-file', 'iso-file'):
            owner, protected, expected = HYPERV_CONTRACTS[contract]
            wrong_aces = [
                (kind, flags, mask, other_vm if principal == VM_SID else principal)
                for kind, flags, mask, principal in expected
            ]
            with self.subTest(contract=contract):
                with self.assertRaisesRegex(
                        self.m.SecurityPolicyError,
                        '^hyperv_runtime_acl_not_exact$'):
                    self.m.evaluate_hyperv_runtime_descriptor(
                        self.hyperv_descriptor(
                            contract, owner=owner, protected=protected, aces=wrong_aces),
                        USER, contract=contract, vm_sid=VM_SID)

    def test_active_state_contract_requires_both_explicit_capability_and_exact_vm(self):
        owner, protected, expected = HYPERV_CONTRACTS['vm-active-state-file']
        explicit_capability = (0, 0x00, FULL, HYPERV_CAPABILITY)
        explicit_vm = (0, 0x00, FULL, VM_SID)
        for missing in (explicit_capability, explicit_vm):
            with self.subTest(missing=missing[3]):
                changed = list(expected)
                changed.remove(missing)
                with self.assertRaisesRegex(
                        self.m.SecurityPolicyError,
                        '^hyperv_runtime_acl_not_exact$'):
                    self.m.evaluate_hyperv_runtime_descriptor(
                        self.hyperv_descriptor(
                            'vm-active-state-file', owner=owner,
                            protected=protected, aces=changed),
                        USER, contract='vm-active-state-file', vm_sid=VM_SID)

    def test_active_state_contract_rejects_arbitrary_hyperv_principals(self):
        owner, protected, expected = HYPERV_CONTRACTS['vm-active-state-file']
        for principal in (HYPERV_GROUP, 'S-1-5-83-1-1-2-3-4',
                          'S-1-5-83-2-1-2-3-4'):
            changed = [
                (kind, flags, mask, principal if ace_sid == VM_SID else ace_sid)
                for kind, flags, mask, ace_sid in expected
            ]
            with self.subTest(principal=principal):
                with self.assertRaisesRegex(
                        self.m.SecurityPolicyError,
                        '^hyperv_runtime_acl_not_exact$'):
                    self.m.evaluate_hyperv_runtime_descriptor(
                        self.hyperv_descriptor(
                            'vm-active-state-file', owner=owner,
                            protected=protected, aces=changed),
                        USER, contract='vm-active-state-file', vm_sid=VM_SID)

    def test_active_state_acl_is_not_a_pre_start_config_acl(self):
        with self.assertRaisesRegex(
                self.m.SecurityPolicyError, '^hyperv_runtime_acl_not_exact$'):
            self.m.evaluate_hyperv_runtime_descriptor(
                self.hyperv_descriptor('vm-active-state-file'), USER,
                contract='vm-config-file', vm_sid=VM_SID)

    def test_hyperv_vm_identity_and_contract_names_are_canonical(self):
        self.assertEqual(
            VM_SID,
            self.m.hyperv_vm_sid_from_guid(
                'c769a838-7075-42e8-94c8-262ec8e391a0'))
        for value in (None, '', 'C769A838-7075-42E8-94C8-262EC8E391A0',
                      '{c769a838-7075-42e8-94c8-262ec8e391a0}',
                      'c769a838-7075-42e8-94c8-262ec8e391a'):
            with self.subTest(value=value):
                with self.assertRaisesRegex(
                        self.m.SecurityPolicyError, '^hyperv_vm_id_format$'):
                    self.m.hyperv_vm_sid_from_guid(value)
        with self.assertRaisesRegex(
                self.m.SecurityPolicyError, '^hyperv_vm_sid_format$'):
            self.m.evaluate_hyperv_runtime_descriptor(
                self.hyperv_descriptor('role-directory'), USER,
                contract='role-directory', vm_sid=HYPERV_GROUP)
        with self.assertRaisesRegex(
                self.m.SecurityPolicyError, '^hyperv_runtime_contract_invalid$'):
            self.m.evaluate_hyperv_runtime_descriptor(
                self.hyperv_descriptor('role-directory'), USER,
                contract='unknown', vm_sid=VM_SID)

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
