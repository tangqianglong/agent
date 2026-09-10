from __future__ import annotations

from contextlib import contextmanager, redirect_stderr, redirect_stdout
from copy import deepcopy
import io
import json
from pathlib import Path
import sys
import unittest
from unittest import mock

from tools.ci import validate_pushed_image_reference as validator


class ObservedStream(io.BytesIO):
    def __init__(self, raw: bytes) -> None:
        super().__init__(raw)
        self.read_sizes: list[int] = []

    def read(self, size: int = -1) -> bytes:
        self.read_sizes.append(size)
        return super().read(size)


class PushedImageEvidenceJsonTests(unittest.TestCase):
    reference = "ghcr.io/acme/coding-agent-sandbox@sha256:" + "a" * 64
    local_id = "sha256:" + "b" * 64

    def payload(self) -> list[dict[str, object]]:
        return [{
            "Id": self.local_id,
            "RepoDigests": [self.reference],
            "Os": "linux",
            "Architecture": "amd64",
            "RootFS": {"Type": "layers", "Layers": ["sha256:" + "c" * 64]},
        }]

    def raw(self) -> bytes:
        return json.dumps(self.payload()).encode("utf-8")

    @contextmanager
    def input(self, raw: bytes):
        stream = ObservedStream(raw)
        # read_text remains mocked for negative controls against the parent;
        # the repaired implementation must use the bounded binary stream.
        with mock.patch.object(Path, "is_file", return_value=True), \
                mock.patch.object(Path, "read_text", side_effect=lambda **_: raw.decode("utf-8")), \
                mock.patch.object(Path, "open", return_value=stream):
            yield stream

    def validate_raw(self, raw: bytes) -> dict[str, object]:
        with self.input(raw):
            return validator.validate_inspect(Path("synthetic-inspect.json"), self.reference)

    def with_metadata(self, value: str) -> bytes:
        return self.raw().replace(b'"Os":', ('"Metadata": ' + value + ', "Os":').encode("utf-8"))

    def cli(self, raw: bytes, *, failure_on_write: int | None = None):
        receipts = []
        writes = 0

        def persist(_path, summary):
            nonlocal writes
            writes += 1
            if writes == failure_on_write:
                raise OSError("synthetic persistence failure")
            receipts.append(deepcopy(summary))

        stdout, stderr = io.StringIO(), io.StringIO()
        args = ["validator", "--image-inspect", "synthetic-inspect.json",
                "--expected-reference", self.reference, "--output", "synthetic-result.json"]
        with self.input(raw), mock.patch.object(sys, "argv", args), \
                mock.patch.object(validator, "write_summary", side_effect=persist), \
                redirect_stdout(stdout), redirect_stderr(stderr):
            code = validator.main()
        return code, receipts, stdout.getvalue(), stderr.getvalue()

    def test_policy_limits_are_not_relaxed(self) -> None:
        self.assertEqual(4 * 1024 * 1024, validator.MAX_INSPECT_BYTES)
        self.assertEqual(64, validator.MAX_INSPECT_DEPTH)

    def test_valid_payload_retains_existing_summary_schema(self) -> None:
        result = self.validate_raw(self.raw())
        self.assertEqual({
            "repository": "ghcr.io/acme/coding-agent-sandbox",
            "registryDigest": "sha256:" + "a" * 64,
            "exactReference": self.reference,
            "localImageId": self.local_id,
            "repoDigestVerified": True,
            "repoDigests": [self.reference],
            "os": "linux", "architecture": "amd64", "rootFsLayerCount": 1,
        }, result)

    def test_duplicate_identity_platform_and_rootfs_members_are_rejected(self) -> None:
        image = self.payload()[0]
        for name, invalid in (("Id", "mutable"), ("RepoDigests", []), ("Os", "windows"),
                              ("Architecture", "arm64"), ("RootFS", {})):
            with self.subTest(member=name):
                accepted = json.dumps(name) + ": " + json.dumps(image[name])
                ambiguous = json.dumps(name) + ": " + json.dumps(invalid) + ", " + accepted
                raw = self.raw().replace(accepted.encode(), ambiguous.encode())
                self.assertNotEqual(self.raw(), raw)
                with self.assertRaisesRegex(ValueError, "duplicate JSON member"):
                    self.validate_raw(raw)

    def test_duplicate_identical_values_are_still_rejected(self) -> None:
        raw = self.raw().replace(b'"Os": "linux"', b'"Os": "linux", "Os": "linux"')
        with self.assertRaisesRegex(ValueError, "duplicate JSON member"):
            self.validate_raw(raw)

    def test_conflicting_digest_cannot_pass_in_either_member_order(self) -> None:
        for values in (([], [self.reference]), ([self.reference], [])):
            with self.subTest(values=values):
                member = '"RepoDigests": ' + json.dumps([self.reference])
                duplicate = ', '.join('"RepoDigests": ' + json.dumps(v) for v in values)
                with self.assertRaisesRegex(ValueError, "duplicate JSON member"):
                    self.validate_raw(self.raw().replace(member.encode(), duplicate.encode()))

    def test_escaped_decoded_member_collisions_are_rejected(self) -> None:
        raw = self.raw().replace(b'"Id":', br'"\u0049d": "mutable", "Id":')
        with self.assertRaisesRegex(ValueError, "duplicate JSON member"):
            self.validate_raw(raw)

    def test_nested_rootfs_duplicate_is_rejected(self) -> None:
        raw = self.raw().replace(b'"Type": "layers"', b'"Type": "invalid", "Type": "layers"')
        with self.assertRaisesRegex(ValueError, "duplicate JSON member"):
            self.validate_raw(raw)

    def test_duplicate_inside_ignored_metadata_array_is_rejected(self) -> None:
        raw = self.with_metadata('[{"private-token": "secret-one", "private-token": "secret-two"}]')
        with self.assertRaisesRegex(ValueError, "duplicate JSON member") as caught:
            self.validate_raw(raw)
        self.assertNotIn("private-token", str(caught.exception))
        self.assertNotIn("secret", str(caught.exception))

    def test_unicode_escaped_duplicate_names_are_rejected(self) -> None:
        raw = self.with_metadata('{"caf' + chr(233) + '": 1, "caf' + chr(92) + 'u00e9": 2}')
        with self.assertRaisesRegex(ValueError, "duplicate JSON member"):
            self.validate_raw(raw)

    def test_same_name_in_separate_objects_is_not_a_duplicate(self) -> None:
        raw = self.with_metadata('[{"version": 1}, {"version": 2}]')
        self.assertTrue(self.validate_raw(raw)["repoDigestVerified"])

    def test_valid_finite_numbers_and_other_json_values_remain_supported(self) -> None:
        raw = self.with_metadata('[0, -7, 1.25, 1e20, 1e-999, true, false, null, "text", {}]')
        self.assertTrue(self.validate_raw(raw)["repoDigestVerified"])

    def test_nonstandard_constants_are_rejected_at_any_depth(self) -> None:
        for token in ("NaN", "Infinity", "-Infinity"):
            with self.subTest(token=token):
                with self.assertRaisesRegex(ValueError, "non-finite JSON number"):
                    self.validate_raw(self.with_metadata('[{"ignored": ' + token + '}]'))

    def test_numeric_overflow_to_nonfinite_is_rejected(self) -> None:
        for token in ("1e999", "-1e999"):
            with self.subTest(token=token):
                with self.assertRaisesRegex(ValueError, "non-finite JSON number"):
                    self.validate_raw(self.with_metadata(token))

    def test_exact_byte_limit_is_accepted_and_stream_is_closed(self) -> None:
        raw = self.raw()
        with mock.patch.object(validator, "MAX_INSPECT_BYTES", len(raw)), self.input(raw) as stream:
            result = validator.validate_inspect(Path("synthetic-inspect.json"), self.reference)
        self.assertTrue(result["repoDigestVerified"])
        self.assertEqual([len(raw) + 1], stream.read_sizes)
        self.assertTrue(stream.closed)

    def test_over_limit_is_rejected_before_json_parser_runs(self) -> None:
        raw = self.raw() + b" " * 128
        maximum = len(self.raw())
        with mock.patch.object(validator, "MAX_INSPECT_BYTES", maximum), self.input(raw) as stream, \
                mock.patch.object(validator.json, "loads") as decode:
            with self.assertRaisesRegex(ValueError, "JSON byte limit"):
                validator.validate_inspect(Path("synthetic-inspect.json"), self.reference)
        decode.assert_not_called()
        self.assertEqual([maximum + 1], stream.read_sizes)
        self.assertTrue(stream.closed)

    def test_byte_limit_is_not_a_character_limit(self) -> None:
        raw = self.with_metadata('"' + chr(233) + '"')
        self.assertGreater(len(raw), len(raw.decode("utf-8")))
        with mock.patch.object(validator, "MAX_INSPECT_BYTES", len(raw) - 1):
            with self.assertRaisesRegex(ValueError, "JSON byte limit"):
                self.validate_raw(raw)

    def test_unsupported_encodings_bom_and_malformed_json_are_rejected(self) -> None:
        for raw in (b"\xff", b"\xef\xbb\xbf" + self.raw(), self.raw().decode().encode("utf-16"),
                    self.raw()[:-1], self.raw() + b"[]", b""):
            with self.subTest(prefix=raw[:8]):
                with self.assertRaisesRegex(ValueError, "well-formed bounded UTF-8 JSON"):
                    self.validate_raw(raw)

    def test_excessive_nesting_has_a_fixed_failure_not_recursion_traceback(self) -> None:
        with self.assertRaisesRegex(ValueError, "JSON nesting limit"):
            self.validate_raw(self.with_metadata("[" * 2048 + "0" + "]" * 2048))

    def test_exact_nesting_limit_is_accepted_and_next_container_rejected(self) -> None:
        with mock.patch.object(validator, "MAX_INSPECT_DEPTH", 6):
            self.assertTrue(self.validate_raw(self.with_metadata("[" * 4 + "0" + "]" * 4))["repoDigestVerified"])
            with self.assertRaisesRegex(ValueError, "JSON nesting limit"):
                self.validate_raw(self.with_metadata("[" * 5 + "0" + "]" * 5))

    def test_over_nested_input_is_rejected_before_json_parser_runs(self) -> None:
        with mock.patch.object(validator.json, "loads") as decode:
            with self.assertRaisesRegex(ValueError, "JSON nesting limit"):
                self.validate_raw(self.with_metadata("[" * 2048 + "0" + "]" * 2048))
        decode.assert_not_called()

    def test_delimiters_and_escaped_quotes_in_strings_do_not_count_as_depth(self) -> None:
        strings = ["[{" * 100, "]}" * 100, chr(34) + "[{" * 100,
                   chr(92) + chr(34) + "[{" * 100, chr(92) * 4 + "}"]
        with mock.patch.object(validator, "MAX_INSPECT_DEPTH", 4):
            self.assertTrue(self.validate_raw(self.with_metadata(json.dumps(strings)))["repoDigestVerified"])

    def test_parser_recursion_error_is_also_converted_to_fixed_failure(self) -> None:
        with mock.patch.object(validator.json, "loads", side_effect=RecursionError("private details")):
            with self.assertRaisesRegex(ValueError, "well-formed bounded UTF-8 JSON") as caught:
                self.validate_raw(self.raw())
        self.assertNotIn("private details", str(caught.exception))

    def test_wrong_digest_is_still_rejected_after_strict_decode(self) -> None:
        raw = self.raw().replace(self.reference.encode(),
                                 ("ghcr.io/acme/other@sha256:" + "d" * 64).encode())
        with self.assertRaisesRegex(ValueError, "exact pushed registry digest"):
            self.validate_raw(raw)

    def test_wrong_platform_is_still_rejected_after_strict_decode(self) -> None:
        with self.assertRaisesRegex(ValueError, "architecture"):
            self.validate_raw(self.raw().replace(b'"amd64"', b'"arm64"'))

    def test_cli_valid_input_writes_initial_failure_then_success(self) -> None:
        code, receipts, stdout, stderr = self.cli(self.raw())
        self.assertEqual(0, code)
        self.assertEqual([False, True], [r["validationPassed"] for r in receipts])
        self.assertEqual("coding-agent-pushed-image-reference-evidence/v1", receipts[-1]["schema"])
        self.assertIn("evidence passed", stdout)
        self.assertEqual("", stderr)

    def test_cli_ambiguous_input_never_persists_a_success_receipt_or_secret(self) -> None:
        code, receipts, stdout, stderr = self.cli(
            self.with_metadata('{"private-token": "secret-one", "private-token": "secret-two"}'))
        self.assertEqual(1, code)
        self.assertEqual("", stdout)
        self.assertEqual(2, len(receipts))
        self.assertTrue(all(r["validationPassed"] is False and "image" not in r for r in receipts))
        self.assertIn("duplicate JSON member", receipts[-1]["validationError"])
        self.assertNotIn("private-token", json.dumps(receipts) + stderr)
        self.assertNotIn("secret-one", json.dumps(receipts) + stderr)

    def test_cli_nonfinite_and_deep_json_have_structured_fail_closed_receipts(self) -> None:
        for raw in (self.with_metadata("NaN"), self.with_metadata("[" * 2048 + "0" + "]" * 2048)):
            with self.subTest(size=len(raw)):
                code, receipts, stdout, stderr = self.cli(raw)
                self.assertEqual(1, code)
                self.assertFalse(receipts[-1]["validationPassed"])
                self.assertNotIn("image", receipts[-1])
                self.assertNotIn("Traceback", stderr)
                self.assertEqual("", stdout)

    def test_cli_over_limit_retains_expected_subject_without_success(self) -> None:
        with mock.patch.object(validator, "MAX_INSPECT_BYTES", len(self.raw()) - 1):
            code, receipts, stdout, _ = self.cli(self.raw())
        self.assertEqual(1, code)
        self.assertEqual(self.reference, receipts[-1]["expectedReference"])
        self.assertFalse(receipts[-1]["validationPassed"])
        self.assertNotIn("image", receipts[-1])
        self.assertEqual("", stdout)

    def test_success_persistence_failure_is_rewritten_as_failure_not_success(self) -> None:
        code, receipts, stdout, stderr = self.cli(self.raw(), failure_on_write=2)
        self.assertEqual(1, code)
        self.assertEqual([False, False], [r["validationPassed"] for r in receipts])
        self.assertNotIn("image", receipts[-1])
        self.assertIn("synthetic persistence failure", receipts[-1]["validationError"])
        self.assertEqual("", stdout)
        self.assertIn("validation failed", stderr)

    def test_initial_persistence_failure_does_not_authorize_inspection_success(self) -> None:
        code, receipts, stdout, _ = self.cli(self.raw(), failure_on_write=1)
        self.assertEqual(1, code)
        self.assertEqual([False], [r["validationPassed"] for r in receipts])
        self.assertNotIn("image", receipts[0])
        self.assertEqual("", stdout)


if __name__ == "__main__":
    unittest.main()
