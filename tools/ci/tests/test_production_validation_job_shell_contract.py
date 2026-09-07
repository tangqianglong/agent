from __future__ import annotations

import importlib.util
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_production_validation_job_shell_contract.py"
SPEC = importlib.util.spec_from_file_location(
    "coding_agent_validate_production_validation_job_shell_contract",
    VALIDATOR_PATH,
)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError(f"Could not load {VALIDATOR_PATH}.")
contract = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = contract
SPEC.loader.exec_module(contract)


class ProductionValidationJobShellContractTests(unittest.TestCase):
    workflow_relative = Path(".github/workflows/production-ci.yml")

    def create_root(self, raw: str) -> Path:
        root = Path(raw)
        for relative in (
            contract.WORKFLOW,
            contract.LINT_SCRIPT,
            contract.RELEASE_GATE,
            contract.VALIDATOR,
            contract.VALIDATOR_TESTS,
        ):
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(REPOSITORY_ROOT / relative, destination)
        return root

    def replace_and_reject(
        self,
        relative: Path,
        old: str,
        new: str,
        message: str = "test-build-scan|Bash|shell|production validation|release",
    ) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / relative
            source = path.read_text(encoding="utf-8")
            self.assertEqual(1, source.count(old), old)
            path.write_text(source.replace(old, new, 1), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.ProductionValidationShellContractError, message):
                contract.validate(root)

    def replace_job_and_reject(
        self,
        old: str,
        new: str,
        message: str = "test-build-scan|Bash|shell",
    ) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            source = path.read_text(encoding="utf-8")
            job = contract._read_jobs(source)[contract.JOB_ID]
            self.assertEqual(1, job.count(old), old)
            mutated = job.replace(old, new, 1)
            path.write_text(source.replace(job, mutated, 1), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.ProductionValidationShellContractError, message):
                contract.validate(root)

    def test_repository_contract_passes(self) -> None:
        result = contract.validate(REPOSITORY_ROOT)
        self.assertGreaterEqual(result.run_step_count, 60)
        self.assertEqual(1, result.shell_declaration_count)
        self.assertEqual(5, result.integration_file_count)
        self.assertEqual(64, len(result.job_sha256))
        self.assertEqual(64, len(result.workflow_sha256))

    def test_rejects_shell_default_removal_weakening_or_step_override(self) -> None:
        for old, new in (
            (contract.SHELL_DECLARATION + "\n", ""),
            (" --noprofile", ""),
            (" --norc", ""),
            (contract.SHELL_DECLARATION + "\n", "        shell: /usr/bin/bash --noprofile --norc -e {0}\n"),
            (
                "      - name: Wait for SQL Server\n        run: |\n",
                "      - name: Wait for SQL Server\n        shell: bash\n        run: |\n",
            ),
        ):
            with self.subTest(new=new):
                self.replace_job_and_reject(old, new)

    def test_rejects_startup_environment_removal_nonempty_or_step_override(self) -> None:
        for old, new in (
            ('      BASH_ENV: ""\n', ""),
            ('      BASH_ENV: ""\n', "      BASH_ENV: /tmp/ambient-bash-env\n"),
            ('      ENV: ""\n', ""),
            ('      ENV: ""\n', "      ENV: /tmp/ambient-posix-env\n"),
            (
                "      - name: Wait for SQL Server\n        run: |\n",
                "      - name: Wait for SQL Server\n        env:\n          BASH_ENV: /tmp/step-env\n        run: |\n",
            ),
        ):
            with self.subTest(new=new):
                self.replace_job_and_reject(old, new)

    def test_rejects_runner_permission_timeout_or_error_suppression_drift(self) -> None:
        for old, new in (
            ("      contents: read\n    outputs:\n", "      contents: write\n    outputs:\n"),
            ("    runs-on: ubuntu-24.04\n", "    runs-on: ubuntu-latest\n"),
            ("    timeout-minutes: 75\n", "    timeout-minutes: 120\n"),
            ("    steps:\n", "    continue-on-error: true\n    steps:\n"),
        ):
            with self.subTest(new=new):
                self.replace_job_and_reject(old, new)

    def test_rejects_validation_step_omission_or_weakening(self) -> None:
        for old, new in (
            (contract.VALIDATION_STEP, ""),
            (
                "          python3 -m unittest tools.ci.tests.test_production_validation_job_shell_contract\n",
                "          echo skipped mutation tests\n",
            ),
        ):
            with self.subTest(new=new):
                self.replace_job_and_reject(old, new)

    def test_rejects_lint_gate_integration_drift(self) -> None:
        for old, new in (
            (
                'production_validation_shell_validator="${repository_root}/tools/ci/validate_production_validation_job_shell_contract.py"\n',
                "",
            ),
            (
                '"${python_binary}" "${production_validation_shell_validator}" "${repository_root}" \\\n  || fail "production validation job Bash startup contract rejected the workflows"\n',
                "",
            ),
        ):
            with self.subTest(old=old[:60]):
                self.replace_and_reject(contract.LINT_SCRIPT, old, new, "lint_github_actions")

    def test_rejects_release_gate_integration_drift(self) -> None:
        for old, new in (
            (
                'PRODUCTION_VALIDATION_SHELL_VALIDATOR = "validate_production_validation_job_shell_contract.py"\n',
                "",
            ),
            (
                "        validate_production_validation_shell_contract(args.workflow.resolve().parents[2])\n",
                "",
            ),
        ):
            with self.subTest(old=old[:60]):
                self.replace_and_reject(contract.RELEASE_GATE, old, new, "release")

    def test_rejects_duplicate_job(self) -> None:
        self.replace_and_reject(
            self.workflow_relative,
            "  test-build-scan:\n",
            "  test-build-scan:\n  test-build-scan:\n",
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
                path = root / self.workflow_relative
                path.write_bytes(mutate(path.read_bytes()))
                with self.assertRaisesRegex(contract.ProductionValidationShellContractError, message):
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
            with self.assertRaisesRegex(contract.ProductionValidationShellContractError, "non-link"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()
