from __future__ import annotations

import contextlib
import io
import json
import ssl
import sys
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import otlp_roots_only_peer as peer


def verification_error(code=20):
    error = ssl.SSLCertVerificationError(1, "test-only missing issuer")
    error.verify_code = code
    return error


class RootsOnlyPeerTests(unittest.TestCase):
    def test_exact_tls12_protocol(self):
        context = Mock()
        peer.configure_protocol(context, "TLSv1.2")
        self.assertEqual(ssl.TLSVersion.TLSv1_2, context.minimum_version)
        self.assertEqual(context.minimum_version, context.maximum_version)

    def test_exact_tls13_protocol(self):
        context = Mock()
        peer.configure_protocol(context, "TLSv1.3")
        self.assertEqual(ssl.TLSVersion.TLSv1_3, context.minimum_version)
        self.assertEqual(context.minimum_version, context.maximum_version)

    def test_unknown_protocol_does_not_fallback(self):
        with self.assertRaises(KeyError):
            peer.configure_protocol(Mock(), "TLSv1.1")

    def test_server_requires_one_explicit_root_without_default_trust(self):
        context = Mock()
        context.cert_store_stats.return_value = {"x509": 1, "x509_ca": 1, "crl": 0}
        with patch.object(peer.ssl, "SSLContext", return_value=context) as constructor:
            self.assertIs(context, peer.server_context(Path("fixture"), "TLSv1.2"))
        constructor.assert_called_once_with(ssl.PROTOCOL_TLS_SERVER)
        context.load_verify_locations.assert_called_once_with(cafile=Path("fixture/client-root.pem"))
        context.load_default_certs.assert_not_called()
        context.set_default_verify_paths.assert_not_called()
        self.assertEqual(ssl.CERT_REQUIRED, context.verify_mode)

    def test_extra_or_missing_certificates_in_peer_store_are_rejected(self):
        for stats in ({"x509": 2, "x509_ca": 2, "crl": 0}, {"x509": 2, "x509_ca": 1, "crl": 0},
                      {"x509": 0, "x509_ca": 0, "crl": 0}, {"x509": 1, "x509_ca": 0, "crl": 0}):
            with self.subTest(stats=stats), patch.object(peer.ssl, "SSLContext") as constructor:
                constructor.return_value.cert_store_stats.return_value = stats
                with self.assertRaises(ValueError):
                    peer.server_context(Path("fixture"), "TLSv1.2")

    def test_reference_client_uses_full_chain_or_leaf_explicitly(self):
        for leaf_only, name in ((True, "client-leaf.pem"), (False, "client.pem")):
            with self.subTest(leaf_only=leaf_only), patch.object(peer.ssl, "SSLContext") as constructor:
                peer.reference_client(Path("fixture"), "TLSv1.3", leaf_only)
                context = constructor.return_value
                context.load_cert_chain.assert_called_once_with(Path("fixture") / name, Path("fixture/client.key"))
                context.load_verify_locations.assert_called_once_with(cafile=Path("fixture/collector-root.pem"))
                context.load_default_certs.assert_not_called()

    def test_controls_require_full_chain_acceptance_and_missing_issuer_rejection(self):
        with patch.object(peer, "server_context"), patch.object(peer, "reference_client") as client, \
                patch.object(peer, "reference_exchange", side_effect=[None, verification_error()]):
            self.assertEqual({"fullChainReferencePassed": True, "leafOnlyReferenceRejected": True},
                             peer.verify_reference_controls(Path("fixture"), "TLSv1.3"))
            self.assertEqual([False, True], [call.args[2] for call in client.call_args_list])

    def test_failure_of_full_chain_control_is_not_success(self):
        with patch.object(peer, "server_context"), patch.object(peer, "reference_client"), \
                patch.object(peer, "reference_exchange", side_effect=verification_error()):
            with self.assertRaises(ssl.SSLCertVerificationError):
                peer.verify_reference_controls(Path("fixture"), "TLSv1.2")

    def test_negative_control_success_is_rejected(self):
        with patch.object(peer, "server_context"), patch.object(peer, "reference_client"), \
                patch.object(peer, "reference_exchange", return_value=None):
            with self.assertRaises(ValueError):
                peer.verify_reference_controls(Path("fixture"), "TLSv1.2")

    def test_unrelated_verification_error_is_not_a_valid_negative_control(self):
        with patch.object(peer, "server_context"), patch.object(peer, "reference_client"), \
                patch.object(peer, "reference_exchange", side_effect=[None, verification_error(10)]):
            with self.assertRaises(ValueError):
                peer.verify_reference_controls(Path("fixture"), "TLSv1.2")

    def test_negative_control_transport_error_does_not_count_as_chain_rejection(self):
        with patch.object(peer, "server_context"), patch.object(peer, "reference_client"), \
                patch.object(peer, "reference_exchange", side_effect=[None, TimeoutError()]):
            with self.assertRaises(TimeoutError):
                peer.verify_reference_controls(Path("fixture"), "TLSv1.2")

    def test_memory_transfer_preserves_bytes_and_count(self):
        source, target = ssl.MemoryBIO(), ssl.MemoryBIO()
        data = b"a" * 32769
        source.write(data)
        self.assertEqual(len(data) + 7, peer.transfer(source, target, 7))
        self.assertEqual(data, target.read())

    def test_memory_transfer_rejects_over_limit_before_writing(self):
        source, target = ssl.MemoryBIO(), ssl.MemoryBIO()
        source.write(b"ab")
        with self.assertRaises(ValueError):
            peer.transfer(source, target, peer.MAX_TRANSFER - 1)
        self.assertEqual(0, target.pending)

    def test_memory_transfer_allows_exact_limit(self):
        source, target = ssl.MemoryBIO(), ssl.MemoryBIO()
        source.write(b"a")
        self.assertEqual(peer.MAX_TRANSFER, peer.transfer(source, target, peer.MAX_TRANSFER - 1))

    def test_request_reassembles_fragmented_terminator(self):
        request = bytearray()
        self.assertFalse(peer.append_request(request, b"GET / HTTP/1.1\r\n\r"))
        self.assertTrue(peer.append_request(request, b"\n"))

    def test_request_rejects_empty_read(self):
        with self.assertRaises(EOFError):
            peer.append_request(bytearray(), b"")

    def test_request_rejects_oversized_data_without_appending(self):
        request = bytearray(b"a" * peer.MAX_REQUEST)
        with self.assertRaises(ValueError):
            peer.append_request(request, b"\r\n\r\n")
        self.assertEqual(peer.MAX_REQUEST, len(request))

    def test_absolute_deadline_cannot_be_extended_by_activity(self):
        with patch.object(peer.time, "monotonic", return_value=11):
            self.assertEqual(4, peer.remaining(15))
            with self.assertRaises(TimeoutError):
                peer.remaining(11)

    def test_actual_peer_verification_failure_never_reports_http_success(self):
        context = Mock()
        context.wrap_bio.return_value.do_handshake.side_effect = verification_error()
        with patch.object(peer.time, "monotonic", return_value=1):
            result = peer.exchange(Mock(), context, 5)
        self.assertFalse(result["requestReceived"])
        self.assertEqual("SSLCertVerificationError", result["peerError"])
        self.assertEqual(20, result["verifyCode"])
        self.assertIsNone(result["protocol"])

    def test_argument_error_is_nonzero_and_structured(self):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(2, peer.main([]))
        self.assertEqual("harness-error", json.loads(output.getvalue())["kind"])

    def test_control_failure_prevents_listener_and_redacts_exception_details(self):
        output = io.StringIO()
        with patch.object(peer, "verify_reference_controls", side_effect=ValueError("PRIVATE-KEY-SENTINEL")), \
                patch.object(peer.socket, "socket") as listener, contextlib.redirect_stdout(output):
            self.assertEqual(2, peer.main([str(Path(__file__).parent), "TLSv1.2"]))
        listener.assert_not_called()
        self.assertNotIn("PRIVATE-KEY-SENTINEL", output.getvalue())
        self.assertNotIn("port", json.loads(output.getvalue()))


def tls_record(payload: bytes, kind: int = 22) -> bytes:
    return bytes([kind, 3, 3]) + len(payload).to_bytes(2, "big") + payload


def tls_handshake(payload: bytes, kind: int = 11) -> bytes:
    return bytes([kind]) + len(payload).to_bytes(3, "big") + payload


def certificate_vector(*certificates: bytes) -> bytes:
    vector = b"".join(len(cert).to_bytes(3, "big") + cert for cert in certificates)
    return tls_handshake(len(vector).to_bytes(3, "big") + vector)


class Tls12WireObservationTests(unittest.TestCase):
    def observe(self, data):
        observer = peer.Tls12ClientCertificateObserver()
        observer.feed(data)
        return observer.snapshot()

    def assert_invalid(self, data):
        result = self.observe(data)
        self.assertEqual("invalid", result["status"])
        self.assertEqual([], result["certificateSha256"])
        self.assertIsNone(result["certificateCount"])

    def test_full_chain_has_ordered_der_fingerprints(self):
        import hashlib
        certs = [b"leaf", b"lower", b"upper"]
        result = self.observe(tls_record(certificate_vector(*certs)))
        self.assertEqual("observed", result["status"])
        self.assertEqual(3, result["certificateCount"])
        self.assertEqual([hashlib.sha256(c).hexdigest() for c in certs], result["certificateSha256"])

    def test_every_network_split_preserves_observation(self):
        data = tls_record(certificate_vector(b"leaf", b"issuer"))
        expected = self.observe(data)
        for index in range(len(data) + 1):
            with self.subTest(index=index):
                observer = peer.Tls12ClientCertificateObserver()
                observer.feed(data[:index]); observer.feed(data[index:])
                self.assertEqual(expected, observer.snapshot())

    def test_byte_at_a_time_network_fragmentation(self):
        observer = peer.Tls12ClientCertificateObserver()
        for value in tls_record(certificate_vector(b"leaf")):
            observer.feed(bytes([value]))
        self.assertEqual(1, observer.snapshot()["certificateCount"])

    def test_handshake_can_span_records_and_follow_other_messages(self):
        message = certificate_vector(b"leaf", b"issuer")
        data = tls_record(tls_handshake(b"hello", 1) + message[:2])
        data += tls_record(message[2:7]) + tls_record(message[7:] + tls_handshake(b"key", 16))
        self.assertEqual(2, self.observe(data)["certificateCount"])

    def test_empty_certificate_message_is_observed_not_success(self):
        result = self.observe(tls_record(certificate_vector()))
        self.assertEqual("observed", result["status"])
        self.assertEqual(0, result["certificateCount"])

    def test_duplicate_certificate_message_is_invalid(self):
        self.assert_invalid(tls_record(certificate_vector(b"leaf") * 2))

    def test_vector_length_mismatch_is_invalid(self):
        for payload in (b"\0\0\x07\0\0\x03abc", b"\0\0\x05\0\0\x03abc"):
            with self.subTest(payload=payload): self.assert_invalid(tls_record(tls_handshake(payload)))

    def test_short_vector_header_is_invalid(self):
        for payload in (b"", b"\0", b"\0\0"):
            with self.subTest(payload=payload): self.assert_invalid(tls_record(tls_handshake(payload)))

    def test_truncated_certificate_length_is_invalid(self):
        self.assert_invalid(tls_record(tls_handshake(b"\0\0\x02\0\0")))

    def test_certificate_length_exceeding_vector_is_invalid(self):
        self.assert_invalid(tls_record(tls_handshake(b"\0\0\x04\0\0\x03x")))

    def test_zero_length_der_entry_is_invalid(self):
        self.assert_invalid(tls_record(certificate_vector(b"")))

    def test_more_than_sixteen_certificates_is_invalid(self):
        self.assert_invalid(tls_record(certificate_vector(*([b"x"] * 17))))

    def test_sixteen_certificates_can_be_observed(self):
        self.assertEqual(16, self.observe(tls_record(certificate_vector(*([b"x"] * 16))))["certificateCount"])

    def test_oversized_record_is_rejected_from_header_only(self):
        self.assert_invalid(b"\x16\x03\x03\x40\x01")

    def test_oversized_handshake_is_rejected_before_body(self):
        self.assert_invalid(tls_record(b"\x0b\xff\xff\xff"))

    def test_total_transfer_is_bounded(self):
        observer = peer.Tls12ClientCertificateObserver()
        for _ in range(peer.MAX_TRANSFER // 5 + 1): observer.feed(tls_record(b""))
        self.assertEqual("invalid", observer.snapshot()["status"])

    def test_oversized_input_is_not_retained(self):
        observer = peer.Tls12ClientCertificateObserver()
        observer.feed(b"x" * (peer.MAX_TRANSFER + 1))
        self.assertEqual("invalid", observer.snapshot()["status"])
        self.assertLessEqual(len(observer._records) + len(observer._handshakes), peer.MAX_TRANSFER)

    def test_incomplete_record_or_handshake_is_not_observed(self):
        for data in (b"\x16", b"\x16\x03\x03\0\x04x", tls_record(b"\x0b\0\0"), tls_record(b"\x0b\0\0\x10x")):
            with self.subTest(data=data):
                result = self.observe(data)
                self.assertEqual("incomplete", result["status"])
                self.assertIsNone(result["certificateCount"])

    def test_absent_certificate_is_explicit(self):
        self.assertEqual("not-observed", self.observe(tls_record(tls_handshake(b"hello", 1)))["status"])

    def test_ciphertext_is_not_parsed_as_another_certificate(self):
        data = tls_record(certificate_vector(b"leaf")) + tls_record(b"\x01", 20)
        expected = self.observe(data)
        self.assertEqual(expected, self.observe(data + tls_record(certificate_vector(b"fake"))))

    def test_later_ciphertext_is_not_retained(self):
        observer = peer.Tls12ClientCertificateObserver()
        observer.feed(tls_record(certificate_vector(b"leaf")) + tls_record(b"\x01", 20))
        expected = observer.snapshot(); observer.feed(b"encrypted" * peer.MAX_TRANSFER)
        self.assertEqual(expected, observer.snapshot())

    def test_malformed_cipher_switch_is_invalid(self):
        for payload in (b"", b"\x02", b"\x01\x01"):
            with self.subTest(payload=payload): self.assert_invalid(tls_record(payload, 20))

    def test_cipher_switch_cannot_hide_incomplete_handshake(self):
        self.assert_invalid(tls_record(b"\x0b\0") + tls_record(b"\x01", 20))

    def test_invalid_record_type_or_version_is_not_observed(self):
        for data in (tls_record(b"", 99), b"\x16\x02\x03\0\0", b"\x16\x03\x04\0\0"):
            with self.subTest(data=data): self.assert_invalid(data)

    def test_invalid_observer_is_sticky_and_redacted(self):
        observer = peer.Tls12ClientCertificateObserver(); observer.feed(b"secret" * peer.MAX_TRANSFER)
        observer.feed(tls_record(certificate_vector(b"private-key-sentinel")))
        serialized = json.dumps(observer.snapshot())
        self.assertEqual("invalid", observer.snapshot()["status"])
        self.assertNotIn("secret", serialized); self.assertNotIn("private-key-sentinel", serialized)

    def test_result_mutation_cannot_change_internal_fingerprints(self):
        observer = peer.Tls12ClientCertificateObserver(); observer.feed(tls_record(certificate_vector(b"leaf")))
        result = observer.snapshot(); result["certificateSha256"].clear()
        self.assertEqual(1, len(observer.snapshot()["certificateSha256"]))

    def test_tls13_never_claims_plaintext_wire_inventory(self):
        context = Mock(); context.minimum_version = context.maximum_version = ssl.TLSVersion.TLSv1_3
        context.wrap_bio.return_value.do_handshake.side_effect = verification_error()
        with patch.object(peer.time, "monotonic", return_value=1): result = peer.exchange(Mock(), context, 5)
        self.assertEqual("not-applicable-tls13", result["clientCertificateWire"]["status"])
        self.assertIsNone(result["clientCertificateWire"]["certificateCount"])
        self.assertEqual(20, result["verifyCode"])

    def test_observation_does_not_override_real_tls_failure(self):
        context = Mock(); context.minimum_version = context.maximum_version = ssl.TLSVersion.TLSv1_2
        context.wrap_bio.return_value.do_handshake.side_effect = verification_error()
        with patch.object(peer.time, "monotonic", return_value=1): result = peer.exchange(Mock(), context, 5)
        self.assertFalse(result["requestReceived"]); self.assertEqual(20, result["verifyCode"])
        self.assertEqual("not-observed", result["clientCertificateWire"]["status"])

    def test_invalid_observation_does_not_replace_openssl_outcome(self):
        context = Mock(); context.minimum_version = context.maximum_version = ssl.TLSVersion.TLSv1_2
        context.wrap_bio.return_value.do_handshake.side_effect = [ssl.SSLWantReadError(), verification_error()]
        connection = Mock(); connection.recv.return_value = b"secret-sentinel"
        with patch.object(peer.time, "monotonic", return_value=1): result = peer.exchange(connection, context, 5)
        self.assertFalse(result["requestReceived"]); self.assertEqual(20, result["verifyCode"])
        self.assertEqual("invalid", result["clientCertificateWire"]["status"])
        self.assertNotIn("secret-sentinel", json.dumps(result))

    def test_tap_preserves_exact_bytes_sent_to_memory_bio(self):
        source = ssl.MemoryBIO(); target = ssl.MemoryBIO(); data = tls_record(certificate_vector(b"leaf"))
        source.write(data); observer = peer.Tls12ClientCertificateObserver()
        self.assertEqual(len(data), peer.transfer(source, target, 0, observer))
        self.assertEqual(data, target.read()); self.assertEqual(1, observer.snapshot()["certificateCount"])


if __name__ == "__main__":
    unittest.main()
