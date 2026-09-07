from __future__ import annotations

import importlib.util
import shutil
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_cleanup_rollback_preflight.py"
SPEC = importlib.util.spec_from_file_location("cleanup_rollback_preflight_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
cleanup_contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(cleanup_contract)


class CleanupRollbackPreflightContractTests(unittest.TestCase):
    files = (
        "CodingAgent.slnx",
        "tests/CodingAgent.UnitTests/CodingAgent.UnitTests.csproj",
        "tools/CodingAgent.DeveloperSessionCleanupPreflight/CodingAgent.DeveloperSessionCleanupPreflight.csproj",
        "tools/CodingAgent.DeveloperSessionCleanupPreflight/DeveloperSessionCleanupRollbackPreflightContracts.cs",
        "tools/CodingAgent.DeveloperSessionCleanupPreflight/DeveloperSessionCleanupRollbackPreflightScanner.cs",
        "tools/CodingAgent.DeveloperSessionCleanupPreflight/DeveloperSessionCleanupRollbackPreflightCommand.cs",
        "tools/CodingAgent.DeveloperSessionCleanupPreflight/Program.cs",
        "tests/CodingAgent.UnitTests/DeveloperSessionCleanupRollbackPreflightTests.cs",
        "tests/CodingAgent.UnitTests/DeveloperSessionCleanupRollbackPreflightCommandTests.cs",
        "Dockerfile",
        ".github/workflows/production-ci.yml",
        "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
        "deploy/kubernetes/kustomization.yaml",
        "tools/ci/validate_kubernetes_manifests.sh",
        "tools/ci/validate_kubernetes_manifests.ps1",
    )

    def create_fixture(self, root: Path) -> None:
        for relative in self.files:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected one {old!r}, "
                f"observed {text.count(old)}"
            )
        path.write_text(text.replace(old, new), encoding="utf-8", newline="\n")

    @staticmethod
    def remove_last(root: Path, relative: str, fragment: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        index = text.rfind(fragment)
        if index < 0:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: missing {fragment!r}"
            )
        path.write_text(
            text[:index] + text[index + len(fragment) :],
            encoding="utf-8",
            newline="\n",
        )

    @staticmethod
    def append(root: Path, relative: str, fragment: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        path.write_text(text + fragment, encoding="utf-8", newline="\n")

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, message):
                cleanup_contract.validate(root)

    def test_accepts_repository_contract(self) -> None:
        cleanup_contract.validate(REPOSITORY_ROOT)

    def test_rejects_missing_second_snapshot(self) -> None:
        self.validate_mutation(
            lambda root: self.remove_last(
                root,
                "tools/CodingAgent.DeveloperSessionCleanupPreflight/DeveloperSessionCleanupRollbackPreflightScanner.cs",
                "CaptureSnapshotAsync(options, cancellationToken)",
            ),
            "cleanup scanner must contain 2 occurrence",
        )

    def test_rejects_non_constant_time_snapshot_comparison(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/CodingAgent.DeveloperSessionCleanupPreflight/DeveloperSessionCleanupRollbackPreflightScanner.cs",
                "CryptographicOperations.FixedTimeEquals",
                "Enumerable.SequenceEqual",
            ),
            "CryptographicOperations.FixedTimeEquals",
        )

    def test_rejects_scanner_that_creates_directories(self) -> None:
        self.validate_mutation(
            lambda root: self.append(
                root,
                "tools/CodingAgent.DeveloperSessionCleanupPreflight/DeveloperSessionCleanupRollbackPreflightScanner.cs",
                "\n// Directory.CreateDirectory must remain forbidden.\n",
            ),
            "Directory.CreateDirectory",
        )

    def test_rejects_missing_runtime_image_copy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "Dockerfile",
                "COPY --from=build --chown=1654:1654 /cleanup-preflight/ "
                "/opt/coding-agent/tools/developer-session-cleanup-preflight/",
                "COPY --from=build --chown=1654:1654 /cleanup-preflight/ /tmp/cleanup-preflight/",
            ),
            "application Dockerfile cleanup preflight packaging",
        )

    def test_rejects_missing_exact_image_smoke(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "Verify cleanup rollback preflight in the exact production image",
                "Skip cleanup rollback preflight image verification",
            ),
            "production CI cleanup preflight contract",
        )

    def test_rejects_writable_workspace_pvc(self) -> None:
        self.validate_mutation(
            lambda root: self.remove_last(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "readOnly: true",
            ),
            "must contain 2 occurrence",
        )

    def test_rejects_mutable_operation_image(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "registry.example.invalid/coding-agent-api@sha256:" + ("0" * 64),
                "registry.example.invalid/coding-agent-api:latest",
            ),
            "exact digest image placeholder",
        )

    def test_rejects_missing_pod_failure_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  podFailurePolicy:\n",
                "  removedPodFailurePolicy:\n",
            ),
            "pod failure policy",
        )

    def test_rejects_non_failing_usage_error(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "      - action: FailJob\n",
                "      - action: Count\n",
            ),
            "pod failure policy",
        )

    def test_rejects_wrong_failure_policy_container(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "          containerName: preflight\n",
                "          containerName: worker\n",
            ),
            "pod failure policy",
        )

    def test_rejects_broadened_permanent_exit_codes(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "          values: [2]\n",
                "          values: [2, 3, 4]\n",
            ),
            "pod failure policy",
        )

    def test_rejects_disruption_counting(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "      - action: Ignore\n",
                "      - action: Count\n",
            ),
            "pod failure policy",
        )

    def test_rejects_wrong_disruption_condition(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "          - type: DisruptionTarget\n",
                "          - type: Ready\n",
            ),
            "pod failure policy",
        )

    def test_rejects_reordered_failure_policy(self) -> None:
        expected = """  podFailurePolicy:
    rules:
      - action: FailJob
        onExitCodes:
          containerName: preflight
          operator: In
          values: [2]
      - action: Ignore
        onPodConditions:
          - type: DisruptionTarget
  podReplacementPolicy: Failed
"""
        reordered = """  podFailurePolicy:
    rules:
      - action: Ignore
        onPodConditions:
          - type: DisruptionTarget
      - action: FailJob
        onExitCodes:
          containerName: preflight
          operator: In
          values: [2]
  podReplacementPolicy: Failed
"""
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                expected,
                reordered,
            ),
            "pod failure policy",
        )

    def test_rejects_eager_pod_replacement(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  podReplacementPolicy: Failed\n",
                "  podReplacementPolicy: TerminatingOrFailed\n",
            ),
            "pod failure policy",
        )

    def test_rejects_cleanup_retry_budget_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  backoffLimit: 0\n",
                "  backoffLimit: 1\n",
            ),
            "cleanup rollback preflight Kubernetes Job",
        )

    def test_rejects_cleanup_deadline_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  activeDeadlineSeconds: 900\n",
                "  activeDeadlineSeconds: 1800\n",
            ),
            "pod failure policy",
        )

    def test_rejects_cleanup_ttl_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "  ttlSecondsAfterFinished: 86400\n",
                "  ttlSecondsAfterFinished: 0\n",
            ),
            "pod failure policy",
        )

    def test_rejects_cleanup_container_restart(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/developer-session-cleanup-rollback-preflight-job.yaml",
                "      restartPolicy: Never\n",
                "      restartPolicy: OnFailure\n",
            ),
            "cleanup rollback preflight Kubernetes Job",
        )

    def test_rejects_operation_job_in_base_kustomization(self) -> None:
        self.validate_mutation(
            lambda root: self.append(
                root,
                "deploy/kubernetes/kustomization.yaml",
                "  - operations/developer-session-cleanup-rollback-preflight-job.yaml\n",
            ),
            "base kustomization",
        )

    def test_rejects_missing_solution_reference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "CodingAgent.slnx",
                "    <Project Path=\"tools/CodingAgent.DeveloperSessionCleanupPreflight/"
                "CodingAgent.DeveloperSessionCleanupPreflight.csproj\" />\n",
                "",
            ),
            "solution is missing required fragment",
        )

    def test_rejects_missing_unit_test_project_reference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tests/CodingAgent.UnitTests/CodingAgent.UnitTests.csproj",
                "    <ProjectReference Include=\"..\\..\\tools\\CodingAgent.DeveloperSessionCleanupPreflight\\"
                "CodingAgent.DeveloperSessionCleanupPreflight.csproj\" />\n",
                "",
            ),
            "unit-test project is missing required fragment",
        )

    def test_rejects_workspace_path_disclosure(self) -> None:
        self.validate_mutation(
            lambda root: self.append(
                root,
                "tools/CodingAgent.DeveloperSessionCleanupPreflight/DeveloperSessionCleanupRollbackPreflightCommand.cs",
                "\n// report.WorkspaceRoot must never be emitted.\n",
            ),
            "report.WorkspaceRoot",
        )

    def test_rejects_exception_detail_disclosure(self) -> None:
        self.validate_mutation(
            lambda root: self.append(
                root,
                "tools/CodingAgent.DeveloperSessionCleanupPreflight/DeveloperSessionCleanupRollbackPreflightCommand.cs",
                "\n// exception.Message must never be emitted.\n",
            ),
            "exception.Message",
        )


if __name__ == "__main__":
    unittest.main()
