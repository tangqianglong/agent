"""Payload-contract tests: memory-only; no ISO, fixture files or live requests."""
from email.message import Message
import hashlib
import http.client
import importlib
import io
import unittest
from unittest import mock


class Response:
    def __init__(self, body, *, url, length=None, chunk_size=None):
        self.body = io.BytesIO(body)
        self.headers = Message()
        self.headers["Content-Length"] = str(len(body) if length is None else length)
        self.status = 200
        self.url = url
        self.chunk_size = chunk_size
        self.read_sizes = []
        self.closed = False

    def geturl(self):
        return self.url

    def read(self, count):
        self.read_sizes.append(count)
        return self.body.read(min(count, self.chunk_size) if self.chunk_size else count)

    def read1(self, count):
        return self.read(count)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.closed = True


class Staging(io.BytesIO):
    def __init__(self):
        super().__init__()
        self.flushes = 0

    def flush(self):
        self.flushes += 1
        super().flush()


class LocalRuntimeMediaTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.media = importlib.import_module("tools.ci.local_runtime_media")

    def setUp(self):
        self.body = b"bounded-test-media"
        self.pin = self.media.MediaPin(
            self.media.UBUNTU_ISO.url, len(self.body), hashlib.sha256(self.body).hexdigest())
        self.staging = Staging()
        self.checked = []

    def response(self, body=None, **kwargs):
        return Response(self.body if body is None else body, url=self.pin.url, **kwargs)

    def copy(self, response=None, *, staging=None, storage_check=None, clock=None):
        return self.media._copy_verified_response(
            response or self.response(), self.staging if staging is None else staging,
            self.pin, storage_check=storage_check or self.checked.append,
            deadline=100.0, clock=clock or (lambda: 0.0))

    def test_production_pin_matches_signature_verified_metadata(self):
        self.assertEqual("https://releases.ubuntu.com/24.04/ubuntu-24.04.5-live-server-amd64.iso",
                         self.media.UBUNTU_ISO.url)
        self.assertEqual(4080486400, self.media.UBUNTU_ISO.size)
        self.assertEqual("97f3d7ffb032c3eb3b23d2c8be9cc76e60c2c1f2c0146ba5ba9fe01cafae0fd8",
                         self.media.UBUNTU_ISO.sha256)
        self.assertEqual("843938DF228D22F7B3742BC0D94AA3F0EFE21092",
                         self.media.CHECKSUM_SIGNER_FINGERPRINT)
        self.assertEqual("728064ecf411f4ab702d9c3ca0a938ce672771424c028a1b52b2449f7eb5a068",
                         self.media.CHECKSUM_DOCUMENT_SHA256)

    def test_exact_payload_returns_receipt_and_flushes_without_owning_staging(self):
        result = self.copy()
        self.assertEqual(self.body, self.staging.getvalue())
        self.assertEqual(len(self.body), result.bytes_written)
        self.assertEqual(self.pin.sha256, result.sha256)
        self.assertEqual(1, self.staging.flushes)
        self.assertFalse(self.staging.closed)
        self.assertEqual([len(self.body), 0], self.checked)

    def test_arbitrary_small_transport_chunks_are_not_truncation(self):
        response = self.response(chunk_size=2)
        result = self.copy(response)
        self.assertEqual(len(self.body), result.bytes_written)
        self.assertEqual(self.body, self.staging.getvalue())
        self.assertTrue(all(0 < n <= self.media.CHUNK_BYTES for n in response.read_sizes))
        self.assertEqual(0, self.checked[-1])
        self.assertEqual(list(range(len(self.body), 0, -2)), self.checked[:-1])

    def test_invalid_status_rejected_before_read_or_write(self):
        for status in (206, 301, 302, 401, 403, 429, 500, None, "200"):
            with self.subTest(status=status):
                response = self.response()
                response.status = status
                with self.assertRaises(self.media.MediaError):
                    self.copy(response)
                self.assertEqual([], response.read_sizes)
        self.assertEqual(b"", self.staging.getvalue())

    def test_unexpected_effective_url_rejected_before_read(self):
        for url in (self.pin.url + "?x=1", self.pin.url + "#x", "http://releases.ubuntu.com/a",
                    "https://other.example/a", "file:///F:/anything"):
            with self.subTest(url=url):
                response = self.response()
                response.url = url
                with self.assertRaises(self.media.MediaError):
                    self.copy(response)
                self.assertEqual([], response.read_sizes)

    def test_missing_duplicate_or_noncanonical_content_length_rejected(self):
        n = str(len(self.body))
        for values in ([], [n, n], [n, "1"], ["+" + n], ["0" + n], [" " + n],
                       [n + " "], [n + ", " + n], ["-1"], ["0"], ["NaN"], ["9999999999999"]):
            with self.subTest(values=values):
                response = self.response()
                del response.headers["Content-Length"]
                for value in values:
                    response.headers["Content-Length"] = value
                with self.assertRaises(self.media.MediaError):
                    self.copy(response)
                self.assertEqual([], response.read_sizes)

    def test_range_transfer_and_content_encoding_rejected(self):
        for name, value in (("Content-Range", "bytes 0-1/18"),
                            ("Transfer-Encoding", "chunked"), ("Transfer-Encoding", "identity"),
                            ("Content-Encoding", "gzip"), ("Content-Encoding", "identity")):
            with self.subTest(name=name, value=value):
                response = self.response()
                response.headers[name] = value
                with self.assertRaises(self.media.MediaError):
                    self.copy(response)
                self.assertEqual([], response.read_sizes)

    def test_truncation_retains_partial_staging_without_receipt(self):
        response = self.response(self.body[:-1], length=len(self.body))
        with self.assertRaisesRegex(self.media.MediaError, "length"):
            self.copy(response)
        self.assertEqual(self.body[:-1], self.staging.getvalue())
        self.assertEqual(0, self.staging.flushes)
        self.assertFalse(self.staging.closed)

    def test_visible_overrun_is_not_written(self):
        response = self.response(self.body + b"x", length=len(self.body))
        with self.assertRaisesRegex(self.media.MediaError, "length"):
            self.copy(response)
        self.assertLessEqual(len(self.staging.getvalue()), len(self.body))
        self.assertEqual(0, self.staging.flushes)

    def test_wrong_digest_does_not_flush_or_return_receipt(self):
        with self.assertRaisesRegex(self.media.MediaError, "SHA256"):
            self.copy(self.response(b"X" + self.body[1:]))
        self.assertEqual(0, self.staging.flushes)
        self.assertFalse(self.staging.closed)

    def test_invalid_reader_result_is_rejected(self):
        for value in (None, "text", memoryview(b"a"), b"x" * (self.media.CHUNK_BYTES + 1)):
            with self.subTest(type=type(value).__name__):
                response = self.response()
                response.read = mock.Mock(return_value=value)
                with self.assertRaises(self.media.MediaError):
                    self.copy(response)
        self.assertEqual(b"", self.staging.getvalue())

    def test_transport_reads_do_not_wait_to_fill_a_whole_chunk(self):
        response = self.response()
        response.read = mock.Mock(side_effect=AssertionError("read(n) can aggregate slow peer reads"))
        response.read1 = mock.Mock(side_effect=[self.body, b""])
        result = self.copy(response)
        self.assertEqual(len(self.body), result.bytes_written)
        response.read.assert_not_called()
        self.assertEqual(2, response.read1.call_count)

    def test_real_stdlib_http_response_from_memory_obeys_exact_pin(self):
        raw = (b"HTTP/1.1 200 OK\r\nContent-Length: " + str(len(self.body)).encode()
               + b"\r\n\r\n" + self.body)
        connection = mock.Mock()
        connection.makefile.return_value = io.BytesIO(raw)
        with http.client.HTTPResponse(connection, method="GET", url=self.pin.url) as response:
            response.begin()
            response.url = self.pin.url  # Same adapter metadata that urllib sets.
            result = self.copy(response)
        self.assertEqual(self.body, self.staging.getvalue())
        self.assertEqual(self.pin.sha256, result.sha256)

    def test_real_http_framing_never_writes_hidden_trailing_wire_bytes(self):
        raw = (b"HTTP/1.1 200 OK\r\nContent-Length: " + str(len(self.body)).encode()
               + b"\r\n\r\n" + self.body + b"unused trailing wire data")
        connection = mock.Mock()
        connection.makefile.return_value = io.BytesIO(raw)
        with http.client.HTTPResponse(connection, method="GET", url=self.pin.url) as response:
            response.begin()
            response.url = self.pin.url  # Same adapter metadata that urllib sets.
            result = self.copy(response)
        self.assertEqual(self.body, self.staging.getvalue())
        self.assertEqual(len(self.body), result.bytes_written)

    def test_read_timeout_retains_partial_and_does_not_retry(self):
        response = self.response()
        response.read = mock.Mock(side_effect=[self.body[:2], TimeoutError("test timeout")])
        with self.assertRaises(self.media.MediaError):
            self.copy(response)
        self.assertEqual(self.body[:2], self.staging.getvalue())
        self.assertEqual(2, response.read.call_count)
        self.assertEqual(0, self.staging.flushes)

    def test_storage_rejection_prevents_next_write(self):
        check = mock.Mock(side_effect=[None, self.media.MediaError("capacity exhausted")])
        with self.assertRaisesRegex(self.media.MediaError, "capacity"):
            self.copy(self.response(chunk_size=2), storage_check=check)
        self.assertEqual(self.body[:2], self.staging.getvalue())
        self.assertEqual(0, self.staging.flushes)

    def test_storage_rechecked_at_end_before_flush(self):
        check = mock.Mock(side_effect=[None, self.media.MediaError("stop line")])
        with self.assertRaisesRegex(self.media.MediaError, "stop line"):
            self.copy(storage_check=check)
        self.assertEqual(self.body, self.staging.getvalue())
        self.assertEqual(0, self.staging.flushes)

    def test_short_none_boolean_and_failed_writes_never_return_receipt(self):
        for returned in (None, True, 0, len(self.body) - 1):
            with self.subTest(returned=returned):
                writer = mock.Mock()
                writer.write.return_value = returned
                with self.assertRaises(self.media.MediaError):
                    self.copy(staging=writer)
                writer.flush.assert_not_called()
        writer = mock.Mock()
        writer.write.side_effect = OSError("disk full")
        with self.assertRaises(self.media.MediaError):
            self.copy(staging=writer)
        writer.flush.assert_not_called()

    def test_flush_failure_is_not_success(self):
        writer = mock.Mock()
        writer.write.return_value = len(self.body)
        writer.flush.side_effect = OSError("flush failure")
        with self.assertRaises(self.media.MediaError):
            self.copy(staging=writer)

    def test_expired_deadline_prevents_read(self):
        response = self.response()
        with self.assertRaisesRegex(self.media.MediaError, "deadline"):
            self.copy(response, clock=lambda: 100.0)
        self.assertEqual([], response.read_sizes)
        self.assertEqual(b"", self.staging.getvalue())

    def test_deadline_expiring_during_read_prevents_write(self):
        current = [0.0]
        response = self.response()
        original_read = response.read
        def delayed_read(count):
            current[0] = 101.0
            return original_read(count)
        response.read = delayed_read
        with self.assertRaisesRegex(self.media.MediaError, "deadline"):
            self.copy(response, clock=lambda: current[0])
        self.assertEqual(b"", self.staging.getvalue())

    def test_deadline_expiring_during_flush_is_not_success(self):
        current = [0.0]
        writer = mock.Mock()
        writer.write.return_value = len(self.body)
        writer.flush.side_effect = lambda: current.__setitem__(0, 101.0)
        with self.assertRaisesRegex(self.media.MediaError, "deadline"):
            self.copy(staging=writer, clock=lambda: current[0])

    def test_invalid_deadline_and_clock_rejected(self):
        for value in (float("nan"), float("inf"), float("-inf")):
            with self.subTest(clock=value):
                with self.assertRaises(self.media.MediaError):
                    self.copy(clock=lambda: value)
                with self.assertRaises(self.media.MediaError):
                    self.media._copy_verified_response(
                        self.response(), self.staging, self.pin, storage_check=self.checked.append,
                        deadline=value, clock=lambda: 0.0)

    def test_invalid_pin_rejected_without_transport_activity(self):
        for size, digest in ((0, self.pin.sha256), (-1, self.pin.sha256), (True, self.pin.sha256),
                             (1, ""), (1, "0" * 63), (1, "g" * 64)):
            with self.subTest(size=size, digest=digest):
                with self.assertRaises(self.media.MediaError):
                    bad = self.media.MediaPin(self.pin.url, size, digest)
                    self.media._copy_verified_response(
                        self.response(), self.staging, bad, storage_check=self.checked.append,
                        deadline=100.0, clock=lambda: 0.0)
        self.assertEqual(b"", self.staging.getvalue())

    def test_public_fetch_reserves_storage_before_network_and_uses_fixed_pin(self):
        response = self.response()
        sentinel = object()
        with mock.patch.object(self.media, "_open_iso", return_value=response) as opener, \
             mock.patch.object(self.media, "_copy_verified_response", return_value=sentinel) as copy:
            result = self.media.fetch_verified_ubuntu_iso(self.staging, storage_check=self.checked.append)
        self.assertIs(sentinel, result)
        self.assertEqual([4080486400], self.checked)
        opener.assert_called_once_with()
        self.assertIs(self.media.UBUNTU_ISO, copy.call_args.args[2])
        self.assertTrue(response.closed)
        self.assertFalse(self.staging.closed)

    def test_initial_capacity_denial_never_opens_network(self):
        with mock.patch.object(self.media, "_open_iso") as opener:
            with self.assertRaisesRegex(self.media.MediaError, "capacity"):
                self.media.fetch_verified_ubuntu_iso(
                    self.staging, storage_check=mock.Mock(side_effect=self.media.MediaError("capacity")))
            opener.assert_not_called()

    def test_failed_fetch_closes_response_without_retry_or_staging_cleanup(self):
        response = self.response()
        with mock.patch.object(self.media, "_open_iso", return_value=response) as opener, \
             mock.patch.object(self.media, "_copy_verified_response", side_effect=self.media.MediaError("bad")):
            with self.assertRaises(self.media.MediaError):
                self.media.fetch_verified_ubuntu_iso(self.staging, storage_check=self.checked.append)
            opener.assert_called_once_with()
        self.assertTrue(response.closed)
        self.assertFalse(self.staging.closed)

    def test_request_uses_fixed_https_pin_identity_encoding_and_bounded_timeout(self):
        with mock.patch.object(self.media.urllib.request, "build_opener") as factory:
            self.media._open_iso()
        request = factory.return_value.open.call_args.args[0]
        self.assertEqual(self.media.UBUNTU_ISO.url, request.full_url)
        self.assertEqual("GET", request.get_method())
        self.assertEqual("identity", request.get_header("Accept-encoding"))
        self.assertEqual(20, factory.return_value.open.call_args.kwargs["timeout"])
        self.assertTrue(any(isinstance(h, self.media.NoRedirect) for h in factory.call_args.args))

    def test_redirects_are_rejected_without_changing_origin_or_protocol(self):
        handler = self.media.NoRedirect()
        for code in (301, 302, 303, 307, 308):
            for target in (self.pin.url, "https://other.example/x", "http://releases.ubuntu.com/x"):
                with self.subTest(code=code, target=target):
                    with self.assertRaises(self.media.MediaError):
                        handler.redirect_request(None, None, code, "redirect", {}, target)


if __name__ == "__main__":
    unittest.main()
