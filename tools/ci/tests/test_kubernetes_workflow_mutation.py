from __future__ import annotations

from pathlib import Path
import tempfile
import unittest
from unittest import mock

from tools.ci.tests import test_kubernetes_contract as contracts


FIRST = """      - name: manifest
        env:
          CHECK: enabled
        run: echo manifest

"""
SECOND = """      - name: mandatory sql
        id: mandatory_sql_tests
        run: >-
          dotnet test --logger trx
          --results-directory artifacts/mandatory-sql-tests/raw

"""
MIDDLE = """      - name: storage reserve
        run: echo storage

"""
PREFIX = "name: fixture\n\njobs:\n  validate:\n    steps:\n"
TAIL = """  unrelated:
    steps:
      - name: manifest
        run: echo unrelated
      - name: mandatory sql
        run: echo unrelated
"""
METHOD = "test_rejects_production_manifest_gate_after_full_dotnet_test"


class KubernetesWorkflowMutationTests(unittest.TestCase):
    def mutate(self, source: str) -> str:
        with tempfile.TemporaryDirectory(prefix="workflow-mutation-") as directory:
            root = Path(directory)
            path = root / "workflow.yml"
            path.write_text(source, encoding="utf-8", newline="\n")
            contracts.KubernetesProductionContractTests.swap_workflow_steps_once(
                root, "workflow.yml", "validate", "manifest", "mandatory sql"
            )
            return path.read_text(encoding="utf-8")

    def assert_rejected_without_change(self, source: str) -> None:
        with tempfile.TemporaryDirectory(prefix="workflow-mutation-reject-") as directory:
            root = Path(directory)
            path = root / "workflow.yml"
            original = source.encode("utf-8")
            path.write_bytes(original)
            with self.assertRaisesRegex(AssertionError, "Mutation precondition failed"):
                contracts.KubernetesProductionContractTests.swap_workflow_steps_once(
                    root, "workflow.yml", "validate", "manifest", "mandatory sql"
                )
            self.assertEqual(original, path.read_bytes())

    def test_swaps_whole_steps_despite_argument_drift_and_preserves_other_bytes(self) -> None:
        for extra in ("", '          --logger "console;verbosity=minimal"\n', '          --new-flag "literal spaces & symbols"\n'):
            with self.subTest(extra=extra):
                second = SECOND.replace("          dotnet test --logger trx\n", "          dotnet test --logger trx\n" + extra)
                source = PREFIX + FIRST + MIDDLE + second + TAIL
                self.assertEqual(PREFIX + second + MIDDLE + FIRST + TAIL, self.mutate(source))

    def test_missing_or_duplicate_mapping_job_and_step_fail_before_write(self) -> None:
        source = PREFIX + FIRST + MIDDLE + SECOND + TAIL
        cases = (
            source.replace("jobs:\n", "jobs-disabled:\n", 1),
            source + "\njobs:\n",
            source.replace("  validate:\n", "  other:\n", 1),
            source + "  validate:\n    steps: []\n",
            source.replace(FIRST, "", 1),
            source.replace(SECOND, "", 1),
            source.replace(FIRST, FIRST + FIRST, 1),
            source.replace(SECOND, SECOND + SECOND, 1),
        )
        for index, candidate in enumerate(cases):
            with self.subTest(case=index):
                self.assert_rejected_without_change(candidate)

    def test_reversed_and_cross_job_steps_cannot_be_used(self) -> None:
        cases = (
            PREFIX + SECOND + MIDDLE + FIRST + TAIL,
            PREFIX + FIRST + MIDDLE + TAIL,
            PREFIX + MIDDLE + SECOND + TAIL,
        )
        for index, source in enumerate(cases):
            with self.subTest(case=index):
                self.assert_rejected_without_change(source)

    def test_last_step_stops_at_job_or_top_level_boundary(self) -> None:
        for tail in (TAIL, "permissions:\n  contents: read\n", ""):
            with self.subTest(tail=tail):
                self.assertEqual(PREFIX + SECOND + FIRST + tail, self.mutate(PREFIX + FIRST + SECOND + tail))

    @staticmethod
    def run_inherited_mutation() -> unittest.TestResult:
        result = unittest.TestResult()
        contracts.KubernetesProductionContractTests(METHOD).run(result)
        return result

    def test_repaired_repository_mutation_reaches_actual_validator(self) -> None:
        with mock.patch.object(contracts.kubernetes_contract, "validate", wraps=contracts.kubernetes_contract.validate) as validate:
            result = self.run_inherited_mutation()
        validate.assert_called_once()
        self.assertEqual(1, result.testsRun)
        self.assertFalse(result.failures, result.failures)
        self.assertFalse(result.errors, result.errors)
        self.assertFalse(result.skipped)

    def test_bypassing_only_real_order_comparison_is_detected(self) -> None:
        validator = contracts.kubernetes_contract
        original = validator.require_before
        bypasses = []

        def skip_selected_order(source, first, second, context):
            if (first, second) == (validator.KUBERNETES_GATE_COMMAND, validator.FULL_DOTNET_TEST_STEP):
                bypasses.append((first, second))
                return
            return original(source, first, second, context)

        with mock.patch.object(validator, "require_before", side_effect=skip_selected_order):
            result = self.run_inherited_mutation()
        self.assertEqual(1, len(bypasses))
        self.assertEqual(1, result.testsRun)
        self.assertFalse(result.errors, result.errors)
        self.assertFalse(result.skipped)
        self.assertEqual(1, len(result.failures), result.failures)
        self.assertIn("ValueError not raised", result.failures[0][1])

    def test_unrelated_validator_error_does_not_satisfy_inherited_assertion(self) -> None:
        with mock.patch.object(contracts.kubernetes_contract, "validate", side_effect=ValueError("unrelated failure")) as validate:
            result = self.run_inherited_mutation()
        validate.assert_called_once()
        self.assertEqual(1, result.testsRun)
        self.assertFalse(result.errors, result.errors)
        self.assertFalse(result.skipped)
        self.assertEqual(1, len(result.failures), result.failures)
        self.assertIn("does not match", result.failures[0][1])


if __name__ == "__main__":
    unittest.main()
