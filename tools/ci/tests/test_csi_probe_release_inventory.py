from __future__ import annotations

import argparse
import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
MODULE_PATH = REPOSITORY_ROOT / "tools/ci/csi_probe_release_inventory.py"
SPEC = importlib.util.spec_from_file_location("csi_probe_release_inventory", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
inventory = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(inventory)

COMMIT = "a" * 40
DIGEST = "sha256:" + ("b" * 64)
REPOSITORY = "ghcr.io/example/coding-agent-csi-probe"
REFERENCE = f"{REPOSITORY}@{DIGEST}"
SOURCE_REF = "refs/tags/v1.2.3"


class CsiProbeReleaseInventoryTests(unittest.TestCase):
    @staticmethod
    def evidence(directory: Path, name: str, payload: bytes) -> Path:
        path = directory / name
        path.write_bytes(payload)
        return path

    def create_args(self, directory: Path) -> argparse.Namespace:
        return argparse.Namespace(
            output=directory / "inventory.json",
            image_repository=REPOSITORY,
            image_digest=DIGEST,
            source_commit=COMMIT,
            source_ref=SOURCE_REF,
            source_created_at_utc="2026-08-26T12:00:00Z",
            release_version="1.2.3",
            sbom=self.evidence(directory, "sbom.json", b'{"bomFormat":"CycloneDX"}\n'),
            vulnerability_report=self.evidence(directory, "vulnerability.json", b'{"Results":[]}\n'),
            provenance_bundle=self.evidence(directory, "provenance.bundle.json", b'{"verificationMaterial":{}}\n'),
            sbom_bundle=self.evidence(directory, "sbom.bundle.json", b'{"verificationMaterial":{}}\n'),
        )

    def test_create_and_validate_round_trip_binds_exact_digest_and_evidence(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            directory = Path(raw)
            args = self.create_args(directory)
            inventory.create_inventory(args)
            document = inventory.strict_json_bytes(args.output.read_bytes())
            validated = inventory.validate_document(
                document,
                expected_image_reference=REFERENCE,
                expected_source_commit=COMMIT,
                expected_source_ref=SOURCE_REF,
            )
            self.assertEqual(REFERENCE, validated["imageReference"])
            self.assertEqual(inventory.EXPECTED_KEYS, set(validated))
            for key in (
                "sbomSha256",
                "vulnerabilityReportSha256",
                "provenanceBundleSha256",
                "sbomBundleSha256",
            ):
                self.assertRegex(validated[key], r"^[0-9a-f]{64}$")

    def test_digest_source_and_attestation_metadata_drift_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            directory = Path(raw)
            args = self.create_args(directory)
            document = inventory.build_document(args)
            mutations = (
                ("digest", lambda value: value.__setitem__("imageDigest", "sha256:" + ("c" * 64))),
                ("source", lambda value: value.__setitem__("sourceCommit", "d" * 40)),
                ("workflow", lambda value: value.__setitem__("signerWorkflow", ".github/workflows/other.yml")),
                ("predicate", lambda value: value.__setitem__("sbomPredicateType", "https://example.invalid/sbom")),
                ("bundle", lambda value: value.__setitem__("provenanceBundleSha256", "not-a-digest")),
            )
            for name, mutate in mutations:
                with self.subTest(name=name):
                    changed = dict(document)
                    mutate(changed)
                    with self.assertRaises(inventory.InventoryError):
                        inventory.validate_document(
                            changed,
                            expected_image_reference=REFERENCE,
                            expected_source_commit=COMMIT,
                            expected_source_ref=SOURCE_REF,
                        )

    def test_duplicate_keys_unknown_fields_and_bom_are_rejected(self) -> None:
        with self.assertRaisesRegex(inventory.InventoryError, "duplicate property"):
            inventory.strict_json_bytes(b'{"schema":"a","schema":"b"}\n')
        with self.assertRaises(inventory.InventoryError):
            inventory.strict_json_bytes(b"\xef\xbb\xbf{}\n")
        with tempfile.TemporaryDirectory() as raw:
            directory = Path(raw)
            document = inventory.build_document(self.create_args(directory))
            document["unreviewed"] = True
            with self.assertRaisesRegex(inventory.InventoryError, "keys differ"):
                inventory.validate_document(document)

    def test_create_refuses_to_replace_existing_inventory(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            directory = Path(raw)
            args = self.create_args(directory)
            args.output.write_text("operator-owned\n", encoding="utf-8")
            with self.assertRaises(FileExistsError):
                inventory.create_inventory(args)
            self.assertEqual("operator-owned\n", args.output.read_text(encoding="utf-8"))

    def test_evidence_hashing_rejects_relative_symlink_and_hardlink_paths(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            directory = Path(raw).resolve()
            evidence = self.evidence(directory, "evidence.json", b"{}\n")
            with self.assertRaisesRegex(inventory.InventoryError, "path must be absolute"):
                inventory.sha256_regular_file(Path("evidence.json"), "evidence")

            hardlink = directory / "evidence-hardlink.json"
            os.link(evidence, hardlink)
            with self.assertRaisesRegex(inventory.InventoryError, "single-link regular file"):
                inventory.sha256_regular_file(evidence, "evidence")
            hardlink.unlink()

            symlink = directory / "evidence-symlink.json"
            try:
                symlink.symlink_to(evidence)
            except (NotImplementedError, OSError):
                pass
            else:
                with self.assertRaisesRegex(inventory.InventoryError, "canonical"):
                    inventory.sha256_regular_file(symlink, "evidence")

    def test_release_ref_version_and_platform_are_exact(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            directory = Path(raw)
            document = inventory.build_document(self.create_args(directory))
            for key, value in (
                ("sourceRef", "refs/heads/main"),
                ("releaseVersion", "v1.2.3"),
                ("platform", "linux/arm64"),
                ("imageRepository", "docker.io/example/csi-probe"),
            ):
                with self.subTest(key=key):
                    changed = dict(document)
                    changed[key] = value
                    with self.assertRaises(inventory.InventoryError):
                        inventory.validate_document(changed)


if __name__ == "__main__":
    unittest.main()
