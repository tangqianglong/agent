from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from types import ModuleType
from unittest import mock

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VERIFIER_PATH = REPOSITORY_ROOT / "tools/ci/verify_kubernetes_schema_bundle.py"
BUNDLE_RELATIVE_PATH = Path("tools/ci/kubernetes-json-schema")


def load_module(name: str, path: Path) -> ModuleType:
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Could not load module from {path}.")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


verifier = load_module("coding_agent_verify_kubernetes_schema_bundle", VERIFIER_PATH)


class KubernetesSchemaBundleVerifierTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temporary_directory = tempfile.TemporaryDirectory()
        self.repository_root = Path(self.temporary_directory.name) / "repository"
        source = REPOSITORY_ROOT / BUNDLE_RELATIVE_PATH
        destination = self.repository_root / BUNDLE_RELATIVE_PATH
        destination.parent.mkdir(parents=True)
        shutil.copytree(source, destination)
        self.bundle_root = destination
        self.schema_root = destination / verifier.SCHEMA_DIRECTORY

    def tearDown(self) -> None:
        self.temporary_directory.cleanup()

    def test_repository_bundle_passes_exact_identity_verification(self) -> None:
        evidence = verifier.validate_bundle(self.repository_root)

        self.assertEqual(verifier.EVIDENCE_SCHEMA, evidence["schema"])
        self.assertEqual(verifier.SOURCE_COMMIT, evidence["sourceCommit"])
        self.assertEqual(verifier.KUBERNETES_VERSION, evidence["kubernetesVersion"])
        self.assertEqual(verifier.MANIFEST_SHA256, evidence["manifestSha256"])
        self.assertEqual(len(verifier.SCHEMA_FILES), evidence["schemaCount"])
        self.assertEqual(sum(item[1] for item in verifier.SCHEMA_FILES), evidence["schemaBytes"])
        self.assertEqual(
            [item[0] for item in verifier.SCHEMA_FILES],
            [item["path"] for item in evidence["files"]],
        )

    def test_rejects_schema_byte_or_hash_drift(self) -> None:
        schema_path = self.schema_root / verifier.SCHEMA_FILES[0][0]
        schema_path.write_bytes(schema_path.read_bytes() + b"\n")

        with self.assertRaisesRegex(verifier.ContractError, "schema identity mismatch"):
            verifier.validate_bundle(self.repository_root)

    def test_rejects_manifest_hash_drift(self) -> None:
        manifest_path = self.bundle_root / "schema-manifest.json"
        payload = manifest_path.read_bytes()
        self.assertIn(b'"strict": true', payload)
        manifest_path.write_bytes(payload.replace(b'"strict": true', b'"strict": false', 1))

        with self.assertRaisesRegex(verifier.ContractError, "manifest SHA-256 mismatch"):
            verifier.validate_bundle(self.repository_root)

    def test_rejects_readme_identity_drift(self) -> None:
        readme_path = self.bundle_root / "README.md"
        readme_path.write_bytes(readme_path.read_bytes() + b"\n")

        with self.assertRaisesRegex(verifier.ContractError, "README identity"):
            verifier.validate_bundle(self.repository_root)

    def test_rejects_extra_bundle_root_entry(self) -> None:
        (self.bundle_root / "unreviewed.txt").write_text("unexpected\n", encoding="utf-8", newline="\n")

        with self.assertRaisesRegex(verifier.ContractError, "bundle root entries"):
            verifier.validate_bundle(self.repository_root)

    def test_rejects_missing_schema_file(self) -> None:
        (self.schema_root / verifier.SCHEMA_FILES[0][0]).unlink()

        with self.assertRaisesRegex(verifier.ContractError, "schema directory entries"):
            verifier.validate_bundle(self.repository_root)

    def test_rejects_extra_schema_file(self) -> None:
        (self.schema_root / "unreviewed-v1.json").write_text("{}\n", encoding="utf-8", newline="\n")

        with self.assertRaisesRegex(verifier.ContractError, "schema directory entries"):
            verifier.validate_bundle(self.repository_root)

    def test_strict_json_rejects_duplicate_properties_and_non_finite_values(self) -> None:
        with self.assertRaisesRegex(verifier.ContractError, "duplicate property 'kind'"):
            verifier.parse_json('{"kind":"Service","kind":"Pod"}', "test JSON")

        with self.assertRaisesRegex(verifier.ContractError, "non-finite JSON value 'NaN'"):
            verifier.parse_json('{"value":NaN}', "test JSON")

    def test_strict_text_reader_rejects_bom_crlf_nul_and_invalid_utf8(self) -> None:
        cases = (
            (b"\xef\xbb\xbf{}\n", "without BOM"),
            (b"{}\r\n", "LF-only"),
            (b'{"value":"\\u0000"}\x00\n', "NUL byte"),
            (b"{\xff}\n", "strict UTF-8"),
        )
        for index, (payload, message) in enumerate(cases):
            with self.subTest(message=message):
                path = self.repository_root / f"invalid-{index}.json"
                path.write_bytes(payload)
                with self.assertRaisesRegex(verifier.ContractError, message):
                    verifier.read_strict_utf8(path, "test payload", 1024)

    def test_evidence_serialization_is_deterministic_utf8_lf_only_json(self) -> None:
        evidence = verifier.validate_bundle(self.repository_root)
        first = self.repository_root / "artifacts/first.json"
        second = self.repository_root / "artifacts/second.json"

        verifier.write_evidence(first, evidence)
        verifier.write_evidence(second, evidence)

        first_payload = first.read_bytes()
        self.assertEqual(first_payload, second.read_bytes())
        self.assertTrue(first_payload.endswith(b"\n"))
        self.assertNotIn(b"\r", first_payload)
        self.assertFalse(first_payload.startswith(b"\xef\xbb\xbf"))
        self.assertEqual(evidence, json.loads(first_payload))
        self.assertEqual([], list(first.parent.glob(".*.tmp")))

    def test_evidence_writer_rejects_symlinked_output_when_platform_supports_symlinks(self) -> None:
        evidence = verifier.validate_bundle(self.repository_root)
        output = self.repository_root / "artifacts/evidence.json"
        output.parent.mkdir()
        external = self.repository_root / "external-evidence.json"
        external.write_text("external\n", encoding="utf-8", newline="\n")
        try:
            output.symlink_to(external)
        except OSError as error:
            self.skipTest(f"Creating file symlinks is unavailable: {error}")

        with self.assertRaisesRegex(verifier.ContractError, "symlink or reparse point"):
            verifier.write_evidence(output, evidence)
        self.assertEqual("external\n", external.read_text(encoding="utf-8"))

    def test_evidence_writer_rejects_hardlinked_output(self) -> None:
        evidence = verifier.validate_bundle(self.repository_root)
        output = self.repository_root / "artifacts/evidence.json"
        output.parent.mkdir()
        external = self.repository_root / "external-evidence.json"
        external.write_text("external\n", encoding="utf-8", newline="\n")
        try:
            os.link(external, output)
        except OSError as error:
            self.skipTest(f"Creating hard links is unavailable: {error}")

        with self.assertRaisesRegex(verifier.ContractError, "exactly one hard link"):
            verifier.write_evidence(output, evidence)
        self.assertEqual("external\n", external.read_text(encoding="utf-8"))

    def test_evidence_writer_rejects_symlinked_parent_when_platform_supports_symlinks(self) -> None:
        evidence = verifier.validate_bundle(self.repository_root)
        external = self.repository_root / "external-artifacts"
        external.mkdir()
        parent = self.repository_root / "artifacts"
        try:
            parent.symlink_to(external, target_is_directory=True)
        except OSError as error:
            self.skipTest(f"Creating directory symlinks is unavailable: {error}")

        with self.assertRaisesRegex(verifier.ContractError, "symlink or reparse point"):
            verifier.write_evidence(parent / "evidence.json", evidence)
        self.assertEqual([], list(external.iterdir()))

    def test_rejects_symlinked_readme_when_platform_supports_symlinks(self) -> None:
        readme_path = self.bundle_root / "README.md"
        external_readme = self.repository_root / "external-readme.md"
        shutil.copyfile(readme_path, external_readme)
        readme_path.unlink()
        try:
            readme_path.symlink_to(external_readme)
        except OSError as error:
            self.skipTest(f"Creating file symlinks is unavailable: {error}")

        with self.assertRaisesRegex(verifier.ContractError, "symlink or reparse point"):
            verifier.validate_bundle(self.repository_root)

    def test_rejects_symlinked_schema_when_platform_supports_symlinks(self) -> None:
        schema_path = self.schema_root / verifier.SCHEMA_FILES[0][0]
        external_schema = self.repository_root / "external-schema.json"
        shutil.copyfile(schema_path, external_schema)
        schema_path.unlink()
        try:
            schema_path.symlink_to(external_schema)
        except OSError as error:
            self.skipTest(f"Creating file symlinks is unavailable: {error}")

        with self.assertRaisesRegex(verifier.ContractError, "symlink or reparse point"):
            verifier.validate_bundle(self.repository_root)

    def test_defense_in_depth_rejects_non_strict_schema_even_with_rebased_hashes(self) -> None:
        schema = {
            "$schema": "http://json-schema.org/schema#",
            "type": "object",
            "additionalProperties": True,
            "x-kubernetes-group-version-kind": [{"group": "", "version": "v1", "kind": "Test"}],
        }
        schema_payload = (json.dumps(schema, separators=(",", ":")) + "\n").encode("utf-8")
        schema_name = "test-v1.json"
        schema_digest = hashlib.sha256(schema_payload).hexdigest()

        shutil.rmtree(self.schema_root)
        self.schema_root.mkdir()
        (self.schema_root / schema_name).write_bytes(schema_payload)

        schema_files = ((schema_name, len(schema_payload), schema_digest),)
        manifest = {
            "schema": verifier.BUNDLE_SCHEMA,
            "sourceRepository": verifier.SOURCE_REPOSITORY,
            "sourceCommit": verifier.SOURCE_COMMIT,
            "kubernetesVersion": verifier.KUBERNETES_VERSION,
            "schemaDirectory": verifier.SCHEMA_DIRECTORY,
            "strict": True,
            "upstreamLicense": {
                "path": "LICENSE.upstream",
                "length": verifier.LICENSE_LENGTH,
                "sha256": verifier.LICENSE_SHA256,
            },
            "files": [{"path": schema_name, "length": len(schema_payload), "sha256": schema_digest}],
        }
        manifest_payload = (json.dumps(manifest, indent=2, separators=(",", ": ")) + "\n").encode("utf-8")
        (self.bundle_root / "schema-manifest.json").write_bytes(manifest_payload)

        with mock.patch.multiple(
            verifier,
            SCHEMA_FILES=schema_files,
            MANIFEST_SHA256=hashlib.sha256(manifest_payload).hexdigest(),
        ):
            with self.assertRaisesRegex(verifier.ContractError, "not a strict top-level object schema"):
                verifier.validate_bundle(self.repository_root)


if __name__ == "__main__":
    unittest.main()
