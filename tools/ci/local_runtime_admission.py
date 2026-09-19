"""Read-only, fixed-scope prerequisites for DELIVERY_PLAN 3.3.3's proposed VM.

Run with ``python -B -m tools.ci.local_runtime_admission``; no arguments.
Only six read-only Windows APIs are bound. No UAC, filesystem writes, network,
service/VM queries, directory enumeration, deletion, installation or fallback.
Importing this module does not load a native library or inspect the host.

Passing is NOT authorization, reservation, an ACL/write test, or race-free file
admission. A future authorized bootstrap must independently create/hold safe
handles, enforce storage growth, flush durably and promote without overwrite.
Neither absence nor capacity may be reused as a guarantee for a later write.
The duration check rejects slow observations; it is not an API/process timeout.
"""
import ctypes
import datetime
import json
import math
import re
import sys
import time


RUNTIME_ROOT = r"F:\kakou-agent-runtime"
VOLUME_ROOT = "F:\\"
RUNTIME_BUDGET_BYTES = 44 * 1024**3
RUNTIME_STOP_BYTES = 40 * 1024**3
MIN_DISK_AVAILABLE_BYTES = RUNTIME_BUDGET_BYTES + 12 * 1024**3
MIN_PHYSICAL_AVAILABLE_BYTES = 12 * 1024**3
MAX_OBSERVATION_SECONDS = 5.0


class AdmissionError(RuntimeError):
    """The bounded observation must not produce a passing receipt."""


def _uint(value, bits, name):
    if type(value) is not int or not 0 <= value < 2**bits:
        raise AdmissionError(f"invalid {name}")
    return value


def _identity(api):
    drive_type = api.drive_type(VOLUME_ROOT)
    if type(drive_type) is not int or drive_type != 3:
        raise AdmissionError("runtime volume must be a fixed local drive")
    device = api.device("F:")
    if not isinstance(device, str) or re.fullmatch(r"\\Device\\HarddiskVolume[1-9][0-9]*", device) is None:
        raise AdmissionError("runtime volume mapping is substituted, remote or unknown")
    attrs = api.attributes(VOLUME_ROOT)
    _uint(attrs, 32, "volume root attributes")
    if not attrs & 0x10 or attrs & 0x400:
        raise AdmissionError("volume root is not a plain directory")
    target = api.attributes(RUNTIME_ROOT)
    if target is not None:
        raise AdmissionError("runtime target already exists; do not inspect or adopt it")
    filesystem, flags, serial = api.volume(VOLUME_ROOT)
    _uint(flags, 32, "volume flags")
    _uint(serial, 32, "volume serial")
    # FILE_PERSISTENT_ACLS and FILE_READ_ONLY_VOLUME. Capability is not an ACL audit.
    if filesystem != "NTFS" or not flags & 0x8 or flags & 0x80000:
        raise AdmissionError("NTFS with persistent ACLs and a writable volume is required")
    return device, filesystem, flags, serial, attrs


def _inspect(api, *, clock=time.monotonic):
    start = clock()
    if type(start) not in (int, float) or not math.isfinite(start):
        raise AdmissionError("invalid observation clock")
    identity = _identity(api)
    available, total_for_caller, total_free = api.space(VOLUME_ROOT)
    for name, value in (("caller available disk bytes", available),
                        ("caller total disk bytes", total_for_caller),
                        ("volume free disk bytes", total_free)):
        _uint(value, 64, name)
    # lpFreeBytesAvailableToCaller accounts for quotas; whole-volume free space
    # is not the amount this account may write. total_free may exceed its quota.
    if available > total_for_caller or available > total_free:
        raise AdmissionError("inconsistent disk capacity observation")
    if available < MIN_DISK_AVAILABLE_BYTES:
        raise AdmissionError("insufficient caller-available disk capacity for budget plus host reserve")
    physical_total, physical_available = api.memory()
    _uint(physical_total, 64, "total physical bytes")
    _uint(physical_available, 64, "available physical bytes")
    if physical_available > physical_total or physical_available < MIN_PHYSICAL_AVAILABLE_BYTES:
        raise AdmissionError("insufficient or inconsistent available physical memory")
    if _identity(api) != identity:
        raise AdmissionError("runtime volume identity changed during observation")
    end = clock()
    if (type(end) not in (int, float) or not math.isfinite(end)
            or not 0 <= end - start <= MAX_OBSERVATION_SECONDS):
        raise AdmissionError("observation window exceeded or clock invalid")
    return {
        "schema": "coding-agent-runtime-prerequisites/v1",
        "status": "readonly-prerequisites-passed",
        "bootstrapAuthorized": False,
        "resourcesReserved": False,
        "filesystemWriteSafetyVerified": False,
        "observedUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
        "elapsedSeconds": end - start,
        "runtimeRoot": RUNTIME_ROOT,
        "runtimeRootAbsent": True,
        "volumeDevice": identity[0],
        "filesystem": identity[1],
        "volumeFlags": identity[2],
        "volumeSerial": identity[3],
        "freeBytesAvailableToCaller": available,
        "totalBytesAvailableToCaller": total_for_caller,
        "freeBytesOnVolume": total_free,
        "availablePhysicalBytes": physical_available,
        "totalPhysicalBytes": physical_total,
        "proposedRuntimeBudgetBytes": RUNTIME_BUDGET_BYTES,
        "proposedRuntimeStopBytes": RUNTIME_STOP_BYTES,
        "minimumDiskAvailableBytes": MIN_DISK_AVAILABLE_BYTES,
        "minimumPhysicalAvailableBytes": MIN_PHYSICAL_AVAILABLE_BYTES,
    }


class _MemoryStatus(ctypes.Structure):
    _fields_ = [("dwLength", ctypes.c_uint32), ("dwMemoryLoad", ctypes.c_uint32)] + [
        (name, ctypes.c_uint64) for name in (
            "ullTotalPhys", "ullAvailPhys", "ullTotalPageFile", "ullAvailPageFile",
            "ullTotalVirtual", "ullAvailVirtual", "ullAvailExtendedVirtual")]


class _WindowsReadOnly:
    def __init__(self):
        if sys.platform != "win32":
            raise AdmissionError("this read-only probe requires the existing Windows host")
        dll = ctypes.WinDLL("kernel32", use_last_error=True)
        u32, u64, text = ctypes.c_uint32, ctypes.c_uint64, ctypes.c_wchar_p
        p32, p64 = ctypes.POINTER(u32), ctypes.POINTER(u64)
        specs = {
            "GetDriveTypeW": ([text], u32),
            "QueryDosDeviceW": ([text, text, u32], u32),
            "GetFileAttributesW": ([text], u32),
            "GetVolumeInformationW": ([text, text, u32, p32, p32, p32, text, u32], ctypes.c_int32),
            "GetDiskFreeSpaceExW": ([text, p64, p64, p64], ctypes.c_int32),
            "GlobalMemoryStatusEx": ([ctypes.POINTER(_MemoryStatus)], ctypes.c_int32),
        }
        self._api = {}
        for name, (args, result) in specs.items():
            function = getattr(dll, name)
            function.argtypes, function.restype = args, result
            self._api[name] = function

    @staticmethod
    def _error(name):
        # Do not format/echo arbitrary system strings or retry through another API.
        return AdmissionError(f"{name} failed (winerror={ctypes.get_last_error()})")

    def drive_type(self, root):
        return self._api["GetDriveTypeW"](root)

    def device(self, drive):
        buffer = ctypes.create_unicode_buffer(4096)
        size = self._api["QueryDosDeviceW"](drive, buffer, len(buffer))
        if size == 0:
            raise self._error("QueryDosDeviceW")
        if not 2 <= size <= len(buffer):
            raise AdmissionError("invalid device mapping length")
        text = buffer[:size]
        if not text.endswith("\0\0") or not text.split("\0", 1)[0]:
            raise AdmissionError("invalid device mapping terminator")
        # The API documents the first entry as the current mapping; trailing
        # entries can be prior undeleted mappings and must not replace it.
        return text.split("\0", 1)[0]

    def attributes(self, path):
        result = self._api["GetFileAttributesW"](path)
        if result == 0xffffffff:
            code = ctypes.get_last_error()
            if code == 2:  # Only ERROR_FILE_NOT_FOUND. Access denied/path missing != absent.
                return None
            raise AdmissionError(f"GetFileAttributesW failed (winerror={code})")
        return result

    def volume(self, root):
        serial, component, flags = ctypes.c_uint32(), ctypes.c_uint32(), ctypes.c_uint32()
        filesystem = ctypes.create_unicode_buffer(64)
        if not self._api["GetVolumeInformationW"](
                root, None, 0, ctypes.byref(serial), ctypes.byref(component), ctypes.byref(flags),
                filesystem, len(filesystem)):
            raise self._error("GetVolumeInformationW")
        return filesystem.value, flags.value, serial.value

    def space(self, root):
        available, total, free = ctypes.c_uint64(), ctypes.c_uint64(), ctypes.c_uint64()
        if not self._api["GetDiskFreeSpaceExW"](
                root, ctypes.byref(available), ctypes.byref(total), ctypes.byref(free)):
            raise self._error("GetDiskFreeSpaceExW")
        return available.value, total.value, free.value

    def memory(self):
        status = _MemoryStatus()
        status.dwLength = ctypes.sizeof(status)
        if not self._api["GlobalMemoryStatusEx"](ctypes.byref(status)):
            raise self._error("GlobalMemoryStatusEx")
        return status.ullTotalPhys, status.ullAvailPhys


def capture_prerequisites():
    """One current observation; never creates or writes the proposed runtime root."""
    return _inspect(_WindowsReadOnly())


def main(argv=None):
    args = sys.argv[1:] if argv is None else argv
    try:
        if args:
            raise AdmissionError("no arguments permitted; fixed-scope read-only probe only")
        result = capture_prerequisites()
    except AdmissionError as error:
        print(json.dumps({"schema": "coding-agent-runtime-prerequisites/v1",
                          "status": "readonly-prerequisites-failed",
                          "bootstrapAuthorized": False, "error": str(error)}, sort_keys=True))
        return 2 if args else 1
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    sys.exit(main())
