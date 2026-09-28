from __future__ import annotations

import argparse
import copy
import hashlib
import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path
from types import ModuleType
from unittest import mock

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_native_release.py"
SCHEMA = ROOT / "tools/ci/local-native-release-v1.schema.json"


def expected_writer_artifact_sha256(members: list[dict[str, object]]) -> str:
    digest = hashlib.sha256()

    def append_bytes(value: bytes) -> None:
        digest.update(len(value).to_bytes(4, "big", signed=True))
        digest.update(value)

    append_bytes(b"coding-agent-writer-artifact/v1")
    total_size = 0
    for member in members:
        path = str(member["path"]).encode("utf-8")
        size = int(member["size"])
        append_bytes(path)
        digest.update(size.to_bytes(8, "big", signed=True))
        append_bytes(bytes.fromhex(str(member["sha256"])))
        total_size += size
    digest.update(len(members).to_bytes(4, "big", signed=True))
    digest.update(total_size.to_bytes(8, "big", signed=True))
    return digest.hexdigest()


def load_validator() -> ModuleType:
    spec = importlib.util.spec_from_file_location("coding_agent_local_native_release", VALIDATOR)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local native release validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


policy = load_validator()


class LocalNativeCompilerPathContractTests(unittest.TestCase):
    """Guard the opt-in recipe; actual two-lane builds verify emitted bytes."""

    def setUp(self) -> None:
        self.document = ET.parse(ROOT / "tools/ci/local-native-reproducible.targets").getroot()
        self.target = self.document.find("Target")

    def test_runs_after_sdk_mapping_without_replacing_sdk_targets(self) -> None:
        self.assertEqual(self.document.tag, "Project")
        self.assertEqual(len(self.document.findall("Target")), 1)
        self.assertEqual(self.target.get("Name"), "NormalizeLocalNativeCompilerPaths")
        self.assertEqual(self.target.get("AfterTargets"), "_SetPathMapFromSourceRoots")
        self.assertEqual(self.target.get("BeforeTargets"), "CoreCompile")
        self.assertIsNone(self.document.find("Import"))

    def test_requires_deterministic_ci_and_separate_artifacts_output(self) -> None:
        conditions = [node.get("Condition") for node in self.target.findall("Error")]
        for name in ("ContinuousIntegrationBuild", "Deterministic", "DeterministicSourcePaths", "UseArtifactsOutput"):
            with self.subTest(name=name):
                self.assertIn(f"'$({name})' != 'true'", conditions)
        self.assertIn("'$(ArtifactsPath)' == ''", conditions)
        self.assertIn("'$(PathMap)' == ''", conditions)

    def test_allows_only_the_two_existing_local_native_lanes(self) -> None:
        properties = {node.tag: node.text for group in self.target.findall("PropertyGroup") for node in group}
        for name, lane in (("_LocalNativePrimaryRoot", "committed-primary"), ("_LocalNativeReproRoot", "committed-repro")):
            with self.subTest(lane=lane):
                self.assertEqual(properties[name], f"$([MSBuild]::NormalizeDirectory('$(_LocalNativeRepoRoot)', 'artifacts', 'current', 'build', 'local-native', '{lane}'))")
        self.assertEqual(properties["_LocalNativeLaneRoot"], "$([MSBuild]::NormalizeDirectory('$(ArtifactsPath)'))")
        self.assertEqual(properties["_LocalNativeRepoRoot"], "$([MSBuild]::NormalizeDirectory('$(MSBuildThisFileDirectory)', '..', '..'))")
        self.assertIn(
            "'$(_LocalNativeLaneRoot)' != '$(_LocalNativePrimaryRoot)' and '$(_LocalNativeLaneRoot)' != '$(_LocalNativeReproRoot)'",
            [node.get("Condition") for node in self.target.findall("Error")],
        )

    def test_prepends_only_generated_paths_and_preserves_existing_source_map(self) -> None:
        mappings = self.target.findall("PropertyGroup/PathMap")
        self.assertEqual(len(mappings), 1)
        self.assertEqual(mappings[0].text, "$(_LocalNativeEscapedLaneRoot)=/_/artifacts/current/build/local-native/canonical/,$(PathMap)")
        escaped = self.target.find("PropertyGroup/_LocalNativeEscapedLaneRoot")
        self.assertEqual(escaped.text, "$([MSBuild]::ValueOrDefault('$(_LocalNativeLaneRoot)', '').Replace(',', ',,').Replace('=', '=='))")

    def test_does_not_execute_processes_delete_files_or_change_outputs(self) -> None:
        self.assertTrue(all(node.tag in ("Error", "PropertyGroup") for node in self.target))
        for group in self.target.findall("PropertyGroup"):
            for node in group:
                with self.subTest(property=node.tag):
                    self.assertTrue(node.tag.startswith("_LocalNative") or node.tag == "PathMap")
        self.assertTrue(all(node.tag == "Target" for node in self.document))


class LocalNativeReleaseTests(unittest.TestCase):
    SOURCE = "1" * 40
    CHANGE = "release-20260923"
    ISSUED = "2026-09-23T01:00:00Z"
    EXPIRES = "2026-09-24T01:00:00Z"
    VALIDATION = datetime(2026, 9, 23, 2, 0, 0, tzinfo=timezone.utc)

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.artifact = self.root / "artifact"
        (self.artifact / "app").mkdir(parents=True)
        (self.artifact / "config").mkdir()
        (self.artifact / "app/CodingAgent.Api.dll").write_bytes(b"api-binary")
        (self.artifact / "config/replay-manifest.json").write_bytes(b"{}\n")
        self.manifest_path = self.root / "manifest.json"
        self.manifest = self.make_manifest()
        self.write_manifest()

    def members(self) -> list[dict[str, object]]:
        result = []
        for path in sorted(item for item in self.artifact.rglob("*") if item.is_file()):
            raw = path.read_bytes()
            result.append({
                "path": path.relative_to(self.artifact).as_posix(),
                "size": len(raw),
                "sha256": hashlib.sha256(raw).hexdigest(),
            })
        return result

    def make_manifest(self) -> dict[str, object]:
        members = self.members()
        tree = policy.member_tree_sha256(members)
        return {
            "schema": policy.SCHEMA,
            "sourceSha": self.SOURCE,
            "changeId": self.CHANGE,
            "target": {
                "os": "ubuntu-24.04",
                "architecture": "x86_64",
                "framework": "net10.0",
                "deploymentMode": "framework-dependent",
            },
            "release": {"sequence": 1, "issuedAt": self.ISSUED, "expiresAt": self.EXPIRES},
            "tools": [
                {"name": name, "version": "1.0.0", "sha256": hashlib.sha256(name.encode()).hexdigest()}
                for name in policy.MANDATORY_TOOLS
            ],
            "members": members,
            "writerTree": {"schema": policy.WRITER_SCHEMA, "sha256": expected_writer_artifact_sha256(members)},
            "sandbox": {
                "image": f"coding-agent/sandbox@sha256:{'3' * 64}",
                "ociDigest": f"sha256:{'3' * 64}",
                "pullPolicy": "Never",
            },
            "builds": [
                {"id": build_id, "sourceSha": self.SOURCE, "treeSha256": tree, "evidenceSha256": value * 64}
                for build_id, value in (("primary", "4"), ("repro", "5"))
            ],
            "gates": [
                {"name": name, "status": "passed", "evidenceSha256": hashlib.sha256(name.encode()).hexdigest(), "completedAt": "2026-09-23T00:30:00Z"}
                for name in policy.MANDATORY_GATES
            ],
            "rollback": {"mode": "clean-stop", "targetSequence": 0, "manifestSha256": None},
        }

    def write_manifest(self, value: dict[str, object] | None = None) -> str:
        payload = self.manifest if value is None else value
        raw = policy.canonical_json(payload)
        self.manifest_path.write_bytes(raw)
        return hashlib.sha256(raw).hexdigest()

    def args(self, **changes: object) -> argparse.Namespace:
        values = {
            "manifest": self.manifest_path,
            "artifact_root": self.artifact,
            "expected_manifest_sha256": hashlib.sha256(self.manifest_path.read_bytes()).hexdigest(),
            "expected_source_sha": self.SOURCE,
            "expected_change_id": self.CHANGE,
            "approved_sequence": 1,
            "approved_rollback": "clean-stop:0",
            "validation_time": self.VALIDATION,
        }
        values.update(changes)
        return argparse.Namespace(**values)

    def assert_contract_error(self, pattern: str, value: dict[str, object] | None = None, **args: object) -> None:
        if value is not None:
            self.write_manifest(value)
        with self.assertRaisesRegex(policy.ContractError, pattern):
            policy.run(self.args(**args))

    def test_valid_manifest_and_tree_produce_explicitly_limited_receipt(self) -> None:
        receipt = policy.run(self.args())
        self.assertEqual("contract-preflight-passed", receipt["status"])
        self.assertEqual("local-native-v1", receipt["profile"])
        self.assertEqual("pending", receipt["cryptographicAcceptance"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])
        self.assertEqual(2, receipt["members"])
        self.assertEqual(policy.member_tree_sha256(self.manifest["members"]), receipt["memberTreeSha256"])
        self.assertEqual(policy.WRITER_SCHEMA, receipt["writerArtifactSchema"])
        self.assertEqual(self.manifest["writerTree"]["sha256"], receipt["writerArtifactSha256"])
        self.assertEqual(hashlib.sha256(SCHEMA.read_bytes()).hexdigest(), receipt["schemaSha256"])

    def test_rejects_writer_artifact_identity_not_bound_to_members(self) -> None:
        self.assertEqual(
            "f827babb784f1afb05eee90d45be6038a22575a5b15f4ea443d77afcc54472bb",
            self.manifest["writerTree"]["sha256"],
        )
        value = copy.deepcopy(self.manifest)
        value["writerTree"]["sha256"] = "2" * 64
        self.assert_contract_error("writerTree.sha256 must equal", value)

    def test_rejects_writer_artifact_tree_above_runtime_identity_bound(self) -> None:
        value = copy.deepcopy(self.manifest)
        value["members"] = [
            {"path": "a.bin", "size": 2 * 1024 * 1024 * 1024 + 1, "sha256": "a" * 64},
            {"path": "b.bin", "size": 2 * 1024 * 1024 * 1024 + 1, "sha256": "b" * 64},
        ]
        value["writerTree"]["sha256"] = expected_writer_artifact_sha256(value["members"])
        self.assert_contract_error("writer artifact identity content bound", value)

    def test_cli_success_emits_one_bounded_json_receipt(self) -> None:
        args = self.args()
        result = subprocess.run([
            sys.executable, str(VALIDATOR), "--manifest", str(args.manifest),
            "--artifact-root", str(args.artifact_root), "--expected-manifest-sha256", args.expected_manifest_sha256,
            "--expected-source-sha", args.expected_source_sha, "--expected-change-id", args.expected_change_id,
            "--approved-sequence", "1", "--approved-rollback", args.approved_rollback,
            "--validation-time", "2026-09-23T02:00:00Z",
        ], capture_output=True, text=True, check=False)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("", result.stderr)
        self.assertEqual("contract-preflight-passed", json.loads(result.stdout)["status"])

    def test_schema_is_canonical_strict_and_profile_bound(self) -> None:
        raw = SCHEMA.read_bytes()
        value = json.loads(raw)
        self.assertEqual(policy.canonical_json(value), raw)
        self.assertFalse(raw.startswith(b"\xef\xbb\xbf"))
        self.assertFalse(value["additionalProperties"])
        self.assertEqual(policy.SCHEMA, value["properties"]["schema"]["const"])
        self.assertEqual("ubuntu-24.04", value["properties"]["target"]["properties"]["os"]["const"])
        tools = value["properties"]["tools"]
        gates = value["properties"]["gates"]
        self.assertEqual(len(policy.MANDATORY_TOOLS), tools["minItems"])
        self.assertEqual(len(policy.MANDATORY_TOOLS), tools["maxItems"])
        self.assertEqual(list(policy.MANDATORY_TOOLS), value["$defs"]["tool"]["properties"]["name"]["enum"])
        self.assertEqual(len(policy.MANDATORY_GATES), gates["minItems"])
        self.assertEqual(len(policy.MANDATORY_GATES), gates["maxItems"])
        self.assertEqual(list(policy.MANDATORY_GATES), value["$defs"]["gate"]["properties"]["name"]["enum"])
        self.assertEqual(policy.MAX_MEMBERS, value["properties"]["members"]["maxItems"])
        self.assertEqual(policy.MAX_MEMBER_BYTES, value["$defs"]["member"]["properties"]["size"]["maximum"])

    def test_rejects_unapproved_or_noncanonical_manifest_bytes(self) -> None:
        self.assert_contract_error("independently approved digest", expected_manifest_sha256="0" * 64)
        raw = json.dumps(self.manifest, indent=2).encode() + b"\n"
        self.manifest_path.write_bytes(raw)
        with self.assertRaisesRegex(policy.ContractError, "canonical JSON"):
            policy.run(self.args())

    def test_rejects_duplicate_json_key_even_when_digest_is_approved(self) -> None:
        raw = b'{"schema":"coding-agent-local-release/v1","schema":"coding-agent-local-release/v1"}\n'
        self.manifest_path.write_bytes(raw)
        with self.assertRaisesRegex(policy.ContractError, "duplicate key"):
            policy.read_manifest(self.manifest_path, hashlib.sha256(raw).hexdigest())

    def test_rejects_nonfinite_json_constants(self) -> None:
        for constant in (b"NaN", b"Infinity", b"-Infinity"):
            raw = b'{"value":' + constant + b"}\n"
            self.manifest_path.write_bytes(raw)
            with self.assertRaisesRegex(policy.ContractError, "non-finite JSON number"):
                policy.read_manifest(self.manifest_path, hashlib.sha256(raw).hexdigest())

    def test_rejects_bom_invalid_utf8_and_relative_manifest(self) -> None:
        for raw, pattern in ((b"\xef\xbb\xbf{}\n", "without BOM"), (b"\xff\n", "strict UTF-8")):
            self.manifest_path.write_bytes(raw)
            with self.assertRaisesRegex(policy.ContractError, pattern):
                policy.read_manifest(self.manifest_path, hashlib.sha256(raw).hexdigest())
        with self.assertRaisesRegex(policy.ContractError, "absolute"):
            policy.read_manifest(Path("manifest.json"), "0" * 64)

    def test_rejects_unknown_missing_and_wrong_schema_fields(self) -> None:
        for change, pattern in (
            (lambda value: value.update({"surprise": True}), "unknown"),
            (lambda value: value.pop("writerTree"), "missing"),
            (lambda value: value.update({"schema": "coding-agent-local-release/v2"}), "manifest.schema"),
            (lambda value: value["target"].update({"surprise": True}), "target fields differ"),
        ):
            value = copy.deepcopy(self.manifest)
            change(value)
            self.assert_contract_error(pattern, value)

    def test_rejects_source_change_target_and_sequence_drift(self) -> None:
        self.assert_contract_error("expected source", expected_source_sha="2" * 40)
        self.assert_contract_error("expected change", expected_change_id="other-change")
        self.assert_contract_error("independently approved", approved_sequence=2)
        for path, replacement, pattern in (
            (("sourceSha",), "A" * 40, "expected source"),
            (("changeId",), "../bad", "expected change"),
            (("target", "architecture"), "arm64", "reviewed local profile"),
            (("target", "deploymentMode"), "self-contained", "reviewed local profile"),
        ):
            value = copy.deepcopy(self.manifest)
            target = value
            for key in path[:-1]:
                target = target[key]
            target[path[-1]] = replacement
            self.assert_contract_error(pattern, value)

    def test_rejects_invalid_expired_future_and_overlong_validity(self) -> None:
        for issued, expires, when, pattern in (
            (self.ISSUED, "2026-09-23T01:00:00Z", self.VALIDATION, "validity"),
            (self.ISSUED, "2026-10-01T01:00:01Z", self.VALIDATION, "seven days"),
            (self.ISSUED, self.EXPIRES, datetime(2026, 9, 24, 1, 0, tzinfo=timezone.utc), "not valid"),
            ("2026-09-23T03:00:00Z", self.EXPIRES, self.VALIDATION, "not valid"),
            ("2026-02-30T01:00:00Z", self.EXPIRES, self.VALIDATION, "real UTC"),
        ):
            value = copy.deepcopy(self.manifest)
            value["release"].update({"issuedAt": issued, "expiresAt": expires})
            self.write_manifest(value)
            with self.assertRaisesRegex(policy.ContractError, pattern):
                policy.run(self.args(validation_time=when))

    def test_rejects_tool_inventory_drift(self) -> None:
        mutations = []
        missing = copy.deepcopy(self.manifest); missing["tools"].pop(); mutations.append((missing, "reviewed set"))
        order = copy.deepcopy(self.manifest); order["tools"].reverse(); mutations.append((order, "uniquely sorted"))
        duplicate = copy.deepcopy(self.manifest); duplicate["tools"][1] = copy.deepcopy(duplicate["tools"][0]); mutations.append((duplicate, "uniquely sorted"))
        unknown = copy.deepcopy(self.manifest); unknown["tools"][0]["extra"] = True; mutations.append((unknown, "fields differ"))
        bad_hash = copy.deepcopy(self.manifest); bad_hash["tools"][0]["sha256"] = "A" * 64; mutations.append((bad_hash, "lowercase SHA-256"))
        for value, pattern in mutations:
            self.assert_contract_error(pattern, value)

    def test_rejects_member_path_size_hash_and_order_drift(self) -> None:
        for replacement, pattern in (
            ("../escape", "canonical repository-relative"),
            ("app\\escape", "canonical POSIX"),
            ("/absolute", "canonical repository-relative"),
            ("app/./bad", "canonical repository-relative"),
            (".", "canonical repository-relative"),
        ):
            value = copy.deepcopy(self.manifest)
            value["members"][0]["path"] = replacement
            self.assert_contract_error(pattern, value)
        value = copy.deepcopy(self.manifest); value["members"].reverse(); self.assert_contract_error("bytewise sorted", value)
        value = copy.deepcopy(self.manifest); value["members"][1] = copy.deepcopy(value["members"][0]); self.assert_contract_error("uniquely", value)
        value = copy.deepcopy(self.manifest); value["members"][0]["size"] = policy.MAX_MEMBER_BYTES + 1; self.assert_contract_error("per-file", value)
        value = copy.deepcopy(self.manifest); value["members"][0]["sha256"] = "bad"; self.assert_contract_error("lowercase SHA-256", value)

    def test_rejects_tree_extra_missing_size_and_byte_drift(self) -> None:
        (self.artifact / "extra.txt").write_text("extra", encoding="utf-8")
        self.assert_contract_error("membership differs")
        (self.artifact / "extra.txt").unlink()
        (self.artifact / "app/CodingAgent.Api.dll").unlink()
        self.assert_contract_error("membership differs")
        (self.artifact / "app/CodingAgent.Api.dll").write_bytes(b"longer-binary")
        self.assert_contract_error("size differs")
        (self.artifact / "app/CodingAgent.Api.dll").write_bytes(b"bad-binary")
        self.assert_contract_error("bytes differ")

    def test_rejects_linked_tree_members(self) -> None:
        target = self.artifact / "app/CodingAgent.Api.dll"
        link = self.artifact / "app/linked.dll"
        try:
            link.symlink_to(target)
        except (OSError, NotImplementedError):
            self.skipTest("symlink creation is unavailable")
        self.assert_contract_error("links or reparse points")

    def test_rejects_linked_artifact_root_or_ancestor(self) -> None:
        root_link = self.root / "artifact-link"
        ancestor_link = self.root / "ancestor-link"
        try:
            root_link.symlink_to(self.artifact, target_is_directory=True)
            ancestor_link.symlink_to(self.root, target_is_directory=True)
        except (OSError, NotImplementedError):
            self.skipTest("directory symlink creation is unavailable")
        for candidate in (root_link, ancestor_link / "artifact"):
            with self.assertRaisesRegex(policy.ContractError, "linked or non-directory component"):
                policy.run(self.args(artifact_root=candidate))

    def test_rejects_hardlinked_members_when_supported(self) -> None:
        target = self.artifact / "app/CodingAgent.Api.dll"
        link = self.artifact / "app/hardlink.dll"
        try:
            os.link(target, link)
        except OSError:
            self.skipTest("hardlink creation is unavailable")
        value = self.make_manifest()
        self.write_manifest(value)
        self.assert_contract_error("hard-linked")

    def test_rejects_build_reproducibility_and_source_drift(self) -> None:
        value = copy.deepcopy(self.manifest); value["builds"].reverse(); self.assert_contract_error("primary then repro", value)
        value = copy.deepcopy(self.manifest); value["builds"][1]["treeSha256"] = "9" * 64; self.assert_contract_error("must equal each other", value)
        value = copy.deepcopy(self.manifest); value["builds"][0]["sourceSha"] = "2" * 40; self.assert_contract_error("expected sourceSha", value)
        value = copy.deepcopy(self.manifest); value["builds"].pop(); self.assert_contract_error("Exactly two", value)

    def test_rejects_mutable_or_mismatched_sandbox_identity(self) -> None:
        for key, replacement, pattern in (
            ("image", "coding-agent/sandbox:latest", "canonical name@sha256"),
            ("ociDigest", f"sha256:{'4' * 64}", "match ociDigest"),
            ("pullPolicy", "IfNotPresent", "must be 'Never'"),
        ):
            value = copy.deepcopy(self.manifest)
            value["sandbox"][key] = replacement
            self.assert_contract_error(pattern, value)

    def registry_port_cases(self) -> tuple[list[str], list[str]]:
        digest = "@sha256:" + "3" * 64
        valid = [
            name + digest for name in (
                "localhost:5000/coding-agent-sandbox", "127.0.0.1:5000/team/sandbox",
                "registry.example:443/team/sandbox", "r-1.example:65535/sandbox",
                "r--1.example:1/sandbox", "localhost:9/sandbox", "localhost:10/sandbox",
                "localhost:9999/sandbox", "localhost:10000/sandbox",
                "localhost:59999/sandbox", "localhost:60000/sandbox",
                "localhost:64999/sandbox", "localhost:65000/sandbox",
                "localhost:65499/sandbox", "localhost:65500/sandbox",
                "localhost:65529/sandbox", "localhost:65530/sandbox",
            )
        ]
        invalid = [
            name + digest for name in (
                "localhost:0/sandbox", "localhost:05000/sandbox", "localhost:+5000/sandbox",
                "localhost:-1/sandbox", "localhost:65536/sandbox", "localhost:65599/sandbox",
                "localhost:65999/sandbox", "localhost:66000/sandbox", "localhost:99999/sandbox",
                "localhost:100000/sandbox", "localhost:/sandbox", "localhost:5_000/sandbox",
                "localhost:5000", "localhost:5000/", "team/sandbox:5000/child",
                "localhost:5000/sandbox:release", "user@localhost:5000/sandbox",
                "http://localhost:5000/sandbox", "https://localhost:5000/sandbox",
                "LOCALHOST:5000/sandbox", "registry_.example:5000/sandbox",
                "-registry:5000/sandbox", "registry-:5000/sandbox",
                "registry..example:5000/sandbox", "[::1]:5000/sandbox",
                "localhost:5000/../sandbox", "localhost:5000//sandbox",
            )
        ]
        invalid.extend((valid[0] + "\n", valid[0] + " ", " " + valid[0]))
        return valid, invalid

    def test_registry_port_images_pass_contract_without_claiming_runtime_acceptance(self) -> None:
        valid, _ = self.registry_port_cases()
        for image in valid:
            with self.subTest(image=image):
                value = copy.deepcopy(self.manifest)
                value["sandbox"]["image"] = image
                self.write_manifest(value)
                receipt = policy.run(self.args())
                self.assertEqual("contract-preflight-passed", receipt["status"])
                self.assertEqual("pending", receipt["cryptographicAcceptance"])
                self.assertEqual("pending", receipt["liveProductionAcceptance"])

    def test_registry_port_schema_accepts_only_canonical_digest_bound_images(self) -> None:
        schema = json.loads(SCHEMA.read_bytes())
        pattern = schema["properties"]["sandbox"]["properties"]["image"]["pattern"]
        valid, invalid = self.registry_port_cases()
        for image, expected in [(v, True) for v in valid] + [(v, False) for v in invalid]:
            with self.subTest(image=image):
                # JSON Schema pattern is a search, not Python fullmatch.
                self.assertEqual(expected, re.search(pattern, image) is not None)

    def test_registry_port_rejects_ambiguous_authorities_ports_and_tags(self) -> None:
        _, invalid = self.registry_port_cases()
        for image in invalid:
            with self.subTest(image=image):
                value = copy.deepcopy(self.manifest)
                value["sandbox"]["image"] = image
                self.assert_contract_error("canonical name@sha256", value)

    def test_registry_port_does_not_relax_digest_binding_or_never_pull(self) -> None:
        for change, pattern in (
            ({"ociDigest": "sha256:" + "4" * 64}, "match ociDigest"),
            ({"pullPolicy": "IfNotPresent"}, "must be 'Never'"),
            ({"image": "localhost:5000/sandbox:latest"}, "canonical name@sha256"),
            ({"image": "localhost:5000/sandbox@sha256:" + "A" * 64}, "canonical name@sha256"),
        ):
            with self.subTest(change=change):
                value = copy.deepcopy(self.manifest)
                value["sandbox"]["image"] = "localhost:5000/sandbox@sha256:" + "3" * 64
                value["sandbox"].update(change)
                self.assert_contract_error(pattern, value)

    def test_registry_port_cli_preserves_pending_acceptance_boundary(self) -> None:
        value = copy.deepcopy(self.manifest)
        value["sandbox"]["image"] = "localhost:5000/sandbox@sha256:" + "3" * 64
        digest = self.write_manifest(value)
        result = subprocess.run([
            sys.executable, "-B", str(VALIDATOR), "--manifest", str(self.manifest_path),
            "--artifact-root", str(self.artifact), "--expected-manifest-sha256", digest,
            "--expected-source-sha", self.SOURCE, "--expected-change-id", self.CHANGE,
            "--approved-sequence", "1", "--approved-rollback", "clean-stop:0",
            "--validation-time", "2026-09-23T02:00:00Z",
        ], capture_output=True, text=True, check=False, timeout=15)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("", result.stderr)
        receipt = json.loads(result.stdout)
        self.assertEqual("pending", receipt["cryptographicAcceptance"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])

    def test_rejects_missing_failed_duplicate_and_stale_gates(self) -> None:
        value = copy.deepcopy(self.manifest); value["gates"].pop(); self.assert_contract_error("mandatory set", value)
        value = copy.deepcopy(self.manifest); value["gates"][0]["status"] = "skipped"; self.assert_contract_error("status 'passed'", value)
        value = copy.deepcopy(self.manifest); value["gates"][1] = copy.deepcopy(value["gates"][0]); self.assert_contract_error("mandatory set", value)
        value = copy.deepcopy(self.manifest); value["gates"][0]["completedAt"] = "2026-09-23T01:00:01Z"; self.assert_contract_error("must predate", value)
        value = copy.deepcopy(self.manifest); value["gates"][0]["completedAt"] = "2026-09-15T00:00:00Z"; self.assert_contract_error("seven days", value)

    def test_rejects_unapproved_and_invalid_rollback_targets(self) -> None:
        self.assert_contract_error("not independently approved", approved_rollback="previous-release:1:" + "8" * 64)
        value = copy.deepcopy(self.manifest)
        value["rollback"] = {"mode": "previous-release", "targetSequence": 1, "manifestSha256": "8" * 64}
        value["release"]["sequence"] = 2
        self.write_manifest(value)
        self.assertEqual("contract-preflight-passed", policy.run(self.args(approved_sequence=2, approved_rollback="previous-release:1:" + "8" * 64))["status"])
        value["rollback"]["targetSequence"] = 2
        self.assert_contract_error("must precede", value, approved_sequence=2, approved_rollback="previous-release:2:" + "8" * 64)
        value = copy.deepcopy(self.manifest); value["rollback"]["manifestSha256"] = "8" * 64; self.assert_contract_error("clean-stop", value)
        value = copy.deepcopy(self.manifest); value["rollback"]["mode"] = "anything"; self.assert_contract_error("not reviewed", value)

    def test_rejects_secure_open_identity_drift(self) -> None:
        real_regular_file_snapshot = policy.regular_file_snapshot
        calls = 0

        def drifting_open_snapshot(status: os.stat_result, label: str):
            nonlocal calls
            result = real_regular_file_snapshot(status, label)
            calls += 1
            if calls == 2:
                return policy.FileSnapshot(
                    result.device,
                    result.inode + 1,
                    result.size,
                    result.modified_ns,
                    result.mode,
                    result.links,
                )
            return result

        with mock.patch.object(policy, "regular_file_snapshot", side_effect=drifting_open_snapshot):
            with self.assertRaisesRegex(policy.ContractError, "identity drifted while opening"):
                policy.run(self.args())

    def test_rejects_member_drift_during_hash_and_tree_enumeration(self) -> None:
        real_snapshot = policy.snapshot
        calls = 0
        def drifting_snapshot(path: Path, label: str):
            nonlocal calls
            result = real_snapshot(path, label)
            calls += 1
            if calls == 2:
                return policy.FileSnapshot(result.device, result.inode, result.size, result.modified_ns + 1, result.mode, result.links)
            return result
        with mock.patch.object(policy, "snapshot", side_effect=drifting_snapshot):
            with self.assertRaisesRegex(policy.ContractError, "drifted while hashing"):
                policy.run(self.args())

        real_enumerate = policy.enumerate_tree
        enumerate_calls = 0
        def drifting_enumerate(root: Path):
            nonlocal enumerate_calls
            enumerate_calls += 1
            result = real_enumerate(root)
            if enumerate_calls == 2:
                (root / "late.txt").write_text("late", encoding="utf-8")
                return real_enumerate(root)
            return result
        with mock.patch.object(policy, "enumerate_tree", side_effect=drifting_enumerate):
            with self.assertRaisesRegex(policy.ContractError, "identity drifted"):
                policy.run(self.args())

    def test_rejects_member_replacement_after_hash_before_final_tree_snapshot(self) -> None:
        real_hash_file = policy.hash_file
        replaced = False

        def replacing_hash_file(path: Path, label: str, expected_size: int):
            nonlocal replaced
            result = real_hash_file(path, label, expected_size)
            if label == "app/CodingAgent.Api.dll" and not replaced:
                path.write_bytes(b"evil-bytes")
                replaced = True
            return result

        with mock.patch.object(policy, "hash_file", side_effect=replacing_hash_file):
            with self.assertRaisesRegex(policy.ContractError, "identity drifted during validation"):
                policy.run(self.args())

    def test_cli_failure_is_fail_closed_without_stdout_receipt(self) -> None:
        result = subprocess.run([
            sys.executable, str(VALIDATOR), "--manifest", str(self.manifest_path),
            "--artifact-root", str(self.artifact), "--expected-manifest-sha256", "0" * 64,
            "--expected-source-sha", self.SOURCE, "--expected-change-id", self.CHANGE,
            "--approved-sequence", "1", "--approved-rollback", "clean-stop:0",
            "--validation-time", "2026-09-23T02:00:00Z",
        ], capture_output=True, text=True, check=False)
        self.assertEqual(1, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("preflight failed", result.stderr)

    def test_schema_helper_rejects_noncanonical_or_missing_schema(self) -> None:
        with mock.patch.object(policy, "SCHEMA_PATH", self.root / "missing.json"):
            with self.assertRaisesRegex(policy.ContractError, "Cannot read"):
                policy.schema_sha256()
        schema_copy = self.root / "schema.json"
        schema_copy.write_text(json.dumps(json.loads(SCHEMA.read_text(encoding="utf-8")), indent=2), encoding="utf-8")
        with mock.patch.object(policy, "SCHEMA_PATH", schema_copy):
            with self.assertRaisesRegex(policy.ContractError, "not canonical"):
                policy.schema_sha256()


if __name__ == "__main__":
    unittest.main()
