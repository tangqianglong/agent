"""Budget-guarded FIRST media preparation, not a VM installer or runtime quota.

Call only after approval and creation of the fixed private four-directory skeleton.
The entire root must contain just those directories and this transaction's ISO;
existing VMs, state, other files, streams, reparse points or partials are rejected.
This deliberately narrow pre-VM profile is NOT a general recursive VM monitor.

All inventory is through held private directory/file handles; no path traversal,
mkdir, deletion, ACL changes, retry or native/network activity occurs on import.
Observations are not reservations or atomic against same-user/admin writers. The
caller must serialize installation and keep the VM off; later VM growth needs its
own lifecycle guard. Allocation/logical byte charges exclude filesystem metadata;
whole-volume caller-free checks and the plan's unallocated margin remain required.
"""
import ctypes as C
import hashlib
import hmac
import json
import math
import os
import re
import sys
import time

from tools.ci.local_runtime_admission import (
    RUNTIME_ROOT, VOLUME_ROOT, RUNTIME_BUDGET_BYTES, RUNTIME_STOP_BYTES, _WindowsReadOnly)
from tools.ci.local_runtime_media import (
    CHUNK_BYTES, UBUNTU_ISO, MediaPin, VerifiedPayload, TOTAL_SECONDS,
    fetch_verified_ubuntu_iso)
from tools.ci.local_runtime_staging import (
    _PrivateWindowsApi, _open_staging, _number, _leaf, DWORD, HANDLE, BOOL)

GIB = 1024**3
ROLE_LIMITS = {"disks": 25 * GIB, "vm": 9 * GIB, "media": 4 * GIB, "state": 4 * GIB}
HOST_RESERVE_BYTES = 12 * GIB
MAX_SCAN_SECONDS = 5.0
MAX_ENTRIES = 64
MAX_PAGES = 4
BUFFER_BYTES = 65536
PARTIAL_LEAF = "ubuntu-24.04.5-live-server-amd64.iso.partial"
FINAL_LEAF = "ubuntu-24.04.5-live-server-amd64.iso"


class PreparationError(RuntimeError):
    """No preparation receipt; leave the single partial/final artifact untouched."""


def _bytes(value):
    if not _number(value, 0, 0x7fffffffffffffff):
        raise PreparationError("invalid budget byte count")
    return value


def _check_capacity(roles, overhead, remaining, available):
    if not isinstance(roles, dict) or set(roles) != set(ROLE_LIMITS):
        raise PreparationError("incomplete role accounting")
    overhead, remaining, available = map(_bytes, (overhead, remaining, available))
    used = overhead + sum(_bytes(value) for value in roles.values())
    projected = used + remaining
    if projected >= RUNTIME_STOP_BYTES:
        raise PreparationError("aggregate runtime stop threshold")
    for role, limit in ROLE_LIMITS.items():
        if roles[role] + (remaining if role == "media" else 0) >= limit:
            raise PreparationError("runtime role stop threshold")
    # The full not-yet-consumed runtime budget remains available to this caller,
    # not merely to the volume. This is a fresh observation, never a reservation.
    required = max(RUNTIME_BUDGET_BYTES - used, remaining) + HOST_RESERVE_BYTES
    if available < required:
        raise PreparationError("caller available space below remaining budget plus host reserve")


class _MediaBudget:
    def __init__(self, api, volume, pin, clock, *, initial_check=True):
        if type(initial_check) is not bool:
            raise PreparationError("invalid initial-check policy")
        self.api, self.volume, self.pin, self.clock = api, volume, pin, clock
        self.handles, self.directories = [], {}
        self.stage = None
        self.started = self._now()
        self.device, self.serial = self._volume_identity()
        try:
            for path in (VOLUME_ROOT, RUNTIME_ROOT, *(RUNTIME_ROOT + "\\" + role for role in ROLE_LIMITS)):
                self._time()
                handle = api.open_directory(path, lock_writes=path != VOLUME_ROOT)
                self.handles.append(handle)
                info = self._describe(handle, path, directory=True)
                if any(info["file_id"] == old[1] for old in self.directories.values()):
                    raise PreparationError("duplicate directory identity")
                self.directories[path] = handle, info["file_id"]
            if initial_check:
                self.check(pin.size)
        except BaseException as error:
            self._cleanup(error)
            raise

    def _now(self):
        value = self.clock()
        if type(value) not in (int, float) or not math.isfinite(value):
            raise PreparationError("invalid preparation clock")
        return value

    def _time(self, scan_start=None):
        now = self._now()
        if (now < self.started or now - self.started >= TOTAL_SECONDS
                or (scan_start is not None and (now < scan_start or now - scan_start >= MAX_SCAN_SECONDS))):
            raise PreparationError("preparation observation deadline exceeded")

    def _volume_identity(self):
        device = self.volume.device("F:")
        filesystem, flags, serial = self.volume.volume(VOLUME_ROOT)
        if (self.volume.drive_type(VOLUME_ROOT) != 3 or filesystem != "NTFS"
                or not _number(flags, 0, 0xffffffff) or not flags & 8 or flags & 0x80000
                or not _number(serial, 0, 0xffffffff) or not isinstance(device, str)
                or re.fullmatch(r"\\Device\\HarddiskVolume[1-9][0-9]*", device) is None):
            raise PreparationError("fixed local NTFS/persistent-ACL identity required")
        return device, serial

    def _describe(self, handle, path, *, directory, identity=None, size=None):
        info = self.api.describe(handle)  # Private API also rechecks the held ACL.
        if (not isinstance(info, dict) or not isinstance(info.get("path"), str)
                or info["path"].lower() != (self.device + path[2:]).lower()
                or not _number(info.get("attributes"), 0, 0xffffffff)
                or info["attributes"] & (0x400 | 0x40)
                or bool(info["attributes"] & 16) != directory
                or type(info.get("volume")) is not int or info["volume"] != self.serial
                or not _number(info.get("file_id"), 1, 0xffffffffffffffff)
                or (identity is not None and identity != info["file_id"])
                or not _number(info.get("size"), 0, 0x7fffffffffffffff)
                or (size is not None and info["size"] != size)
                or not _number(info.get("links"), 1, 0xffffffff)
                or (not directory and info["links"] != 1)):
            raise PreparationError("held runtime identity/type/size/link changed")
        return info

    def _entries(self, path, expected, start):
        rows = self.api.entries(self.directories[path][0], lambda: self._time(start))
        if not isinstance(rows, list) or len(rows) > MAX_ENTRIES:
            raise PreparationError("directory observation bound")
        seen = set()
        for entry in rows:
            name = entry.get("name")
            if not isinstance(name, str) or name not in expected or name in seen:
                raise PreparationError("unexpected runtime entry; first preparation only")
            identity, is_directory = expected[name]
            attrs = entry.get("attributes")
            if (not _number(attrs, 0, 0xffffffff) or attrs & (0x400 | 0x40)
                    or bool(attrs & 16) != is_directory
                    or type(entry.get("file_id")) is not int or entry["file_id"] != identity):
                raise PreparationError("enumerated runtime identity/type changed")
            _bytes(entry.get("size")); _bytes(entry.get("allocated"))
            seen.add(name)
        if seen != set(expected):
            raise PreparationError("missing runtime entry; incomplete accounting")
        self._time(start)

    def check(self, remaining):
        self._time()
        start = self._now()
        remaining = _bytes(remaining)
        expected_remaining = self.pin.size if self.stage is None else self.pin.size - self.stage._written
        if remaining != expected_remaining:
            raise PreparationError("remaining payload does not match held transaction")
        if self._volume_identity() != (self.device, self.serial):
            raise PreparationError("runtime volume mapping changed")
        expected = {RUNTIME_ROOT: {r: (self.directories[RUNTIME_ROOT + "\\" + r][1], True)
                                 for r in ROLE_LIMITS}}
        roles = {}
        overhead = 0
        for path, (handle, identity) in self.directories.items():
            self._time(start)
            self._describe(handle, path, directory=True, identity=identity)
            if path == VOLUME_ROOT: continue  # Never enumerate the drive root.
            charge = _bytes(self.api.usage(handle, directory=True))
            if path == RUNTIME_ROOT:
                overhead = charge
            else:
                role = path.rsplit("\\", 1)[1]
                roles[role] = charge
                expected[path] = {}
        if self.stage is not None:
            s = self.stage
            self._describe(s._file, s.directory + "\\" + s.leaf, directory=False,
                           identity=s._file_id, size=s._written)
            charge = _bytes(self.api.usage(s._file, directory=False))
            if charge < s._written:
                raise PreparationError("stream charge smaller than written payload")
            roles["media"] += charge
            expected[s.directory][s.leaf] = (s._file_id, False)
        # Revalidate the exact namespace around the capacity observation. This is
        # fail-closed change detection, NOT an atomic filesystem snapshot/lock.
        for path, names in expected.items(): self._entries(path, names, start)
        available, total, volume_free = self.volume.space(VOLUME_ROOT)
        if not _bytes(available) <= _bytes(total) or available > _bytes(volume_free):
            raise PreparationError("invalid caller-free observation")
        _check_capacity(roles, overhead, remaining, available)
        for path, names in expected.items(): self._entries(path, names, start)
        for path, (handle, identity) in self.directories.items():
            self._describe(handle, path, directory=True, identity=identity)
        if self._volume_identity() != (self.device, self.serial):
            raise PreparationError("runtime volume mapping changed during observation")
        self._time(start)

    def close(self):
        handles, self.handles = self.handles, []
        failures = []
        for handle in reversed(handles):
            try: self.api.close(handle)
            except Exception as error: failures.append(error)
        if failures:
            raise PreparationError("runtime budget handle release failed") from failures[0]

    def _cleanup(self, primary):
        try: self.close()
        except Exception:
            if primary is None: raise
            primary.add_note("runtime budget handle release also failed")

    def __enter__(self): return self

    def __exit__(self, kind, error, traceback):
        self._cleanup(error)
        return False


def _prepare_media(*, api, volume, pin, fetch, clock=time.monotonic):
    """Injectable integration core; synthetic pins never authorize native use."""
    if not isinstance(pin, MediaPin) or not callable(fetch) or not callable(clock):
        raise PreparationError("invalid preparation inputs")
    with _MediaBudget(api, volume, pin, clock) as budget:
        with _open_staging(directory=RUNTIME_ROOT + r"\media", leaf=PARTIAL_LEAF,
                           pin=pin, device=budget.device, volume_serial=budget.serial,
                           storage_check=budget.check, api=api, clock=clock) as stage:
            budget.stage = stage
            budget.check(pin.size)
            payload = fetch(stage, storage_check=budget.check)
            if not isinstance(payload, VerifiedPayload) or (payload.bytes_written, payload.sha256) != (pin.size, pin.sha256):
                raise PreparationError("fetch did not return the exact pinned payload receipt")
            result = stage.commit(FINAL_LEAF)
            budget.check(0)  # Post-promotion failure leaves file but returns no receipt.
            return result


class _PreparedMediaHandle:
    def __init__(self, handle, file_id, pin):
        self._file = handle
        self._file_id = file_id
        self._written = pin.size
        self.directory = RUNTIME_ROOT + r"\media"
        self.leaf = FINAL_LEAF


def _validate_prepared_media(*, api, volume, pin, clock=time.monotonic):
    """Re-admit and rehash the exact prepared ISO through held private handles."""
    if not isinstance(pin, MediaPin) or not callable(clock):
        raise PreparationError("invalid prepared-media validation inputs")
    with _MediaBudget(api, volume, pin, clock, initial_check=False) as budget:
        media_path = RUNTIME_ROOT + r"\media"
        parent = budget.directories[media_path][0]
        handle = api.open_existing_relative(parent, FINAL_LEAF)
        budget.handles.append(handle)
        info = budget._describe(handle, media_path + "\\" + FINAL_LEAF,
                                directory=False, size=pin.size)
        prepared = _PreparedMediaHandle(handle, info["file_id"], pin)
        budget.stage = prepared
        budget.check(0)

        api.rewind(handle)
        digest = hashlib.sha256()
        read = 0
        while read < pin.size:
            budget._time()
            chunk = api.read(handle, min(CHUNK_BYTES, pin.size - read))
            if not isinstance(chunk, bytes) or not chunk:
                raise PreparationError("prepared media ended before pinned length")
            if len(chunk) > pin.size - read:
                raise PreparationError("prepared media read exceeded pinned length")
            digest.update(chunk)
            read += len(chunk)
        budget._time()
        if api.read(handle, 1) != b"":
            raise PreparationError("prepared media exceeds pinned length")
        observed = digest.hexdigest()
        if not hmac.compare_digest(observed, pin.sha256):
            raise PreparationError("prepared media digest mismatch")
        budget.check(0)
        return {
            "schema": "coding-agent-prepared-media/v1",
            "status": "passed",
            "path": media_path + "\\" + FINAL_LEAF,
            "bytes": pin.size,
            "sha256": pin.sha256,
            "volumeSerial": budget.serial,
            "fileId": info["file_id"],
        }


class _DirectoryInfo(C.Structure):
    _fields_ = [("Next", DWORD), ("Index", DWORD)] + [(name, C.c_int64) for name in (
        "Creation", "Access", "Write", "Change", "Size", "Allocated")] + [
        ("Attributes", DWORD), ("NameLength", DWORD), ("EaSize", DWORD),
        ("ShortLength", C.c_byte), ("ShortName", C.c_uint16 * 12),
        ("Identity", C.c_uint64), ("Name", C.c_uint16 * 1)]


class _StreamInfo(C.Structure):
    _fields_ = [("Next", DWORD), ("NameLength", DWORD), ("Size", C.c_int64),
                ("Allocated", C.c_int64), ("Name", C.c_uint16 * 1)]


class _StandardInfo(C.Structure):
    _fields_ = [("Allocated", C.c_int64), ("Size", C.c_int64), ("Links", DWORD),
                ("DeletePending", C.c_ubyte), ("Directory", C.c_ubyte)]


def _records(raw, kind):
    """Bounded parser for documented 8-byte-aligned variable Windows records."""
    if type(raw) is not bytes or not 0 < len(raw) <= BUFFER_BYTES:
        raise PreparationError("invalid inventory buffer")
    offset, rows = 0, []
    while True:
        if len(rows) >= MAX_ENTRIES or offset + C.sizeof(kind) > len(raw):
            raise PreparationError("inventory record bound")
        record = kind.from_buffer_copy(raw[offset:offset + C.sizeof(kind)])
        length = record.NameLength
        end = offset + kind.Name.offset + length
        if not 0 < length <= 510 or length % 2 or end > len(raw):
            raise PreparationError("invalid inventory name length")
        try: name = raw[offset + kind.Name.offset:end].decode("utf-16-le", errors="strict")
        except UnicodeError as error: raise PreparationError("invalid inventory name encoding") from error
        if "\0" in name:
            raise PreparationError("embedded inventory name terminator")
        rows.append((record, name))
        if record.Next == 0: return rows
        if record.Next % 8 or record.Next < kind.Name.offset + length:
            raise PreparationError("invalid inventory next-record offset")
        offset += record.Next


class _Inventory:
    """Read-only GetFileInformationByHandleEx; no fallback after access errors."""
    def __init__(self, *, kernel=None, last_error=None, clear_error=None):
        if C.sizeof(HANDLE) != 8:
            raise PreparationError("only reviewed 64-bit Windows inventory ABI is supported")
        if kernel is None:
            if os.name != "nt": raise PreparationError("native inventory requires Windows")
            kernel = C.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
        self.query = kernel.GetFileInformationByHandleEx
        self.query.argtypes, self.query.restype = [HANDLE, C.c_int, C.c_void_p, DWORD], BOOL
        self.error = last_error if last_error is not None else C.get_last_error
        self.clear = clear_error if clear_error is not None else lambda: C.set_last_error(0)

    def entries(self, handle, check_time):
        result, seen = [], set()
        count = 0
        for page in range(MAX_PAGES):
            check_time()
            buffer = C.create_string_buffer(BUFFER_BYTES)
            self.clear()
            ok = self.query(handle, 11 if page == 0 else 10, buffer, len(buffer))
            if not ok:
                code = self.error()
                if code == 18: return result  # ERROR_NO_MORE_FILES, not access failure.
                raise PreparationError(f"directory inventory failed (winerror={code}); no retry")
            for row, name in _records(buffer.raw, _DirectoryInfo):
                count += 1
                if count > MAX_ENTRIES or name in seen:
                    raise PreparationError("duplicate or oversized directory inventory")
                seen.add(name)
                if (row.Attributes & (0x400 | 0x40) or row.Identity == 0
                        or row.Size < 0 or row.Allocated < 0):
                    raise PreparationError("unsafe directory entry metadata")
                if name in (".", ".."):
                    if not row.Attributes & 16: raise PreparationError("invalid dot directory entry")
                    continue
                _leaf(name)
                result.append(dict(name=name, attributes=row.Attributes, file_id=row.Identity,
                                   size=row.Size, allocated=row.Allocated))
            check_time()
        raise PreparationError("directory inventory page limit; incomplete snapshot")

    def usage(self, handle, *, directory):
        standard = _StandardInfo()
        self.clear()
        if not self.query(handle, 1, C.byref(standard), C.sizeof(standard)):
            raise PreparationError(f"standard inventory failed (winerror={self.error()})")
        if (standard.DeletePending != 0 or standard.Directory not in (0, 1)
                or bool(standard.Directory) != directory or standard.Links == 0
                or (not directory and standard.Links != 1)):
            raise PreparationError("standard inventory type/delete/link rejected")
        charge = max(_bytes(standard.Size), _bytes(standard.Allocated))
        buffer = C.create_string_buffer(BUFFER_BYTES)
        self.clear()  # EOF below must belong to this call, not a stale last error.
        ok = self.query(handle, 7, buffer, len(buffer))
        code = self.error()
        # FileStreamInfo reports an object with no data streams as
        # ERROR_HANDLE_EOF. Windows can return FALSE with that code for an
        # empty directory, so admit only the type already pinned as a directory.
        if code == 38:
            if directory: return charge
            raise PreparationError("regular payload is missing its unnamed data stream")
        if not ok:
            raise PreparationError(f"stream inventory failed (winerror={code}); no retry")
        rows = _records(buffer.raw, _StreamInfo)
        # No metadata/alternate stream is part of this pre-VM profile. An ADS
        # cannot be hidden behind a small directory entry or zero-length file.
        if len(rows) != 1 or rows[0][1] != "::$DATA" or directory:
            raise PreparationError("unexpected runtime data stream")
        stream = rows[0][0]
        if stream.Size != standard.Size:
            raise PreparationError("stream size changed during observation")
        return max(charge, _bytes(stream.Size), _bytes(stream.Allocated))


class _MediaWindowsApi(_PrivateWindowsApi):
    def __init__(self, *, kernel=None, ntdll=None, security=None, inventory=None):
        super().__init__(kernel=kernel, ntdll=ntdll, security=security, exact_directories=True)
        self.inventory = inventory if inventory is not None else _Inventory(kernel=kernel)

    def open_directory(self, path, *, lock_writes):
        if not lock_writes: return super().open_directory(path, lock_writes=False)
        # Existing-only, OPEN_REPARSE_POINT + BACKUP_SEMANTICS, deny write/delete;
        # FILE_LIST_DIRECTORY added only to the private held inventory targets.
        handle = self._create(path, 0x200a1, 1, None, 3, 0x2200000, None)
        if handle in (None, 0, C.c_void_p(-1).value):
            self._require(False, "CreateFileW(private inventory directory)")
        return self._admit(handle, directory=True)

    def entries(self, handle, check_time):
        if self._private_handles.get(handle) is not True:
            raise PreparationError("private directory handle required for inventory")
        return self.inventory.entries(handle, check_time)

    def usage(self, handle, *, directory):
        if self._private_handles.get(handle) is not directory:
            raise PreparationError("private handle required for stream accounting")
        return self.inventory.usage(handle, directory=directory)


def prepare_ubuntu_media():
    """Explicit, fixed-scope entry; approval/private skeleton must already exist.

    Never call for an existing VM or populated runtime. This function does not
    grant permission to download, create a VM or change host configuration.
    """
    return _prepare_media(api=_MediaWindowsApi(), volume=_WindowsReadOnly(),
                          pin=UBUNTU_ISO, fetch=fetch_verified_ubuntu_iso)


def validate_prepared_ubuntu_media():
    """Read-only VM-consumption gate for the fixed, already prepared ISO."""
    return _validate_prepared_media(api=_MediaWindowsApi(), volume=_WindowsReadOnly(),
                                    pin=UBUNTU_ISO)


def main(argv=None):
    args = sys.argv[1:] if argv is None else argv
    if args != ["--validate-prepared-for-vm"]:
        print(json.dumps({"schema": "coding-agent-prepared-media/v1",
                          "status": "failed-stopped-no-retry",
                          "error": "fixed-validation-mode-required"}, sort_keys=True))
        return 2
    try:
        result = validate_prepared_ubuntu_media()
    except Exception:
        # Do not expose provider paths, ACLs, SIDs, native errors or file contents.
        print(json.dumps({"schema": "coding-agent-prepared-media/v1",
                          "status": "failed-stopped-no-retry",
                          "error": "prepared-media-validation-failed"}, sort_keys=True))
        return 1
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    sys.exit(main())
