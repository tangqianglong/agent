#!/usr/bin/env python3
"""Fail-closed contract for multi-plane OpenTelemetry pipeline health monitoring."""

from __future__ import annotations

import argparse
import hashlib
import re
import stat
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/telemetry-pipeline-health-policy.json"
README_PATH = "deploy/observability/README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
DIAGNOSTICS_PATH = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
SELF_DIAGNOSTICS_PATH = "src/CodingAgent.Api/Observability/AgentOpenTelemetrySelfDiagnostics.cs"
CONFIGMAP_PATH = "deploy/kubernetes/configmap.yaml"
API_DEPLOYMENT_PATH = "deploy/kubernetes/api-deployment.yaml"
WORKER_DEPLOYMENT_PATH = "deploy/kubernetes/worker-deployment.yaml"
WORKFLOWS = (
    ".github/workflows/production-ci.yml",
    ".github/workflows/release-image.yml",
)
VALIDATOR_COMMAND = "python3 tools/ci/validate_telemetry_pipeline_health_policy.py ."
HEARTBEAT = "coding_agent.opentelemetry.pipeline.heartbeat"
SELF_DIAGNOSTICS = "coding_agent.opentelemetry.self_diagnostics.events"
DROPPED = "coding_agent.opentelemetry.items_dropped"
SERVICE_NAMES = ["coding-agent-api", "coding-agent-worker"]
APPLICATION_ATTRIBUTES = ["source", "event_id", "kind", "severity"]
COLLECTOR_METRICS = [
    "otelcol_receiver_accepted_metric_points",
    "otelcol_receiver_refused_metric_points",
    "otelcol_receiver_accepted_spans",
    "otelcol_receiver_refused_spans",
    "otelcol_exporter_enqueue_failed_metric_points",
    "otelcol_exporter_send_failed_metric_points",
    "otelcol_exporter_sent_metric_points",
    "otelcol_exporter_enqueue_failed_spans",
    "otelcol_exporter_send_failed_spans",
    "otelcol_exporter_sent_spans",
    "otelcol_exporter_queue_size",
    "otelcol_exporter_queue_capacity",
]
FORBIDDEN_ATTRIBUTES = {
    "prompt", "source_code", "command", "endpoint", "header", "certificate_path",
    "exception", "credential", "job", "job_id", "session", "session_id", "tenant",
    "message", "payload", "correlation_id",
}


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    path = root / relative
    if not path.is_file():
        fail(f"required telemetry-pipeline contract file is missing: {relative}")
    return path.read_text(encoding="utf-8")


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def require_exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    observed = set(value)
    if observed != expected:
        fail(f"{context} keys must be exactly {sorted(expected)}; observed {sorted(observed)}.")


def require_equal(observed: Any, expected: Any, context: str) -> None:
    if observed != expected:
        fail(f"{context} must be {expected!r}; observed {observed!r}.")


def require_object(value: Any, context: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{context} must be an object.")
    return value


def require_list(value: Any, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be an array.")
    return value


def by_id(values: list[Any], context: str) -> dict[str, dict[str, Any]]:
    result: dict[str, dict[str, Any]] = {}
    for index, raw in enumerate(values):
        value = require_object(raw, f"{context}[{index}]")
        identifier = value.get("id")
        if not isinstance(identifier, str) or not identifier or identifier in result:
            fail(f"{context} ids must be unique non-empty strings.")
        result[identifier] = value
    return result


def by_name(values: list[Any], context: str) -> dict[str, dict[str, Any]]:
    result: dict[str, dict[str, Any]] = {}
    for index, raw in enumerate(values):
        value = require_object(raw, f"{context}[{index}]")
        name = value.get("name")
        if not isinstance(name, str) or not name or name in result:
            fail(f"{context} names must be unique non-empty strings.")
        result[name] = value
    return result


def parse_policy(root: Path) -> dict[str, Any]:
    source = read(root, POLICY_PATH)
    try:
        policy = json.loads(source)
    except (json.JSONDecodeError, UnicodeDecodeError) as error:
        fail(f"telemetry pipeline health policy must be strict JSON: {error}")
    return require_object(policy, "telemetry pipeline health policy root")


def validate(root: Path) -> None:
    policy = parse_policy(root)
    require_exact_keys(
        policy,
        {"schema", "policyId", "reviewedAsOf", "scope", "applicationInstruments",
         "signalPlanes", "alerts", "adapterEvidence", "interpretationConstraints"},
        "telemetry pipeline health policy",
    )
    require_equal(policy["schema"], "coding-agent-telemetry-pipeline-health-policy/v1", "policy schema")
    require_equal(policy["policyId"], "otlp-pipeline-health", "policy id")
    require_equal(policy["reviewedAsOf"], "2026-08-31", "policy review date")

    scope = require_object(policy["scope"], "policy scope")
    require_exact_keys(
        scope,
        {"meterName", "meterVersion", "serviceNames", "transport",
         "metricExportIntervalSeconds", "maximumFreshnessSeconds", "missingTelemetryDisposition"},
        "policy scope",
    )
    require_equal(scope["meterName"], "CodingAgent", "meter name")
    require_equal(scope["meterVersion"], "1.0.0", "meter version")
    require_equal(scope["serviceNames"], SERVICE_NAMES, "service names")
    require_equal(scope["transport"], "otlp-grpc-mtls", "transport")
    require_equal(scope["metricExportIntervalSeconds"], 60, "metric export interval")
    require_equal(scope["maximumFreshnessSeconds"], 180, "maximum freshness")
    require_equal(scope["missingTelemetryDisposition"], "not-healthy", "missing telemetry disposition")

    instruments = by_name(require_list(policy["applicationInstruments"], "application instruments"), "application instruments")
    require_equal(set(instruments), {HEARTBEAT, SELF_DIAGNOSTICS, DROPPED}, "application instrument identities")

    heartbeat = instruments[HEARTBEAT]
    require_exact_keys(heartbeat, {"name", "kind", "unit", "expectedValue", "allowedAttributes", "semantics"}, "heartbeat instrument")
    require_equal(heartbeat["kind"], "observable-gauge", "heartbeat instrument kind")
    require_equal(heartbeat["unit"], "{heartbeat}", "heartbeat unit")
    require_equal(heartbeat["expectedValue"], 1, "heartbeat expected value")
    require_equal(heartbeat["allowedAttributes"], [], "heartbeat allowed attributes")
    require(heartbeat["semantics"], "backend sample time", "heartbeat semantics")

    self_diagnostics = instruments[SELF_DIAGNOSTICS]
    require_exact_keys(self_diagnostics, {"name", "kind", "unit", "allowedAttributes", "allowedAttributeValues", "semantics"}, "self-diagnostic instrument")
    require_equal(self_diagnostics["kind"], "counter", "self-diagnostic instrument kind")
    require_equal(self_diagnostics["unit"], "", "self-diagnostic unit")
    require_equal(self_diagnostics["allowedAttributes"], APPLICATION_ATTRIBUTES, "self-diagnostic allowed attributes")
    require_equal(self_diagnostics["allowedAttributeValues"], {"source": ["sdk", "otlp_exporter"], "severity": ["warning", "error"]}, "self-diagnostic allowed values")

    dropped = instruments[DROPPED]
    require_exact_keys(dropped, {"name", "kind", "unit", "allowedAttributes", "allowedAttributeValues", "semantics"}, "dropped-item instrument")
    require_equal(dropped["kind"], "counter", "dropped-item instrument kind")
    require_equal(dropped["unit"], "{item}", "dropped-item unit")
    require_equal(dropped["allowedAttributes"], APPLICATION_ATTRIBUTES, "dropped-item allowed attributes")
    require_equal(
        dropped["allowedAttributeValues"],
        {"source": ["sdk"], "event_id": [32], "kind": ["batch_queue_full_drop"], "severity": ["warning"]},
        "dropped-item allowed values",
    )
    for instrument in instruments.values():
        attributes = instrument.get("allowedAttributes", [])
        normalized = {str(value).lower() for value in attributes}
        forbidden = sorted(normalized & FORBIDDEN_ATTRIBUTES)
        if forbidden:
            fail(f"application instrument contains forbidden high-cardinality attributes: {forbidden}")

    planes = by_id(require_list(policy["signalPlanes"], "signal planes"), "signal planes")
    require_equal(set(planes), {"application-self-diagnostics", "local-process-log", "collector-internal-telemetry", "backend-ingest-query-freshness"}, "signal plane identities")

    application_plane = planes["application-self-diagnostics"]
    require_exact_keys(application_plane, {"id", "authority", "requiredSignals", "transportIndependence", "silenceIsHealthy"}, "application signal plane")
    require_equal(application_plane["requiredSignals"], [SELF_DIAGNOSTICS, DROPPED], "application required signals")
    require_equal(application_plane["transportIndependence"], "shares-application-otlp-metrics-pipeline", "application transport independence")
    require_equal(application_plane["silenceIsHealthy"], False, "application silence health")

    log_plane = planes["local-process-log"]
    require_exact_keys(log_plane, {"id", "authority", "requiredMessagePrefix", "requiredFields", "independentLogTransportRequired", "forbiddenPayloadClasses"}, "local log signal plane")
    require_equal(log_plane["requiredMessagePrefix"], "OpenTelemetry self-diagnostic failure.", "local log message prefix")
    require_equal(log_plane["requiredFields"], ["source", "event_id", "kind", "severity", "occurrence_count", "suppressed_count"], "local log fields")
    require_equal(log_plane["independentLogTransportRequired"], True, "independent log transport requirement")
    require_equal(log_plane["forbiddenPayloadClasses"], ["endpoint", "header", "certificate_path", "exception", "telemetry_payload", "credential", "job", "tenant"], "forbidden log payload classes")

    collector_plane = planes["collector-internal-telemetry"]
    require_exact_keys(collector_plane, {"id", "authority", "signals", "requiredMetricFamilies", "collectorVersionAndNameMappingRequired", "independentScrapeOrExportRouteRequired", "maximumTelemetrySilenceSeconds", "silenceDisposition"}, "collector signal plane")
    require_equal(collector_plane["signals"], ["metrics", "spans"], "collector signals")
    require_equal(collector_plane["requiredMetricFamilies"], COLLECTOR_METRICS, "collector metric families")
    require_equal(collector_plane["collectorVersionAndNameMappingRequired"], True, "collector mapping requirement")
    require_equal(collector_plane["independentScrapeOrExportRouteRequired"], True, "collector independent route requirement")
    require_equal(collector_plane["maximumTelemetrySilenceSeconds"], 180, "collector telemetry silence")
    require_equal(collector_plane["silenceDisposition"], "not-healthy", "collector silence disposition")

    backend_plane = planes["backend-ingest-query-freshness"]
    require_exact_keys(backend_plane, {"id", "authority", "heartbeatInstrument", "requiredServiceNames", "queryIntervalSeconds", "maximumSampleAgeSeconds", "independentNotificationRouteRequired", "alertEngineSelfMonitoringRequired", "silenceDisposition"}, "backend freshness signal plane")
    require_equal(backend_plane["heartbeatInstrument"], HEARTBEAT, "backend heartbeat instrument")
    require_equal(backend_plane["requiredServiceNames"], SERVICE_NAMES, "backend service coverage")
    require_equal(backend_plane["queryIntervalSeconds"], 60, "backend query interval")
    require_equal(backend_plane["maximumSampleAgeSeconds"], 180, "backend maximum sample age")
    require_equal(backend_plane["independentNotificationRouteRequired"], True, "independent notification route requirement")
    require_equal(backend_plane["alertEngineSelfMonitoringRequired"], True, "alert engine self-monitoring requirement")
    require_equal(backend_plane["silenceDisposition"], "not-healthy", "backend silence disposition")

    alerts = by_id(require_list(policy["alerts"], "alerts"), "alerts")
    expected_alert_ids = {
        "application-self-diagnostic-error", "application-items-dropped", "local-process-self-diagnostic",
        "collector-refused-or-export-failed", "collector-queue-sustained-warning",
        "collector-queue-saturated-critical", "backend-heartbeat-stale",
    }
    require_equal(set(alerts), expected_alert_ids, "alert identities")
    for alert_id, alert in alerts.items():
        if alert.get("onMissingTelemetry") not in {
            "not-healthy", "evaluate-backend-freshness-as-not-healthy", "evaluate-log-route-health-as-not-healthy"
        }:
            fail(f"alert {alert_id} must fail closed on missing telemetry.")

    require_equal(alerts["application-self-diagnostic-error"].get("requiredFilter"), {"severity": "error"}, "application error alert filter")
    require_equal(alerts["application-self-diagnostic-error"].get("evaluationWindowSeconds"), 120, "application error alert window")
    require_equal(alerts["application-items-dropped"].get("requiredFilter"), {"kind": "batch_queue_full_drop"}, "dropped-item alert filter")
    require_equal(alerts["application-items-dropped"].get("evaluationWindowSeconds"), 120, "dropped-item alert window")
    require_equal(alerts["local-process-self-diagnostic"].get("evaluationWindowSeconds"), 120, "local log alert window")
    require_equal(alerts["collector-refused-or-export-failed"].get("metricNameMatch"), ["otelcol_receiver_refused_*", "otelcol_exporter_enqueue_failed_*", "otelcol_exporter_send_failed_*"], "collector failure alert metric match")
    require_equal(alerts["collector-refused-or-export-failed"].get("evaluationWindowSeconds"), 120, "collector failure alert window")
    require_equal(alerts["collector-queue-sustained-warning"].get("threshold"), 0.8, "collector queue warning threshold")
    require_equal(alerts["collector-queue-sustained-warning"].get("evaluationWindowSeconds"), 300, "collector queue warning window")
    require_equal(alerts["collector-queue-sustained-warning"].get("requiredConsecutiveEvaluations"), 5, "collector queue warning evaluations")
    require_equal(alerts["collector-queue-saturated-critical"].get("threshold"), 1.0, "collector queue critical threshold")
    require_equal(alerts["collector-queue-saturated-critical"].get("evaluationWindowSeconds"), 120, "collector queue critical window")
    require_equal(alerts["collector-queue-saturated-critical"].get("requiredConsecutiveEvaluations"), 2, "collector queue critical evaluations")
    stale = alerts["backend-heartbeat-stale"]
    require_equal(stale.get("requiredServiceCoverage"), SERVICE_NAMES, "heartbeat alert service coverage")
    require_equal(stale.get("thresholdSeconds"), 180, "heartbeat stale threshold")
    require_equal(stale.get("evaluationWindowSeconds"), 180, "heartbeat stale window")

    evidence = require_object(policy["adapterEvidence"], "adapter evidence")
    require_exact_keys(evidence, {"requiredFields", "requiredSyntheticFaults", "repositoryBaseContainsBackendSpecificRules"}, "adapter evidence")
    require_equal(
        evidence["requiredFields"],
        ["collector_distribution_and_version", "exact_application_metric_name_mapping", "exact_collector_metric_name_mapping", "application_heartbeat_queries", "collector_health_queries", "local_log_query_and_independent_route", "alert_windows_and_missing_data_behavior", "notification_routes_and_alert_engine_health", "synthetic_fault_results", "owner_and_review_timestamp"],
        "adapter evidence fields",
    )
    require_equal(
        evidence["requiredSyntheticFaults"],
        ["unreachable-collector", "slow-collector", "collector-429-or-5xx", "application-batch-queue-overflow", "collector-queue-saturation", "collector-restart", "backend-ingest-stall", "alert-engine-or-notification-route-failure"],
        "adapter synthetic faults",
    )
    require_equal(evidence["repositoryBaseContainsBackendSpecificRules"], False, "backend-specific rule boundary")

    constraints = require_list(policy["interpretationConstraints"], "interpretation constraints")
    required_constraints = (
        "cannot prove their own delivery",
        "does not prove backend ingest or query freshness",
        "does not prove trace completeness",
        "is not healthy",
        "does not require Prometheus",
        "not a production delivery receipt",
    )
    joined_constraints = "\n".join(str(value) for value in constraints)
    for fragment in required_constraints:
        require(joined_constraints, fragment, "interpretation constraints")

    diagnostics = read(root, DIAGNOSTICS_PATH)
    require(diagnostics, f'"{HEARTBEAT}"', "AgentDiagnostics heartbeat identity")
    require(diagnostics, "CreateObservableGauge<long>", "AgentDiagnostics heartbeat kind")
    require(diagnostics, "static () => 1", "AgentDiagnostics heartbeat constant callback")
    require(diagnostics, '"{heartbeat}"', "AgentDiagnostics heartbeat unit")
    require(diagnostics, f'"{SELF_DIAGNOSTICS}"', "AgentDiagnostics self-diagnostic identity")
    require(diagnostics, f'"{DROPPED}"', "AgentDiagnostics dropped-item identity")

    self_diagnostics_source = read(root, SELF_DIAGNOSTICS_PATH)
    for fragment in (
        '"source"', '"event_id"', '"kind"', '"severity"',
        '"OpenTelemetry self-diagnostic failure.',
        '(32, "batch_queue_full_drop")',
        "Raw EventSource payloads are never forwarded.",
    ):
        require(self_diagnostics_source, fragment, "OpenTelemetry self-diagnostics source")
    for forbidden in ("{Endpoint}", "{Header}", "{CertificatePath}", "{Exception}", "{Payload}"):
        if forbidden in self_diagnostics_source:
            fail(f"OpenTelemetry self-diagnostics source must not log raw payload field {forbidden}.")

    configmap = read(root, CONFIGMAP_PATH)
    require(configmap, 'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "60000"', "Kubernetes telemetry configuration")
    require(configmap, 'OpenTelemetry__SelfDiagnosticsLogIntervalSeconds: "60"', "Kubernetes telemetry configuration")
    require(configmap, 'OpenTelemetry__RequireMutualTlsInProduction: "true"', "Kubernetes telemetry configuration")
    require(
        read(root, API_DEPLOYMENT_PATH),
        "- name: OpenTelemetry__ServiceName\n              value: coding-agent-api",
        "API telemetry service name",
    )
    require(
        read(root, WORKER_DEPLOYMENT_PATH),
        "- name: OpenTelemetry__ServiceName\n              value: coding-agent-worker",
        "Worker telemetry service name",
    )

    readme = read(root, README_PATH)
    for fragment in ("telemetry-pipeline-health-policy.json", "four signal planes", "does not require Prometheus", "cannot self-prove delivery"):
        require(readme, fragment, "observability README")
    runbook = read(root, RUNBOOK_PATH)
    for fragment in ("## 49 OpenTelemetry pipeline health", HEARTBEAT, "not-healthy", "independent log route", "Collector internal telemetry", "alert engine"):
        require(runbook, fragment, "operations runbook")
    deployment = read(root, DEPLOYMENT_DOC_PATH)
    for fragment in ("Telemetry pipeline health adapter evidence", POLICY_PATH, "synthetic fault", "live production acceptance pending"):
        require(deployment, fragment, "production deployment guide")
    for workflow in WORKFLOWS:
        require(read(root, workflow), VALIDATOR_COMMAND, f"workflow {workflow}")
    _validate_shutdown_isolation(root)
    _validate_selfdiag_dispatch(root)


SHUTDOWN_SERVICE_PATH = "src/CodingAgent.Api/Observability/AgentTelemetryShutdownService.cs"
# Reviewed executable tokens: single owner, synchronous provider lifetime, two typed records,
# one context-suppressed consumer, physical retention, no retry or inline logger fallback.
# Changing this pin requires review plus the real blocked-callback and mutation regressions.
# Round400: real provider Shutdown replaces ForceFlush. SDK in-flight/periodic lifecycle
# regressions and explicit ForceFlush-downgrade mutations accompany this reviewed pin.
SHUTDOWN_REVIEWED_SHA256 = "6eb1520561f9b999329da7e1aae6b901389b7f85276e2c90263a001bc132acff"


def _shutdown_tokens(source: str) -> str:
    tokens = re.findall(r'"(?:\\.|[^"\\])*"|//[^\n]*|/\*.*?\*/|[^\s]', source, flags=re.S)
    return "".join(token for token in tokens if not token.startswith(("//", "/*")))


def _validate_shutdown_isolation(root: Path) -> None:
    path = root / SHUTDOWN_SERVICE_PATH
    try:
        current = root
        for part in Path(SHUTDOWN_SERVICE_PATH).parts:
            current = current / part
            metadata = current.lstat()
            if stat.S_ISLNK(metadata.st_mode) or getattr(metadata, "st_file_attributes", 0) & 0x400:
                fail("shutdown isolation source must not traverse a symlink or reparse point")
        if not stat.S_ISREG(path.lstat().st_mode):
            fail("shutdown isolation source must be a regular file")
        source = path.read_text(encoding="utf-8-sig")
    except (OSError, UnicodeError) as error:
        raise ValueError("shutdown isolation source is missing or unreadable") from error
    observed = hashlib.sha256(_shutdown_tokens(source).encode("utf-8")).hexdigest()
    if observed != SHUTDOWN_REVIEWED_SHA256:
        fail("shutdown isolation executable contract changed; review single-flight, provider lifetime and bounded diagnostics")
    for relative in (README_PATH, RUNBOOK_PATH):
        text = read(root, relative)
        for fragment in (
            "two retained diagnostic records including the active callback",
            "first StopAsync invocation owns cancellation",
            "Provider callbacks remain synchronous",
            "logging-provider disposal",
            "live production acceptance pending",
        ):
            require(text, fragment, "shutdown isolation documentation")



# Reviewed executable pins complement the actual SDK/blocked-observer/close-race tests.
# Primitive accounting is independent of AgentDiagnostics type initialization.
SELFDIAG_REVIEWED = {'src/CodingAgent.Api/Observability/AgentOpenTelemetrySelfDiagnostics.cs': '81f9cd66e308eba525f59232a7a5039c95c00604aff11edd14479224f7c0fbc0', 'src/CodingAgent.Api/Observability/SelfDiagnosticDispatcher.cs': 'ce30f3e01b46f847efc6b40dc2d67eaa7ff133202d23f92cd7ae8b879e963985', 'src/CodingAgent.Application/Observability/AgentSelfDiagnosticDispatchDiagnostics.cs': '6f8c04d82ec9d46ae4087b61e20cc503ac6740e4d5a374b57162abeaaa93be50'}
SELFDIAG_INSTRUMENT_SEGMENTS = (('    public static readonly ObservableGauge<long> SelfDiagnosticDispatchRetained =', '    public static readonly ObservableCounter<long> SqlProjectLockCleanupDispatchRejections'), ('    private static IEnumerable<Measurement<long>> ObserveSelfDiagnosticDispatch(', '    private static bool TryAdjustNonNegative('))
SELFDIAG_INSTRUMENT_SHA256 = '3f6347a6a803b22ad4f9b8821630618cf35ec41c62e8ad2662ecf5d7fc3b26ad'


def _read_selfdiag_source(root: Path, relative: str) -> str:
    try:
        current = root
        for part in Path(relative).parts:
            current = current / part
            metadata = current.lstat()
            if stat.S_ISLNK(metadata.st_mode) or getattr(metadata, "st_file_attributes", 0) & 0x400:
                fail("self-diagnostic dispatch source must not traverse a symlink or reparse point")
        if not stat.S_ISREG(current.lstat().st_mode):
            fail("self-diagnostic dispatch source must be a regular file")
        return current.read_text(encoding="utf-8-sig")
    except (OSError, UnicodeError) as error:
        raise ValueError("self-diagnostic dispatch source missing or unreadable") from error


def _validate_selfdiag_dispatch(root: Path) -> None:
    for relative, expected in SELFDIAG_REVIEWED.items():
        source = _read_selfdiag_source(root, relative)
        if hashlib.sha256(_shutdown_tokens(source).encode("utf-8")).hexdigest() != expected:
            fail("self-diagnostic dispatch executable contract changed; review typed bounded dispatch, recursion, physical retention and primitive accounting")
    source = _read_selfdiag_source(root, "src/CodingAgent.Application/Observability/AgentDiagnostics.cs")
    segments = []
    for start, end in SELFDIAG_INSTRUMENT_SEGMENTS:
        if source.count(start) != 1 or source.count(end) != 1 or source.index(start) >= source.index(end):
            fail("self-diagnostic dispatch instrument boundaries changed")
        segments.append(source[source.index(start):source.index(end)])
    if hashlib.sha256(_shutdown_tokens("".join(segments)).encode("utf-8")).hexdigest() != SELFDIAG_INSTRUMENT_SHA256:
        fail("self-diagnostic dispatch instrument semantics changed")
    for relative in (README_PATH, RUNBOOK_PATH):
        for fragment in (
            "64-record dispatchers",
            "keeps the EventListener enabled for",
            "active retention lasts until the callback actually returns",
            "primitive-only state holder",
            "recursive_rejected",
            "not a guarantee of delivery",
            "live production acceptance pending",
        ):
            require(read(root, relative), fragment, "self-diagnostic dispatch documentation")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".")
    arguments = parser.parse_args()
    try:
        validate(Path(arguments.root).resolve())
    except ValueError as error:
        print(f"telemetry pipeline health policy contract failed: {error}", file=sys.stderr)
        return 1
    print("telemetry pipeline health policy contract passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
