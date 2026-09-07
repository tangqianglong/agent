from __future__ import annotations

import base64
import hashlib
import importlib.util
import json
import stat
import subprocess
import sys
import tempfile
import unittest
import warnings
import zipfile
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

MODULE_PATH = Path(__file__).resolve().parents[1] / "evaluation_fixture_registry_publication.py"
SPEC = importlib.util.spec_from_file_location("evaluation_registry_publication", MODULE_PATH)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("Could not load evaluation registry publication validator.")
publication = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(publication)


class EvaluationFixtureRegistryPublicationTests(unittest.TestCase):
    repository = "example/coding-agent"
    repository_id = "42"
    default_branch = "main"
    source_run_id = "101"
    source_run_attempt = "3"
    source_artifact_id = "202"
    source_artifact_name = "reviewed-fixtures"
    source_digest = "sha256:" + "a" * 64
    source_sha = "1" * 40
    source_workflow = (
        b"name: fixture-source\n"
        b"on: workflow_dispatch\n"
        b"jobs:\n"
        b"  fixture:\n"
        b"    runs-on: ubuntu-24.04\n"
        b"    steps:\n"
        b"      - uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a\n"
    )
    source_workflow_digest = "sha256:" + hashlib.sha256(source_workflow).hexdigest()
    publisher_artifact_id = "303"
    publisher_digest = "sha256:" + "b" * 64
    publication_sha = "2" * 40
    run_id = "404"
    run_attempt = "2"

    @staticmethod
    def write_json(path: Path, value: object) -> None:
        path.write_text(
            json.dumps(value, indent=2, sort_keys=True) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    def artifact_metadata(self) -> dict[str, object]:
        return {
            "id": int(self.source_artifact_id),
            "name": self.source_artifact_name,
            "size_in_bytes": 123,
            "expired": False,
            "created_at": "2026-08-27T00:00:00Z",
            "expires_at": "2026-09-26T00:00:00Z",
            "digest": self.source_digest,
            "workflow_run": {
                "id": int(self.source_run_id),
                "repository_id": int(self.repository_id),
                "head_repository_id": int(self.repository_id),
                "head_branch": self.default_branch,
                "head_sha": self.source_sha,
            },
        }

    def run_metadata(self) -> dict[str, object]:
        repository = {"id": int(self.repository_id), "full_name": self.repository}
        return {
            "id": int(self.source_run_id),
            "run_attempt": int(self.source_run_attempt),
            "status": "completed",
            "conclusion": "success",
            "event": "workflow_dispatch",
            "path": ".github/workflows/fixture-source.yml",
            "head_branch": self.default_branch,
            "head_sha": self.source_sha,
            "html_url": "https://github.com/example/coding-agent/actions/runs/101",
            "repository": repository,
            "head_repository": repository,
            "referenced_workflows": [],
        }

    def validate_source(
        self,
        root: Path,
        *,
        artifact: dict[str, object] | None = None,
        run: dict[str, object] | None = None,
        workflow: bytes | None = None,
    ) -> Path:
        workflow_payload = workflow or self.source_workflow
        workflow_digest = "sha256:" + hashlib.sha256(workflow_payload).hexdigest()
        fixture_root = root / "fixtures"
        fixture_root.mkdir()
        (fixture_root / "input.txt").write_text("fixture\n", encoding="utf-8", newline="\n")
        artifact_path = root / "artifact.json"
        run_path = root / "run.json"
        workflow_path = root / "fixture-source.yml"
        receipt_path = root / "source-artifact.json"
        self.write_json(artifact_path, artifact or self.artifact_metadata())
        self.write_json(run_path, run or self.run_metadata())
        workflow_path.write_bytes(workflow_payload)
        publication.validate_source(
            SimpleNamespace(
                fixture_root=fixture_root,
                artifact_metadata=artifact_path,
                run_metadata=run_path,
                workflow_file=workflow_path,
                output=receipt_path,
                server_url="https://github.com",
                repository=self.repository,
                repository_id=self.repository_id,
                source_run_id=self.source_run_id,
                source_run_attempt=self.source_run_attempt,
                source_artifact_id=self.source_artifact_id,
                source_artifact_name=self.source_artifact_name,
                source_artifact_digest=self.source_digest,
                source_commit_sha=self.source_sha,
                default_branch=self.default_branch,
                source_workflow_path=".github/workflows/fixture-source.yml",
                source_workflow_sha256=workflow_digest,
            )
        )
        return receipt_path

    def write_production_extraction_receipt(self, root: Path, source_receipt: Path) -> Path:
        source_payload = source_receipt.read_bytes()
        source = publication.read_json(source_receipt, "Source receipt")
        artifact = source["artifact"]
        receipt = {
            "schema": publication.EXTRACTION_SCHEMA,
            "sourceReceiptSha256": "sha256:" + hashlib.sha256(source_payload).hexdigest(),
            "artifact": {
                "id": artifact["id"],
                "name": artifact["name"],
                "digest": artifact["digest"],
                "sizeInBytes": artifact["sizeInBytes"],
            },
            "archive": {
                "fileName": "artifact.zip",
                "digest": artifact["digest"],
                "sizeInBytes": artifact["sizeInBytes"],
            },
            "extraction": {
                "entries": 1,
                "files": 1,
                "directories": 0,
                "totalBytes": 8,
                "fixtureDigest": self.registry_payload()["fixtureDigest"],
                "fdRelative": True,
                "fdRelativeWasRequired": True,
            },
            "checks": {
                "archiveWasUniqueRegularFile": True,
                "archiveDigestMatched": True,
                "archiveSizeMatched": True,
                "archiveStayedStable": True,
                "pathsWereCanonicalAscii": True,
                "caseInsensitivePathsWereUnique": True,
                "entriesWereRegularFilesOrDirectories": True,
                "compressionMethodsWereApproved": True,
                "filesWereCreatedExclusively": True,
                "destinationStayedStable": True,
                "terminalInventoryWasRehashed": True,
                "partialDestinationCleanupWasConfigured": True,
            },
        }
        publication.validate_extraction_receipt(
            receipt,
            source_receipt=source,
            source_receipt_sha256=receipt["sourceReceiptSha256"],
            require_fd_relative=True,
        )
        receipt_path = root / "source-extraction-input.json"
        self.write_json(receipt_path, receipt)
        return receipt_path

    def create_publisher_bundle(self, root: Path) -> tuple[Path, Path, str]:
        bundle = root / "publisher"
        bundle.mkdir()
        (bundle / "CodingAgent.Evaluation.dll").write_bytes(b"publisher")
        (bundle / "CodingAgent.Evaluation.deps.json").write_text("{}\n", encoding="utf-8", newline="\n")
        manifest = bundle / publication.PUBLISHER_MANIFEST_FILE
        result = publication.create_publisher_manifest(
            SimpleNamespace(bundle_root=bundle, output=manifest)
        )
        publication.verify_publisher_bundle(
            SimpleNamespace(
                bundle_root=bundle,
                manifest=manifest,
                expected_manifest_sha256=result["manifestSha256"],
            )
        )
        return bundle, manifest, result["manifestSha256"]

    def registry_payload(self) -> dict[str, object]:
        fixtures = [
            {
                "path": "workspace/input.txt",
                "kind": "file",
                "length": 8,
                "sha256": "sha256:" + hashlib.sha256(b"fixture\n").hexdigest(),
            }
        ]
        return {
            "schemaVersion": publication.REGISTRY_SCHEMA,
            "registryId": "production-fixtures",
            "registryVersion": "v1",
            "suiteId": "production-smoke",
            "suiteVersion": "v1",
            "totalFiles": 1,
            "totalBytes": 8,
            "fixtureDigest": publication.fixture_set_digest(fixtures),
            "fixtures": fixtures,
        }

    def unprepared_publication(self, root: Path) -> tuple[Path, SimpleNamespace]:
        receipt = self.validate_source(root)
        extraction_receipt = self.write_production_extraction_receipt(root, receipt)
        _, manifest, manifest_sha = self.create_publisher_bundle(root)
        publication_root = root / "publication"
        registry_root = publication_root / publication.REGISTRY_DIRECTORY
        registry_root.mkdir(parents=True)
        registry_name = (
            f"evaluation-fixture-registry-{self.publication_sha}-{self.run_id}-{self.run_attempt}.json"
        )
        self.write_json(registry_root / registry_name, self.registry_payload())
        args = SimpleNamespace(
            publication_root=publication_root,
            source_receipt=receipt,
            extraction_receipt=extraction_receipt,
            publisher_manifest=manifest,
            server_url="https://github.com",
            repository=self.repository,
            repository_id=self.repository_id,
            commit_sha=self.publication_sha,
            ref=f"refs/heads/{self.default_branch}",
            default_branch=self.default_branch,
            run_id=self.run_id,
            run_attempt=self.run_attempt,
            workflow_ref=(
                f"{self.repository}/{publication.WORKFLOW_PATH}@refs/heads/{self.default_branch}"
            ),
            workflow_sha=self.publication_sha,
            environment=publication.ENVIRONMENT,
            runner_environment="github-hosted",
            runner_os="Linux",
            runner_arch="X64",
            publisher_artifact_id=self.publisher_artifact_id,
            publisher_artifact_digest=self.publisher_digest,
            publisher_manifest_sha256=manifest_sha,
        )
        return publication_root, args

    def prepare_publication(self, root: Path) -> tuple[Path, dict[str, object]]:
        publication_root, args = self.unprepared_publication(root)
        predicate = publication.prepare(args)
        return publication_root, predicate

    def bundle(self, predicate: dict[str, object], records: list[tuple[str, str]]) -> dict[str, object]:
        statement = {
            "_type": publication.IN_TOTO_STATEMENT_TYPE,
            "subject": [
                {"name": name, "digest": {"sha256": file_digest}}
                for name, file_digest in records
            ],
            "predicateType": predicate["predicateType"],
            "predicate": predicate,
        }
        return {
            "mediaType": publication.SIGSTORE_BUNDLE_MEDIA_TYPE,
            "verificationMaterial": {
                "certificate": {"rawBytes": base64.b64encode(b"certificate").decode("ascii")}
            },
            "dsseEnvelope": {
                "payloadType": publication.IN_TOTO_PAYLOAD_TYPE,
                "payload": base64.b64encode(
                    json.dumps(statement, separators=(",", ":")).encode("utf-8")
                ).decode("ascii"),
                "signatures": [{"sig": base64.b64encode(b"signature").decode("ascii")}],
            },
        }

    def finalize_publication(self, root: Path) -> Path:
        publication_root, predicate = self.prepare_publication(root)
        records = publication.manifest_records(publication_root)
        bundle_path = root / "generated-bundle.json"
        self.write_json(bundle_path, self.bundle(predicate, records))
        publication.finalize(
            SimpleNamespace(
                publication_root=publication_root,
                bundle=bundle_path,
                attestation_id="attestation_1",
                attestation_url=(
                    "https://github.com/example/coding-agent/attestations/attestation_1"
                ),
            )
        )
        return publication_root

    def write_source_receipt_for_archive(self, root: Path, archive_path: Path) -> Path:
        payload = archive_path.read_bytes()
        receipt = {
            "schema": publication.SOURCE_SCHEMA,
            "serverUrl": "https://github.com",
            "repository": self.repository,
            "repositoryId": int(self.repository_id),
            "artifact": {
                "id": int(self.source_artifact_id),
                "name": self.source_artifact_name,
                "digest": "sha256:" + hashlib.sha256(payload).hexdigest(),
                "sizeInBytes": len(payload),
                "createdAt": "2026-08-27T00:00:00Z",
                "expiresAt": "2026-09-26T00:00:00Z",
            },
            "workflowRun": {
                "id": int(self.source_run_id),
                "attempt": int(self.source_run_attempt),
                "event": "workflow_dispatch",
                "path": ".github/workflows/fixture-source.yml",
                "fileSha256": self.source_workflow_digest,
                "actionDependencies": publication.scan_source_workflow_action_dependencies(
                    self.source_workflow, self.source_workflow_digest
                ),
                "headBranch": self.default_branch,
                "headSha": self.source_sha,
                "htmlUrl": "https://github.com/example/coding-agent/actions/runs/101",
            },
            "checks": {
                "artifactMetadataMatched": True,
                "artifactNameMatched": True,
                "artifactTimestampsValid": True,
                "runCompletedSuccessfully": True,
                "runAttemptMatched": True,
                "runUsedDefaultBranch": True,
                "runUsedApprovedWorkflowPath": True,
                "workflowFileDigestMatched": True,
                "workflowActionDependencyPolicyVerified": True,
                "workflowExternalActionsPinnedByCommit": True,
                "workflowReusableLocalAndDockerActionsForbidden": True,
                "runReportedNoReusableWorkflows": True,
                "runUrlsMatched": True,
                "artifactBelongedToRun": True,
                "artifactWasNotExpired": True,
            },
        }
        publication.validate_source_receipt(receipt)
        receipt_path = root / "source-artifact.json"
        self.write_json(receipt_path, receipt)
        return receipt_path

    def create_archive(
        self,
        root: Path,
        entries: list[tuple[str | zipfile.ZipInfo, bytes]],
        *,
        compression: int = zipfile.ZIP_DEFLATED,
    ) -> tuple[Path, Path]:
        quarantine = root / "quarantine"
        quarantine.mkdir()
        archive_path = quarantine / "artifact.zip"
        with warnings.catch_warnings():
            warnings.simplefilter("ignore", UserWarning)
            with zipfile.ZipFile(archive_path, "w", compression=compression) as archive:
                for name, payload in entries:
                    archive.writestr(name, payload)
        receipt_path = self.write_source_receipt_for_archive(root, archive_path)
        return quarantine, receipt_path

    def extract_archive(
        self,
        root: Path,
        quarantine: Path,
        receipt_path: Path,
        *,
        require_fd_relative: bool = False,
    ) -> dict[str, object]:
        output = root / "extraction-receipt.json"
        return publication.extract_source_archive(
            SimpleNamespace(
                archive_root=quarantine,
                source_receipt=receipt_path,
                destination=root / "fixtures-extracted",
                output=output,
                require_fd_relative=require_fd_relative,
            )
        )

    def test_extract_source_archive_accepts_bounded_stored_and_deflated_files(self) -> None:
        for compression in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED):
            with self.subTest(compression=compression), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                quarantine, receipt_path = self.create_archive(
                    root,
                    [("cases/input.txt", b"fixture\n"), ("cases/empty.json", b"")],
                    compression=compression,
                )
                result = self.extract_archive(root, quarantine, receipt_path)
                self.assertEqual(publication.EXTRACTION_SCHEMA, result["schema"])
                self.assertEqual(2, result["extraction"]["files"])
                self.assertEqual(8, result["extraction"]["totalBytes"])
                self.assertEqual(
                    publication.fixture_set_digest(
                        [
                            {
                                "path": "cases/empty.json",
                                "length": 0,
                                "sha256": "sha256:" + hashlib.sha256(b"").hexdigest(),
                            },
                            {
                                "path": "cases/input.txt",
                                "length": 8,
                                "sha256": "sha256:" + hashlib.sha256(b"fixture\n").hexdigest(),
                            },
                        ]
                    ),
                    result["extraction"]["fixtureDigest"],
                )
                self.assertEqual(publication.secure_extraction_dirfd_supported(), result["extraction"]["fdRelative"])
                self.assertFalse(result["extraction"]["fdRelativeWasRequired"])
                self.assertTrue(result["checks"]["terminalInventoryWasRehashed"])
                self.assertTrue(result["checks"]["partialDestinationCleanupWasConfigured"])
                self.assertEqual(b"fixture\n", (root / "fixtures-extracted/cases/input.txt").read_bytes())
                self.assertTrue(result["checks"]["filesWereCreatedExclusively"])

    def run_extract_cli(
        self,
        root: Path,
        quarantine: Path,
        receipt_path: Path,
        *,
        require_fd_relative: bool = False,
    ) -> subprocess.CompletedProcess[str]:
        command = [
            sys.executable,
            str(MODULE_PATH),
            "extract-source-archive",
            "--archive-root",
            str(quarantine),
            "--source-receipt",
            str(receipt_path),
            "--destination",
            str(root / "fixtures-extracted"),
            "--output",
            str(root / "extraction-receipt.json"),
        ]
        if require_fd_relative:
            command.append("--require-fd-relative")
        return subprocess.run(command, check=False, capture_output=True, text=True, encoding="utf-8")

    def test_extract_source_archive_cli_accepts_valid_archive(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("cases/input.txt", b"fixture\n")])
            completed = self.run_extract_cli(root, quarantine, receipt_path)
            self.assertEqual(0, completed.returncode, completed.stderr)
            result = publication.read_json(root / "extraction-receipt.json", "Extraction receipt")
            self.assertEqual(publication.EXTRACTION_SCHEMA, result["schema"])
            self.assertFalse(result["extraction"]["fdRelativeWasRequired"])
            self.assertEqual(b"fixture\n", (root / "fixtures-extracted/cases/input.txt").read_bytes())

    def test_extract_source_archive_cli_enforces_platform_fd_relative_policy(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("input.txt", b"fixture")])
            completed = self.run_extract_cli(
                root,
                quarantine,
                receipt_path,
                require_fd_relative=True,
            )
            if publication.secure_extraction_dirfd_supported():
                self.assertEqual(0, completed.returncode, completed.stderr)
                result = publication.read_json(root / "extraction-receipt.json", "Extraction receipt")
                self.assertTrue(result["extraction"]["fdRelative"])
                self.assertTrue(result["extraction"]["fdRelativeWasRequired"])
            else:
                self.assertEqual(1, completed.returncode)
                self.assertIn("requires complete POSIX dirfd", completed.stderr)
                self.assertFalse((root / "fixtures-extracted").exists())

    def test_extract_source_archive_cli_rejects_digest_mismatch_before_extraction(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("input.txt", b"fixture")])
            archive_path = quarantine / "artifact.zip"
            payload = bytearray(archive_path.read_bytes())
            payload[-1] ^= 0x01
            archive_path.write_bytes(payload)
            completed = self.run_extract_cli(root, quarantine, receipt_path)
            self.assertEqual(1, completed.returncode)
            self.assertIn("digest does not match GitHub metadata", completed.stderr)
            self.assertFalse((root / "fixtures-extracted").exists())

    def test_extract_source_archive_rejects_multiple_quarantine_entries(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("input.txt", b"fixture")])
            (quarantine / "unexpected.zip").write_bytes(b"not an archive")
            with self.assertRaisesRegex(publication.PublicationError, "exactly one entry"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_archive_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("input.txt", b"fixture")])
            archive_path = quarantine / "artifact.zip"
            payload = bytearray(archive_path.read_bytes())
            payload[-1] ^= 1
            archive_path.write_bytes(payload)
            with self.assertRaisesRegex(publication.PublicationError, "digest"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_archive_size_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("input.txt", b"fixture")])
            receipt = publication.read_json(receipt_path, "Source receipt")
            receipt["artifact"]["sizeInBytes"] += 1
            receipt_path.unlink()
            self.write_json(receipt_path, receipt)
            with self.assertRaisesRegex(publication.PublicationError, "size"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_preexisting_destination(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("input.txt", b"fixture")])
            (root / "fixtures-extracted").mkdir()
            with self.assertRaisesRegex(publication.PublicationError, "must not already exist"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_traversal_and_absolute_paths(self) -> None:
        for path in ("../escape.txt", "/absolute.txt", "drive:escape.txt"):
            with self.subTest(path=path), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                quarantine, receipt_path = self.create_archive(root, [(path, b"fixture")])
                with self.assertRaisesRegex(publication.PublicationError, "path"):
                    self.extract_archive(root, quarantine, receipt_path)
                self.assertFalse((root / "escape.txt").exists())

    def test_extract_source_archive_rejects_backslash_path(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, _ = self.create_archive(root, [("dir/escape.txt", b"fixture")])
            archive_path = quarantine / "artifact.zip"
            payload = archive_path.read_bytes().replace(b"dir/escape.txt", b"dir\\escape.txt")
            archive_path.write_bytes(payload)
            receipt_path = root / "source-artifact.json"
            receipt_path.unlink()
            receipt_path = self.write_source_receipt_for_archive(root, archive_path)
            with self.assertRaisesRegex(publication.PublicationError, "path"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_duplicate_paths(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(
                root,
                [("input.txt", b"first"), ("input.txt", b"second")],
            )
            with self.assertRaisesRegex(publication.PublicationError, "duplicate path"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_case_insensitive_collisions(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(
                root,
                [("Cases/input.txt", b"first"), ("cases/other.txt", b"second")],
            )
            with self.assertRaisesRegex(publication.PublicationError, "case-insensitive"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_file_parent_collision(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(
                root,
                [("cases", b"file"), ("cases/input.txt", b"child")],
            )
            with self.assertRaisesRegex(publication.PublicationError, "beneath a regular file"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_symlink_entry(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            link = zipfile.ZipInfo("link")
            link.create_system = 3
            link.external_attr = (stat.S_IFLNK | 0o777) << 16
            quarantine, receipt_path = self.create_archive(root, [(link, b"target")])
            with self.assertRaisesRegex(publication.PublicationError, "special file"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_encrypted_flag(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, _ = self.create_archive(root, [("input.txt", b"fixture")])
            archive_path = quarantine / "artifact.zip"
            payload = bytearray(archive_path.read_bytes())
            central = payload.index(b"PK\x01\x02")
            flags = int.from_bytes(payload[central + 8 : central + 10], "little") | 0x1
            payload[central + 8 : central + 10] = flags.to_bytes(2, "little")
            archive_path.write_bytes(payload)
            receipt_path = root / "source-artifact.json"
            receipt_path.unlink()
            receipt_path = self.write_source_receipt_for_archive(root, archive_path)
            with self.assertRaisesRegex(publication.PublicationError, "encrypted"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_unsupported_compression(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(
                root,
                [("input.txt", b"fixture")],
                compression=zipfile.ZIP_BZIP2,
            )
            with self.assertRaisesRegex(publication.PublicationError, "unsupported compression"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_enforces_file_count_and_size_bounds(self) -> None:
        cases = (
            ("MAX_FIXTURE_FILES", 1, [("one.txt", b"1"), ("two.txt", b"2")], "file-count"),
            ("MAX_FIXTURE_FILE_BYTES", 1, [("input.txt", b"12")], "per-file"),
            ("MAX_FIXTURE_TOTAL_BYTES", 1, [("one.txt", b"1"), ("two.txt", b"2")], "total"),
        )
        for constant, limit, entries, message in cases:
            with self.subTest(constant=constant), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                quarantine, receipt_path = self.create_archive(root, entries)
                with mock.patch.object(publication, constant, limit):
                    with self.assertRaisesRegex(publication.PublicationError, message):
                        self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_requires_dirfd_when_requested(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("input.txt", b"fixture")])
            with mock.patch.object(publication, "secure_extraction_dirfd_supported", return_value=False):
                with self.assertRaisesRegex(publication.PublicationError, "requires complete POSIX dirfd"):
                    self.extract_archive(
                        root,
                        quarantine,
                        receipt_path,
                        require_fd_relative=True,
                    )
            self.assertFalse((root / "fixtures-extracted").exists())

    def test_extract_source_archive_cleans_partial_destination_after_crc_failure(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, _ = self.create_archive(
                root,
                [("a.txt", b"first"), ("b.txt", b"second")],
                compression=zipfile.ZIP_STORED,
            )
            archive_path = quarantine / "artifact.zip"
            with zipfile.ZipFile(archive_path, "r") as archive:
                info = archive.getinfo("b.txt")
                header_offset = info.header_offset
            payload = bytearray(archive_path.read_bytes())
            name_length = int.from_bytes(payload[header_offset + 26 : header_offset + 28], "little")
            extra_length = int.from_bytes(payload[header_offset + 28 : header_offset + 30], "little")
            data_offset = header_offset + 30 + name_length + extra_length
            payload[data_offset] ^= 0x01
            archive_path.write_bytes(payload)
            receipt_path = root / "source-artifact.json"
            receipt_path.unlink()
            receipt_path = self.write_source_receipt_for_archive(root, archive_path)

            with self.assertRaisesRegex(publication.PublicationError, "structurally valid ZIP"):
                self.extract_archive(root, quarantine, receipt_path)
            self.assertFalse((root / "fixtures-extracted").exists())

    def test_extract_source_archive_rejects_directory_entry_with_data(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            directory = zipfile.ZipInfo("cases/")
            directory.create_system = 3
            directory.external_attr = (stat.S_IFDIR | 0o700) << 16
            quarantine, receipt_path = self.create_archive(root, [(directory, b"not-empty")])
            with self.assertRaisesRegex(publication.PublicationError, "must not contain data"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_enforces_entry_depth_and_path_bounds(self) -> None:
        cases = (
            ("MAX_SOURCE_ARCHIVE_ENTRIES", 1, [("one.txt", b"1"), ("two.txt", b"2")], "entry-count"),
            ("MAX_FIXTURE_DEPTH", 1, [("nested/input.txt", b"1")], "depth"),
            ("MAX_FIXTURE_PATH_BYTES", 8, [("long-name.txt", b"1")], "UTF-8 byte"),
        )
        for constant, limit, entries, message in cases:
            with self.subTest(constant=constant), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                quarantine, receipt_path = self.create_archive(root, entries)
                with mock.patch.object(publication, constant, limit):
                    with self.assertRaisesRegex(publication.PublicationError, message):
                        self.extract_archive(root, quarantine, receipt_path)

    def test_extract_source_archive_rejects_hardlinked_quarantine_archive(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            quarantine, receipt_path = self.create_archive(root, [("input.txt", b"fixture")])
            archive_path = quarantine / "artifact.zip"
            hardlink = root / "artifact-hardlink.zip"
            try:
                hardlink.hardlink_to(archive_path)
            except OSError as error:
                self.skipTest(f"Creating a hard link is unavailable: {error}")
            with self.assertRaisesRegex(publication.PublicationError, "must not be hard-linked"):
                self.extract_archive(root, quarantine, receipt_path)

    def test_validate_source_accepts_exact_successful_default_branch_artifact(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            receipt = self.validate_source(Path(temporary))
            value = publication.read_json(receipt, "Source receipt")
            self.assertEqual(int(self.source_artifact_id), value["artifact"]["id"])
            self.assertEqual(self.source_sha, value["workflowRun"]["headSha"])
            self.assertEqual(int(self.source_run_attempt), value["workflowRun"]["attempt"])
            self.assertEqual(self.source_artifact_name, value["artifact"]["name"])
            self.assertEqual(self.source_workflow_digest, value["workflowRun"]["fileSha256"])
            dependencies = value["workflowRun"]["actionDependencies"]
            self.assertEqual(publication.WORKFLOW_ACTION_DEPENDENCY_SCHEMA, dependencies["schema"])
            self.assertEqual(1, len(dependencies["references"]))
            self.assertEqual(
                "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
                dependencies["references"][0]["reference"],
            )

    def test_validate_source_rejects_mutable_action_reference(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            workflow = self.source_workflow.replace(
                b"actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
                b"actions/upload-artifact@v4",
            )
            with self.assertRaisesRegex(publication.PublicationError, "full lowercase 40-character commit SHA"):
                self.validate_source(Path(temporary), workflow=workflow)

    def test_validate_source_rejects_expression_docker_and_noncanonical_action_references(self) -> None:
        pinned = b"actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a"
        cases = (
            (b"${{ matrix.action }}", "full lowercase 40-character commit SHA"),
            (b"docker://alpine:3.22", "Local, reusable, Docker"),
            (b"actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0", "full lowercase 40-character commit SHA"),
            (b"actions/upload-artifact@043FB46D1A93C77AAE656E7C1C64A875D1FC6A0A", "full lowercase 40-character commit SHA"),
        )
        for reference, message in cases:
            with self.subTest(reference=reference), tempfile.TemporaryDirectory() as temporary:
                workflow = self.source_workflow.replace(pinned, reference)
                with self.assertRaisesRegex(publication.PublicationError, message):
                    self.validate_source(Path(temporary), workflow=workflow)

    def test_validate_source_rejects_local_action_reference(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            workflow = self.source_workflow.replace(
                b"actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
                b"./.github/actions/fixture-producer",
            )
            with self.assertRaisesRegex(publication.PublicationError, "Local, reusable, Docker"):
                self.validate_source(Path(temporary), workflow=workflow)

    def test_validate_source_rejects_commit_pinned_remote_reusable_workflow(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            workflow = self.source_workflow.replace(
                b"actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
                b"example/producer/.github/workflows/fixture.yml@" + b"a" * 40,
            )
            with self.assertRaisesRegex(publication.PublicationError, "reusable workflow uses are forbidden"):
                self.validate_source(Path(temporary), workflow=workflow)

    def test_validate_source_rejects_missing_referenced_workflows_evidence(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            run = self.run_metadata()
            del run["referenced_workflows"]
            with self.assertRaisesRegex(publication.PublicationError, "must report no reusable workflows"):
                self.validate_source(Path(temporary), run=run)

    def test_validate_source_rejects_run_reported_reusable_workflow(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            run = self.run_metadata()
            run["referenced_workflows"] = [
                {
                    "path": "example/producer/.github/workflows/fixture.yml@main",
                    "sha": "a" * 40,
                    "ref": "refs/heads/main",
                }
            ]
            with self.assertRaisesRegex(publication.PublicationError, "must report no reusable workflows"):
                self.validate_source(Path(temporary), run=run)

    def test_validate_source_rejects_yaml_anchor_dependency_indirection(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            workflow = self.source_workflow.replace(
                b"      - uses:",
                b"      - &producer\n        uses:",
            )
            with self.assertRaisesRegex(publication.PublicationError, "anchors, aliases, and merge keys"):
                self.validate_source(Path(temporary), workflow=workflow)

    def test_validate_source_rejects_block_scalar_sibling_mutable_action(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            workflow = (
                b"name: fixture-source\n"
                b"on: workflow_dispatch\n"
                b"jobs:\n"
                b"  fixture:\n"
                b"    runs-on: ubuntu-24.04\n"
                b"    steps:\n"
                b"      - name: |\n"
                b"          publish fixtures\n"
                b"        uses: actions/upload-artifact@v4\n"
            )
            with self.assertRaisesRegex(publication.PublicationError, "full lowercase 40-character commit SHA"):
                self.validate_source(Path(temporary), workflow=workflow)

    def test_validate_source_rejects_flow_sequence_action_mapping(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            workflow = (
                b"name: fixture-source\n"
                b"on: workflow_dispatch\n"
                b"jobs:\n"
                b"  fixture:\n"
                b"    runs-on: ubuntu-24.04\n"
                b"    steps: [uses: actions/upload-artifact@v4]\n"
            )
            with self.assertRaisesRegex(publication.PublicationError, "ambiguous or unsupported uses mapping"):
                self.validate_source(Path(temporary), workflow=workflow)

    def test_validate_source_rejects_escaped_quoted_flow_mapping_key(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            workflow = (
                b"name: fixture-source\n"
                b"on: workflow_dispatch\n"
                b"jobs:\n"
                b"  fixture:\n"
                b"    runs-on: ubuntu-24.04\n"
                b'    steps: ["u\\u0073es": actions/upload-artifact@v4]\n'
            )
            with self.assertRaisesRegex(publication.PublicationError, "quoted or explicit YAML mapping keys"):
                self.validate_source(Path(temporary), workflow=workflow)

    def test_validate_source_rejects_extended_yaml_anchor_name(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            workflow = self.source_workflow.replace(
                b"      - uses:",
                b"      - &producer.step\n        uses:",
            )
            with self.assertRaisesRegex(publication.PublicationError, "anchors, aliases, and merge keys"):
                self.validate_source(Path(temporary), workflow=workflow)

    def test_protected_publisher_workflow_satisfies_action_dependency_policy(self) -> None:
        workflow_path = Path(__file__).resolve().parents[3] / publication.WORKFLOW_PATH
        workflow = workflow_path.read_bytes()
        workflow_digest = "sha256:" + hashlib.sha256(workflow).hexdigest()

        policy = publication.scan_source_workflow_action_dependencies(workflow, workflow_digest)

        self.assertEqual(10, len(policy["references"]))
        self.assertNotIn(b"permissions: {}", workflow)
        self.assertRegex(workflow, rb"(?m)^permissions:\n(?:  # .+\n)?  contents: none(?: # .+)?$")
        self.assertEqual(
            [
                "actions/checkout",
                "actions/setup-dotnet",
                "actions/upload-artifact",
                "actions/upload-artifact",
                "actions/checkout",
                "actions/setup-dotnet",
                "actions/download-artifact",
                "actions/download-artifact",
                "actions/attest",
                "actions/upload-artifact",
            ],
            [reference["repository"] for reference in policy["references"]],
        )

    def test_source_receipt_rejects_tampered_action_dependency_digest(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            receipt_path = self.validate_source(Path(temporary))
            receipt = publication.read_json(receipt_path, "Source receipt")
            receipt["workflowRun"]["actionDependencies"]["digest"] = "sha256:" + "f" * 64
            with self.assertRaisesRegex(publication.PublicationError, "action dependency digest is inconsistent"):
                publication.validate_source_receipt(receipt)

    def test_source_receipt_rejects_reordered_or_duplicate_action_dependencies(self) -> None:
        workflow = (
            b"name: fixture-source\n"
            b"on: workflow_dispatch\n"
            b"jobs:\n"
            b"  fixture:\n"
            b"    runs-on: ubuntu-24.04\n"
            b"    steps:\n"
            b"      - uses: actions/checkout@08eba0b27e820071cde6df949e0beb9ba4906955\n"
            b"      - uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a\n"
        )
        workflow_digest = "sha256:" + hashlib.sha256(workflow).hexdigest()
        policy = publication.scan_source_workflow_action_dependencies(workflow, workflow_digest)
        for references in (list(reversed(policy["references"])), [policy["references"][0]] * 2):
            with self.subTest(references=references):
                tampered = dict(policy)
                tampered["references"] = references
                tampered["digest"] = publication.workflow_action_dependency_digest(workflow_digest, references)
                with self.assertRaisesRegex(publication.PublicationError, "strict source-line order"):
                    publication.validate_workflow_action_dependencies(tampered, workflow_digest)

    def test_source_workflow_scanner_accepts_trailing_comment_and_captures_sibling_after_block_scalar(self) -> None:
        workflow = (
            b"name: fixture-source\n"
            b"on: workflow_dispatch\n"
            b"jobs:\n"
            b"  fixture:\n"
            b"    runs-on: ubuntu-24.04\n"
            b"    steps:\n"
            b"      - name: |2-\n"
            b"          publish fixtures\n"
            b"        uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a # immutable\n"
        )
        workflow_digest = "sha256:" + hashlib.sha256(workflow).hexdigest()
        policy = publication.scan_source_workflow_action_dependencies(workflow, workflow_digest)
        self.assertEqual(1, len(policy["references"]))
        self.assertEqual(9, policy["references"][0]["line"])
        self.assertEqual(
            "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
            policy["references"][0]["reference"],
        )

    def test_source_workflow_scanner_ignores_uses_text_inside_run_block(self) -> None:
        workflow = (
            b"name: fixture-source\n"
            b"on: workflow_dispatch\n"
            b"jobs:\n"
            b"  fixture:\n"
            b"    runs-on: ubuntu-24.04\n"
            b"    steps:\n"
            b"      - run: |\n"
            b"          printf '%s\n' 'uses: actions/example@v1'\n"
        )
        workflow_digest = "sha256:" + hashlib.sha256(workflow).hexdigest()
        policy = publication.scan_source_workflow_action_dependencies(workflow, workflow_digest)
        self.assertEqual([], policy["references"])

    def test_validate_source_rejects_artifact_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.artifact_metadata()
            artifact["digest"] = "sha256:" + "f" * 64
            with self.assertRaisesRegex(publication.PublicationError, "digest"):
                self.validate_source(Path(temporary), artifact=artifact)

    def test_validate_source_rejects_failed_run(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            run = self.run_metadata()
            run["conclusion"] = "failure"
            with self.assertRaisesRegex(publication.PublicationError, "completed successfully"):
                self.validate_source(Path(temporary), run=run)

    def test_validate_source_rejects_fork_head_repository(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            run = self.run_metadata()
            run["head_repository"] = {"id": 999, "full_name": "fork/repo"}
            with self.assertRaisesRegex(publication.PublicationError, "fork"):
                self.validate_source(Path(temporary), run=run)


    def test_validate_source_rejects_artifact_name_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.artifact_metadata()
            artifact["name"] = "unreviewed-fixtures"
            with self.assertRaisesRegex(publication.PublicationError, "approved source artifact name"):
                self.validate_source(Path(temporary), artifact=artifact)

    def test_validate_source_rejects_run_attempt_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            run = self.run_metadata()
            run["run_attempt"] = 4
            with self.assertRaisesRegex(publication.PublicationError, "approved source run attempt"):
                self.validate_source(Path(temporary), run=run)

    def test_validate_source_rejects_workflow_file_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            fixture_root = root / "fixtures"
            fixture_root.mkdir()
            (fixture_root / "input.txt").write_text("fixture\n", encoding="utf-8", newline="\n")
            artifact_path = root / "artifact.json"
            run_path = root / "run.json"
            workflow_path = root / "fixture-source.yml"
            self.write_json(artifact_path, self.artifact_metadata())
            self.write_json(run_path, self.run_metadata())
            workflow_path.write_bytes(b"name: tampered\non: workflow_dispatch\njobs: {}\n")
            with self.assertRaisesRegex(publication.PublicationError, "approved workflow digest"):
                publication.validate_source(
                    SimpleNamespace(
                        fixture_root=fixture_root,
                        artifact_metadata=artifact_path,
                        run_metadata=run_path,
                        workflow_file=workflow_path,
                        output=root / "source-artifact.json",
                        server_url="https://github.com",
                        repository=self.repository,
                        repository_id=self.repository_id,
                        source_run_id=self.source_run_id,
                        source_run_attempt=self.source_run_attempt,
                        source_artifact_id=self.source_artifact_id,
                        source_artifact_name=self.source_artifact_name,
                        source_artifact_digest=self.source_digest,
                        source_commit_sha=self.source_sha,
                        default_branch=self.default_branch,
                        source_workflow_path=".github/workflows/fixture-source.yml",
                        source_workflow_sha256=self.source_workflow_digest,
                    )
                )

    def test_validate_source_rejects_noncanonical_artifact_timestamp(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.artifact_metadata()
            artifact["created_at"] = "2026-08-27T00:00:00+00:00"
            with self.assertRaisesRegex(publication.PublicationError, "whole-second UTC RFC 3339"):
                self.validate_source(Path(temporary), artifact=artifact)

    def test_validate_source_rejects_inverted_artifact_retention_window(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.artifact_metadata()
            artifact["expires_at"] = artifact["created_at"]
            with self.assertRaisesRegex(publication.PublicationError, "later than creation"):
                self.validate_source(Path(temporary), artifact=artifact)

    def test_validate_source_rejects_head_repository_name_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            run = self.run_metadata()
            run["head_repository"] = {"id": int(self.repository_id), "full_name": "renamed/repository"}
            with self.assertRaisesRegex(publication.PublicationError, "head repository name"):
                self.validate_source(Path(temporary), run=run)

    def test_validate_source_rejects_artifact_fork_head_repository(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            artifact = self.artifact_metadata()
            workflow_run = artifact["workflow_run"]
            assert isinstance(workflow_run, dict)
            workflow_run["head_repository_id"] = 999
            with self.assertRaisesRegex(publication.PublicationError, "artifact must not originate from a fork"):
                self.validate_source(Path(temporary), artifact=artifact)

    def test_validate_source_rejects_noncanonical_run_url(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            run = self.run_metadata()
            run["html_url"] = "https://github.com/example/coding-agent/actions/runs/999"
            with self.assertRaisesRegex(publication.PublicationError, "canonical repository run URL"):
                self.validate_source(Path(temporary), run=run)

    def test_publisher_manifest_rejects_tampered_bundle(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            bundle, manifest, manifest_sha = self.create_publisher_bundle(Path(temporary))
            (bundle / "CodingAgent.Evaluation.dll").write_bytes(b"tampered")
            with self.assertRaisesRegex(publication.PublicationError, "digest mismatch"):
                publication.verify_publisher_bundle(
                    SimpleNamespace(
                        bundle_root=bundle,
                        manifest=manifest,
                        expected_manifest_sha256=manifest_sha,
                    )
                )

    def test_prepare_binds_registry_source_publisher_and_attempt(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, predicate = self.prepare_publication(Path(temporary))
            self.assertEqual(self.source_digest, predicate["sourceArtifact"]["artifact"]["digest"])
            self.assertEqual(self.publisher_digest, predicate["publisherBundle"]["digest"])
            self.assertIn(self.publication_sha, predicate["registry"]["path"])
            self.assertEqual(
                predicate["registry"]["artifactSha256"][7:],
                publication.manifest_records(root)[0][1],
            )

    def test_prepare_binds_attested_extraction_receipt_to_exact_source_receipt(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, predicate = self.prepare_publication(Path(temporary))
            extraction = predicate["sourceExtraction"]
            self.assertEqual(publication.EXTRACTION_FILE, extraction["receipt"])
            self.assertEqual(
                predicate["sourceArtifact"]["receiptSha256"],
                extraction["sourceReceiptSha256"],
            )
            self.assertTrue(extraction["extraction"]["fdRelative"])
            self.assertTrue(extraction["extraction"]["fdRelativeWasRequired"])
            self.assertTrue(extraction["checks"]["terminalInventoryWasRehashed"])
            self.assertEqual(predicate["registry"]["fixtureDigest"], extraction["extraction"]["fixtureDigest"])
            self.assertTrue(predicate["localChecks"]["extractionFileSetCommitmentMatchedRegistry"])
            self.assertTrue((root / publication.EXTRACTION_FILE).is_file())

    def test_prepare_rejects_extraction_source_receipt_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            _, args = self.unprepared_publication(Path(temporary))
            extraction = publication.read_json(args.extraction_receipt, "Source extraction receipt")
            extraction["sourceReceiptSha256"] = "sha256:" + "f" * 64
            args.extraction_receipt.unlink()
            self.write_json(args.extraction_receipt, extraction)
            with self.assertRaisesRegex(publication.PublicationError, "exact source artifact receipt"):
                publication.prepare(args)

    def test_prepare_rejects_extraction_artifact_binding_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            _, args = self.unprepared_publication(Path(temporary))
            extraction = publication.read_json(args.extraction_receipt, "Source extraction receipt")
            extraction["artifact"]["id"] += 1
            args.extraction_receipt.unlink()
            self.write_json(args.extraction_receipt, extraction)
            with self.assertRaisesRegex(publication.PublicationError, "artifact evidence"):
                publication.prepare(args)

    def test_prepare_rejects_extraction_without_required_fd_relative_evidence(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            _, args = self.unprepared_publication(Path(temporary))
            extraction = publication.read_json(args.extraction_receipt, "Source extraction receipt")
            extraction["extraction"]["fdRelative"] = False
            extraction["extraction"]["fdRelativeWasRequired"] = False
            args.extraction_receipt.unlink()
            self.write_json(args.extraction_receipt, extraction)
            with self.assertRaisesRegex(publication.PublicationError, "required fd-relative"):
                publication.prepare(args)

    def test_prepare_rejects_extraction_registry_inventory_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            _, args = self.unprepared_publication(Path(temporary))
            extraction = publication.read_json(args.extraction_receipt, "Source extraction receipt")
            extraction["extraction"]["totalBytes"] += 1
            args.extraction_receipt.unlink()
            self.write_json(args.extraction_receipt, extraction)
            with self.assertRaisesRegex(publication.PublicationError, "inventory does not match"):
                publication.prepare(args)

    def test_prepare_rejects_same_size_extraction_content_substitution(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            publication_root, args = self.unprepared_publication(Path(temporary))
            registry_path, _ = publication.registry_subject(publication_root)
            registry = publication.read_json(registry_path, "Published fixture registry")
            replacement = b"changed\n"
            self.assertEqual(registry["fixtures"][0]["length"], len(replacement))
            registry["fixtures"][0]["sha256"] = "sha256:" + hashlib.sha256(replacement).hexdigest()
            registry["fixtureDigest"] = publication.fixture_set_digest(registry["fixtures"])
            registry_path.unlink()
            self.write_json(registry_path, registry)
            with self.assertRaisesRegex(publication.PublicationError, "file-set commitment"):
                publication.prepare(args)

    def test_prepare_rejects_source_repository_context_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            receipt = self.validate_source(root)
            source = publication.read_json(receipt, "Source receipt")
            source["repository"] = "other/coding-agent"
            source["workflowRun"]["htmlUrl"] = "https://github.com/other/coding-agent/actions/runs/101"
            receipt.unlink()
            self.write_json(receipt, source)
            extraction_receipt = self.write_production_extraction_receipt(root, receipt)
            _, manifest, manifest_sha = self.create_publisher_bundle(root)
            publication_root = root / "publication"
            registry_root = publication_root / publication.REGISTRY_DIRECTORY
            registry_root.mkdir(parents=True)
            registry_name = (
                f"evaluation-fixture-registry-{self.publication_sha}-{self.run_id}-{self.run_attempt}.json"
            )
            self.write_json(registry_root / registry_name, self.registry_payload())
            with self.assertRaisesRegex(publication.PublicationError, "repository context"):
                publication.prepare(
                    SimpleNamespace(
                        publication_root=publication_root,
                        source_receipt=receipt,
                        extraction_receipt=extraction_receipt,
                        publisher_manifest=manifest,
                        server_url="https://github.com",
                        repository=self.repository,
                        repository_id=self.repository_id,
                        commit_sha=self.publication_sha,
                        ref=f"refs/heads/{self.default_branch}",
                        default_branch=self.default_branch,
                        run_id=self.run_id,
                        run_attempt=self.run_attempt,
                        workflow_ref=(
                            f"{self.repository}/{publication.WORKFLOW_PATH}@refs/heads/{self.default_branch}"
                        ),
                        workflow_sha=self.publication_sha,
                        environment=publication.ENVIRONMENT,
                        runner_environment="github-hosted",
                        runner_os="Linux",
                        runner_arch="X64",
                        publisher_artifact_id=self.publisher_artifact_id,
                        publisher_artifact_digest=self.publisher_digest,
                        publisher_manifest_sha256=manifest_sha,
                    )
                )

    def test_prepare_rejects_non_attempt_bound_registry_name(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            receipt = self.validate_source(root)
            extraction_receipt = self.write_production_extraction_receipt(root, receipt)
            _, manifest, manifest_sha = self.create_publisher_bundle(root)
            publication_root = root / "publication"
            registry_root = publication_root / publication.REGISTRY_DIRECTORY
            registry_root.mkdir(parents=True)
            self.write_json(registry_root / "registry.json", self.registry_payload())
            with self.assertRaisesRegex(publication.PublicationError, "commit, run, and attempt"):
                publication.prepare(
                    SimpleNamespace(
                        publication_root=publication_root,
                        source_receipt=receipt,
                        extraction_receipt=extraction_receipt,
                        publisher_manifest=manifest,
                        server_url="https://github.com",
                        repository=self.repository,
                        repository_id=self.repository_id,
                        commit_sha=self.publication_sha,
                        ref="refs/heads/main",
                        default_branch="main",
                        run_id=self.run_id,
                        run_attempt=self.run_attempt,
                        workflow_ref=f"{self.repository}/{publication.WORKFLOW_PATH}@refs/heads/main",
                        workflow_sha=self.publication_sha,
                        environment=publication.ENVIRONMENT,
                        runner_environment="github-hosted",
                        runner_os="Linux",
                        runner_arch="X64",
                        publisher_artifact_id=self.publisher_artifact_id,
                        publisher_artifact_digest=self.publisher_digest,
                        publisher_manifest_sha256=manifest_sha,
                    )
                )

    def test_prepare_rejects_inconsistent_fixture_commitment(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            receipt = self.validate_source(root)
            extraction_receipt = self.write_production_extraction_receipt(root, receipt)
            _, manifest, manifest_sha = self.create_publisher_bundle(root)
            publication_root = root / "publication"
            registry_root = publication_root / publication.REGISTRY_DIRECTORY
            registry_root.mkdir(parents=True)
            registry = self.registry_payload()
            registry["fixtureDigest"] = "sha256:" + "0" * 64
            self.write_json(
                registry_root / f"evaluation-fixture-registry-{self.publication_sha}-{self.run_id}-{self.run_attempt}.json",
                registry,
            )
            args = SimpleNamespace(
                publication_root=publication_root,
                source_receipt=receipt,
                extraction_receipt=extraction_receipt,
                publisher_manifest=manifest,
                server_url="https://github.com",
                repository=self.repository,
                repository_id=self.repository_id,
                commit_sha=self.publication_sha,
                ref="refs/heads/main",
                default_branch="main",
                run_id=self.run_id,
                run_attempt=self.run_attempt,
                workflow_ref=f"{self.repository}/{publication.WORKFLOW_PATH}@refs/heads/main",
                workflow_sha=self.publication_sha,
                environment=publication.ENVIRONMENT,
                runner_environment="github-hosted",
                runner_os="Linux",
                runner_arch="X64",
                publisher_artifact_id=self.publisher_artifact_id,
                publisher_artifact_digest=self.publisher_digest,
                publisher_manifest_sha256=manifest_sha,
            )
            with self.assertRaisesRegex(publication.PublicationError, "commitment"):
                publication.prepare(args)

    def test_finalize_and_verify_exact_publication(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = self.finalize_publication(Path(temporary))
            metadata = publication.verify(
                SimpleNamespace(
                    publication_root=root,
                    expected_repository=self.repository,
                    expected_commit_sha=self.publication_sha,
                    expected_workflow_sha=self.publication_sha,
                    expected_source_run_id=self.source_run_id,
                    expected_source_run_attempt=self.source_run_attempt,
                    expected_source_artifact_id=self.source_artifact_id,
                    expected_source_artifact_name=self.source_artifact_name,
                    expected_source_artifact_digest=self.source_digest,
                    expected_source_commit_sha=self.source_sha,
                    expected_source_workflow_path=".github/workflows/fixture-source.yml",
                    expected_source_workflow_sha256=self.source_workflow_digest,
                    expected_publisher_artifact_id=self.publisher_artifact_id,
                    expected_publisher_artifact_digest=self.publisher_digest,
                )
            )
            self.assertTrue(metadata["localChecks"]["fixtureBytesExcludedFromPublication"])
            self.assertEqual(
                {publication.REGISTRY_DIRECTORY},
                {entry.name for entry in root.iterdir() if entry.is_dir()},
            )

    def test_finalize_rejects_bundle_subject_drift(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root, predicate = self.prepare_publication(Path(temporary))
            records = publication.manifest_records(root)
            bad_records = [(records[0][0], "0" * 64)]
            bundle_path = Path(temporary) / "bad-bundle.json"
            self.write_json(bundle_path, self.bundle(predicate, bad_records))
            with self.assertRaisesRegex(publication.PublicationError, "subject"):
                publication.finalize(
                    SimpleNamespace(
                        publication_root=root,
                        bundle=bundle_path,
                        attestation_id="attestation_1",
                        attestation_url="https://github.com/example/coding-agent/attestations/attestation_1",
                    )
                )

    def test_verify_rejects_unexpected_fixture_bytes_in_publication(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = self.finalize_publication(Path(temporary))
            fixtures = root / "fixtures"
            fixtures.mkdir()
            (fixtures / "leak.txt").write_text("fixture bytes\n", encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(publication.PublicationError, "unexpected or missing"):
                publication.verify(
                    SimpleNamespace(
                        publication_root=root,
                        expected_repository=None,
                        expected_commit_sha=None,
                        expected_workflow_sha=None,
                        expected_source_run_id=None,
                        expected_source_run_attempt=None,
                        expected_source_artifact_id=None,
                        expected_source_artifact_name=None,
                        expected_source_artifact_digest=None,
                        expected_source_commit_sha=None,
                        expected_source_workflow_path=None,
                        expected_source_workflow_sha256=None,
                        expected_publisher_artifact_id=None,
                        expected_publisher_artifact_digest=None,
                    )
                )

    def test_verify_rejects_tampered_attested_extraction_receipt(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = self.finalize_publication(Path(temporary))
            extraction_path = root / publication.EXTRACTION_FILE
            extraction = publication.read_json(extraction_path, "Source extraction receipt")
            extraction["extraction"]["totalBytes"] += 1
            extraction_path.unlink()
            self.write_json(extraction_path, extraction)
            with self.assertRaisesRegex(publication.PublicationError, "inventory does not match"):
                publication.verify(
                    SimpleNamespace(
                        publication_root=root,
                        expected_repository=None,
                        expected_commit_sha=None,
                        expected_workflow_sha=None,
                        expected_source_run_id=None,
                        expected_source_run_attempt=None,
                        expected_source_artifact_id=None,
                        expected_source_artifact_name=None,
                        expected_source_artifact_digest=None,
                        expected_source_commit_sha=None,
                        expected_source_workflow_path=None,
                        expected_source_workflow_sha256=None,
                        expected_publisher_artifact_id=None,
                        expected_publisher_artifact_digest=None,
                    )
                )

    def test_verify_rejects_expected_source_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = self.finalize_publication(Path(temporary))
            with self.assertRaisesRegex(publication.PublicationError, "source artifact digest"):
                publication.verify(
                    SimpleNamespace(
                        publication_root=root,
                        expected_repository=self.repository,
                        expected_commit_sha=self.publication_sha,
                        expected_workflow_sha=self.publication_sha,
                        expected_source_run_id=self.source_run_id,
                        expected_source_run_attempt=self.source_run_attempt,
                        expected_source_artifact_id=self.source_artifact_id,
                        expected_source_artifact_name=self.source_artifact_name,
                        expected_source_artifact_digest="sha256:" + "f" * 64,
                        expected_source_commit_sha=self.source_sha,
                        expected_source_workflow_path=".github/workflows/fixture-source.yml",
                        expected_source_workflow_sha256=self.source_workflow_digest,
                        expected_publisher_artifact_id=self.publisher_artifact_id,
                        expected_publisher_artifact_digest=self.publisher_digest,
                    )
                )

    def test_verify_rejects_expected_source_workflow_digest_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = self.finalize_publication(Path(temporary))
            with self.assertRaisesRegex(publication.PublicationError, "source workflow digest"):
                publication.verify(
                    SimpleNamespace(
                        publication_root=root,
                        expected_repository=self.repository,
                        expected_commit_sha=self.publication_sha,
                        expected_workflow_sha=self.publication_sha,
                        expected_source_run_id=self.source_run_id,
                        expected_source_run_attempt=self.source_run_attempt,
                        expected_source_artifact_id=self.source_artifact_id,
                        expected_source_artifact_name=self.source_artifact_name,
                        expected_source_artifact_digest=self.source_digest,
                        expected_source_commit_sha=self.source_sha,
                        expected_source_workflow_path=".github/workflows/fixture-source.yml",
                        expected_source_workflow_sha256="sha256:" + "f" * 64,
                        expected_publisher_artifact_id=self.publisher_artifact_id,
                        expected_publisher_artifact_digest=self.publisher_digest,
                    )
                )

    def test_duplicate_json_members_are_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "duplicate.json"
            path.write_text('{"id": 1, "id": 2}\n', encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(publication.PublicationError, "duplicate JSON member"):
                publication.read_json(path, "Duplicate JSON")


if __name__ == "__main__":
    unittest.main()
