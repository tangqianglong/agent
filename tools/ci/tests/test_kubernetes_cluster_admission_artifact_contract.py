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
MODULE_PATH = REPOSITORY_ROOT / "tools/ci/kubernetes_cluster_admission_artifact_contract.py"
SPEC = importlib.util.spec_from_file_location(
    "kubernetes_cluster_admission_artifact_contract",
    MODULE_PATH,
)
assert SPEC is not None and SPEC.loader is not None
artifact_contract = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = artifact_contract
SPEC.loader.exec_module(artifact_contract)


class KubernetesClusterAdmissionArtifactContractTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temporary = tempfile.TemporaryDirectory()
        self.repository_root = Path(self.temporary.name) / "repository"
        self.repository_root.mkdir()
        self.attempt_id = "12345-2-quality-gate-cluster-admission"

    def tearDown(self) -> None:
        self.temporary.cleanup()

    @property
    def artifact_directory(self) -> Path:
        return self.repository_root / artifact_contract.ARTIFACT_DIRECTORY

    def prepare(self, attempt_id: str | None = None) -> str:
        return artifact_contract.prepare(
            self.repository_root,
            attempt_id or self.attempt_id,
        )

    def write_valid_artifacts(self, *, include_kind_logs: bool = True) -> None:
        for name, spec in artifact_contract.TOP_LEVEL_ARTIFACT_SPECS.items():
            path = self.artifact_directory / name
            if spec.content == "json":
                payload = json.dumps({"artifact": name}, separators=(",", ":")) + "\n"
                path.write_text(payload, encoding="utf-8", newline="\n")
            elif spec.allow_empty:
                path.write_bytes(b"")
            else:
                path.write_text(f"artifact={name}\n", encoding="utf-8", newline="\n")
        if include_kind_logs:
            nested = self.artifact_directory / artifact_contract.KIND_LOG_DIRECTORY_NAME / "node" / "pods"
            nested.mkdir(parents=True)
            (nested / "kubelet.log").write_bytes(b"binary\x00diagnostic\n")
            (self.artifact_directory / artifact_contract.KIND_LOG_DIRECTORY_NAME / "docker-info.txt").write_text(
                "kind diagnostics\n",
                encoding="utf-8",
                newline="\n",
            )

    def complete(self) -> dict[str, object]:
        self.write_valid_artifacts()
        return artifact_contract.complete(self.repository_root, self.attempt_id)

    def test_prepare_replaces_reviewed_stale_nested_evidence(self) -> None:
        self.prepare("old-attempt")
        self.write_valid_artifacts()
        self.artifact_directory.joinpath(".gate-status." + "a" * 32 + ".tmp").write_text(
            "stale\n",
            encoding="utf-8",
            newline="\n",
        )

        observed = self.prepare()

        self.assertEqual(self.attempt_id, observed)
        self.assertEqual(
            {artifact_contract.STATUS_FILE_NAME},
            set(artifact_contract.scan_evidence(self.artifact_directory).files),
        )
        self.assertEqual(
            artifact_contract.running_status(self.attempt_id),
            artifact_contract.read_status(self.artifact_directory),
        )

    def test_prepare_generates_valid_attempt_id_and_rejects_invalid_id(self) -> None:
        observed = artifact_contract.prepare(self.repository_root)
        self.assertRegex(observed, artifact_contract.ATTEMPT_ID_PATTERN)
        self.assertEqual(
            observed,
            artifact_contract.read_status(self.artifact_directory)["attemptId"],
        )
        with self.assertRaisesRegex(artifact_contract.ContractError, "attempt ID"):
            artifact_contract.prepare(self.repository_root, "contains spaces")

    def test_prepare_rejects_unknown_or_hidden_stale_entries(self) -> None:
        cases = (
            ("unknown.txt", "unreviewed file"),
            ("kind-logs/.hidden", "hidden or unsafe"),
        )
        for index, (relative_path, message) in enumerate(cases):
            with self.subTest(relative_path=relative_path):
                root = Path(self.temporary.name) / f"unknown-{index}"
                root.mkdir()
                artifact_contract.prepare(root, "old-attempt")
                directory = root / artifact_contract.ARTIFACT_DIRECTORY
                path = directory.joinpath(*relative_path.split("/"))
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("unsafe\n", encoding="utf-8", newline="\n")
                with self.assertRaisesRegex(artifact_contract.ContractError, message):
                    artifact_contract.prepare(root, self.attempt_id)

    def test_prepare_rejects_symlinked_parent_or_gate_directory_when_supported(self) -> None:
        for case in ("parent", "gate"):
            with self.subTest(case=case):
                root = Path(self.temporary.name) / f"symlink-{case}"
                root.mkdir()
                external = Path(self.temporary.name) / f"external-{case}"
                external.mkdir()
                try:
                    if case == "parent":
                        (root / "artifacts").symlink_to(external, target_is_directory=True)
                    else:
                        (root / "artifacts").mkdir()
                        (root / "artifacts/kubernetes-cluster-admission").symlink_to(
                            external,
                            target_is_directory=True,
                        )
                except OSError as error:
                    self.skipTest(f"Creating directory symlinks is unavailable: {error}")
                with self.assertRaisesRegex(artifact_contract.ContractError, "symlink or reparse point"):
                    artifact_contract.prepare(root, self.attempt_id)

    def test_complete_commits_exact_hash_bound_nested_evidence(self) -> None:
        self.prepare()
        status = self.complete()

        self.assertEqual("passed", status["state"])
        records = status["files"]
        self.assertEqual(sorted(record["path"] for record in records), [record["path"] for record in records])
        self.assertEqual(set(artifact_contract.TOP_LEVEL_ARTIFACT_SPECS), {
            record["path"] for record in records if "/" not in record["path"]
        })
        self.assertTrue(any(record["path"].startswith("kind-logs/") for record in records))
        for record in records:
            path = self.artifact_directory.joinpath(*record["path"].split("/"))
            payload = path.read_bytes()
            self.assertEqual(len(payload), record["length"])
            self.assertEqual(hashlib.sha256(payload).hexdigest(), record["sha256"])
        self.assertEqual(status, artifact_contract.complete(self.repository_root, self.attempt_id))

    def test_complete_requires_every_top_level_file_and_kind_logs(self) -> None:
        for case in ("missing-top-level", "missing-kind-logs"):
            with self.subTest(case=case):
                root = Path(self.temporary.name) / case
                root.mkdir()
                artifact_contract.prepare(root, self.attempt_id)
                self.repository_root, original_root = root, self.repository_root
                try:
                    self.write_valid_artifacts(include_kind_logs=case != "missing-kind-logs")
                    if case == "missing-top-level":
                        (self.artifact_directory / "admission-evidence.json").unlink()
                    with self.assertRaisesRegex(
                        artifact_contract.ContractError,
                        "top-level file set|kind diagnostic",
                    ):
                        artifact_contract.complete(root, self.attempt_id)
                finally:
                    self.repository_root = original_root

    def test_verify_rejects_mutation_unbound_file_and_hidden_nested_file(self) -> None:
        mutations = ("content", "unbound", "hidden")
        for index, mutation in enumerate(mutations):
            with self.subTest(mutation=mutation):
                root = Path(self.temporary.name) / f"mutation-{index}"
                root.mkdir()
                self.repository_root, original_root = root, self.repository_root
                try:
                    self.prepare()
                    self.complete()
                    if mutation == "content":
                        (self.artifact_directory / "admission-evidence.json").write_text(
                            '{"changed":true}\n', encoding="utf-8", newline="\n"
                        )
                        message = "does not match"
                    elif mutation == "unbound":
                        (self.artifact_directory / "kind-logs/new.log").write_text(
                            "new\n", encoding="utf-8", newline="\n"
                        )
                        message = "do not match"
                    else:
                        (self.artifact_directory / "kind-logs/.hidden").write_text(
                            "hidden\n", encoding="utf-8", newline="\n"
                        )
                        message = "hidden or unsafe"
                    with self.assertRaisesRegex(artifact_contract.ContractError, message):
                        artifact_contract.verify(root, self.attempt_id)
                finally:
                    self.repository_root = original_root

    def test_failure_binds_valid_partial_nested_files_and_removes_malformed_files(self) -> None:
        self.prepare()
        (self.artifact_directory / "admission-evidence.json").write_text(
            "{truncated\n",
            encoding="utf-8",
            newline="\n",
        )
        (self.artifact_directory / "kind-version.txt").write_bytes(b"kind\r\n")
        nested = self.artifact_directory / "kind-logs/node"
        nested.mkdir(parents=True)
        binary = nested / "journal.log"
        binary.write_bytes(b"diagnostic\x00bytes")

        status = artifact_contract.mark_failed(
            self.repository_root,
            self.attempt_id,
            17,
            "gate-failed",
        )

        self.assertEqual("failed", status["state"])
        self.assertEqual({"exitCode": 17, "reason": "gate-failed"}, status["failure"])
        self.assertEqual(["kind-logs/node/journal.log"], [record["path"] for record in status["files"]])
        self.assertFalse((self.artifact_directory / "admission-evidence.json").exists())
        self.assertFalse((self.artifact_directory / "kind-version.txt").exists())
        self.assertEqual(
            status,
            artifact_contract.mark_failed(
                self.repository_root,
                self.attempt_id,
                99,
                "other-failure",
            ),
        )

    def test_failure_rejects_symlink_and_hardlink_partial_files(self) -> None:
        for case in ("symlink", "hardlink"):
            with self.subTest(case=case):
                root = Path(self.temporary.name) / f"partial-{case}"
                root.mkdir()
                artifact_contract.prepare(root, self.attempt_id)
                directory = root / artifact_contract.ARTIFACT_DIRECTORY
                nested = directory / "kind-logs"
                nested.mkdir()
                path = nested / "journal.log"
                external = Path(self.temporary.name) / f"external-{case}.log"
                external.write_bytes(b"diagnostic")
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
        (self.artifact_directory / "kind-create.stdout.txt").write_text(
            "partial\n",
            encoding="utf-8",
            newline="\n",
        )
        temporary = self.artifact_directory / (".gate-status." + "f" * 32 + ".tmp")
        temporary.write_text("partial\n", encoding="utf-8", newline="\n")

        status = artifact_contract.finalize(self.repository_root, self.attempt_id)

        self.assertEqual("failed", status["state"])
        self.assertEqual("workflow-finalization", status["failure"]["reason"])
        self.assertFalse(temporary.exists())
        self.assertEqual(status, artifact_contract.finalize(self.repository_root, self.attempt_id))

    def test_running_or_stale_attempt_is_not_uploadable_and_passed_cannot_downgrade(self) -> None:
        self.prepare("old-attempt")
        with self.assertRaisesRegex(artifact_contract.ContractError, "different attempt"):
            artifact_contract.finalize(self.repository_root, self.attempt_id)
        with self.assertRaisesRegex(artifact_contract.ContractError, "not one of the allowed states"):
            artifact_contract.verify(self.repository_root, "old-attempt")

        root = Path(self.temporary.name) / "passed"
        root.mkdir()
        self.repository_root, original_root = root, self.repository_root
        try:
            self.prepare()
            self.complete()
            with self.assertRaisesRegex(artifact_contract.ContractError, "cannot be downgraded"):
                artifact_contract.mark_failed(root, self.attempt_id, 1, "gate-failed")
        finally:
            self.repository_root = original_root

    def test_status_rejects_duplicate_properties_nonfinite_bom_cr_nul_and_invalid_utf8(self) -> None:
        mutations = (
            (b'{"schema":"x","schema":"y"}\n', "duplicate property"),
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


if __name__ == "__main__":
    unittest.main()
