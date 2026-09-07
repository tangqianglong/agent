#!/usr/bin/env python3
"""Fail-closed contract for restricted-workspace materialization metrics and alerts."""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/restricted-workspace-materialization-alert-policy.json"
DIAGNOSTICS_PATH = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
MANAGER_PATH = "src/CodingAgent.Infrastructure/Workspaces/WorkspaceManager.cs"
UNIT_TEST_PATH = "tests/CodingAgent.UnitTests/WorkspaceManagerTests.cs"
HISTOGRAM_TEST_PATH = "tests/CodingAgent.UnitTests/WorkspaceMaterializationHistogramAdviceTests.cs"
INTEGRATION_TEST_PATH = "tests/CodingAgent.IntegrationTests/ObservabilityTests.cs"
OBSERVABILITY_README_PATH = "deploy/observability/README.md"
ROOT_README_PATH = "README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_PATH = "docs/production-deployment.md"
REFERENCE_REVIEW_PATH = "docs/production-agent-reference-review.md"
COMPARISON_PATH = "docs/github-agent-comparison.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
COMMAND = "python3 tools/ci/validate_restricted_workspace_materialization_observability_policy.py ."
RUNBOOK = "docs/operations-runbook.md#round-320-restricted-workspace-materialization-alert-response"
ATTRIBUTES = ["mode", "outcome", "reason"]


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    return (root / relative).read_text(encoding="utf-8")


def reject_duplicate_members(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            fail(f"duplicate JSON member: {key}")
        result[key] = value
    return result


def load_policy(root: Path) -> dict[str, Any]:
    return json.loads(read(root, POLICY_PATH), object_pairs_hook=reject_duplicate_members)


def equal(actual: Any, expected: Any, label: str) -> None:
    if actual != expected:
        fail(f"{label} mismatch: expected {expected!r}, got {actual!r}")


def exact_keys(value: dict[str, Any], expected: set[str], label: str) -> None:
    if set(value) != expected:
        fail(f"{label} keys mismatch: expected {sorted(expected)!r}, got {sorted(value)!r}")


def require(source: str, fragment: str, label: str) -> None:
    if fragment not in source:
        fail(f"{label} missing {fragment!r}")


def compact(source: str) -> str:
    return "".join(source.split())


def validate(root: Path) -> None:
    policy = load_policy(root)
    exact_keys(
        policy,
        {
            "schema",
            "policyId",
            "reviewedAsOf",
            "scope",
            "pipeline",
            "dimensionAllowlist",
            "instruments",
            "alerts",
            "interpretationConstraints",
        },
        "policy",
    )
    equal(
        (policy["schema"], policy["policyId"], policy["reviewedAsOf"]),
        (
            "coding-agent-restricted-workspace-materialization-observability-policy/v1",
            "restricted-workspace-materialization",
            "2026-09-04",
        ),
        "identity",
    )
    equal(
        policy["scope"],
        {"meterName": "CodingAgent", "meterVersion": "1.0.0", "processRoles": ["Worker"]},
        "scope",
    )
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
    equal(
        policy["dimensionAllowlist"],
        {
            "mode": ["legacy", "durable"],
            "outcomeReason": [
                {"outcome": "completed", "reasons": ["none"]},
                {"outcome": "cancelled", "reasons": ["cancelled"]},
                {
                    "outcome": "rejected",
                    "reasons": [
                        "tree-entry-limit",
                        "file-count-limit",
                        "file-byte-limit",
                        "total-byte-limit",
                        "reparse-point",
                        "source-containment",
                        "security-boundary",
                    ],
                },
                {
                    "outcome": "failed",
                    "reasons": ["enumeration-failure", "io-failure", "unexpected"],
                },
            ],
        },
        "dimension allowlist",
    )

    expected_instruments = [
        ("coding_agent.restricted_workspace.materialization.attempts", "counter", "{attempt}", None),
        (
            "coding_agent.restricted_workspace.materialization.duration",
            "histogram",
            "s",
            [0, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 900],
        ),
        (
            "coding_agent.restricted_workspace.materialization.entries_observed",
            "histogram",
            "{entry}",
            [0, 1, 10, 100, 1000, 10000, 50000, 100000, 250000],
        ),
        (
            "coding_agent.restricted_workspace.materialization.files_observed",
            "histogram",
            "{file}",
            [0, 1, 10, 100, 1000, 10000, 50000, 100000],
        ),
        (
            "coding_agent.restricted_workspace.materialization.bytes_completed",
            "histogram",
            "By",
            [0, 4096, 65536, 1048576, 16777216, 67108864, 268435456, 512000000, 1000000000, 5000000000],
        ),
    ]
    equal(len(policy["instruments"]), len(expected_instruments), "instrument count")
    for item, expected in zip(policy["instruments"], expected_instruments, strict=True):
        exact_keys(
            item,
            {"name", "kind", "unit", "allowedAttributes", "histogramBucketBoundaries", "semantics"},
            f"instrument {expected[0]}",
        )
        equal(
            (item["name"], item["kind"], item["unit"], item["histogramBucketBoundaries"]),
            expected,
            f"instrument {expected[0]}",
        )
        equal(item["allowedAttributes"], ATTRIBUTES, f"instrument {expected[0]} attributes")
        require(item["semantics"], "observation only", f"instrument {expected[0]} semantics")

    expected_alerts = [
        (
            "restricted-workspace-materialization-operational-failure",
            "critical",
            "attempts-increase-with-outcome-failed-greater-than-zero",
            300,
        ),
        (
            "restricted-workspace-materialization-security-rejection",
            "warning",
            "attempts-increase-with-outcome-rejected-and-reason-reparse-point-or-source-containment-or-security-boundary-greater-than-zero",
            300,
        ),
        (
            "restricted-workspace-materialization-capacity-rejection",
            "warning",
            "attempts-increase-with-outcome-rejected-and-reason-tree-entry-limit-or-file-count-limit-or-file-byte-limit-or-total-byte-limit-greater-than-zero",
            900,
        ),
        (
            "restricted-workspace-materialization-duration",
            "critical",
            "completed-duration-p99-greater-than-600s",
            900,
        ),
        (
            "restricted-workspace-materialization-resource-shape",
            "warning",
            "completed-p99-entries-greater-than-100000-or-files-greater-than-50000-or-bytes-greater-than-1000000000",
            900,
        ),
    ]
    equal(len(policy["alerts"]), len(expected_alerts), "alert count")
    for alert, expected in zip(policy["alerts"], expected_alerts, strict=True):
        exact_keys(
            alert,
            {"id", "severity", "condition", "evaluationWindowSeconds", "onMissingTelemetry", "runbook"},
            f"alert {expected[0]}",
        )
        equal(
            (alert["id"], alert["severity"], alert["condition"], alert["evaluationWindowSeconds"]),
            expected,
            f"alert {expected[0]}",
        )
        equal(alert["onMissingTelemetry"], "not-healthy", f"alert {expected[0]} missing telemetry")
        equal(alert["runbook"], RUNBOOK, f"alert {expected[0]} runbook")

    constraints = " ".join(policy["interpretationConstraints"])
    equal(len(policy["interpretationConstraints"]), 8, "constraint count")
    for phrase in (
        "Replay tuple",
        "exact cumulative OTLP identities",
        "explicit histogram boundaries",
        "bytes_completed",
        "exact allowed outcome/reason tuples",
        "hostile metric observer",
        "ManualRecovery",
        "free-form attributes",
        "non-finite or negative",
        "pipeline heartbeat",
        "independent notification route",
    ):
        require(constraints, phrase, "interpretation constraints")

    diagnostics = read(root, DIAGNOSTICS_PATH)
    for fragment in (
        "public const string RestrictedWorkspaceMaterializationAttemptMetricName =",
        "public const string RestrictedWorkspaceMaterializationDurationMetricName =",
        "public const string RestrictedWorkspaceMaterializationEntriesMetricName =",
        "public const string RestrictedWorkspaceMaterializationFilesMetricName =",
        "public const string RestrictedWorkspaceMaterializationBytesMetricName =",
        "public static bool TryRecordRestrictedWorkspaceMaterialization(",
        '{ "mode", mode }',
        '{ "outcome", outcome }',
        '{ "reason", reason }',
        "double.IsFinite(durationSeconds)",
        "durationSeconds < 0",
        "entriesObserved < 0",
        "filesObserved < 0",
        "bytesCompleted < 0",
        "Workspace cleanup, durable custody, and the original failure remain authoritative.",
    ):
        require(diagnostics, fragment, "failure-isolated materialization diagnostics")
    compact_diagnostics = compact(diagnostics)
    for boundaries in (
        "[0,0.05,0.1,0.25,0.5,1,2.5,5,10,30,60,120,300,600,900]",
        "[0,1,10,100,1_000,10_000,50_000,100_000,250_000]",
        "[0,1,10,100,1_000,10_000,50_000,100_000]",
        "[0,4_096,65_536,1_048_576,16_777_216,67_108_864,268_435_456,512_000_000,1_000_000_000,5_000_000_000]",
    ):
        require(compact_diagnostics, boundaries, "histogram advice")
    equal(diagnostics.count("RestrictedWorkspaceMaterializationAttempts.Add("), 1, "attempt publication boundary")
    for instrument in (
        "RestrictedWorkspaceMaterializationDurationSeconds",
        "RestrictedWorkspaceMaterializationEntriesObserved",
        "RestrictedWorkspaceMaterializationFilesObserved",
        "RestrictedWorkspaceMaterializationBytesCompleted",
    ):
        equal(diagnostics.count(f"{instrument}.Record("), 1, f"{instrument} publication boundary")
    wrapper_start = diagnostics.index("public static bool TryRecordRestrictedWorkspaceMaterialization(")
    wrapper_end = diagnostics.index("public static bool", wrapper_start + 20)
    wrapper = diagnostics[wrapper_start:wrapper_end]
    for forbidden in (
        '"project"',
        '"run"',
        '"attempt"',
        '"workspace"',
        '"tenant"',
        '"principal"',
        '"path"',
        '"file"',
        '"exception"',
        '"message"',
        '"lease_owner"',
        '"fencing"',
    ):
        if forbidden in wrapper:
            fail(f"materialization wrapper contains forbidden attribute {forbidden}")
    stable = diagnostics[
        diagnostics.index("private static bool IsStableRestrictedWorkspaceMaterialization(") :
        diagnostics.index("private static bool IsStableSqlDeadlockComponent", wrapper_start)
    ]
    for fragment in (
        'mode is not ("legacy" or "durable")',
        '("completed", "none")',
        '("cancelled", "cancelled")',
        '"tree-entry-limit"',
        '"file-count-limit"',
        '"file-byte-limit"',
        '"total-byte-limit"',
        '"reparse-point"',
        '"source-containment"',
        '"security-boundary"',
        '"enumeration-failure"',
        '"io-failure"',
        '"unexpected"',
    ):
        require(stable, fragment, "stable materialization tuple allowlist")

    manager = read(root, MANAGER_PATH)
    require(manager, "AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization(", "workspace manager wrapper call")
    equal(manager.count("AgentDiagnostics.TryRecordRestrictedWorkspaceMaterialization("), 1, "workspace manager wrapper call count")
    for public_instrument in (
        "RestrictedWorkspaceMaterializationAttempts.Add(",
        "RestrictedWorkspaceMaterializationDurationSeconds.Record(",
        "RestrictedWorkspaceMaterializationEntriesObserved.Record(",
        "RestrictedWorkspaceMaterializationFilesObserved.Record(",
        "RestrictedWorkspaceMaterializationBytesCompleted.Record(",
    ):
        if public_instrument in manager:
            fail(f"workspace manager bypasses failure-isolated wrapper with {public_instrument}")
    for fragment in (
        'RecordRestrictedWorkspaceMaterialization(\n                telemetryMode,\n                "cancelled",\n                "cancelled"',
        "ClassifyRestrictedWorkspaceMaterializationFailure(exception)",
        'RecordRestrictedWorkspaceMaterialization(\n            telemetryMode,\n            "completed",\n            "none"',
        'return ("rejected", "tree-entry-limit")',
        'return ("rejected", "file-count-limit")',
        'return ("rejected", "file-byte-limit")',
        'return ("rejected", "total-byte-limit")',
        'return ("failed", "enumeration-failure")',
        'return ("failed", "io-failure")',
        'return ("rejected", "reparse-point")',
        'return ("rejected", "source-containment")',
        'return ("rejected", "security-boundary")',
        'return ("failed", "unexpected")',
    ):
        require(manager, fragment.replace("\\n", "\n"), "workspace terminal classification")

    unit_tests = read(root, UNIT_TEST_PATH)
    for fragment in (
        "RestrictedWorkspaceMaterializationMetrics_RejectUnknownDimensionsAndInvalidValues",
        "RestrictedWorkspaceMaterializationFailureClassification_UsesStableBoundedReasons",
        "CreateIsolatedWorkspace_RecordsCompletedResourceMetricsWithoutPayloadTags",
        "CreateIsolatedWorkspace_RecordsFileByteLimitRejectionAndCompletedBytesOnly",
        "DurableAcquire_RecordsDurableMaterializationMode",
        "CreateIsolatedWorkspace_HostileMetricListenerCannotReplaceFailureOrCleanup",
    ):
        require(unit_tests, fragment, "workspace materialization regression tests")
    histogram_tests = read(root, HISTOGRAM_TEST_PATH)
    for fragment in (
        "Histograms_DeclareBoundedProductionScaleBuckets",
        "HistogramBuckets_AreStrictlyIncreasingAndCoverConfiguredProductionLimits",
    ):
        require(histogram_tests, fragment, "workspace histogram regression tests")
    integration_tests = read(root, INTEGRATION_TEST_PATH)
    require(
        integration_tests,
        "WorkspaceMaterializationHistogramAdvice_IsAppliedByConfiguredSdk",
        "configured SDK histogram regression",
    )

    for relative in (
        OBSERVABILITY_README_PATH,
        ROOT_README_PATH,
        RUNBOOK_PATH,
        DEPLOYMENT_PATH,
        REFERENCE_REVIEW_PATH,
        COMPARISON_PATH,
    ):
        source = read(root, relative)
        require(source, "restricted-workspace-materialization-alert-policy.json", relative)
        require(source, "repository/local contract passed; live production acceptance pending", relative)
    require(read(root, OBSERVABILITY_README_PATH), "completed-duration-p99-greater-than-600s", OBSERVABILITY_README_PATH)
    require(read(root, RUNBOOK_PATH), "bytes_completed", RUNBOOK_PATH)
    require(read(root, DEPLOYMENT_PATH), "collector/backend", DEPLOYMENT_PATH)
    require(read(root, REFERENCE_REVIEW_PATH), "OpenTelemetry Metrics SDK", REFERENCE_REVIEW_PATH)
    require(read(root, COMPARISON_PATH), "Prometheus", COMPARISON_PATH)

    for workflow in WORKFLOWS:
        source = read(root, workflow)
        equal(source.count(COMMAND), 1, f"{workflow} materialization observability gate")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).resolve())
    except (OSError, ValueError, json.JSONDecodeError) as exception:
        print(f"restricted workspace materialization observability policy validation failed: {exception}", file=sys.stderr)
        return 1
    print("restricted workspace materialization observability policy validation passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
