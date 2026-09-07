#!/usr/bin/env python3
"""Fail-closed contract for run-recovery telemetry and authoritative snapshots."""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/run-recovery-alert-policy.json"
DIAGNOSTICS_PATH = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
MANAGER_PATH = "src/CodingAgent.Api/Jobs/AgentJobManager.cs"
TEST_PATH = "tests/CodingAgent.IntegrationTests/DurableRunAttemptLifecycleTests.cs"
OBSERVABILITY_TEST_PATH = "tests/CodingAgent.IntegrationTests/ObservabilityTests.cs"
COLLECTION_PATH = "tests/CodingAgent.IntegrationTests/JobRunCompletionTelemetryCollection.cs"
OBSERVABILITY_README_PATH = "deploy/observability/README.md"
ROOT_README_PATH = "README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_PATH = "docs/production-deployment.md"
REFERENCE_REVIEW_PATH = "docs/production-agent-reference-review.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
COMMAND = "python3 tools/ci/validate_run_recovery_observability_policy.py ."
RUNBOOK = "docs/operations-runbook.md#71-run-recovery-telemetry-and-authoritative-snapshots"
STATUSES = ["Succeeded", "Failed", "ManualRecovery", "Cancelled"]
STAGES = ["finalization", "terminal"]
REASONS = ["snapshot_persistence"]


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    return (root / relative).read_text(encoding="utf-8")


def equal(actual: Any, expected: Any, label: str) -> None:
    if actual != expected:
        fail(f"{label} mismatch: expected {expected!r}, got {actual!r}")


def exact_keys(value: dict[str, Any], expected: set[str], label: str) -> None:
    if set(value) != expected:
        fail(f"{label} keys mismatch: expected {sorted(expected)!r}, got {sorted(value)!r}")


def require(source: str, fragment: str, label: str) -> None:
    if fragment not in source:
        fail(f"{label} missing {fragment!r}")


def require_order(source: str, first: str, second: str, label: str) -> None:
    first_index = source.find(first)
    second_index = source.find(second)
    if first_index < 0 or second_index < 0 or first_index >= second_index:
        fail(f"{label} order mismatch")


def validate(root: Path) -> None:
    policy = json.loads(read(root, POLICY_PATH))
    exact_keys(
        policy,
        {
            "schema", "policyId", "reviewedAsOf", "scope", "pipeline",
            "statusAllowlist", "stageAllowlist", "reasonAllowlist",
            "instruments", "alerts", "interpretationConstraints",
        },
        "policy",
    )
    equal(
        (policy["schema"], policy["policyId"], policy["reviewedAsOf"]),
        ("coding-agent-run-recovery-observability-policy/v1", "run-recovery", "2026-09-01"),
        "identity",
    )
    equal(policy["scope"], {"meterName": "CodingAgent", "meterVersion": "1.0.0", "processRoles": ["Worker"]}, "scope")
    equal(
        policy["pipeline"],
        {
            "transport": "otlp-grpc-mtls",
            "metricExportIntervalSeconds": 60,
            "metricTemporality": "Cumulative",
            "backendMetricNameMappingRequired": True,
            "maximumTelemetrySilenceSeconds": 180,
            "silenceDisposition": "not-healthy",
        },
        "pipeline",
    )
    equal(policy["statusAllowlist"], STATUSES, "status allowlist")
    equal(policy["stageAllowlist"], STAGES, "stage allowlist")
    equal(policy["reasonAllowlist"], REASONS, "reason allowlist")

    expected_instruments = [
        ("coding_agent.run_finalization.recoveries", "counter", "{recovery}", ["target_status", "reason"]),
        ("coding_agent.run_attempt.snapshot_reconciliations", "counter", "{reconciliation}", ["status"]),
        ("coding_agent.run_attempt.snapshot_persistence_failures", "counter", "{failure}", ["stage", "status"]),
    ]
    equal(len(policy["instruments"]), 3, "instrument count")
    for item, expected in zip(policy["instruments"], expected_instruments, strict=True):
        exact_keys(item, {"name", "kind", "unit", "allowedAttributes", "semantics"}, f"instrument {expected[0]}")
        equal((item["name"], item["kind"], item["unit"], item["allowedAttributes"]), expected, f"instrument {expected[0]}")
        require(item["semantics"], "never", f"instrument {expected[0]} semantics")

    expected_alerts = [
        ("run-attempt-snapshot-persistence-failure", "critical", "snapshot-persistence-failure-delta-greater-than-0", 300),
        ("manual-recovery-observed", "critical", "run-finalization-recovery-delta-with-target-status-manualrecovery-greater-than-0", 300),
        ("run-finalization-recovery-persistent", "critical", "run-finalization-recovery-delta-greater-than-3", 900),
    ]
    equal(len(policy["alerts"]), 3, "alert count")
    for alert, expected in zip(policy["alerts"], expected_alerts, strict=True):
        exact_keys(alert, {"id", "severity", "condition", "evaluationWindowSeconds", "onMissingTelemetry", "runbook"}, f"alert {expected[0]}")
        equal((alert["id"], alert["severity"], alert["condition"], alert["evaluationWindowSeconds"]), expected, f"alert {expected[0]}")
        equal(alert["onMissingTelemetry"], "not-healthy", f"alert {expected[0]} missing telemetry")
        equal(alert["runbook"], RUNBOOK, f"alert {expected[0]} runbook")

    joined = " ".join(policy["interpretationConstraints"])
    equal(len(policy["interpretationConstraints"]), 6, "constraint count")
    for phrase in (
        "Durable RunAttempt state", "hostile observer", "Sibling", "free-form attributes",
        "fail closed", "pipeline heartbeat", "never authorize replay",
    ):
        require(joined, phrase, "interpretation constraints")

    diagnostics = read(root, DIAGNOSTICS_PATH)
    for fragment in (
        "public const string RunFinalizationRecoveryMetricName =",
        "public const string RunAttemptSnapshotReconciliationMetricName =",
        "public const string RunAttemptSnapshotPersistenceFailureMetricName =",
        "private static readonly Counter<long> RunFinalizationRecoveries =",
        "private static readonly Counter<long> RunAttemptSnapshotReconciliations =",
        "private static readonly Counter<long> RunAttemptSnapshotPersistenceFailures =",
        "public static bool TryRecordRunFinalizationRecovery(",
        "public static bool TryRecordRunAttemptSnapshotReconciliation(",
        "public static bool TryRecordRunAttemptSnapshotPersistenceFailure(",
        'reason is not (null or "snapshot_persistence")',
        'stage is not ("finalization" or "terminal")',
        '"ManualRecovery" => "ManualRecovery"',
    ):
        require(diagnostics, fragment, "failure-isolated run-recovery diagnostics")
    equal(diagnostics.count("RunFinalizationRecoveries.Add("), 2, "recovery publication branches")
    equal(diagnostics.count("RunAttemptSnapshotReconciliations.Add("), 1, "reconciliation publication boundary")
    equal(diagnostics.count("RunAttemptSnapshotPersistenceFailures.Add("), 1, "persistence-failure publication boundary")

    manager = read(root, MANAGER_PATH)
    for forbidden in (
        "AgentDiagnostics.RunFinalizationRecoveries",
        "AgentDiagnostics.RunAttemptSnapshotReconciliations",
        "AgentDiagnostics.RunAttemptSnapshotPersistenceFailures",
    ):
        if forbidden in manager:
            fail(f"manager bypasses run-recovery wrapper: {forbidden}")
    for fragment in (
        'TryRecordRunFinalizationRecovery(targetStatus.ToString())',
        'TryRecordRunAttemptSnapshotReconciliation(preparedRun.Status.ToString())',
        'TryRecordRunAttemptSnapshotPersistenceFailure("finalization", status.ToString())',
        'TryRecordRunFinalizationRecovery(status.ToString(), "snapshot_persistence")',
        'TryRecordRunAttemptSnapshotPersistenceFailure("terminal", status.ToString())',
        "throw new RunAttemptFinalizationSnapshotPersistenceException(",
        "throw new RunAttemptTerminalSnapshotPersistenceException(",
    ):
        require(manager, fragment, "manager run-recovery boundary")
    schedule = manager[manager.index("private async Task ScheduleRunFinalizationRecoveryAsync"):manager.index("private async Task ReconcileTerminalRunAttemptAsync")]
    require_order(schedule, "await PersistRunFinalizationSnapshotAsync(", "TryRecordRunFinalizationRecovery(targetStatus.ToString())", "recovery commit before telemetry")
    reconcile = manager[manager.index("private async Task ReconcileTerminalRunAttemptAsync"):manager.index("private async Task ScheduleDeveloperReceiptSigningRecoveryAsync")]
    require_order(reconcile, "await AppendTerminalProgressAsync(", "TryRecordRunAttemptSnapshotReconciliation(preparedRun.Status.ToString())", "reconciliation commit before telemetry")
    finalization_catch = manager[manager.index("private async ValueTask PersistRunFinalizationSnapshotAsync"):manager.index("private async ValueTask PersistTerminalSnapshotAsync")]
    require_order(finalization_catch, 'TryRecordRunAttemptSnapshotPersistenceFailure("finalization", status.ToString())', "throw new RunAttemptFinalizationSnapshotPersistenceException(", "stable finalization exception")
    require_order(finalization_catch, 'TryRecordRunFinalizationRecovery(status.ToString(), "snapshot_persistence")', "throw new RunAttemptFinalizationSnapshotPersistenceException(", "sibling recovery metric")

    tests = read(root, TEST_PATH)
    for fragment in (
        "FrozenSucceededTarget_HostileRecoveryObserversCannotBlockTakeoverOrReplayOrchestrator",
        "WorkspaceFinalizationFailure_HostileRecoveryObserverCannotBlockPersistedRecoverySnapshot",
        "ExistingTerminalRunAttempt_HostileReconciliationObserverCannotBlockCommittedSnapshot",
        "Assert.Equal(1, orchestrator.DurableCalls);",
        "Assert.Equal(1, Volatile.Read(ref persistenceFailureObservations));",
        "Assert.Equal(1, Volatile.Read(ref reconciliationObservations));",
        "Assert.Equal(1, Volatile.Read(ref observations));",
    ):
        require(tests, fragment, "hostile-listener regression")
    observable_tests = read(root, OBSERVABILITY_TEST_PATH)
    for fragment in (
        "RunRecoveryMetrics_RejectUnknownPersistenceStage",
        "RunRecoveryMetrics_RejectNonTerminalOrNonCanonicalStatus",
        "RunRecoveryMetrics_RejectUnknownRecoveryReason",
        '[InlineData("succeeded")]',
    ):
        require(observable_tests, fragment, "allowlist regression")
    require(read(root, COLLECTION_PATH), "DisableParallelization = true", "telemetry collection")

    for relative in (OBSERVABILITY_README_PATH, ROOT_README_PATH, RUNBOOK_PATH, DEPLOYMENT_PATH, REFERENCE_REVIEW_PATH):
        text = read(root, relative)
        require(text, "run-recovery-alert-policy.json", relative)
        require(text, "repository/local contract passed; live production acceptance pending", relative)
    for workflow in WORKFLOWS:
        text = read(root, workflow)
        equal(text.count(COMMAND), 1, f"{workflow} gate count")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).resolve())
    except (OSError, ValueError, json.JSONDecodeError) as exception:
        print(f"run-recovery observability policy validation failed: {exception}", file=sys.stderr)
        return 1
    print("run-recovery observability policy validation passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
