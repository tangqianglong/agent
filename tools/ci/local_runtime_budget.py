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
from tools.ci.local_runtime_acl import hyperv_vm_sid_from_guid
from tools.ci.local_runtime_prepare import _Inventory
from tools.ci.local_runtime_staging import (
    DWORD, HANDLE, _IoStatus, _ObjectAttributes, _PrivateWindowsApi,
    _UnicodeString, _WindowsApi, _leaf,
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
VM_NAME = "CodingAgentLocal"
PHASES = ("pre-create", "pre-start", "post-start")
MAX_SCAN_SECONDS = 10.0
MAX_ENTRIES = 4096
MAX_DEPTH = 12
MAX_LEAF_CHARS = 255
BOOTSTRAP_ROLE = "secrets"
BOOTSTRAP_LEAF = "local-guest-bootstrap-v1.dpapi.json"
BOOTSTRAP_MAX_LOGICAL_BYTES = 4096
BOOTSTRAP_STOP_BYTES = 64 * 1024


class RuntimeBudgetError(RuntimeError):
    """No lifecycle acceptance receipt; preserve state and do not retry."""


def _bootstrap_mode(phase, enabled):
    # A lifecycle observation of an already-running bootstrap, never permission
    # to create secrets or relax the original four-role preparation contracts.
    if type(enabled) is not bool or (enabled and phase != "post-start"):
        raise RuntimeBudgetError("bootstrap metadata requires explicit post-start mode")


def _retained_media_mode(phase, bootstrap, retained):
    if type(retained) is not bool or (retained and (phase != "post-start" or not bootstrap)):
        raise RuntimeBudgetError("retained install media requires explicit post-install mode")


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
    def __init__(self, api, volume, phase, clock, *, include_bootstrap_secret=False):
        if phase not in PHASES or not callable(clock):
            raise RuntimeBudgetError("invalid runtime budget phase")
        _bootstrap_mode(phase, include_bootstrap_secret)
        self.include_bootstrap_secret = include_bootstrap_secret
        self.bootstrap_charges = []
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
        # NTFS directory enumeration commonly reports a zero logical size while
        # the held directory handle reports its metadata allocation. Bind the
        # file identity/type for directories, but compare logical size only for
        # regular files where both APIs define the same value.
        info = self._describe(handle, path, directory=directory,
                              identity=identity, size=None if directory else size)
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

    def _bootstrap_usage(self, root_row):
        # Open relative to held handles, enumerate exactly one known leaf and
        # account for metadata allocation without reading/decrypting its bytes.
        entry = {"name": root_row[0], "attributes": root_row[1], "file_id": root_row[2],
                 "size": root_row[3], "allocated": root_row[4]}
        if not root_row[1] & 0x10:
            raise RuntimeBudgetError("bootstrap namespace must be a directory")
        handle, path, _, directory_charge = self._open_child(self.root, RUNTIME_ROOT, entry, 1)
        rows = self._entries(handle, path)
        if (len(rows) != 1 or rows[0][0] != BOOTSTRAP_LEAF or rows[0][1] & 0x10
                or not 1 <= rows[0][3] <= BOOTSTRAP_MAX_LOGICAL_BYTES):
            raise RuntimeBudgetError("bootstrap metadata namespace or logical bound invalid")
        row = rows[0]
        child_entry = {"name": row[0], "attributes": row[1], "file_id": row[2],
                       "size": row[3], "allocated": row[4]}
        child, _, _, file_charge = self._open_child(handle, path, child_entry, 2)
        total = directory_charge + file_charge
        if total >= BOOTSTRAP_STOP_BYTES:
            raise RuntimeBudgetError("bootstrap metadata allocation stop threshold")
        self.bootstrap_charges = [(handle, True, directory_charge), (child, False, file_charge)]
        return total

    def inspect(self):
        root_charge = _bytes(self.api.usage(self.root, directory=True), "root directory charge")
        root_rows = self._entries(self.root, RUNTIME_ROOT)
        expected = {}
        for role, handle in self.role_handles.items():
            info = next(row for row in self.objects if row[0] == handle)
            expected[role] = info[3]
        actual = {row[0]: row for row in root_rows}
        expected_roles = set(ROLES) | ({BOOTSTRAP_ROLE} if self.include_bootstrap_secret else set())
        if (set(actual) != expected_roles
                or any(bool(actual[role][1] & 0x10) is not True
                       or actual[role][2] != expected[role] for role in ROLES)):
            raise RuntimeBudgetError("runtime root namespace invalid")

        bootstrap_charge = (self._bootstrap_usage(actual[BOOTSTRAP_ROLE])
                            if self.include_bootstrap_secret else 0)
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
            roles, root_charge + bootstrap_charge, available)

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
        for handle, directory, charge in self.bootstrap_charges:
            if _bytes(self.api.usage(handle, directory=directory)) != charge:
                raise RuntimeBudgetError("bootstrap allocation changed during observation")
        if _volume_identity(self.volume) != (self.device, self.serial):
            raise RuntimeBudgetError("runtime volume mapping changed during observation")
        self._time()

        result = {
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

        if self.include_bootstrap_secret:
            result["bootstrapSecret"] = {
                "observedBytes": bootstrap_charge,
                "stopAtBytes": BOOTSTRAP_STOP_BYTES,
                "maximumLogicalBytes": BOOTSTRAP_MAX_LOGICAL_BYTES,
                "contentRead": False,
            }
        return result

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


def _inspect_runtime_budget(api, volume, *, phase, clock=time.monotonic,
                            include_bootstrap_secret=False):
    """Injected deterministic core used by the bootstrap and offline tests."""
    if phase not in PHASES or not callable(clock):
        raise RuntimeBudgetError("invalid runtime budget phase")
    with _RuntimeScan(api, volume, phase, clock,
                      include_bootstrap_secret=include_bootstrap_secret) as scan:
        return scan.inspect()


def _runtime_acl_contract(path, *, directory, phase, vm_id, include_bootstrap_secret=False,
                          retained_install_media=False):
    """Map one held fixed-runtime object to a finite ACL contract."""
    _bootstrap_mode(phase, include_bootstrap_secret)
    _retained_media_mode(phase, include_bootstrap_secret, retained_install_media)
    if (not isinstance(path, str) or type(directory) is not bool or phase not in PHASES
            or path.casefold() != RUNTIME_ROOT.casefold()
            and not path.casefold().startswith(RUNTIME_ROOT.casefold() + "\\")):
        raise RuntimeBudgetError("runtime ACL path outside fixed scope")
    if phase == "pre-create":
        relative = path[len(RUNTIME_ROOT):].lstrip("\\").casefold()
        if directory and relative in {"", "state", "media", "disks", "vm"}:
            return "exact-directory"
        return "private-file"
    if vm_id is None:
        raise RuntimeBudgetError("runtime VM identity required")

    relative = path[len(RUNTIME_ROOT):].lstrip("\\").casefold()
    guid = vm_id.casefold()
    if include_bootstrap_secret:
        if directory and relative == BOOTSTRAP_ROLE:
            return "exact-directory"
        if not directory and relative == BOOTSTRAP_ROLE + "\\" + BOOTSTRAP_LEAF:
            return "bootstrap-secret-file"
    exact_directories = {"", "state", "media"}
    role_directories = {"disks", "vm"}
    vm_root = "vm\\" + VM_NAME.casefold()
    vm_child_directories = {
        vm_root + "\\virtual machines",
        vm_root + "\\virtual machines\\" + guid,
        "vm\\virtual machines",
        "vm\\virtual machines\\" + guid,
    }
    config_prefix = vm_root + "\\virtual machines\\" + guid
    config_file = config_prefix + ".vmcx"
    active_state_files = {config_prefix + suffix for suffix in (".vmgs", ".vmrs")}

    if directory and relative in exact_directories:
        return "exact-directory"
    if directory and relative in role_directories:
        return "role-directory"
    if directory and relative == vm_root:
        return "vm-root-directory"
    if directory and relative in vm_child_directories:
        return "vm-child-directory"
    if not directory and relative == "disks\\" + DISK_LEAF.casefold():
        return "vhd-file"
    if not directory and relative == "media\\" + ISO_LEAF.casefold():
        return "iso-retained-file" if retained_install_media else "iso-file"
    if not directory and relative == config_file:
        return "vm-config-file"
    if not directory and relative in active_state_files:
        return "vm-active-state-file" if phase == "post-start" else "vm-config-file"
    raise RuntimeBudgetError("runtime object outside fixed Hyper-V ACL shape")


class _RuntimeWindowsApi(_PrivateWindowsApi):
    """Held-handle inventory with phase- and VM-bound Hyper-V ACL admission."""

    def __init__(self, *, phase, vm_id=None, kernel=None, ntdll=None, security=None,
                 inventory=None, include_bootstrap_secret=False, retained_install_media=False):
        if phase not in PHASES:
            raise RuntimeBudgetError("invalid runtime budget phase")
        _bootstrap_mode(phase, include_bootstrap_secret)
        _retained_media_mode(phase, include_bootstrap_secret, retained_install_media)
        if phase == "pre-create":
            if vm_id is not None:
                raise RuntimeBudgetError("pre-create VM identity must be absent")
            vm_sid = None
        else:
            if type(vm_id) is not str:
                raise RuntimeBudgetError("runtime VM identity required")
            try:
                vm_sid = hyperv_vm_sid_from_guid(vm_id)
            except Exception:
                raise RuntimeBudgetError("runtime VM identity invalid") from None
        super().__init__(kernel=kernel, ntdll=ntdll, security=security,
                         exact_directories=False)
        self.inventory = inventory if inventory is not None else _Inventory(kernel=kernel)
        self.phase, self.vm_id, self.vm_sid = phase, vm_id, vm_sid
        self.include_bootstrap_secret = include_bootstrap_secret
        self.retained_install_media = retained_install_media
        self._runtime_paths = {}

    def _check_runtime_acl(self, handle, path, *, directory):
        contract = _runtime_acl_contract(path, directory=directory, phase=self.phase,
                                         vm_id=self.vm_id,
                                         include_bootstrap_secret=self.include_bootstrap_secret,
                                         retained_install_media=self.retained_install_media)
        if contract == "exact-directory":
            return self._security.check_exact_runtime_directory(handle)
        if contract == "bootstrap-secret-file":
            return self._security.check_exact_runtime_file(handle)
        if contract == "private-file":
            return self._security.check_private(handle, require_protected=False)
        return self._security.check_hyperv_runtime(
            handle, contract=contract, vm_sid=self.vm_sid)

    def _admit_runtime(self, handle, path, *, directory):
        try:
            self._check_runtime_acl(handle, path, directory=directory)
        except BaseException as error:
            try:
                self.close(handle)
            except Exception:
                error.add_note("runtime ACL handle cleanup failed")
            raise
        self._private_handles[handle] = directory
        self._runtime_paths[handle] = path
        return handle

    def open_directory(self, path, *, lock_writes):
        share = 1 if lock_writes else 7
        handle = self._create(path, 0x200A1, share, None, 3, 0x02200000, None)
        if handle in (None, 0, C.c_void_p(-1).value):
            self._require(False, "CreateFileW(runtime directory)")
        return self._admit_runtime(handle, path, directory=True)

    def open_child(self, parent, leaf, *, directory, lock_writes):
        if self._private_handles.get(parent) is not True or parent not in self._runtime_paths:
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
        path = self._runtime_paths[parent] + "\\" + leaf
        return self._admit_runtime(handle.value, path, directory=directory)

    def describe(self, handle):
        if handle not in self._runtime_paths or handle not in self._private_handles:
            raise RuntimeBudgetError("private runtime handle required for description")
        result = _WindowsApi.describe(self, handle)
        self._check_runtime_acl(handle, self._runtime_paths[handle],
                                directory=self._private_handles[handle])
        return result

    def entries(self, handle, check_time):
        if self._private_handles.get(handle) is not True:
            raise RuntimeBudgetError("private directory handle required for runtime inventory")
        return self.inventory.entries(handle, check_time)

    def usage(self, handle, *, directory):
        if self._private_handles.get(handle) is not directory:
            raise RuntimeBudgetError("private handle required for runtime accounting")
        return self.inventory.usage(handle, directory=directory)

    def close(self, handle):
        try:
            super().close(handle)
        finally:
            self._runtime_paths.pop(handle, None)


def validate_runtime_budget(phase, vm_id=None, *, include_bootstrap_secret=False,
                            retained_install_media=False):
    """Run one fixed read-only lifecycle observation against the private runtime."""
    api = _RuntimeWindowsApi(phase=phase, vm_id=vm_id,
                             include_bootstrap_secret=include_bootstrap_secret,
                             retained_install_media=retained_install_media)
    result = _inspect_runtime_budget(api, _WindowsReadOnly(), phase=phase,
                                     include_bootstrap_secret=include_bootstrap_secret)
    if retained_install_media:
        # ACL evidence only; this does not claim to query the VM DVD attachment.
        result["mediaAcl"] = "iso-retained-file"
    return result


def main(argv=None):
    args = sys.argv[1:] if argv is None else argv
    valid_pre_create = args == ["--phase", "pre-create"]
    valid_runtime = (len(args) == 4 and args[0] == "--phase"
                     and args[1] in ("pre-start", "post-start")
                     and args[2] == "--vm-id")
    valid_bootstrap = (len(args) == 5 and args[:2] == ["--phase", "post-start"]
                       and args[2] == "--vm-id" and args[4] == "--include-bootstrap-secret")
    valid_retained = (len(args) == 6 and args[:2] == ["--phase", "post-start"]
                      and args[2] == "--vm-id"
                      and args[4:] == ["--include-bootstrap-secret", "--retained-install-media"])
    if not (valid_pre_create or valid_runtime or valid_bootstrap or valid_retained):
        print(json.dumps({"schema": "coding-agent-runtime-budget/v1",
                          "status": "failed-stopped-no-retry",
                          "error": "fixed-runtime-budget-mode-required"}, sort_keys=True))
        return 2
    phase = args[1]
    vm_id = None if valid_pre_create else args[3]
    try:
        if valid_retained:
            result = validate_runtime_budget(phase, vm_id, include_bootstrap_secret=True,
                                             retained_install_media=True)
        elif valid_bootstrap:
            result = validate_runtime_budget(phase, vm_id, include_bootstrap_secret=True)
        else:
            result = validate_runtime_budget(phase, vm_id)
    except Exception:
        print(json.dumps({"schema": "coding-agent-runtime-budget/v1",
                          "status": "failed-stopped-no-retry",
                          "error": "runtime-budget-validation-failed"}, sort_keys=True))
        return 1
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    sys.exit(main())