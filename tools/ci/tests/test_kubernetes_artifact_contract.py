from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
MODULE_PATH = REPOSITORY_ROOT / "tools/ci/kubernetes_artifact_contract.py"
SPEC = importlib.util.spec_from_file_location("kubernetes_artifact_contract", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
artifact_contract = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = artifact_contract
SPEC.loader.exec_module(artifact_contract)


class KubernetesArtifactContractTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.repository_root = Path(self.temporary.name) / "repository"
        self.repository_root.mkdir()
        self.attempt_id = "12345-2-quality-gate"

    def tearDown(self) -> None:
        self.temporary.cleanup()

    @property
    def artifact_directory(self) -> Path:
        return self.repository_root / artifact_contract.ARTIFACT_DIRECTORY

    def prepare(self, attempt_id: str | None = None) -> str:
        return artifact_contract.prepare(self.repository_root, attempt_id or self.attempt_id)

    def write_valid_artifacts(self) -> None:
        for name, spec in artifact_contract.ARTIFACT_SPECS.items():
            path = self.artifact_directory / name
            if spec.json_document:
                path.write_bytes((json.dumps({"artifact": name}, separators=(",", ":")) + "\n").encode())
            else:
                path.write_bytes(f"artifact={name}\n".encode())

    def complete(self) -> dict[str, object]:
        self.write_valid_artifacts()
        return artifact_contract.complete(self.repository_root, self.attempt_id)

    def test_prepare_replaces_reviewed_stale_evidence_with_running_status(self) -> None:
        self.prepare("old-attempt")
        self.write_valid_artifacts()
        self.artifact_directory.joinpath(".gate-status." + "a" * 32 + ".tmp").write_text(
            "stale\n", encoding="utf-8", newline="\n"
        )

        observed = self.prepare()

        self.assertEqual(self.attempt_id, observed)
        self.assertEqual({artifact_contract.STATUS_FILE_NAME}, {path.name for path in self.artifact_directory.iterdir()})
        self.assertEqual(artifact_contract.running_status(self.attempt_id), artifact_contract.read_status(self.artifact_directory))

    def test_prepare_generates_a_valid_attempt_id_when_not_supplied(self) -> None:
        observed = artifact_contract.prepare(self.repository_root)
        self.assertRegex(observed, artifact_contract.ATTEMPT_ID_PATTERN)
        self.assertEqual(observed, artifact_contract.read_status(self.artifact_directory)["attemptId"])

    def test_prepare_rejects_invalid_attempt_id(self) -> None:
        with self.assertRaisesRegex(artifact_contract.ContractError, "attempt ID"):
            artifact_contract.prepare(self.repository_root, "contains spaces")

    def test_prepare_rejects_unknown_stale_entry(self) -> None:
        self.prepare("old-attempt")
        (self.artifact_directory / "unreviewed.txt").write_text("unsafe\n", encoding="utf-8")

        with self.assertRaisesRegex(artifact_contract.ContractError, "unreviewed stale entry"):
            self.prepare()

    def test_prepare_rejects_symlinked_artifact_parent_when_supported(self) -> None:
        external = Path(self.temporary.name) / "external-artifacts"
        external.mkdir()
        artifacts = self.repository_root / "artifacts"
        try:
            artifacts.symlink_to(external, target_is_directory=True)
        except OSError as error:
            self.skipTest(f"Creating directory symlinks is unavailable: {error}")

        with self.assertRaisesRegex(artifact_contract.ContractError, "symlink or reparse point"):
            self.prepare()

    def test_prepare_rejects_symlinked_gate_directory_when_supported(self) -> None:
        artifacts = self.repository_root / "artifacts"
        artifacts.mkdir()
        external = Path(self.temporary.name) / "external-kubernetes"
        external.mkdir()
        try:
            (artifacts / "kubernetes").symlink_to(external, target_is_directory=True)
        except OSError as error:
            self.skipTest(f"Creating directory symlinks is unavailable: {error}")

        with self.assertRaisesRegex(artifact_contract.ContractError, "symlink or reparse point"):
            self.prepare()

    def test_complete_commits_exact_hash_bound_passed_evidence(self) -> None:
        self.prepare()
        status = self.complete()

        self.assertEqual("passed", status["state"])
        self.assertEqual(sorted(artifact_contract.ARTIFACT_SPECS), [record["path"] for record in status["files"]])
        for record in status["files"]:
            payload = (self.artifact_directory / record["path"]).read_bytes()
            self.assertEqual(len(payload), record["length"])
            self.assertEqual(hashlib.sha256(payload).hexdigest(), record["sha256"])
        self.assertEqual(status, artifact_contract.verify(self.repository_root, self.attempt_id))

    def test_passed_status_is_deterministic_for_identical_attempt_and_files(self) -> None:
        first_root = self.repository_root
        self.prepare()
        self.complete()
        first = (self.artifact_directory / artifact_contract.STATUS_FILE_NAME).read_bytes()

        second_root = Path(self.temporary.name) / "repository-two"
        second_root.mkdir()
        original_root = self.repository_root
        try:
            self.repository_root = second_root
            self.prepare()
            self.complete()
            second = (self.artifact_directory / artifact_contract.STATUS_FILE_NAME).read_bytes()
        finally:
            self.repository_root = original_root

        self.assertEqual(first, second)
        self.assertTrue(first.endswith(b"\n"))
        self.assertNotIn(b"\r", first)
        self.assertFalse(first.startswith(b"\xef\xbb\xbf"))
        self.assertEqual(first_root, original_root)

    def test_complete_rejects_missing_extra_and_malformed_artifacts(self) -> None:
        cases = ("missing", "extra", "malformed-json", "crlf")
        for case in cases:
            with self.subTest(case=case):
                root = Path(self.temporary.name) / f"repository-{case}"
                root.mkdir()
                artifact_contract.prepare(root, self.attempt_id)
                directory = root / artifact_contract.ARTIFACT_DIRECTORY
                for name, spec in artifact_contract.ARTIFACT_SPECS.items():
                    payload = b'{"ok":true}\n' if spec.json_document else b"ok\n"
                    (directory / name).write_bytes(payload)
                if case == "missing":
                    (directory / "rendered-base.yaml").unlink()
                    message = "exact reviewed file set"
                elif case == "extra":
                    (directory / "extra.txt").write_text("extra\n", encoding="utf-8")
                    message = "exact reviewed file set"
                elif case == "malformed-json":
                    (directory / "kubeconform.json").write_bytes(b"{not-json}\n")
                    message = "strict JSON"
                else:
                    (directory / "rendered-base.yaml").write_bytes(b"kind: Test\r\n")
                    message = "LF-only"
                with self.assertRaisesRegex(artifact_contract.ContractError, message):
                    artifact_contract.complete(root, self.attempt_id)

    def test_complete_rejects_symlinked_artifact_when_supported(self) -> None:
        self.prepare()
        self.write_valid_artifacts()
        path = self.artifact_directory / "rendered-base.yaml"
        external = Path(self.temporary.name) / "external.yaml"
        external.write_text("kind: External\n", encoding="utf-8")
        path.unlink()
        try:
            path.symlink_to(external)
        except OSError as error:
            self.skipTest(f"Creating file symlinks is unavailable: {error}")

        with self.assertRaisesRegex(artifact_contract.ContractError, "symlink or reparse point"):
            artifact_contract.complete(self.repository_root, self.attempt_id)

    def test_complete_rejects_hardlinked_artifact(self) -> None:
        self.prepare()
        self.write_valid_artifacts()
        path = self.artifact_directory / "rendered-base.yaml"
        external = Path(self.temporary.name) / "external-hardlink.yaml"
        try:
            os.link(path, external)
        except OSError as error:
            self.skipTest(f"Creating hard links is unavailable: {error}")

        with self.assertRaisesRegex(artifact_contract.ContractError, "exactly one hard link"):
            artifact_contract.complete(self.repository_root, self.attempt_id)

    def test_verify_rejects_attempt_mismatch_content_drift_and_unbound_entry(self) -> None:
        self.prepare()
        self.complete()
        with self.assertRaisesRegex(artifact_contract.ContractError, "different attempt"):
            artifact_contract.verify(self.repository_root, "different-attempt")

        path = self.artifact_directory / "rendered-base.yaml"
        path.write_text("drifted\n", encoding="utf-8", newline="\n")
        with self.assertRaisesRegex(artifact_contract.ContractError, "does not match"):
            artifact_contract.verify(self.repository_root, self.attempt_id)

        self.prepare()
        self.complete()
        (self.artifact_directory / "unknown.txt").write_text("unknown\n", encoding="utf-8")
        with self.assertRaisesRegex(artifact_contract.ContractError, "unreviewed entry"):
            artifact_contract.verify(self.repository_root, self.attempt_id)

    def test_verify_rejects_duplicate_nonfinite_bom_crlf_nul_and_invalid_utf8_status(self) -> None:
        mutations = (
            (b'{"state":"running","state":"passed"}\n', "duplicate property"),
            (b'{"value":NaN}\n', "non-finite"),
            (b"\xef\xbb\xbf{}\n", "without BOM"),
            (b"{}\r\n", "LF-only"),
            (b"{}\x00\n", "NUL byte"),
            (b"{\xff}\n", "strict UTF-8"),
        )
        for index, (payload, message) in enumerate(mutations):
            with self.subTest(message=message):
                root = Path(self.temporary.name) / f"status-{index}"
                root.mkdir()
                artifact_contract.prepare(root, self.attempt_id)
                status = root / artifact_contract.ARTIFACT_DIRECTORY / artifact_contract.STATUS_FILE_NAME
                status.write_bytes(payload)
                with self.assertRaisesRegex(artifact_contract.ContractError, message):
                    artifact_contract.verify(root, self.attempt_id, frozenset({"running"}))

    def test_failure_state_binds_valid_partial_files_and_removes_malformed_partial(self) -> None:
        self.prepare()
        (self.artifact_directory / "rendered-base.yaml").write_text("kind: Test\n", encoding="utf-8", newline="\n")
        (self.artifact_directory / "kubeconform.json").write_text("{truncated", encoding="utf-8", newline="\n")

        status = artifact_contract.mark_failed(
            self.repository_root,
            self.attempt_id,
            17,
            "gate-failed",
        )

        self.assertEqual("failed", status["state"])
        self.assertEqual({"exitCode": 17, "reason": "gate-failed"}, status["failure"])
        self.assertEqual(["rendered-base.yaml"], [record["path"] for record in status["files"]])
        self.assertFalse((self.artifact_directory / "kubeconform.json").exists())
        self.assertEqual(status, artifact_contract.mark_failed(self.repository_root, self.attempt_id, 99, "other-failure"))

    def test_failure_transition_rejects_symlink_and_hardlink_partial_files(self) -> None:
        for case in ("symlink", "hardlink"):
            with self.subTest(case=case):
                root = Path(self.temporary.name) / f"partial-{case}"
                root.mkdir()
                artifact_contract.prepare(root, self.attempt_id)
                directory = root / artifact_contract.ARTIFACT_DIRECTORY
                path = directory / "rendered-base.yaml"
                external = Path(self.temporary.name) / f"external-{case}.yaml"
                external.write_text("kind: Test\n", encoding="utf-8")
                try:
                    if case == "symlink":
                        path.symlink_to(external)
                        message = "symlink or reparse point"
                    else:
                        os.link(external, path)
                        message = "exactly one hard link"
                except OSError as error:
                    self.skipTest(f"Creating {case} is unavailable: {error}")
                with self.assertRaisesRegex(artifact_contract.ContractError, message):
                    artifact_contract.mark_failed(root, self.attempt_id, 1, "gate-failed")

    def test_finalize_turns_interrupted_running_attempt_into_failed_evidence(self) -> None:
        self.prepare()
        (self.artifact_directory / "rendered-base.yaml").write_text("kind: Partial\n", encoding="utf-8", newline="\n")

        status = artifact_contract.finalize(self.repository_root, self.attempt_id)

        self.assertEqual("failed", status["state"])
        self.assertEqual("workflow-finalization", status["failure"]["reason"])
        self.assertEqual(status, artifact_contract.finalize(self.repository_root, self.attempt_id))

    def test_passed_attempt_cannot_be_downgraded(self) -> None:
        self.prepare()
        self.complete()
        with self.assertRaisesRegex(artifact_contract.ContractError, "cannot be downgraded"):
            artifact_contract.mark_failed(self.repository_root, self.attempt_id, 1, "gate-failed")

    def test_running_or_stale_attempt_is_not_uploadable(self) -> None:
        self.prepare("old-attempt")
        with self.assertRaisesRegex(artifact_contract.ContractError, "different attempt"):
            artifact_contract.finalize(self.repository_root, self.attempt_id)
        with self.assertRaisesRegex(artifact_contract.ContractError, "not one of the allowed states"):
            artifact_contract.verify(self.repository_root, "old-attempt")

    def test_verify_rejects_incomplete_atomic_status_temporary_file(self) -> None:
        self.prepare()
        temporary = self.artifact_directory / (".gate-status." + "f" * 32 + ".tmp")
        temporary.write_text("partial\n", encoding="utf-8", newline="\n")

        with self.assertRaisesRegex(artifact_contract.ContractError, "incomplete status publication"):
            artifact_contract.verify(
                self.repository_root,
                self.attempt_id,
                frozenset({"running"}),
            )



class ClassifiedKubernetesArtifactContractTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name) / "repository"
        self.external = Path(self.temporary.name) / "classified-attempt"
        self.root.mkdir()
        self.external.mkdir()
        self.attempt = "round401-classified-test"

    def tearDown(self) -> None:
        self.temporary.cleanup()

    def prepare(self) -> str:
        return artifact_contract.prepare(self.root, self.attempt, artifact_root=self.external)

    def fill(self) -> None:
        for name, spec in artifact_contract.ARTIFACT_SPECS.items():
            (self.external / "kubernetes" / name).write_text(
                "{}\n" if spec.json_document else "manifest-test\n", encoding="utf-8", newline="\n")

    def test_external_lifecycle_binds_exact_files_without_repository_outputs(self) -> None:
        self.assertEqual(self.attempt, self.prepare())
        self.fill()
        status = artifact_contract.complete(self.root, self.attempt, artifact_root=self.external)
        self.assertEqual("passed", status["state"])
        self.assertEqual(set(artifact_contract.ARTIFACT_SPECS), {r["path"] for r in status["files"]})
        self.assertEqual(status, artifact_contract.finalize(self.root, self.attempt, artifact_root=self.external))
        self.assertFalse((self.root / "artifacts").exists())

    def test_external_prepare_never_deletes_or_reuses_existing_attempt(self) -> None:
        self.prepare()
        self.fill()
        before = {p.name: p.read_bytes() for p in (self.external / "kubernetes").iterdir()}
        with self.assertRaisesRegex(artifact_contract.ContractError, "already exists"):
            artifact_contract.prepare(self.root, "different-attempt", artifact_root=self.external)
        self.assertEqual(before, {p.name: p.read_bytes() for p in (self.external / "kubernetes").iterdir()})

    def test_external_prepare_preserves_unreviewed_existing_directory(self) -> None:
        directory = self.external / "kubernetes"
        directory.mkdir()
        (directory / "user-file.txt").write_text("do not touch", encoding="utf-8")
        with self.assertRaisesRegex(artifact_contract.ContractError, "already exists"):
            self.prepare()
        self.assertEqual("do not touch", (directory / "user-file.txt").read_text(encoding="utf-8"))

    def test_external_root_must_be_absolute_disjoint_existing_and_nontraversing(self) -> None:
        invalid = [Path("relative"), Path(""), self.root, self.root / "inside",
                   self.root.parent, self.external / "missing", self.external / ".." / "classified-attempt"]
        for root in invalid:
            with self.subTest(root=root), self.assertRaises(artifact_contract.ContractError):
                artifact_contract.prepare(self.root, self.attempt, artifact_root=root)
        self.assertFalse((self.root / "artifacts").exists())
        self.assertFalse((self.external / "kubernetes").exists())

    def test_external_root_requires_explicit_valid_attempt(self) -> None:
        for attempt in [None, "", "bad attempt", "a" * 129]:
            with self.subTest(attempt=attempt), self.assertRaises(artifact_contract.ContractError):
                artifact_contract.prepare(self.root, attempt, artifact_root=self.external)
        self.assertFalse((self.external / "kubernetes").exists())

    def test_external_ancestor_reparse_metadata_is_rejected_before_writes(self) -> None:
        from unittest.mock import patch
        original = artifact_contract.metadata_has_reparse_point
        with patch.object(artifact_contract, "metadata_has_reparse_point",
                          side_effect=lambda path, metadata: path == self.external.parent or original(path, metadata)):
            with self.assertRaisesRegex(artifact_contract.ContractError, "reparse"):
                self.prepare()
        self.assertFalse((self.external / "kubernetes").exists())

    def test_external_wrong_attempt_cannot_complete_or_verify(self) -> None:
        self.prepare()
        self.fill()
        with self.assertRaises(artifact_contract.ContractError):
            artifact_contract.complete(self.root, "wrong-attempt", artifact_root=self.external)
        artifact_contract.complete(self.root, self.attempt, artifact_root=self.external)
        with self.assertRaises(artifact_contract.ContractError):
            artifact_contract.verify(self.root, "wrong-attempt", artifact_root=self.external)

    def test_external_missing_file_cannot_complete(self) -> None:
        self.prepare()
        self.fill()
        (self.external / "kubernetes" / "rendered-base.yaml").unlink()
        with self.assertRaisesRegex(artifact_contract.ContractError, "exact reviewed"):
            artifact_contract.complete(self.root, self.attempt, artifact_root=self.external)

    def test_external_modified_file_cannot_verify(self) -> None:
        self.prepare()
        self.fill()
        artifact_contract.complete(self.root, self.attempt, artifact_root=self.external)
        (self.external / "kubernetes" / "rendered-base.yaml").write_text("tampered\n", encoding="utf-8", newline="\n")
        with self.assertRaisesRegex(artifact_contract.ContractError, "length and SHA-256"):
            artifact_contract.verify(self.root, self.attempt, artifact_root=self.external)

    def test_external_unknown_file_cannot_verify(self) -> None:
        self.prepare()
        self.fill()
        artifact_contract.complete(self.root, self.attempt, artifact_root=self.external)
        (self.external / "kubernetes" / "unknown.txt").write_text("unknown", encoding="utf-8")
        with self.assertRaisesRegex(artifact_contract.ContractError, "unreviewed"):
            artifact_contract.verify(self.root, self.attempt, artifact_root=self.external)

    def test_external_failure_finalize_remains_failed_not_passed(self) -> None:
        self.prepare()
        self.fill()
        status = artifact_contract.finalize(self.root, self.attempt, artifact_root=self.external)
        self.assertEqual("failed", status["state"])
        with self.assertRaises(artifact_contract.ContractError):
            artifact_contract.verify(self.root, self.attempt, frozenset({"passed"}), artifact_root=self.external)
        self.assertFalse((self.root / "artifacts").exists())

    def test_external_mark_failed_does_not_touch_repository_evidence(self) -> None:
        artifact_contract.prepare(self.root, "repository-attempt")
        default_status = self.root / artifact_contract.ARTIFACT_DIRECTORY / "gate-status.json"
        before = default_status.read_bytes()
        self.prepare()
        status = artifact_contract.mark_failed(self.root, self.attempt, 7, "gate-failed", artifact_root=self.external)
        self.assertEqual(7, status["failure"]["exitCode"])
        self.assertEqual(before, default_status.read_bytes())

    def test_cli_environment_routes_prepare_and_verify_to_same_external_root(self) -> None:
        from unittest.mock import patch
        from contextlib import redirect_stdout, redirect_stderr
        from io import StringIO
        args = ["--repository-root", str(self.root), "--attempt-id", self.attempt]
        with patch.dict(os.environ, {"CODING_AGENT_KUBERNETES_ARTIFACT_ROOT": str(self.external)}), redirect_stdout(StringIO()), redirect_stderr(StringIO()):
            self.assertEqual(0, artifact_contract.main(["prepare", *args]))
            self.fill()
            self.assertEqual(0, artifact_contract.main(["complete", *args]))
            self.assertEqual(0, artifact_contract.main(["verify", *args, "--allow-state", "passed"]))
        self.assertFalse((self.root / "artifacts").exists())

    def test_cli_empty_override_does_not_fall_back_to_repository(self) -> None:
        from unittest.mock import patch
        from contextlib import redirect_stderr
        from io import StringIO
        with patch.dict(os.environ, {"CODING_AGENT_KUBERNETES_ARTIFACT_ROOT": ""}), redirect_stderr(StringIO()):
            self.assertEqual(1, artifact_contract.main(["prepare", "--repository-root", str(self.root), "--attempt-id", self.attempt]))
        self.assertFalse((self.root / "artifacts").exists())

    def test_cli_explicit_root_is_honored_by_every_terminal_command(self) -> None:
        from contextlib import redirect_stdout, redirect_stderr
        from io import StringIO
        args = ["--repository-root", str(self.root), "--attempt-id", self.attempt, "--artifact-root", str(self.external)]
        with redirect_stdout(StringIO()), redirect_stderr(StringIO()):
            self.assertEqual(0, artifact_contract.main(["prepare", *args]))
            self.assertEqual(0, artifact_contract.main(["fail", *args, "--exit-code", "2"]))
            self.assertEqual(0, artifact_contract.main(["finalize", *args]))
            self.assertEqual(0, artifact_contract.main(["verify", *args, "--allow-state", "failed"]))
            self.assertEqual(1, artifact_contract.main(["verify", *args, "--allow-state", "passed"]))


if __name__ == "__main__":
    unittest.main()
