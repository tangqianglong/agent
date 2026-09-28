from __future__ import annotations

import base64
import hashlib
import importlib.util
import json
import os
import stat
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

MODULE_PATH = Path(__file__).resolve().parents[1] / "event_archive_restore_publication.py"
SPEC = importlib.util.spec_from_file_location("event_archive_restore_publication", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
publication = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(publication)
validator = publication.artifact_validator

COMMIT_SHA = "1" * 40
WORKFLOW_SHA = COMMIT_SHA
SOURCE_DIGEST = "3" * 64


class EventArchiveRestorePublicationTests(unittest.TestCase):
    def create_artifact(self, publication_root: Path, extra_file: str | None = None) -> Path:
        artifact = publication_root / publication.ARTIFACT_DIRECTORY
        artifact.mkdir()
        for name in validator.ALLOWED_FIRST_PARTY_FILES:
            path = artifact / name
            if name.endswith(".deps.json"):
                continue
            if name.endswith(".runtimeconfig.json"):
                path.write_text('{"runtimeOptions": {}}\n', encoding="utf-8", newline="\n")
            else:
                path.write_bytes((name + "\n").encode("utf-8"))

        libraries = {
            f"{name}/1.0.0": {"type": "project", "serviceable": False, "sha512": ""}
            for name in sorted(validator.EXPECTED_FIRST_PARTY_LIBRARIES)
        }
        libraries["Microsoft.Data.SqlClient/7.0.2"] = {
            "type": "package",
            "serviceable": True,
            "sha512": "sha512-test",
        }
        deps = {"targets": {".NETCoreApp,Version=v10.0": {}}, "libraries": libraries}
        (artifact / f"{validator.ENTRYPOINT}.deps.json").write_text(
            json.dumps(deps, sort_keys=True) + "\n", encoding="utf-8", newline="\n"
        )
        (artifact / "published-help.txt").write_text(
            "CodingAgent isolated Event archive restore, evidence recovery, and evidence verifier\n"
            "Restore to a new File Job Store directory:\n"
            "Restore to an empty marker-bound isolated SQL Server database:\n"
            "Recover final evidence after target commit when only the prepared receipt remains:\n"
            "Verify authenticated restore evidence and its schema-matched sibling prepared receipt (read-only):\n"
            "--runtime-policy <strict-read-only-json>\n"
            "--runtime-observation <strict-dsse-json>\n"
            "--runtime-observation-trust-bundle <strict-json>\n"
            "--runtime-observation-trust-bundle-sha256 <64-lowercase-hex>\n"
            "--runtime-observation-min-sequence <positive-integer>\n"
            "--runtime-observation-min-trust-bundle-sequence <positive-integer>\n"
            "Restore reads the complete archive three times, reads both the strict runtime policy "
            "and signed runtime observation three times, writes an authenticated v3 prepared receipt "
            "before commit, then requires a separate committed-target readback before publishing v4 "
            "final evidence.\n"
            "Evidence recovery reads its current runtime policy and signed runtime observation twice. "
            "The observation is trusted only because a pinned organizational key signed the DSSE statement; "
            "verification does not independently prove that the observer correctly read Kubernetes or that "
            "the cluster enforced the claimed controls.\n"
            "A prepared receipt is never a success signal.\n"
            "Recovery cannot prove the original commit time.\n"
            "SQL evidence recovery must use a separately provisioned SELECT-only identity assigned "
            "only to coding_agent_event_archive_restore_recovery; ApplicationIntent=ReadOnly is only "
            "a routing intent, not an authorization boundary.\n",
            encoding="utf-8",
            newline="\n",
        )
        sql_dir = artifact / "sql"
        sql_dir.mkdir()
        sql = sql_dir / validator.SQL_FILE
        sql.write_text(
            "CREATE ROLE coding_agent_event_archive_restore AUTHORIZATION dbo;\n"
            "CREATE ROLE coding_agent_event_archive_restore_recovery AUTHORIZATION dbo;\n"
            "GRANT SELECT ON OBJECT::agent.EventArchiveRestoreTarget TO coding_agent_event_archive_restore_recovery;\n"
            "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.EventArchiveRestoreTarget TO coding_agent_event_archive_restore_recovery;\n"
            "GRANT SELECT ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;\n"
            "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobs TO coding_agent_event_archive_restore_recovery;\n"
            "GRANT SELECT ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;\n"
            "DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON OBJECT::agent.AgentJobEvents TO coding_agent_event_archive_restore_recovery;\n"
            "DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION, CREATE ROLE, CREATE USER, EXECUTE TO coding_agent_event_archive_restore;\n"
            "DENY ALTER, ALTER ANY SCHEMA, ALTER ANY USER, ALTER ANY ROLE, TAKE OWNERSHIP, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION, CREATE ROLE, CREATE USER, EXECUTE TO coding_agent_event_archive_restore_recovery;\n",
            encoding="utf-8",
            newline="\n",
        )
        digest = hashlib.sha256(sql.read_bytes()).hexdigest()
        (sql_dir / f"{validator.SQL_FILE}.sha256").write_text(
            f"{digest}  {validator.SQL_FILE}\n", encoding="utf-8", newline="\n"
        )
        if extra_file is not None:
            path = artifact / extra_file
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"extra\n")
        report_path = artifact / publication.VALIDATION_REPORT
        report = validator.validate_artifact(artifact, report_path)
        validator.write_report(report_path, report)
        return artifact

    @staticmethod
    def prepare_args(publication_root: Path, artifact: Path, **overrides: str) -> SimpleNamespace:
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
            "workflow_ref": "example/coding-agent/.github/workflows/production-ci.yml@refs/heads/main",
            "workflow_sha": WORKFLOW_SHA,
            "environment": "production-artifact",
            "source_artifact_id": "200",
            "source_artifact_digest": SOURCE_DIGEST,
        }
        values.update(overrides)
        return SimpleNamespace(**values)

    @staticmethod
    def bundle(predicate: dict[str, object], records: list[tuple[str, str]]) -> dict[str, object]:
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

    def verify_args(self, root: Path) -> SimpleNamespace:
        return SimpleNamespace(
            publication_root=root,
            expected_repository="example/coding-agent",
            expected_commit_sha=COMMIT_SHA,
            expected_workflow_sha=WORKFLOW_SHA,
            expected_source_artifact_id="200",
            expected_source_artifact_digest=SOURCE_DIGEST,
        )

    def test_prepare_finalize_and_verify_clean_publication(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _ = self.prepare_and_finalize(temporary)
            result = publication.verify(self.verify_args(root))
            self.assertEqual(publication.PUBLICATION_SCHEMA, result["schema"])
            self.assertGreater(result["subjects"]["count"], 1)
            self.assertTrue((root / publication.BUNDLE_FILE).is_file())
            manifest = (root / publication.SUBJECTS_MANIFEST).read_text(encoding="utf-8")
            self.assertIn(
                f"{publication.ARTIFACT_DIRECTORY}/{publication.VALIDATION_REPORT}",
                manifest,
            )

    def test_strict_json_rejects_nonstandard_constants(self) -> None:
        for constant in ("NaN", "Infinity", "-Infinity"):
            with self.subTest(constant=constant), self.assertRaisesRegex(
                publication.PublicationError, "non-standard JSON constant"
            ):
                publication.strict_json_loads(
                    '{"value":' + constant + "}", "Mutation fixture"
                )

    def test_subject_files_rejects_nested_windows_reparse_directory(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            candidate = artifact / "sql"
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

    def test_validate_predicate_rejects_string_coercion_for_integer_fields(self) -> None:
        for container_name, member in (
            ("publication", "runId"),
            ("publication", "runAttempt"),
            ("sourceArtifact", "id"),
        ):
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

    def test_symlink_metadata_is_rejected_before_bundle_open(self) -> None:
        symlink = SimpleNamespace(
            st_mode=stat.S_IFLNK | 0o777,
            st_size=7,
            st_nlink=1,
            st_file_attributes=0,
        )
        with (
            mock.patch.object(Path, "lstat", return_value=symlink),
            mock.patch.object(publication.os, "open") as open_bundle,
            self.assertRaisesRegex(
                publication.PublicationError,
                r"\AGenerated attestation bundle must be a regular physical non-reparse file\.\Z",
            ),
        ):
            publication.read_bytes(Path("bundle-link.json"), "Generated attestation bundle", 64)
        open_bundle.assert_not_called()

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

    def test_finalize_rejects_hard_linked_bundle(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _, predicate = self.prepare_publication(temporary)
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
            bundle_target = Path(temporary) / "bundle-target.json"
            bundle_target.write_text(
                json.dumps(self.bundle(predicate, records), sort_keys=True) + "\n",
                encoding="utf-8",
                newline="\n",
            )
            bundle_link = Path(temporary) / "bundle-hardlink.json"
            try:
                os.link(bundle_target, bundle_link)
            except OSError as error:
                self.skipTest(f"hardlink creation unavailable: {error}")
            with self.assertRaisesRegex(publication.PublicationError, "hard-linked"):
                publication.finalize(
                    SimpleNamespace(
                        publication_root=root,
                        bundle=bundle_link,
                        attestation_id="attestation_123",
                        attestation_url=(
                            "https://github.com/example/coding-agent/attestations/attestation_123"
                        ),
                    )
                )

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

    def test_verify_rejects_top_level_reparse_entry(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _ = self.prepare_and_finalize(temporary)
            candidate = root / publication.PUBLICATION_FILE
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
                publication.PublicationError, "reparse-point entry"
            ):
                publication.verify(self.verify_args(root))

    def test_verify_rejects_tree_identity_drift_before_final_confirmation(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, artifact = self.prepare_and_finalize(temporary)
            original_read_json = publication.read_json
            mutated = False

            def read_then_replace(
                path: Path, label: str, maximum_bytes: int
            ) -> dict[str, object]:
                nonlocal mutated
                value = original_read_json(path, label, maximum_bytes)
                if path.name == publication.PUBLICATION_FILE and not mutated:
                    mutated = True
                    victim = artifact / f"{validator.ENTRYPOINT}.dll"
                    replacement = root.parent / "replacement.dll"
                    replacement.write_bytes(victim.read_bytes())
                    os.replace(replacement, victim)
                return value

            with mock.patch.object(
                publication, "read_json", side_effect=read_then_replace
            ), self.assertRaisesRegex(
                publication.PublicationError, "tree changed while it was verified"
            ):
                publication.verify(self.verify_args(root))

    def test_prepare_requires_exact_workflow_identity(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            with self.assertRaisesRegex(publication.PublicationError, "Workflow ref"):
                publication.prepare(
                    self.prepare_args(
                        root,
                        artifact,
                        workflow_ref=(
                            "example/coding-agent/.github/workflows/production-ci.yml@refs/heads/other"
                        ),
                    )
                )

        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            with self.assertRaisesRegex(publication.PublicationError, "Workflow SHA"):
                publication.prepare(
                    self.prepare_args(root, artifact, workflow_sha="2" * 40)
                )
    def test_prepare_restricts_publication_to_default_branch_push(self) -> None:
        cases = {
            "pull request": {"event_name": "pull_request"},
            "non-default branch": {"ref": "refs/heads/feature"},
            "wrong environment": {"environment": "staging"},
        }
        for label, overrides in cases.items():
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary) / "publication"
                root.mkdir()
                artifact = self.create_artifact(root)
                with self.assertRaises(publication.PublicationError):
                    publication.prepare(self.prepare_args(root, artifact, **overrides))
                self.assertTrue((artifact / publication.VALIDATION_REPORT).is_file())

    def test_prepare_rejects_staging_report_that_does_not_match_revalidation(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            report_path = artifact / publication.VALIDATION_REPORT
            report = json.loads(report_path.read_text(encoding="utf-8"))
            report["untrusted"] = True
            report_path.write_text(
                json.dumps(report, sort_keys=True) + "\n", encoding="utf-8", newline="\n"
            )
            with self.assertRaisesRegex(publication.PublicationError, "does not match"):
                publication.prepare(self.prepare_args(root, artifact))

    def test_prepare_revalidates_recovery_help_contract(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            help_path = artifact / "published-help.txt"
            help_path.write_text(
                help_path.read_text(encoding="utf-8").replace(
                    "A prepared receipt is never a success signal.\n",
                    "",
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(
                validator.ValidationError,
                "A prepared receipt is never a success signal",
            ):
                publication.prepare(self.prepare_args(root, artifact))

    def test_prepare_revalidates_sql_recovery_identity_help_contract(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            help_path = artifact / "published-help.txt"
            help_path.write_text(
                help_path.read_text(encoding="utf-8").replace(
                    "SQL evidence recovery must use a separately provisioned SELECT-only identity",
                    "SQL evidence recovery may reuse the restore identity",
                ),
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(
                validator.ValidationError,
                "SQL evidence recovery must use a separately provisioned SELECT-only identity",
            ):
                publication.prepare(self.prepare_args(root, artifact))

    def test_prepare_rejects_nonportable_subject_path(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root, extra_file="bad name.dll")
            with self.assertRaisesRegex(publication.PublicationError, "non-portable"):
                publication.prepare(self.prepare_args(root, artifact))

    def test_finalize_rejects_bundle_subject_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            predicate = publication.prepare(self.prepare_args(root, artifact))
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
            bundle = self.bundle(predicate, records[:-1])
            bundle_path = Path(temporary) / "bundle.json"
            bundle_path.write_text(
                json.dumps(bundle) + "\n", encoding="utf-8", newline="\n"
            )
            with self.assertRaisesRegex(publication.PublicationError, "subject set"):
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

    def test_finalize_rejects_duplicate_json_members(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            predicate = publication.prepare(self.prepare_args(root, artifact))
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
            serialized = json.dumps(self.bundle(predicate, records), separators=(",", ":"))
            bundle_path = Path(temporary) / "bundle.json"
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

    @unittest.skipUnless(hasattr(os, "symlink"), "symlink support is unavailable")
    def test_finalize_rejects_symlinked_bundle(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            predicate = publication.prepare(self.prepare_args(root, artifact))
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
            target = Path(temporary) / "bundle-target.json"
            target.write_text(
                json.dumps(self.bundle(predicate, records)) + "\n",
                encoding="utf-8",
                newline="\n",
            )
            bundle_path = Path(temporary) / "bundle-link.json"
            try:
                bundle_path.symlink_to(target)
            except OSError as error:
                self.skipTest(f"symlink creation unavailable: {error}")
            target_bytes = target.read_bytes()
            members_before = {
                path.relative_to(root).as_posix(): path.read_bytes()
                for path in root.rglob("*") if path.is_file()
            }
            with self.assertRaisesRegex(
                publication.PublicationError,
                r"\AGenerated attestation bundle must be a regular physical non-reparse file\.\Z",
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
            self.assertFalse(os.path.lexists(root / publication.BUNDLE_FILE))
            self.assertTrue(bundle_path.is_symlink())
            self.assertEqual(target_bytes, target.read_bytes())
            self.assertEqual(
                members_before,
                {
                    path.relative_to(root).as_posix(): path.read_bytes()
                    for path in root.rglob("*") if path.is_file()
                },
            )

    def test_finalize_rejects_bundle_predicate_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            predicate = publication.prepare(self.prepare_args(root, artifact))
            records = publication.parse_manifest(root / publication.SUBJECTS_MANIFEST)
            drifted = json.loads(json.dumps(predicate))
            drifted["publication"]["runAttempt"] = 99
            bundle_path = Path(temporary) / "bundle.json"
            bundle_path.write_text(
                json.dumps(self.bundle(drifted, records)) + "\n",
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(publication.PublicationError, "predicate does not match"):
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

    def test_verify_rejects_payload_tampering(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, artifact = self.prepare_and_finalize(temporary)
            entrypoint = artifact / f"{validator.ENTRYPOINT}.dll"
            entrypoint.write_bytes(entrypoint.read_bytes() + b"tampered")
            with self.assertRaisesRegex(publication.PublicationError, "digest does not match"):
                publication.verify(self.verify_args(root))

    def test_verify_rejects_unexpected_top_level_file(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, _ = self.prepare_and_finalize(temporary)
            (root / "unreviewed.txt").write_text(
                "unreviewed\n", encoding="utf-8", newline="\n"
            )
            with self.assertRaisesRegex(publication.PublicationError, "top-level"):
                publication.verify(self.verify_args(root))

    @unittest.skipUnless(hasattr(os, "symlink"), "symlink support is unavailable")
    def test_prepare_rejects_symlinked_staging_report(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "publication"
            root.mkdir()
            artifact = self.create_artifact(root)
            report = artifact / publication.VALIDATION_REPORT
            target = Path(temporary) / "outside.json"
            target.write_bytes(report.read_bytes())
            report.unlink()
            try:
                report.symlink_to(target)
            except OSError as error:
                self.skipTest(f"symlink creation unavailable: {error}")
            with self.assertRaises(publication.PublicationError):
                publication.prepare(self.prepare_args(root, artifact))


if __name__ == "__main__":
    unittest.main()
