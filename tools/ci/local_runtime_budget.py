"""Fail-closed lifecycle storage guard for the fixed local coding-agent VM.

This module is read-only.  It never creates, deletes, resizes, stops, starts or
retries a VM.  The pre-create and pre-start phases hold every observed runtime
object without write/delete sharing; post-start uses read/write/delete sharing
because Hyper-V owns active files, then requires an identical second sample.
Observations are not reservations and cannot isolate the caller from another
administrator or same-user process, so the bootstrap invokes the guard at each
lifecycle boundary and treats every uncertainty as a stop.
"""
import ctypes as C
import json
import math
import re
import sys
import time

from tools.ci.local_runtime_admission import (
    RUNTIME_BUDGET_BYTES, RUNTIME_ROOT, RUNTIME_STOP_BYTES, VOLUME_ROOT,
    _WindowsReadOnly,
)
from tools.ci.local_runtime_prepare import _Inventory
from tools.ci.local_runtime_staging import (
    DWORD, HANDLE, _IoStatus, _ObjectAttributes, _PrivateWindowsApi,
    _UnicodeString, _leaf,
)

GIB = 1024**3
ROLES = ("disks", "vm", "media", "state")
ROLE_LIMITS = {"disks": 25 * GIB, "vm": 9 * GIB, "media": 4 * GIB, "state": 4 * GIB}
HOST_RESERVE_BYTES = 12 * GIB
DISK_COMMITMENT_BYTES = 24 * GIB
VM_COMMITMENT_BYTES = 8 * GIB
ISO_LEAF = "ubuntu-24.04.5-live-server-amd64.iso"
ISO_BYTES = 4_080_486_400
DISK_LEAF = "agent.vhdx"
PHASES = ("pre-create", "pre-start", "post-start")
MAX_SCAN_SECONDS = 10.0
MAX_ENTRIES = 4096
MAX_DEPTH = 12
MAX_LEAF_CHARS = 255


class RuntimeBudgetError(RuntimeError):
    """No lifecycle acceptance receipt; preserve state and do not retry."""


def _bytes(value, name="runtime byte count"):
    if type(value) is not int or not 0 <= value <= 0x7FFFFFFFFFFFFFFF:
        raise RuntimeBudgetError("invalid " + name)
    return value


def _leaf_name(value):
    if (not isinstance(value, str) or not 1 <= len(value) <= MAX_LEAF_CHARS
            or value in (".", "..") or value[-1] in (" ", ".")
            or any(ord(ch) < 32 for ch in value)
            or any(ch in value for ch in '\\/:\0')):
        raise RuntimeBudgetError("unsafe runtime leaf")
    return value


def _volume_identity(volume):
    device = volume.device("F:")
    filesystem, flags, serial = volume.volume(VOLUME_ROOT)
    if (volume.drive_type(VOLUME_ROOT) != 3 or filesystem != "NTFS"
            or type(flags) is not int or not 0 <= flags <= 0xFFFFFFFF
            or not flags & 8 or flags & 0x80000
            or type(serial) is not int or not 0 <= serial <= 0xFFFFFFFF
            or not isinstance(device, str)
            or re.fullmatch(r"\\Device\\HarddiskVolume[1-9][0-9]*", device) is None):
        raise RuntimeBudgetError("fixed local NTFS/persistent-ACL identity required")
    return device, serial


def _check_capacity(roles, overhead, available):
    if not isinstance(roles, dict) or set(roles) != set(ROLES):
        raise RuntimeBudgetError("incomplete runtime role accounting")
    overhead = _bytes(overhead, "root overhead")
    available = _bytes(available, "caller available bytes")
    observed = {role: _bytes(roles[role], role + " observed bytes") for role in ROLES}
    projected = dict(observed)
    projected["disks"] = max(projected["disks"], DISK_COMMITMENT_BYTES)
    projected["vm"] = max(projected["vm"], VM_COMMITMENT_BYTES)
    for role in ROLES:
        if projected[role] >= ROLE_LIMITS[role]:
            raise RuntimeBudgetError("runtime role stop threshold")
    aggregate = overhead + sum(observed.values())
    projected_aggregate = overhead + sum(projected.values())
    if aggregate >= RUNTIME_STOP_BYTES or projected_aggregate >= RUNTIME_STOP_BYTES:
        raise RuntimeBudgetError("aggregate runtime stop threshold")
    required_available = max(RUNTIME_BUDGET_BYTES - aggregate, 0) + HOST_RESERVE_BYTES
    if available < required_available:
        raise RuntimeBudgetError("caller available space below remaining runtime plus host reserve")
    return observed, projected, aggregate, projected_aggregate, required_available


class _RuntimeScan:
    def __init__(self, api, volume, phase, clock):
        if phase not in PHASES or not callable(clock):
            raise RuntimeBudgetError("invalid runtime budget phase")
        self.api, self.volume, self.phase, self.clock = api, volume, phase, clock
        self.lock_writes = phase != "post-start"
        self.started = self._now()
        self.device, self.serial = _volume_identity(volume)
        self.handles = []
        self.objects = []
        self.snapshots = []
        self.identities = set()
        self.entry_count = 0
        self.root = None
        self.role_handles = {}
        try:
            self.root = self._open_directory(RUNTIME_ROOT)
            for role in ROLES:
                self.role_handles[role] = self._open_directory(RUNTIME_ROOT + "\\" + role)
        except BaseException as error:
            self._cleanup(error)
            raise

    def _now(self):
        value = self.clock()
        if type(value) not in (int, float) or not math.isfinite(value):
            raise RuntimeBudgetError("invalid runtime budget clock")
        return value

    def _time(self):
        now = self._now()
        if now < self.started or now - self.started >= MAX_SCAN_SECONDS:
            raise RuntimeBudgetError("runtime budget observation deadline exceeded")

    def _open_directory(self, path):
        self._time()
        handle = self.api.open_directory(path, lock_writes=self.lock_writes)
        self.handles.append(handle)
        info = self._describe(handle, path, directory=True)
        self._record(handle, path, True, info)
        return handle

    def _open_child(self, parent, parent_path, entry, depth):
        if depth > MAX_DEPTH:
            raise RuntimeBudgetError("runtime namespace depth bound")
        name = _leaf_name(entry.get("name"))
        attrs = entry.get("attributes")
        identity = entry.get("file_id")
        size = entry.get("size")
        allocated = entry.get("allocated")
        if (type(attrs) is not int or not 0 <= attrs <= 0xFFFFFFFF
                or attrs & (0x400 | 0x40)
                or type(identity) is not int or not 1 <= identity <= 0xFFFFFFFFFFFFFFFF):
            raise RuntimeBudgetError("unsafe runtime directory entry")
        size = _bytes(size, "entry logical bytes")
        allocated = _bytes(allocated, "entry allocated bytes")
        directory = bool(attrs & 0x10)
        path = parent_path + "\\" + name
        self._time()
        handle = self.api.open_child(parent, name, directory=directory,
                                     lock_writes=self.lock_writes)
        self.handles.append(handle)
        info = self._describe(handle, path, directory=directory,
                              identity=identity, size=size)
        charge = _bytes(self.api.usage(handle, directory=directory), "held object charge")
        if charge < max(size, allocated):
            raise RuntimeBudgetError("held object charge is incomplete")
        self._record(handle, path, directory, info)
        return handle, path, directory, charge

    def _describe(self, handle, path, *, directory, identity=None, size=None):
        info = self.api.describe(handle)
        if (not isinstance(info, dict) or not isinstance(info.get("path"), str)
                or info["path"].lower() != (self.device + path[2:]).lower()
                or type(info.get("attributes")) is not int
                or not 0 <= info["attributes"] <= 0xFFFFFFFF
                or info["attributes"] & (0x400 | 0x40)
                or bool(info["attributes"] & 0x10) != directory
                or type(info.get("volume")) is not int or info["volume"] != self.serial
                or type(info.get("file_id")) is not int
                or not 1 <= info["file_id"] <= 0xFFFFFFFFFFFFFFFF
                or (identity is not None and info["file_id"] != identity)
                or type(info.get("size")) is not int or not 0 <= info["size"] <= 0x7FFFFFFFFFFFFFFF
                or (size is not None and info["size"] != size)
                or type(info.get("links")) is not int or not 1 <= info["links"] <= 0xFFFFFFFF
                or (not directory and info["links"] != 1)):
            raise RuntimeBudgetError("held runtime identity/type/size/link changed")
        return info

    def _record(self, handle, path, directory, info):
        identity = info["file_id"]
        if identity in self.identities:
            raise RuntimeBudgetError("duplicate runtime identity")
        self.identities.add(identity)
        self.objects.append((handle, path, directory, identity, info["size"]))

    def _entries(self, handle, path):
        self._time()
        rows = self.api.entries(handle, self._time)
        if not isinstance(rows, list):
            raise RuntimeBudgetError("runtime directory inventory invalid")
        self.entry_count += len(rows)
        if self.entry_count > MAX_ENTRIES:
            raise RuntimeBudgetError("runtime namespace entry bound")
        seen = set()
        snapshot = []
        for row in rows:
            if not isinstance(row, dict):
                raise RuntimeBudgetError("runtime directory entry invalid")
            name = _leaf_name(row.get("name"))
            folded = name.casefold()
            if folded in seen:
                raise RuntimeBudgetError("case-colliding runtime entries")
            seen.add(folded)
            attrs = row.get("attributes")
            identity = row.get("file_id")
            size = row.get("size")
            allocated = row.get("allocated")
            if (type(attrs) is not int or not 0 <= attrs <= 0xFFFFFFFF
                    or attrs & (0x400 | 0x40)
                    or type(identity) is not int or not 1 <= identity <= 0xFFFFFFFFFFFFFFFF):
                raise RuntimeBudgetError("unsafe runtime directory entry")
            snapshot.append((name, attrs, identity,
                             _bytes(size, "entry logical bytes"),
                             _bytes(allocated, "entry allocated bytes")))
        snapshot.sort(key=lambda row: (row[0].casefold(), row[0]))
        frozen = tuple(snapshot)
        self.snapshots.append((handle, path, frozen))
        return frozen

    def _walk(self, handle, path, depth):
        self._time()
        total = _bytes(self.api.usage(handle, directory=True), "directory charge")
        rows = self._entries(handle, path)
        for row in rows:
            entry = {"name": row[0], "attributes": row[1], "file_id": row[2],
                     "size": row[3], "allocated": row[4]}
            child, child_path, directory, charge = self._open_child(handle, path, entry, depth + 1)
            if directory:
                nested, _ = self._walk(child, child_path, depth + 1)
                total += nested
            else:
                total += charge
            if total > 0x7FFFFFFFFFFFFFFF:
                raise RuntimeBudgetError("runtime role accounting overflow")
        return total, rows

    def inspect(self):
        root_charge = _bytes(self.api.usage(self.root, directory=True), "root directory charge")
        root_rows = self._entries(self.root, RUNTIME_ROOT)
        expected = {}
        for role, handle in self.role_handles.items():
            info = next(row for row in self.objects if row[0] == handle)
            expected[role] = info[3]
        actual = {row[0]: row for row in root_rows}
        if (set(actual) != set(ROLES)
                or any(bool(actual[role][1] & 0x10) is not True
                       or actual[role][2] != expected[role] for role in ROLES)):
            raise RuntimeBudgetError("runtime root namespace invalid")

        roles, direct = {}, {}
        for role in ROLES:
            roles[role], direct[role] = self._walk(
                self.role_handles[role], RUNTIME_ROOT + "\\" + role, 0)

        media = direct["media"]
        if (len(media) != 1 or media[0][0] != ISO_LEAF or bool(media[0][1] & 0x10)
                or media[0][3] != ISO_BYTES):
            raise RuntimeBudgetError("fixed runtime media namespace invalid")
        if self.phase == "pre-create":
            if any(direct[role] for role in ("disks", "vm", "state")):
                raise RuntimeBudgetError("pre-create namespace is not empty")
        else:
            disks = direct["disks"]
            if (len(disks) != 1 or disks[0][0] != DISK_LEAF or bool(disks[0][1] & 0x10)
                    or not direct["vm"] or direct["state"]):
                raise RuntimeBudgetError("created runtime namespace invalid")

        available, total, volume_free = self.volume.space(VOLUME_ROOT)
        available = _bytes(available, "caller available bytes")
        total = _bytes(total, "caller total bytes")
        volume_free = _bytes(volume_free, "volume free bytes")
        if available > total or available > volume_free:
            raise RuntimeBudgetError("invalid caller-free observation")
        observed, projected, aggregate, projected_aggregate, required = _check_capacity(
            roles, root_charge, available)

        for handle, path, before in self.snapshots:
            after = self.api.entries(handle, self._time)
            if not isinstance(after, list):
                raise RuntimeBudgetError("runtime namespace changed during observation")
            normalized = []
            seen = set()
            for row in after:
                if not isinstance(row, dict):
                    raise RuntimeBudgetError("runtime namespace changed during observation")
                name = _leaf_name(row.get("name")); folded = name.casefold()
                if folded in seen: raise RuntimeBudgetError("runtime namespace changed during observation")
                seen.add(folded)
                normalized.append((name, row.get("attributes"), row.get("file_id"),
                                   row.get("size"), row.get("allocated")))
            normalized.sort(key=lambda row: (row[0].casefold(), row[0]))
            if tuple(normalized) != before:
                raise RuntimeBudgetError("runtime namespace changed during observation")
        for handle, path, directory, identity, size in self.objects:
            self._describe(handle, path, directory=directory, identity=identity, size=size)
        if _volume_identity(self.volume) != (self.device, self.serial):
            raise RuntimeBudgetError("runtime volume mapping changed during observation")
        self._time()

        return {
            "schema": "coding-agent-runtime-budget/v1",
            "status": "passed",
            "phase": self.phase,
            "volumeSerial": self.serial,
            "aggregateBytes": aggregate,
            "projectedAggregateBytes": projected_aggregate,
            "stopAtBytes": RUNTIME_STOP_BYTES,
            "availableBytes": available,
            "requiredAvailableBytes": required,
            "roles": {
                role: {"observedBytes": observed[role], "projectedBytes": projected[role],
                       "stopAtBytes": ROLE_LIMITS[role]}
                for role in ROLES
            },
        }

    def close(self):
        handles, self.handles = self.handles, []
        failures = []
        for handle in reversed(handles):
            try:
                self.api.close(handle)
            except Exception as error:
                failures.append(error)
        if failures:
            raise RuntimeBudgetError("runtime budget handle release failed") from failures[0]

    def _cleanup(self, primary):
        try:
            self.close()
        except Exception:
            if primary is None:
                raise
            primary.add_note("runtime budget handle release also failed")

    def __enter__(self):
        return self

    def __exit__(self, kind, error, traceback):
        self._cleanup(error)
        return False


def _inspect_runtime_budget(api, volume, *, phase, clock=time.monotonic):
    """Injected deterministic core used by the bootstrap and offline tests."""
    if phase not in PHASES or not callable(clock):
        raise RuntimeBudgetError("invalid runtime budget phase")
    with _RuntimeScan(api, volume, phase, clock) as scan:
        return scan.inspect()


class _RuntimeWindowsApi(_PrivateWindowsApi):
    """Held-handle recursive inventory; nested Hyper-V objects may inherit ACLs."""

    def __init__(self, *, kernel=None, ntdll=None, security=None, inventory=None):
        super().__init__(kernel=kernel, ntdll=ntdll, security=security, exact_directories=True)
        self.inventory = inventory if inventory is not None else _Inventory(kernel=kernel)

    def open_directory(self, path, *, lock_writes):
        share = 1 if lock_writes else 7
        handle = self._create(path, 0x200A1, share, None, 3, 0x02200000, None)
        if handle in (None, 0, C.c_void_p(-1).value):
            self._require(False, "CreateFileW(runtime directory)")
        return self._admit(handle, directory=True)

    def open_child(self, parent, leaf, *, directory, lock_writes):
        if self._private_handles.get(parent) is not True:
            raise RuntimeBudgetError("private runtime parent required")
        _leaf(leaf)
        encoded = leaf.encode("utf-16-le")
        name_bytes = C.create_string_buffer(encoded + b"\0\0")
        name = _UnicodeString(len(encoded), len(encoded) + 2, C.addressof(name_bytes))
        attrs = _ObjectAttributes(C.sizeof(_ObjectAttributes), parent, C.pointer(name),
                                  0x40 | 0x1000, None, None)
        handle, status = HANDLE(), _IoStatus()
        share = 1 if lock_writes else 7
        options = (0x1 if directory else 0x40) | 0x20 | 0x00200000
        access = 0x100080 | self._security_access | (0x1 if directory else 0)
        result = self._ntcreate(C.byref(handle), access,
                                C.byref(attrs), C.byref(status), None, 0x80,
                                share, 1, options, None, 0)
        if result != 0:
            raise RuntimeBudgetError(
                f"NtCreateFile(runtime child) failed: NTSTATUS=0x{result & 0xFFFFFFFF:08x}; no retry")
        if handle.value in (None, 0, C.c_void_p(-1).value):
            raise RuntimeBudgetError("NtCreateFile(runtime child) returned an invalid handle")
        if status.Status != 0 or status.Information != 1:
            error = RuntimeBudgetError("NtCreateFile did not report an existing runtime child")
            try:
                self.close(handle.value)
            except Exception as close_error:
                error.add_note(f"runtime child close failure: {close_error}")
            raise error
        try:
            self._security.check_private(handle.value, require_protected=False)
        except BaseException as error:
            try:
                self.close(handle.value)
            except Exception:
                error.add_note("runtime child ACL cleanup failed")
            raise
        self._private_handles[handle.value] = directory
        return handle.value

    def entries(self, handle, check_time):
        if self._private_handles.get(handle) is not True:
            raise RuntimeBudgetError("private directory handle required for runtime inventory")
        return self.inventory.entries(handle, check_time)

    def usage(self, handle, *, directory):
        if self._private_handles.get(handle) is not directory:
            raise RuntimeBudgetError("private handle required for runtime accounting")
        return self.inventory.usage(handle, directory=directory)


def validate_runtime_budget(phase):
    """Run one fixed read-only lifecycle observation against the private runtime."""
    return _inspect_runtime_budget(_RuntimeWindowsApi(), _WindowsReadOnly(), phase=phase)


def main(argv=None):
    args = sys.argv[1:] if argv is None else argv
    if len(args) != 2 or args[0] != "--phase" or args[1] not in PHASES:
        print(json.dumps({"schema": "coding-agent-runtime-budget/v1",
                          "status": "failed-stopped-no-retry",
                          "error": "fixed-runtime-budget-mode-required"}, sort_keys=True))
        return 2
    try:
        result = validate_runtime_budget(args[1])
    except Exception:
        print(json.dumps({"schema": "coding-agent-runtime-budget/v1",
                          "status": "failed-stopped-no-retry",
                          "error": "runtime-budget-validation-failed"}, sort_keys=True))
        return 1
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    sys.exit(main())