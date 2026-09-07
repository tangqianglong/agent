#!/usr/bin/env python3
"""Fail-closed repository and live-evidence contract for restricted-workspace materialization observability."""
from __future__ import annotations

import argparse
import importlib.util
import datetime as dt
import hashlib
import json
import re
import stat
import sys
import uuid
from pathlib import Path
from typing import Any, Callable, NamedTuple


def _load_attestation_module():
    module_path = Path(__file__).with_name("validate_restricted_workspace_materialization_live_attestation.py")
    spec = importlib.util.spec_from_file_location("restricted_workspace_live_attestation", module_path)
    if spec is None or spec.loader is None:
        raise RuntimeError("live attestation validator module could not be loaded")
    module = importlib.util.module_from_spec(spec)
    sys.modules.setdefault(spec.name, module)
    spec.loader.exec_module(module)
    return module


attestation = _load_attestation_module()

POLICY_PATH = "deploy/observability/restricted-workspace-materialization-live-acceptance-policy.json"
ALERT_POLICY_PATH = "deploy/observability/restricted-workspace-materialization-alert-policy.json"
PIPELINE_POLICY_PATH = "deploy/observability/telemetry-pipeline-health-policy.json"
ATTESTATION_POLICY_PATH = "deploy/observability/restricted-workspace-materialization-live-attestation-policy.json"
README_PATH = "README.md"
OBSERVABILITY_README_PATH = "deploy/observability/README.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
REFERENCE_PATH = "docs/production-agent-reference-review.md"
COMPARISON_PATH = "docs/github-agent-comparison.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
VALIDATOR_COMMAND = "python3 tools/ci/validate_restricted_workspace_materialization_live_acceptance.py ."
STATUS = "repository/local contract passed; live production acceptance pending"
POLICY_SCHEMA = "coding-agent-restricted-workspace-materialization-live-acceptance-policy/v1"
EVIDENCE_SCHEMA = "coding-agent-restricted-workspace-materialization-live-evidence/v1"
EVIDENCE_NAME = "restricted-workspace-materialization-live-evidence.json"
SIDECAR_NAME = EVIDENCE_NAME + ".sha256"
BUNDLE_NAME = attestation.BUNDLE_NAME
SHA = re.compile(r"^[0-9a-f]{64}$")
COMMIT = re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$")
BACKEND_NAME = re.compile(r"^[A-Za-z_:][A-Za-z0-9_:.-]{0,254}$")
BACKEND_KINDS = {"prometheus-compatible", "azure-monitor-managed-prometheus", "grafana-mimir", "thanos"}
EXTERNAL_EXPECTATIONS = [
    "cluster_uid", "namespace_uid", "source_commit", "change_id_sha256",
    "alert_policy_sha256", "pipeline_health_policy_sha256", "collector_config_sha256",
    "backend_rule_group_sha256", "notification_route_sha256",
]
COLLECTOR_METRICS = [
    "otelcol_receiver_accepted_metric_points", "otelcol_receiver_refused_metric_points",
    "otelcol_exporter_enqueue_failed_metric_points", "otelcol_exporter_send_failed_metric_points",
    "otelcol_exporter_sent_metric_points", "otelcol_exporter_queue_size", "otelcol_exporter_queue_capacity",
]
SCENARIOS = [
    ("operational-failure-alert", "restricted-workspace-materialization-operational-failure", "critical", "alert-and-notification-observed", 300),
    ("security-rejection-alert", "restricted-workspace-materialization-security-rejection", "warning", "alert-and-notification-observed", 300),
    ("capacity-rejection-alert", "restricted-workspace-materialization-capacity-rejection", "warning", "alert-and-notification-observed", 900),
    ("completed-duration-alert", "restricted-workspace-materialization-duration", "critical", "alert-and-notification-observed", 900),
    ("completed-resource-shape-alert", "restricted-workspace-materialization-resource-shape", "warning", "alert-and-notification-observed", 900),
    ("metric-family-silence", "backend-heartbeat-stale", "critical", "not-healthy-and-notification-observed", 180),
    ("alert-engine-or-notification-route-failure", None, "critical", "independent-path-fail-closed-notification-observed", 180),
]
LIMITATIONS = [
    "This artifact proves only the enumerated metric mapping, alert, missing-telemetry, and notification scenarios for the externally pinned target and change.",
    "Metric evidence is observation only and is not workspace custody, marker, checkpoint, cleanup, ManualRecovery, or replay authority.",
    "This artifact does not replace independent GitHub, Azure, Kubernetes, SQL, OIDC, Sigstore, GHCR, or end-to-end production acceptance.",
]
FORBIDDEN_FIELDS = {
    "token", "accesstoken", "refreshtoken", "authorization", "cookie", "kubeconfig", "secret", "secretvalue",
    "credential", "password", "privatekey", "certificate", "certificatepath", "endpoint", "header", "payload",
    "requestbody", "responsebody", "sourcecode", "prompt", "exception", "message", "workspacepath", "filepath",
    "runid", "jobid", "userid", "tenantid",
}


class EvidenceExpectations(NamedTuple):
    cluster_uid: str
    namespace_uid: str
    source_commit: str
    change_id_sha256: str
    alert_policy_sha256: str
    pipeline_health_policy_sha256: str
    collector_config_sha256: str
    backend_rule_group_sha256: str
    notification_route_sha256: str


def fail(message: str) -> None:
    raise ValueError(message)


def parse(source: str, context: str) -> dict[str, Any]:
    def pairs(items: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in items:
            if key in result:
                fail(f"{context} contains duplicate JSON member {key!r}.")
            result[key] = value
        return result
    try:
        value = json.loads(source, object_pairs_hook=pairs, parse_constant=lambda value: fail(f"{context} contains non-finite number {value}."))
    except json.JSONDecodeError as exc:
        raise ValueError(f"{context} is invalid JSON: {exc}.") from exc
    if not isinstance(value, dict):
        fail(f"{context} must be a JSON object.")
    return value


def read(root: Path, relative: str) -> str:
    path = root / relative
    if path.is_symlink() or not path.is_file():
        fail(f"{relative} must be a regular non-symlink file.")
    return path.read_text(encoding="utf-8")


def obj(value: Any, context: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{context} must be an object.")
    return value


def arr(value: Any, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be an array.")
    return value


def keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    if set(value) != expected:
        fail(f"{context} keys differ: missing={sorted(expected - set(value))}, unexpected={sorted(set(value) - expected)}.")


def eq(value: Any, expected: Any, context: str) -> None:
    if value != expected:
        fail(f"{context} must equal {expected!r}; observed {value!r}.")


def text(value: Any, context: str, maximum: int = 4096) -> str:
    if not isinstance(value, str) or not value or len(value) > maximum or any(ord(char) < 32 or ord(char) == 127 for char in value):
        fail(f"{context} must be a bounded printable string.")
    return value


def digest(value: Any, context: str) -> str:
    result = text(value, context, 64)
    if not SHA.fullmatch(result) or set(result) == {"0"}:
        fail(f"{context} must be a non-zero lower-case SHA-256.")
    return result


def canonical_uid(value: Any, context: str) -> str:
    result = text(value, context, 36)
    try:
        parsed = uuid.UUID(result)
    except ValueError as exc:
        raise ValueError(f"{context} must be a canonical UUID.") from exc
    if str(parsed) != result:
        fail(f"{context} must be a canonical lower-case UUID.")
    return result


def integer(value: Any, context: str, minimum: int = 0, maximum: int = 2_147_483_647) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value < minimum or value > maximum:
        fail(f"{context} must be an integer in [{minimum}, {maximum}].")
    return value


def boolean(value: Any, context: str) -> bool:
    if not isinstance(value, bool):
        fail(f"{context} must be a boolean.")
    return value


def timestamp(value: Any, context: str) -> dt.datetime:
    raw = text(value, context, 64)
    if not raw.endswith("Z"):
        fail(f"{context} must use canonical UTC Z form.")
    try:
        parsed = dt.datetime.fromisoformat(raw[:-1] + "+00:00")
    except ValueError as exc:
        raise ValueError(f"{context} must be an RFC 3339 timestamp.") from exc
    if parsed.microsecond != 0:
        fail(f"{context} must use whole seconds.")
    return parsed


def reject_sensitive(value: Any, path: str = "$") -> None:
    if isinstance(value, dict):
        for key, child in value.items():
            normalized = re.sub(r"[^a-z0-9]", "", key.lower())
            if normalized in FORBIDDEN_FIELDS:
                fail(f"forbidden sensitive field at {path}.{key}.")
            reject_sensitive(child, f"{path}.{key}")
    elif isinstance(value, list):
        for index, child in enumerate(value):
            reject_sensitive(child, f"{path}[{index}]")
    elif isinstance(value, str):
        lowered = value.lower()
        if len(value) > 4096 or "-----begin " in lowered or "client-key-data:" in lowered or "://" in value:
            fail(f"secret-like or endpoint material at {path}.")
        if re.search(r"[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}", value):
            fail(f"token-like material at {path}.")
        if re.match(r"^[A-Za-z]:\\", value) or value.startswith(("/etc/", "/var/run/", "/home/")):
            fail(f"path-like material at {path}.")


def validate_policy(root: Path) -> None:
    policy = parse(read(root, POLICY_PATH), "live acceptance policy")
    alert = parse(read(root, ALERT_POLICY_PATH), "materialization alert policy")
    pipeline = parse(read(root, PIPELINE_POLICY_PATH), "telemetry pipeline policy")
    keys(policy, {"schema", "policyId", "reviewedAsOf", "evidenceSchema", "evidenceFileName", "sha256SidecarFileName", "attestationBundleFileName", "sourcePolicies", "targetBinding", "metricPipelineEvidence", "syntheticScenarios", "custody", "interpretationConstraints"}, "live acceptance policy")
    eq(policy["schema"], POLICY_SCHEMA, "policy schema")
    eq(policy["policyId"], "restricted-workspace-materialization-live-evidence-fail-closed", "policy ID")
    eq(policy["reviewedAsOf"], "2026-09-04", "review date")
    eq(policy["evidenceSchema"], EVIDENCE_SCHEMA, "evidence schema")
    eq(policy["evidenceFileName"], EVIDENCE_NAME, "evidence file name")
    eq(policy["sha256SidecarFileName"], SIDECAR_NAME, "sidecar file name")
    eq(policy["attestationBundleFileName"], BUNDLE_NAME, "attestation bundle file name")
    sources = obj(policy["sourcePolicies"], "source policies")
    keys(sources, {"materializationAlertPolicy", "telemetryPipelineHealthPolicy", "liveAttestationPolicy"}, "source policies")
    eq(sources["materializationAlertPolicy"], ALERT_POLICY_PATH, "alert policy path")
    eq(sources["telemetryPipelineHealthPolicy"], PIPELINE_POLICY_PATH, "pipeline policy path")
    eq(sources["liveAttestationPolicy"], ATTESTATION_POLICY_PATH, "live attestation policy path")
    attestation.validate_policy(root)
    target = obj(policy["targetBinding"], "target binding")
    keys(target, {"namespace", "processRole", "externalExpectationsRequired"}, "target binding")
    eq(target["namespace"], "coding-agent-system", "target namespace")
    eq(target["processRole"], "Worker", "target process role")
    eq(target["externalExpectationsRequired"], EXTERNAL_EXPECTATIONS, "external expectations")
    metric = obj(policy["metricPipelineEvidence"], "metric pipeline evidence")
    keys(metric, {"transport", "metricTemporality", "metricExportIntervalSeconds", "maximumTelemetrySilenceSeconds", "exactMetricNameMappingRequired", "exactUnitMappingRequired", "exactAttributeAllowlistRequired", "explicitHistogramBoundariesPreservedRequired", "collectorInternalTelemetryHealthyRequired", "backendIngestAndQueryHealthyRequired", "alertEngineSelfMonitoringRequired", "independentNotificationRouteRequired", "requiredMetricFamilies", "requiredCollectorInternalMetricFamilies"}, "metric pipeline evidence")
    eq(metric["transport"], alert["pipeline"]["transport"], "transport cross-binding")
    eq(metric["metricTemporality"], alert["pipeline"]["metricTemporality"], "temporality cross-binding")
    eq(metric["metricExportIntervalSeconds"], alert["pipeline"]["metricExportIntervalSeconds"], "export interval cross-binding")
    eq(metric["maximumTelemetrySilenceSeconds"], alert["pipeline"]["maximumTelemetrySilenceSeconds"], "silence cross-binding")
    for name in ("exactMetricNameMappingRequired", "exactUnitMappingRequired", "exactAttributeAllowlistRequired", "explicitHistogramBoundariesPreservedRequired", "collectorInternalTelemetryHealthyRequired", "backendIngestAndQueryHealthyRequired", "alertEngineSelfMonitoringRequired", "independentNotificationRouteRequired"):
        eq(metric[name], True, f"metric pipeline {name}")
    instrument_names = [item["name"] for item in arr(alert["instruments"], "alert instruments")]
    eq(metric["requiredMetricFamilies"], instrument_names, "required metric families")
    eq(metric["requiredCollectorInternalMetricFamilies"], COLLECTOR_METRICS, "collector metric families")
    collector_plane = next(item for item in pipeline["signalPlanes"] if item["id"] == "collector-internal-telemetry")
    missing_collector = sorted(set(COLLECTOR_METRICS) - set(collector_plane["requiredMetricFamilies"]))
    if missing_collector:
        fail(f"collector metric families are not bound by pipeline policy: {missing_collector}.")
    scenario_values = arr(policy["syntheticScenarios"], "synthetic scenarios")
    if len(scenario_values) != len(SCENARIOS):
        fail("synthetic scenarios must exactly cover the reviewed scenario set.")
    for value, expected in zip(scenario_values, SCENARIOS, strict=True):
        scenario = obj(value, "synthetic scenario")
        keys(scenario, {"id", "alertId", "severity", "outcome", "minimumObservedForSeconds"}, "synthetic scenario")
        eq((scenario["id"], scenario["alertId"], scenario["severity"], scenario["outcome"], scenario["minimumObservedForSeconds"]), expected, f"scenario {expected[0]}")
    alert_map = {item["id"]: item for item in alert["alerts"]}
    for scenario_id, alert_id, severity, _outcome, minimum in SCENARIOS[:5]:
        item = alert_map.get(alert_id)
        if item is None:
            fail(f"scenario {scenario_id} references missing alert {alert_id}.")
        eq(item["severity"], severity, f"scenario {scenario_id} severity cross-binding")
        eq(item["evaluationWindowSeconds"], minimum, f"scenario {scenario_id} window cross-binding")
        eq(item["onMissingTelemetry"], "not-healthy", f"scenario {scenario_id} missing telemetry")
    pipeline_alert = next(item for item in pipeline["alerts"] if item["id"] == "backend-heartbeat-stale")
    eq(pipeline_alert["thresholdSeconds"], 180, "backend heartbeat threshold")
    eq(pipeline_alert["onMissingTelemetry"], "not-healthy", "backend heartbeat missing telemetry")
    custody = obj(policy["custody"], "custody")
    keys(custody, {"repositoryFixtureMaySatisfyProductionAcceptance", "protectedExternalRunnerRequired", "independentApproverRequired", "minimumRetentionDays", "sha256SidecarRequired", "lowSensitivityOnly", "githubSigstoreAttestationRequired", "githubHostedSignerRequired", "workflowControlledPredicateMaySatisfyIdentity"}, "custody")
    eq(custody, {"repositoryFixtureMaySatisfyProductionAcceptance": False, "protectedExternalRunnerRequired": True, "independentApproverRequired": True, "minimumRetentionDays": 365, "sha256SidecarRequired": True, "lowSensitivityOnly": True, "githubSigstoreAttestationRequired": True, "githubHostedSignerRequired": True, "workflowControlledPredicateMaySatisfyIdentity": False}, "custody")
    constraints = arr(policy["interpretationConstraints"], "interpretation constraints")
    if len(constraints) != 8 or STATUS not in constraints[-1]:
        fail("interpretation constraints must preserve the reviewed pending-production conclusion.")


def validate_repository(root: Path) -> None:
    validate_policy(root)
    required = (README_PATH, OBSERVABILITY_README_PATH, DEPLOYMENT_DOC_PATH, RUNBOOK_PATH, REFERENCE_PATH, COMPARISON_PATH)
    fragments = ("Restricted-workspace materialization live acceptance evidence contract", EVIDENCE_NAME, "external expectations", "synthetic", "collector/backend", STATUS)
    for relative in required:
        content = read(root, relative)
        for fragment in fragments:
            if fragment not in content:
                fail(f"{relative} missing live-acceptance fragment: {fragment}")
    for workflow in WORKFLOWS:
        if read(root, workflow).count(VALIDATOR_COMMAND) != 1:
            fail(f"workflow {workflow} must run the live-acceptance validator exactly once.")


def validate_expectations(expected: EvidenceExpectations) -> None:
    cluster = canonical_uid(expected.cluster_uid, "expected cluster UID")
    namespace = canonical_uid(expected.namespace_uid, "expected namespace UID")
    if cluster == namespace:
        fail("expected cluster and namespace UIDs must be distinct.")
    if not COMMIT.fullmatch(expected.source_commit) or set(expected.source_commit) == {"0"}:
        fail("expected source commit must be non-zero lower-case hex.")
    for value, name in (
        (expected.change_id_sha256, "expected change digest"),
        (expected.alert_policy_sha256, "expected alert policy digest"),
        (expected.pipeline_health_policy_sha256, "expected pipeline policy digest"),
        (expected.collector_config_sha256, "expected collector config digest"),
        (expected.backend_rule_group_sha256, "expected backend rule-group digest"),
        (expected.notification_route_sha256, "expected notification-route digest"),
    ):
        digest(value, name)


def validate_metric_receipts(receipts: Any, alert: dict[str, Any]) -> None:
    values = arr(receipts, "metric receipts")
    instruments = arr(alert["instruments"], "alert instruments")
    if len(values) != len(instruments):
        fail("metric receipts must exactly cover every reviewed metric family.")
    backend_names: set[str] = set()
    for receipt, instrument in zip(values, instruments, strict=True):
        item = obj(receipt, "metric receipt")
        keys(item, {"name", "backendName", "kind", "unit", "temporality", "allowedAttributes", "histogramBucketBoundaries", "observedSeriesCount", "unexpectedAttributes", "mappingReceiptSha256"}, "metric receipt")
        eq(item["name"], instrument["name"], f"metric {instrument['name']} name")
        backend_name = text(item["backendName"], f"metric {instrument['name']} backend name", 255)
        if not BACKEND_NAME.fullmatch(backend_name) or backend_name in backend_names:
            fail(f"metric {instrument['name']} backend name must be unique and canonical.")
        backend_names.add(backend_name)
        eq(item["kind"], instrument["kind"], f"metric {instrument['name']} kind")
        eq(item["unit"], instrument["unit"], f"metric {instrument['name']} unit")
        eq(item["temporality"], "Cumulative", f"metric {instrument['name']} temporality")
        eq(item["allowedAttributes"], instrument["allowedAttributes"], f"metric {instrument['name']} attributes")
        eq(item["histogramBucketBoundaries"], instrument["histogramBucketBoundaries"], f"metric {instrument['name']} boundaries")
        integer(item["observedSeriesCount"], f"metric {instrument['name']} observed series", 1, 1_000_000_000)
        eq(item["unexpectedAttributes"], [], f"metric {instrument['name']} unexpected attributes")
        digest(item["mappingReceiptSha256"], f"metric {instrument['name']} mapping receipt")


def validate_scenarios(value: Any) -> None:
    scenarios = arr(value, "synthetic scenarios")
    if len(scenarios) != len(SCENARIOS):
        fail("synthetic evidence must exactly cover every reviewed scenario.")
    for raw, expected in zip(scenarios, SCENARIOS, strict=True):
        scenario_id, alert_id, severity, outcome, minimum = expected
        item = obj(raw, f"scenario {scenario_id}")
        keys(item, {"scenarioId", "result", "alertId", "severity", "outcome", "observedForSeconds", "injectedAtUtc", "completedAtUtc", "alertObserved", "notificationObserved", "backendReceiptSha256", "notificationReceiptSha256", "authoritativeWorkspaceStateMutated"}, f"scenario {scenario_id}")
        eq(item["scenarioId"], scenario_id, f"scenario {scenario_id} ID")
        eq(item["result"], "passed", f"scenario {scenario_id} result")
        eq(item["alertId"], alert_id, f"scenario {scenario_id} alert ID")
        eq(item["severity"], severity, f"scenario {scenario_id} severity")
        eq(item["outcome"], outcome, f"scenario {scenario_id} outcome")
        observed = integer(item["observedForSeconds"], f"scenario {scenario_id} duration", minimum, 7200)
        started = timestamp(item["injectedAtUtc"], f"scenario {scenario_id} start")
        completed = timestamp(item["completedAtUtc"], f"scenario {scenario_id} completion")
        if completed < started or completed - started > dt.timedelta(hours=3) or (completed - started).total_seconds() < observed:
            fail(f"scenario {scenario_id} timeline is invalid.")
        eq(boolean(item["alertObserved"], f"scenario {scenario_id} alert observed"), scenario_id != "alert-engine-or-notification-route-failure", f"scenario {scenario_id} alert observed")
        eq(boolean(item["notificationObserved"], f"scenario {scenario_id} notification observed"), True, f"scenario {scenario_id} notification observed")
        digest(item["backendReceiptSha256"], f"scenario {scenario_id} backend receipt")
        digest(item["notificationReceiptSha256"], f"scenario {scenario_id} notification receipt")
        eq(boolean(item["authoritativeWorkspaceStateMutated"], f"scenario {scenario_id} authoritative mutation"), False, f"scenario {scenario_id} authoritative mutation")


def validate_evidence_document(document: dict[str, Any], expected: EvidenceExpectations, root: Path) -> None:
    validate_expectations(expected)
    reject_sensitive(document)
    keys(document, {"schema", "result", "observedAtUtc", "sourceCommit", "changeIdSha256", "target", "bindings", "pipeline", "metricReceipts", "syntheticScenarios", "custody", "limitations"}, "evidence")
    eq(document["schema"], EVIDENCE_SCHEMA, "evidence schema")
    eq(document["result"], "passed", "evidence result")
    timestamp(document["observedAtUtc"], "observedAtUtc")
    eq(document["sourceCommit"], expected.source_commit, "source commit")
    eq(document["changeIdSha256"], expected.change_id_sha256, "change ID")
    target = obj(document["target"], "target")
    keys(target, {"clusterUid", "namespace", "namespaceUid", "processRole", "collectorInstanceUid", "backendKind", "backendVersion", "backendTenantSha256"}, "target")
    eq(target["clusterUid"], expected.cluster_uid, "cluster UID")
    eq(target["namespace"], "coding-agent-system", "namespace")
    eq(target["namespaceUid"], expected.namespace_uid, "namespace UID")
    eq(target["processRole"], "Worker", "process role")
    collector_uid = canonical_uid(target["collectorInstanceUid"], "collector instance UID")
    if collector_uid in {expected.cluster_uid, expected.namespace_uid}:
        fail("collector instance UID must be distinct from cluster and namespace UIDs.")
    backend_kind = text(target["backendKind"], "backend kind", 64)
    if backend_kind not in BACKEND_KINDS:
        fail("backend kind is not in the reviewed allowlist.")
    text(target["backendVersion"], "backend version", 128)
    digest(target["backendTenantSha256"], "backend tenant digest")
    bindings = obj(document["bindings"], "bindings")
    keys(bindings, {"alertPolicySha256", "pipelineHealthPolicySha256", "collectorConfigSha256", "backendRuleGroupSha256", "notificationRouteSha256"}, "bindings")
    eq(bindings["alertPolicySha256"], expected.alert_policy_sha256, "alert policy digest")
    eq(bindings["pipelineHealthPolicySha256"], expected.pipeline_health_policy_sha256, "pipeline policy digest")
    eq(bindings["collectorConfigSha256"], expected.collector_config_sha256, "collector config digest")
    eq(bindings["backendRuleGroupSha256"], expected.backend_rule_group_sha256, "backend rule-group digest")
    eq(bindings["notificationRouteSha256"], expected.notification_route_sha256, "notification-route digest")
    actual_alert_digest = hashlib.sha256((root / ALERT_POLICY_PATH).read_bytes()).hexdigest()
    actual_pipeline_digest = hashlib.sha256((root / PIPELINE_POLICY_PATH).read_bytes()).hexdigest()
    eq(expected.alert_policy_sha256, actual_alert_digest, "external alert policy digest")
    eq(expected.pipeline_health_policy_sha256, actual_pipeline_digest, "external pipeline policy digest")
    pipeline = obj(document["pipeline"], "pipeline")
    keys(pipeline, {"transport", "metricTemporality", "metricExportIntervalSeconds", "maximumObservedSilenceSeconds", "collectorInternalTelemetryHealthy", "backendIngestAndQueryHealthy", "alertEngineSelfMonitoringHealthy", "independentNotificationRouteHealthy", "collectorReceiptSha256", "backendQueryReceiptSha256", "ruleLoadReceiptSha256"}, "pipeline")
    eq(pipeline["transport"], "otlp-grpc-mtls", "pipeline transport")
    eq(pipeline["metricTemporality"], "Cumulative", "pipeline temporality")
    eq(pipeline["metricExportIntervalSeconds"], 60, "pipeline export interval")
    integer(pipeline["maximumObservedSilenceSeconds"], "maximum observed silence", 0, 180)
    for name in ("collectorInternalTelemetryHealthy", "backendIngestAndQueryHealthy", "alertEngineSelfMonitoringHealthy", "independentNotificationRouteHealthy"):
        eq(boolean(pipeline[name], f"pipeline {name}"), True, f"pipeline {name}")
    for name in ("collectorReceiptSha256", "backendQueryReceiptSha256", "ruleLoadReceiptSha256"):
        digest(pipeline[name], f"pipeline {name}")
    alert = parse(read(root, ALERT_POLICY_PATH), "materialization alert policy")
    validate_metric_receipts(document["metricReceipts"], alert)
    validate_scenarios(document["syntheticScenarios"])
    custody = obj(document["custody"], "custody")
    keys(custody, {"producerIdentitySha256", "approverIdentitySha256", "approvalReceiptSha256", "protectedArtifactUriSha256", "retentionDays", "repositoryFixture", "liveCollector", "liveBackend", "protectedExternalRunner"}, "custody")
    for name in ("producerIdentitySha256", "approverIdentitySha256", "approvalReceiptSha256", "protectedArtifactUriSha256"):
        digest(custody[name], f"custody {name}")
    if custody["producerIdentitySha256"] == custody["approverIdentitySha256"]:
        fail("producer and approver must be independent.")
    integer(custody["retentionDays"], "retention days", 365, 3650)
    eq(boolean(custody["repositoryFixture"], "repository fixture"), False, "repository fixture")
    eq(boolean(custody["liveCollector"], "live collector"), True, "live collector")
    eq(boolean(custody["liveBackend"], "live backend"), True, "live backend")
    eq(boolean(custody["protectedExternalRunner"], "protected external runner"), True, "protected external runner")
    eq(document["limitations"], LIMITATIONS, "limitations")


def stable(path: Path, maximum: int) -> bytes:
    if path.is_symlink():
        fail(f"{path.name} must not be a symlink.")
    before = path.stat()
    if not stat.S_ISREG(before.st_mode) or before.st_nlink != 1 or before.st_size <= 0 or before.st_size > maximum:
        fail(f"{path.name} must be a bounded regular file.")
    data = path.read_bytes()
    after = path.stat()
    before_identity = (before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns, before.st_nlink)
    after_identity = (after.st_dev, after.st_ino, after.st_size, after.st_mtime_ns, after.st_nlink)
    if len(data) > maximum or before_identity != after_identity:
        fail(f"{path.name} changed during validation.")
    return data


def validate_evidence_directory(
    directory: Path,
    expected: EvidenceExpectations,
    provenance_expected: Any,
    root: Path,
    *,
    gh_path: Path = attestation.GH_PATH,
    expected_gh_sha256: str = attestation.GH_SHA256,
    runner: Callable[..., Any] = attestation.subprocess.run,
    enforce_production_identity: bool = True,
) -> None:
    if directory.is_symlink() or not directory.is_dir():
        fail("evidence directory must be a real directory.")
    before = directory.stat()
    if before.st_nlink < 1:
        fail("evidence directory metadata is invalid.")
    if {item.name for item in directory.iterdir()} != {EVIDENCE_NAME, SIDECAR_NAME, BUNDLE_NAME}:
        fail("evidence directory must contain only the evidence, SHA-256 sidecar, and attestation bundle.")
    data = stable(directory / EVIDENCE_NAME, 2 * 1024 * 1024)
    sidecar = stable(directory / SIDECAR_NAME, 256)
    bundle = stable(directory / BUNDLE_NAME, 16 * 1024 * 1024)
    expected_sidecar = f"{hashlib.sha256(data).hexdigest()}  {EVIDENCE_NAME}\n".encode("ascii")
    if sidecar != expected_sidecar:
        fail("SHA-256 sidecar does not bind exact evidence bytes.")
    try:
        source = data.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise ValueError("evidence must be UTF-8.") from exc
    validate_evidence_document(parse(source, "live evidence"), expected, root)
    after = directory.stat()
    if (before.st_dev, before.st_ino, before.st_mtime_ns) != (after.st_dev, after.st_ino, after.st_mtime_ns):
        fail("evidence directory changed during validation.")
    attestation.verify_attestation(
        data, bundle, provenance_expected, gh_path=gh_path, expected_gh_sha256=expected_gh_sha256,
        runner=runner, enforce_production_identity=enforce_production_identity,
    )


def expectations(args: argparse.Namespace) -> EvidenceExpectations:
    return EvidenceExpectations(
        args.expected_cluster_uid, args.expected_namespace_uid, args.expected_source_commit,
        args.expected_change_id_sha256, args.expected_alert_policy_sha256,
        args.expected_pipeline_health_policy_sha256, args.expected_collector_config_sha256,
        args.expected_backend_rule_group_sha256, args.expected_notification_route_sha256,
    )


def provenance_expectations(args: argparse.Namespace) -> Any:
    return attestation.ProvenanceExpectations(
        args.expected_repository, args.expected_signer_workflow, args.expected_signer_digest,
        args.expected_source_ref, args.expected_source_commit, args.expected_predicate_type,
    )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".", type=Path)
    parser.add_argument("--evidence-dir", type=Path)
    parser.add_argument("--expected-repository")
    parser.add_argument("--expected-signer-workflow")
    parser.add_argument("--expected-signer-digest")
    parser.add_argument("--expected-source-ref")
    parser.add_argument("--expected-predicate-type")
    for name in (
        "cluster-uid", "namespace-uid", "source-commit", "change-id-sha256", "alert-policy-sha256",
        "pipeline-health-policy-sha256", "collector-config-sha256", "backend-rule-group-sha256",
        "notification-route-sha256",
    ):
        parser.add_argument("--expected-" + name)
    args = parser.parse_args()
    try:
        root = args.repository_root.resolve()
        validate_repository(root)
        values = (
            args.expected_cluster_uid, args.expected_namespace_uid, args.expected_source_commit,
            args.expected_change_id_sha256, args.expected_alert_policy_sha256,
            args.expected_pipeline_health_policy_sha256, args.expected_collector_config_sha256,
            args.expected_backend_rule_group_sha256, args.expected_notification_route_sha256,
            args.expected_repository, args.expected_signer_workflow, args.expected_signer_digest,
            args.expected_source_ref, args.expected_predicate_type,
        )
        if args.evidence_dir is None:
            if any(value is not None for value in values):
                fail("external expectations require --evidence-dir.")
        else:
            if any(value is None for value in values):
                fail("every external expectation is required for evidence validation.")
            validate_evidence_directory(
                args.evidence_dir.resolve(), expectations(args), provenance_expectations(args), root
            )
    except (OSError, ValueError) as exc:
        print(f"Restricted-workspace materialization live acceptance contract failed: {exc}", file=sys.stderr)
        return 1
    if args.evidence_dir is None:
        print("Restricted-workspace materialization live acceptance repository contract passed; live evidence not supplied.")
    else:
        print("Restricted-workspace materialization live acceptance evidence and GitHub/Sigstore provenance passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
