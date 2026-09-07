"""Fail-closed classification of local standalone TLS evidence, not release acceptance."""
from __future__ import annotations

import copy
import importlib.util
import json
import subprocess
import sys
import tempfile
import stat
from types import SimpleNamespace
from unittest import mock
import unittest
from pathlib import Path

TOOL = Path(__file__).resolve().parents[1] / "verify_otlp_chain_repro.py"
spec = importlib.util.spec_from_file_location("chain_repro_verifier", TOOL)
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)


def proof(passed=False):
    result = {
        "kind": "sslstream-chain-reproducer", "schemaVersion": 1, "algorithm": "RSA",
        "runtime": "10.0.11", "framework": ".NET 10.0.11", "os": "Microsoft Windows test",
        "transport": "SslStream", "clientMaterial": "retained-public-pfx",
        "fixtureClientLeafSha256": "A" * 64, "expectedIssuerSha256": ["b" * 64, "C" * 64],
        "clientRootSha256": "d" * 64,
        "ready": {"kind": "ready", "schemaVersion": 1, "address": "127.0.0.1", "port": 43210,
                  "requestedProtocol": "TLSv1.2", "openssl": "OpenSSL test", "caCount": 1,
                  "fullChainReferencePassed": True, "leafOnlyReferenceRejected": True},
        "exchange": {"kind": "exchange", "schemaVersion": 1, "requestReceived": passed,
                     "protocol": "TLSv1.2" if passed else None,
                     "clientCertificateWire": {"status": "observed", "certificateCount": 3 if passed else 1,
                                               "certificateSha256": ["a" * 64, "b" * 64, "c" * 64] if passed else ["a" * 64]}},
        "callbackCalls": 1, "serverTrustPassed": True, "responseReceived": passed,
        "errors": [] if passed else [{"type": "AuthenticationException", "hresult": -2146233087}],
        "fullChainAcceptedByIndependentPeer": passed, "compatibilityAccepted": False, "productionAccepted": False,
    }
    if not passed:
        result["exchange"].update(peerError="SSLCertVerificationError", verifyCode=20)
    return {"result": result, "storeObservations": [
        {"stage": stage, "checkedStores": list(verifier.CHECKED_STORES), "matches": []} for stage in verifier.STORE_STAGES]}


class ReproProofTests(unittest.TestCase):
    def assert_invalid(self, value):
        with self.assertRaises(verifier.InvalidEvidence):
            verifier.evaluate(value)

    def test_missing_issuers_is_verified_diagnostic_but_exit_two_not_pass(self):
        code, result = verifier.evaluate(proof())
        self.assertEqual(2, code)
        self.assertEqual("missing-client-issuers", result["outcome"])
        self.assertTrue(result["diagnosticContractValid"])
        self.assertFalse(result["fullChainProofPassed"])
        self.assertFalse(result["compatibilityAccepted"])
        self.assertFalse(result["productionAccepted"])

    def test_full_wire_and_authenticated_exchange_is_only_local_chain_proof(self):
        for algorithm in ("RSA", "ECDSA"):
            with self.subTest(algorithm=algorithm):
                value = proof(True); value["result"]["algorithm"] = algorithm
                code, result = verifier.evaluate(value)
                self.assertEqual(0, code)
                self.assertTrue(result["fullChainProofPassed"])
                self.assertFalse(result["compatibilityAccepted"])
                self.assertFalse(result["productionAccepted"])

    def test_optional_exact_public_root(self):
        value = proof(True); wire = value["result"]["exchange"]["clientCertificateWire"]
        wire["certificateCount"] = 4; wire["certificateSha256"].append("D" * 64)
        self.assertEqual(0, verifier.evaluate(value)[0])

    def test_diagnostic_completion_cannot_overclaim_accepted(self):
        value = proof(); value["result"]["fullChainAcceptedByIndependentPeer"] = True
        self.assert_invalid(value)

    def test_false_producer_acceptance_cannot_hide_complete_positive_proof(self):
        value = proof(True); value["result"]["fullChainAcceptedByIndependentPeer"] = False
        self.assert_invalid(value)

    def test_wire_sequence_is_not_just_length_or_membership(self):
        for hashes in (["b" * 64, "a" * 64, "c" * 64], ["a" * 64] * 3,
                       ["a" * 64, "b" * 64, "e" * 64], ["a" * 64, "b" * 64, "c" * 64, "e" * 64]):
            with self.subTest(hashes=hashes):
                value = proof(True); wire = value["result"]["exchange"]["clientCertificateWire"]
                wire.update(certificateCount=len(hashes), certificateSha256=hashes)
                self.assert_invalid(value)

    def test_positive_requires_every_independent_condition(self):
        changes = [("callbackCalls", 0), ("serverTrustPassed", False), ("responseReceived", False),
                   ("errors", [{"type": "IOException", "hresult": 1}])]
        for name, data in changes:
            with self.subTest(name=name):
                value = proof(True); value["result"][name] = data; self.assert_invalid(value)
        for name, data in [("requestReceived", False), ("protocol", None), ("peerError", "SSLError"), ("verifyCode", 20)]:
            with self.subTest(name=name):
                value = proof(True); value["result"]["exchange"][name] = data; self.assert_invalid(value)

    def test_reference_controls_and_roots_only_are_required(self):
        for name, data in [("fullChainReferencePassed", False), ("leafOnlyReferenceRejected", False),
                           ("caCount", 2), ("address", "0.0.0.0"), ("requestedProtocol", "TLSv1.3"),
                           ("port", 0), ("port", 65536), ("port", True), ("schemaVersion", True)]:
            with self.subTest(name=name, data=data):
                value = proof(); value["result"]["ready"][name] = data; self.assert_invalid(value)

    def test_all_six_store_checks_at_every_stage_are_required(self):
        for index in range(len(verifier.STORE_STAGES)):
            for mode in ("missing", "publication", "duplicate", "unchecked-store"):
                with self.subTest(index=index, mode=mode):
                    value = proof()
                    if mode == "missing": value["storeObservations"].pop(index)
                    elif mode == "publication": value["storeObservations"][index]["matches"] = ["CurrentUser/CA/secret"]
                    elif mode == "duplicate": value["storeObservations"][index]["stage"] = "invalid-stage"
                    else: value["storeObservations"][index]["checkedStores"].pop()
                    self.assert_invalid(value)

    def test_unknown_fields_are_not_a_secret_passthrough(self):
        for route in ((), ("result",), ("result", "ready"), ("result", "exchange"),
                      ("result", "exchange", "clientCertificateWire")):
            value = proof(); node = value
            for key in route: node = node[key]
            node["privateKey"] = "SECRET"; self.assert_invalid(value)

    def test_missing_fields_at_every_schema_layer(self):
        for route in ((), ("result",), ("result", "ready"), ("result", "exchange"),
                      ("result", "exchange", "clientCertificateWire")):
            original = proof(); node = original
            for key in route: node = node[key]
            for name in node:
                if name in ("verifyCode", "peerError"): continue
                with self.subTest(route=route, name=name):
                    value = copy.deepcopy(original); target = value
                    for key in route: target = target[key]
                    target.pop(name); self.assert_invalid(value)

    def test_fingerprints_must_be_distinct_fixed_der_sha256(self):
        for key, data in [("fixtureClientLeafSha256", "A" * 63), ("clientRootSha256", "z" * 64),
                          ("clientRootSha256", "a" * 64), ("expectedIssuerSha256", ["b" * 64, "B" * 64]),
                          ("expectedIssuerSha256", ["b" * 64]), ("expectedIssuerSha256", ["a" * 64, "b" * 64])]:
            with self.subTest(key=key, data=data):
                value = proof(); value["result"][key] = data; self.assert_invalid(value)

    def test_boolean_integer_and_string_confusion(self):
        for name, data in [("schemaVersion", True), ("callbackCalls", True), ("callbackCalls", -1),
                           ("callbackCalls", 1000000), ("responseReceived", 1), ("serverTrustPassed", "true"),
                           ("compatibilityAccepted", True), ("productionAccepted", True), ("algorithm", "secret")]:
            with self.subTest(name=name):
                value = proof(); value["result"][name] = data; self.assert_invalid(value)

    def test_metadata_cannot_carry_multiline_or_unbounded_text(self):
        for key in ("runtime", "framework", "os"):
            for data in ("SECRET\nPRIVATE", "x" * 257, "", None, 12):
                with self.subTest(key=key, data=data):
                    value = proof(); value["result"][key] = data; self.assert_invalid(value)

    def test_error_details_are_allowlisted_and_redacted(self):
        for error in ({"type": "IOException", "hresult": 1, "message": "SECRET"},
                      {"type": "SECRET", "hresult": 1}, {"type": "IOException", "hresult": True},
                      {"type": "IOException", "hresult": 2 ** 40}):
            value = proof(); value["result"]["errors"] = [error]; self.assert_invalid(value)

    def test_invalid_or_incomplete_wire_cannot_pass(self):
        for status in ("invalid", "incomplete", "not-observed"):
            value = proof(); value["result"]["exchange"]["clientCertificateWire"] = {
                "status": status, "certificateCount": None, "certificateSha256": []}
            code, result = verifier.evaluate(value)
            self.assertEqual(2, code); self.assertEqual("chain-proof-not-established", result["outcome"])

    def test_wire_count_and_status_consistency(self):
        for wire in ({"status": "observed", "certificateCount": True, "certificateSha256": ["a" * 64]},
                     {"status": "observed", "certificateCount": 2, "certificateSha256": ["a" * 64]},
                     {"status": "not-observed", "certificateCount": 1, "certificateSha256": ["a" * 64]},
                     {"status": "not-applicable-tls13", "certificateCount": None, "certificateSha256": []},
                     {"status": "observed", "certificateCount": 17, "certificateSha256": ["a" * 64] * 17}):
            value = proof(); value["result"]["exchange"]["clientCertificateWire"] = wire; self.assert_invalid(value)

    def test_other_tls_failures_are_not_labeled_missing_issuer_proof(self):
        for key, data in [("verifyCode", 10), ("peerError", "SSLError"), ("protocol", "TLSv1.2")]:
            value = proof(); value["result"]["exchange"][key] = data
            code, result = verifier.evaluate(value)
            self.assertEqual(2, code); self.assertEqual("chain-proof-not-established", result["outcome"])

    def test_no_claim_of_authenticity_from_self_reported_input(self):
        _, result = verifier.evaluate(proof())
        self.assertEqual("local-diagnostic-only-not-attestation", result["scope"])
        self.assertNotIn("runtime", result); self.assertNotIn("errors", result)


class ReproReaderAndCliTests(unittest.TestCase):
    def run_cli(self, content):
        with tempfile.TemporaryDirectory(prefix="chain-repro-test-") as directory:
            path = Path(directory) / "input.json"; path.write_bytes(content)
            return subprocess.run([sys.executable, "-B", str(TOOL), str(path)], capture_output=True, timeout=15)

    def test_cli_exit_two_for_realistic_negative_and_no_input_echo(self):
        result = self.run_cli(json.dumps(proof()).encode())
        self.assertEqual(2, result.returncode); self.assertEqual(b"", result.stderr)
        parsed = json.loads(result.stdout); self.assertFalse(parsed["fullChainProofPassed"])
        self.assertNotIn(b"Microsoft Windows", result.stdout)

    def test_cli_exit_zero_is_not_production_acceptance(self):
        result = self.run_cli(json.dumps(proof(True)).encode())
        self.assertEqual(0, result.returncode); self.assertFalse(json.loads(result.stdout)["productionAccepted"])

    def test_bad_json_duplicate_keys_constants_and_oversize_are_fixed_redacted_errors(self):
        good = json.dumps(proof())
        for content in (b"SECRET", b"[]", b"null", b"NaN", b"{\"SECRET\":Infinity}",
                        ('{"result":null,' + good[1:]).encode(),
                        good.replace('"port": 43210', '"port": 43210, "port": 43210').encode(),
                        b" " * (verifier.MAX_REPORT_BYTES + 1), b"\xff", b"[" * 5000):
            with self.subTest(size=len(content)):
                result = self.run_cli(content)
                self.assertEqual(3, result.returncode); self.assertEqual(b"", result.stderr)
                self.assertEqual("invalid-evidence", json.loads(result.stdout)["outcome"])
                self.assertNotIn(b"SECRET", result.stdout)

    def test_exact_report_bound_is_accepted_but_not_as_chain_success(self):
        data = json.dumps(proof()).encode()
        result = self.run_cli(data + b" " * (verifier.MAX_REPORT_BYTES - len(data)))
        self.assertEqual(2, result.returncode)

    def test_directory_is_not_a_report(self):
        with tempfile.TemporaryDirectory(prefix="chain-repro-dir-") as directory:
            with self.assertRaises(verifier.InvalidEvidence):
                verifier.read_report(Path(directory))

    def test_symlink_or_reparse_ancestor_is_refused_before_open(self):
        for mode, attributes in ((stat.S_IFLNK, 0), (stat.S_IFREG, stat.FILE_ATTRIBUTE_REPARSE_POINT)):
            with self.subTest(mode=mode, attributes=attributes):
                clean = SimpleNamespace(st_mode=stat.S_IFREG, st_file_attributes=0)
                blocked = SimpleNamespace(st_mode=mode, st_file_attributes=attributes)
                with mock.patch.object(Path, "lstat", side_effect=[clean, blocked]), mock.patch.object(Path, "open") as opened:
                    with self.assertRaises(verifier.InvalidEvidence):
                        verifier.read_report(Path("synthetic-child") / "report.json")
                    opened.assert_not_called()

    def test_missing_path_and_bad_arguments_never_echo_them(self):
        for args in ([], ["SECRET-not-a-path"], ["SECRET", "EXTRA"]):
            result = subprocess.run([sys.executable, "-B", str(TOOL), *args], capture_output=True, timeout=15)
            self.assertEqual(3, result.returncode); self.assertNotIn(b"SECRET", result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
