#!/usr/bin/env python3
"""Fail-closed contract for Collector persistent queue, retry, and storage reliability."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/collector-reliable-delivery-policy.json"
HEALTH_POLICY_PATH = "deploy/observability/telemetry-pipeline-health-policy.json"
README_PATH = "deploy/observability/README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
WORKFLOWS = (
    ".github/workflows/production-ci.yml",
    ".github/workflows/release-image.yml",
)
VALIDATOR_COMMAND = "python3 tools/ci/validate_collector_reliable_delivery_policy.py ."
SERVICE_NAMES = ["coding-agent-api", "coding-agent-worker"]
ENQUEUE_METRICS = [
    "otelcol_exporter_enqueue_failed_metric_points",
    "otelcol_exporter_enqueue_failed_spans",
]
REQUIRED_METRICS = [
    *ENQUEUE_METRICS,
    "otelcol_exporter_send_failed_metric_points",
    "otelcol_exporter_send_failed_spans",
    "otelcol_exporter_queue_size",
    "otelcol_exporter_queue_capacity",
]
UPSTREAM_REFERENCES = [
    {
        "repository": "open-telemetry/opentelemetry-collector",
        "path": "exporter/exporterhelper/README.md",
        "sha256": "fe649894ec201649c5ac08e7b226423a6f7eed16b7022bed39f2ff8a6bd8b6b8",
    },
    {
        "repository": "open-telemetry/opentelemetry-collector",
        "path": "exporter/exporterhelper/internal/retry_sender.go",
        "sha256": "bc7ec771e845e50c87d86985e9469e061b7d3e73c26d0b631eb291a0ce1906df",
    },
    {
        "repository": "open-telemetry/opentelemetry-collector-contrib",
        "path": "extension/storage/filestorage/README.md",
        "sha256": "ba6b58efb9ed9a6bbb7e9a684733d7ae2a2a7cd1764915ce00aa37d8234d14bd",
    },
    {
        "repository": "open-telemetry/opentelemetry-collector-contrib",
        "path": "extension/storage/filestorage/config.go",
        "sha256": "3bd82f641c52d97a16de8c1b19c365899d82ec5e59df34a19bdab693fb730853",
    },
]
SEMANTIC_DIFF_TOPICS = [
    "queue-overflow-and-enqueue-failure",
    "persistent-queue-restart-recovery",
    "retry-backoff-and-exhaustion",
    "permanent-error-classification",
    "auth-extension-context-persistence",
    "file-storage-corruption-and-recreate",
    "internal-telemetry-name-and-attribute-mapping",
]
SYNTHETIC_FAULTS = [
    "backend-outage-beyond-memory-buffer",
    "backend-429-with-retry-delay",
    "backend-5xx",
    "collector-process-kill-with-nonempty-queue",
    "collector-pod-restart-with-nonempty-queue",
    "persistent-volume-reattach",
    "queue-overflow-blocking-disabled",
    "queue-overflow-blocking-enabled",
    "disk-full",
    "read-only-storage",
    "storage-io-error",
    "corrupt-database",
    "retry-exhaustion",
    "permanent-export-error",
    "graceful-shutdown-with-nonempty-queue",
]
RECOVERY_ASSERTIONS = [
    "accepted-enqueued-sent-lost-and-duplicate-accounting",
    "queue-survives-tested-restart-boundaries",
    "no-silent-loss-on-enqueue-failure",
    "no-silent-loss-on-permanent-error-or-retry-exhaustion",
    "duplicate-detection-and-downstream-tolerance",
    "recovery-time-objective-and-capacity-headroom",
    "corruption-path-preserves-forensic-backup-or-fails-closed",
]
EVIDENCE_FIELDS = [
    "collector_distribution_version_and_image_digest",
    "rendered_config_and_digest",
    "component_inventory_and_stability_acceptance",
    "queue_retry_timeout_and_overflow_values",
    "capacity_model_and_headroom",
    "storage_volume_class_path_permissions_encryption_and_max_size",
    "storage_ownership_compaction_recreate_and_backup_boundary",
    "exporter_auth_reacquisition_and_tenant_boundary",
    "independent_metric_name_attribute_and_alert_mapping",
    "synthetic_fault_timeline_accounting_and_recovery_results",
    "duplicate_and_loss_reconciliation",
    "owner_approver_and_review_timestamp",
]


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    path = root / relative
    if not path.is_file():
        fail(f"required Collector reliable-delivery contract file is missing: {relative}")
    return path.read_text(encoding="utf-8")


def parse_json(root: Path, relative: str, context: str) -> dict[str, Any]:
    try:
        value = json.loads(read(root, relative))
    except (json.JSONDecodeError, UnicodeDecodeError) as error:
        fail(f"{context} must be strict JSON: {error}")
    return require_object(value, context)


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def require_object(value: Any, context: str) -> dict[str, Any]:
    if not isinstance(value, dict):
        fail(f"{context} must be an object.")
    return value


def require_list(value: Any, context: str) -> list[Any]:
    if not isinstance(value, list):
        fail(f"{context} must be an array.")
    return value


def require_exact_keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    observed = set(value)
    if observed != expected:
        fail(f"{context} keys must be exactly {sorted(expected)}; observed {sorted(observed)}.")


def require_equal(observed: Any, expected: Any, context: str) -> None:
    if observed != expected:
        fail(f"{context} must be {expected!r}; observed {observed!r}.")


def by_id(values: list[Any], context: str) -> dict[str, dict[str, Any]]:
    result: dict[str, dict[str, Any]] = {}
    for index, raw in enumerate(values):
        item = require_object(raw, f"{context}[{index}]")
        identifier = item.get("id")
        if not isinstance(identifier, str) or not identifier or identifier in result:
            fail(f"{context} ids must be unique non-empty strings.")
        result[identifier] = item
    return result


def validate(root: Path) -> None:
    policy = parse_json(root, POLICY_PATH, "Collector reliable-delivery policy")
    require_exact_keys(
        policy,
        {
            "schema", "policyId", "reviewedAsOf", "scope", "upstreamBaseline",
            "collectorDistribution", "sendingQueue", "retry", "fileStorage",
            "securityBoundary", "failureRecovery", "independentMonitoring",
            "adapterEvidence", "interpretationConstraints",
        },
        "Collector reliable-delivery policy",
    )
    require_equal(policy["schema"], "coding-agent-collector-reliable-delivery-policy/v1", "policy schema")
    require_equal(policy["policyId"], "otlp-collector-reliable-delivery", "policy id")
    require_equal(policy["reviewedAsOf"], "2026-08-31", "policy review date")

    scope = require_object(policy["scope"], "scope")
    require_exact_keys(
        scope,
        {
            "owner", "serviceNames", "signals", "repositoryDeploysCollector",
            "collectorAdapterRequired", "deliveryModel", "exactlyOnceClaimAllowed",
            "backendReceiptClaimAllowed",
        },
        "scope",
    )
    require_equal(scope["owner"], "production-environment-adapter", "scope owner")
    require_equal(scope["serviceNames"], SERVICE_NAMES, "scope service names")
    require_equal(scope["signals"], ["metrics", "traces"], "scope signals")
    require_equal(scope["repositoryDeploysCollector"], False, "Collector deployment boundary")
    require_equal(scope["collectorAdapterRequired"], True, "Collector adapter requirement")
    require_equal(scope["deliveryModel"], "at-least-once-with-possible-duplicates", "delivery model")
    require_equal(scope["exactlyOnceClaimAllowed"], False, "exactly-once claim boundary")
    require_equal(scope["backendReceiptClaimAllowed"], False, "backend receipt claim boundary")

    upstream = require_object(policy["upstreamBaseline"], "upstream baseline")
    require_exact_keys(
        upstream,
        {"collector", "contrib", "references", "exactVersionOrReviewedSemanticDiffRequired", "requiredSemanticDiffTopics"},
        "upstream baseline",
    )
    collector = require_object(upstream["collector"], "Collector upstream baseline")
    contrib = require_object(upstream["contrib"], "Collector contrib upstream baseline")
    for value, repository, commit in (
        (collector, "open-telemetry/opentelemetry-collector", "69c0873044e80fe1f0647a0bc5afec6244bcad76"),
        (contrib, "open-telemetry/opentelemetry-collector-contrib", "1120cc0714bf4d14600105e5673c3b00fe87467a"),
    ):
        require_exact_keys(value, {"repository", "tag", "commit"}, f"upstream {repository}")
        require_equal(value["repository"], repository, f"upstream {repository} repository")
        require_equal(value["tag"], "v0.159.0", f"upstream {repository} tag")
        require_equal(value["commit"], commit, f"upstream {repository} commit")
    require_equal(upstream["references"], UPSTREAM_REFERENCES, "pinned upstream source references")
    require_equal(upstream["exactVersionOrReviewedSemanticDiffRequired"], True, "upstream semantic-diff gate")
    require_equal(upstream["requiredSemanticDiffTopics"], SEMANTIC_DIFF_TOPICS, "upstream semantic-diff topics")

    distribution = require_object(policy["collectorDistribution"], "Collector distribution")
    require_exact_keys(
        distribution,
        {
            "exactDistributionNameRequired", "exactVersionRequired", "exactImageDigestRequired",
            "renderedConfigDigestRequired", "componentInventoryRequired", "fileStorageStabilityAcceptance",
        },
        "Collector distribution",
    )
    for key in ("exactDistributionNameRequired", "exactVersionRequired", "exactImageDigestRequired", "renderedConfigDigestRequired"):
        require_equal(distribution[key], True, f"Collector distribution {key}")
    require_equal(distribution["componentInventoryRequired"], ["otlp-receiver", "otlp-exporter", "file_storage"], "Collector component inventory")
    require_equal(distribution["fileStorageStabilityAcceptance"], "beta-explicitly-accepted", "file-storage stability acceptance")

    queue = require_object(policy["sendingQueue"], "sending queue")
    require_exact_keys(
        queue,
        {
            "enabled", "storageComponent", "storageReferenceRequired", "numConsumersExplicitAndPositive",
            "queueSizeExplicitAndPositive", "sizerExplicit", "allowedSizers", "blockOnOverflowExplicit",
            "waitForResultExplicit", "enqueueFailureDisposition", "enqueueFailureMetrics", "capacityModelRequired",
        },
        "sending queue",
    )
    for key in ("enabled", "storageReferenceRequired", "numConsumersExplicitAndPositive", "queueSizeExplicitAndPositive", "sizerExplicit", "blockOnOverflowExplicit", "waitForResultExplicit"):
        require_equal(queue[key], True, f"sending queue {key}")
    require_equal(queue["storageComponent"], "file_storage", "sending queue storage component")
    require_equal(queue["allowedSizers"], ["requests", "items", "bytes"], "sending queue allowed sizers")
    require_equal(queue["enqueueFailureDisposition"], "not-retried-alert-and-account-as-loss", "enqueue failure disposition")
    require_equal(queue["enqueueFailureMetrics"], ENQUEUE_METRICS, "enqueue failure metrics")
    require_equal(
        queue["capacityModelRequired"],
        ["peak-ingress-rate", "backend-outage-duration", "serialized-size-or-request-unit", "headroom", "consumer-throughput", "disk-growth-rate"],
        "queue capacity model",
    )

    retry = require_object(policy["retry"], "retry")
    require_exact_keys(
        retry,
        {
            "enabled", "initialIntervalExplicitAndPositive", "maxIntervalExplicitAndPositive",
            "multiplierExplicitAndGreaterThanOne", "maxElapsedTimeExplicit",
            "maxElapsedTimeMustBeFiniteAndPositive", "zeroMeansUnboundedAndIsForbidden",
            "perAttemptTimeoutExplicitAndPositive", "permanentErrorDisposition",
            "exhaustedRetryDisposition", "throttlingDelayMustBeHonoredAndTested",
        },
        "retry",
    )
    for key in (
        "enabled", "initialIntervalExplicitAndPositive", "maxIntervalExplicitAndPositive",
        "multiplierExplicitAndGreaterThanOne", "maxElapsedTimeExplicit",
        "maxElapsedTimeMustBeFiniteAndPositive", "zeroMeansUnboundedAndIsForbidden",
        "perAttemptTimeoutExplicitAndPositive", "throttlingDelayMustBeHonoredAndTested",
    ):
        require_equal(retry[key], True, f"retry {key}")
    require_equal(retry["permanentErrorDisposition"], "drop-without-retry-alert-and-account-as-loss", "permanent error disposition")
    require_equal(retry["exhaustedRetryDisposition"], "drop-alert-and-account-as-loss", "retry exhaustion disposition")

    storage = require_object(policy["fileStorage"], "file storage")
    require_exact_keys(
        storage,
        {
            "componentType", "serviceExtensionRegistrationRequired", "absoluteDedicatedDirectoryRequired",
            "directoryMustPreExistOrCreateDirectoryBeExplicit", "directoryPermissionsMaximum",
            "singleCollectorWriterPerPath", "ephemeralVolumeAllowed",
            "surviveProcessContainerAndPodRestartRequired", "atRestEncryptionRequired",
            "finitePositiveMaxSizeRequired", "fsyncRequired", "diskCapacityReserveAndAlertRequired",
            "compactionPolicyAndPeakIoEvidenceRequired", "silentRecreateAllowed",
            "corruptBackupPreservationAndRecoveryRunbookRequired", "backupRestoreBoundaryMustBeExplicit",
        },
        "file storage",
    )
    require_equal(storage["componentType"], "file_storage", "file-storage component type")
    for key in (
        "serviceExtensionRegistrationRequired", "absoluteDedicatedDirectoryRequired",
        "directoryMustPreExistOrCreateDirectoryBeExplicit", "singleCollectorWriterPerPath",
        "surviveProcessContainerAndPodRestartRequired", "atRestEncryptionRequired",
        "finitePositiveMaxSizeRequired", "fsyncRequired", "diskCapacityReserveAndAlertRequired",
        "compactionPolicyAndPeakIoEvidenceRequired", "corruptBackupPreservationAndRecoveryRunbookRequired",
        "backupRestoreBoundaryMustBeExplicit",
    ):
        require_equal(storage[key], True, f"file storage {key}")
    require_equal(storage["directoryPermissionsMaximum"], "0750", "file-storage directory permission ceiling")
    require_equal(storage["ephemeralVolumeAllowed"], False, "ephemeral volume boundary")
    require_equal(storage["silentRecreateAllowed"], False, "silent storage recreate boundary")

    security = require_object(policy["securityBoundary"], "security boundary")
    require_exact_keys(
        security,
        {
            "authExtensionContextPersistenceAllowed", "exporterAuthenticationMustBeReacquiredAfterRestart",
            "queuePayloadClassificationRequired", "volumeAccessLeastPrivilegeRequired",
            "credentialMaterialInQueueForbidden", "crossTenantSharedQueueAllowed",
        },
        "security boundary",
    )
    require_equal(security["authExtensionContextPersistenceAllowed"], False, "auth-extension context persistence boundary")
    require_equal(security["exporterAuthenticationMustBeReacquiredAfterRestart"], True, "exporter authentication restart boundary")
    require_equal(security["queuePayloadClassificationRequired"], True, "queue payload classification")
    require_equal(security["volumeAccessLeastPrivilegeRequired"], True, "queue volume least privilege")
    require_equal(security["credentialMaterialInQueueForbidden"], True, "credential material queue boundary")
    require_equal(security["crossTenantSharedQueueAllowed"], False, "cross-tenant queue boundary")

    recovery = require_object(policy["failureRecovery"], "failure recovery")
    require_exact_keys(recovery, {"requiredSyntheticFaults", "requiredAssertions", "liveFaultEvidenceRequired"}, "failure recovery")
    require_equal(recovery["requiredSyntheticFaults"], SYNTHETIC_FAULTS, "required synthetic faults")
    require_equal(recovery["requiredAssertions"], RECOVERY_ASSERTIONS, "required recovery assertions")
    require_equal(recovery["liveFaultEvidenceRequired"], True, "live fault evidence requirement")

    monitoring = require_object(policy["independentMonitoring"], "independent monitoring")
    require_exact_keys(
        monitoring,
        {
            "independentFromApplicationOtlpPipeline", "detailedCollectorTelemetryRequired",
            "requiredMetrics", "sendFailureAttributesRequired", "requiredAlerts", "missingTelemetryDisposition",
        },
        "independent monitoring",
    )
    require_equal(monitoring["independentFromApplicationOtlpPipeline"], True, "independent monitoring route")
    require_equal(monitoring["detailedCollectorTelemetryRequired"], True, "detailed Collector telemetry")
    require_equal(monitoring["requiredMetrics"], REQUIRED_METRICS, "Collector reliability metrics")
    require_equal(monitoring["sendFailureAttributesRequired"], ["error.type", "error.permanent"], "send-failure attributes")
    require_equal(
        monitoring["requiredAlerts"],
        ["enqueue-failure", "permanent-export-error", "retry-exhaustion-or-sustained-send-failure", "queue-sustained-high-watermark", "queue-saturation", "storage-io-or-corruption", "disk-capacity-and-inode-pressure", "collector-internal-telemetry-silence"],
        "Collector reliability alerts",
    )
    require_equal(monitoring["missingTelemetryDisposition"], "not-healthy", "missing Collector telemetry disposition")

    evidence = require_object(policy["adapterEvidence"], "adapter evidence")
    require_exact_keys(evidence, {"requiredFields", "repositoryBaseContainsCollectorDeployment", "backendSpecificAdapterRequired"}, "adapter evidence")
    require_equal(evidence["requiredFields"], EVIDENCE_FIELDS, "adapter evidence fields")
    require_equal(evidence["repositoryBaseContainsCollectorDeployment"], False, "repository Collector deployment boundary")
    require_equal(evidence["backendSpecificAdapterRequired"], True, "backend-specific adapter requirement")

    constraints = require_list(policy["interpretationConstraints"], "interpretation constraints")
    joined = "\n".join(str(value) for value in constraints)
    for fragment in (
        "does not create an end-to-end delivery receipt",
        "before exporter retry",
        "Permanent exporter errors",
        "exactly-once claims are forbidden",
        "Auth-extension context is not persisted",
        "corruption recovery or recreate can lose or duplicate state",
        "live production acceptance pending",
    ):
        require(joined, fragment, "interpretation constraints")

    health = parse_json(root, HEALTH_POLICY_PATH, "telemetry pipeline health policy")
    planes = by_id(require_list(health.get("signalPlanes"), "telemetry health signal planes"), "telemetry health signal planes")
    collector_plane = planes.get("collector-internal-telemetry")
    if collector_plane is None:
        fail("telemetry health policy must retain the collector-internal-telemetry plane.")
    require_equal(collector_plane.get("independentScrapeOrExportRouteRequired"), True, "telemetry health Collector monitoring independence")
    health_metrics = collector_plane.get("requiredMetricFamilies")
    if not isinstance(health_metrics, list):
        fail("telemetry health Collector metric families must be an array.")
    for metric in REQUIRED_METRICS:
        if metric not in health_metrics:
            fail(f"telemetry health Collector metric families must include {metric}.")

    readme = read(root, README_PATH)
    for fragment in (
        "collector-reliable-delivery-policy.json", "persistent sending queue", "file_storage",
        "at-least-once", "Auth-extension context", "does not deploy a Collector",
    ):
        require(readme, fragment, "observability README")
    runbook = read(root, RUNBOOK_PATH)
    for fragment in (
        "## 50 Collector persistent queue and retry recovery", "finite positive max_elapsed_time",
        "disk-full", "permanent errors", "duplicate", "independent Collector telemetry",
    ):
        require(runbook, fragment, "operations runbook")
    deployment = read(root, DEPLOYMENT_DOC_PATH)
    for fragment in (
        "## Collector reliable-delivery adapter evidence", POLICY_PATH, "file_storage",
        "synthetic fault", "live production acceptance pending",
    ):
        require(deployment, fragment, "production deployment guide")
    for workflow in WORKFLOWS:
        require(read(root, workflow), VALIDATOR_COMMAND, f"workflow {workflow}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".")
    arguments = parser.parse_args()
    try:
        validate(Path(arguments.root).resolve())
    except ValueError as error:
        print(f"Collector reliable-delivery policy contract failed: {error}", file=sys.stderr)
        return 1
    print("Collector reliable-delivery policy contract passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
