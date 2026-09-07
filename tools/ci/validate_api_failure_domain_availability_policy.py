#!/usr/bin/env python3
"""Fail-closed contract for API failure-domain placement and voluntary disruption safety."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/kubernetes/api-failure-domain-availability-policy.json"
API_PATH = "deploy/kubernetes/api-deployment.yaml"
HPA_PATH = "deploy/kubernetes/horizontal-pod-autoscaler.yaml"
PDB_PATH = "deploy/kubernetes/pod-disruption-budgets.yaml"
README_PATH = "README.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
REFERENCE_PATH = "docs/production-agent-reference-review.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
VALIDATOR_COMMAND = "python3 tools/ci/validate_api_failure_domain_availability_policy.py ."
SELECTOR = {"app.kubernetes.io/name": "coding-agent", "app.kubernetes.io/component": "api"}
EXPECTED_HPA_SPEC = {
    "scaleTargetRef": {"apiVersion": "apps/v1", "kind": "Deployment", "name": "coding-agent-api"},
    "minReplicas": 2,
    "maxReplicas": 8,
    "metrics": [{"type": "Resource", "resource": {"name": "cpu", "target": {"type": "Utilization", "averageUtilization": 65}}}],
    "behavior": {
        "scaleUp": {"stabilizationWindowSeconds": 0, "selectPolicy": "Max", "policies": [{"type": "Percent", "value": 100, "periodSeconds": 60}, {"type": "Pods", "value": 2, "periodSeconds": 60}]},
        "scaleDown": {"stabilizationWindowSeconds": 600, "selectPolicy": "Min", "policies": [{"type": "Percent", "value": 25, "periodSeconds": 60}, {"type": "Pods", "value": 1, "periodSeconds": 60}]},
    },
}
RUNTIME_HPA_SPEC_ACCEPTANCE = {
    "required": True,
    "source": "kubernetes-api-server",
    "canonicalization": "json-sort-keys-compact-utf8-v1",
    "protectedExternalDigestExpectationRequired": True,
    "protectedApiReceiptRequired": True,
    "uidGenerationAndObservationTimestampMatchRequired": True,
    "serverObservedSpec": EXPECTED_HPA_SPEC,
}


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    return (root / relative).read_text(encoding="utf-8")


def require(text: str, fragment: str, context: str) -> None:
    if fragment not in text:
        fail(f"{context} must contain {fragment!r}.")


def require_equal(actual: Any, expected: Any, context: str) -> None:
    if actual != expected:
        fail(f"{context} must equal {expected!r}; found {actual!r}.")


def require_exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    actual = set(value)
    if actual != expected:
        fail(f"{context} keys must equal {sorted(expected)!r}; found {sorted(actual)!r}.")


def require_object(value: Any, context: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{context} must be an object.")
    return value


def require_list(value: Any, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be a list.")
    return value


def validate(root: Path) -> None:
    policy = json.loads(read(root, POLICY_PATH))
    if not isinstance(policy, dict):
        fail("availability policy root must be an object.")
    require_exact_keys(policy, {
        "schema", "policyId", "reviewedAsOf", "workload", "autoscaling", "rollout",
        "failureDomains", "podDisruptionBudget", "elasticityAcceptance", "metricsOutageAcceptance", "runtimeHpaSpecAcceptance", "liveAcceptance", "interpretationConstraints",
    }, "availability policy")
    require_equal(policy["schema"], "coding-agent-kubernetes-api-failure-domain-availability-policy/v6", "policy schema")
    require_equal(policy["policyId"], "api-two-zone-two-node-fail-closed-placement", "policy id")
    require_equal(policy["reviewedAsOf"], "2026-09-01", "policy review date")

    workload = require_object(policy["workload"], "workload")
    require_exact_keys(workload, {"apiVersion", "kind", "namespace", "name", "selector"}, "workload")
    for key, expected in (
        ("apiVersion", "apps/v1"), ("kind", "Deployment"),
        ("namespace", "coding-agent-system"), ("name", "coding-agent-api"),
    ):
        require_equal(workload[key], expected, f"workload {key}")
    require_equal(workload["selector"], SELECTOR, "workload selector")

    autoscaling = require_object(policy["autoscaling"], "autoscaling")
    require_exact_keys(autoscaling, {
        "apiVersion", "kind", "namespace", "name", "scaleTargetRef", "minReplicas", "maxReplicas",
    }, "autoscaling")
    target = require_object(autoscaling["scaleTargetRef"], "autoscaling scaleTargetRef")
    require_exact_keys(target, {"apiVersion", "kind", "name"}, "autoscaling scaleTargetRef")
    require_equal(autoscaling, {
        "apiVersion": "autoscaling/v2", "kind": "HorizontalPodAutoscaler",
        "namespace": "coding-agent-system", "name": "coding-agent-api",
        "scaleTargetRef": {
            "apiVersion": "apps/v1", "kind": "Deployment", "name": "coding-agent-api",
        },
        "minReplicas": 2, "maxReplicas": 8,
    }, "autoscaling")
    require_equal(require_object(policy["runtimeHpaSpecAcceptance"], "runtime HPA spec acceptance"), RUNTIME_HPA_SPEC_ACCEPTANCE, "runtime HPA spec acceptance")

    elasticity = require_object(policy["elasticityAcceptance"], "elasticity acceptance")
    require_equal(elasticity, {
        "required": True,
        "metricType": "Resource",
        "metricName": "cpu",
        "targetAverageUtilization": 65,
        "minimumScaleUpDelta": 1,
        "maximumStartingReplicas": 6,
        "maximumScaleUpReplicas": 7,
        "maximumScaleUpSeconds": 600,
        "minimumScaleDownStabilizationSeconds": 600,
        "maximumScaleDownSeconds": 1200,
        "minimumTrafficProbeRequestsPerSurface": 100,
        "failedRequestsAllowed": 0,
        "zeroReadyEndpointGapRequired": True,
        "returnToStartingReplicaCountRequired": True,
        "metricsApiSamplesRequired": True,
        "digestPinnedLoadGeneratorRequired": True,
    }, "elasticity acceptance")

    metrics_outage = require_object(policy["metricsOutageAcceptance"], "metrics outage acceptance")
    require_equal(metrics_outage, {
        "required": True,
        "mustFollowSuccessfulScaleUp": True,
        "loadMustBeRemovedBeforeOutage": True,
        "minimumOutageObservationSeconds": 660,
        "maximumOutageObservationSeconds": 900,
        "replicaDecreaseAllowedDuringOutage": 0,
        "continuousReplicaAndEndpointFloorEvidenceRequired": True,
        "minimumTrafficProbeRequestsPerSurface": 100,
        "failedRequestsAllowed": 0,
        "zeroReadyEndpointGapRequired": True,
        "metricsSampleStateDuringOutage": "absent",
        "hpaAbleToScaleStatusDuringOutage": "True",
        "hpaScalingActiveStatusDuringOutage": "False",
        "hpaScalingActiveReasonDuringOutage": "FailedGetResourceMetric",
        "hpaUidAndGenerationDriftAllowed": False,
        "maximumMetricsRecoverySeconds": 300,
        "freshMetricSampleMaximumAgeSeconds": 60,
        "minimumPostRecoveryScaleDownStabilizationSeconds": 600,
        "returnToStartingReplicaCountRequired": True,
        "alertFaultId": "api-hpa-metrics-unavailable",
        "alertId": "api-hpa-metrics-unavailable-critical",
        "independentNotificationReceiptRequired": True,
    }, "metrics outage acceptance")

    rollout = require_object(policy["rollout"], "rollout")
    require_exact_keys(rollout, {
        "type", "maxSurge", "maxUnavailable", "minReadySeconds", "progressDeadlineSeconds",
        "minimumEligibleNodesForProgressWithSurge",
    }, "rollout")
    expected_rollout = {
        "type": "RollingUpdate", "maxSurge": 1, "maxUnavailable": 0,
        "minReadySeconds": 15, "progressDeadlineSeconds": 900,
        "minimumEligibleNodesForProgressWithSurge": 2,
    }
    require_equal(rollout, expected_rollout, "rollout")

    domains = require_list(policy["failureDomains"], "failure domains")
    require_equal(len(domains), 2, "failure domain count")
    expected_domains = (
        ("zone", "topology.kubernetes.io/zone"),
        ("node", "kubernetes.io/hostname"),
    )
    for index, (name, topology_key) in enumerate(expected_domains):
        domain = require_object(domains[index], f"failure domain {name}")
        require_exact_keys(domain, {"name", "topologyKey", "maxSkew", "minDomains", "whenUnsatisfiable", "nodeAffinityPolicy", "nodeTaintsPolicy", "matchLabelKeys", "selector"}, f"failure domain {name}")
        require_equal(domain, {
            "name": name, "topologyKey": topology_key, "maxSkew": 1, "minDomains": 2,
            "whenUnsatisfiable": "DoNotSchedule", "nodeAffinityPolicy": "Honor",
            "nodeTaintsPolicy": "Honor", "matchLabelKeys": ["pod-template-hash"], "selector": SELECTOR,
        }, f"failure domain {name}")

    pdb = require_object(policy["podDisruptionBudget"], "PodDisruptionBudget")
    require_exact_keys(pdb, {"apiVersion", "namespace", "name", "minAvailable", "unhealthyPodEvictionPolicy", "selector"}, "PodDisruptionBudget")
    require_equal(pdb, {
        "apiVersion": "policy/v1", "namespace": "coding-agent-system", "name": "coding-agent-api",
        "minAvailable": 1, "unhealthyPodEvictionPolicy": "AlwaysAllow", "selector": SELECTOR,
    }, "PodDisruptionBudget")

    live = require_object(policy["liveAcceptance"], "live acceptance")
    require_exact_keys(live, {
        "required", "minimumEligibleZones", "minimumEligibleNodes", "requiredScenarios",
        "requiredEvidenceFields", "syntheticOrRepositoryEvidenceIsProductionAcceptance",
    }, "live acceptance")
    require_equal(live["required"], True, "live acceptance required")
    require_equal(live["minimumEligibleZones"], 2, "minimum eligible zones")
    require_equal(live["minimumEligibleNodes"], 2, "minimum eligible nodes")
    require_equal(live["syntheticOrRepositoryEvidenceIsProductionAcceptance"], False, "repository evidence authority")
    scenarios = require_list(live["requiredScenarios"], "live scenarios")
    require_equal(scenarios, [
        "steady-state-pods-observed-on-two-distinct-zones-and-two-distinct-nodes",
        "rolling-update-completes-with-zero-ready-endpoint-gap",
        "single-api-pod-termination-preserves-public-and-operator-smoke-traffic",
        "single-node-loss-preserves-one-ready-api-endpoint",
        "single-zone-loss-preserves-one-ready-api-endpoint",
        "voluntary-node-drain-honors-the-api-pod-disruption-budget",
        "replacement-remains-pending-rather-than-co-locating-when-a-second-domain-is-unavailable",
        "load-balancer-and-ingress-endpoint-removal-timeline-is-captured",
        "controlled-cpu-load-causes-hpa-scale-up-with-endpoint-convergence",
        "load-removal-honors-scale-down-stabilization-and-returns-to-baseline",
        "metrics-api-outage-after-scale-up-prevents-scale-down-and-preserves-traffic",
        "metrics-api-recovery-restores-fresh-samples-before-stabilized-scale-down",
    ], "live scenarios")
    evidence_fields = require_list(live["requiredEvidenceFields"], "live evidence fields")
    require_equal(evidence_fields, [
        "cluster_uid_and_kubernetes_version", "node_names_uids_and_zone_labels",
        "hpa_uid_generation_bounds_current_desired_replicas_and_conditions",
        "server_observed_hpa_spec_fields_digest_uid_generation_timestamp_and_protected_api_receipt",
        "deployment_uid_generation_revision_scale_status_and_image_digest",
        "metrics_api_identity_digest_pinned_load_generator_cpu_samples_hpa_phase_convergence_and_scale_timestamps",
        "metrics_api_outage_absent_sample_failed_get_resource_metric_replica_hold_recovery_and_alert_receipts",
        "pod_names_uids_nodes_zones_and_ready_transition_timestamps",
        "endpoint_slice_ready_serving_terminating_transition_timestamps",
        "ingress_or_load_balancer_backend_removal_timestamps",
        "request_success_error_and_latency_timeline",
        "pod_disruption_budget_status_before_during_and_after_drain",
        "rollout_status_and_zero-ready-endpoint-gap_assertion",
        "operator_owner_approver_and_observation_timestamp",
    ], "live evidence fields")

    constraints = require_list(policy["interpretationConstraints"], "interpretation constraints")
    if not all(isinstance(item, str) for item in constraints):
        fail("interpretation constraints must contain only strings.")
    constraints_text = "\n".join(constraints)
    for fragment in (
        "scheduling admission boundary", "minDomains=2 deliberately leaves capacity Pending",
        "voluntary eviction only", "HPA floor of two replicas", "protected live acceptance must exercise metrics-backed scale-up",
        "one converged replica count across HPA status", "static HPA status snapshot is insufficient",
        "API server-observed HPA spec fields", "admission mutation or runtime drift",
        "nodeAffinityPolicy=Honor", "nodeTaintsPolicy=Honor", "matchLabelKeys=[pod-template-hash]",
        "untolerated taints define eligible domains", "rolling-update revision is evaluated independently",
        "600-second scale-down stabilization window", "at least 660 seconds with absent", "FailedGetResourceMetric",
        "no replica or endpoint reduction", "independent alert delivery", "Deployment spec.replicas must remain absent",
        "not live production acceptance", "repository/local contract passed; live production acceptance pending",
    ):
        require(constraints_text, fragment, "interpretation constraints")

    api = read(root, API_PATH)
    if "\n  replicas:" in api:
        fail("API Deployment spec.replicas must remain absent because the HPA owns replica count.")
    for fragment in (
        "Replica ownership belongs exclusively to coding-agent-api HPA",
        "  progressDeadlineSeconds: 900\n", "  minReadySeconds: 15\n",
        "    type: RollingUpdate\n", "      maxSurge: 1\n", "      maxUnavailable: 0\n",
        "          minDomains: 2\n          topologyKey: topology.kubernetes.io/zone\n          whenUnsatisfiable: DoNotSchedule\n          nodeAffinityPolicy: Honor\n          nodeTaintsPolicy: Honor\n          matchLabelKeys:\n            - pod-template-hash\n",
        "          minDomains: 2\n          topologyKey: kubernetes.io/hostname\n          whenUnsatisfiable: DoNotSchedule\n          nodeAffinityPolicy: Honor\n          nodeTaintsPolicy: Honor\n          matchLabelKeys:\n            - pod-template-hash\n",
        "fail closed with a Pending replica",
    ):
        require(api, fragment, "API Deployment")
    require_equal(api.count("          minDomains: 2\n"), 2, "API Deployment minDomains count")
    require_equal(api.count("          whenUnsatisfiable: DoNotSchedule\n"), 2, "API Deployment hard-spread count")
    require_equal(api.count("          nodeAffinityPolicy: Honor\n"), 2, "API Deployment node-affinity eligibility count")
    require_equal(api.count("          nodeTaintsPolicy: Honor\n"), 2, "API Deployment node-taint eligibility count")
    require_equal(api.count("          matchLabelKeys:\n            - pod-template-hash\n"), 2, "API Deployment rollout-revision scope count")
    require_equal(api.count("              app.kubernetes.io/component: api\n"), 3, "API Deployment availability selector count")

    hpa = read(root, HPA_PATH)
    hpa_contract = """apiVersion: autoscaling/v2
kind: HorizontalPodAutoscaler
metadata:
  name: coding-agent-api
  namespace: coding-agent-system
  labels:
    app.kubernetes.io/name: coding-agent
    app.kubernetes.io/component: api
spec:
  scaleTargetRef:
    apiVersion: apps/v1
    kind: Deployment
    name: coding-agent-api
  minReplicas: 2
  maxReplicas: 8
"""
    require(hpa, hpa_contract, "API HorizontalPodAutoscaler")
    require_equal(hpa.count("kind: HorizontalPodAutoscaler\n"), 1, "API HorizontalPodAutoscaler document count")
    require_equal(hpa.count("  minReplicas: 2\n"), 1, "API HorizontalPodAutoscaler minimum replica count")
    require_equal(hpa.count("  maxReplicas: 8\n"), 1, "API HorizontalPodAutoscaler maximum replica count")
    hpa_runtime_contract = """  metrics:
    - type: Resource
      resource:
        name: cpu
        target:
          type: Utilization
          averageUtilization: 65
  behavior:
    scaleUp:
      stabilizationWindowSeconds: 0
      selectPolicy: Max
      policies:
        - type: Percent
          value: 100
          periodSeconds: 60
        - type: Pods
          value: 2
          periodSeconds: 60
    scaleDown:
      stabilizationWindowSeconds: 600
      selectPolicy: Min
      policies:
        - type: Percent
          value: 25
          periodSeconds: 60
        - type: Pods
          value: 1
          periodSeconds: 60
"""
    require(hpa, hpa_runtime_contract, "API HorizontalPodAutoscaler runtime spec")

    pdb_source = read(root, PDB_PATH)
    api_pdb = """apiVersion: policy/v1\nkind: PodDisruptionBudget\nmetadata:\n  name: coding-agent-api\n  namespace: coding-agent-system\nspec:\n  minAvailable: 1\n  unhealthyPodEvictionPolicy: AlwaysAllow\n  selector:\n    matchLabels:\n      app.kubernetes.io/name: coding-agent\n      app.kubernetes.io/component: api\n"""
    require(pdb_source, api_pdb, "API PodDisruptionBudget")

    documentation_requirements = (
        (README_PATH, "Round 239: API failure-domain availability contract"),
        (DEPLOYMENT_DOC_PATH, "api-failure-domain-availability-policy.json"),
        (RUNBOOK_PATH, "## 55 API failure-domain placement and disruption response"),
        (REFERENCE_PATH, "Round 239：API failure-domain availability contract"),
        (README_PATH, "## Round 269: protected HPA Metrics API outage acceptance"),
        (DEPLOYMENT_DOC_PATH, "### 2.269 Protected HPA Metrics API outage acceptance"),
        (RUNBOOK_PATH, "## 69 Protected HPA Metrics API outage acceptance"),
        (REFERENCE_PATH, "### Round 269 — protected HPA Metrics API outage acceptance"),
        (README_PATH, "## Round 270: API-server-observed HPA spec binding"),
        (DEPLOYMENT_DOC_PATH, "### 2.270 API-server-observed HPA spec binding"),
        (RUNBOOK_PATH, "## 70 API-server-observed HPA spec drift response"),
        (REFERENCE_PATH, "### Round 270 — API-server-observed HPA spec binding"),
        (README_PATH, "## Round 271: topology-spread eligible-domain and rollout-revision isolation"),
        (DEPLOYMENT_DOC_PATH, "### 2.271 Topology-spread eligible-domain and rollout-revision isolation"),
        (RUNBOOK_PATH, "## 71 Topology-spread eligible-domain drift response"),
        (REFERENCE_PATH, "### Round 271 — topology-spread eligible-domain and rollout-revision isolation"),
    )
    for path, fragment in documentation_requirements:
        require(read(root, path), fragment, path)
    for path in (README_PATH, DEPLOYMENT_DOC_PATH, RUNBOOK_PATH, REFERENCE_PATH):
        require(read(root, path), "repository/local contract passed; live production acceptance pending", path)
    for workflow_path in WORKFLOWS:
        require(read(root, workflow_path), VALIDATOR_COMMAND, f"workflow {workflow_path}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.repository_root).resolve())
    except (OSError, ValueError, json.JSONDecodeError) as error:
        print(f"API failure-domain availability policy contract failed: {error}", file=sys.stderr)
        return 1
    print("API failure-domain availability policy contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

