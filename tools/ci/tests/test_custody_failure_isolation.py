"""Workflow-contract models only; these do not execute a GitHub-hosted runner."""

import ast
import itertools
import pathlib
import re
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[3]
MANDATORY = "Run all tests with mandatory SQL integration"
STORAGE = "Check CI storage reserve after mandatory SQL tests"
CUSTODY = "Run protected Linux evaluation artifact custody tests"
FALLBACK = "Run failure-path Linux evaluation artifact custody tests"
UPLOAD = "Upload protected Linux evaluation artifact custody evidence"
GATE = "Test protected custody failure-isolation contract"
EXPECTED = "failure() && !cancelled() && (steps.mandatory_sql_tests.outcome == 'success' || steps.mandatory_sql_tests.outcome == 'failure') && steps.ci_storage_after_mandatory_sql.outcome == 'success' && steps.protected_custody_tests.outcome == 'skipped'"
STATES = ("success", "failure", "skipped", "cancelled")


def model_condition(expression, *, mandatory, storage, original, cancelled, prior_failure):
    """Evaluate only the boolean subset used here, including GitHub's default success guard.

    No eval, YAML execution, external service, or production-acceptance claim.
    Unknown syntax is rejected rather than treated as a passing condition.
    """
    if expression is None:
        return not cancelled and not prior_failure
    expression = expression.strip()
    if expression.startswith("${{") and expression.endswith("}}"):
        expression = expression[3:-2].strip()
    has_status = bool(re.search(r"\b(?:success|failure|cancelled|always)\(\)", expression))
    for old, new in (
        ("steps.mandatory_sql_tests.outcome", repr(mandatory)),
        ("steps.ci_storage_after_mandatory_sql.outcome", repr(storage)),
        ("steps.protected_custody_tests.outcome", repr(original)),
        ("cancelled()", repr(cancelled)),
        ("success()", repr(not cancelled and not prior_failure)),
        ("failure()", repr(prior_failure)),
        ("always()", "True"),
        ("&&", " and "), ("||", " or "), ("!", " not "),
    ):
        expression = expression.replace(old, new)

    def visit(node):
        if isinstance(node, ast.Constant) and type(node.value) in (str, bool):
            return node.value
        if isinstance(node, ast.UnaryOp) and isinstance(node.op, ast.Not):
            return not visit(node.operand)
        if isinstance(node, ast.BoolOp) and isinstance(node.op, (ast.And, ast.Or)):
            values = [visit(value) for value in node.values]
            return all(values) if isinstance(node.op, ast.And) else any(values)
        if isinstance(node, ast.Compare) and len(node.ops) == 1 and isinstance(node.ops[0], ast.Eq):
            return visit(node.left) == visit(node.comparators[0])
        raise ValueError("unsupported workflow condition model syntax")

    result = visit(ast.parse(expression.strip(), mode="eval").body)
    return bool(result) and (has_status or (not cancelled and not prior_failure))


class CustodyFailureIsolationWorkflowTests(unittest.TestCase):
    def setUp(self):
        workflow = (ROOT / ".github/workflows/production-ci.yml").read_text(encoding="utf-8")
        self.job = workflow.split("  test-build-scan:\n", 1)[1].split("\n  codeql-analysis:", 1)[0]

    def step(self, name):
        marker = "      - name: " + name + "\n"
        self.assertEqual(1, self.job.count(marker), name)
        return self.job.split(marker, 1)[1].split("\n      - name:", 1)[0]

    def condition(self):
        matches = re.findall(r"^        if: (.+)$", self.step(FALLBACK), flags=re.MULTILINE)
        self.assertLessEqual(len(matches), 1)
        return matches[0] if matches else None

    def admitted(self, mandatory="failure", storage="success", cancelled=False, prior_failure=True, original="skipped"):
        return model_condition(self.condition(), mandatory=mandatory, storage=storage,
                               cancelled=cancelled, prior_failure=prior_failure, original=original)

    def test_regression_gate_is_mandatory_before_restore(self):
        step = self.step(GATE)
        self.assertIn("run: python3 -m unittest tools.ci.tests.test_custody_failure_isolation\n", step)
        self.assertNotIn("continue-on-error", step)
        self.assertNotIn("if:", step)
        self.assertLess(self.job.index(GATE), self.job.index("Check CI storage reserve before restore"))

    def test_explicit_status_guard_and_outcome_identity_are_pinned(self):
        self.assertEqual("${{ " + EXPECTED + " }}", self.condition())
        self.assertEqual(1, self.job.count("id: ci_storage_after_mandatory_sql\n"))
        self.assertIn("id: ci_storage_after_mandatory_sql\n", self.step(STORAGE))
        self.assertNotIn("continue-on-error", self.step(STORAGE))
        self.assertEqual(1, self.job.count("id: protected_custody_tests\n"))
        self.assertIn("id: protected_custody_tests\n", self.step(CUSTODY))

    def test_all_outcome_and_cancellation_combinations_follow_the_admission_contract(self):
        for mandatory, storage, original, cancelled, prior_failure in itertools.product(STATES, STATES, STATES, (False, True), (False, True)):
            with self.subTest(mandatory=mandatory, storage=storage, original=original, cancelled=cancelled, prior_failure=prior_failure):
                expected = prior_failure and not cancelled and mandatory in ("success", "failure") and storage == "success" and original == "skipped"
                self.assertEqual(expected, self.admitted(mandatory, storage, cancelled, prior_failure, original))

    def test_completed_mandatory_failure_no_longer_suppresses_independent_custody(self):
        self.assertTrue(self.admitted())

    def test_diagnostic_failure_does_not_suppress_custody_when_admitted(self):
        self.assertTrue(self.admitted(mandatory="success", prior_failure=True))

    def test_storage_failure_skipped_or_cancelled_never_admits_custody(self):
        for storage in ("failure", "skipped", "cancelled"):
            with self.subTest(storage=storage):
                self.assertFalse(self.admitted(storage=storage))

    def test_workflow_cancellation_never_admits_custody(self):
        self.assertFalse(self.admitted(cancelled=True))

    def test_unexecuted_or_cancelled_mandatory_test_never_admits_custody(self):
        for mandatory in ("skipped", "cancelled"):
            with self.subTest(mandatory=mandatory):
                self.assertFalse(self.admitted(mandatory=mandatory))

    def test_original_mandatory_command_failure_and_audit_remain_enforced(self):
        step = self.step(MANDATORY)
        self.assertIn('CODING_AGENT_REQUIRE_SQL_TESTS: "true"', step)
        self.assertIn("dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo", step)
        for forbidden in ("--filter", "continue-on-error", "if:", "||", "exit 0"):
            self.assertNotIn(forbidden, step)
        self.assertIn("--vulnerable --include-transitive --format json", self.step("Audit NuGet vulnerabilities"))

    def test_custody_command_filter_and_failure_propagation_are_unchanged(self):
        step = self.step(CUSTODY)
        command = " ".join(re.findall(r"^          (.*)$", step.split("        run: >-\n", 1)[1], flags=re.MULTILINE))
        command = re.sub(r"\s+", " ", command).strip()
        self.assertEqual('dotnet test tests/CodingAgent.IntegrationTests/CodingAgent.IntegrationTests.csproj --configuration Release --no-build --no-restore --nologo --filter "FullyQualifiedName~EvaluationCommandTests" --logger "console;verbosity=minimal" --logger "trx;LogFileName=evaluation-artifact-custody.trx" --results-directory artifacts/evaluation-artifact-custody', command)
        self.assertNotIn("continue-on-error", step)
        self.assertNotIn("||", command)
        self.assertNotIn("if:", step)
        fallback = self.step(FALLBACK)
        alternate = " ".join(re.findall(r"^          (.*)$", fallback.split("        run: >-\n", 1)[1], flags=re.MULTILINE))
        self.assertEqual(command, re.sub(r"\s+", " ", alternate).strip())
        self.assertNotIn("continue-on-error", fallback)
        self.assertNotIn("||", alternate)

    def test_original_success_failure_or_cancellation_never_retries(self):
        for original in ("success", "failure", "cancelled"):
            with self.subTest(original=original):
                self.assertFalse(self.admitted(original=original))

    def test_supplemental_execution_requires_prior_job_failure(self):
        self.assertFalse(self.admitted(prior_failure=False))

    def test_upload_remains_always_and_missing_evidence_remains_an_error(self):
        step = self.step(UPLOAD)
        for required in ("if: always()", "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a", "path: artifacts/evaluation-artifact-custody/evaluation-artifact-custody.trx", "if-no-files-found: error", "include-hidden-files: false", "overwrite: false", "retention-days: 14"):
            self.assertIn(required, step)
        self.assertNotIn("continue-on-error", step)
        self.assertIn("production-ci-evaluation-artifact-custody-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}", step)

    def test_ordering_diagnostics_and_downstream_release_guard_are_preserved(self):
        names = (MANDATORY, STORAGE, "Project mandatory test diagnostics without private payloads", "Upload mandatory test diagnostics", CUSTODY, FALLBACK, UPLOAD, "Check CI storage reserve before image builds", "Build immutable sandbox image for Docker acceptance")
        positions = [self.job.index("      - name: " + name + "\n") for name in names]
        self.assertEqual(sorted(positions), positions)
        for name in ("Check CI storage reserve before image builds", "Build immutable sandbox image for Docker acceptance"):
            self.assertNotIn("if:", self.step(name))
            self.assertNotIn("continue-on-error", self.step(name))
        self.assertIn("if: always() && steps.mandatory_test_diagnostics.outcome == 'success'", self.step("Upload mandatory test diagnostics"))


if __name__ == "__main__":
    unittest.main()
