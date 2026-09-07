from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_collector_reliable_delivery_policy.py"
SPEC = importlib.util.spec_from_file_location("collector_reliable_delivery_policy_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)


class CollectorReliableDeliveryPolicyContractTests(unittest.TestCase):
    files = (
        "deploy/observability/collector-reliable-delivery-policy.json",
        "deploy/observability/telemetry-pipeline-health-policy.json",
        "deploy/observability/README.md",
        "docs/operations-runbook.md",
        "docs/production-deployment.md",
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
    def load_json(root: Path, relative: str) -> dict:
        return json.loads((root / relative).read_text(encoding="utf-8"))

    @staticmethod
    def save_json(root: Path, relative: str, value: dict) -> None:
        (root / relative).write_text(
            json.dumps(value, indent=2, ensure_ascii=False) + "\n",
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
        policy = self.load_json(root, contract.POLICY_PATH)
        mutation(policy)
        self.save_json(root, contract.POLICY_PATH, policy)

    def mutate_health_policy(self, root: Path, mutation) -> None:
        policy = self.load_json(root, contract.HEALTH_POLICY_PATH)
        mutation(policy)
        self.save_json(root, contract.HEALTH_POLICY_PATH, policy)

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(root)

    def test_accepts_repository_contract(self) -> None:
        contract.validate(REPOSITORY_ROOT)

    def test_rejects_schema_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p.update(schema="v2")), "policy schema")

    def test_rejects_review_date_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p.update(reviewedAsOf="2026-01-01")), "policy review date")

    def test_rejects_service_scope_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["scope"]["serviceNames"].pop()), "scope service names")

    def test_rejects_repository_collector_deployment_claim(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["scope"].update(repositoryDeploysCollector=True)), "Collector deployment boundary")

    def test_rejects_collector_adapter_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["scope"].update(collectorAdapterRequired=False)), "Collector adapter requirement")

    def test_rejects_exactly_once_delivery_model(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["scope"].update(deliveryModel="exactly-once")), "delivery model")

    def test_rejects_exactly_once_claim(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["scope"].update(exactlyOnceClaimAllowed=True)), "exactly-once claim boundary")

    def test_rejects_backend_receipt_claim(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["scope"].update(backendReceiptClaimAllowed=True)), "backend receipt claim boundary")

    def test_rejects_collector_tag_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["upstreamBaseline"]["collector"].update(tag="main")), "upstream open-telemetry/opentelemetry-collector tag")

    def test_rejects_contrib_commit_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["upstreamBaseline"]["contrib"].update(commit="0" * 40)), "upstream open-telemetry/opentelemetry-collector-contrib commit")

    def test_rejects_upstream_source_hash_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["upstreamBaseline"]["references"][0].update(sha256="0" * 64)), "pinned upstream source references")

    def test_rejects_semantic_diff_gate_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["upstreamBaseline"].update(exactVersionOrReviewedSemanticDiffRequired=False)), "upstream semantic-diff gate")

    def test_rejects_auth_context_diff_topic_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["upstreamBaseline"]["requiredSemanticDiffTopics"].remove("auth-extension-context-persistence")), "upstream semantic-diff topics")

    def test_rejects_exact_version_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["collectorDistribution"].update(exactVersionRequired=False)), "Collector distribution exactVersionRequired")

    def test_rejects_image_digest_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["collectorDistribution"].update(exactImageDigestRequired=False)), "Collector distribution exactImageDigestRequired")

    def test_rejects_rendered_config_digest_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["collectorDistribution"].update(renderedConfigDigestRequired=False)), "Collector distribution renderedConfigDigestRequired")

    def test_rejects_file_storage_component_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["collectorDistribution"]["componentInventoryRequired"].remove("file_storage")), "Collector component inventory")

    def test_rejects_file_storage_stability_drift(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["collectorDistribution"].update(fileStorageStabilityAcceptance="stable")), "file-storage stability acceptance")

    def test_rejects_disabled_sending_queue(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["sendingQueue"].update(enabled=False)), "sending queue enabled")

    def test_rejects_in_memory_queue(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["sendingQueue"].update(storageComponent="memory")), "sending queue storage component")

    def test_rejects_implicit_storage_reference(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["sendingQueue"].update(storageReferenceRequired=False)), "sending queue storageReferenceRequired")

    def test_rejects_implicit_queue_size(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["sendingQueue"].update(queueSizeExplicitAndPositive=False)), "sending queue queueSizeExplicitAndPositive")

    def test_rejects_implicit_overflow_behavior(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["sendingQueue"].update(blockOnOverflowExplicit=False)), "sending queue blockOnOverflowExplicit")

    def test_rejects_enqueue_failure_as_retried(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["sendingQueue"].update(enqueueFailureDisposition="retry")), "enqueue failure disposition")

    def test_rejects_enqueue_failure_metric_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["sendingQueue"]["enqueueFailureMetrics"].pop()), "enqueue failure metrics")

    def test_rejects_capacity_headroom_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["sendingQueue"]["capacityModelRequired"].remove("headroom")), "queue capacity model")

    def test_rejects_disabled_retry(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["retry"].update(enabled=False)), "retry enabled")

    def test_rejects_unbounded_retry_elapsed_time(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["retry"].update(maxElapsedTimeMustBeFiniteAndPositive=False)), "retry maxElapsedTimeMustBeFiniteAndPositive")

    def test_rejects_zero_elapsed_time_permission(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["retry"].update(zeroMeansUnboundedAndIsForbidden=False)), "retry zeroMeansUnboundedAndIsForbidden")

    def test_rejects_permanent_error_retry_claim(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["retry"].update(permanentErrorDisposition="retry-forever")), "permanent error disposition")

    def test_rejects_retry_exhaustion_success_claim(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["retry"].update(exhaustedRetryDisposition="delivered")), "retry exhaustion disposition")

    def test_rejects_throttling_fault_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["retry"].update(throttlingDelayMustBeHonoredAndTested=False)), "retry throttlingDelayMustBeHonoredAndTested")

    def test_rejects_ephemeral_storage(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["fileStorage"].update(ephemeralVolumeAllowed=True)), "ephemeral volume boundary")

    def test_rejects_shared_storage_writer(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["fileStorage"].update(singleCollectorWriterPerPath=False)), "file storage singleCollectorWriterPerPath")

    def test_rejects_fsync_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["fileStorage"].update(fsyncRequired=False)), "file storage fsyncRequired")

    def test_rejects_unbounded_storage_size(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["fileStorage"].update(finitePositiveMaxSizeRequired=False)), "file storage finitePositiveMaxSizeRequired")

    def test_rejects_silent_storage_recreate(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["fileStorage"].update(silentRecreateAllowed=True)), "silent storage recreate boundary")

    def test_rejects_auth_context_persistence_claim(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["securityBoundary"].update(authExtensionContextPersistenceAllowed=True)), "auth-extension context persistence boundary")

    def test_rejects_exporter_auth_restart_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["securityBoundary"].update(exporterAuthenticationMustBeReacquiredAfterRestart=False)), "exporter authentication restart boundary")

    def test_rejects_credentials_in_queue(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["securityBoundary"].update(credentialMaterialInQueueForbidden=False)), "credential material queue boundary")

    def test_rejects_cross_tenant_shared_queue(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["securityBoundary"].update(crossTenantSharedQueueAllowed=True)), "cross-tenant queue boundary")

    def test_rejects_disk_full_fault_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["failureRecovery"]["requiredSyntheticFaults"].remove("disk-full")), "required synthetic faults")

    def test_rejects_permanent_error_fault_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["failureRecovery"]["requiredSyntheticFaults"].remove("permanent-export-error")), "required synthetic faults")

    def test_rejects_duplicate_assertion_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["failureRecovery"]["requiredAssertions"].remove("duplicate-detection-and-downstream-tolerance")), "required recovery assertions")

    def test_rejects_live_fault_evidence_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["failureRecovery"].update(liveFaultEvidenceRequired=False)), "live fault evidence requirement")

    def test_rejects_shared_monitoring_route(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["independentMonitoring"].update(independentFromApplicationOtlpPipeline=False)), "independent monitoring route")

    def test_rejects_basic_collector_telemetry(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["independentMonitoring"].update(detailedCollectorTelemetryRequired=False)), "detailed Collector telemetry")

    def test_rejects_send_failure_metric_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["independentMonitoring"]["requiredMetrics"].remove("otelcol_exporter_send_failed_spans")), "Collector reliability metrics")

    def test_rejects_permanent_error_attribute_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["independentMonitoring"]["sendFailureAttributesRequired"].remove("error.permanent")), "send-failure attributes")

    def test_rejects_storage_alert_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["independentMonitoring"]["requiredAlerts"].remove("storage-io-or-corruption")), "Collector reliability alerts")

    def test_rejects_healthy_missing_telemetry(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["independentMonitoring"].update(missingTelemetryDisposition="healthy")), "missing Collector telemetry disposition")

    def test_rejects_evidence_field_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["adapterEvidence"]["requiredFields"].pop()), "adapter evidence fields")

    def test_rejects_backend_adapter_opt_out(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["adapterEvidence"].update(backendSpecificAdapterRequired=False)), "backend-specific adapter requirement")

    def test_rejects_exactly_once_constraint_removal(self) -> None:
        self.validate_mutation(lambda root: self.mutate_policy(root, lambda p: p["interpretationConstraints"].pop(3)), "exactly-once claims are forbidden")

    def test_rejects_health_policy_monitoring_independence_drift(self) -> None:
        def mutation(root: Path) -> None:
            self.mutate_health_policy(
                root,
                lambda p: next(v for v in p["signalPlanes"] if v["id"] == "collector-internal-telemetry").update(independentScrapeOrExportRouteRequired=False),
            )
        self.validate_mutation(mutation, "telemetry health Collector monitoring independence")

    def test_rejects_health_policy_metric_removal(self) -> None:
        def mutation(root: Path) -> None:
            self.mutate_health_policy(
                root,
                lambda p: next(v for v in p["signalPlanes"] if v["id"] == "collector-internal-telemetry")["requiredMetricFamilies"].remove("otelcol_exporter_queue_capacity"),
            )
        self.validate_mutation(mutation, "telemetry health Collector metric families")

    def test_rejects_readme_contract_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, contract.README_PATH, "collector-reliable-delivery-policy.json", "collector-policy.json"), "observability README")

    def test_rejects_runbook_fault_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, contract.RUNBOOK_PATH, "disk-full", "disk pressure"), "operations runbook")

    def test_rejects_deployment_evidence_heading_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, contract.DEPLOYMENT_DOC_PATH, "## Collector reliable-delivery adapter evidence", "## Collector adapter evidence"), "production deployment guide")

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, ".github/workflows/production-ci.yml", contract.VALIDATOR_COMMAND, "python3 -c \"print('skip collector reliability')\""), "workflow .github/workflows/production-ci.yml")

    def test_rejects_release_gate_removal(self) -> None:
        self.validate_mutation(lambda root: self.replace_once(root, ".github/workflows/release-image.yml", contract.VALIDATOR_COMMAND, "python3 -c \"print('skip collector reliability')\""), "workflow .github/workflows/release-image.yml")


if __name__ == "__main__":
    unittest.main()
