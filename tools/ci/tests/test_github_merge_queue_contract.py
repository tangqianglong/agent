from __future__ import annotations

import importlib.util
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_github_merge_queue_contract.py"
SPEC = importlib.util.spec_from_file_location(
    "coding_agent_validate_github_merge_queue_contract", VALIDATOR_PATH
)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError(f"Could not load {VALIDATOR_PATH}.")
contract = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = contract
SPEC.loader.exec_module(contract)


class GitHubMergeQueueContractTests(unittest.TestCase):
    workflow_relative = Path(".github/workflows/production-ci.yml")

    def create_root(self, raw: str) -> Path:
        root = Path(raw)
        target = root / self.workflow_relative
        target.parent.mkdir(parents=True)
        shutil.copyfile(REPOSITORY_ROOT / self.workflow_relative, target)
        return root

    def write_secondary_workflow(
        self,
        root: Path,
        job_name_scalar: str | None,
        *,
        filename: str = "secondary.yml",
        step_name: str = "Secondary step",
        duplicate_name_scalar: str | None = None,
    ) -> Path:
        name_line = "" if job_name_scalar is None else f"    name: {job_name_scalar}\n"
        duplicate_line = (
            ""
            if duplicate_name_scalar is None
            else f"    name: {duplicate_name_scalar}\n"
        )
        path = root / ".github/workflows" / filename
        path.write_text(
            "name: Secondary workflow\n"
            "on:\n"
            "  push:\n"
            "jobs:\n"
            "  secondary-job:\n"
            f"{name_line}"
            f"{duplicate_line}"
            "    runs-on: ubuntu-24.04\n"
            "    steps:\n"
            f"      - name: {step_name}\n"
            "        run: echo secondary\n",
            encoding="utf-8",
            newline="\n",
        )
        return path

    def replace_and_reject(
        self,
        old: str,
        new: str,
        message: str | None = None,
    ) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            source = path.read_text(encoding="utf-8")
            self.assertEqual(1, source.count(old), old)
            path.write_text(source.replace(old, new, 1), encoding="utf-8", newline="\n")
            context = (
                self.assertRaisesRegex(contract.MergeQueueContractError, message)
                if message
                else self.assertRaises(contract.MergeQueueContractError)
            )
            with context:
                contract.validate(root)

    def replace_job_and_reject(
        self,
        job_id: str,
        old: str,
        new: str,
        message: str | None = None,
    ) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            source = path.read_text(encoding="utf-8")
            job = contract._read_jobs(source)[job_id]
            self.assertEqual(1, job.count(old), old)
            mutated_job = job.replace(old, new, 1)
            self.assertEqual(1, source.count(job), "job must be uniquely addressable")
            path.write_text(
                source.replace(job, mutated_job, 1),
                encoding="utf-8",
                newline="\n",
            )
            context = (
                self.assertRaisesRegex(contract.MergeQueueContractError, message)
                if message
                else self.assertRaises(contract.MergeQueueContractError)
            )
            with context:
                contract.validate(root)

    def replace_required_job_and_reject(
        self,
        old: str,
        new: str,
        message: str = "aggregate required job",
    ) -> None:
        self.replace_job_and_reject(contract.REQUIRED_JOB_ID, old, new, message)

    def replace_validation_job_and_reject(
        self,
        old: str,
        new: str,
        message: str | None = None,
    ) -> None:
        self.replace_job_and_reject(contract.VALIDATION_JOB_ID, old, new, message)

    def test_repository_contract_passes(self) -> None:
        result = contract.validate(REPOSITORY_ROOT)
        self.assertEqual("Repository production gate", result.required_job_name)
        self.assertEqual(64, len(result.required_job_sha256))
        self.assertEqual(64, len(result.workflow_sha256))
        self.assertEqual(7, result.workflow_file_count)
        self.assertEqual(25, result.job_name_count)

    def test_rejects_missing_or_broadened_merge_group_trigger(self) -> None:
        for old, new in (
            ("  merge_group:\n    types: [checks_requested]\n", ""),
            (
                "    types: [checks_requested]\n",
                "    types: [checks_requested, destroyed]\n",
            ),
            ("  merge_group:\n    types: [checks_requested]\n", "  merge_group:\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new, "triggers")

    def test_rejects_pull_request_target(self) -> None:
        self.replace_and_reject(
            "  pull_request:\n",
            "  pull_request:\n  pull_request_target:\n",
            "pull_request_target",
        )

    def test_rejects_merge_group_cancellation(self) -> None:
        for replacement in (
            "  cancel-in-progress: true\n",
            "  cancel-in-progress: false\n",
            "  cancel-in-progress: ${{ github.event_name == 'pull_request' }}\n",
        ):
            with self.subTest(replacement=replacement):
                self.replace_and_reject(
                    "  cancel-in-progress: ${{ github.event_name != 'merge_group' }}\n",
                    replacement,
                    "concurrency",
                )

    def test_rejects_concurrency_group_drift(self) -> None:
        self.replace_and_reject(
            "  group: production-ci-${{ github.ref }}\n",
            "  group: production-ci\n",
            "concurrency",
        )

    def test_rejects_missing_or_unstable_aggregate_required_name(self) -> None:
        for replacement in (
            "",
            "    name: Build\n",
            "    name: Repository production gate ${{ github.run_id }}\n",
        ):
            with self.subTest(replacement=replacement):
                self.replace_required_job_and_reject(
                    "    name: Repository production gate\n",
                    replacement,
                )

    def test_rejects_duplicate_aggregate_required_name(self) -> None:
        self.replace_job_and_reject(
            "dependency-review",
            "    name: Reject vulnerable dependency additions\n",
            "    name: Repository production gate\n",
            "stable aggregate required-check name",
        )

    def test_rejects_aggregate_codeql_omission(self) -> None:
        self.replace_required_job_and_reject("      - codeql-analysis\n", "")

    def test_rejects_aggregate_dependency_review_omission(self) -> None:
        self.replace_required_job_and_reject("      - dependency-review\n", "")
    def test_rejects_aggregate_dependency_license_admission_omission(self) -> None:
        self.replace_required_job_and_reject("      - dependency-license-admission\n", "")

    def test_rejects_aggregate_if_drift(self) -> None:
        for replacement in (
            "",
            "    if: ${{ success() }}\n",
            "    if: ${{ !cancelled() }}\n",
        ):
            with self.subTest(replacement=replacement):
                self.replace_required_job_and_reject("    if: ${{ always() }}\n", replacement)

    def test_rejects_aggregate_permission_runner_or_timeout_drift(self) -> None:
        for old, new in (
            ("    permissions: {}\n", "    permissions:\n      contents: read\n"),
            ("    runs-on: ubuntu-24.04\n", "    runs-on: ubuntu-latest\n"),
            ("    timeout-minutes: 5\n", "    timeout-minutes: 15\n"),
        ):
            with self.subTest(new=new):
                self.replace_required_job_and_reject(old, new)

    def test_rejects_aggregate_bash_startup_environment_drift(self) -> None:
        for old, new in (
            (
                "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
                "        shell: bash\n",
            ),
            ('          BASH_ENV: ""\n', ""),
            ('          BASH_ENV: ""\n', "          BASH_ENV: /tmp/poison\n"),
            ('          ENV: ""\n', ""),
            ('          ENV: ""\n', "          ENV: /tmp/poison\n"),
        ):
            with self.subTest(old=old, new=new):
                self.replace_required_job_and_reject(old, new)

    def test_rejects_pr_without_successful_dependency_review(self) -> None:
        self.replace_required_job_and_reject(
            "              expected_dependency_review_result='success'\n",
            "              expected_dependency_review_result='skipped'\n",
        )
    def test_rejects_pr_without_successful_dependency_license_admission(self) -> None:
        self.replace_required_job_and_reject(
            "              expected_dependency_license_admission_result='success'\n",
            "              expected_dependency_license_admission_result='skipped'\n",
        )

    def test_rejects_merge_group_requiring_dependency_review_success(self) -> None:
        self.replace_required_job_and_reject(
            "            push|merge_group|workflow_dispatch)\n              expected_dependency_review_result='skipped'\n",
            "            push|merge_group|workflow_dispatch)\n              expected_dependency_review_result='success'\n",
        )
    def test_rejects_merge_group_requiring_dependency_license_admission_success(self) -> None:
        self.replace_required_job_and_reject(
            "              expected_dependency_license_admission_result='skipped'\n",
            "              expected_dependency_license_admission_result='success'\n",
        )

    def test_rejects_unknown_event_acceptance(self) -> None:
        self.replace_required_job_and_reject(
            "              echo \"Unsupported production-ci event '${EVENT_NAME}'.\" >&2\n              exit 1\n",
            "              expected_dependency_review_result='skipped'\n",
        )

    def test_rejects_validation_result_weakening(self) -> None:
        for replacement in (
            "          if [[ \"${TEST_BUILD_SCAN_RESULT}\" == 'failure' ]]; then\n",
            "          if [[ \"${TEST_BUILD_SCAN_RESULT}\" == 'cancelled' ]]; then\n",
            "          if [[ \"${TEST_BUILD_SCAN_RESULT}\" == 'skipped' ]]; then\n",
        ):
            with self.subTest(replacement=replacement):
                self.replace_required_job_and_reject(
                    "          if [[ \"${TEST_BUILD_SCAN_RESULT}\" != 'success' ]]; then\n",
                    replacement,
                )

    def test_rejects_codeql_result_weakening(self) -> None:
        for replacement in (
            "          if [[ \"${CODEQL_ANALYSIS_RESULT}\" == 'failure' ]]; then\n",
            "          if [[ \"${CODEQL_ANALYSIS_RESULT}\" == 'cancelled' ]]; then\n",
            "          if [[ \"${CODEQL_ANALYSIS_RESULT}\" == 'skipped' ]]; then\n",
        ):
            with self.subTest(replacement=replacement):
                self.replace_required_job_and_reject(
                    "          if [[ \"${CODEQL_ANALYSIS_RESULT}\" != 'success' ]]; then\n",
                    replacement,
                )

    def test_rejects_dependency_review_result_weakening(self) -> None:
        self.replace_required_job_and_reject(
            "          if [[ \"${DEPENDENCY_REVIEW_RESULT}\" != \"${expected_dependency_review_result}\" ]]; then\n",
            "          if [[ -z \"${DEPENDENCY_REVIEW_RESULT}\" ]]; then\n",
        )
    def test_rejects_dependency_license_admission_result_weakening(self) -> None:
        self.replace_required_job_and_reject(
            "          if [[ \"${DEPENDENCY_LICENSE_ADMISSION_RESULT}\" != \"${expected_dependency_license_admission_result}\" ]]; then\n",
            "          if [[ -z \"${DEPENDENCY_LICENSE_ADMISSION_RESULT}\" ]]; then\n",
        )

    def test_rejects_aggregate_checkout_action_network_or_error_suppression(self) -> None:
        additions = (
            "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1\n",
            "      - run: curl https://example.invalid/\n",
            "      - run: echo ignored\n        continue-on-error: true\n",
        )
        for addition in additions:
            with self.subTest(addition=addition):
                self.replace_required_job_and_reject("    steps:\n", "    steps:\n" + addition)

    def test_rejects_repository_validation_event_gating(self) -> None:
        self.replace_validation_job_and_reject(
            "    name: Repository production validation\n",
            "    name: Repository production validation\n    if: github.event_name == 'pull_request'\n",
            "job-level if",
        )

    def test_rejects_repository_validation_error_suppression(self) -> None:
        self.replace_validation_job_and_reject(
            "    name: Repository production validation\n",
            "    name: Repository production validation\n    continue-on-error: true\n",
            "continue-on-error",
        )

    def test_rejects_repository_validation_pr_only_context(self) -> None:
        self.replace_validation_job_and_reject(
            "    name: Repository production validation\n",
            "    name: Repository production validation\n    env:\n      UNSAFE_HEAD: ${{ github.event.pull_request.head.sha }}\n",
            "PR-only context",
        )

    def test_rejects_repository_validation_runner_or_timeout_drift(self) -> None:
        for old, new in (
            ("    runs-on: ubuntu-24.04\n", "    runs-on: ubuntu-latest\n"),
            ("    timeout-minutes: 75\n", "    timeout-minutes: 0\n"),
        ):
            with self.subTest(new=new):
                self.replace_validation_job_and_reject(old, new)

    def test_rejects_dependency_review_merge_group_execution(self) -> None:
        self.replace_and_reject(
            "    if: github.event_name == 'pull_request'\n",
            "    if: github.event_name != 'workflow_dispatch'\n",
            "pull_request-only",
        )

    def test_rejects_required_name_collision_in_any_workflow_file(self) -> None:
        variants = (
            ("secondary.yml", "Repository production gate"),
            ("secondary.yaml", "'Repository production gate'"),
            ("secondary.yml", '"Repository production gate"'),
            ("secondary.yml", '"\\u0052epository production gate"'),
        )
        for filename, scalar in variants:
            with self.subTest(filename=filename, scalar=scalar):
                with tempfile.TemporaryDirectory() as raw:
                    root = self.create_root(raw)
                    self.write_secondary_workflow(root, scalar, filename=filename)
                    with self.assertRaisesRegex(
                        contract.MergeQueueContractError,
                        "globally unique across all workflow jobs",
                    ):
                        contract.validate(root)

    def test_rejects_dynamic_or_ambiguous_secondary_job_names(self) -> None:
        variants = (
            "${{ format('Repository production {0}', 'gate') }}",
            ">-",
            "&required Repository production gate",
            "*required",
            "Repository production gate # shadow",
        )
        for scalar in variants:
            with self.subTest(scalar=scalar):
                with tempfile.TemporaryDirectory() as raw:
                    root = self.create_root(raw)
                    self.write_secondary_workflow(root, scalar)
                    with self.assertRaisesRegex(
                        contract.MergeQueueContractError,
                        "static literal|ambiguous job-name scalar",
                    ):
                        contract.validate(root)

    def test_rejects_duplicate_secondary_job_name_key(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            self.write_secondary_workflow(
                root,
                "Secondary gate",
                duplicate_name_scalar="Another secondary gate",
            )
            with self.assertRaisesRegex(
                contract.MergeQueueContractError, "at most one job-level name"
            ):
                contract.validate(root)

    def test_step_name_or_default_job_id_cannot_shadow_required_name(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            self.write_secondary_workflow(
                root,
                None,
                step_name="Repository production gate",
            )
            result = contract.validate(root)
            self.assertEqual(2, result.workflow_file_count)
            self.assertEqual(10, result.job_name_count)

    @unittest.skipUnless(hasattr(Path, "symlink_to"), "symlinks unsupported")
    def test_rejects_symlinked_secondary_workflow(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            target = root / "secondary-target.yml"
            target.write_text(
                "name: Secondary\non: push\njobs:\n  secondary:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo secondary\n",
                encoding="utf-8",
                newline="\n",
            )
            link = root / ".github/workflows/secondary.yml"
            try:
                link.symlink_to(target)
            except OSError as error:
                self.skipTest(f"symlink creation unavailable: {error}")
            with self.assertRaisesRegex(
                contract.MergeQueueContractError, "regular non-symlink files"
            ):
                contract.validate(root)

    def test_rejects_duplicate_job_or_jobs_root(self) -> None:
        self.replace_and_reject(
            "  repository-production-gate:\n",
            "  repository-production-gate:\n  repository-production-gate:\n",
            "duplicate job",
        )
        self.replace_and_reject("jobs:\n", "jobs:\njobs:\n", "exactly one jobs root")

    def test_rejects_noncanonical_text(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            path.write_bytes(path.read_bytes().replace(b"\n", b"\r\n"))
            with self.assertRaisesRegex(contract.MergeQueueContractError, "CR bytes"):
                contract.validate(root)
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            path.write_bytes(b"\xef\xbb\xbf" + path.read_bytes())
            with self.assertRaisesRegex(contract.MergeQueueContractError, "BOM"):
                contract.validate(root)
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            path.write_bytes(path.read_bytes().rstrip(b"\n"))
            with self.assertRaisesRegex(contract.MergeQueueContractError, "final LF"):
                contract.validate(root)

    @unittest.skipUnless(hasattr(Path, "symlink_to"), "symlinks unsupported")
    def test_rejects_symlink_workflow(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            target = root / "production-ci-target.yml"
            path.replace(target)
            try:
                path.symlink_to(target)
            except OSError as error:
                self.skipTest(f"symlink creation unavailable: {error}")
            with self.assertRaisesRegex(contract.MergeQueueContractError, "symlinks are forbidden"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()
