from __future__ import annotations

import copy
import hashlib
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from tools.ci.tests import test_llm_token_reservation_recovery_artifact as artifact_tests

validator = artifact_tests.validator
IDENTITY = "Microsoft.Bcl.Cryptography/9.0.13"
ASSET = "lib/net9.0/Microsoft.Bcl.Cryptography.dll"
PUBLISHED = "Microsoft.Bcl.Cryptography.dll"
MARKER = " diagnostic="
EXPECTED_GRAPH = "4b921a41153ea123e728d1bbcde3dae3fa306cec0d2b1e82bc1160df5fd780b1"
EXPECTED_LIBRARIES = "4c3705b72c1941c85959d180fe893532f07499cf7f10b468210b3994c3d638b4"


class RecoveryDependencyDiagnosticTests(unittest.TestCase):
    def rejected(self, mutate):
        fixtures = artifact_tests.LlmTokenReservationRecoveryArtifactValidatorTests()
        with tempfile.TemporaryDirectory() as temporary:
            artifact = fixtures.create_artifact(Path(temporary))
            deps = fixtures.load_deps(artifact)
            mutate(deps)
            fixtures.write_deps(artifact, deps)
            before = {
                p.relative_to(artifact).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                for p in artifact.rglob("*") if p.is_file()
            }
            with self.assertRaises(validator.ValidationError) as context:
                validator.validate_artifact(artifact, artifact / "validation-report.json")
            self.assertFalse((artifact / "validation-report.json").exists())
            after = {
                p.relative_to(artifact).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                for p in artifact.rglob("*") if p.is_file()
            }
            self.assertEqual(before, after)
            return str(context.exception), deps

    def diagnostic(self, message):
        self.assertIn("Recovery dependency edge, asset, or asset metadata graph drifted from review.", message)
        self.assertIn(MARKER, message)
        prefix, payload = message.split(MARKER, 1)
        self.assertNotIn("\n", message)
        self.assertNotIn("\r", message)
        self.assertLessEqual(len(payload.encode("utf-8")), 32 * 1024)
        result = json.loads(payload)
        self.assertEqual("coding-agent-recovery-dependency-drift/v1", result["schema"])
        self.assertEqual(EXPECTED_GRAPH, result["expectedGraphSha256"])
        self.assertEqual(64, len(result["observedGraphSha256"]))
        self.assertEqual(prefix, "Recovery dependency edge, asset, or asset metadata graph drifted from review.")
        return result

    @staticmethod
    def metadata(deps):
        return deps["targets"][validator.EXPECTED_TARGET][IDENTITY]["runtime"][ASSET]

    def test_valid_artifact_report_and_reviewed_contract_are_unchanged(self):
        self.assertEqual(EXPECTED_GRAPH, validator.EXPECTED_TARGET_GRAPH_SHA256)
        self.assertEqual(EXPECTED_LIBRARIES, validator.EXPECTED_LIBRARY_METADATA_SHA256)
        fixtures = artifact_tests.LlmTokenReservationRecoveryArtifactValidatorTests()
        with tempfile.TemporaryDirectory() as temporary:
            artifact = fixtures.create_artifact(Path(temporary))
            deps = fixtures.load_deps(artifact)
            self.assertEqual(EXPECTED_GRAPH, validator.canonical_json_sha256(deps["targets"][validator.EXPECTED_TARGET]))
            self.assertEqual(EXPECTED_LIBRARIES, validator.canonical_json_sha256(deps["libraries"]))
            with mock.patch.object(validator, "_dependency_graph_drift_diagnostic", side_effect=AssertionError("accepted input must not invoke rejection diagnostics"), create=True):
                report = validator.validate_artifact(artifact, artifact / "validation-report.json")
            self.assertTrue(report["validationPassed"])
            self.assertNotIn("diagnostic", report)
            self.assertFalse((artifact / "validation-report.json").exists())
            print("RECOVERY470_REPORT_SHA256=" + validator.canonical_json_sha256(report))

    def test_diagnostic_fingerprints_cover_only_reviewed_nodes_and_files(self):
        message, deps = self.rejected(lambda d: self.metadata(d).__setitem__("fileVersion", "9.0.1326.6318"))
        diagnostic = self.diagnostic(message)
        graph = deps["targets"][validator.EXPECTED_TARGET]
        self.assertEqual(validator.canonical_json_sha256(graph), diagnostic["observedGraphSha256"])
        self.assertEqual("assets", diagnostic["detail"])
        libraries = {x["identity"]: x["sha256"] for x in diagnostic["libraries"]}
        self.assertEqual({i: validator.canonical_json_sha256(graph[i]) for i in validator.EXPECTED_LIBRARY_TYPES}, libraries)
        assets = {x["publishedPath"]: x for x in diagnostic["assets"]}
        self.assertEqual({f for f in validator.REVIEWED_FILES if f.endswith(".dll")}, set(assets))
        self.assertEqual(len(assets), len(diagnostic["assets"]))
        self.assertEqual(validator.canonical_json_sha256(self.metadata(deps)), assets[PUBLISHED]["sha256"])
        self.assertEqual(sorted(libraries), [x["identity"] for x in diagnostic["libraries"]])
        self.assertEqual(sorted(assets), [x["publishedPath"] for x in diagnostic["assets"]])

    def test_arbitrary_metadata_key_is_not_disclosed(self):
        canary = "PRIVATE_KEY_NAME_470\n::warning::\u2603"
        message, deps = self.rejected(lambda d: self.metadata(d).__setitem__(canary, "PRIVATE_VALUE_470"))
        diagnostic = self.diagnostic(message)
        self.assertNotIn("PRIVATE_KEY_NAME_470", message)
        self.assertNotIn("PRIVATE_VALUE_470", message)
        self.assertNotIn("::warning::", message)
        asset = next(x for x in diagnostic["assets"] if x["publishedPath"] == PUBLISHED)
        self.assertEqual(validator.canonical_json_sha256(self.metadata(deps)), asset["sha256"])
        self.assertEqual({"assemblyVersion", "fileVersion"}, set(asset["fields"]))

    def test_huge_metadata_value_is_hashed_not_copied(self):
        canary = "DO_NOT_LOG_470_" + "x" * 300_000
        message, deps = self.rejected(lambda d: self.metadata(d).__setitem__("fileVersion", canary))
        diagnostic = self.diagnostic(message)
        self.assertNotIn("DO_NOT_LOG_470_", message)
        self.assertLess(len(message), 33 * 1024)
        asset = next(x for x in diagnostic["assets"] if x["publishedPath"] == PUBLISHED)
        self.assertEqual(validator.canonical_json_sha256(canary), asset["fields"]["fileVersion"])

    def test_detail_budget_falls_back_to_graph_fingerprints_but_still_rejects(self):
        with mock.patch.object(validator, "MAX_DEPENDENCY_DIAGNOSTIC_BYTES", 512, create=True):
            message, deps = self.rejected(lambda d: self.metadata(d).__setitem__("fileVersion", "9.0.1326.6318"))
        diagnostic = self.diagnostic(message)
        self.assertEqual("summary", diagnostic["detail"])
        self.assertNotIn("libraries", diagnostic)
        self.assertNotIn("assets", diagnostic)
        self.assertLessEqual(len(message.split(MARKER, 1)[1].encode("utf-8")), 512)
        self.assertEqual(validator.canonical_json_sha256(deps["targets"][validator.EXPECTED_TARGET]), diagnostic["observedGraphSha256"])

    def test_member_order_does_not_change_diagnostic_bytes(self):
        def reverse(value):
            if isinstance(value, dict):
                return {k: reverse(v) for k, v in reversed(list(value.items()))}
            if isinstance(value, list):
                return [reverse(v) for v in value]
            return value

        def mutate(deps):
            self.metadata(deps)["fileVersion"] = "9.0.1326.6318"
            replacement = reverse(deps)
            deps.clear()
            deps.update(replacement)

        first, _ = self.rejected(lambda d: self.metadata(d).__setitem__("fileVersion", "9.0.1326.6318"))
        second, _ = self.rejected(mutate)
        self.diagnostic(first)
        self.diagnostic(second)
        self.assertEqual(first, second)

    def test_unreviewed_input_asset_path_is_not_used_as_a_diagnostic_label(self):
        canary = "DO_NOT_LOG_TFM_470"
        def mutate(deps):
            runtime = deps["targets"][validator.EXPECTED_TARGET][IDENTITY]["runtime"]
            runtime["lib/" + canary + "/" + PUBLISHED] = runtime.pop(ASSET)
        message, _ = self.rejected(mutate)
        diagnostic = self.diagnostic(message)
        self.assertNotIn(canary, message)
        self.assertIn(PUBLISHED, {x["publishedPath"] for x in diagnostic["assets"]})

    def test_dependency_edge_change_is_visible_without_accepting_new_graph(self):
        def mutate(deps):
            root = deps["targets"][validator.EXPECTED_TARGET][validator.ROOT_LIBRARY_IDENTITY]
            root["dependencies"]["Microsoft.Bcl.Cryptography"] = "9.0.13"
        message, deps = self.rejected(mutate)
        diagnostic = self.diagnostic(message)
        observed = next(x for x in diagnostic["libraries"] if x["identity"] == validator.ROOT_LIBRARY_IDENTITY)
        self.assertEqual(validator.canonical_json_sha256(deps["targets"][validator.EXPECTED_TARGET][validator.ROOT_LIBRARY_IDENTITY]), observed["sha256"])


def metadata_case(field, value):
    def test(self):
        message, deps = self.rejected(lambda d: self.metadata(d).__setitem__(field, copy.deepcopy(value)))
        diagnostic = self.diagnostic(message)
        asset = next(x for x in diagnostic["assets"] if x["publishedPath"] == PUBLISHED)
        self.assertEqual(validator.canonical_json_sha256(value), asset["fields"][field])
        self.assertEqual(validator.canonical_json_sha256(self.metadata(deps)), asset["sha256"])
        self.assertNotIn("PRIVATE470", message)
        self.assertNotIn("::error::", message)
        self.assertNotIn("https://private.invalid", message)
    return test


for _label, _field, _value in [
    ("assembly_version", "assemblyVersion", "9.0.0.14"),
    ("file_version", "fileVersion", "9.0.1326.6318"),
    ("locale", "locale", "PRIVATE470"),
    ("rid", "rid", "PRIVATE470"),
    ("asset_type", "assetType", "PRIVATE470"),
    ("multiline", "fileVersion", "PRIVATE470\n::error::injection\r\n"),
    ("terminal_control", "fileVersion", "\x1b[31mPRIVATE470\x1b[0m"),
    ("url", "fileVersion", "https://private.invalid/PRIVATE470?token=PRIVATE470"),
    ("unicode", "fileVersion", "PRIVATE470\u2603\u202e"),
    ("object", "fileVersion", {"PRIVATE470": "PRIVATE470"}),
    ("array", "fileVersion", ["PRIVATE470", {"PRIVATE470": 1}]),
    ("integer", "fileVersion", 470),
    ("true", "fileVersion", True),
    ("false", "fileVersion", False),
    ("null", "fileVersion", None),
]:
    setattr(RecoveryDependencyDiagnosticTests, "test_metadata_" + _label, metadata_case(_field, _value))


def earlier_failure_case(mutate):
    def test(self):
        with mock.patch.object(validator, "_dependency_graph_drift_diagnostic", side_effect=AssertionError("structural rejection must happen before diagnostic"), create=True):
            message, _ = self.rejected(mutate)
        self.assertNotIn(MARKER, message)
    return test


for _label, _mutate in [
    ("top_level", lambda d: d.__setitem__("unreviewed", {})),
    ("missing_library", lambda d: d["libraries"].pop(IDENTITY)),
    ("missing_asset", lambda d: d["targets"][validator.EXPECTED_TARGET][IDENTITY]["runtime"].pop(ASSET)),
    ("package_metadata", lambda d: d["libraries"][IDENTITY].__setitem__("hashPath", "unexpected.sha512")),
]:
    setattr(RecoveryDependencyDiagnosticTests, "test_earlier_" + _label + "_rejection_is_unchanged", earlier_failure_case(_mutate))


if __name__ == "__main__":
    unittest.main()
