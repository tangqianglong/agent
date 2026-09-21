"""Exclusive, handle-relative Windows media staging; not a bootstrap installer.

Only existing directories are opened. The caller owns authorization, private-root
ACL setup, volume admission and a live capacity guard. The public factory checks
private directory and child-file ACLs on their held handles. No mkdir,
delete, retry, privilege change, network access or DLL loading occurs on import.
A receipt covers a reread digest and no-overwrite rename while the file is held;
it is not proof of power-loss durability or protection after the handle closes.

Native contracts: Microsoft NtCreateFile, NtSetInformationFile and
GetFinalPathNameByHandleW. Payloads never use an absolute writable CreateFile path.
"""
from contextlib import contextmanager
import ctypes as C
from dataclasses import dataclass
import hashlib
import hmac
import math
import os
import re
import time

from tools.ci.local_runtime_media import CHUNK_BYTES, MediaPin, TOTAL_SECONDS, UBUNTU_ISO
from tools.ci.local_runtime_acl import SecurityPolicyError, _WindowsSecurityApi


class StagingError(RuntimeError):
    """Failed staging must not be consumed or silently resumed."""


@dataclass(frozen=True)
class StagingReceipt:
    path: str
    bytes_written: int
    sha256: str
    volume_serial: int
    file_id: int


def _leaf(value):
    # Deliberately narrower than Windows names: no ADS, device, Unicode alias,
    # separator, trailing dot/space, wildcard or extended-path namespace.
    if (not isinstance(value, str)
            or re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._ -]{0,119}", value) is None
            or value[-1] in ". "
            or value.split(".")[0].upper() in {
                "CON", "PRN", "AUX", "NUL", *[f"COM{i}" for i in range(1, 10)],
                *[f"LPT{i}" for i in range(1, 10)]}):
        raise StagingError("invalid canonical staging leaf")
    return value


def _paths(directory):
    if (not isinstance(directory, str) or not directory.startswith("F:\\")
            or len(directory) > 240):
        raise StagingError("staging requires an explicit canonical F: directory")
    parts = directory[3:].split("\\")
    for part in parts:
        _leaf(part)
    return ["F:\\"] + ["F:\\" + "\\".join(parts[:i]) for i in range(1, len(parts) + 1)]


def _number(value, minimum, maximum):
    return type(value) is int and minimum <= value <= maximum


class _Staging:
    """Single-owner/single-thread state machine, with terminal errors."""

    def __init__(self, directory, leaf, pin, device, volume, storage, api, clock, start):
        self.directory, self.leaf, self.pin = directory, leaf, pin
        self.device, self.volume, self.storage = device, volume, storage
        self.api, self.clock, self.deadline = api, clock, start + TOTAL_SECONDS
        self._handles, self._directories = [], []
        self._file, self._file_id = None, None
        self._written, self._state = 0, "opening"

    def _time(self):
        now = self.clock()
        if (type(now) not in (int, float) or not math.isfinite(now)
                or now >= self.deadline):
            raise StagingError("staging between-operation deadline exceeded or invalid")

    def _call(self, name, *args, **kwargs):
        self._time()
        return getattr(self.api, name)(*args, **kwargs)

    def _capacity(self):
        self._time()
        self.storage(self.pin.size - self._written)
        self._time()

    def _describe(self, handle, expected_path, *, directory, file_id=None, size=None):
        item = self._call("describe", handle)
        if (not isinstance(item, dict) or not isinstance(item.get("path"), str)
                or item["path"].lower() != expected_path.lower()
                or not _number(item.get("attributes"), 0, 0xffffffff)
                or item["attributes"] & (0x400 | 0x40)  # reparse or device
                or bool(item["attributes"] & 0x10) != directory
                or type(item.get("volume")) is not int or item["volume"] != self.volume
                or not _number(item.get("file_id"), 1, 0xffffffffffffffff)
                or (file_id is not None and item["file_id"] != file_id)
                or not _number(item.get("size"), 0, 0x7fffffffffffffff)
                or (size is not None and item["size"] != size)
                or not _number(item.get("links"), 1, 0xffffffff)
                or (not directory and item["links"] != 1)):
            raise StagingError("staging handle identity/type/size/link contract failed")
        return item

    def _check_directories(self):
        for handle, identity, path in self._directories:
            self._describe(handle, path, directory=True, file_id=identity)

    def _check_file(self):
        self._check_directories()
        self._describe(self._file, self.device + self.directory[2:] + "\\" + self.leaf,
                       directory=False, file_id=self._file_id, size=self._written)

    @contextmanager
    def _operation(self):
        try:
            if self._state != "open":
                raise StagingError("staging is not open for mutation or acceptance")
            self._time()
            yield
            self._time()
        except Exception as error:
            if self._state != "closed":
                self._state = "failed"
            if isinstance(error, StagingError):
                raise
            raise StagingError("staging operation failed; no retry or acceptance") from error

    def write(self, chunk):
        with self._operation():
            if (type(chunk) is not bytes or not 0 < len(chunk) <= CHUNK_BYTES
                    or len(chunk) > self.pin.size - self._written):
                raise StagingError("invalid, empty or oversized staging chunk")
            self._capacity()
            self._check_file()
            count = self._call("write", self._file, chunk)
            if type(count) is not int or count != len(chunk):
                raise StagingError("short or invalid native staging write")
            self._written += count
            self._check_file()
            return count

    def flush(self):
        with self._operation():
            self._capacity()
            self._check_file()
            self._call("flush", self._file)

    def commit(self, final_leaf):
        with self._operation():
            _leaf(final_leaf)
            if final_leaf.lower() == self.leaf.lower():
                raise StagingError("final name must differ from the partial name")
            if self._written != self.pin.size:
                raise StagingError("staging payload length does not match the pin")
            self._capacity()
            self._check_file()
            self._call("flush", self._file)
            self._call("rewind", self._file)
            digest, remaining = hashlib.sha256(), self.pin.size
            while remaining:
                count = min(CHUNK_BYTES, remaining)
                chunk = self._call("read", self._file, count)
                if type(chunk) is not bytes or not 0 < len(chunk) <= count:
                    raise StagingError("short, oversized or invalid staging reread")
                digest.update(chunk)
                remaining -= len(chunk)
            if self._call("read", self._file, 1) != b"":
                raise StagingError("unexpected bytes after pinned staging payload")
            if not hmac.compare_digest(digest.hexdigest(), self.pin.sha256):
                raise StagingError("reread staging SHA256 does not match the pin")
            self._capacity()
            self._check_file()
            self._call("rename_relative", self._file, self._directories[-1][0], final_leaf)
            # A failure after this point may leave the final name, but never a
            # receipt. No rollback/delete/retry is attempted by this component.
            self.leaf = final_leaf
            self._call("flush", self._file)
            self._check_file()
            self._state = "committed"
            return StagingReceipt(self.directory + "\\" + final_leaf, self._written,
                                  digest.hexdigest(), self.volume, self._file_id)

    def close(self):
        if self._state == "closed":
            return
        self._state = "closed"
        handles, self._handles = self._handles, []
        failures = []
        for handle in reversed(handles):
            try:
                self.api.close(handle)  # Never block resource release on deadline.
            except Exception as error:
                failures.append(error)
        if failures:
            raise StagingError(f"staging close failed for {len(failures)} handles") from failures[0]

    def __enter__(self):
        if self._state != "open":
            raise StagingError("cannot enter a closed or failed staging handle")
        return self

    def __exit__(self, kind, error, traceback):
        try:
            self.close()
        except Exception as close_error:
            if error is None:
                raise
            error.add_note(f"staging close failure: {close_error}")
        return False


def _open_staging(*, directory, leaf, pin, device, volume_serial, storage_check,
                  api, clock=time.monotonic):
    """Injectable core; small test pins never authorize real runtime deployment."""
    paths = _paths(directory)
    _leaf(leaf)
    if (not isinstance(pin, MediaPin) or not callable(storage_check) or not callable(clock)
            or not _number(volume_serial, 0, 0xffffffff) or not isinstance(device, str)
            or re.fullmatch(r"\\Device\\HarddiskVolume[1-9][0-9]*", device) is None):
        raise StagingError("explicit media pin, storage guard and volume identity required")
    start = clock()
    if type(start) not in (int, float) or not math.isfinite(start):
        raise StagingError("invalid staging clock")
    stage = _Staging(directory, leaf, pin, device, volume_serial, storage_check, api, clock, start)
    try:
        stage._capacity()
        for path in paths:
            handle = stage._call("open_directory", path, lock_writes=(path == directory))
            stage._handles.append(handle)
            description = stage._describe(handle, device + path[2:], directory=True)
            stage._directories.append((handle, description["file_id"], device + path[2:]))
        stage._capacity()
        stage._check_directories()
        stage._file = stage._call("create_relative", stage._directories[-1][0], leaf)
        stage._handles.append(stage._file)
        description = stage._describe(stage._file, device + directory[2:] + "\\" + leaf,
                                      directory=False, size=0)
        stage._file_id = description["file_id"]
        stage._time()
        stage._state = "open"
        return stage
    except BaseException as error:
        try:
            stage.close()
        except Exception as close_error:
            error.add_note(f"staging close failure: {close_error}")
        if not isinstance(error, Exception) or isinstance(error, StagingError):
            raise
        raise StagingError("cannot open staging; no fallback or retry") from error


# Fixed-width ABI types: these declarations can be checked without loading DLLs.
DWORD, HANDLE, BOOL = C.c_uint32, C.c_void_p, C.c_int32


class _UnicodeString(C.Structure):
    _fields_ = [("Length", C.c_uint16), ("MaximumLength", C.c_uint16), ("Buffer", C.c_void_p)]


class _ObjectAttributes(C.Structure):
    _fields_ = [("Length", DWORD), ("RootDirectory", HANDLE),
                ("ObjectName", C.POINTER(_UnicodeString)), ("Attributes", DWORD),
                ("SecurityDescriptor", C.c_void_p), ("SecurityQualityOfService", C.c_void_p)]


class _IoStatusValue(C.Union):
    _fields_ = [("Status", C.c_int32), ("Pointer", C.c_void_p)]


class _IoStatus(C.Structure):
    _anonymous_ = ("Value",)
    _fields_ = [("Value", _IoStatusValue), ("Information", C.c_size_t)]


class _FileTime(C.Structure):
    _fields_ = [("Low", DWORD), ("High", DWORD)]


class _FileInformation(C.Structure):
    _fields_ = [("Attributes", DWORD), ("Creation", _FileTime), ("Access", _FileTime),
                ("Write", _FileTime), ("Volume", DWORD), ("SizeHigh", DWORD),
                ("SizeLow", DWORD), ("Links", DWORD), ("IndexHigh", DWORD), ("IndexLow", DWORD)]


class _RenameInfo(C.Structure):
    # Union of BOOLEAN ReplaceIfExists / DWORD Flags occupies four bytes; zero
    # means no replace. Native WCHAR is always UTF-16 even on a non-Windows test host.
    _fields_ = [("Flags", DWORD), ("RootDirectory", HANDLE), ("FileNameLength", DWORD),
                ("FileName", C.c_uint16 * 1)]


class _WindowsApi:
    def __init__(self, *, kernel=None, ntdll=None, read_security=False):
        if C.sizeof(HANDLE) != 8:
            raise StagingError("only the reviewed 64-bit Windows ABI is supported")
        if kernel is None or ntdll is None:
            if os.name != "nt":
                raise StagingError("native staging requires Windows")
            # System32-only search; do not load DLLs from a writable working directory.
            kernel = C.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
            ntdll = C.WinDLL("ntdll.dll", use_last_error=True, winmode=0x800)
        def bind(dll, name, result, args):
            function = getattr(dll, name)
            function.restype, function.argtypes = result, args
            return function
        self._security_access = 0x20000 if read_security else 0  # READ_CONTROL only.
        P = C.POINTER
        self._create = bind(kernel, "CreateFileW", HANDLE,
                            [C.c_wchar_p, DWORD, DWORD, C.c_void_p, DWORD, DWORD, HANDLE])
        self._describe = bind(kernel, "GetFileInformationByHandle", BOOL, [HANDLE, P(_FileInformation)])
        self._type = bind(kernel, "GetFileType", DWORD, [HANDLE])
        self._path = bind(kernel, "GetFinalPathNameByHandleW", DWORD,
                          [HANDLE, C.c_wchar_p, DWORD, DWORD])
        self._write = bind(kernel, "WriteFile", BOOL, [HANDLE, C.c_void_p, DWORD, P(DWORD), C.c_void_p])
        self._read = bind(kernel, "ReadFile", BOOL, [HANDLE, C.c_void_p, DWORD, P(DWORD), C.c_void_p])
        self._flush = bind(kernel, "FlushFileBuffers", BOOL, [HANDLE])
        self._seek = bind(kernel, "SetFilePointerEx", BOOL, [HANDLE, C.c_int64, P(C.c_int64), DWORD])
        self._rename = bind(ntdll, "NtSetInformationFile", C.c_int32,
                            [HANDLE, P(_IoStatus), C.c_void_p, DWORD, C.c_int])
        self._close = bind(kernel, "CloseHandle", BOOL, [HANDLE])
        self._ntcreate = bind(ntdll, "NtCreateFile", C.c_int32,
                              [P(HANDLE), DWORD, P(_ObjectAttributes), P(_IoStatus),
                               P(C.c_int64), DWORD, DWORD, DWORD, DWORD, C.c_void_p, DWORD])

    @staticmethod
    def _require(result, operation):
        if not result:
            code = C.get_last_error() if os.name == "nt" else 0
            raise OSError(code, operation + " failed; no retry")

    def open_directory(self, path, *, lock_writes):
        access = 0xa0 | (self._security_access if lock_writes else 0)
        handle = self._create(path, access, 1 if lock_writes else 3, None, 3,
                              0x02000000 | 0x00200000, None)
        if handle in (None, 0, C.c_void_p(-1).value):
            self._require(False, "CreateFileW(directory)")
        return handle

    def describe(self, handle):
        if self._type(handle) != 1:  # FILE_TYPE_DISK, not a pipe/device.
            raise StagingError("staging handle is not a disk file")
        info = _FileInformation()
        self._require(self._describe(handle, C.byref(info)), "GetFileInformationByHandle")
        path = C.create_unicode_buffer(32768)
        length = self._path(handle, path, len(path), 2)  # normalized VOLUME_NAME_NT
        self._require(length, "GetFinalPathNameByHandleW")
        if length >= len(path):
            raise StagingError("canonical handle path exceeds fixed buffer")
        return dict(path=path.value, attributes=info.Attributes, volume=info.Volume,
                    file_id=(info.IndexHigh << 32) | info.IndexLow,
                    size=(info.SizeHigh << 32) | info.SizeLow, links=info.Links)

    def create_relative(self, parent, leaf):
        _leaf(leaf)
        encoded = leaf.encode("utf-16-le")
        name_bytes = C.create_string_buffer(encoded + b"\0\0")
        name = _UnicodeString(len(encoded), len(encoded) + 2, C.addressof(name_bytes))
        attrs = _ObjectAttributes(C.sizeof(_ObjectAttributes), parent, C.pointer(name),
                                  0x40 | 0x1000, None, None)  # CASE_INSENSITIVE / DONT_REPARSE
        handle, status = HANDLE(), _IoStatus()
        result = self._ntcreate(C.byref(handle), 0x110083 | self._security_access,
                                C.byref(attrs), C.byref(status), None, 0x80, 0,
                                2, 0x40 | 0x20 | 0x00200000, None, 0)
        # FILE_CREATE, no sharing, NON_DIRECTORY, synchronous, OPEN_REPARSE_POINT.
        if result != 0:
            raise StagingError(f"NtCreateFile failed: NTSTATUS=0x{result & 0xffffffff:08x}; no retry")
        if handle.value in (None, 0, C.c_void_p(-1).value):
            raise StagingError("NtCreateFile returned an invalid handle")
        if status.Status != 0 or status.Information != 2:  # FILE_CREATED, never OPENED.
            error = StagingError("NtCreateFile did not report a new synchronous file")
            try:
                self.close(handle.value)
            except Exception as close_error:
                error.add_note(f"staging close failure: {close_error}")
            raise error
        return handle.value

    def open_existing_relative(self, parent, leaf):
        _leaf(leaf)
        encoded = leaf.encode("utf-16-le")
        name_bytes = C.create_string_buffer(encoded + b"\0\0")
        name = _UnicodeString(len(encoded), len(encoded) + 2, C.addressof(name_bytes))
        attrs = _ObjectAttributes(C.sizeof(_ObjectAttributes), parent, C.pointer(name),
                                  0x40 | 0x1000, None, None)
        handle, status = HANDLE(), _IoStatus()
        result = self._ntcreate(C.byref(handle), 0x100081 | self._security_access,
                                C.byref(attrs), C.byref(status), None, 0x80, 1,
                                1, 0x40 | 0x20 | 0x00200000, None, 0)
        # FILE_OPEN with read-only access/share-read. The held parent denies new
        # write/delete opens; OPEN_REPARSE_POINT and DONT_REPARSE forbid traversal.
        if result != 0:
            raise StagingError(f"NtCreateFile(existing) failed: "
                               f"NTSTATUS=0x{result & 0xffffffff:08x}; no retry")
        if handle.value in (None, 0, C.c_void_p(-1).value):
            raise StagingError("NtCreateFile(existing) returned an invalid handle")
        if status.Status != 0 or status.Information != 1:  # FILE_OPENED only.
            error = StagingError("NtCreateFile did not report an existing synchronous file")
            try:
                self.close(handle.value)
            except Exception as close_error:
                error.add_note(f"existing media close failure: {close_error}")
            raise error
        return handle.value

    def write(self, handle, chunk):
        buffer, written = C.create_string_buffer(chunk), DWORD()
        self._require(self._write(handle, buffer, len(chunk), C.byref(written), None), "WriteFile")
        return written.value

    def read(self, handle, count):
        if not _number(count, 1, CHUNK_BYTES):
            raise StagingError("invalid native read bound")
        buffer, actual = C.create_string_buffer(count), DWORD()
        self._require(self._read(handle, buffer, count, C.byref(actual), None), "ReadFile")
        if actual.value > count:
            raise StagingError("native read exceeded supplied buffer")
        return buffer.raw[:actual.value]

    def flush(self, handle):
        self._require(self._flush(handle), "FlushFileBuffers")

    def rewind(self, handle):
        position = C.c_int64()
        self._require(self._seek(handle, 0, C.byref(position), 0), "SetFilePointerEx")
        if position.value != 0:
            raise StagingError("native rewind did not reach zero")

    def rename_relative(self, handle, parent, leaf):
        _leaf(leaf)
        encoded = leaf.encode("utf-16-le")
        length = max(C.sizeof(_RenameInfo), _RenameInfo.FileName.offset + len(encoded) + 2)
        buffer = C.create_string_buffer(length)
        info = _RenameInfo.from_buffer(buffer)
        # The caller has validated and still holds `parent` with deny-write /
        # deny-delete sharing, and the file is exclusive. NULL + a simple leaf
        # is the documented *same-directory* form: resolution uses this file's
        # current parent, not the process working directory or a DOS drive.
        # Supplying RootDirectory here would make the I/O manager open a write
        # target and conflict with our own lock (observed STATUS_SHARING_VIOLATION).
        # Keep the lock; never retry with weaker sharing or an absolute path.
        info.Flags, info.RootDirectory, info.FileNameLength = 0, None, len(encoded)
        C.memmove(C.addressof(buffer) + _RenameInfo.FileName.offset, encoded, len(encoded))
        status = _IoStatus()
        result = self._rename(handle, C.byref(status), buffer, length, 10)
        # Use the documented NT handle-relative contract directly. On the
        # observed host the Win32 adapter rejected this buffer with error 87.
        # There is no runtime retry, absolute-path or less-restrictive fallback.
        if result != 0 or status.Status != 0:
            raise StagingError(f"NtSetInformationFile(rename) failed: "
                               f"NTSTATUS=0x{result & 0xffffffff:08x}, "
                               f"IOSTATUS=0x{status.Status & 0xffffffff:08x}; no retry")

    def close(self, handle):
        self._require(self._close(handle), "CloseHandle")


class _PrivateWindowsApi(_WindowsApi):
    """ACL admission on exactly the handles used by staging, before payload writes."""

    def __init__(self, *, kernel=None, ntdll=None, security=None, exact_directories=False):
        if type(exact_directories) is not bool:
            raise SecurityPolicyError("exact_directory_policy_invalid")
        super().__init__(kernel=kernel, ntdll=ntdll, read_security=True)
        self._security = security if security is not None else _WindowsSecurityApi()
        self._exact_directories = exact_directories
        self._private_handles = {}

    def _check_directory(self, handle):
        if self._exact_directories:
            return self._security.check_exact_runtime_directory(handle)
        return self._security.check_private(handle, require_protected=True)

    def _admit(self, handle, *, directory):
        try:
            if directory:
                self._check_directory(handle)
            else:
                self._security.check_private(handle, require_protected=False)
        except BaseException as error:
            try:
                self.close(handle)
            except Exception:
                error.add_note("private staging handle cleanup failed")
            raise
        self._private_handles[handle] = directory
        return handle

    def open_directory(self, path, *, lock_writes):
        handle = super().open_directory(path, lock_writes=lock_writes)
        if lock_writes:
            return self._admit(handle, directory=True)
        return handle

    def create_relative(self, parent, leaf):
        if self._private_handles.get(parent) is not True:
            raise SecurityPolicyError("private_parent_required")
        self._check_directory(parent)
        handle = super().create_relative(parent, leaf)
        # The new file is empty and exclusive. Reject unsafe inheritance before
        # any payload; leave no acceptance receipt and do not delete on failure.
        return self._admit(handle, directory=False)

    def open_existing_relative(self, parent, leaf):
        if self._private_handles.get(parent) is not True:
            raise SecurityPolicyError("private_parent_required")
        self._check_directory(parent)
        handle = super().open_existing_relative(parent, leaf)
        return self._admit(handle, directory=False)

    def describe(self, handle):
        result = super().describe(handle)
        if handle in self._private_handles:
            if self._private_handles[handle]:
                self._check_directory(handle)
            else:
                self._security.check_private(handle, require_protected=False)
        return result

    def close(self, handle):
        try:
            super().close(handle)
        finally:
            self._private_handles.pop(handle, None)


def open_media_staging(*, directory, leaf, device, volume_serial, storage_check):
    """Open fixed Ubuntu media staging with mandatory held-handle private ACL checks.

    The explicit callback must raise on capacity/policy failure before creation,
    each write/flush and promotion. It receives the still-required payload bytes.
    No runtime authorization or free-space reservation is inferred here.
    """
    return _open_staging(directory=directory, leaf=leaf, pin=UBUNTU_ISO, device=device,
                         volume_serial=volume_serial, storage_check=storage_check, api=_PrivateWindowsApi())
