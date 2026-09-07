from __future__ import annotations
import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_sql_deadlock_observability_policy.py"
SPEC = importlib.util.spec_from_file_location("sql_deadlock_observability", VALIDATOR)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)

class SqlDeadlockObservabilityPolicyTests(unittest.TestCase):
    files = (
        "deploy/observability/sql-deadlock-retry-alert-policy.json",
        "deploy/observability/README.md",
        "docs/operations-runbook.md",
        "docs/production-deployment.md",
        "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
        "src/CodingAgent.Api/Journal/SqlServerDeadlockRetryPolicy.cs",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
    )

    def fixture(self, root: Path) -> None:
        for relative in self.files:
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, target)

    @staticmethod
    def policy(root: Path) -> dict:
        return json.loads((root / contract.POLICY_PATH).read_text(encoding="utf-8"))

    @staticmethod
    def save(root: Path, value: dict) -> None:
        (root / contract.POLICY_PATH).write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8", newline="\n")

    def reject_policy(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            value = self.policy(root)
            mutation(value)
            self.save(root, value)
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    def replace_and_reject(self, relative: str, old: str, new: str, message: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / relative
            source = path.read_text(encoding="utf-8")
            self.assertEqual(1, source.count(old))
            path.write_text(source.replace(old, new), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    def test_repository_contract(self) -> None:
        contract.validate(ROOT)

    def test_rejects_component_drift(self) -> None:
        self.reject_policy(lambda p: p["dimensions"]["component"].pop(), "dimensions")

    def test_rejects_dynamic_attribute(self) -> None:
        self.reject_policy(lambda p: p["instruments"][0]["allowedAttributes"].append("database"), "attributes")

    def test_rejects_noncritical_exhaustion(self) -> None:
        self.reject_policy(lambda p: p["alerts"][0].update(severity="warning"), "exhaustion alert")

    def test_rejects_missing_telemetry_as_healthy(self) -> None:
        self.reject_policy(lambda p: p["pipeline"].update(silenceDisposition="healthy"), "pipeline")

    def test_rejects_commit_retention_mapping_removal(self) -> None:
        self.replace_and_reject("src/CodingAgent.Api/Journal/SqlServerDeadlockRetryPolicy.cs", '=> "commit-retention-reaper"', '=> "commit-retention"', "retry component mapping")

    def test_rejects_failure_isolation_removal(self) -> None:
        self.replace_and_reject("src/CodingAgent.Application/Observability/AgentDiagnostics.cs", "TryRecordSqlDeadlockExhaustion", "RecordSqlDeadlockExhaustion", "AgentDiagnostics")

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.replace_and_reject(".github/workflows/production-ci.yml", contract.COMMAND, "python3 -c \"print('skip')\"", "production-ci")

    def test_rejects_release_gate_removal(self) -> None:
        self.replace_and_reject(".github/workflows/release-image.yml", contract.COMMAND, "python3 -c \"print('skip')\"", "release-image")

if __name__ == "__main__":
    unittest.main()
