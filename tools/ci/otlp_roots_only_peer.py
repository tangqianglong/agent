"""Isolated test peer: no system roots, no OS-store writes, no external listener.

This is a test dependency, not a production exporter or a transport workaround.
Python/OpenSSL validates the actual client's chain independently of Schannel.
Both reference controls must succeed before an ephemeral loopback port is exposed.
"""
from __future__ import annotations

import hashlib
import json
import socket
import ssl
import sys
import time
from pathlib import Path

MAX_TRANSFER = 262144
MAX_REQUEST = 16384
TIMEOUT_SECONDS = 15
REQUEST = b"GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"
RESPONSE = b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"
VERSIONS = {"TLSv1.2": ssl.TLSVersion.TLSv1_2, "TLSv1.3": ssl.TLSVersion.TLSv1_3}


class Tls12ClientCertificateObserver:
    """Bounded, passive RFC5246 record/Certificate-vector observer, never a TLS validator.

    Only feed an exact TLS1.2 client's incoming wire bytes. Stop at ChangeCipherSpec;
    TLS1.3 certificates are encrypted and must never use this plaintext parser.
    Emit fingerprints only; neither DER/key material nor peer-supplied text is logged.
    """

    def __init__(self) -> None:
        self._records = bytearray()
        self._handshakes = bytearray()
        self._received = 0
        self._encrypted = False
        self._invalid = False
        self._fingerprints: list[str] | None = None

    def feed(self, data: bytes) -> None:
        if self._encrypted or self._invalid:
            return
        try:
            self._received += len(data)
            if self._received > MAX_TRANSFER:
                raise ValueError("Wire capture exceeds bound")
            self._records.extend(data)
            while len(self._records) >= 5:
                kind = self._records[0]
                length = int.from_bytes(self._records[3:5], "big")
                if kind not in (20, 21, 22) or self._records[1] != 3 or self._records[2] not in (1, 2, 3) or length > 16384:
                    raise ValueError("Invalid plaintext TLS record")
                if len(self._records) < 5 + length:
                    return
                payload = bytes(self._records[5:5 + length])
                del self._records[:5 + length]
                if kind == 20:
                    if payload != b"\x01" or self._handshakes:
                        raise ValueError("Invalid cipher boundary")
                    self._encrypted = True
                    self._records.clear()
                    return
                if kind == 22:
                    self._handshakes.extend(payload)
                    self._consume_handshakes()
        except ValueError:
            # A diagnostic parse failure must not replace the real OpenSSL handshake
            # outcome or stop feeding its MemoryBIO. It is a separate failed observation.
            self._invalid = True
            self._fingerprints = None
            self._records.clear()
            self._handshakes.clear()

    def _consume_handshakes(self) -> None:
        while len(self._handshakes) >= 4:
            kind = self._handshakes[0]
            length = int.from_bytes(self._handshakes[1:4], "big")
            if length + 4 > MAX_TRANSFER:
                raise ValueError("Handshake exceeds capture bound")
            if len(self._handshakes) < 4 + length:
                return
            body = bytes(self._handshakes[4:4 + length])
            del self._handshakes[:4 + length]
            if kind != 11:
                continue
            if self._fingerprints is not None or len(body) < 3 or int.from_bytes(body[:3], "big") != len(body) - 3:
                raise ValueError("Invalid certificate vector")
            fingerprints = []
            offset = 3
            while offset < len(body):
                if offset + 3 > len(body) or len(fingerprints) >= 16:
                    raise ValueError("Certificate vector exceeds bound")
                length = int.from_bytes(body[offset:offset + 3], "big")
                offset += 3
                if length == 0 or offset + length > len(body):
                    raise ValueError("Invalid certificate length")
                fingerprints.append(hashlib.sha256(body[offset:offset + length]).hexdigest())
                offset += length
            self._fingerprints = fingerprints

    def snapshot(self) -> dict:
        status = "invalid" if self._invalid else "observed" if self._fingerprints is not None else (
            "incomplete" if self._records or self._handshakes else "not-observed")
        return {"status": status,
                "certificateCount": len(self._fingerprints) if self._fingerprints is not None else None,
                "certificateSha256": list(self._fingerprints) if self._fingerprints is not None else []}


def configure_protocol(context: ssl.SSLContext, version: str) -> None:
    selected = VERSIONS[version]  # Unknown/unsupported protocols fail, never downgrade.
    context.minimum_version = context.maximum_version = selected


def server_context(root: Path, version: str) -> ssl.SSLContext:
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    configure_protocol(context, version)
    context.load_cert_chain(root / "peer.pem", root / "peer-key.pem")
    context.load_verify_locations(cafile=root / "client-root.pem")
    context.verify_mode = ssl.CERT_REQUIRED
    # No load_default_certs/set_default_verify_paths or intermediate trust inventory.
    if context.cert_store_stats() != {"x509": 1, "crl": 0, "x509_ca": 1}:
        raise ValueError("Peer must trust exactly one root certificate")
    return context


def reference_client(root: Path, version: str, leaf_only: bool) -> ssl.SSLContext:
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    configure_protocol(context, version)
    context.load_verify_locations(cafile=root / "collector-root.pem")
    context.load_cert_chain(root / ("client-leaf.pem" if leaf_only else "client.pem"), root / "client.key")
    return context


def transfer(source: ssl.MemoryBIO, target: ssl.MemoryBIO, consumed: int,
             observer: Tls12ClientCertificateObserver | None = None) -> int:
    while source.pending:
        chunk = source.read(min(source.pending, 16384))
        consumed += len(chunk)
        if consumed > MAX_TRANSFER:
            raise ValueError("Reference TLS transfer exceeds bound")
        if observer is not None:
            observer.feed(chunk)
        target.write(chunk)
    return consumed


def reference_exchange(server: ssl.SSLContext, client: ssl.SSLContext,
                       observer: Tls12ClientCertificateObserver | None = None) -> None:
    incoming = [ssl.MemoryBIO(), ssl.MemoryBIO()]
    outgoing = [ssl.MemoryBIO(), ssl.MemoryBIO()]
    endpoints = [server.wrap_bio(incoming[0], outgoing[0], server_side=True),
                 client.wrap_bio(incoming[1], outgoing[1], server_hostname="localhost")]
    done = [False, False]
    consumed = 0
    for _ in range(128):
        for index in (1, 0):
            if not done[index]:
                try:
                    endpoints[index].do_handshake()
                    done[index] = True
                except ssl.SSLWantReadError:
                    pass
            consumed = transfer(outgoing[index], incoming[1 - index], consumed, observer if index == 1 else None)
        if all(done):
            break
    else:
        raise TimeoutError("Reference handshake did not settle")
    endpoints[1].write(REQUEST)
    consumed = transfer(outgoing[1], incoming[0], consumed)
    if endpoints[0].read(MAX_REQUEST) != REQUEST:
        raise ValueError("Reference HTTP request mismatch")
    endpoints[0].write(RESPONSE)
    transfer(outgoing[0], incoming[1], consumed)
    if endpoints[1].read(MAX_REQUEST) != RESPONSE:
        raise ValueError("Reference HTTP response mismatch")


def verify_reference_controls(root: Path, version: str) -> dict:
    # Use distinct contexts for each control and the real peer (no session reuse).
    reference_exchange(server_context(root, version), reference_client(root, version, False))
    try:
        reference_exchange(server_context(root, version), reference_client(root, version, True))
    except ssl.SSLCertVerificationError as error:
        if error.verify_code not in (20, 21):
            raise ValueError("Negative control failed for a reason other than missing issuer") from error
    else:
        raise ValueError("Roots-only negative control accepted an incomplete client chain")
    return {"fullChainReferencePassed": True, "leafOnlyReferenceRejected": True}


def remaining(deadline: float) -> float:
    value = deadline - time.monotonic()
    if value <= 0:
        raise TimeoutError("Peer deadline exceeded")
    return value


def append_request(request: bytearray, data: bytes) -> bool:
    if not data:
        raise EOFError("Client closed before a complete request")
    if len(request) + len(data) > MAX_REQUEST:
        raise ValueError("HTTP request exceeds bound")
    request.extend(data)
    return b"\r\n\r\n" in request


def exchange(connection: socket.socket, context: ssl.SSLContext, deadline: float) -> dict:
    exact_tls12 = context.minimum_version == context.maximum_version == ssl.TLSVersion.TLSv1_2
    exact_tls13 = context.minimum_version == context.maximum_version == ssl.TLSVersion.TLSv1_3
    observer = Tls12ClientCertificateObserver() if exact_tls12 else None
    incoming, outgoing = ssl.MemoryBIO(), ssl.MemoryBIO()
    tls = context.wrap_bio(incoming, outgoing, server_side=True)
    request = bytearray()
    result = {"kind": "exchange", "schemaVersion": 1, "requestReceived": False,
              "protocol": None, "peerError": None, "verifyCode": None}
    consumed = 0

    def flush() -> None:
        while outgoing.pending:
            connection.settimeout(remaining(deadline))
            connection.sendall(outgoing.read(min(outgoing.pending, 16384)))

    try:
        handshaken = False
        while not result["requestReceived"]:
            remaining(deadline)
            try:
                if not handshaken:
                    tls.do_handshake()
                    handshaken = True
                    result["protocol"] = tls.version()
                if append_request(request, tls.read(4096)):
                    tls.write(RESPONSE)
                    flush()
                    result["requestReceived"] = True
            except ssl.SSLWantReadError:
                flush()
                connection.settimeout(remaining(deadline))
                data = connection.recv(16384)
                if not data:
                    raise EOFError("Client disconnected")
                consumed += len(data)
                if consumed > MAX_TRANSFER:
                    raise ValueError("TLS transfer exceeds bound")
                if observer is not None:
                    observer.feed(data)
                incoming.write(data)
            flush()
    except (ssl.SSLError, OSError, EOFError, ValueError) as error:
        # Do not emit paths, PEM/key data, arbitrary exception messages, or HTTP bodies.
        result["peerError"] = type(error).__name__
        if isinstance(error, ssl.SSLCertVerificationError):
            result["verifyCode"] = error.verify_code
        try:
            flush()
        except OSError:
            pass
    result["clientCertificateWire"] = observer.snapshot() if observer is not None else {
        "status": "not-applicable-tls13" if exact_tls13 else "unsupported-protocol",
        "certificateCount": None, "certificateSha256": []}
    return result


def emit(value: dict) -> None:
    print(json.dumps(value, separators=(",", ":")), flush=True)


def main(arguments: list[str]) -> int:
    try:
        if len(arguments) != 2:
            raise ValueError("Expected fixture directory and exact TLS version")
        root = Path(arguments[0]).resolve(strict=True)
        version = arguments[1]
        controls = verify_reference_controls(root, version)
        context = server_context(root, version)
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            deadline = time.monotonic() + TIMEOUT_SECONDS
            listener.settimeout(remaining(deadline))
            emit({"kind": "ready", "schemaVersion": 1, "address": "127.0.0.1",
                  "port": listener.getsockname()[1], "requestedProtocol": version,
                  "openssl": ssl.OPENSSL_VERSION, "caCount": context.cert_store_stats()["x509_ca"],
                  **controls})
            with listener.accept()[0] as connection:
                emit(exchange(connection, context, deadline))
        return 0  # Peer outcome is explicit; the C# test must assert requestReceived.
    except (OSError, ValueError, KeyError, EOFError) as error:
        emit({"kind": "harness-error", "schemaVersion": 1, "failureType": type(error).__name__})
        return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
