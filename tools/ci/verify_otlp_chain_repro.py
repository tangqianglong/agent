"""Validate a local SslStream reproducer report without accepting a release.

Exit 0: independent full-chain proof only; 2: valid diagnostic, chain unproved;
3: invalid/inconsistent evidence or invocation. No exit accepts compatibility or
production. Reports are local, self-reported evidence, NOT signed attestations.
Never execute a report, echo its contents, or install/trust fixture certificates.
"""
from __future__ import annotations

import json
import re
import stat
import sys
from pathlib import Path

MAX_REPORT_BYTES = 65536
STORE_STAGES = ("fixture-created", "client-loaded", "before-handshake", "after-exchange", "after-transport-disposal")
CHECKED_STORES = [f"{location}/{name}" for location in ("CurrentUser", "LocalMachine")
                  for name in ("CertificateAuthority", "Root", "My")]
CLIENT_ERRORS = {"AuthenticationException", "IOException", "Win32Exception", "SocketException",
                 "OperationCanceledException", "TaskCanceledException", "TimeoutException"}
PEER_ERRORS = {"SSLCertVerificationError", "SSLError", "OSError", "EOFError", "ValueError",
               "TimeoutError", "ConnectionResetError", "BrokenPipeError", "ConnectionAbortedError"}


class InvalidEvidence(ValueError):
    """Fixed redacted error; callers must never expose arbitrary input text."""


def require(condition: bool) -> None:
    if not condition:
        raise InvalidEvidence("Invalid standalone TLS evidence")


def object_fields(value, required: str, optional: str = "") -> dict:
    required_keys = set(required.split())
    require(type(value) is dict and required_keys <= value.keys()
            and value.keys() <= required_keys | set(optional.split()))
    return value


def integer(value, minimum: int, maximum: int) -> bool:
    return type(value) is int and minimum <= value <= maximum


def metadata(value) -> bool:
    return type(value) is str and 0 < len(value) <= 256 and all(32 <= ord(c) <= 126 for c in value)


def fingerprint(value) -> str:
    require(type(value) is str and re.fullmatch(r"[0-9a-fA-F]{64}", value) is not None)
    return value.lower()


def verdict(outcome: str, valid: bool, passed: bool) -> dict:
    return {"schemaVersion": 1, "outcome": outcome, "diagnosticContractValid": valid,
            "fullChainProofPassed": passed, "compatibilityAccepted": False,
            "productionAccepted": False, "scope": "local-diagnostic-only-not-attestation"}


def evaluate(report) -> tuple[int, dict]:
    """Recompute acceptance from both sides; do not trust a producer's success flag."""
    envelope = object_fields(report, "result storeObservations")
    result = object_fields(envelope["result"], "kind schemaVersion algorithm runtime framework os transport clientMaterial "
                           "fixtureClientLeafSha256 expectedIssuerSha256 clientRootSha256 ready exchange "
                           "callbackCalls serverTrustPassed responseReceived errors fullChainAcceptedByIndependentPeer "
                           "compatibilityAccepted productionAccepted")
    require(result["kind"] == "sslstream-chain-reproducer" and integer(result["schemaVersion"], 1, 1))
    require(result["algorithm"] in ("RSA", "ECDSA") and result["transport"] == "SslStream"
            and result["clientMaterial"] == "retained-public-pfx")
    require(all(metadata(result[key]) for key in ("runtime", "framework", "os")))
    require(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", result["runtime"]) is not None)
    require(result["os"].startswith("Microsoft Windows"))
    require(integer(result["callbackCalls"], 0, 16))
    for key in ("serverTrustPassed", "responseReceived", "fullChainAcceptedByIndependentPeer"):
        require(type(result[key]) is bool)
    require(result["compatibilityAccepted"] is False and result["productionAccepted"] is False)
    leaf = fingerprint(result["fixtureClientLeafSha256"])
    root = fingerprint(result["clientRootSha256"])
    issuers = result["expectedIssuerSha256"]
    require(type(issuers) is list and len(issuers) == 2)
    expected = [leaf, *(fingerprint(value) for value in issuers)]
    require(len(set([*expected, root])) == 4)

    observations = envelope["storeObservations"]
    require(type(observations) is list and len(observations) == len(STORE_STAGES))
    for stage, observation in zip(STORE_STAGES, observations, strict=True):
        observation = object_fields(observation, "stage checkedStores matches")
        require(observation["stage"] == stage and observation["checkedStores"] == CHECKED_STORES
                and observation["matches"] == [])

    ready = object_fields(result["ready"], "kind schemaVersion address port requestedProtocol openssl caCount "
                          "fullChainReferencePassed leafOnlyReferenceRejected")
    require(ready["kind"] == "ready" and integer(ready["schemaVersion"], 1, 1))
    require(ready["address"] == "127.0.0.1" and integer(ready["port"], 1, 65535))
    require(ready["requestedProtocol"] == "TLSv1.2" and metadata(ready["openssl"]))
    require(integer(ready["caCount"], 1, 1) and ready["fullChainReferencePassed"] is True
            and ready["leafOnlyReferenceRejected"] is True)

    exchange = object_fields(result["exchange"], "kind schemaVersion requestReceived protocol clientCertificateWire", "peerError verifyCode")
    require(exchange["kind"] == "exchange" and integer(exchange["schemaVersion"], 1, 1))
    require(type(exchange["requestReceived"]) is bool and exchange["protocol"] in (None, "TLSv1.2"))
    peer_error = exchange.get("peerError")
    verify_code = exchange.get("verifyCode")
    require(peer_error is None or type(peer_error) is str and peer_error in PEER_ERRORS)
    require(verify_code is None or integer(verify_code, 0, 2 ** 31 - 1))
    wire = object_fields(exchange["clientCertificateWire"], "status certificateCount certificateSha256")
    require(wire["status"] in ("observed", "invalid", "incomplete", "not-observed"))
    require(type(wire["certificateSha256"]) is list and len(wire["certificateSha256"]) <= 16)
    actual = [fingerprint(value) for value in wire["certificateSha256"]]
    if wire["status"] == "observed":
        require(integer(wire["certificateCount"], 0, 16) and wire["certificateCount"] == len(actual))
    else:
        require(wire["certificateCount"] is None and actual == [])
    errors = result["errors"]
    require(type(errors) is list and len(errors) <= 8)
    for error in errors:
        error = object_fields(error, "type hresult")
        require(type(error["type"]) is str and error["type"] in CLIENT_ERRORS
                and integer(error["hresult"], -(2 ** 31), 2 ** 31 - 1))

    complete = (wire["status"] == "observed" and actual in (expected, [*expected, root])
                and exchange["requestReceived"] and exchange["protocol"] == "TLSv1.2"
                and peer_error is None and verify_code is None and result["serverTrustPassed"]
                and result["callbackCalls"] > 0 and result["responseReceived"] and errors == [])
    require(result["fullChainAcceptedByIndependentPeer"] is complete)
    if complete:
        return 0, verdict("full-chain-proof-only", True, True)
    missing = (wire["status"] == "observed" and actual == [leaf] and not exchange["requestReceived"]
               and exchange["protocol"] is None and peer_error == "SSLCertVerificationError" and verify_code == 20
               and not result["responseReceived"] and len(errors) > 0)
    return 2, verdict("missing-client-issuers" if missing else "chain-proof-not-established", True, False)


def unique_object(pairs) -> dict:
    result = {}
    for key, value in pairs:
        require(key not in result)
        result[key] = value
    return result


def reject_constant(_):
    raise InvalidEvidence("Non-JSON constant")


def read_report(path: Path):
    # Local trusted-workspace operation, not a concurrent hostile-filesystem boundary.
    # Reject symlinks/reparse ancestors; bounded reads also handle a file growing.
    path = path.absolute()
    for node in (path, *path.parents):
        info = node.lstat()
        require(not stat.S_ISLNK(info.st_mode)
                and not getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)
    require(stat.S_ISREG(path.stat().st_mode))
    with path.open("rb") as stream:
        content = stream.read(MAX_REPORT_BYTES + 1)
    require(len(content) <= MAX_REPORT_BYTES)
    return json.loads(content.decode("utf-8-sig"), object_pairs_hook=unique_object, parse_constant=reject_constant)


def main(arguments: list[str]) -> int:
    try:
        require(len(arguments) == 1)
        code, result = evaluate(read_report(Path(arguments[0])))
    except (InvalidEvidence, OSError, ValueError, TypeError, RecursionError, OverflowError):
        code, result = 3, verdict("invalid-evidence", False, False)
    print(json.dumps(result, separators=(",", ":")))
    return code


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
