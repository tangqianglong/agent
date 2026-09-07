#!/usr/bin/env python3
from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_api_failure_domain_availability_policy.py"
spec = importlib.util.spec_from_file_location("api_failure_domain_contract", VALIDATOR_PATH)
assert spec is not None and spec.loader is not None
contract = importlib.util.module_from_spec(spec)
spec.loader.exec_module(contract)


class ApiFailureDomainAvailabilityPolicyContractTests(unittest.TestCase):
    files = (
        "deploy/kubernetes/api-failure-domain-availability-policy.json",
        "deploy/kubernetes/api-deployment.yaml",
        "deploy/kubernetes/horizontal-pod-autoscaler.yaml",
        "deploy/kubernetes/pod-disruption-budgets.yaml",
        "README.md",
        "docs/production-deployment.md",
        "docs/operations-runbook.md",
        "docs/production-agent-reference-review.md",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
    )

    def create_fixture(self, root: Path) -> None:
        for relative in self.files:
            source = REPOSITORY_ROOT / relative
            destination = root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, destination)

    def validate_mutation(self, mutation, expected: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.create_fixture(root)
            mutation(root)
            with self.assertRaisesRegex(ValueError, expected):
                contract.validate(root)

    @staticmethod
    def mutate_policy(root: Path, mutation) -> None:
        path = root / contract.POLICY_PATH
        policy = json.loads(path.read_text(encoding="utf-8"))
        mutation(policy)
        path.write_text(json.dumps(policy, indent=2) + "\n", encoding="utf-8")

    @staticmethod
    def replace_once(root: Path, relative: str, old: str, new: str) -> None:
        path = root / relative
        text = path.read_text(encoding="utf-8")
        if text.count(old) != 1:
            raise AssertionError(f"expected one occurrence of {old!r} in {relative}; found {text.count(old)}")
        path.write_text(text.replace(old, new, 1), encoding="utf-8")

    def test_repository_contract_passes(self) -> None:
        contract.validate(REPOSITORY_ROOT)

    def test_rejects_schema_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p.update(schema="coding-agent-kubernetes-api-failure-domain-availability-policy/v1")),
            "policy schema",
        )

    def test_rejects_workload_replica_ownership_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["workload"].update(replicas=2)),
            "workload keys",
        )

    def test_rejects_policy_minimum_replica_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["autoscaling"].update(minReplicas=1)),
            "autoscaling",
        )

    def test_rejects_policy_maximum_replica_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["autoscaling"].update(maxReplicas=9)),
            "autoscaling",
        )

    def test_rejects_policy_scale_target_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["autoscaling"]["scaleTargetRef"].update(name="coding-agent-worker")),
            "autoscaling",
        )

    def test_rejects_runtime_hpa_spec_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["runtimeHpaSpecAcceptance"].update(required=False)),
            "runtime HPA spec acceptance",
        )

    def test_rejects_runtime_hpa_spec_canonicalization_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["runtimeHpaSpecAcceptance"].update(canonicalization="raw-json")),
            "runtime HPA spec acceptance",
        )

    def test_rejects_runtime_hpa_spec_scale_target_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["runtimeHpaSpecAcceptance"]["serverObservedSpec"]["scaleTargetRef"].update(name="coding-agent-worker")),
            "runtime HPA spec acceptance",
        )

    def test_rejects_runtime_hpa_spec_behavior_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["runtimeHpaSpecAcceptance"]["serverObservedSpec"]["behavior"]["scaleDown"].update(stabilizationWindowSeconds=300)),
            "runtime HPA spec acceptance",
        )

    def test_rejects_zone_minimum_domain_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["failureDomains"][0].update(minDomains=1)),
            "failure domain zone",
        )

    def test_rejects_node_hard_spread_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["failureDomains"][1].update(whenUnsatisfiable="ScheduleAnyway")),
            "failure domain node",
        )

    def test_rejects_zone_node_affinity_eligibility_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["failureDomains"][0].update(nodeAffinityPolicy="Ignore")),
            "failure domain zone",
        )

    def test_rejects_zone_node_taint_eligibility_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["failureDomains"][0].update(nodeTaintsPolicy="Ignore")),
            "failure domain zone",
        )

    def test_rejects_node_rollout_revision_scope_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["failureDomains"][1].update(matchLabelKeys=[])),
            "failure domain node",
        )

    def test_rejects_live_acceptance_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["liveAcceptance"].update(required=False)),
            "live acceptance required",
        )

    def test_rejects_repository_evidence_promoted_to_acceptance(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["liveAcceptance"].update(syntheticOrRepositoryEvidenceIsProductionAcceptance=True)),
            "repository evidence authority",
        )

    def test_rejects_missing_hpa_live_evidence_binding(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredEvidenceFields"].remove(
                "hpa_uid_generation_bounds_current_desired_replicas_and_conditions"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live evidence fields")

    def test_rejects_missing_runtime_hpa_spec_live_evidence_binding(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredEvidenceFields"].remove(
                "server_observed_hpa_spec_fields_digest_uid_generation_timestamp_and_protected_api_receipt"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live evidence fields")

    def test_rejects_missing_zone_loss_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredScenarios"].remove("single-zone-loss-preserves-one-ready-api-endpoint")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live scenarios")

    def test_rejects_missing_elasticity_acceptance(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p.pop("elasticityAcceptance")),
            "availability policy keys",
        )

    def test_rejects_elasticity_starting_replica_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["elasticityAcceptance"].update(maximumStartingReplicas=7)),
            "elasticity acceptance",
        )

    def test_rejects_elasticity_scale_up_deadline_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["elasticityAcceptance"].update(maximumScaleUpSeconds=601)),
            "elasticity acceptance",
        )

    def test_rejects_shortened_scale_down_stabilization(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["elasticityAcceptance"].update(minimumScaleDownStabilizationSeconds=599)),
            "elasticity acceptance",
        )

    def test_rejects_metrics_sample_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["elasticityAcceptance"].update(metricsApiSamplesRequired=False)),
            "elasticity acceptance",
        )

    def test_rejects_digest_pinned_load_generator_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["elasticityAcceptance"].update(digestPinnedLoadGeneratorRequired=False)),
            "elasticity acceptance",
        )

    def test_rejects_missing_scale_up_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredScenarios"].remove(
                "controlled-cpu-load-causes-hpa-scale-up-with-endpoint-convergence"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live scenarios")

    def test_rejects_missing_scale_down_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredScenarios"].remove(
                "load-removal-honors-scale-down-stabilization-and-returns-to-baseline"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live scenarios")

    def test_rejects_missing_elasticity_evidence_binding(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredEvidenceFields"].remove(
                "metrics_api_identity_digest_pinned_load_generator_cpu_samples_hpa_phase_convergence_and_scale_timestamps"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live evidence fields")

    def test_rejects_missing_metrics_outage_acceptance(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p.pop("metricsOutageAcceptance")),
            "availability policy keys",
        )

    def test_rejects_short_metrics_outage_window(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["metricsOutageAcceptance"].update(minimumOutageObservationSeconds=600)),
            "metrics outage acceptance",
        )

    def test_rejects_stale_metrics_as_outage_evidence(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["metricsOutageAcceptance"].update(metricsSampleStateDuringOutage="stale")),
            "metrics outage acceptance",
        )

    def test_rejects_metrics_outage_replica_decrease(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["metricsOutageAcceptance"].update(replicaDecreaseAllowedDuringOutage=1)),
            "metrics outage acceptance",
        )

    def test_rejects_metrics_outage_continuous_floor_evidence_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["metricsOutageAcceptance"].update(continuousReplicaAndEndpointFloorEvidenceRequired=False)),
            "metrics outage acceptance",
        )

    def test_rejects_metrics_outage_reason_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["metricsOutageAcceptance"].update(hpaScalingActiveReasonDuringOutage="FailedComputeMetricsReplicas")),
            "metrics outage acceptance",
        )

    def test_rejects_metrics_recovery_deadline_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["metricsOutageAcceptance"].update(maximumMetricsRecoverySeconds=301)),
            "metrics outage acceptance",
        )

    def test_rejects_short_post_recovery_stabilization(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["metricsOutageAcceptance"].update(minimumPostRecoveryScaleDownStabilizationSeconds=599)),
            "metrics outage acceptance",
        )

    def test_rejects_missing_metrics_outage_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredScenarios"].remove(
                "metrics-api-outage-after-scale-up-prevents-scale-down-and-preserves-traffic"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live scenarios")

    def test_rejects_missing_metrics_recovery_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredScenarios"].remove(
                "metrics-api-recovery-restores-fresh-samples-before-stabilized-scale-down"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live scenarios")

    def test_rejects_missing_metrics_outage_evidence_binding(self) -> None:
        def mutation(policy: dict) -> None:
            policy["liveAcceptance"]["requiredEvidenceFields"].remove(
                "metrics_api_outage_absent_sample_failed_get_resource_metric_replica_hold_recovery_and_alert_receipts"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "live evidence fields")

    def test_rejects_deployment_reclaiming_replica_ownership(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.API_PATH,
                "spec:\n  # Replica ownership belongs exclusively to coding-agent-api HPA.",
                "spec:\n  replicas: 2\n  # Replica ownership belongs exclusively to coding-agent-api HPA.",
            ),
            "spec.replicas must remain absent",
        )

    def test_rejects_hpa_minimum_replica_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.HPA_PATH, "  minReplicas: 2\n", "  minReplicas: 1\n"),
            "API HorizontalPodAutoscaler",
        )

    def test_rejects_hpa_maximum_replica_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.HPA_PATH, "  maxReplicas: 8\n", "  maxReplicas: 9\n"),
            "API HorizontalPodAutoscaler",
        )

    def test_rejects_hpa_scale_target_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.HPA_PATH,
                "    name: coding-agent-api\n  minReplicas: 2\n",
                "    name: coding-agent-worker\n  minReplicas: 2\n",
            ),
            "API HorizontalPodAutoscaler",
        )

    def test_rejects_hpa_runtime_cpu_target_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.HPA_PATH, "          averageUtilization: 65\n", "          averageUtilization: 70\n"),
            "runtime spec",
        )

    def test_rejects_hpa_runtime_scale_down_behavior_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.HPA_PATH, "      stabilizationWindowSeconds: 600\n", "      stabilizationWindowSeconds: 300\n"),
            "runtime spec",
        )

    def test_rejects_rollout_availability_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.API_PATH, "      maxUnavailable: 0\n", "      maxUnavailable: 1\n"),
            "API Deployment",
        )

    def test_rejects_zone_topology_key_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.API_PATH, "          topologyKey: topology.kubernetes.io/zone\n", "          topologyKey: topology.kubernetes.io/region\n"),
            "API Deployment",
        )

    def test_rejects_zone_min_domains_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.API_PATH,
                "        - maxSkew: 1\n          minDomains: 2\n          topologyKey: topology.kubernetes.io/zone\n",
                "        - maxSkew: 1\n          topologyKey: topology.kubernetes.io/zone\n",
            ),
            "API Deployment",
        )

    def test_rejects_zone_soft_scheduling(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.API_PATH,
                "          topologyKey: topology.kubernetes.io/zone\n          whenUnsatisfiable: DoNotSchedule\n",
                "          topologyKey: topology.kubernetes.io/zone\n          whenUnsatisfiable: ScheduleAnyway\n",
            ),
            "API Deployment",
        )

    def test_rejects_node_min_domains_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.API_PATH,
                "          minDomains: 2\n          topologyKey: kubernetes.io/hostname\n",
                "          minDomains: 3\n          topologyKey: kubernetes.io/hostname\n",
            ),
            "API Deployment",
        )

    def test_rejects_zone_manifest_taint_eligibility_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.API_PATH,
                "          topologyKey: topology.kubernetes.io/zone\n          whenUnsatisfiable: DoNotSchedule\n          nodeAffinityPolicy: Honor\n          nodeTaintsPolicy: Honor\n",
                "          topologyKey: topology.kubernetes.io/zone\n          whenUnsatisfiable: DoNotSchedule\n          nodeAffinityPolicy: Honor\n          nodeTaintsPolicy: Ignore\n",
            ),
            "API Deployment",
        )

    def test_rejects_zone_manifest_revision_scope_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.API_PATH,
                "          topologyKey: topology.kubernetes.io/zone\n          whenUnsatisfiable: DoNotSchedule\n          nodeAffinityPolicy: Honor\n          nodeTaintsPolicy: Honor\n          matchLabelKeys:\n            - pod-template-hash\n",
                "          topologyKey: topology.kubernetes.io/zone\n          whenUnsatisfiable: DoNotSchedule\n          nodeAffinityPolicy: Honor\n          nodeTaintsPolicy: Honor\n",
            ),
            "API Deployment",
        )

    def test_rejects_node_manifest_revision_key_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.API_PATH,
                "          topologyKey: kubernetes.io/hostname\n          whenUnsatisfiable: DoNotSchedule\n          nodeAffinityPolicy: Honor\n          nodeTaintsPolicy: Honor\n          matchLabelKeys:\n            - pod-template-hash\n",
                "          topologyKey: kubernetes.io/hostname\n          whenUnsatisfiable: DoNotSchedule\n          nodeAffinityPolicy: Honor\n          nodeTaintsPolicy: Honor\n          matchLabelKeys:\n            - app.kubernetes.io/version\n",
            ),
            "API Deployment",
        )

    def test_rejects_pdb_minimum_availability_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.PDB_PATH, "  minAvailable: 1\n", "  minAvailable: 0\n"),
            "API PodDisruptionBudget",
        )

    def test_rejects_pdb_selector_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.PDB_PATH,
                "      app.kubernetes.io/component: api\n---\n",
                "      app.kubernetes.io/component: worker\n---\n",
            ),
            "API PodDisruptionBudget",
        )

    def test_rejects_runbook_contract_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.RUNBOOK_PATH, "## 55 API failure-domain placement and disruption response", "## 55 removed availability response"),
            "docs/operations-runbook.md",
        )

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.WORKFLOWS[0], contract.VALIDATOR_COMMAND, "python3 -c \"print('skip availability')\""),
            "workflow .github/workflows/production-ci.yml",
        )

    def test_rejects_release_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.WORKFLOWS[1], contract.VALIDATOR_COMMAND, "python3 -c \"print('skip availability')\""),
            "workflow .github/workflows/release-image.yml",
        )


if __name__ == "__main__":
    unittest.main()
