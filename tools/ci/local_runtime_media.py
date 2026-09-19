"""Bounded payload verification for the explicitly proposed local Ubuntu bootstrap.

This module does not choose/create a directory, open a staging file, promote a
file, delete anything, create a VM or install software. The caller must obtain
runtime-scope authorization, enforce the approved root/ACL/reparse/exclusive-file
and resource policy, and supply its own staging handle and storage check. A
receipt is only a payload-integrity result: the caller still owns durable flush,
atomic no-overwrite promotion and installation admission. Failed partial output
must not be treated as an ISO or silently resumed/replaced.

The fixed pin below comes from the Ubuntu SHA256SUMS signature actually verified
on 2026-09-19; see DELIVERY_PLAN 2.21. It is not a general, unsigned URL downloader.
No keyring, credential store, filesystem or network is accessed on import.
"""
from dataclasses import dataclass
import hashlib
import hmac
import http.client
import math
import re
import time
from typing import BinaryIO, Callable
import urllib.request


ISO_URL = "https://releases.ubuntu.com/24.04/ubuntu-24.04.5-live-server-amd64.iso"
CHECKSUM_SIGNER_FINGERPRINT = "843938DF228D22F7B3742BC0D94AA3F0EFE21092"
CHECKSUM_DOCUMENT_SHA256 = "728064ecf411f4ab702d9c3ca0a938ce672771424c028a1b52b2449f7eb5a068"
CHUNK_BYTES = 1024 * 1024
SOCKET_TIMEOUT_SECONDS = 20
TOTAL_SECONDS = 1800


class MediaError(RuntimeError):
    """No payload acceptance receipt may be issued for this operation."""


@dataclass(frozen=True)
class MediaPin:
    url: str
    size: int
    sha256: str

    def __post_init__(self):
        if self.url != ISO_URL:
            raise MediaError("unsupported media URL")
        if type(self.size) is not int or not 0 < self.size <= 4 * 1024**3:
            raise MediaError("invalid pinned media length")
        if not isinstance(self.sha256, str) or re.fullmatch(r"[0-9a-f]{64}", self.sha256) is None:
            raise MediaError("invalid pinned media SHA256")


UBUNTU_ISO = MediaPin(
    ISO_URL, 4080486400,
    "97f3d7ffb032c3eb3b23d2c8be9cc76e60c2c1f2c0146ba5ba9fe01cafae0fd8")


@dataclass(frozen=True)
class VerifiedPayload:
    bytes_written: int
    sha256: str


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise MediaError("media redirects are not allowed")


def _open_iso():
    # Keep urllib's normal certificate validation and proxy policy. Do not add an
    # insecure SSL context, fallback host, automatic retry or alternate identity.
    opener = urllib.request.build_opener(NoRedirect())
    request = urllib.request.Request(
        UBUNTU_ISO.url, method="GET",
        headers={"Accept-Encoding": "identity", "User-Agent": "CodingAgent-local-media/1"})
    return opener.open(request, timeout=SOCKET_TIMEOUT_SECONDS)


def _check_deadline(deadline: float, clock: Callable[[], float]):
    now = clock()
    if (type(deadline) not in (int, float) or type(now) not in (int, float)
            or not math.isfinite(deadline) or not math.isfinite(now) or now >= deadline):
        raise MediaError("media verification deadline exceeded or invalid")


def _validate_response(response, pin: MediaPin):
    if type(response.status) is not int or response.status != 200 or response.geturl() != pin.url:
        raise MediaError("media HTTP status or effective URL does not match the pin")
    if response.headers.get_all("Content-Length", []) != [str(pin.size)]:
        raise MediaError("media Content-Length does not exactly match the pin")
    for name in ("Content-Range", "Transfer-Encoding", "Content-Encoding"):
        if response.headers.get_all(name, []):
            raise MediaError("encoded, ranged or ambiguous media responses are not allowed")


def _copy_verified_response(
        response, staging: BinaryIO, pin: MediaPin, *,
        storage_check: Callable[[int], None], deadline: float,
        clock: Callable[[], float]) -> VerifiedPayload:
    """Core contract; tests use small pins and in-memory staging, never an ISO.

    storage_check receives bytes still required, immediately before every write
    and again before flush. It must raise on the approved root's capacity/stop
    conditions; this module cannot manufacture a filesystem quota. Deadline is
    checked between operations; the transport additionally has a socket timeout.
    A hostile peer cannot cause more than pin.size bytes to be written. HTTP
    framing may hide extra wire bytes, so no claim is made to observe beyond the
    response exposed by the HTTP client. All exposed bytes must match the pin.
    """
    if not isinstance(pin, MediaPin) or not callable(storage_check):
        raise MediaError("a pinned source and explicit storage guard are required")
    _check_deadline(deadline, clock)
    _validate_response(response, pin)
    written = 0
    digest = hashlib.sha256()
    try:
        while True:
            _check_deadline(deadline, clock)
            read_limit = min(CHUNK_BYTES, pin.size - written + 1)
            # read(n) may aggregate many slow reads before returning. read1 lets
            # the deadline run between underlying reads, not only after a full MiB.
            chunk = response.read1(read_limit)
            _check_deadline(deadline, clock)
            if type(chunk) is not bytes or len(chunk) > read_limit:
                raise MediaError("invalid or unbounded media read")
            if not chunk:
                break
            if len(chunk) > pin.size - written:
                raise MediaError("media length exceeds the pin")
            storage_check(pin.size - written)
            _check_deadline(deadline, clock)
            count = staging.write(chunk)
            if type(count) is not int or count != len(chunk):
                raise MediaError("incomplete media staging write")
            digest.update(chunk)
            written += count
        if written != pin.size:
            raise MediaError("media length is shorter than the pin")
        actual = digest.hexdigest()
        if not hmac.compare_digest(actual, pin.sha256):
            raise MediaError("media SHA256 does not match the signed pin")
        storage_check(0)
        _check_deadline(deadline, clock)
        staging.flush()
        _check_deadline(deadline, clock)
        return VerifiedPayload(written, actual)
    except (OSError, http.client.HTTPException) as error:
        raise MediaError("media I/O failed; retain partial staging without acceptance") from error


def fetch_verified_ubuntu_iso(
        staging: BinaryIO, *, storage_check: Callable[[int], None]) -> VerifiedPayload:
    """Fetch one fixed source, only when called by an already-authorized bootstrap.

    No caller-supplied URL, version, digest, credentials or resume offset. Storage
    admission precedes the network. On any failure there is no retry, promotion,
    installation or staging cleanup. The caller, not this function, owns the file.
    """
    if not callable(storage_check):
        raise MediaError("an explicit storage guard is required")
    deadline = time.monotonic() + TOTAL_SECONDS
    storage_check(UBUNTU_ISO.size)
    _check_deadline(deadline, time.monotonic)
    try:
        with _open_iso() as response:
            return _copy_verified_response(
                response, staging, UBUNTU_ISO, storage_check=storage_check,
                deadline=deadline, clock=time.monotonic)
    except (OSError, http.client.HTTPException) as error:
        raise MediaError("media transport failed; no automatic retry is allowed") from error
