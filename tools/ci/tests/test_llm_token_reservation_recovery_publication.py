from __future__ import annotations

import base64
import importlib.util
import json
import os
import stat
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

MODULE_PATH = (
    Path(__file__).resolve().parents[1]
    / "llm_token_reservation_recovery_publication.py"
)
DEPS_FIXTURE_PATH = (
    Path(__file__).resolve().parent
    / "fixtures"
    / "llm-token-reservation-recovery.deps.json"
)
SPEC = importlib.util.spec_from_file_location(
    "llm_token_reservation_recovery_publication", MODULE_PATH
)
assert SPEC is not None and SPEC.loader is not None
publication = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(publication)
validator = publication.artifact_validator

COMMIT_SHA = "1" * 40
WORKFLOW_SHA = COMMIT_SHA
SOURCE_DIGEST = "sha256:" + ("3" * 64)


class LlmTokenReservationRecoveryPublicationTests(unittest.TestCase):
    def create_artifact(self, publication_root: Path) -> Path:
        artifact = publication_root / publication.ARTIFACT_DIRECTORY
        artifact.mkdir()
        for relative in sorted(validator.REVIEWED_FILES):
            path = artifact / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            if relative == f"{validator.ENTRYPOINT}.deps.json":
                continue
            if relative == "published-help.txt":
                path.write_text(
                    "\n".join(validator.REQUIRED_HELP_PHRASES) + "\n",
                    encoding="utf-8",
                    newline="\n",
                )
            elif relative == f"{validator.ENTRYPOINT}.runtimeconfig.json":
                runtime_config = {
                    "runtimeOptions": {
                        "tfm": "net10.0",
                        "framework": {
                            "name": "Microsoft.NETCore.App",
                            "version": "10.0.0",
                        },
                        "configProperties": {
                            "System.Globalization.Invariant": False,
                            "System.Reflection.Metadata.MetadataUpdater.IsSupported": False,
                            "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization": False,
                        },
                    }
                }
                path.write_text(
                    json.dumps(runtime_config, sort_keys=True) + "\n",
                    encoding="utf-8",
                    newline="\n",
                )
            else:
                path.write_bytes((relative + "\n").encode("utf-8"))

        dependency_manifest = json.loads(DEPS_FIXTURE_PATH.read_text(encoding="utf-8"))
        (artifact / f"{validator.ENTRYPOINT}.deps.json").write_text(
            json.dumps(dependency_manifest, sort_keys=True) + "\n",
            encoding="utf-8",
            newline="\n",
        )
        report_path = artifact / publication.VALIDATION_REPORT
        report = validator.validate_artifact(artifact, report_path)
        validator.write_report(report_path, report)
        return artifact

    @staticmethod
    def prepare_args(
        publication_root: Path, artifact: Path, **overrides: str
    ) -> SimpleNamespace:
        values = {
            "publication_root": publication_root,
            "artifact": artifact,
            "server_url": "https://github.com",
            "repository": "example/coding-agent",
            "commit_sha": COMMIT_SHA,
            "ref": "refs/heads/main",
            "event_name": "push",
            "default_branch": "main",
            "run_id": "100",
            "run_attempt": "2",
            "workflow_ref": (
                "example/coding-agent/.github/workflows/production-ci.yml@refs/heads/main"
            ),
            "workflow_sha": WORKFLOW_SHA,
            "environment": "production-artifact",
            "source_artifact_id": "200",
            "source_artifact_digest": SOURCE_DIGEST,
        }
        values.update(overrides)
        return SimpleNamespace(**values)

    @staticmethod
    def bundle(
        predicate: dict[str, object], records: list[tuple[str, str]]
    ) -> dict[str, object]:
        statement = {
            "_type": publication.IN_TOTO_STATEMENT_TYPE,
            "subject": publication.expected_subjects(records),
            "predicateType": predicate["predicateType"],
            "predicate": predicate,
        }
        payload = base64.b64encode(
            json.dumps(statement, separators=(",", ":"), sort_keys=True).encode("utf-8")
        ).decode("ascii")
        return {
            "mediaType": publication.SIGSTORE_BUNDLE_MEDIA_TYPE,
            "verificationMaterial": {
                "certificate": {
                    "rawBytes": base64.b64encode(b"certificate").decode("ascii")
                },
                "tlogEntries": [],
            },
            "dsseEnvelope": {
                "payloadType": publication.IN_TOTO_PAYLOAD_TYPE,
                "payload": payload,
                "signatures": [
                    {"sig": base64.b64encode(b"signature").decode("ascii")}
                ],
            },
        }

    def prepare_publication(self, temporary: str) -> tuple[Path, Path, dict[str, object]]:
        root = Path(temporary) / "publication"
        root.mkdir()
        artifact = self.create_artifact(root)
        predicate = publication.prepare(self.prepare_args(root, artifact))
        return root, artifact, predicate

    def prepare_and_finalize(self, temporary: str) -> tuple[Path, Path]:
        root, artifact, predicate = self.prepare_publication(temporary)
        records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
        bundle_path = Path(temporary) / "generated-bundle.json"
        bundle_path.write_text(
            json.dumps(self.bundle(predicate, records), sort_keys=True) + "\n",
            encoding="utf-8",
            newline="\n",
        )
        publication.finalize(
            SimpleNamespace(
                publication_root=root,
                bundle=bundle_path,
                attestation_id="attestation_123",
                attestation_url=(
                    "https://github.com/example/coding-agent/attestations/attestation_123"
                ),
            )
        )
        return root, artifact

    @staticmethod
    def verify_args(root: Path, **overrides: str) -> SimpleNamespace:
        values = {
            "publication_root": root,
            "expected_repository": "example/coding-agent",
            "expected_commit_sha": COMMIT_SHA,
            "expected_workflow_sha": WORKFLOW_SHA,
            "expected_source_artifact_id": "200",
            "expected_source_artifact_digest": SOURCE_DIGEST,
        }
        values.update(overrides)
        return SimpleNamespace(**values)

    def write_bundle(
        self,
        path: Path,
        predicate: dict[str, object],
        records: list[tuple[str, str]],
    ) -> None:
        path.write_text(
            json.dumps(self.bundle(predicate, records), sort_keys=True) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    def test_prepare_finalize_and_verify_clean_publication(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _ = self.prepare_and_finalize(temporary)
            result = publication.verify(self.verify_args(root))
            predicate = json.loads(
                (root / publication.PREDICATE_FILE).read_text(encoding="utf-8")
            )
            self.assertEqual(
                "coding-agent-llm-token-reservation-recovery-publication-predicate/v1",
                publication.PREDICATE_SCHEMA,
            )
            self.assertEqual(
                "coding-agent-llm-token-reservation-recovery-publication/v1",
                result["schema"],
            )
            self.assertEqual(
                "https://github.com/example/coding-agent/attestations/"
                "llm-token-reservation-recovery-publication/v1",
                predicate["predicateType"],
            )
            self.assertEqual(SOURCE_DIGEST, predicate["sourceArtifact"]["digest"])
            self.assertFalse(
                result["attestation"]["signatureVerifiedByPublicationScript"]
            )
            self.assertTrue((root / publication.BUNDLE_FILE).is_file())
            self.assertIn(
                f"{publication.ARTIFACT_DIRECTORY}/{publication.VALIDATION_REPORT}",
                (root / publication.SUBJECTS_MANIFEST).read_text(encoding="utf-8"),
            )

    def test_prepare_rejects_branch_workflow_environment_and_source_drift(self) -> None:
        cases = {
            "event": ({"event_name": "pull_request"}, "push events"),
            "branch": ({"ref": "refs/heads/feature"}, "default branch"),
            "workflow ref": (
                {
                    "workflow_ref": (
                        "example/coding-agent/.github/workflows/other.yml@refs/heads/main"
                    )
                },
                "Workflow ref",
            ),
            "workflow sha": ({"workflow_sha": "2" * 40}, "Workflow SHA"),
            "environment": ({"environment": "staging"}, "production-artifact"),
            "artifact id": ({"source_artifact_id": "0"}, "Source artifact ID"),
            "artifact digest prefix": (
                {"source_artifact_digest": "3" * 64},
                "canonical sha256",
            ),
            "artifact digest value": (
                {"source_artifact_digest": "sha256:" + ("G" * 64)},
                "lowercase SHA-256",
            ),
        }
        for label, (overrides, message) in cases.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary) / "publication"
                root.mkdir()
                artifact = self.create_artifact(root)
                with self.assertRaisesRegex(publication.PublicationError, message):
                    publication.prepare(self.prepare_args(root, artifact, **overrides))

    def test_verify_rejects_expected_workflow_and_source_identity_drift(self) -> None:
        cases = {
            "repository": {"expected_repository": "other/coding-agent"},
            "commit": {"expected_commit_sha": "2" * 40},
            "workflow": {"expected_workflow_sha": "2" * 40},
            "artifact id": {"expected_source_artifact_id": "201"},
            "artifact digest": {
                "expected_source_artifact_digest": "sha256:" + ("4" * 64)
            },
        }
        with tempfile.TemporaryDirectory() as temporary:
            root, _ = self.prepare_and_finalize(temporary)
            for label, overrides in cases.items():
                with self.subTest(label=label), self.assertRaisesRegex(
                    publication.PublicationError, "does not match"
                ):
                    publication.verify(self.verify_args(root, **overrides))

    def test_prepare_rejects_staging_report_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            report_path = artifact / publication.VALIDATION_REPORT
            report = json.loads(report_path.read_text(encoding="utf-8"))
            report["untrusted"] = True
            report_path.write_text(
                json.dumps(report, indent=2, sort_keys=True) + "\n",
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(publication.PublicationError, "does not match"):
                publication.prepare(self.prepare_args(root, artifact))

    def test_finalize_rejects_duplicate_json_member(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _, predicate = self.prepare_publication(temporary)
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
            serialized = json.dumps(self.bundle(predicate, records), separators=(",", ":"))
            bundle_path = Path(temporary) / "duplicate-bundle.json"
            bundle_path.write_text(
                '{"mediaType":"duplicate",' + serialized[1:] + "\n",
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(publication.PublicationError, "duplicate JSON member"):
                publication.finalize(
                    SimpleNamespace(
                        publication_root=root,
                        bundle=bundle_path,
                        attestation_id="att_1",
                        attestation_url=(
                            "https://github.com/example/coding-agent/attestations/att_1"
                        ),
                    )
                )

    def test_finalize_rejects_bundle_subject_predicate_and_identity_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _, predicate = self.prepare_publication(temporary)
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)

            subject_bundle = Path(temporary) / "subject-drift.json"
            self.write_bundle(subject_bundle, predicate, records[:-1])
            with self.assertRaisesRegex(publication.PublicationError, "subject set"):
                publication.finalize(
                    SimpleNamespace(
                        publication_root=root,
                        bundle=subject_bundle,
                        attestation_id="att_1",
                        attestation_url=(
                            "https://github.com/example/coding-agent/attestations/att_1"
                        ),
                    )
                )

            drifted_predicate = json.loads(json.dumps(predicate))
            drifted_predicate["publication"]["runAttempt"] = 99
            predicate_bundle = Path(temporary) / "predicate-drift.json"
            self.write_bundle(predicate_bundle, drifted_predicate, records)
            with self.assertRaisesRegex(publication.PublicationError, "predicate does not match"):
                publication.finalize(
                    SimpleNamespace(
                        publication_root=root,
                        bundle=predicate_bundle,
                        attestation_id="att_1",
                        attestation_url=(
                            "https://github.com/example/coding-agent/attestations/att_1"
                        ),
                    )
                )

            valid_bundle = Path(temporary) / "valid-bundle.json"
            self.write_bundle(valid_bundle, predicate, records)
            with self.assertRaisesRegex(publication.PublicationError, "URL is not bound"):
                publication.finalize(
                    SimpleNamespace(
                        publication_root=root,
                        bundle=valid_bundle,
                        attestation_id="att_1",
                        attestation_url=(
                            "https://github.com/other/repository/attestations/att_1"
                        ),
                    )
                )

    @staticmethod
    def symlink_mode_for(path: Path, original_lstat: object) -> os.stat_result:
        metadata = original_lstat(path)
        values = list(metadata)
        values[0] = stat.S_IFLNK | 0o777
        return os.stat_result(values)

    def test_subject_files_rejects_nested_windows_reparse_directory(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            candidate = artifact / "runtimes"
            actual = candidate.lstat()
            reparse = SimpleNamespace(
                st_mode=actual.st_mode,
                st_dev=actual.st_dev,
                st_ino=actual.st_ino,
                st_size=actual.st_size,
                st_mtime_ns=actual.st_mtime_ns,
                st_nlink=1,
                st_file_attributes=getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400),
            )
            original_lstat = Path.lstat

            def fake_lstat(path: Path) -> os.stat_result:
                if path == candidate:
                    return reparse
                return original_lstat(path)

            with mock.patch.object(Path, "lstat", fake_lstat), self.assertRaisesRegex(
                publication.PublicationError, "reparse-point directory"
            ):
                publication.subject_files(root, artifact)

    def test_finalize_rejects_symlinked_bundle(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _, predicate = self.prepare_publication(temporary)
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
            target = Path(temporary) / "bundle-target.json"
            self.write_bundle(target, predicate, records)
            bundle_path = Path(temporary) / "bundle-link.json"

            def assert_rejected() -> None:
                with self.assertRaisesRegex(
                    publication.PublicationError, "regular physical non-reparse"
                ):
                    publication.finalize(
                        SimpleNamespace(
                            publication_root=root,
                            bundle=bundle_path,
                            attestation_id="att_1",
                            attestation_url=(
                                "https://github.com/example/coding-agent/attestations/att_1"
                            ),
                        )
                    )

            try:
                bundle_path.symlink_to(target)
            except OSError:
                bundle_path.write_bytes(target.read_bytes())
                original_lstat = Path.lstat

                def fake_lstat(path: Path) -> os.stat_result:
                    if path == bundle_path:
                        return self.symlink_mode_for(path, original_lstat)
                    return original_lstat(path)

                with mock.patch.object(Path, "lstat", fake_lstat):
                    assert_rejected()
            else:
                assert_rejected()

    def test_prepare_rejects_symlinked_staging_report(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            report_path = artifact / publication.VALIDATION_REPORT
            target = Path(temporary) / "outside-report.json"
            target.write_bytes(report_path.read_bytes())
            report_path.unlink()

            def assert_rejected() -> None:
                with self.assertRaisesRegex(
                    publication.PublicationError, "regular physical non-reparse"
                ):
                    publication.prepare(self.prepare_args(root, artifact))

            try:
                report_path.symlink_to(target)
            except OSError:
                report_path.write_bytes(target.read_bytes())
                original_lstat = Path.lstat

                def fake_lstat(path: Path) -> os.stat_result:
                    if path == report_path:
                        return self.symlink_mode_for(path, original_lstat)
                    return original_lstat(path)

                with mock.patch.object(Path, "lstat", fake_lstat):
                    assert_rejected()
            else:
                assert_rejected()

    def test_strict_json_rejects_nonstandard_constants(self) -> None:
        for constant in ("NaN", "Infinity", "-Infinity"):
            with self.subTest(constant=constant), self.assertRaisesRegex(
                publication.PublicationError, "non-standard JSON constant"
            ):
                publication.strict_json_loads(
                    '{"value":' + constant + "}", "Mutation fixture"
                )

    def test_validate_predicate_rejects_string_coercion_for_integer_fields(self) -> None:
        for container_name, member in (("publication", "runId"), ("publication", "runAttempt"), ("sourceArtifact", "id")):
            with self.subTest(field=f"{container_name}.{member}"), tempfile.TemporaryDirectory() as temporary:
                root, _, _ = self.prepare_publication(temporary)
                predicate_path = root / publication.PREDICATE_FILE
                predicate = json.loads(predicate_path.read_text(encoding="utf-8"))
                predicate[container_name][member] = str(predicate[container_name][member])
                predicate_path.write_text(
                    json.dumps(predicate, sort_keys=True) + "\n", encoding="utf-8", newline="\n"
                )
                records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
                with self.assertRaisesRegex(publication.PublicationError, "positive JSON integer"):
                    publication.validate_predicate(root, records)

    def test_validate_predicate_rejects_string_coercion_for_text_fields(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _, _ = self.prepare_publication(temporary)
            predicate_path = root / publication.PREDICATE_FILE
            predicate = json.loads(predicate_path.read_text(encoding="utf-8"))
            predicate["publication"]["serverUrl"] = 7
            predicate_path.write_text(
                json.dumps(predicate, sort_keys=True) + "\n", encoding="utf-8", newline="\n"
            )
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
            with self.assertRaisesRegex(publication.PublicationError, "must be a JSON string"):
                publication.validate_predicate(root, records)

    def test_read_bytes_rejects_identity_change_during_read(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "stable.txt"
            path.write_bytes(b"stable")
            actual = path.lstat()
            changed = SimpleNamespace(
                st_mode=actual.st_mode,
                st_dev=actual.st_dev,
                st_ino=actual.st_ino,
                st_size=actual.st_size,
                st_mtime_ns=actual.st_mtime_ns + 1,
                st_nlink=1,
                st_file_attributes=getattr(actual, "st_file_attributes", 0),
            )
            with mock.patch.object(
                publication, "require_file", side_effect=[actual, changed]
            ), self.assertRaisesRegex(publication.PublicationError, "changed while it was read"):
                publication.read_bytes(path, "Stable fixture", 64)

    def test_require_file_rejects_reparse_points_and_hardlinks(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "payload.txt"
            path.write_bytes(b"payload")
            actual = path.lstat()
            reparse = SimpleNamespace(
                st_mode=actual.st_mode,
                st_size=actual.st_size,
                st_nlink=1,
                st_file_attributes=getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400),
            )
            with mock.patch.object(Path, "lstat", return_value=reparse), self.assertRaisesRegex(
                publication.PublicationError, "non-reparse"
            ):
                publication.require_file(path, "Reparse fixture")

            linked = Path(temporary) / "payload-hardlink.txt"
            try:
                os.link(path, linked)
            except OSError as error:
                self.skipTest(f"hardlink creation unavailable: {error}")
            with self.assertRaisesRegex(publication.PublicationError, "hard-linked"):
                publication.require_file(path, "Hardlink fixture")

    def test_verify_rejects_non_string_attestation_id(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _ = self.prepare_and_finalize(temporary)
            metadata_path = root / publication.PUBLICATION_FILE
            metadata = json.loads(metadata_path.read_text(encoding="utf-8"))
            metadata["attestation"]["id"] = 7
            metadata_path.write_text(
                json.dumps(metadata, sort_keys=True) + "\n", encoding="utf-8", newline="\n"
            )
            with self.assertRaisesRegex(publication.PublicationError, "invalid attestation ID"):
                publication.verify(self.verify_args(root))

    def test_verify_rejects_payload_tamper(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, artifact = self.prepare_and_finalize(temporary)
            payload = artifact / "CodingAgent.LlmTokenReservationRecovery.dll"
            payload.write_bytes(payload.read_bytes() + b"tampered")
            with self.assertRaisesRegex(publication.PublicationError, "digest does not match"):
                publication.verify(self.verify_args(root))

    def test_verify_rejects_unexpected_root_file(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _ = self.prepare_and_finalize(temporary)
            (root / "unreviewed.txt").write_text(
                "unreviewed\n", encoding="utf-8", newline="\n"
            )
            with self.assertRaisesRegex(publication.PublicationError, "top-level"):
                publication.verify(self.verify_args(root))


if __name__ == "__main__":
    unittest.main()
