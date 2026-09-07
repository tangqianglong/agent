from __future__ import annotations

import copy
import importlib.util
import json
import re
import subprocess
import sys
import tempfile
import unittest
import uuid
import xml.etree.ElementTree as ET
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / "tools/ci/export_mandatory_test_diagnostics.py"
WORKFLOW = ROOT / ".github/workflows/production-ci.yml"
NS = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
SECRET = "SECRET_FIXTURE_VALUE_DO_NOT_EXPORT"
SHA = "a" * 40


def fixture(assembly: str, outcomes: tuple[str, ...] = ("Passed", "Failed", "NotExecuted")) -> ET.Element:
    root = ET.Element(f"{{{NS}}}TestRun", id=str(uuid.UUID(int=100)), name=SECRET)
    results = ET.SubElement(root, f"{{{NS}}}Results")
    definitions = ET.SubElement(root, f"{{{NS}}}TestDefinitions")
    for i, outcome in enumerate(outcomes, 1):
        test_id, execution_id = str(uuid.UUID(int=i)), str(uuid.UUID(int=1000 + i))
        definition = ET.SubElement(definitions, f"{{{NS}}}UnitTest", id=test_id,
                                   name=SECRET, storage=f"/private/{SECRET}/{assembly.lower()}.dll")
        ET.SubElement(definition, f"{{{NS}}}Execution", id=execution_id)
        ET.SubElement(definition, f"{{{NS}}}TestMethod", codeBase=f"C:\\{SECRET}\\{assembly}.dll",
                      className=assembly + ".SqlSchemaTests", name=f"Check_{i}", adapterTypeName=SECRET)
        result = ET.SubElement(results, f"{{{NS}}}UnitTestResult", testId=test_id,
                               executionId=execution_id, testName=SECRET, outcome=outcome,
                               computerName=SECRET, relativeResultsDirectory=SECRET)
        output = ET.SubElement(result, f"{{{NS}}}Output")
        ET.SubElement(output, f"{{{NS}}}StdOut").text = SECRET
        ET.SubElement(output, f"{{{NS}}}ErrorInfo").text = SECRET
        ET.SubElement(result, f"{{{NS}}}ResultFiles").text = SECRET
    summary = ET.SubElement(root, f"{{{NS}}}ResultSummary",
                            outcome="Failed" if "Failed" in outcomes else "Completed")
    ET.SubElement(summary, f"{{{NS}}}Counters", total=str(len(outcomes)),
                  executed=str(sum(x != "NotExecuted" for x in outcomes)),
                  passed=str(outcomes.count("Passed")), failed=str(outcomes.count("Failed")),
                  notExecuted="0")  # VSTest 17.14.1 does not increment this for xUnit skips.
    ET.SubElement(summary, f"{{{NS}}}Output").text = SECRET
    return root


class MandatoryTestDiagnosticsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        spec = importlib.util.spec_from_file_location("mandatory_test_diagnostics", SCRIPT)
        assert spec is not None and spec.loader is not None
        cls.exporter = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.exporter)

    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.raw = self.root / "raw"
        self.raw.mkdir()
        self.unit = fixture("CodingAgent.UnitTests")
        self.integration = fixture("CodingAgent.IntegrationTests", ("Passed",))
        self.write_inputs()

    def write_inputs(self) -> None:
        (self.raw / "random-hostname-one.trx").write_bytes(ET.tostring(self.unit, encoding="utf-8", xml_declaration=True))
        (self.raw / "random-hostname-two.trx").write_bytes(ET.tostring(self.integration, encoding="utf-8", xml_declaration=True))

    def project(self) -> dict:
        return self.exporter.project_results(self.raw, SHA, "123456", "2")

    def reject(self, text: str = "") -> None:
        self.write_inputs()
        with self.assertRaises(self.exporter.DiagnosticError) as raised:
            self.project()
        self.assertNotIn(SECRET, str(raised.exception))
        if text:
            self.assertIn(text, str(raised.exception))

    def test_projects_failed_and_skipped_cases_without_exporting_private_channels(self) -> None:
        report = self.project()
        serialized = json.dumps(report)
        for value in (SECRET, "random-hostname", "codeBase", "storage", "computerName", "ErrorInfo", "StdOut", "testName"):
            self.assertNotIn(value, serialized)
        self.assertEqual("mandatory-test-diagnostics/v1", report["schema"])
        self.assertEqual("diagnostic-only; not production acceptance", report["purpose"])
        self.assertEqual({"headSha": SHA, "runId": "123456", "runAttempt": "2"}, report["sourceRun"])
        unit = next(x for x in report["projects"] if x["assembly"] == "CodingAgent.UnitTests")
        self.assertEqual("Failed", unit["runOutcome"])
        self.assertEqual({"total": 3, "passed": 1, "failed": 1, "notExecuted": 1}, unit["counts"])
        self.assertEqual(["Passed", "Failed", "NotExecuted"], [x["outcome"] for x in unit["results"]])
        self.assertEqual(64, len(unit["rawTrxSha256"]))
        self.assertGreater(unit["rawTrxBytes"], 0)

    def test_preserves_repeated_test_ids_and_result_multiplicity(self) -> None:
        results = self.unit.find(f"{{{NS}}}Results")
        definitions = self.unit.find(f"{{{NS}}}TestDefinitions")
        results[1].set("testId", results[0].get("testId"))
        definitions.remove(definitions[1])
        self.write_inputs()
        unit = next(x for x in self.project()["projects"] if x["assembly"] == "CodingAgent.UnitTests")
        self.assertEqual(3, len(unit["results"]))
        duplicates = [x for x in unit["results"] if x["methodName"] == "Check_1"]
        self.assertCountEqual(["Passed", "Failed"], [x["outcome"] for x in duplicates])

    def test_run_level_failure_is_not_changed_to_pass(self) -> None:
        self.integration.find(f"{{{NS}}}ResultSummary").set("outcome", "Failed")
        self.write_inputs()
        self.assertEqual("Failed", self.project()["projects"][0]["runOutcome"])

    def test_successful_runs_remain_diagnostics_not_acceptance(self) -> None:
        self.unit = fixture("CodingAgent.UnitTests", ("Passed",))
        self.write_inputs()
        self.assertEqual("diagnostic-only; not production acceptance", self.project()["purpose"])

    def test_rejects_missing_or_extra_trx(self) -> None:
        for count in (0, 1, 3):
            with self.subTest(count=count), tempfile.TemporaryDirectory() as raw:
                directory = Path(raw)
                for i in range(count):
                    (directory / f"{i}.trx").write_bytes(ET.tostring(self.unit))
                with self.assertRaises(self.exporter.DiagnosticError):
                    self.exporter.project_results(directory, SHA, "1", "1")

    def test_rejects_duplicate_assembly(self) -> None:
        self.integration = copy.deepcopy(self.unit)
        self.reject("assemblies")

    def test_rejects_foreign_assembly(self) -> None:
        self.integration = fixture("Foreign.Tests", ("Passed",))
        self.reject("assembly")

    def test_rejects_storage_codebase_disagreement(self) -> None:
        self.unit.find(f"{{{NS}}}TestDefinitions")[0].find(f"{{{NS}}}TestMethod").set("codeBase", "Other.dll")
        self.reject("assembly")

    def test_rejects_unsafe_or_wrong_namespace_identifiers(self) -> None:
        method = self.unit.find(f"{{{NS}}}TestDefinitions")[0].find(f"{{{NS}}}TestMethod")
        for key, values in (("name", (SECRET + "(password=value)", "Bad\nName", "", "A" * 513)),
                            ("className", ("Wrong.Tests", "CodingAgent.UnitTests.Bad<secret>", ""))):
            original = method.get(key)
            for value in values:
                with self.subTest(key=key, value=value):
                    method.set(key, value)
                    self.reject("identifier")
            method.set(key, original)

    def test_rejects_invalid_source_coordinates(self) -> None:
        for coordinates in (("A" * 40, "1", "1"), ("a" * 39, "1", "1"), (SHA, "0", "1"),
                            (SHA, "1", "0"), (SHA, "1", "01"), (SHA, SECRET, "1")):
            with self.subTest(coordinates=coordinates), self.assertRaises(self.exporter.DiagnosticError):
                self.exporter.project_results(self.raw, *coordinates)

    def test_rejects_unknown_result_id_or_invalid_guid(self) -> None:
        result = self.unit.find(f"{{{NS}}}Results")[0]
        for key, value in (("testId", str(uuid.UUID(int=9999))), ("testId", SECRET), ("executionId", SECRET)):
            original = result.get(key)
            result.set(key, value)
            self.reject()
            result.set(key, original)

    def test_rejects_duplicate_execution_ids(self) -> None:
        results = self.unit.find(f"{{{NS}}}Results")
        results[1].set("executionId", results[0].get("executionId"))
        self.reject("execution")

    def test_rejects_duplicate_definitions(self) -> None:
        definitions = self.unit.find(f"{{{NS}}}TestDefinitions")
        definitions.append(copy.deepcopy(definitions[0]))
        self.reject("definition")

    def test_rejects_unrepresented_definition(self) -> None:
        definitions = self.unit.find(f"{{{NS}}}TestDefinitions")
        extra = copy.deepcopy(definitions[0])
        extra.set("id", str(uuid.UUID(int=999)))
        definitions.append(extra)
        self.reject("definition")

    def test_rejects_unknown_outcome(self) -> None:
        self.unit.find(f"{{{NS}}}Results")[0].set("outcome", SECRET)
        self.reject("outcome")

    def test_rejects_missing_duplicate_or_inconsistent_counters(self) -> None:
        summary = self.unit.find(f"{{{NS}}}ResultSummary")
        counters = summary.find(f"{{{NS}}}Counters")
        for name, value in (("total", "2"), ("passed", "2"), ("failed", "0"), ("executed", "3"), ("total", SECRET)):
            original = counters.get(name)
            counters.set(name, value)
            self.reject("counters")
            counters.set(name, original)
        summary.append(copy.deepcopy(counters))
        self.reject("structure")
        summary.remove(counters)
        summary.remove(summary.find(f"{{{NS}}}Counters"))
        self.reject("structure")

    def test_rejects_completed_run_containing_failure(self) -> None:
        self.unit.find(f"{{{NS}}}ResultSummary").set("outcome", "Completed")
        self.reject("outcome")

    def test_rejects_zero_results(self) -> None:
        self.unit = fixture("CodingAgent.UnitTests", ())
        self.reject("results")

    def test_rejects_wrong_namespace_and_duplicate_result_sections(self) -> None:
        self.unit.tag = "TestRun"
        self.reject("structure")
        self.unit.tag = f"{{{NS}}}TestRun"
        self.unit.append(copy.deepcopy(self.unit.find(f"{{{NS}}}Results")))
        self.reject("structure")

    def test_rejects_unrecognized_result_nodes(self) -> None:
        ET.SubElement(self.unit.find(f"{{{NS}}}Results"), f"{{{NS}}}GenericTestResult")
        self.reject("structure")

    def test_rejects_malformed_xml_entities_and_non_utf8(self) -> None:
        for raw in (b"<", b'<!DOCTYPE TestRun [<!ENTITY x "' + SECRET.encode() + b'">]><TestRun/>',
                    ET.tostring(self.unit, encoding="utf-16")):
            with self.subTest(raw=raw[:40]):
                (self.raw / "random-hostname-one.trx").write_bytes(raw)
                with self.assertRaises(self.exporter.DiagnosticError) as raised:
                    self.project()
                self.assertNotIn(SECRET, str(raised.exception))

    def test_accepts_utf8_bom_without_exporting_raw_xml(self) -> None:
        path = self.raw / "random-hostname-one.trx"
        path.write_bytes(b"\xef\xbb\xbf" + path.read_bytes())
        self.assertNotIn(SECRET, json.dumps(self.project()))

    def test_rejects_oversize_inputs_and_result_limits(self) -> None:
        for name, limit in (("MAX_TRX_BYTES", 32), ("MAX_RESULTS", 2)):
            with self.subTest(name=name), patch.object(self.exporter, name, limit):
                with self.assertRaises(self.exporter.DiagnosticError):
                    self.project()

    def test_rejects_xml_element_and_nesting_limits(self) -> None:
        for name, limit in (("MAX_XML_ELEMENTS", 4), ("MAX_XML_DEPTH", 2)):
            with self.subTest(name=name), patch.object(self.exporter, name, limit):
                with self.assertRaises(self.exporter.DiagnosticError):
                    self.project()

    def test_preserves_all_skipped_run_without_claiming_execution(self) -> None:
        self.unit = fixture("CodingAgent.UnitTests", ("NotExecuted", "NotExecuted"))
        self.write_inputs()
        unit = next(x for x in self.project()["projects"] if x["assembly"] == "CodingAgent.UnitTests")
        self.assertEqual({"total": 2, "passed": 0, "failed": 0, "notExecuted": 2}, unit["counts"])

    def test_ignores_unpublished_attachments_not_arbitrary_trx(self) -> None:
        attachment = self.raw / "private-attachments"
        attachment.mkdir()
        (attachment / "secret.txt").write_text(SECRET, encoding="utf-8")
        self.assertNotIn(SECRET, json.dumps(self.project()))
        (self.raw / "stale.TRX").write_bytes(ET.tostring(self.unit))
        with self.assertRaises(self.exporter.DiagnosticError):
            self.project()

    def test_rejects_directory_disguised_as_trx(self) -> None:
        path = self.raw / "random-hostname-one.trx"
        path.unlink()
        path.mkdir()
        with self.assertRaises(self.exporter.DiagnosticError):
            self.project()

    @unittest.skipIf(sys.platform == "win32", "Windows symlink creation requires host privilege; exercised on Linux CI")
    def test_rejects_symbolic_links_for_file_and_directory(self) -> None:
        path = self.raw / "random-hostname-one.trx"
        real = self.root / "source.trx"
        path.rename(real)
        path.symlink_to(real)
        with self.assertRaises(self.exporter.DiagnosticError):
            self.project()
        linked = self.root / "linked"
        linked.symlink_to(self.raw, target_is_directory=True)
        with self.assertRaises(self.exporter.DiagnosticError):
            self.exporter.project_results(linked, SHA, "1", "1")

    def invoke(self, output: Path) -> subprocess.CompletedProcess:
        return subprocess.run([sys.executable, "-B", str(SCRIPT), "--results-directory", str(self.raw),
                               "--output", str(output), "--head-sha", SHA, "--run-id", "123456",
                               "--run-attempt", "2"], capture_output=True, text=True, encoding="utf-8", check=False)

    def test_cli_keeps_failure_diagnostics_but_does_not_claim_test_success(self) -> None:
        output = self.root / "report.json"
        result = self.invoke(output)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(self.project(), json.loads(output.read_text(encoding="utf-8")))
        self.assertNotIn(SECRET, result.stdout + result.stderr)
        self.assertIn("not test success", result.stdout)

    def test_cli_rejects_missing_results_without_creating_report(self) -> None:
        (self.raw / "random-hostname-two.trx").unlink()
        output = self.root / "report.json"
        result = self.invoke(output)
        self.assertNotEqual(0, result.returncode)
        self.assertFalse(output.exists())
        self.assertNotIn(SECRET, result.stdout + result.stderr)

    def test_cli_rejects_report_inside_raw_directory(self) -> None:
        output = self.raw / "report.json"
        result = self.invoke(output)
        self.assertNotEqual(0, result.returncode)
        self.assertFalse(output.exists())

    def test_cli_never_overwrites_existing_report(self) -> None:
        output = self.root / "report.json"
        output.write_text("existing-user-content", encoding="utf-8")
        result = self.invoke(output)
        self.assertNotEqual(0, result.returncode)
        self.assertEqual("existing-user-content", output.read_text(encoding="utf-8"))


class MandatoryTestDiagnosticsWorkflowTests(unittest.TestCase):
    def steps(self) -> dict[str, str]:
        text = WORKFLOW.read_text(encoding="utf-8")
        job = text.split("  test-build-scan:\n", 1)[1].split("\n  codeql-analysis:\n", 1)[0]
        return {m.group(1): m.group(2) for m in re.finditer(
            r"(?ms)^      - name: ([^\n]+)\n(.*?)(?=^      - name: |\Z)", job)}

    def test_mandatory_solution_step_keeps_required_contract_and_records_trx(self) -> None:
        step = self.steps()["Run all tests with mandatory SQL integration"]
        self.assertIn('--logger trx', step)
        self.assertIn("id: mandatory_sql_tests", step)
        self.assertIn('CODING_AGENT_REQUIRE_SQL_TESTS: "true"', step)
        self.assertIn("CODING_AGENT_SQL_TEST_MASTER_CONNECTION:", step)
        self.assertIn("dotnet test CodingAgent.slnx --configuration Release --no-build --no-restore --nologo", step)
        self.assertIn('--logger "console;verbosity=minimal"', step)
        self.assertIn("--results-directory artifacts/mandatory-sql-tests/raw", step)
        for weakening in ("continue-on-error", "--filter", "||", "if:", "--force-evaluate", "LogFileName", "--blame"):
            self.assertNotIn(weakening, step)

    def test_export_is_run_after_failed_tests_with_immutable_run_coordinates(self) -> None:
        steps = self.steps()
        step = steps["Project mandatory test diagnostics without private payloads"]
        self.assertIn("id: mandatory_test_diagnostics", step)
        self.assertIn("if: always() && (steps.mandatory_sql_tests.outcome == 'success' || steps.mandatory_sql_tests.outcome == 'failure')", step)
        for required in ("python3 tools/ci/export_mandatory_test_diagnostics.py", "--results-directory artifacts/mandatory-sql-tests/raw",
                         "--output artifacts/mandatory-sql-tests/report.json", '--head-sha "${GITHUB_SHA}"',
                         '--run-id "${GITHUB_RUN_ID}"', '--run-attempt "${GITHUB_RUN_ATTEMPT}"'):
            self.assertIn(required, step)
        self.assertNotIn("continue-on-error", step)
        self.assertNotIn("${{", step.split("run: >-", 1)[1])
        self.assertNotIn("env:", step)
        self.assertLess(list(steps).index("Run all tests with mandatory SQL integration"), list(steps).index("Project mandatory test diagnostics without private payloads"))

    def test_upload_is_one_projected_file_only_and_never_overwrites(self) -> None:
        steps = self.steps()
        step = steps["Upload mandatory test diagnostics"]
        for required in ("if: always() && steps.mandatory_test_diagnostics.outcome == 'success'",
                         "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
                         "name: production-ci-mandatory-test-diagnostics-${{ github.sha }}-${{ github.run_id }}-${{ github.run_attempt }}",
                         "path: artifacts/mandatory-sql-tests/report.json", "if-no-files-found: error",
                         "include-hidden-files: false", "overwrite: false", "retention-days: 14"):
            self.assertIn(required, step)
        self.assertNotIn("/raw", step)
        self.assertNotIn("*.trx", step)
        self.assertLess(list(steps).index("Project mandatory test diagnostics without private payloads"), list(steps).index("Upload mandatory test diagnostics"))
        for other in steps.values():
            if "uses: actions/upload-artifact@" in other:
                paths = re.search(r"(?ms)^          path: (.*?)(?=^          [a-z-]+:|\Z)", other)
                self.assertIsNotNone(paths)
                self.assertNotRegex(paths.group(1), r"mandatory-sql-tests/(?:raw|\*|\s*$)")
                self.assertNotRegex(paths.group(1), r"(?m)^\s*artifacts/(?:\*{1,2}/?)*\s*$")

    def test_regressions_run_before_mandatory_tests_and_do_not_add_permissions(self) -> None:
        steps = self.steps()
        step = steps["Test mandatory diagnostic export boundaries"]
        self.assertIn("python3 -m unittest tools.ci.tests.test_mandatory_test_diagnostics", step)
        self.assertLess(list(steps).index("Test mandatory diagnostic export boundaries"), list(steps).index("Run all tests with mandatory SQL integration"))
        for name in ("Test mandatory diagnostic export boundaries", "Project mandatory test diagnostics without private payloads", "Upload mandatory test diagnostics"):
            self.assertNotIn("permissions:", steps[name])
            self.assertNotIn("continue-on-error", steps[name])


if __name__ == "__main__":
    unittest.main()
