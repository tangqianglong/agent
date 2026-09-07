from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_telemetry_pipeline_health_policy.py"
SPEC = importlib.util.spec_from_file_location("telemetry_pipeline_health_policy_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)


class TelemetryPipelineHealthPolicyContractTests(unittest.TestCase):
    files = (
        "deploy/observability/telemetry-pipeline-health-policy.json",
        "deploy/observability/README.md",
        "docs/operations-runbook.md",
        "docs/production-deployment.md",
        "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
        "src/CodingAgent.Api/Observability/AgentOpenTelemetrySelfDiagnostics.cs",
        "src/CodingAgent.Api/Observability/AgentTelemetryShutdownService.cs",
        "src/CodingAgent.Api/Observability/SelfDiagnosticDispatcher.cs",
        "src/CodingAgent.Application/Observability/AgentSelfDiagnosticDispatchDiagnostics.cs",
        "deploy/kubernetes/configmap.yaml",
        "deploy/kubernetes/api-deployment.yaml",
        "deploy/kubernetes/worker-deployment.yaml",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
    )

    def create_fixture(self, root: Path) -> None:
        for relative in self.files:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)

    @staticmethod
    def load_policy(root: Path) -> dict:
        return json.loads((root / contract.POLICY_PATH).read_text(encoding="utf-8"))

    @staticmethod
    def save_policy(root: Path, policy: dict) -> None:
        (root / contract.POLICY_PATH).write_text(
            json.dumps(policy, indent=2, ensure_ascii=False) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(
                f"Mutation precondition failed for {relative}: expected one {old!r}, observed {text.count(old)}"
            )
        path.write_text(text.replace(old, new), encoding="utf-8", newline="\n")

    def mutate_policy(self, root: Path, mutation) -> None:
        policy = self.load_policy(root)
        mutation(policy)
        self.save_policy(root, policy)

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    @staticmethod
    def plane(policy: dict, identifier: str) -> dict:
        return next(value for value in policy["signalPlanes"] if value["id"] == identifier)

    @staticmethod
    def alert(policy: dict, identifier: str) -> dict:
        return next(value for value in policy["alerts"] if value["id"] == identifier)

    @staticmethod
    def instrument(policy: dict, name: str) -> dict:
        return next(value for value in policy["applicationInstruments"] if value["name"] == name)

    def test_accepts_repository_contract(self) -> None:
        contract.validate(REPOSITORY_ROOT)

    def test_rejects_heartbeat_identity_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.instrument(policy, contract.HEARTBEAT).update(name="coding_agent.opentelemetry.heartbeat")),
            "application instrument identities",
        )

    def test_rejects_heartbeat_attributes(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.instrument(policy, contract.HEARTBEAT)["allowedAttributes"].append("job_id")),
            "heartbeat allowed attributes",
        )

    def test_rejects_heartbeat_non_constant_value(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.instrument(policy, contract.HEARTBEAT).update(expectedValue=0)),
            "heartbeat expected value",
        )

    def test_rejects_missing_application_plane(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: policy["signalPlanes"].pop(0)),
            "signal plane identities",
        )

    def test_rejects_application_plane_claiming_independence(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "application-self-diagnostics").update(transportIndependence="independent")),
            "application transport independence",
        )

    def test_rejects_healthy_application_silence(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "application-self-diagnostics").update(silenceIsHealthy=True)),
            "application silence health",
        )

    def test_rejects_non_independent_log_transport(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "local-process-log").update(independentLogTransportRequired=False)),
            "independent log transport requirement",
        )

    def test_rejects_raw_log_payload_class_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "local-process-log")["forbiddenPayloadClasses"].remove("credential")),
            "forbidden log payload classes",
        )

    def test_rejects_missing_collector_export_failure_metric(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "collector-internal-telemetry")["requiredMetricFamilies"].remove("otelcol_exporter_send_failed_spans")),
            "collector metric families",
        )

    def test_rejects_collector_mapping_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "collector-internal-telemetry").update(collectorVersionAndNameMappingRequired=False)),
            "collector mapping requirement",
        )

    def test_rejects_collector_shared_monitoring_route(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "collector-internal-telemetry").update(independentScrapeOrExportRouteRequired=False)),
            "collector independent route requirement",
        )

    def test_rejects_excessive_collector_silence(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "collector-internal-telemetry").update(maximumTelemetrySilenceSeconds=600)),
            "collector telemetry silence",
        )

    def test_rejects_missing_worker_freshness_coverage(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "backend-ingest-query-freshness")["requiredServiceNames"].remove("coding-agent-worker")),
            "backend service coverage",
        )

    def test_rejects_excessive_backend_sample_age(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "backend-ingest-query-freshness").update(maximumSampleAgeSeconds=600)),
            "backend maximum sample age",
        )

    def test_rejects_notification_route_independence_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "backend-ingest-query-freshness").update(independentNotificationRouteRequired=False)),
            "independent notification route requirement",
        )

    def test_rejects_alert_engine_self_monitoring_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.plane(policy, "backend-ingest-query-freshness").update(alertEngineSelfMonitoringRequired=False)),
            "alert engine self-monitoring requirement",
        )

    def test_rejects_dropped_item_alert_window_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.alert(policy, "application-items-dropped").update(evaluationWindowSeconds=600)),
            "dropped-item alert window",
        )

    def test_rejects_collector_warning_threshold_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.alert(policy, "collector-queue-sustained-warning").update(threshold=0.95)),
            "collector queue warning threshold",
        )

    def test_rejects_collector_critical_threshold_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.alert(policy, "collector-queue-saturated-critical").update(threshold=0.99)),
            "collector queue critical threshold",
        )

    def test_rejects_heartbeat_alert_healthy_missing_data(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: self.alert(policy, "backend-heartbeat-stale").update(onMissingTelemetry="healthy")),
            "must fail closed",
        )

    def test_rejects_missing_alert_route_failure_fault(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: policy["adapterEvidence"]["requiredSyntheticFaults"].remove("alert-engine-or-notification-route-failure")),
            "adapter synthetic faults",
        )

    def test_rejects_backend_specific_rule_in_base(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda policy: policy["adapterEvidence"].update(repositoryBaseContainsBackendSpecificRules=True)),
            "backend-specific rule boundary",
        )

    def test_rejects_source_heartbeat_callback_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.DIAGNOSTICS_PATH, "static () => 1", "static () => 0"),
            "heartbeat constant callback",
        )

    def test_rejects_source_heartbeat_unit_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.DIAGNOSTICS_PATH, '"{heartbeat}"', '"1"'),
            "heartbeat unit",
        )

    def test_rejects_metric_export_interval_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.CONFIGMAP_PATH, 'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "60000"', 'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "120000"'),
            "Kubernetes telemetry configuration",
        )

    def test_rejects_api_service_name_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.API_DEPLOYMENT_PATH, "value: coding-agent-api", "value: coding-agent"),
            "API telemetry service name",
        )

    def test_rejects_worker_service_name_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.WORKER_DEPLOYMENT_PATH, "- name: OpenTelemetry__ServiceName\n              value: coding-agent-worker", "- name: OpenTelemetry__ServiceName\n              value: coding-agent"),
            "Worker telemetry service name",
        )

    def test_rejects_runbook_missing_not_healthy_semantics(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.RUNBOOK_PATH, "independent log route", "shared log route"),
            "independent log route",
        )

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, ".github/workflows/production-ci.yml", contract.VALIDATOR_COMMAND, "python3 -c \"print('skip telemetry health policy')\""),
            "workflow .github/workflows/production-ci.yml",
        )

    def test_rejects_release_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, ".github/workflows/release-image.yml", contract.VALIDATOR_COMMAND, "python3 -c \"print('skip telemetry health policy')\""),
            "workflow .github/workflows/release-image.yml",
        )


if __name__ == "__main__":
    unittest.main()
