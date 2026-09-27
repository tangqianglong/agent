"""Frozen lifecycle-storage guard tests; memory only, no host or Hyper-V access."""
import contextlib
import ctypes as C
import io
import json
import unittest
from unittest import mock

from tools.ci import local_runtime_budget as m
from tools.ci import local_runtime_staging as staging
from tools.ci.tests.test_local_runtime_staging_native import Library

ROOT = r"F:\kakou-agent-runtime"
DEVICE = r"\Device\HarddiskVolume9"
GIB = 1024**3
ISO = "ubuntu-24.04.5-live-server-amd64.iso"
VM_ID = "c769a838-7075-42e8-94c8-262ec8e391a0"
VM_SID = "S-1-5-83-1-3345590328-1122529397-774293652-2693915592"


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


class Memory:
    def __init__(self):
        self.nodes = {}
        self.next_id = 1
        self.handles = []
        self.closed = []
        self.calls = []
        self.entry_hook = None
        self.add(ROOT, True, allocated=4096)
        for role in m.ROLES:
            self.add(ROOT + "\\" + role, True, allocated=4096)
        self.add(ROOT + "\\media\\" + ISO, False,
                 size=m.ISO_BYTES, allocated=m.ISO_BYTES)

    def add(self, path, directory, *, size=0, allocated=0, attributes=None, file_id=None):
        if attributes is None:
            attributes = 0x10 if directory else 0x80
        if file_id is None:
            file_id = self.next_id; self.next_id += 1
        self.nodes[path] = dict(path=path, directory=directory, size=size,
                                allocated=allocated, attributes=attributes,
                                file_id=file_id, links=1, usage=max(size, allocated))
        return self.nodes[path]

    def open_directory(self, path, *, lock_writes):
        self.calls.append(("open_directory", path, lock_writes))
        node = self.nodes[path]
        if not node["directory"]: raise RuntimeError("not directory")
        self.handles.append(path); return path

    def open_child(self, parent, leaf, *, directory, lock_writes):
        self.calls.append(("open_child", parent, leaf, directory, lock_writes))
        path = parent + "\\" + leaf
        node = self.nodes[path]
        if node["directory"] != directory: raise RuntimeError("type changed")
        self.handles.append(path); return path

    def describe(self, handle):
        self.calls.append(("describe", handle))
        node = self.nodes[handle]
        return dict(path=DEVICE + handle[2:], attributes=node["attributes"],
                    volume=1234, file_id=node["file_id"], size=node["size"],
                    links=node["links"])

    def entries(self, handle, check_time):
        self.calls.append(("entries", handle)); check_time()
        prefix = handle + "\\"
        rows = []
        for path, node in self.nodes.items():
            if path.startswith(prefix) and "\\" not in path[len(prefix):]:
                rows.append(dict(name=path[len(prefix):], attributes=node["attributes"],
                                 file_id=node["file_id"], size=node["size"],
                                 allocated=node["allocated"]))
        rows.sort(key=lambda row: row["name"].casefold())
        if self.entry_hook is not None:
            self.entry_hook(handle, rows)
        return rows

    def usage(self, handle, *, directory):
        self.calls.append(("usage", handle, directory))
        node = self.nodes[handle]
        if node["directory"] != directory: raise RuntimeError("usage type changed")
        return node["usage"]

    def close(self, handle):
        self.calls.append(("close", handle)); self.closed.append(handle)


def add_created_vm(api):
    api.add(ROOT + r"\disks\agent.vhdx", False, size=8 * 1024**2, allocated=8 * 1024**2)
    api.add(ROOT + r"\vm\Virtual Machines", True, allocated=4096)
    api.add(ROOT + r"\vm\Virtual Machines\0f7f19af-6504-4f75-89ab-a376bab211ef.vmcx",
            False, size=2 * 1024**2, allocated=2 * 1024**2)


class NativeRuntimeApiTests(unittest.TestCase):
    def setUp(self):
        self.kernel, self.nt = Library(), Library()
        self.security, self.inventory = mock.Mock(), mock.Mock()
        self.api = m._RuntimeWindowsApi(phase="pre-create", kernel=self.kernel,
                                        ntdll=self.nt, security=self.security,
                                        inventory=self.inventory)

    def _opened(self, value=789):
        def opened(handle, access, attrs, iosb, *args):
            C.cast(handle, C.POINTER(m.HANDLE)).contents.value = value
            state = C.cast(iosb, C.POINTER(staging._IoStatus)).contents
            state.Status, state.Information = 0, 1
            return 0
        self.nt.NtCreateFile.action = opened

    def test_top_level_directories_always_read_acl_and_phase_controls_sharing(self):
        for lock_writes, share in ((True, 1), (False, 7)):
            with self.subTest(lock_writes=lock_writes):
                self.setUp(); self.kernel.CreateFileW.result = 123
                self.assertEqual(123, self.api.open_directory(ROOT, lock_writes=lock_writes))
                self.assertEqual((ROOT, 0x200A1, share, None, 3, 0x02200000, None),
                                 self.kernel.CreateFileW.calls[-1])
                self.security.check_exact_runtime_directory.assert_called_once_with(123)
                self.assertIs(self.api._private_handles[123], True)

    def test_relative_child_uses_minimum_access_no_reparse_and_private_acl(self):
        for directory, lock_writes, access, share, options in (
                (False, True, 0x120080, 1, 0x00200060),
                (True, False, 0x120081, 7, 0x00200021)):
            with self.subTest(directory=directory, lock_writes=lock_writes):
                self.setUp(); self.api._private_handles[456] = True
                self.api._runtime_paths[456] = ROOT + r"\disks"
                self._opened()
                self.assertEqual(789, self.api.open_child(
                    456, "child" if directory else "agent.vhdx",
                    directory=directory, lock_writes=lock_writes))
                call = self.nt.NtCreateFile.calls[-1]
                self.assertEqual(access, call[1])
                self.assertEqual(share, call[6])
                self.assertEqual(1, call[7])
                self.assertEqual(options, call[8])
                self.security.check_private.assert_called_once_with(789, require_protected=False)
                self.assertIs(self.api._private_handles[789], directory)

    def test_nonprivate_parent_and_acl_failure_never_fall_back(self):
        with self.assertRaisesRegex(m.RuntimeBudgetError, "private runtime parent"):
            self.api.open_child(456, "agent.vhdx", directory=False, lock_writes=True)
        self.assertEqual([], self.nt.NtCreateFile.calls)
        self.api._private_handles[456] = True
        self.api._runtime_paths[456] = ROOT + r"\disks"
        self._opened()
        self.security.check_private.side_effect = RuntimeError("acl-denied")
        with self.assertRaisesRegex(RuntimeError, "acl-denied"):
            self.api.open_child(456, "agent.vhdx", directory=False, lock_writes=True)
        self.assertEqual([(789,)], self.kernel.CloseHandle.calls)

    def test_started_phase_binds_known_hyperv_objects_to_the_one_vm_sid(self):
        api = m._RuntimeWindowsApi(phase="pre-start", vm_id=VM_ID,
                                  kernel=self.kernel, ntdll=self.nt,
                                  security=self.security, inventory=self.inventory)
        self.kernel.CreateFileW.result = 456
        self.assertEqual(456, api.open_directory(ROOT + r"\disks", lock_writes=True))
        self.security.check_hyperv_runtime.assert_called_once_with(
            456, contract="role-directory", vm_sid=VM_SID)
        api._runtime_paths[456] = ROOT + r"\disks"
        self._opened()
        self.assertEqual(789, api.open_child(
            456, "agent.vhdx", directory=False, lock_writes=True))
        self.security.check_hyperv_runtime.assert_called_with(
            789, contract="vhd-file", vm_sid=VM_SID)

    def test_phase_and_vm_identity_pairing_is_fail_closed(self):
        for phase, vm_id in (("pre-create", VM_ID), ("pre-start", None),
                             ("post-start", "C769A838-7075-42E8-94C8-262EC8E391A0")):
            with self.subTest(phase=phase, vm_id=vm_id):
                with self.assertRaises(m.RuntimeBudgetError):
                    m._RuntimeWindowsApi(phase=phase, vm_id=vm_id, kernel=self.kernel,
                                         ntdll=self.nt, security=self.security,
                                         inventory=self.inventory)

    def test_started_acl_mapping_covers_only_the_fixed_observed_vm_shape(self):
        config = ROOT + r"\vm\CodingAgentLocal\Virtual Machines"
        cases = (
            (ROOT, True, "exact-directory"),
            (ROOT + r"\state", True, "exact-directory"),
            (ROOT + r"\media", True, "exact-directory"),
            (ROOT + r"\disks", True, "role-directory"),
            (ROOT + r"\vm", True, "role-directory"),
            (ROOT + r"\vm\CodingAgentLocal", True, "vm-root-directory"),
            (config, True, "vm-child-directory"),
            (config + "\\" + VM_ID.upper(), True, "vm-child-directory"),
            (ROOT + r"\vm\Virtual Machines", True, "vm-child-directory"),
            (ROOT + r"\vm\Virtual Machines" + "\\" + VM_ID.upper(),
             True, "vm-child-directory"),
            (config + "\\" + VM_ID.upper() + ".vmcx", False, "vm-config-file"),
            (config + "\\" + VM_ID.upper() + ".vmgs", False, "vm-config-file"),
            (config + "\\" + VM_ID.upper() + ".VMRS", False, "vm-config-file"),
            (ROOT + r"\disks\agent.vhdx", False, "vhd-file"),
            (ROOT + "\\media\\" + ISO, False, "iso-file"),
        )
        for path, directory, expected in cases:
            with self.subTest(path=path, directory=directory):
                self.assertEqual(
                    expected,
                    m._runtime_acl_contract(
                        path, directory=directory, phase="pre-start", vm_id=VM_ID))

        rejected = (
            (ROOT + r"\vm\Other", True),
            (config + r"\00000000-0000-0000-0000-000000000000.vmcx", False),
            (config + "\\" + VM_ID + ".xml", False),
            (ROOT + r"\disks\other.vhdx", False),
            (ROOT + r"\media\other.iso", False),
            (ROOT + r"-other\disks", True),
        )
        for path, directory in rejected:
            with self.subTest(rejected=path):
                with self.assertRaises(m.RuntimeBudgetError):
                    m._runtime_acl_contract(
                        path, directory=directory, phase="pre-start", vm_id=VM_ID)

    def test_post_start_maps_only_active_state_files_to_the_active_acl(self):
        config = ROOT + "\\vm\\CodingAgentLocal\\Virtual Machines\\" + VM_ID.upper()
        cases = (
            (config + ".vmcx", "vm-config-file"),
            (config + ".vmgs", "vm-active-state-file"),
            (config + ".VMRS", "vm-active-state-file"),
        )
        for path, expected in cases:
            with self.subTest(path=path):
                self.assertEqual(
                    expected,
                    m._runtime_acl_contract(
                        path, directory=False, phase="post-start", vm_id=VM_ID))

    def test_post_start_api_passes_active_state_contract_and_exact_vm_sid(self):
        api = m._RuntimeWindowsApi(phase="post-start", vm_id=VM_ID,
                                  kernel=self.kernel, ntdll=self.nt,
                                  security=self.security, inventory=self.inventory)
        config = ROOT + "\\vm\\CodingAgentLocal\\Virtual Machines\\" + VM_ID
        for suffix, expected in ((".vmcx", "vm-config-file"),
                                 (".vmgs", "vm-active-state-file"),
                                 (".VMRS", "vm-active-state-file")):
            with self.subTest(suffix=suffix):
                self.security.reset_mock()
                api._check_runtime_acl(789, config + suffix, directory=False)
                self.security.check_hyperv_runtime.assert_called_once_with(
                    789, contract=expected, vm_sid=VM_SID)

    def test_pre_create_acl_mapping_preserves_exact_roles_and_private_children(self):
        for role in ("", "state", "media", "disks", "vm"):
            path = ROOT if not role else ROOT + "\\" + role
            with self.subTest(role=role):
                self.assertEqual(
                    "exact-directory",
                    m._runtime_acl_contract(
                        path, directory=True, phase="pre-create", vm_id=None))
        for path, directory in (
                (ROOT + r"\disks\agent.vhdx", False),
                (ROOT + r"\vm\child", True)):
            with self.subTest(path=path):
                self.assertEqual(
                    "private-file",
                    m._runtime_acl_contract(
                        path, directory=directory, phase="pre-create", vm_id=None))

    def test_inventory_requires_admitted_handle_and_exact_type(self):
        self.api._private_handles.update({123: True, 789: False})
        self.inventory.entries.return_value = []
        self.inventory.usage.side_effect = (10, 20)
        self.assertEqual([], self.api.entries(123, lambda: None))
        self.assertEqual(10, self.api.usage(123, directory=True))
        self.assertEqual(20, self.api.usage(789, directory=False))
        for handle, directory in ((999, True), (123, False), (789, True)):
            with self.subTest(handle=handle, directory=directory):
                with self.assertRaises(m.RuntimeBudgetError):
                    self.api.usage(handle, directory=directory)


class RuntimeBudgetTests(unittest.TestCase):
    def setUp(self):
        self.api, self.volume = Memory(), Volume()

    def inspect(self, phase="pre-create", clock=lambda: 0):
        return m._inspect_runtime_budget(self.api, self.volume, phase=phase, clock=clock)

    def test_pre_create_passes_with_fixed_projection_and_exact_receipt(self):
        receipt = self.inspect()
        self.assertEqual("coding-agent-runtime-budget/v1", receipt["schema"])
        self.assertEqual("passed", receipt["status"])
        self.assertEqual("pre-create", receipt["phase"])
        self.assertEqual(m.DISK_COMMITMENT_BYTES, receipt["roles"]["disks"]["projectedBytes"])
        self.assertEqual(m.VM_COMMITMENT_BYTES, receipt["roles"]["vm"]["projectedBytes"])
        self.assertLess(receipt["projectedAggregateBytes"], m.RUNTIME_STOP_BYTES)
        self.assertEqual(set(self.api.handles), set(self.api.closed))

    def test_pre_start_and_post_start_admit_only_created_shape(self):
        for phase in ("pre-start", "post-start"):
            with self.subTest(phase=phase):
                self.setUp(); add_created_vm(self.api)
                receipt = self.inspect(phase)
                self.assertEqual(phase, receipt["phase"])
                lock_values = {call[-1] for call in self.api.calls if call[0] in ("open_directory", "open_child")}
                self.assertEqual({phase != "post-start"}, lock_values)

    def test_directory_entry_size_is_not_compared_with_held_ntfs_directory_size(self):
        add_created_vm(self.api)
        config = ROOT + r"\vm\Virtual Machines"
        self.api.nodes[config]["size"] = 4096
        def report_ntfs_enumeration_size(path, rows):
            if path == ROOT + r"\vm":
                for row in rows:
                    if row["name"] == "Virtual Machines":
                        row["size"] = 0
        self.api.entry_hook = report_ntfs_enumeration_size
        receipt = self.inspect("pre-start")
        self.assertEqual("passed", receipt["status"])

    def test_unknown_or_missing_fixed_member_is_rejected(self):
        self.api.add(ROOT + r"\media\other.iso", False, size=1, allocated=1)
        with self.assertRaises(m.RuntimeBudgetError): self.inspect()
        self.assertEqual(set(self.api.handles), set(self.api.closed))

    def test_pre_create_rejects_existing_vm_artifacts(self):
        add_created_vm(self.api)
        with self.assertRaisesRegex(m.RuntimeBudgetError, "pre-create namespace"):
            self.inspect()

    def test_started_phase_requires_exact_disk_leaf_and_nonempty_vm_role(self):
        with self.assertRaisesRegex(m.RuntimeBudgetError, "created runtime namespace"):
            self.inspect("pre-start")
        self.setUp(); add_created_vm(self.api)
        self.api.add(ROOT + r"\disks\other.vhdx", False, size=1, allocated=1)
        with self.assertRaisesRegex(m.RuntimeBudgetError, "created runtime namespace"):
            self.inspect("post-start")

    def test_role_limit_uses_larger_of_logical_and_allocation(self):
        add_created_vm(self.api)
        node = self.api.nodes[ROOT + r"\disks\agent.vhdx"]
        node["allocated"] = m.ROLE_LIMITS["disks"]
        node["usage"] = node["allocated"]
        with self.assertRaisesRegex(m.RuntimeBudgetError, "role stop threshold"):
            self.inspect("pre-start")

    def test_aggregate_stop_threshold_is_strict(self):
        add_created_vm(self.api)
        node = self.api.nodes[ROOT]
        node["usage"] = 5 * GIB
        with self.assertRaisesRegex(m.RuntimeBudgetError, "aggregate runtime stop threshold"):
            self.inspect("pre-start")

    def test_caller_available_space_reserves_unconsumed_runtime_and_host(self):
        self.volume.available = m.RUNTIME_BUDGET_BYTES + m.HOST_RESERVE_BYTES - m.ISO_BYTES - 100_000
        with self.assertRaisesRegex(m.RuntimeBudgetError, "host reserve"):
            self.inspect()

    def test_reparse_hardlink_and_stream_failures_are_closed(self):
        for mutation in ("reparse", "hardlink", "stream"):
            with self.subTest(mutation=mutation):
                self.setUp()
                node = self.api.nodes[ROOT + "\\media\\" + ISO]
                if mutation == "reparse": node["attributes"] |= 0x400
                elif mutation == "hardlink": node["links"] = 2
                else: node["usage"] = -1
                with self.assertRaises(Exception): self.inspect()
                self.assertEqual(set(self.api.handles), set(self.api.closed))

    def test_duplicate_identity_and_case_colliding_names_are_rejected(self):
        add_created_vm(self.api)
        disk = self.api.nodes[ROOT + r"\disks\agent.vhdx"]
        config = self.api.nodes[ROOT + r"\vm\Virtual Machines\0f7f19af-6504-4f75-89ab-a376bab211ef.vmcx"]
        config["file_id"] = disk["file_id"]
        with self.assertRaisesRegex(m.RuntimeBudgetError, "duplicate runtime identity"):
            self.inspect("pre-start")

    def test_namespace_change_between_samples_is_rejected(self):
        calls = {ROOT + r"\media": 0}
        def mutate(path, rows):
            if path in calls:
                calls[path] += 1
                if calls[path] == 2: rows.clear()
        self.api.entry_hook = mutate
        with self.assertRaisesRegex(m.RuntimeBudgetError, "runtime namespace changed"):
            self.inspect()

    def test_scan_deadline_and_entry_bound_are_fail_closed(self):
        ticks = iter((0, 0, m.MAX_SCAN_SECONDS))
        with self.assertRaisesRegex(m.RuntimeBudgetError, "deadline"):
            self.inspect(clock=lambda: next(ticks, m.MAX_SCAN_SECONDS))
        self.setUp()
        for index in range(m.MAX_ENTRIES + 1):
            self.api.add(ROOT + "\\vm\\d" + str(index), True)
        with self.assertRaises(m.RuntimeBudgetError): self.inspect()

    def test_invalid_phase_fails_before_native_observation(self):
        with self.assertRaisesRegex(m.RuntimeBudgetError, "phase"):
            self.inspect("wrong")
        self.assertEqual([], self.api.calls)
        self.assertEqual([], self.volume.calls)

    def test_cli_is_fixed_scope_and_redacts_provider_failure(self):
        for argv, expected in (([], 2), (["--phase", "wrong"], 2),
                               (["--phase", "pre-start"], 2),
                               (["--phase", "pre-create", "--vm-id", VM_ID], 2)):
            with self.subTest(argv=argv):
                output = io.StringIO()
                with contextlib.redirect_stdout(output):
                    self.assertEqual(expected, m.main(argv))
                payload = json.loads(output.getvalue())
                self.assertEqual("fixed-runtime-budget-mode-required", payload["error"])
        output = io.StringIO()
        with mock.patch.object(m, "validate_runtime_budget", side_effect=RuntimeError("private path")) as validate:
            with contextlib.redirect_stdout(output):
                self.assertEqual(1, m.main(["--phase", "pre-start", "--vm-id", VM_ID]))
        validate.assert_called_once_with("pre-start", VM_ID)
        payload = json.loads(output.getvalue())
        self.assertEqual("runtime-budget-validation-failed", payload["error"])
        self.assertNotIn("private", output.getvalue())



class BootstrapSecretBudgetTests(unittest.TestCase):
    """Existing bootstrap metadata is opt-in, bounded and never read as content."""
    DIR = ROOT + r"\secrets"
    FILE = DIR + r"\local-guest-bootstrap-v1.dpapi.json"

    def setUp(self):
        self.api, self.volume = Memory(), Volume()
        add_created_vm(self.api)
        self.api.add(self.DIR, True, allocated=4096)
        self.api.add(self.FILE, False, size=626, allocated=4096)

    def inspect(self, **kwargs):
        try:
            return m._inspect_runtime_budget(
                self.api, self.volume, phase="post-start", clock=lambda: 0,
                include_bootstrap_secret=True, **kwargs)
        finally:
            self.assertCountEqual(self.api.handles, self.api.closed)

    def test_existing_secret_is_fully_charged_without_reading_content(self):
        result = self.inspect()
        self.assertEqual("passed", result["status"])
        self.assertEqual(8192, result["bootstrapSecret"]["observedBytes"])
        self.assertEqual(65536, result["bootstrapSecret"]["stopAtBytes"])
        self.assertIs(False, result["bootstrapSecret"]["contentRead"])
        self.assertEqual(4096, result["bootstrapSecret"]["maximumLogicalBytes"])
        self.assertEqual(12288 + sum(v["observedBytes"] for v in result["roles"].values()),
                         result["aggregateBytes"])
        self.assertEqual(12288 + sum(v["projectedBytes"] for v in result["roles"].values()),
                         result["projectedAggregateBytes"])
        self.assertEqual(m.RUNTIME_BUDGET_BYTES - result["aggregateBytes"]
                         + m.HOST_RESERVE_BYTES, result["requiredAvailableBytes"])
        self.assertEqual(set(m.ROLES), set(result["roles"]))
        self.assertTrue(all(c[0] in {"open_directory", "open_child", "describe", "entries",
                                     "usage", "close"} for c in self.api.calls))

    def test_default_mode_still_rejects_extra_secret_directory(self):
        for phase in m.PHASES:
            with self.subTest(phase=phase):
                self.setUp()
                with self.assertRaisesRegex(m.RuntimeBudgetError, "root namespace"):
                    m._inspect_runtime_budget(self.api, self.volume, phase=phase, clock=lambda: 0)
                self.assertCountEqual(self.api.handles, self.api.closed)

    def test_opt_in_rejects_other_phases_and_nonboolean_before_io(self):
        for phase, enabled in (("pre-create", True), ("pre-start", True),
                               ("post-start", 1), ("post-start", "yes"),
                               ("post-start", None)):
            with self.subTest(phase=phase, enabled=enabled):
                self.setUp()
                with self.assertRaises(m.RuntimeBudgetError):
                    m._inspect_runtime_budget(self.api, self.volume, phase=phase,
                                              include_bootstrap_secret=enabled)
                self.assertEqual([], self.api.calls)
                self.assertEqual([], self.volume.calls)

    def test_exact_secret_root_and_leaf_required(self):
        for mutation in ("no-directory", "no-file", "extra-root", "extra-file",
                         "nested", "wrong-case", "directory-as-file"):
            with self.subTest(mutation=mutation):
                self.setUp()
                if mutation == "no-directory": del self.api.nodes[self.DIR]
                elif mutation == "no-file": del self.api.nodes[self.FILE]
                elif mutation == "extra-root": self.api.add(ROOT + r"\other", True)
                elif mutation == "extra-file": self.api.add(self.DIR + r"\other", False)
                elif mutation == "nested": self.api.add(self.DIR + r"\nested", True)
                elif mutation == "wrong-case":
                    del self.api.nodes[self.FILE]
                    self.api.add(self.DIR + r"\LOCAL-GUEST-BOOTSTRAP-V1.DPAPI.JSON", False, size=626)
                else: self.api.add(self.FILE, True)
                with self.assertRaises(m.RuntimeBudgetError): self.inspect()

    def test_secret_logical_and_allocation_bounds(self):
        for size, file_charge, dir_charge, passes in (
                (1, 4096, 4096, True), (4096, 4096, 4096, True),
                (0, 4096, 4096, False), (4097, 8192, 4096, False),
                (626, 65536, 4096, False), (626, 61440, 4096, False),
                (626, 4096, 65536, False)):
            with self.subTest(size=size, file_charge=file_charge, dir_charge=dir_charge):
                self.setUp()
                self.api.add(self.FILE, False, size=size, allocated=file_charge)
                self.api.add(self.DIR, True, allocated=dir_charge)
                if passes: self.assertEqual("passed", self.inspect()["status"])
                else:
                    with self.assertRaises(m.RuntimeBudgetError): self.inspect()

    def test_secret_reparse_hardlink_identity_and_stream_rejected(self):
        for mutation in ("reparse-dir", "reparse-file", "hardlink", "identity", "stream"):
            with self.subTest(mutation=mutation):
                self.setUp()
                if mutation == "reparse-dir": self.api.nodes[self.DIR]["attributes"] |= 0x400
                elif mutation == "reparse-file": self.api.nodes[self.FILE]["attributes"] |= 0x400
                elif mutation == "hardlink": self.api.nodes[self.FILE]["links"] = 2
                elif mutation == "identity":
                    self.api.nodes[self.FILE]["file_id"] = self.api.nodes[self.DIR]["file_id"]
                else:
                    original = self.api.usage
                    def usage(handle, *, directory):
                        if handle == self.FILE: raise m.RuntimeBudgetError("unexpected runtime data stream")
                        return original(handle, directory=directory)
                    self.api.usage = usage
                with self.assertRaises(m.RuntimeBudgetError): self.inspect()

    def test_secret_namespace_and_usage_rechecked_before_pass(self):
        for mutation in ("leaf", "usage", "size"):
            with self.subTest(mutation=mutation):
                self.setUp()
                def change(handle, rows):
                    count = sum(c[0] == "entries" and c[1] == self.DIR for c in self.api.calls)
                    if handle == self.DIR and count == 2:
                        if mutation == "leaf": rows[0]["name"] = "other"
                        else: self.api.nodes[self.FILE][mutation] += 1
                self.api.entry_hook = change
                with self.assertRaises(m.RuntimeBudgetError): self.inspect()

    def test_secret_usage_cannot_hide_aggregate_stop(self):
        self.api.nodes[ROOT]["usage"] = m.RUNTIME_STOP_BYTES - (
            8192 + sum(n["usage"] for path, n in self.api.nodes.items()
                       if path != ROOT and path not in (self.DIR, self.FILE)))
        with self.assertRaisesRegex(m.RuntimeBudgetError, "aggregate"):
            self.inspect()

    def test_native_contract_only_accepts_exact_post_start_opt_in(self):
        for path, directory, expected in ((self.DIR, True, "exact-directory"),
                                          (self.FILE, False, "bootstrap-secret-file")):
            self.assertEqual(expected, m._runtime_acl_contract(path, directory=directory,
                phase="post-start", vm_id=VM_ID, include_bootstrap_secret=True))
            for phase in ("pre-start", "post-start"):
                with self.assertRaises(m.RuntimeBudgetError):
                    m._runtime_acl_contract(path, directory=directory, phase=phase, vm_id=VM_ID)
        for path, directory in ((self.DIR, False), (self.FILE, True),
                                 (self.DIR + r"\other", False)):
            with self.assertRaises(m.RuntimeBudgetError):
                m._runtime_acl_contract(path, directory=directory, phase="post-start",
                    vm_id=VM_ID, include_bootstrap_secret=True)

    def test_native_secret_uses_exact_file_acl_and_metadata_only_access(self):
        kernel, nt, security = Library(), Library(), mock.Mock()
        api = m._RuntimeWindowsApi(phase="post-start", vm_id=VM_ID,
            include_bootstrap_secret=True, kernel=kernel, ntdll=nt,
            security=security, inventory=mock.Mock())
        kernel.CreateFileW.result = 456
        api.open_directory(self.DIR, lock_writes=False)
        security.check_exact_runtime_directory.assert_called_once_with(456)
        def opened(handle, access, attrs, iosb, *args):
            C.cast(handle, C.POINTER(m.HANDLE)).contents.value = 789
            state = C.cast(iosb, C.POINTER(staging._IoStatus)).contents
            state.Status, state.Information = 0, 1
            return 0
        nt.NtCreateFile.action = opened
        api.open_child(456, "local-guest-bootstrap-v1.dpapi.json", directory=False, lock_writes=False)
        self.assertEqual(0x120080, nt.NtCreateFile.calls[-1][1])
        self.assertEqual(0, nt.NtCreateFile.calls[-1][1] & 3)  # no read/write content
        security.check_exact_runtime_file.assert_called_once_with(789)
        security.check_private.assert_not_called()
        security.check_hyperv_runtime.assert_not_called()
        security.check_exact_runtime_file.side_effect = RuntimeError("acl-denied")
        with self.assertRaisesRegex(RuntimeError, "acl-denied"):
            api.describe(789)

    def test_retained_installer_acl_requires_separate_post_install_opt_in(self):
        path = ROOT + "\\media\\" + ISO
        self.assertEqual("iso-retained-file", m._runtime_acl_contract(path, directory=False,
            phase="post-start", vm_id=VM_ID, include_bootstrap_secret=True,
            retained_install_media=True))
        self.assertEqual("iso-file", m._runtime_acl_contract(path, directory=False,
            phase="post-start", vm_id=VM_ID, include_bootstrap_secret=True))
        for phase, bootstrap, retained in (("pre-start", True, True),
                ("post-start", False, True), ("post-start", True, 1)):
            with self.assertRaises(m.RuntimeBudgetError):
                m._RuntimeWindowsApi(phase=phase, vm_id=VM_ID,
                    include_bootstrap_secret=bootstrap, retained_install_media=retained)
        argv = ["--phase", "post-start", "--vm-id", VM_ID,
                "--include-bootstrap-secret", "--retained-install-media"]
        with mock.patch.object(m, "validate_runtime_budget", return_value={"status": "passed"}) as check:
            with contextlib.redirect_stdout(io.StringIO()): self.assertEqual(0, m.main(argv))
            check.assert_called_once_with("post-start", VM_ID, include_bootstrap_secret=True,
                                          retained_install_media=True)
        for args in (argv[:-2] + [argv[-1]], argv + [argv[-1]],
                     ["--phase", "pre-start"] + argv[2:]):
            with mock.patch.object(m, "validate_runtime_budget") as check:
                with contextlib.redirect_stdout(io.StringIO()): self.assertEqual(2, m.main(args))
                check.assert_not_called()

    def test_cli_explicit_mode_and_failure_redaction(self):
        argv = ["--phase", "post-start", "--vm-id", VM_ID, "--include-bootstrap-secret"]
        output = io.StringIO()
        with mock.patch.object(m, "validate_runtime_budget", return_value={"status": "passed"}) as validate:
            with contextlib.redirect_stdout(output): self.assertEqual(0, m.main(argv))
            validate.assert_called_once_with("post-start", VM_ID, include_bootstrap_secret=True)
        with mock.patch.object(m, "validate_runtime_budget", side_effect=RuntimeError("secret details")):
            with contextlib.redirect_stdout(output): self.assertEqual(1, m.main(argv))
        self.assertNotIn("secret details", output.getvalue())
        for invalid in (["--phase", "pre-start", "--vm-id", VM_ID, "--include-bootstrap-secret"],
                        ["--phase", "pre-create", "--include-bootstrap-secret"],
                        argv + ["--include-bootstrap-secret"], argv[:-1] + ["--include-secrets"]):
            with mock.patch.object(m, "validate_runtime_budget") as validate:
                with contextlib.redirect_stdout(io.StringIO()): self.assertEqual(2, m.main(invalid))
                validate.assert_not_called()


if __name__ == "__main__":
    unittest.main()
