#!/usr/bin/env python3
"""Fail-closed contract for Namespace ResourceQuota saturation and drift alerting."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/namespace-resource-governance-alert-policy.json"
GOVERNANCE_POLICY_PATH = "deploy/kubernetes/namespace-resource-governance-policy.json"
OBSERVABILITY_README_PATH = "deploy/observability/README.md"
README_PATH = "README.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
REFERENCE_PATH = "docs/production-agent-reference-review.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
VALIDATOR_COMMAND = "python3 tools/ci/validate_namespace_resource_governance_alert_policy.py ."
RUNBOOK_TARGET = "docs/operations-runbook.md#57-namespace-resourcequota-saturation-drift-and-telemetry"
STATUS = "repository/local contract passed; live production acceptance pending"
SOURCE_METRIC = "kube_resourcequota"
PROTECTED = {
    "count/resourcequotas": "1",
    "count/limitranges": "1",
    "services.loadbalancers": "0",
    "services.nodeports": "0",
}
ELIGIBLE = [
    "count/pods", "requests.cpu", "requests.memory", "requests.ephemeral-storage",
    "limits.cpu", "limits.memory", "limits.ephemeral-storage", "requests.storage",
    "count/persistentvolumeclaims", "count/configmaps", "count/secrets",
    "count/serviceaccounts", "count/services", "count/deployments.apps",
    "count/replicasets.apps", "count/jobs.batch", "count/networkpolicies.networking.k8s.io",
]
ALERTS = {
    "namespace-quota-sustained-warning": ("warning", "eligible-used-divided-by-hard-greater-than-or-equal", 0.8, 900),
    "namespace-quota-near-capacity-critical": ("critical", "eligible-used-divided-by-hard-greater-than-or-equal", 0.9, 300),
    "namespace-quota-fully-used-critical": ("critical", "eligible-used-divided-by-hard-equal", 1.0, 120),
    "namespace-quota-exceeded-critical": ("critical", "eligible-used-divided-by-hard-greater-than", 1.0, 120),
    "namespace-quota-hard-drift-critical": ("critical", "observed-hard-missing-extra-or-not-equal-canonical", None, 120),
    "namespace-quota-protected-state-drift-critical": ("critical", "protected-used-not-equal-expected", None, 120),
    "namespace-quota-telemetry-stale-critical": ("critical", "required-hard-or-used-series-absent", None, 180),
}
ALLOWED_ALERT_LABELS = ["cluster", "namespace", "resourcequota", "resource", "type", "severity", "alert"]
FORBIDDEN_ALERT_LABELS = ["object", "pod", "user", "tenant", "credential", "exception", "message", "path", "request", "free-form"]


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    path = root / relative
    if not path.is_file():
        fail(f"required namespace quota alert contract file is missing: {relative}")
    return path.read_text(encoding="utf-8")


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def require_equal(observed: Any, expected: Any, context: str) -> None:
    if observed != expected:
        fail(f"{context} must be {expected!r}; observed {observed!r}.")


def require_exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    observed = set(value)
    if observed != expected:
        fail(f"{context} keys must be exactly {sorted(expected)}; observed {sorted(observed)}.")


def require_object(value: Any, context: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{context} must be an object.")
    return value


def require_list(value: Any, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be an array.")
    return value


def parse_json(root: Path, relative: str, context: str) -> dict[str, Any]:
    try:
        return require_object(json.loads(read(root, relative)), context)
    except (json.JSONDecodeError, UnicodeDecodeError) as error:
        fail(f"{context} must be strict JSON: {error}")


def index_by(values: list[Any], key: str, context: str) -> dict[str, dict[str, Any]]:
    result: dict[str, dict[str, Any]] = {}
    for index, raw in enumerate(values):
        value = require_object(raw, f"{context}[{index}]")
        identifier = value.get(key)
        if not isinstance(identifier, str) or not identifier or identifier in result:
            fail(f"{context} {key}s must be unique non-empty strings.")
        result[identifier] = value
    return result


def validate(root: Path) -> None:
    policy = parse_json(root, POLICY_PATH, "namespace resource governance alert policy")
    require_exact_keys(policy, {
        "schema", "policyId", "reviewedAsOf", "scope", "pipeline", "labelPolicy", "canonicalHard",
        "ratioMonitoring", "protectedState", "alerts", "adapterEvidence", "interpretationConstraints",
    }, "namespace resource governance alert policy")
    require_equal(policy["schema"], "coding-agent-namespace-resource-governance-alert-policy/v1", "policy schema")
    require_equal(policy["policyId"], "namespace-resourcequota-saturation-drift-and-telemetry-fail-closed", "policy id")
    require_equal(policy["reviewedAsOf"], "2026-09-01", "policy review date")

    scope = require_object(policy["scope"], "policy scope")
    require_exact_keys(scope, {"namespace", "resourceQuota", "sourceMetric", "sourceMetricStability", "requiredMetricLabels", "quotaTypes"}, "policy scope")
    require_equal(scope["namespace"], "coding-agent-system", "namespace")
    require_equal(scope["resourceQuota"], "coding-agent-namespace-budget", "resource quota name")
    require_equal(scope["sourceMetric"], SOURCE_METRIC, "source metric")
    require_equal(scope["sourceMetricStability"], "STABLE", "source metric stability")
    require_equal(scope["requiredMetricLabels"], ["namespace", "resourcequota", "resource", "type"], "source metric labels")
    require_equal(scope["quotaTypes"], ["hard", "used"], "quota metric types")

    pipeline = require_object(policy["pipeline"], "pipeline")
    require_exact_keys(pipeline, {
        "source", "resourceQuotasResourceEnabledRequired", "backendMetricNameMappingRequired",
        "duplicateSeriesReduction", "joinLabels", "maximumTelemetrySilenceSeconds",
        "silenceDisposition", "independentNotificationRouteRequired", "alertEngineSelfMonitoringRequired",
    }, "pipeline")
    require_equal(pipeline, {
        "source": "kube-state-metrics",
        "resourceQuotasResourceEnabledRequired": True,
        "backendMetricNameMappingRequired": True,
        "duplicateSeriesReduction": "max-without-instance-job",
        "joinLabels": ["namespace", "resourcequota", "resource"],
        "maximumTelemetrySilenceSeconds": 180,
        "silenceDisposition": "not-healthy",
        "independentNotificationRouteRequired": True,
        "alertEngineSelfMonitoringRequired": True,
    }, "pipeline")

    label_policy = require_object(policy["labelPolicy"], "label policy")
    require_exact_keys(label_policy, {"allowedAlertLabels", "forbiddenAlertLabels"}, "label policy")
    require_equal(label_policy["allowedAlertLabels"], ALLOWED_ALERT_LABELS, "allowed alert labels")
    require_equal(label_policy["forbiddenAlertLabels"], FORBIDDEN_ALERT_LABELS, "forbidden alert labels")
    if set(ALLOWED_ALERT_LABELS) & set(FORBIDDEN_ALERT_LABELS):
        fail("allowed and forbidden alert labels must be disjoint.")

    governance = parse_json(root, GOVERNANCE_POLICY_PATH, "namespace resource governance policy")
    governance_hard = require_object(require_object(governance.get("resourceQuota"), "governance resource quota").get("hard"), "governance hard quota")
    canonical = require_object(policy["canonicalHard"], "canonical hard quota")
    require_equal(canonical, governance_hard, "alert canonical hard quota")
    require_equal(set(canonical), set(ELIGIBLE) | set(PROTECTED), "canonical hard resource coverage")

    ratio = require_object(policy["ratioMonitoring"], "ratio monitoring")
    require_exact_keys(ratio, {
        "eligibleResources", "hardMustBeGreaterThanZero", "warningRatio", "warningForSeconds",
        "criticalRatio", "criticalForSeconds", "fullyUsedRatio", "fullyUsedForSeconds",
        "exceededRatio", "exceededComparison", "exceededForSeconds", "higherSeveritySuppressesLower",
    }, "ratio monitoring")
    require_equal(ratio["eligibleResources"], ELIGIBLE, "ratio eligible resources")
    require_equal(ratio["hardMustBeGreaterThanZero"], True, "ratio hard positive guard")
    require_equal((ratio["warningRatio"], ratio["warningForSeconds"]), (0.8, 900), "warning threshold/window")
    require_equal((ratio["criticalRatio"], ratio["criticalForSeconds"]), (0.9, 300), "critical threshold/window")
    require_equal((ratio["fullyUsedRatio"], ratio["fullyUsedForSeconds"]), (1.0, 120), "full threshold/window")
    require_equal((ratio["exceededRatio"], ratio["exceededComparison"], ratio["exceededForSeconds"]), (1.0, "greater-than", 120), "exceeded threshold/window")
    require_equal(ratio["higherSeveritySuppressesLower"], True, "severity suppression")
    if not (0 < ratio["warningRatio"] < ratio["criticalRatio"] < ratio["fullyUsedRatio"]):
        fail("ratio thresholds must preserve warning < critical < fully used.")
    if set(ELIGIBLE) & set(PROTECTED):
        fail("ratio and protected resources must be disjoint.")
    for resource in ELIGIBLE:
        if canonical[resource] == "0":
            fail(f"ratio eligible resource {resource} must have non-zero canonical hard value.")

    protected = require_object(policy["protectedState"], "protected state")
    require_exact_keys(protected, {"expectedUsed", "comparison", "forSeconds", "severity"}, "protected state")
    require_equal(protected["expectedUsed"], PROTECTED, "protected expected used values")
    require_equal((protected["comparison"], protected["forSeconds"], protected["severity"]), ("exact", 120, "critical"), "protected state rule")

    alerts = index_by(require_list(policy["alerts"], "alerts"), "id", "alerts")
    require_equal(set(alerts), set(ALERTS), "alert ids")
    for alert_id, (severity, condition, threshold, for_seconds) in ALERTS.items():
        alert = alerts[alert_id]
        expected_keys = {"id", "severity", "condition", "forSeconds", "onMissingTelemetry", "runbook"}
        if threshold is not None:
            expected_keys.add("threshold")
        require_exact_keys(alert, expected_keys, f"alert {alert_id}")
        require_equal(alert["severity"], severity, f"alert {alert_id} severity")
        require_equal(alert["condition"], condition, f"alert {alert_id} condition")
        require_equal(alert["forSeconds"], for_seconds, f"alert {alert_id} window")
        if threshold is not None:
            require_equal(alert["threshold"], threshold, f"alert {alert_id} threshold")
        require_equal(alert["onMissingTelemetry"], "not-healthy", f"alert {alert_id} missing telemetry")
        require_equal(alert["runbook"], RUNBOOK_TARGET, f"alert {alert_id} runbook")

    evidence = require_object(policy["adapterEvidence"], "adapter evidence")
    require_exact_keys(evidence, {"repositoryBaseContainsBackendSpecificRules", "liveBackendAdapterRequired", "requiredSyntheticFaults", "requiredFields"}, "adapter evidence")
    require_equal(evidence["repositoryBaseContainsBackendSpecificRules"], False, "repository backend rule boundary")
    require_equal(evidence["liveBackendAdapterRequired"], True, "live backend adapter requirement")
    require_equal(evidence["requiredSyntheticFaults"], [
        "eligible-resource-warning-ratio", "eligible-resource-critical-ratio", "eligible-resource-fully-used",
        "eligible-resource-exceeded", "canonical-hard-value-drift", "canonical-hard-series-missing",
        "protected-used-state-drift", "hard-series-silence", "used-series-silence",
        "duplicate-scrape-series", "alert-engine-or-notification-route-failure",
    ], "adapter synthetic faults")
    require_equal(evidence["requiredFields"], [
        "cluster_uid_kubernetes_version_and_namespace_uid", "kube_state_metrics_image_digest_and_configuration",
        "exact_source_metric_to_backend_query_mapping", "hard_used_join_and_duplicate_series_reduction",
        "resource_name_and_quantity_normalization", "warning_critical_full_exceeded_and_drift_rule_definitions",
        "missing_data_behavior_and_alert_engine_self_monitoring", "synthetic_fault_timeline_and_notification_evidence",
        "owner_approver_and_review_timestamp",
    ], "adapter evidence fields")

    constraints = require_list(policy["interpretationConstraints"], "interpretation constraints")
    if not all(isinstance(item, str) for item in constraints):
        fail("interpretation constraints must contain only strings.")
    text = "\n".join(constraints)
    for fragment in (
        "not node, scheduler, storage, network, SQL, or workload capacity proof",
        "not an admission rejection receipt", "excluded from ratios", "Missing hard or used telemetry is not-healthy",
        "must never delete, patch, raise, or otherwise mutate ResourceQuota or LimitRange",
        "object, pod, user, tenant, credential, exception, and free-form labels are forbidden",
        "not a live backend adapter or production acceptance",
    ):
        require(text, fragment, "interpretation constraints")

    observability_readme = read(root, OBSERVABILITY_README_PATH)
    require(observability_readme, "Namespace ResourceQuota saturation and drift alert policy", "observability README")
    require(observability_readme, SOURCE_METRIC, "observability README")
    require(observability_readme, "does not ship a backend-specific rule", "observability README")
    readme = read(root, README_PATH)
    require(readme, "## Round 241: Namespace quota saturation and drift alert contract（2026-09-01）", "README")
    deployment = read(root, DEPLOYMENT_DOC_PATH)
    require(deployment, "### Round 241：Namespace quota saturation and drift alert contract（2026-09-01）", "production deployment guide")
    runbook = read(root, RUNBOOK_PATH)
    require(runbook, "## 57 Namespace ResourceQuota saturation, drift, and telemetry", "operations runbook")
    require(runbook, "绝不能自动删除、patch 或抬高 ResourceQuota/LimitRange", "operations runbook")
    reference = read(root, REFERENCE_PATH)
    require(reference, "### 2.241 Namespace quota saturation and drift alerting（Round 241，2026-09-01，星期二）", "reference review")
    for content, context in ((readme, "README"), (deployment, "production deployment guide"), (runbook, "operations runbook"), (reference, "reference review")):
        require(content, STATUS, context)
        require(content, "kube_resourcequota", context)
        require(content, "missing telemetry", context)

    for workflow in WORKFLOWS:
        content = read(root, workflow)
        if content.count(VALIDATOR_COMMAND) != 1:
            fail(f"workflow {workflow} must run the namespace quota alert validator exactly once.")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.repository_root).resolve())
    except (OSError, ValueError) as error:
        print(f"Namespace ResourceQuota alert policy contract failed: {error}", file=sys.stderr)
        return 1
    print("Namespace ResourceQuota alert policy contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
