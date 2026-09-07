from __future__ import annotations

import importlib.util
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
MODULE_PATH = REPOSITORY_ROOT / "tools" / "ci" / "validate_release_workflow_shell_contract.py"
SPEC = importlib.util.spec_from_file_location("release_workflow_shell_contract", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = contract
SPEC.loader.exec_module(contract)


class ReleaseWorkflowShellContractTests(unittest.TestCase):
    paths = (
        contract.WORKFLOW,
        contract.LINT_SCRIPT,
        contract.RELEASE_GATE,
        contract.VALIDATOR,
        contract.VALIDATOR_TESTS,
    )

    def create_root(self, raw: str) -> Path:
        root = Path(raw)
        for relative in self.paths:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)
        return root

    def replace_and_reject(
        self,
        relative: Path,
        old: str,
        new: str,
        message: str,
    ) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / relative
            source = path.read_text(encoding="utf-8")
            self.assertEqual(1, source.count(old), old[:120])
            path.write_text(source.replace(old, new, 1), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.ReleaseWorkflowShellContractError, message):
                contract.validate(root)

    def replace_in_job_and_reject(
        self,
        job_id: str,
        old: str,
        new: str,
        message: str,
    ) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / contract.WORKFLOW
            source = path.read_text(encoding="utf-8")
            jobs = contract._read_jobs(source)
            job = jobs[job_id]
            self.assertEqual(1, job.count(old), old[:120])
            mutated = job.replace(old, new, 1)
            path.write_text(source.replace(job, mutated, 1), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.ReleaseWorkflowShellContractError, message):
                contract.validate(root)

    def test_accepts_repository_contract(self) -> None:
        result = contract.validate(REPOSITORY_ROOT)
        self.assertEqual(87, result.run_step_count)
        self.assertEqual(5, result.shell_declaration_count)
        self.assertEqual(5, result.integration_file_count)
        self.assertEqual(64, len(result.workflow_sha256))
        self.assertEqual(64, len(result.jobs_sha256))

    def test_rejects_missing_reviewed_job(self) -> None:
        for job_id in contract.TARGET_JOBS:
            with self.subTest(job_id=job_id):
                self.replace_and_reject(
                    contract.WORKFLOW,
                    f"  {job_id}:\n",
                    f"  removed-{job_id}:\n",
                    "missing required job",
                )

    def test_rejects_shell_boundary_removal_or_weakening(self) -> None:
        for old, new in (
            ("    defaults:\n", ""),
            ("/usr/bin/bash --noprofile --norc -euo pipefail {0}", "bash -e {0}"),
            (" --noprofile", ""),
            (" --norc", ""),
            (" -euo pipefail {0}", " -e {0}"),
        ):
            with self.subTest(new=new):
                self.replace_in_job_and_reject(
                    "quality-gate", old, new, "no-profile/no-rc fail-fast Bash default|exactly one job-level defaults"
                )

    def test_rejects_startup_environment_removal_nonempty_or_step_override(self) -> None:
        for job_id, old, new in (
            ("publish", '      BASH_ENV: ""\n', ""),
            ("sign", '      BASH_ENV: ""\n', "      BASH_ENV: /tmp/ambient\n"),
            ("promote", '      ENV: ""\n', ""),
            ("pushed-sandbox-production-gate", '      ENV: ""\n', "      ENV: /tmp/ambient\n"),
            (
                "quality-gate",
                "      - name: Require protected immutable SemVer tag\n        env:\n",
                "      - name: Require protected immutable SemVer tag\n        env:\n          BASH_ENV: /tmp/step-override\n",
            ),
        ):
            with self.subTest(job_id=job_id, new=new):
                self.replace_in_job_and_reject(
                    job_id, old, new, "clear BASH_ENV and ENV exactly once"
                )

    def test_rejects_step_shell_override(self) -> None:
        self.replace_in_job_and_reject(
            "promote",
            "      - name: Install checksum-pinned Docker Buildx client for tag promotion\n        run: |\n",
            "      - name: Install checksum-pinned Docker Buildx client for tag promotion\n        shell: bash\n        run: |\n",
            "no step override",
        )

    def test_rejects_runner_timeout_continue_on_error_or_run_count_drift(self) -> None:
        for job_id, old, new, message in (
            ("sign", "    runs-on: ubuntu-24.04\n", "    runs-on: ubuntu-latest\n", "ubuntu-24.04"),
            ("publish", "    timeout-minutes: 90\n", "    timeout-minutes: 120\n", "no-profile/no-rc"),
            ("promote", "    steps:\n", "    continue-on-error: true\n    steps:\n", "continue-on-error"),
            ("promote", "      - name: Install checksum-pinned Docker Buildx client for tag promotion\n        run: |\n", "      - name: Install checksum-pinned Docker Buildx client for tag promotion\n        x-run: |\n", "run-step count drifted"),
        ):
            with self.subTest(job_id=job_id, message=message):
                self.replace_in_job_and_reject(job_id, old, new, message)

    def test_rejects_lint_integration_drift(self) -> None:
        for old in (
            'release_workflow_shell_validator="${repository_root}/tools/ci/validate_release_workflow_shell_contract.py"\n',
            '"${python_binary}" "${release_workflow_shell_validator}" "${repository_root}" \\\n  || fail "release workflow Bash startup contract rejected the workflows"\n',
        ):
            with self.subTest(old=old[:80]):
                self.replace_and_reject(contract.LINT_SCRIPT, old, "", "lint_github_actions")

    def test_rejects_release_gate_integration_drift(self) -> None:
        for old in (
            'RELEASE_WORKFLOW_SHELL_VALIDATOR = "validate_release_workflow_shell_contract.py"\n',
            "        validate_release_workflow_shell_contract(args.workflow.resolve().parents[2])\n",
        ):
            with self.subTest(old=old[:80]):
                self.replace_and_reject(contract.RELEASE_GATE, old, "", "release production gate")

    def test_rejects_duplicate_job(self) -> None:
        self.replace_and_reject(
            contract.WORKFLOW,
            "  sign:\n",
            "  sign:\n  sign:\n",
            "duplicate job",
        )

    def test_rejects_noncanonical_workflow_bytes(self) -> None:
        mutations = (
            (lambda data: data.replace(b"\n", b"\r\n"), "CR bytes"),
            (lambda data: b"\xef\xbb\xbf" + data, "BOM"),
            (lambda data: data.rstrip(b"\n"), "final LF"),
            (lambda data: data + b"\x00", "NUL"),
        )
        for mutate, message in mutations:
            with self.subTest(message=message), tempfile.TemporaryDirectory() as raw:
                root = self.create_root(raw)
                path = root / contract.WORKFLOW
                path.write_bytes(mutate(path.read_bytes()))
                with self.assertRaisesRegex(contract.ReleaseWorkflowShellContractError, message):
                    contract.validate(root)

    @unittest.skipUnless(hasattr(Path, "symlink_to"), "symlinks unsupported")
    def test_rejects_symlink_workflow(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / contract.WORKFLOW
            target = root / "release-image-target.yml"
            path.replace(target)
            try:
                path.symlink_to(target)
            except OSError as error:
                self.skipTest(f"symlink creation unavailable: {error}")
            with self.assertRaisesRegex(contract.ReleaseWorkflowShellContractError, "non-link"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()
