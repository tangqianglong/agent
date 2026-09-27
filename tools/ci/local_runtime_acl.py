"""Read-only, fail-closed Windows private staging admission.

This is a deliberately restricted ACL policy, not an effective-rights simulator.
Only the caller, LocalSystem and Administrators may own or receive grants. It
checks the held object, not a separately resolved path. It does not change ACLs,
privileges or identity and cannot isolate malicious same-user/admin processes.
Native DLLs are loaded only on explicit construction (System32-only search).
"""
from collections import Counter
from contextlib import contextmanager
import ctypes as C
from dataclasses import dataclass
import os
import re
import struct
import uuid

MAX_DESCRIPTOR_BYTES = 65536
MAX_ACES = 128
SYSTEM = "S-1-5-18"
ADMINISTRATORS = "S-1-5-32-544"
CREATOR_OWNER = "S-1-3-0"
HYPERV_VIRTUAL_MACHINES = "S-1-5-83-0"
HYPERV_CAPABILITY = (
    "S-1-15-3-1024-2268835264-3721307629-241982045-173645152-"
    "1490879176-104643441-2915960892-1612460704"
)


class SecurityPolicyError(RuntimeError):
    """A rule code only: never include raw SIDs or descriptor data."""


@dataclass(frozen=True)
class PrivateDescriptor:
    owner_role: str
    dacl_protected: bool
    ace_count: int


def _sid(data, offset, limit):
    if offset < 0 or offset % 4 or offset + 8 > limit:
        raise SecurityPolicyError("sid_bounds")
    revision, count = data[offset:offset + 2]
    end = offset + 8 + 4 * count
    if revision != 1 or not 1 <= count <= 15 or end > limit:
        raise SecurityPolicyError("sid_format")
    authority = int.from_bytes(data[offset + 2:offset + 8], "big")
    subs = struct.unpack_from("<" + "I" * count, data, offset + 8)
    return "S-1-" + str(authority) + "-" + "-".join(map(str, subs)), end


def _canonical_caller(value):
    if (type(value) is not str or len(value) > 184
            or re.fullmatch(r"S-1-(0|[1-9][0-9]*)(?:-(0|[1-9][0-9]*)){1,15}", value) is None):
        raise SecurityPolicyError("caller_sid_format")
    parts = [int(x) for x in value.split("-")[2:]]
    if parts[0] >= 1 << 48 or any(x >= 1 << 32 for x in parts[1:]):
        raise SecurityPolicyError("caller_sid_range")
    return value


def _parse_descriptor(data):
    """Parse one bounded self-relative owner+DACL descriptor without granting policy."""
    if type(data) is not bytes or not 20 <= len(data) <= MAX_DESCRIPTOR_BYTES:
        raise SecurityPolicyError("descriptor_bounds_or_type")
    revision, reserved, control, owner, group, sacl, dacl = struct.unpack_from("<BBHIIII", data)
    if revision != 1 or reserved or not control & 0x8000 or control & ~0xbf3f:
        raise SecurityPolicyError("descriptor_format")
    if not control & 4 or dacl == 0:
        raise SecurityPolicyError("dacl_missing_or_null")
    protected = bool(control & 0x1000)
    if sacl:
        raise SecurityPolicyError("unexpected_sacl")
    ranges = []

    def add_range(start, end):
        if (start < 20 or start % 4 or end > len(data)
                or any(start < high and end > low for low, high in ranges)):
            raise SecurityPolicyError("descriptor_overlap_or_offset")
        ranges.append((start, end))

    if owner < 20:
        raise SecurityPolicyError("owner_missing")
    owner_sid, owner_end = _sid(data, owner, len(data))
    add_range(owner, owner_end)
    if group:
        _, group_end = _sid(data, group, len(data))
        if group != owner:
            add_range(group, group_end)
    if dacl < 20 or dacl % 4 or dacl + 8 > len(data):
        raise SecurityPolicyError("dacl_offset")
    version, reserved1, size, count, reserved2 = struct.unpack_from("<BBHHH", data, dacl)
    if (version not in (2, 4) or reserved1 or reserved2 or size < 8 or size % 4
            or not 1 <= count <= MAX_ACES or dacl + size > len(data)):
        raise SecurityPolicyError("dacl_bounds_or_format")
    add_range(dacl, dacl + size)
    cursor = dacl + 8
    aces = []
    for _ in range(count):
        if cursor + 8 > dacl + size:
            raise SecurityPolicyError("ace_bounds")
        kind, flags, length, mask = struct.unpack_from("<BBHI", data, cursor)
        if (kind not in (0, 1) or flags & ~0x1f or mask & ~0xf01f01ff
                or length < 16 or length % 4 or cursor + length > dacl + size
                or (flags & 0xc and not flags & 3)):
            raise SecurityPolicyError("unsupported_ace")
        principal, sid_end = _sid(data, cursor + 8, cursor + length)
        if sid_end != cursor + length:
            raise SecurityPolicyError("ace_sid_length")
        aces.append((kind, flags, mask, principal))
        cursor += length
    if any(data[cursor:dacl + size]):
        raise SecurityPolicyError("acl_trailing_data")
    return owner_sid, protected, tuple(aces)


def evaluate_private_descriptor(data, caller_sid, *, require_protected=True):
    """Validate a bounded self-relative descriptor; never approximate deny/allow.

    Directory protection is mandatory before child creation. A child may inherit
    only trusted grants. CREATOR OWNER is allowed solely as an inheritable,
    inherit-only directory template and must be resolved on the actual file.
    """
    caller_sid = _canonical_caller(caller_sid)
    if type(require_protected) is not bool:
        raise SecurityPolicyError("descriptor_bounds_or_type")
    owner_sid, protected, aces = _parse_descriptor(data)
    if require_protected and not protected:
        raise SecurityPolicyError("dacl_not_protected")
    roles = {SYSTEM: "system", ADMINISTRATORS: "administrators", caller_sid: "caller"}
    if owner_sid not in roles:
        raise SecurityPolicyError("untrusted_owner")
    for kind, flags, _, principal in aces:
        if kind == 0 and principal not in roles:
            template = (require_protected and principal == CREATOR_OWNER
                        and flags & 8 and flags & 3)
            if not template:
                raise SecurityPolicyError("untrusted_allow")
    return PrivateDescriptor(roles[owner_sid], protected, len(aces))


def evaluate_exact_runtime_directory_descriptor(data, caller_sid):
    """Require the exact private-directory ACL emitted by the initializer."""
    caller_sid = _canonical_caller(caller_sid)
    try:
        result = evaluate_private_descriptor(data, caller_sid, require_protected=True)
        _, _, aces = _parse_descriptor(data)
    except SecurityPolicyError:
        raise SecurityPolicyError("runtime_directory_acl_not_exact") from None
    expected = {
        (0, 3, 0x1f01ff, caller_sid),
        (0, 3, 0x1f01ff, SYSTEM),
        (0, 3, 0x1f01ff, ADMINISTRATORS),
    }
    if (result.owner_role != "caller" or len(aces) != 3
            or set(aces) != expected):
        raise SecurityPolicyError("runtime_directory_acl_not_exact")
    return result


def evaluate_exact_runtime_file_descriptor(data, caller_sid):
    """Require a protected caller-owned file with only the three private grants."""
    caller_sid = _canonical_caller(caller_sid)
    try:
        result = evaluate_private_descriptor(data, caller_sid, require_protected=True)
        _, _, aces = _parse_descriptor(data)
    except SecurityPolicyError:
        raise SecurityPolicyError("runtime_file_acl_not_exact") from None
    expected = {(0, 0, 0x1f01ff, principal)
                for principal in (caller_sid, SYSTEM, ADMINISTRATORS)}
    if result.owner_role != "caller" or len(aces) != 3 or set(aces) != expected:
        raise SecurityPolicyError("runtime_file_acl_not_exact")
    return result


def hyperv_vm_sid_from_guid(value):
    """Derive the one Hyper-V virtual-machine SID bound to a canonical VM GUID."""
    if (type(value) is not str
            or re.fullmatch(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
                            value) is None):
        raise SecurityPolicyError("hyperv_vm_id_format")
    try:
        raw = uuid.UUID(value).bytes_le
    except (ValueError, AttributeError):
        raise SecurityPolicyError("hyperv_vm_id_format") from None
    parts = struct.unpack("<IIII", raw)
    return "S-1-5-83-1-" + "-".join(map(str, parts))


def _hyperv_contract(contract, caller_sid, vm_sid):
    full, generic_all = 0x001f01ff, 0x10000000
    group, capability = HYPERV_VIRTUAL_MACHINES, HYPERV_CAPABILITY
    base_roles = {SYSTEM: "system", ADMINISTRATORS: "administrators", caller_sid: "caller"}
    contracts = {
        "role-directory": (
            "caller", True,
            (
                (0, 0x0b, generic_all, CREATOR_OWNER),
                (0, 0x03, full, SYSTEM),
                (0, 0x03, full, ADMINISTRATORS),
                (0, 0x00, 0x0012008f, group),
                (0, 0x0a, 0x80000006, group),
                (0, 0x03, full, caller_sid),
                (0, 0x0b, generic_all, capability),
                (0, 0x00, full, capability),
            )),
        "vm-root-directory": (
            "administrators", False,
            (
                (0, 0x0b, generic_all, CREATOR_OWNER),
                (0, 0x0a, 0x80000006, group),
                (0, 0x00, 0x0012008f, group),
                (0, 0x0b, generic_all, capability),
                (0, 0x00, full, capability),
                (0, 0x10, full, capability),
                (0, 0x1b, generic_all, capability),
                (0, 0x10, full, ADMINISTRATORS),
                (0, 0x1b, generic_all, CREATOR_OWNER),
                (0, 0x10, 0x0012008f, group),
                (0, 0x1a, 0x80000006, group),
                (0, 0x13, full, SYSTEM),
                (0, 0x1b, full, ADMINISTRATORS),
                (0, 0x13, full, caller_sid),
            )),
        "vm-child-directory": (
            "administrators", False,
            (
                (0, 0x10, full, capability),
                (0, 0x1b, generic_all, capability),
                (0, 0x10, full, ADMINISTRATORS),
                (0, 0x1b, generic_all, CREATOR_OWNER),
                (0, 0x10, 0x0012008f, group),
                (0, 0x1a, 0x80000006, group),
                (0, 0x13, full, SYSTEM),
                (0, 0x1b, full, ADMINISTRATORS),
                (0, 0x13, full, caller_sid),
            )),
        "vm-config-file": (
            "system", False,
            (
                (0, 0x10, full, capability),
                (0, 0x10, full, SYSTEM),
                (0, 0x10, full, ADMINISTRATORS),
                (0, 0x10, full, caller_sid),
            )),
        "vm-active-state-file": (
            "system", False,
            (
                (0, 0x00, full, capability),
                (0, 0x00, full, vm_sid),
                (0, 0x10, full, capability),
                (0, 0x10, full, SYSTEM),
                (0, 0x10, full, ADMINISTRATORS),
                (0, 0x10, full, caller_sid),
            )),
        "vhd-file": (
            "administrators", False,
            (
                (0, 0x00, 0x0012019f, vm_sid),
                (0, 0x00, 0x0012019f, capability),
                (0, 0x10, full, ADMINISTRATORS),
                (0, 0x10, full, capability),
                (0, 0x10, full, SYSTEM),
                (0, 0x10, full, caller_sid),
            )),
        "iso-retained-file": (
            "caller", False,
            (
                (0, 0x00, 0x00120089, capability),
                (0, 0x10, full, SYSTEM),
                (0, 0x10, full, ADMINISTRATORS),
                (0, 0x10, full, caller_sid),
            )),
        "iso-file": (
            "caller", False,
            (
                (0, 0x00, 0x00120089, vm_sid),
                (0, 0x00, 0x00120089, capability),
                (0, 0x10, full, SYSTEM),
                (0, 0x10, full, ADMINISTRATORS),
                (0, 0x10, full, caller_sid),
            )),
    }
    if contract not in contracts:
        raise SecurityPolicyError("hyperv_runtime_contract_invalid")
    owner_role, protected, aces = contracts[contract]
    return base_roles, owner_role, protected, Counter(aces)


def evaluate_hyperv_runtime_descriptor(data, caller_sid, *, contract, vm_sid):
    """Require one finite Hyper-V ACL shape bound to the fixed VM identity."""
    caller_sid = _canonical_caller(caller_sid)
    vm_sid = _canonical_caller(vm_sid)
    if re.fullmatch(r"S-1-5-83-1(?:-(0|[1-9][0-9]*)){4}", vm_sid) is None:
        raise SecurityPolicyError("hyperv_vm_sid_format")
    roles, expected_owner, expected_protected, expected_aces = _hyperv_contract(
        contract, caller_sid, vm_sid)
    try:
        owner_sid, protected, aces = _parse_descriptor(data)
    except SecurityPolicyError:
        raise SecurityPolicyError("hyperv_runtime_acl_not_exact") from None
    if (owner_sid not in roles or roles[owner_sid] != expected_owner
            or protected is not expected_protected or Counter(aces) != expected_aces):
        raise SecurityPolicyError("hyperv_runtime_acl_not_exact")
    return PrivateDescriptor(expected_owner, protected, len(aces))


DWORD, HANDLE, BOOL = C.c_uint32, C.c_void_p, C.c_int32


class _TokenUser(C.Structure):
    _fields_ = [("Sid", C.c_void_p), ("Attributes", DWORD)]


@contextmanager
def _owned(value, release, operation):
    """Always release owned native memory/handles, retaining the primary error."""
    try:
        yield value
    except BaseException as error:
        try:
            release(value)
        except Exception:
            error.add_note(operation + " cleanup failed")
        raise
    else:
        release(value)


class _WindowsSecurityApi:
    def __init__(self, *, kernel=None, advapi=None, last_error=None):
        if C.sizeof(HANDLE) != 8:
            raise SecurityPolicyError("unsupported_native_abi")
        if kernel is None or advapi is None:
            if os.name != "nt":
                raise SecurityPolicyError("windows_required")
            kernel = C.WinDLL("kernel32.dll", use_last_error=True, winmode=0x800)
            advapi = C.WinDLL("advapi32.dll", use_last_error=True, winmode=0x800)
        self._last_error = last_error or (C.get_last_error if os.name == "nt" else lambda: 0)
        def bind(dll, name, result, args):
            function = getattr(dll, name)
            function.restype, function.argtypes = result, args
            return function
        P = C.POINTER
        self._security = bind(advapi, "GetSecurityInfo", DWORD,
                              [HANDLE, C.c_int, DWORD, P(HANDLE), P(HANDLE),
                               P(HANDLE), P(HANDLE), P(HANDLE)])
        self._valid = bind(advapi, "IsValidSecurityDescriptor", BOOL, [HANDLE])
        self._control = bind(advapi, "GetSecurityDescriptorControl", BOOL,
                             [HANDLE, P(C.c_uint16), P(DWORD)])
        self._length = bind(advapi, "GetSecurityDescriptorLength", DWORD, [HANDLE])
        self._free = bind(kernel, "LocalFree", HANDLE, [HANDLE])
        self._thread = bind(kernel, "GetCurrentThread", HANDLE, [])
        self._process = bind(kernel, "GetCurrentProcess", HANDLE, [])
        self._open_thread = bind(advapi, "OpenThreadToken", BOOL, [HANDLE, DWORD, BOOL, P(HANDLE)])
        self._open_process = bind(advapi, "OpenProcessToken", BOOL, [HANDLE, DWORD, P(HANDLE)])
        self._token = bind(advapi, "GetTokenInformation", BOOL,
                           [HANDLE, C.c_int, C.c_void_p, DWORD, P(DWORD)])
        self._close = bind(kernel, "CloseHandle", BOOL, [HANDLE])

    def _require(self, result, operation):
        if not result:
            raise OSError(self._last_error(), operation + " failed; no retry")

    def _release_descriptor(self, pointer):
        if self._free(pointer):
            raise SecurityPolicyError("descriptor_release_failed")

    def _release_token(self, handle):
        self._require(self._close(handle), "CloseHandle(token)")

    def descriptor(self, handle):
        pointer = HANDLE()
        result = self._security(handle, 1, 5, None, None, None, None, C.byref(pointer))
        if result:
            # An error does not promise ownership of an output allocation.
            raise OSError(result, "GetSecurityInfo failed; no retry")
        if not pointer.value:
            raise SecurityPolicyError("descriptor_missing")
        with _owned(pointer.value, self._release_descriptor, "descriptor"):
            if not self._valid(pointer):
                raise SecurityPolicyError("native_descriptor_invalid")
            control, revision = C.c_uint16(), DWORD()
            self._require(self._control(pointer, C.byref(control), C.byref(revision)),
                          "GetSecurityDescriptorControl")
            if revision.value != 1 or not control.value & 0x8000:
                raise SecurityPolicyError("native_descriptor_not_relative")
            length = self._length(pointer)
            if not 20 <= length <= MAX_DESCRIPTOR_BYTES:
                raise SecurityPolicyError("native_descriptor_bound")
            return C.string_at(pointer, length)

    def caller_sid(self):
        token = HANDLE()
        if not self._open_thread(self._thread(), 8, True, C.byref(token)):
            code = self._last_error()
            if code != 1008:  # ERROR_NO_TOKEN only: no impersonation token exists.
                raise OSError(code, "OpenThreadToken failed; no identity fallback")
            self._require(self._open_process(self._process(), 8, C.byref(token)), "OpenProcessToken")
        if token.value in (None, 0, C.c_void_p(-1).value):
            raise SecurityPolicyError("token_handle_invalid")
        with _owned(token.value, self._release_token, "token"):
            needed = DWORD()
            result = self._token(token, 1, None, 0, C.byref(needed))  # TokenUser only.
            if result or self._last_error() != 122 or not 24 <= needed.value <= 4096:
                raise SecurityPolicyError("token_size_query_failed")
            buffer = C.create_string_buffer(needed.value)
            actual = DWORD()
            self._require(self._token(token, 1, buffer, len(buffer), C.byref(actual)),
                          "GetTokenInformation")
            if not 24 <= actual.value <= len(buffer):
                raise SecurityPolicyError("token_buffer_bound")
            address = _TokenUser.from_buffer(buffer).Sid
            base = C.addressof(buffer)
            if (address is None or address < base + C.sizeof(_TokenUser)
                    or address + 8 > base + actual.value or (address - base) % 4):
                raise SecurityPolicyError("token_sid_pointer")
            # Decode from our bounded byte buffer, never dereference the SID pointer.
            value, _ = _sid(buffer.raw[:actual.value], address - base, actual.value)
            return _canonical_caller(value)

    def check_private(self, handle, *, require_protected):
        caller = self.caller_sid()
        return evaluate_private_descriptor(self.descriptor(handle), caller,
                                           require_protected=require_protected)

    def check_exact_runtime_directory(self, handle):
        caller = self.caller_sid()
        return evaluate_exact_runtime_directory_descriptor(self.descriptor(handle), caller)

    def check_exact_runtime_file(self, handle):
        caller = self.caller_sid()
        return evaluate_exact_runtime_file_descriptor(self.descriptor(handle), caller)

    def check_hyperv_runtime(self, handle, *, contract, vm_sid):
        caller = self.caller_sid()
        return evaluate_hyperv_runtime_descriptor(
            self.descriptor(handle), caller, contract=contract, vm_sid=vm_sid)
