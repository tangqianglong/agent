#!/usr/bin/env python3
"""Fail-closed contract for backend-neutral production observability alerts."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/sql-cleanup-dispatch-alert-policy.json"
README_PATH = "deploy/observability/README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
DIAGNOSTICS_PATH = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
PROVIDER_PATH = "src/CodingAgent.Api/Coordination/SqlServerProjectLockProvider.cs"
CONFIGMAP_PATH = "deploy/kubernetes/configmap.yaml"
WORKFLOWS = (
    ".github/workflows/production-ci.yml",
    ".github/workflows/release-image.yml",
)
VALIDATOR_COMMAND = "python3 tools/ci/validate_observability_alert_policy.py ."
RUNBOOK_TARGET = "docs/operations-runbook.md#48-sql-project-lock-cleanup-dispatch-pressure"
IN_USE = "coding_agent.sql_project_lock.cleanup_dispatch.in_use"
REJECTIONS = "coding_agent.sql_project_lock.cleanup_dispatch.rejections"
PHASES = ["release", "session-dispose"]
FORBIDDEN_DYNAMIC_ATTRIBUTES = {
    "project",
    "projectPath",
    "sourceIdentity",
    "job",
    "jobId",
    "session",
    "sessionId",
    "lockResource",
    "resource",
    "exception",
    "message",
}


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    path = root / relative
    if not path.is_file():
        fail(f"required observability-contract file is missing: {relative}")
    return path.read_text(encoding="utf-8")


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def require_exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    observed = set(value)
    if observed != expected:
        fail(
            f"{context} keys must be exactly {sorted(expected)}; observed {sorted(observed)}."
        )


def require_equal(observed: Any, expected: Any, context: str) -> None:
    if observed != expected:
        fail(f"{context} must be {expected!r}; observed {observed!r}.")


def parse_policy(root: Path) -> dict[str, Any]:
    source = read(root, POLICY_PATH)
    try:
        policy = json.loads(source)
    except (json.JSONDecodeError, UnicodeDecodeError) as error:
        fail(f"observability alert policy must be strict JSON: {error}")
    if not isinstance(policy, dict):
        fail("observability alert policy root must be an object.")
    return policy


def validate(root: Path) -> None:
    policy = parse_policy(root)
    require_exact_keys(
        policy,
        {
            "schema",
            "policyId",
            "reviewedAsOf",
            "scope",
            "pipeline",
            "instruments",
            "alerts",
            "interpretationConstraints",
        },
        "observability alert policy",
    )
    require_equal(policy["schema"], "coding-agent-observability-alert-policy/v1", "policy schema")
    require_equal(policy["policyId"], "sql-project-lock-cleanup-dispatch", "policy id")
    require_equal(policy["reviewedAsOf"], "2026-09-05", "policy review date")

    scope = policy["scope"]
    if not isinstance(scope, dict):
        fail("policy scope must be an object.")
    require_exact_keys(
        scope,
        {"meterName", "meterVersion", "processRole", "dispatcherCapacity"},
        "policy scope",
    )
    require_equal(scope["meterName"], "CodingAgent", "meter name")
    require_equal(scope["meterVersion"], "1.0.0", "meter version")
    require_equal(scope["processRole"], "Worker", "process role")
    require_equal(scope["dispatcherCapacity"], 64, "dispatcher capacity")

    pipeline = policy["pipeline"]
    if not isinstance(pipeline, dict):
        fail("policy pipeline must be an object.")
    require_exact_keys(
        pipeline,
        {
            "transport",
            "metricExportIntervalSeconds",
            "metricTemporality",
            "backendMetricNameMappingRequired",
            "maximumTelemetrySilenceSeconds",
            "silenceDisposition",
        },
        "policy pipeline",
    )
    require_equal(pipeline["transport"], "otlp-grpc-mtls", "telemetry transport")
    require_equal(pipeline["metricExportIntervalSeconds"], 60, "metric export interval")
    require_equal(pipeline["metricTemporality"], "Cumulative", "metric temporality")
    require_equal(pipeline["backendMetricNameMappingRequired"], True, "backend name mapping requirement")
    require_equal(pipeline["maximumTelemetrySilenceSeconds"], 180, "maximum telemetry silence")
    require_equal(pipeline["silenceDisposition"], "not-healthy", "telemetry silence disposition")

    instruments = policy["instruments"]
    if not isinstance(instruments, list) or len(instruments) != 2:
        fail("policy instruments must contain exactly the two reviewed instruments.")
    if not all(isinstance(item, dict) for item in instruments):
        fail("policy instrument entries must be objects.")
    by_name = {item.get("name"): item for item in instruments}
    if set(by_name) != {IN_USE, REJECTIONS}:
        fail("policy instrument identities must exactly match the reviewed OTLP names.")

    gauge = by_name[IN_USE]
    require_exact_keys(
        gauge,
        {"name", "kind", "unit", "allowedAttributes", "semantics"},
        "cleanup-dispatch in-use instrument",
    )
    require_equal(gauge["kind"], "observable-gauge", "in-use instrument kind")
    require_equal(gauge["unit"], "{operation}", "in-use instrument unit")
    require_equal(gauge["allowedAttributes"], [], "in-use allowed attributes")

    rejection = by_name[REJECTIONS]
    require_exact_keys(
        rejection,
        {"name", "kind", "unit", "allowedAttributes", "attributeValues", "semantics"},
        "cleanup-dispatch rejection instrument",
    )
    require_equal(rejection["kind"], "observable-counter", "rejection instrument kind")
    require_equal(rejection["unit"], "{operation}", "rejection instrument unit")
    require_equal(rejection["allowedAttributes"], ["phase"], "rejection allowed attributes")
    require_equal(rejection["attributeValues"], {"phase": PHASES}, "rejection phase values")

    for instrument in instruments:
        attributes = instrument.get("allowedAttributes", [])
        if any(attribute in FORBIDDEN_DYNAMIC_ATTRIBUTES for attribute in attributes):
            fail("alert policy must not permit high-cardinality or payload-derived attributes.")

    alerts = policy["alerts"]
    if not isinstance(alerts, list) or len(alerts) != 3 or not all(isinstance(item, dict) for item in alerts):
        fail("policy alerts must contain exactly three reviewed alert objects.")
    alerts_by_id = {item.get("id"): item for item in alerts}
    expected_ids = {
        "cleanup-dispatch-rejection",
        "cleanup-dispatch-sustained-warning",
        "cleanup-dispatch-saturated-critical",
    }
    if set(alerts_by_id) != expected_ids:
        fail("policy alert ids must exactly match the reviewed alert set.")

    rejection_alert = alerts_by_id["cleanup-dispatch-rejection"]
    require_exact_keys(
        rejection_alert,
        {
            "id",
            "severity",
            "instrument",
            "condition",
            "evaluationWindowSeconds",
            "requiredAttributeCoverage",
            "onMissingTelemetry",
            "runbook",
        },
        "cleanup-dispatch rejection alert",
    )
    for key, expected in (
        ("severity", "critical"),
        ("instrument", REJECTIONS),
        ("condition", "increase-greater-than-zero"),
        ("evaluationWindowSeconds", 120),
        ("requiredAttributeCoverage", {"phase": PHASES}),
        ("onMissingTelemetry", "not-healthy"),
        ("runbook", RUNBOOK_TARGET),
    ):
        require_equal(rejection_alert[key], expected, f"rejection alert {key}")

    warning = alerts_by_id["cleanup-dispatch-sustained-warning"]
    critical = alerts_by_id["cleanup-dispatch-saturated-critical"]
    gauge_keys = {
        "id",
        "severity",
        "instrument",
        "condition",
        "threshold",
        "evaluationWindowSeconds",
        "requiredConsecutiveEvaluations",
        "onMissingTelemetry",
        "runbook",
    }
    require_exact_keys(warning, gauge_keys, "cleanup-dispatch warning alert")
    require_exact_keys(critical, gauge_keys, "cleanup-dispatch saturation alert")
    for alert, severity, threshold, window, evaluations, context in (
        (warning, "warning", 52, 300, 5, "warning"),
        (critical, "critical", 64, 120, 2, "critical"),
    ):
        for key, expected in (
            ("severity", severity),
            ("instrument", IN_USE),
            ("condition", "greater-than-or-equal"),
            ("threshold", threshold),
            ("evaluationWindowSeconds", window),
            ("requiredConsecutiveEvaluations", evaluations),
            ("onMissingTelemetry", "not-healthy"),
            ("runbook", RUNBOOK_TARGET),
        ):
            require_equal(alert[key], expected, f"{context} alert {key}")
        if alert["evaluationWindowSeconds"] < pipeline["metricExportIntervalSeconds"] * evaluations:
            fail(f"{context} alert window cannot contain its required export evaluations.")

    constraints = policy["interpretationConstraints"]
    if not isinstance(constraints, list) or not all(isinstance(item, str) for item in constraints):
        fail("interpretation constraints must be a string array.")
    constraint_text = "\n".join(constraints)
    for fragment in (
        "process-local pressure telemetry, not SQL authority",
        "not proof that server-side release completed",
        "The metric is not a SQL release receipt.",
        "exact OTLP instrument-to-query name mapping",
        "No alert may add project, source identity, job, session, lock resource, exception, or free-form attributes.",
    ):
        require(constraint_text, fragment, "interpretation constraints")

    diagnostics = read(root, DIAGNOSTICS_PATH)
    provider = read(root, PROVIDER_PATH)
    configmap = read(root, CONFIGMAP_PATH)
    require(diagnostics, f'"{IN_USE}"', "AgentDiagnostics")
    require(diagnostics, f'"{REJECTIONS}"', "AgentDiagnostics")
    require(diagnostics, 'public const string SourceName = "CodingAgent";', "AgentDiagnostics")
    require(diagnostics, 'new(SourceName, "1.0.0")', "AgentDiagnostics meter")
    require(diagnostics, "public static readonly ObservableCounter<long> SqlProjectLockCleanupDispatchRejections", "rejection observable counter")
    require(diagnostics, "Meter.CreateObservableCounter<long>(\n            SqlProjectLockCleanupDispatchRejectionMetricName,\n            ObserveSqlProjectLockCleanupDispatchRejections,", "rejection collection callback")
    for phase in PHASES:
        require(diagnostics, f'new KeyValuePair<string, object?>("phase", "{phase}")', "rejection metric labels")
    require(diagnostics, "Volatile.Read(ref _sqlProjectLockCleanupDispatchRejectionsRelease)", "rejection release total observation")
    require(diagnostics, "Volatile.Read(ref _sqlProjectLockCleanupDispatchRejectionsSessionDispose)", "rejection session-dispose total observation")
    # The exact reviewed recorder contains only two bounded-cardinality atomic updates.
    # Reject adding synchronous observer invocation, resets, dynamic labels, or a work queue.
    require(diagnostics, '''    public static bool TryRecordSqlProjectLockCleanupDispatchRejection(string phase) => phase switch
    {
        "release" => TryAdjustNonNegative(ref _sqlProjectLockCleanupDispatchRejectionsRelease, 1),
        "session-dispose" => TryAdjustNonNegative(ref _sqlProjectLockCleanupDispatchRejectionsSessionDispose, 1),
        _ => false
    };''', "rejection cleanup-path atomic recorder")
    if "SqlProjectLockCleanupDispatchRejections.Add(" in diagnostics:
        fail("rejection cleanup path must not synchronously invoke metric listeners.")
    require(provider, "DefaultMaximumConcurrentOperations = 64", "cleanup dispatcher")
    require(configmap, 'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "60000"', "Kubernetes telemetry configuration")
    require(configmap, 'OpenTelemetry__Otlp__MetricTemporalityPreference: Cumulative', "Kubernetes telemetry configuration")
    require(configmap, 'OpenTelemetry__Otlp__Endpoint: https://otel-collector.observability.svc.cluster.local:4317', "Kubernetes telemetry configuration")
    require(configmap, 'OpenTelemetry__Otlp__AllowInsecureEndpoint: "false"', "Kubernetes telemetry configuration")

    observability_readme = read(root, README_PATH)
    runbook = read(root, RUNBOOK_PATH)
    deployment_doc = read(root, DEPLOYMENT_DOC_PATH)
    for source, context in (
        (observability_readme, "observability README"),
        (runbook, "operations runbook"),
        (deployment_doc, "production deployment guide"),
    ):
        require(source, "The metric is not a SQL release receipt.", context)
    require(observability_readme, "does not require Prometheus", "observability README")
    require(observability_readme, "missing telemetry must not be rendered as healthy", "observability README")
    require(runbook, "### 4.8 SQL project-lock cleanup dispatch pressure", "operations runbook")
    require(runbook, "52/64", "operations runbook")
    require(runbook, "180", "operations runbook")

    for workflow_path in WORKFLOWS:
        workflow = read(root, workflow_path)
        require(workflow, VALIDATOR_COMMAND, f"workflow {workflow_path}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.repository_root).resolve())
    except (OSError, ValueError) as error:
        print(f"Observability alert policy contract failed: {error}", file=sys.stderr)
        return 1
    print("Observability alert policy contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

