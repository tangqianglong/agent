"""Exact Linux producer profile; historical Windows metadata is not a fallback."""
from __future__ import annotations

import copy
import hashlib
import json
import tempfile
import unittest
from pathlib import Path

from tools.ci.tests import test_llm_token_reservation_recovery_artifact as fixtures

validator = fixtures.validator
HOSTED_GRAPH_SHA256 = "4b921a41153ea123e728d1bbcde3dae3fa306cec0d2b1e82bc1160df5fd780b1"
HISTORICAL_WINDOWS_GRAPH_SHA256 = "0aaaa5d652bd8cee68ee5c6398f23ea940b18f356f87b1c9597d25da84f05505"
LIBRARY_METADATA_SHA256 = "4c3705b72c1941c85959d180fe893532f07499cf7f10b468210b3994c3d638b4"
# Fixed reviewed scalars reconstructed from hosted run 34112459707 fingerprints.
# These values are test data, not a runtime platform selector or normalization.
VERSION_CHANGES = (
    ("Microsoft.Data.SqlClient.SNI.runtime/6.0.2", "runtimes/win-arm64/native/Microsoft.Data.SqlClient.SNI.dll", "6.2.0.0", "0.0.0.0"),
    ("Microsoft.Data.SqlClient.SNI.runtime/6.0.2", "runtimes/win-x64/native/Microsoft.Data.SqlClient.SNI.dll", "6.2.0.0", "0.0.0.0"),
    ("Microsoft.Data.SqlClient.SNI.runtime/6.0.2", "runtimes/win-x86/native/Microsoft.Data.SqlClient.SNI.dll", "6.2.0.0", "0.0.0.0"),
    ("System.Diagnostics.EventLog/9.0.13", "runtimes/win/lib/net9.0/System.Diagnostics.EventLog.Messages.dll", "0.0.0.0", "9.0.1326.6317"),
)


def asset_metadata(deps, index):
    identity, path, _, _ = VERSION_CHANGES[index]
    return deps["targets"][validator.EXPECTED_TARGET][identity]["runtimeTargets"][path]


def profile_manifest(windows_mask=0):
    deps = fixtures.LlmTokenReservationRecoveryArtifactValidatorTests.dependency_manifest()
    for index, (_, _, windows, linux) in enumerate(VERSION_CHANGES):
        asset_metadata(deps, index)["fileVersion"] = windows if windows_mask & (1 << index) else linux
    return deps


class RecoveryLinuxProducerContractTests(unittest.TestCase):
    def validate_profile(self, deps, *, reject=False):
        helper = fixtures.LlmTokenReservationRecoveryArtifactValidatorTests()
        with tempfile.TemporaryDirectory() as temporary:
            artifact = helper.create_artifact(Path(temporary))
            helper.write_deps(artifact, deps)
            report_path = artifact / "validation-report.json"
            before = {p.relative_to(artifact).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                      for p in artifact.rglob("*") if p.is_file()}
            if reject:
                with self.assertRaises(validator.ValidationError) as context:
                    validator.validate_artifact(artifact, report_path)
                message = str(context.exception)
                self.assertIn("graph drifted from review. diagnostic=", message)
                diagnostic = json.loads(message.split(" diagnostic=", 1)[1])
                self.assertEqual(HOSTED_GRAPH_SHA256, diagnostic["expectedGraphSha256"])
                self.assertEqual(validator.canonical_json_sha256(deps["targets"][validator.EXPECTED_TARGET]),
                                 diagnostic["observedGraphSha256"])
                report = None
            else:
                report = validator.validate_artifact(artifact, report_path)
                self.assertTrue(report["validationPassed"])
                self.assertEqual({"schema", "validationPassed", "artifact"}, set(report))
                self.assertEqual("coding-agent-llm-token-reservation-recovery-artifact-validation/v1", report["schema"])
                self.assertEqual(24, report["artifact"]["libraryCount"])
                self.assertEqual(before[f"{validator.ENTRYPOINT}.deps.json"], report["artifact"]["dependencyManifestSha256"])
                self.assertEqual(sorted(validator.REVIEWED_FILES), report["artifact"]["reviewedFiles"])
                self.assertNotIn("diagnostic", report)
            self.assertFalse(report_path.exists())
            after = {p.relative_to(artifact).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                     for p in artifact.rglob("*") if p.is_file()}
            self.assertEqual(before, after)
            return report

    def test_reviewed_fixture_is_exact_observed_linux_graph(self):
        deps = fixtures.LlmTokenReservationRecoveryArtifactValidatorTests.dependency_manifest()
        self.assertEqual(HOSTED_GRAPH_SHA256, validator.canonical_json_sha256(deps["targets"][validator.EXPECTED_TARGET]))
        self.assertEqual(profile_manifest(), deps)

    def test_admission_pins_one_linux_graph_not_historical_windows(self):
        self.assertIsInstance(validator.EXPECTED_TARGET_GRAPH_SHA256, str)
        self.assertEqual(HOSTED_GRAPH_SHA256, validator.EXPECTED_TARGET_GRAPH_SHA256)
        self.assertNotEqual(HISTORICAL_WINDOWS_GRAPH_SHA256, validator.EXPECTED_TARGET_GRAPH_SHA256)

    def test_exact_four_scalars_reconstruct_both_observed_hashes(self):
        linux = profile_manifest()
        windows = profile_manifest(15)
        self.assertEqual(HOSTED_GRAPH_SHA256, validator.canonical_json_sha256(linux["targets"][validator.EXPECTED_TARGET]))
        self.assertEqual(HISTORICAL_WINDOWS_GRAPH_SHA256, validator.canonical_json_sha256(windows["targets"][validator.EXPECTED_TARGET]))
        for index, (_, _, previous, current) in enumerate(VERSION_CHANGES):
            self.assertNotEqual(previous, current)
            asset_metadata(windows, index)["fileVersion"] = current
        self.assertEqual(linux, windows)

    def test_package_metadata_and_identity_closure_remain_pinned(self):
        for mask in (0, 15):
            deps = profile_manifest(mask)
            self.assertEqual(LIBRARY_METADATA_SHA256, validator.canonical_json_sha256(deps["libraries"]))
            self.assertEqual(LIBRARY_METADATA_SHA256, validator.EXPECTED_LIBRARY_METADATA_SHA256)
            self.assertEqual(set(validator.EXPECTED_LIBRARY_TYPES), set(deps["libraries"]))
            self.assertEqual(24, len(deps["libraries"]))

    def test_observed_linux_profile_passes_without_rewriting_inputs(self):
        self.validate_profile(profile_manifest())

    def test_report_changes_only_manifest_hash_and_actual_byte_count(self):
        linux = profile_manifest()
        report = self.validate_profile(linux)
        windows_bytes = (json.dumps(profile_manifest(15), indent=2, sort_keys=True) + "\n").encode("utf-8")
        linux_bytes = (json.dumps(linux, indent=2, sort_keys=True) + "\n").encode("utf-8")
        self.assertEqual(6, len(linux_bytes) - len(windows_bytes))
        historical_report = copy.deepcopy(report)
        historical_report["artifact"]["dependencyManifestSha256"] = hashlib.sha256(windows_bytes).hexdigest()
        historical_report["artifact"]["totalBytes"] -= 6
        self.assertEqual("fd21693ba0263c9622c93ba38a9101b9671665a02f44a56303520eb591db7015",
                         validator.canonical_json_sha256(historical_report))

    def test_historical_windows_profile_is_rejected_without_a_report(self):
        self.validate_profile(profile_manifest(15), reject=True)

    def test_every_mixed_profile_is_rejected_without_normalization(self):
        for mask in range(1, 15):
            with self.subTest(windows_mask=mask):
                self.validate_profile(profile_manifest(mask), reject=True)

    def test_every_reviewed_file_version_is_required(self):
        for index in range(4):
            with self.subTest(asset=index):
                deps = profile_manifest()
                del asset_metadata(deps, index)["fileVersion"]
                self.validate_profile(deps, reject=True)

    def test_unknown_file_versions_are_rejected(self):
        for index in range(4):
            with self.subTest(asset=index):
                deps = profile_manifest()
                asset_metadata(deps, index)["fileVersion"] = "99.99.99.99"
                self.validate_profile(deps, reject=True)

    def test_other_metadata_is_not_removed_from_graph_admission(self):
        for index in range(4):
            with self.subTest(asset=index):
                deps = profile_manifest()
                asset_metadata(deps, index)["assemblyVersion"] = "99.99.99.99"
                self.validate_profile(deps, reject=True)

    def test_unrelated_asset_metadata_stays_fail_closed(self):
        deps = profile_manifest()
        deps["targets"][validator.EXPECTED_TARGET]["Microsoft.Bcl.Cryptography/9.0.13"]["runtime"]["lib/net9.0/Microsoft.Bcl.Cryptography.dll"]["fileVersion"] = "99.99.99.99"
        self.validate_profile(deps, reject=True)

    def test_json_key_order_does_not_change_admitted_profile(self):
        def reverse_keys(value):
            if isinstance(value, dict):
                return {key: reverse_keys(child) for key, child in reversed(list(value.items()))}
            if isinstance(value, list):
                return [reverse_keys(child) for child in value]
            return value
        deps = profile_manifest()
        snapshot = copy.deepcopy(deps)
        self.validate_profile(reverse_keys(deps))
        self.assertEqual(snapshot, deps)


if __name__ == "__main__":
    unittest.main()
