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
        self.api = m._RuntimeWindowsApi(kernel=self.kernel, ntdll=self.nt,
                                        security=self.security, inventory=self.inventory)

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
                self.setUp(); self.api._private_handles[456] = True; self._opened()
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
        self.api._private_handles[456] = True; self._opened()
        self.security.check_private.side_effect = RuntimeError("acl-denied")
        with self.assertRaisesRegex(RuntimeError, "acl-denied"):
            self.api.open_child(456, "agent.vhdx", directory=False, lock_writes=True)
        self.assertEqual([(789,)], self.kernel.CloseHandle.calls)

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
        for argv, expected in (([], 2), (["--phase", "wrong"], 2)):
            with self.subTest(argv=argv):
                output = io.StringIO()
                with contextlib.redirect_stdout(output):
                    self.assertEqual(expected, m.main(argv))
                payload = json.loads(output.getvalue())
                self.assertEqual("fixed-runtime-budget-mode-required", payload["error"])
        output = io.StringIO()
        with mock.patch.object(m, "validate_runtime_budget", side_effect=RuntimeError("private path")):
            with contextlib.redirect_stdout(output):
                self.assertEqual(1, m.main(["--phase", "pre-create"]))
        payload = json.loads(output.getvalue())
        self.assertEqual("runtime-budget-validation-failed", payload["error"])
        self.assertNotIn("private", output.getvalue())


if __name__ == "__main__":
    unittest.main()
