from __future__ import annotations

import importlib.util
import shutil
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_submission_admission_control.py"
SPEC = importlib.util.spec_from_file_location("submission_admission_control_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
submission_contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(submission_contract)


class SubmissionAdmissionControlContractTests(unittest.TestCase):
    files = (
        "deploy/kubernetes/configmap.yaml",
        "deploy/kubernetes/secret.example.yaml",
        "deploy/kubernetes/operations/submission-admission-control-job.yaml",
        "deploy/kubernetes/kustomization.yaml",
        ".github/workflows/production-ci.yml",
        "tools/ci/validate_release_production_gate.py",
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
        path.write_text(text.replace(old, new, 1), encoding="utf-8", newline="\n")

    @staticmethod
    def replace_exact_count(
        root: Path,
        relative: str,
        old: str,
        new: str,
        expected: int,
    ) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != expected:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected {expected} {old!r}, "
                f"observed {text.count(old)}"
            )
        path.write_text(text.replace(old, new), encoding="utf-8", newline="\n")

    @staticmethod
    def append(root: Path, relative: str, fragment: str) -> None:
        path = root / relative
        path.write_text(path.read_text(encoding="utf-8") + fragment, encoding="utf-8", newline="\n")

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, message):
                submission_contract.validate(root)

    def test_accepts_repository_contract(self) -> None:
        submission_contract.validate(REPOSITORY_ROOT)

    def test_rejects_non_sql_production_provider(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentSubmissionAdmission__Provider: SqlServer",
                "  AgentSubmissionAdmission__Provider: Configuration",
            ),
            "Provider",
        )

    def test_rejects_open_production_configuration(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                "  AgentSubmissionAdmission__Mode: Frozen",
                "  AgentSubmissionAdmission__Mode: Open",
            ),
            "Mode",
        )

    def test_rejects_relaxed_cache_ttl(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/configmap.yaml",
                '  AgentSubmissionAdmission__CacheTtlMilliseconds: "2000"',
                '  AgentSubmissionAdmission__CacheTtlMilliseconds: "30000"',
            ),
            "CacheTtlMilliseconds",
        )

    def test_rejects_shared_operator_secret_reference(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_exact_count(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "                  name: coding-agent-submission-admission-operator-secrets",
                "                  name: coding-agent-migration-secrets",
                2,
            ),
            "coding-agent-migration-secrets",
        )

    def test_rejects_migration_identity_in_operator_secret(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/secret.example.yaml",
                "  sqlserver-submission-operator-user: coding_agent_submission_operator_user",
                "  sqlserver-submission-operator-user: coding_agent_migrator",
            ),
            "submission-operator-user",
        )

    def test_rejects_mutable_sql_tooling_image(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                submission_contract.SQL_TOOLING_IMAGE,
                "mcr.microsoft.com/mssql/server:2022-latest",
            ),
            "SQL tooling image|image:",
        )

    def test_rejects_root_execution(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "        runAsNonRoot: true",
                "        runAsNonRoot: false",
            ),
            "runAsNonRoot",
        )

    def test_rejects_writable_root_filesystem(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "            readOnlyRootFilesystem: true",
                "            readOnlyRootFilesystem: false",
            ),
            "readOnlyRootFilesystem",
        )

    def test_rejects_missing_drop_all_capabilities(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                '              drop: ["ALL"]',
                '              drop: ["NET_RAW"]',
            ),
            "drop",
        )

    def test_rejects_unconfined_seccomp(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          type: RuntimeDefault",
                "          type: Unconfined",
            ),
            "RuntimeDefault|Unconfined",
        )

    def test_rejects_service_account_token_mount(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "      automountServiceAccountToken: false",
                "      automountServiceAccountToken: true",
            ),
            "automountServiceAccountToken",
        )

    def test_rejects_retrying_operation_job(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  backoffLimit: 0",
                "  backoffLimit: 1",
            ),
            "backoffLimit",
        )

    def test_rejects_missing_operation_pod_failure_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  podFailurePolicy:\n",
                "  removedPodFailurePolicy:\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_counting_static_operator_validation_failures(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "      - action: FailJob\n",
                "      - action: Count\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_failure_policy_container_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          containerName: sqlcmd\n",
                "          containerName: helper\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_failure_policy_operator_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          operator: In\n",
                "          operator: NotIn\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_failure_policy_exit_code_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          values: [64]\n",
                "          values: [65]\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_broad_permanent_failure_classification(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          values: [64]\n",
                "          values: [1, 64]\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_disruption_condition_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          - type: DisruptionTarget\n",
                "          - type: Ready\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_counting_disruption_failures(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "      - action: Ignore\n",
                "      - action: Count\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_failure_policy_rule_reordering(self) -> None:
        expected = """  podFailurePolicy:
    rules:
      - action: FailJob
        onExitCodes:
          containerName: sqlcmd
          operator: In
          values: [64]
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
          containerName: sqlcmd
          operator: In
          values: [64]
  podReplacementPolicy: Failed
"""
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                expected,
                reordered,
            ),
            "submission admission operation Job",
        )

    def test_rejects_duplicate_failure_rule(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "          values: [64]\n",
                "          values: [64]\n"
                "      - action: FailJob\n"
                "        onExitCodes:\n"
                "          containerName: sqlcmd\n"
                "          operator: In\n"
                "          values: [70]\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_missing_pod_replacement_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  podReplacementPolicy: Failed\n",
                "  removedPodReplacementPolicy: Failed\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_eager_pod_replacement(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  podReplacementPolicy: Failed\n",
                "  podReplacementPolicy: TerminatingOrFailed\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_loosened_operation_deadline(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  activeDeadlineSeconds: 300\n",
                "  activeDeadlineSeconds: 600\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_loosened_operation_ttl(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "  ttlSecondsAfterFinished: 86400\n",
                "  ttlSecondsAfterFinished: 172800\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_retrying_container_restart_policy(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "      restartPolicy: Never\n",
                "      restartPolicy: OnFailure\n",
            ),
            "submission admission operation Job",
        )

    def test_rejects_static_validation_exit_code_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_exact_count(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "exit 64",
                "exit 65",
                3,
            ),
            "static operator-validation exits",
        )

    def test_rejects_versioned_docker_tls_secret_in_operation_job(self) -> None:
        marker = "            - name: ADMISSION_MODE\n              value: Frozen\n"
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                marker,
                marker
                + "            - name: FORBIDDEN_DOCKER_TLS_SECRET\n"
                + f"              value: {submission_contract.DOCKER_TLS_SECRET}\n",
            ),
            "coding-agent-docker-client-tls-v0000",
        )

    def test_rejects_open_as_operation_default(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "            - name: ADMISSION_MODE\n              value: Frozen",
                "            - name: ADMISSION_MODE\n              value: Open",
            ),
            "ADMISSION_MODE",
        )

    def test_rejects_ready_to_run_expected_version(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "              value: REPLACE_WITH_CURRENT_POSITIVE_VERSION",
                "              value: 1",
            ),
            "EXPECTED_VERSION|REPLACE_WITH_CURRENT",
        )

    def test_rejects_ready_to_run_ticket_hash(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "              value: REPLACE_WITH_64_LOWERCASE_HEX_CHANGE_TICKET",
                "              value: " + ("a" * 64),
            ),
            "CHANGE_TICKET_SHA256|REPLACE_WITH_64",
        )

    def test_rejects_ready_to_run_actor_hash(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "              value: REPLACE_WITH_64_LOWERCASE_HEX_ACTOR",
                "              value: " + ("b" * 64),
            ),
            "ACTOR_SHA256|REPLACE_WITH_64",
        )

    def test_rejects_broad_or_non_sql_egress(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "deploy/kubernetes/operations/submission-admission-control-job.yaml",
                "            cidr: 192.0.2.0/24",
                "            cidr: 0.0.0.0/0",
            ),
            "192.0.2.0/24|0.0.0.0/0",
        )

    def test_rejects_operation_job_in_base_kustomization(self) -> None:
        self.validate_mutation(
            lambda root: self.append(
                root,
                "deploy/kubernetes/kustomization.yaml",
                "  - operations/submission-admission-control-job.yaml\n",
            ),
            "base kustomization",
        )

    def test_rejects_missing_production_ci_gate(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                ".github/workflows/production-ci.yml",
                "      - name: Validate submission admission control production contract",
                "      - name: Skip submission admission control production contract",
            ),
            "production CI submission admission contract",
        )

    def test_rejects_missing_release_gate_integration(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                "tools/ci/validate_release_production_gate.py",
                "        validate_submission_admission_control_contract(args.workflow.resolve().parents[2])\n",
                "",
            ),
            "release production-gate submission admission integration",
        )


if __name__ == "__main__":
    unittest.main()
