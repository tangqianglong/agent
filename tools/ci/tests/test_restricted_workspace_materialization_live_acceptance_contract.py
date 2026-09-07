from __future__ import annotations

import copy
import hashlib
import importlib.util
import json
import shutil
import tempfile
import unittest
from unittest import mock
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / "tools/ci/validate_restricted_workspace_materialization_live_acceptance.py"
SPEC = importlib.util.spec_from_file_location("materialization_live_acceptance", PATH)
assert SPEC and SPEC.loader
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)
FILES = (
    contract.POLICY_PATH,
    contract.ALERT_POLICY_PATH,
    contract.PIPELINE_POLICY_PATH,
    contract.ATTESTATION_POLICY_PATH,
    contract.attestation.SIGNER_WORKFLOW_PATH,
    contract.README_PATH,
    contract.OBSERVABILITY_README_PATH,
    contract.DEPLOYMENT_DOC_PATH,
    contract.RUNBOOK_PATH,
    contract.REFERENCE_PATH,
    contract.COMPARISON_PATH,
    *contract.WORKFLOWS,
)
H = lambda char: char * 64
ALERT_HASH = hashlib.sha256((ROOT / contract.ALERT_POLICY_PATH).read_bytes()).hexdigest()
PIPELINE_HASH = hashlib.sha256((ROOT / contract.PIPELINE_POLICY_PATH).read_bytes()).hexdigest()
EXPECT = contract.EvidenceExpectations(
    "11111111-1111-4111-8111-111111111111",
    "22222222-2222-4222-8222-222222222222",
    "a" * 40,
    H("1"),
    ALERT_HASH,
    PIPELINE_HASH,
    H("2"),
    H("3"),
    H("4"),
)

PROVENANCE_EXPECT = contract.attestation.ProvenanceExpectations(
    "example/coding-agent",
    "example/coding-agent/.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml",
    EXPECT.source_commit,
    "refs/heads/main",
    EXPECT.source_commit,
    "https://github.com/example/coding-agent/attestations/restricted-workspace-materialization-live-evidence/v1",
)



def fixture(root: Path) -> dict:
    alert = json.loads((root / contract.ALERT_POLICY_PATH).read_text(encoding="utf-8"))
    at = "2026-09-04T04:00:00Z"
    later = "2026-09-04T04:30:00Z"
    metrics = []
    for index, instrument in enumerate(alert["instruments"], start=1):
        metrics.append(
            {
                "name": instrument["name"],
                "backendName": instrument["name"].replace(".", "_"),
                "kind": instrument["kind"],
                "unit": instrument["unit"],
                "temporality": "Cumulative",
                "allowedAttributes": copy.deepcopy(instrument["allowedAttributes"]),
                "histogramBucketBoundaries": copy.deepcopy(instrument["histogramBucketBoundaries"]),
                "observedSeriesCount": index,
                "unexpectedAttributes": [],
                "mappingReceiptSha256": format(index, "x") * 64,
            }
        )
    scenarios = []
    for index, (scenario_id, alert_id, severity, outcome, minimum) in enumerate(contract.SCENARIOS, start=6):
        scenarios.append(
            {
                "scenarioId": scenario_id,
                "result": "passed",
                "alertId": alert_id,
                "severity": severity,
                "outcome": outcome,
                "observedForSeconds": minimum,
                "injectedAtUtc": at,
                "completedAtUtc": later,
                "alertObserved": scenario_id != "alert-engine-or-notification-route-failure",
                "notificationObserved": True,
                "backendReceiptSha256": format(index, "x") * 64,
                "notificationReceiptSha256": format(index + 1, "x") * 64,
                "authoritativeWorkspaceStateMutated": False,
            }
        )
    return {
        "schema": contract.EVIDENCE_SCHEMA,
        "result": "passed",
        "observedAtUtc": later,
        "sourceCommit": EXPECT.source_commit,
        "changeIdSha256": EXPECT.change_id_sha256,
        "target": {
            "clusterUid": EXPECT.cluster_uid,
            "namespace": "coding-agent-system",
            "namespaceUid": EXPECT.namespace_uid,
            "processRole": "Worker",
            "collectorInstanceUid": "33333333-3333-4333-8333-333333333333",
            "backendKind": "prometheus-compatible",
            "backendVersion": "prometheus-3.5.0",
            "backendTenantSha256": H("5"),
        },
        "bindings": {
            "alertPolicySha256": EXPECT.alert_policy_sha256,
            "pipelineHealthPolicySha256": EXPECT.pipeline_health_policy_sha256,
            "collectorConfigSha256": EXPECT.collector_config_sha256,
            "backendRuleGroupSha256": EXPECT.backend_rule_group_sha256,
            "notificationRouteSha256": EXPECT.notification_route_sha256,
        },
        "pipeline": {
            "transport": "otlp-grpc-mtls",
            "metricTemporality": "Cumulative",
            "metricExportIntervalSeconds": 60,
            "maximumObservedSilenceSeconds": 120,
            "collectorInternalTelemetryHealthy": True,
            "backendIngestAndQueryHealthy": True,
            "alertEngineSelfMonitoringHealthy": True,
            "independentNotificationRouteHealthy": True,
            "collectorReceiptSha256": H("6"),
            "backendQueryReceiptSha256": H("7"),
            "ruleLoadReceiptSha256": H("8"),
        },
        "metricReceipts": metrics,
        "syntheticScenarios": scenarios,
        "custody": {
            "producerIdentitySha256": H("9"),
            "approverIdentitySha256": H("a"),
            "approvalReceiptSha256": H("b"),
            "protectedArtifactUriSha256": H("c"),
            "retentionDays": 365,
            "repositoryFixture": False,
            "liveCollector": True,
            "liveBackend": True,
            "protectedExternalRunner": True,
        },
        "limitations": copy.deepcopy(contract.LIMITATIONS),
    }


class MaterializationLiveAcceptanceTests(unittest.TestCase):
    def make_root(self):
        temp = tempfile.TemporaryDirectory()
        root = Path(temp.name)
        for relative in FILES:
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, target)
        return temp, root

    def evidence_mutation(self, mutate, expected):
        temp, root = self.make_root()
        with temp:
            value = fixture(root)
            mutate(value)
            with self.assertRaisesRegex(ValueError, expected):
                contract.validate_evidence_document(value, EXPECT, root)

    def policy_mutation(self, mutate, expected):
        temp, root = self.make_root()
        with temp:
            path = root / contract.POLICY_PATH
            value = json.loads(path.read_text(encoding="utf-8"))
            mutate(value)
            path.write_text(json.dumps(value), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, expected):
                contract.validate_policy(root)

    def test_repository_contract_passes(self):
        contract.validate_repository(ROOT)

    def test_valid_evidence_passes(self):
        contract.validate_evidence_document(fixture(ROOT), EXPECT, ROOT)

    def test_rejects_duplicate_json_member(self):
        with self.assertRaisesRegex(ValueError, "duplicate JSON member"):
            contract.parse('{"schema":1,"schema":2}', "fixture")

    def test_rejects_policy_extension(self):
        self.policy_mutation(lambda value: value.update(unreviewed=True), "policy keys")

    def test_rejects_repository_fixture_authority(self):
        self.policy_mutation(lambda value: value["custody"].update(repositoryFixtureMaySatisfyProductionAcceptance=True), "custody")

    def test_rejects_missing_metric_family_policy(self):
        self.policy_mutation(lambda value: value["metricPipelineEvidence"]["requiredMetricFamilies"].pop(), "required metric families")

    def test_rejects_collector_metric_policy_drift(self):
        self.policy_mutation(lambda value: value["metricPipelineEvidence"]["requiredCollectorInternalMetricFamilies"].pop(), "collector metric families")

    def test_rejects_scenario_window_policy_drift(self):
        self.policy_mutation(lambda value: value["syntheticScenarios"][0].update(minimumObservedForSeconds=1), "scenario operational-failure-alert")

    def test_rejects_external_expectation_policy_drift(self):
        self.policy_mutation(lambda value: value["targetBinding"]["externalExpectationsRequired"].pop(), "external expectations")

    def test_rejects_extra_evidence_key(self):
        self.evidence_mutation(lambda value: value.update(extra=True), "evidence keys")

    def test_rejects_source_commit_mismatch(self):
        self.evidence_mutation(lambda value: value.update(sourceCommit="b" * 40), "source commit")

    def test_rejects_cluster_uid_mismatch(self):
        self.evidence_mutation(lambda value: value["target"].update(clusterUid="44444444-4444-4444-8444-444444444444"), "cluster UID")

    def test_rejects_backend_kind_drift(self):
        self.evidence_mutation(lambda value: value["target"].update(backendKind="unknown"), "backend kind")

    def test_rejects_alert_policy_binding_mismatch(self):
        self.evidence_mutation(lambda value: value["bindings"].update(alertPolicySha256=H("d")), "alert policy digest")

    def test_rejects_unhealthy_collector(self):
        self.evidence_mutation(lambda value: value["pipeline"].update(collectorInternalTelemetryHealthy=False), "collectorInternalTelemetryHealthy")

    def test_rejects_excessive_silence(self):
        self.evidence_mutation(lambda value: value["pipeline"].update(maximumObservedSilenceSeconds=181), "maximum observed silence")

    def test_rejects_missing_metric_receipt(self):
        self.evidence_mutation(lambda value: value["metricReceipts"].pop(), "every reviewed metric family")

    def test_rejects_duplicate_backend_metric_name(self):
        self.evidence_mutation(lambda value: value["metricReceipts"][1].update(backendName=value["metricReceipts"][0]["backendName"]), "unique and canonical")

    def test_rejects_metric_unit_drift(self):
        self.evidence_mutation(lambda value: value["metricReceipts"][1].update(unit="ms"), "unit")

    def test_rejects_metric_temporality_drift(self):
        self.evidence_mutation(lambda value: value["metricReceipts"][1].update(temporality="Delta"), "temporality")

    def test_rejects_metric_attribute_drift(self):
        self.evidence_mutation(lambda value: value["metricReceipts"][0]["allowedAttributes"].append("workspace"), "attributes")

    def test_rejects_histogram_boundary_drift(self):
        self.evidence_mutation(lambda value: value["metricReceipts"][1]["histogramBucketBoundaries"].pop(), "boundaries")

    def test_rejects_zero_observed_series(self):
        self.evidence_mutation(lambda value: value["metricReceipts"][0].update(observedSeriesCount=0), "observed series")

    def test_rejects_unexpected_metric_attribute(self):
        self.evidence_mutation(lambda value: value["metricReceipts"][0]["unexpectedAttributes"].append("run_id"), "unexpected attributes")

    def test_rejects_missing_scenario(self):
        self.evidence_mutation(lambda value: value["syntheticScenarios"].pop(), "every reviewed scenario")

    def test_rejects_short_scenario_window(self):
        self.evidence_mutation(lambda value: value["syntheticScenarios"][0].update(observedForSeconds=1), "duration")

    def test_rejects_missing_notification(self):
        self.evidence_mutation(lambda value: value["syntheticScenarios"][0].update(notificationObserved=False), "notification observed")

    def test_rejects_authoritative_state_mutation(self):
        self.evidence_mutation(lambda value: value["syntheticScenarios"][0].update(authoritativeWorkspaceStateMutated=True), "authoritative mutation")

    def test_rejects_route_failure_claiming_alert(self):
        self.evidence_mutation(lambda value: value["syntheticScenarios"][-1].update(alertObserved=True), "alert observed")

    def test_rejects_self_approval(self):
        self.evidence_mutation(lambda value: value["custody"].update(approverIdentitySha256=value["custody"]["producerIdentitySha256"]), "independent")

    def test_rejects_repository_fixture(self):
        self.evidence_mutation(lambda value: value["custody"].update(repositoryFixture=True), "repository fixture")

    def test_rejects_non_live_backend(self):
        self.evidence_mutation(lambda value: value["custody"].update(liveBackend=False), "live backend")

    def test_rejects_sensitive_token_field(self):
        self.evidence_mutation(lambda value: value["target"].update(token="secret"), "forbidden sensitive")

    def test_rejects_endpoint_material(self):
        self.evidence_mutation(lambda value: value["target"].update(backendVersion="https://backend.example"), "endpoint material")

    def test_evidence_directory_sidecar_and_extra_file_fail_closed(self):
        temp, root = self.make_root()
        with temp:
            evidence = root / "evidence"
            evidence.mkdir()
            data = (json.dumps(fixture(root), sort_keys=True) + "\n").encode("utf-8")
            (evidence / contract.EVIDENCE_NAME).write_bytes(data)
            (evidence / contract.SIDECAR_NAME).write_bytes(
                f"{hashlib.sha256(data).hexdigest()}  {contract.EVIDENCE_NAME}\n".encode("ascii")
            )
            (evidence / contract.BUNDLE_NAME).write_bytes(b"signed-bundle")
            with mock.patch.object(contract.attestation, "verify_attestation") as verify:
                contract.validate_evidence_directory(
                    evidence, EXPECT, PROVENANCE_EXPECT, root, enforce_production_identity=False
                )
                verify.assert_called_once()
            (evidence / "extra.txt").write_text("x", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "contain only"):
                contract.validate_evidence_directory(
                    evidence, EXPECT, PROVENANCE_EXPECT, root, enforce_production_identity=False
                )
            (evidence / "extra.txt").unlink()
            (evidence / contract.BUNDLE_NAME).unlink()
            with self.assertRaisesRegex(ValueError, "contain only"):
                contract.validate_evidence_directory(
                    evidence, EXPECT, PROVENANCE_EXPECT, root, enforce_production_identity=False
                )
            (evidence / contract.BUNDLE_NAME).write_bytes(b"signed-bundle")
            (evidence / contract.SIDECAR_NAME).write_bytes(
                ("0" * 64 + "  " + contract.EVIDENCE_NAME + "\n").encode("ascii")
            )
            with self.assertRaisesRegex(ValueError, "sidecar"):
                contract.validate_evidence_directory(
                    evidence, EXPECT, PROVENANCE_EXPECT, root, enforce_production_identity=False
                )


if __name__ == "__main__":
    unittest.main()
