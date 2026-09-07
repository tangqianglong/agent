from __future__ import annotations

import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_listener_connection_admission_policy.py"
SPEC = importlib.util.spec_from_file_location("listener_connection_admission_policy_contract", VALIDATOR_PATH)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)


class ListenerConnectionAdmissionPolicyContractTests(unittest.TestCase):
    files = (
        contract.POLICY_PATH,
        contract.README_PATH,
        contract.RUNBOOK_PATH,
        contract.DEPLOYMENT_DOC_PATH,
        contract.ROOT_README_PATH,
        contract.REFERENCE_REVIEW_PATH,
        contract.ADMISSION_PATH,
        contract.OBSERVABILITY_PATH,
        contract.APPSETTINGS_PATH,
        contract.CONFIGMAP_PATH,
        *contract.WORKFLOWS,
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

    def alert(self, policy: dict, identifier: str) -> dict:
        return next(value for value in policy["alerts"] if value["id"] == identifier)

    def instrument(self, policy: dict, name: str) -> dict:
        return next(value for value in policy["instruments"] if value["name"] == name)

    def validate_mutation(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            fixture = Path(raw_directory)
            self.create_fixture(fixture)
            mutation(fixture)
            with self.assertRaisesRegex(ValueError, message):
                contract.validate(fixture)

    @staticmethod
    def signing_key_lifecycle(policy: dict) -> dict:
        return policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"][
            "signingKeyLifecyclePolicy"]

    def validate_lifecycle_mutation(self, key: str, value) -> None:
        def mutation(policy: dict) -> None:
            self.signing_key_lifecycle(policy)[key] = value
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            f"notification signing key lifecycle {key}",
        )

    @staticmethod
    def signing_key_custody(policy: dict) -> dict:
        return policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"][
            "signingKeyCustodyPolicy"]

    def validate_custody_mutation(self, key: str, value) -> None:
        def mutation(policy: dict) -> None:
            self.signing_key_custody(policy)[key] = value
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            f"notification signing key custody {key}",
        )

    @staticmethod
    def signing_key_strength(policy: dict) -> dict:
        return policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"][
            "signingKeyStrengthPolicy"]

    def validate_strength_mutation(self, key: str, value) -> None:
        def mutation(policy: dict) -> None:
            self.signing_key_strength(policy)[key] = value
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            f"notification signing key strength {key}",
        )

    @staticmethod
    def signature_base_canonicalization(policy: dict) -> dict:
        return policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"][
            "signatureBaseCanonicalizationPolicy"]

    def validate_canonicalization_mutation(self, key: str, value) -> None:
        def mutation(policy: dict) -> None:
            self.signature_base_canonicalization(policy)[key] = value
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            f"notification signature-base canonicalization {key}",
        )

    @staticmethod
    def content_digest_verification(policy: dict) -> dict:
        return policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"][
            "contentDigestVerificationPolicy"]

    def validate_content_digest_mutation(self, key: str, value) -> None:
        def mutation(policy: dict) -> None:
            self.content_digest_verification(policy)[key] = value
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            f"notification content-digest verification {key}",
        )

    @staticmethod
    def notification_payload_validation(policy: dict) -> dict:
        return policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"][
            "notificationPayloadValidationPolicy"]

    def validate_notification_payload_validation_mutation(self, key: str, value) -> None:
        def mutation(policy: dict) -> None:
            self.notification_payload_validation(policy)[key] = value
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            f"notification payload validation {key}",
        )

    @staticmethod
    def notification_payload_policy(policy: dict) -> dict:
        return policy["notificationDelivery"]["routeSecurity"]["payloadPolicy"]

    def validate_notification_payload_policy_mutation(self, key: str, value) -> None:
        def mutation(policy: dict) -> None:
            self.notification_payload_policy(policy)[key] = value
        message = {
            "allowedFields": "notification payload allowed fields",
            "forbiddenSensitiveFields": "notification payload forbidden fields",
        }.get(key, f"notification payload policy {key}")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            message,
        )

    def test_accepts_repository_contract(self) -> None:
        contract.validate(REPOSITORY_ROOT)

    def test_rejects_listener_limit_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["scope"]["listenerLimits"].update(public=257)),
            "listener limits",
        )

    def test_rejects_counter_temporality_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["pipeline"].update(counterTemporality="Delta")),
            "counterTemporality",
        )

    def test_rejects_raw_counter_query_semantics(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["pipeline"].update(counterQuerySemantics="raw-total")),
            "counterQuerySemantics",
        )

    def test_rejects_healthy_missing_telemetry(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["pipeline"].update(silenceDisposition="healthy")),
            "silenceDisposition",
        )

    def test_rejects_excessive_silence_window(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["pipeline"].update(maximumTelemetrySilenceSeconds=600)),
            "maximumTelemetrySilenceSeconds",
        )

    def test_rejects_high_cardinality_admission_attribute(self) -> None:
        def mutation(policy: dict) -> None:
            self.instrument(policy, contract.ADMISSION)["allowedAttributes"].append("remote_ip")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "admission allowed attributes|high-cardinality")

    def test_rejects_plane_value_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.instrument(policy, contract.ACTIVE)["attributeValues"]["plane"] = ["public", "management"]
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "active attribute values")

    def test_rejects_outcome_value_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.instrument(policy, contract.ADMISSION)["attributeValues"]["outcome"] = ["accepted", "denied"]
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "admission attribute values")

    def test_rejects_management_rejection_not_critical(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "management-admission-rejected-critical")["severity"] = "warning"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "management rejection alert severity")

    def test_rejects_operator_rejection_filter_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "operator-admission-rejected-critical")["requiredFilter"]["outcome"] = "accepted"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "operator rejection alert requiredFilter")

    def test_rejects_public_warning_threshold_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "public-admission-rejected-warning")["threshold"] = 2
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "public-admission-rejected-warning threshold")

    def test_rejects_public_critical_window_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "public-admission-rejected-critical")["evaluationWindowSeconds"] = 60
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "public-admission-rejected-critical evaluationWindowSeconds|cannot contain")

    def test_rejects_public_warning_window_incompatible_with_export_interval(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "public-admission-rejected-warning")["evaluationWindowSeconds"] = 120
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "public-admission-rejected-warning evaluationWindowSeconds|cannot contain")

    def test_rejects_public_active_threshold_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "public-active-sustained-warning")["threshold"] = 204
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "public-active-sustained-warning threshold")

    def test_rejects_management_saturation_threshold_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "management-active-saturated-critical")["threshold"] = 9
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "management-active-saturated-critical threshold|cannot exceed")

    def test_rejects_operator_warning_filter_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "operator-active-sustained-warning")["requiredFilter"]["plane"] = "public"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "operator-active-sustained-warning requiredFilter")

    def test_rejects_stale_alert_missing_plane(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "listener-admission-telemetry-stale-critical")["requiredAttributeCoverage"]["plane"] = ["public", "operator"]
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "telemetry stale alert requiredAttributeCoverage")

    def test_rejects_backend_rule_in_repository_base(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["adapterEvidence"].update(repositoryBaseContainsBackendSpecificRules=True)),
            "repositoryBaseContainsBackendSpecificRules",
        )

    def test_rejects_notification_route_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["adapterEvidence"].update(independentNotificationRouteRequired=False)),
            "independentNotificationRouteRequired",
        )

    def test_rejects_alert_engine_self_monitoring_opt_out(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["adapterEvidence"].update(alertEngineSelfMonitoringRequired=False)),
            "alertEngineSelfMonitoringRequired",
        )

    def test_rejects_missing_management_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove("management-listener-single-rejection")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_metric_source_identity_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.ADMISSION_PATH, contract.ACTIVE, "coding_agent.listener_connections.current"),
            "listener admission source",
        )

    def test_rejects_source_plane_label_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.ADMISSION_PATH, '("plane", "management")', '("plane", "admin")'),
            "listener active gauge labels",
        )

    def test_rejects_meter_registration_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.OBSERVABILITY_PATH, "AgentListenerConnectionAdmission.MeterName,", "// listener meter removed"),
            "OpenTelemetry meter registration",
        )

    def test_rejects_configmap_limit_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.CONFIGMAP_PATH, 'AgentHttpTransport__OperatorMaxConcurrentConnections: "32"', 'AgentHttpTransport__OperatorMaxConcurrentConnections: "33"'),
            "Kubernetes ConfigMap",
        )

    def test_rejects_export_interval_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.CONFIGMAP_PATH, 'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "60000"', 'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "120000"'),
            "Kubernetes telemetry configuration",
        )

    def test_rejects_runbook_authority_warning_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.RUNBOOK_PATH, "不能证明连接已释放或 listener 健康", "is authoritative"),
            "operations runbook",
        )

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.WORKFLOWS[0], contract.VALIDATOR_COMMAND, "python3 -c \"print('skip listener alerts')\""),
            "workflow .github/workflows/production-ci.yml",
        )

    def test_rejects_release_gate_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.WORKFLOWS[1], contract.VALIDATOR_COMMAND, "python3 -c \"print('skip listener alerts')\""),
            "workflow .github/workflows/release-image.yml",
        )


    def test_rejects_missing_operator_security_instrument(self) -> None:
        def mutation(policy: dict) -> None:
            policy["instruments"] = [item for item in policy["instruments"] if item["name"] != contract.SECURITY_REJECTION]
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "instrument identities")

    def test_rejects_operator_security_metric_identity_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.instrument(policy, contract.SECURITY_REJECTION)["name"] += ".changed"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "instrument identities")

    def test_rejects_operator_security_high_cardinality_attribute(self) -> None:
        def mutation(policy: dict) -> None:
            self.instrument(policy, contract.SECURITY_REJECTION)["allowedAttributes"].append("remote_ip")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "operator security rejection allowed attributes|high-cardinality")

    def test_rejects_operator_security_reason_value_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.instrument(policy, contract.SECURITY_REJECTION)["attributeValues"]["reason"] = ["connection_limit", "server_name", "certificate_subject"]
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "operator security rejection attribute values")

    def test_rejects_operator_security_raw_total_semantics(self) -> None:
        def mutation(policy: dict) -> None:
            self.instrument(policy, contract.SECURITY_REJECTION)["semantics"] = "Compare the raw cumulative total."
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "operator security rejection counter semantics")

    def test_rejects_missing_operator_security_reason_alert(self) -> None:
        def mutation(policy: dict) -> None:
            policy["alerts"] = [item for item in policy["alerts"] if item["id"] != "operator-security-server-name-critical"]
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "alert identities")

    def test_rejects_operator_security_alert_filter_drift(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "operator-security-client-certificate-critical")["requiredFilter"]["reason"] = "server_name"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "operator-security-client-certificate-critical requiredFilter")

    def test_rejects_operator_security_alert_raw_total_condition(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "operator-security-connection-limit-critical")["condition"] = "raw-total-greater-than-zero"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "operator-security-connection-limit-critical condition")

    def test_rejects_operator_security_alert_healthy_missing_telemetry(self) -> None:
        def mutation(policy: dict) -> None:
            self.alert(policy, "operator-security-server-name-critical")["onMissingTelemetry"] = "healthy"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "operator-security-server-name-critical onMissingTelemetry")

    def test_rejects_missing_operator_security_synthetic_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove("operator-security-client-certificate-rejection")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_fixed_reason_mapping_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove("fixed_operator_security_reason_label_mapping")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_missing_reason_notification_timeline_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove("operator_security_reason_alert_notification_timelines")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_missing_notification_delivery_contract(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p.pop("notificationDelivery")),
            "notificationDelivery",
        )

    def test_rejects_notification_grouping_by_instance(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["incidentIdentity"]["groupBy"][-1] = "instance"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification incident groupBy")

    def test_rejects_notification_forbidden_grouping_coverage_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["incidentIdentity"]["forbiddenGroupBy"].remove("sni")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification incident forbiddenGroupBy")

    def test_rejects_disabled_cross_replica_notification_deduplication(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["incidentIdentity"]["crossAlertEngineReplicaDeduplicationRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "cross-alert-engine-replica deduplication")

    def test_rejects_collapsed_security_reason_incident_identity(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["incidentIdentity"]["securityReasonAlertIdsRemainDistinct"].pop()
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "security reason incident identities")

    def test_rejects_notification_initial_delay_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["timing"]["initialNotificationDelaySeconds"] = 300
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "initialNotificationDelaySeconds")

    def test_rejects_notification_group_interval_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["timing"]["groupIntervalSeconds"] = 600
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "groupIntervalSeconds")

    def test_rejects_notification_repeat_interval_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["timing"]["repeatIntervalSeconds"] = 14399
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "repeatIntervalSeconds")

    def test_rejects_disabled_resolved_notifications(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["timing"]["sendResolvedRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "sendResolvedRequired")

    def test_rejects_resolved_notification_deadline_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["timing"]["resolvedNotificationDeadlineSeconds"] = 900
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "resolvedNotificationDeadlineSeconds")

    def test_rejects_first_firing_notification_suppression(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["stormControl"]["firstFiringNotificationMustNotBeSuppressed"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "firstFiringNotificationMustNotBeSuppressed")

    def test_rejects_first_resolved_notification_suppression(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["stormControl"]["firstResolvedNotificationMustNotBeSuppressed"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "firstResolvedNotificationMustNotBeSuppressed")

    def test_rejects_aggregate_alert_inhibition_of_reason_alerts(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["stormControl"]["aggregateOperatorAdmissionMayNotInhibitReasonAlerts"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "aggregateOperatorAdmissionMayNotInhibitReasonAlerts")

    def test_rejects_reason_alert_cross_inhibition(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["stormControl"]["reasonAlertsMayNotInhibitEachOther"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "reasonAlertsMayNotInhibitEachOther")

    def test_rejects_alert_engine_failover_identity_loss(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["failover"]["alertEngineReplicaFailoverMustPreserveIncidentIdentity"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "alertEngineReplicaFailoverMustPreserveIncidentIdentity")

    def test_rejects_notification_route_failover_identity_loss(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["failover"]["notificationRouteFailoverMustPreserveIncidentIdentity"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notificationRouteFailoverMustPreserveIncidentIdentity")

    def test_rejects_healthy_notification_delivery_failure(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["failover"]["deliveryFailureDisposition"] = "healthy"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification delivery failure disposition")

    def test_rejects_missing_notification_synthetic_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "resolved-transition-sends-first-resolved-notification"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_notification_route_security(self) -> None:
        self.validate_mutation(
            lambda root: self.mutate_policy(root, lambda p: p["notificationDelivery"].pop("routeSecurity")),
            "routeSecurity",
        )

    def test_rejects_notification_receiver_without_tls(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["tlsRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "endpoint policy tlsRequired")

    def test_rejects_notification_receiver_skip_verify(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["insecureSkipVerifyForbidden"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "insecureSkipVerifyForbidden")

    def test_rejects_notification_ambient_proxy_inheritance(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["proxyFromEnvironmentForbidden"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "proxyFromEnvironmentForbidden")

    def test_rejects_missing_notification_resolved_address_policy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"].pop("resolvedAddressPolicy")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification endpoint policy")

    def test_rejects_notification_resolved_address_policy_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["allowDnsFallback"] = True
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification resolved-address policy")

    def test_rejects_untrusted_notification_resolver_boundary(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["trustedResolverBoundaryRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "trustedResolverBoundaryRequired")

    def test_rejects_notification_without_resolved_address_allowlist(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["resolvedAddressAllowlistRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "resolvedAddressAllowlistRequired")

    def test_rejects_notification_dns_resolution_reuse_across_new_connections(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["resolveBeforeEveryNewConnection"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "resolveBeforeEveryNewConnection")

    def test_rejects_notification_partial_dns_answer_validation(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["allResolvedAddressesMustBeApproved"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "allResolvedAddressesMustBeApproved")

    def test_rejects_notification_mixed_dns_answer_subset_fallback(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["mixedApprovedAndUnapprovedAnswerSetDisposition"] = "use-approved-subset"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification mixed DNS answer disposition")

    def test_rejects_notification_validated_address_second_resolution(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["validatedAddressMustBeDialedWithoutSecondResolution"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "validatedAddressMustBeDialedWithoutSecondResolution")

    def test_rejects_notification_connected_peer_address_mismatch_acceptance(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["connectedPeerAddressMustMatchValidatedAddress"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "connectedPeerAddressMustMatchValidatedAddress")

    def test_rejects_unvalidated_notification_connection_reuse(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["connectionReuseMayOnlyUsePreviouslyValidatedPeer"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "connectionReuseMayOnlyUsePreviouslyValidatedPeer")

    def test_rejects_ipv4_only_notification_address_validation(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["ipv4AndIpv6ValidationRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "ipv4AndIpv6ValidationRequired")

    def test_rejects_unreviewed_notification_ip_literal(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["ipLiteralDestinationRequiresExplicitAddressAllowlist"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "ipLiteralDestinationRequiresExplicitAddressAllowlist")

    def test_rejects_implicit_notification_non_global_address(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["nonGlobalAddressRequiresExplicitAddressAllowlist"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "nonGlobalAddressRequiresExplicitAddressAllowlist")

    def test_rejects_notification_loopback_link_local_or_metadata_endpoint(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["loopbackLinkLocalAndMetadataEndpointsForbidden"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "loopbackLinkLocalAndMetadataEndpointsForbidden")

    def test_rejects_disabled_notification_dns_rebinding_protection(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["dnsRebindingProtectionRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "dnsRebindingProtectionRequired")

    def test_rejects_notification_stale_dns_answer_fallback(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["staleDnsAnswerFallbackForbidden"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "staleDnsAnswerFallbackForbidden")

    def test_rejects_notification_direct_ip_fallback(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["directIpFallbackForbidden"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "directIpFallbackForbidden")

    def test_rejects_notification_redirect_without_address_revalidation(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["sameOriginRedirectMustRevalidateOnNewConnection"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "sameOriginRedirectMustRevalidateOnNewConnection")

    def test_rejects_notification_tls_name_or_host_ip_substitution(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["tlsServerNameAndHttpHostMustUseReviewedHostname"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "tlsServerNameAndHttpHostMustUseReviewedHostname")

    def test_rejects_resolved_ip_as_notification_tls_name_or_host(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["resolvedIpMayNotReplaceTlsServerNameOrHttpHost"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "resolvedIpMayNotReplaceTlsServerNameOrHttpHost")

    def test_rejects_notification_resolver_failure_as_healthy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["endpointPolicy"]["resolvedAddressPolicy"]["resolutionOrEgressValidationFailureDisposition"] = "healthy"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification resolution or egress validation failure disposition")

    def test_rejects_missing_notification_dns_rebinding_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "dns-rebinding-address-change-is-rejected-before-connect"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_notification_dns_rebinding_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove(
                "notification-receiver-dns-rebinding-address-change"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_notification_connected_peer_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove(
                "notification_validated_address_dial_and_connected_peer_match_proof"
            )
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_inline_notification_credentials(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["credentialPolicy"]["inlineSecretsForbidden"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "inlineSecretsForbidden")

    def test_rejects_secret_values_in_notification_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["credentialPolicy"]["secretValuesForbiddenInRenderedEvidence"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "secretValuesForbiddenInRenderedEvidence")

    def test_rejects_sensitive_notification_payload_field(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["payloadPolicy"]["allowedFields"].append("credential")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification payload allowed fields")

    def test_rejects_notification_payload_forbidden_coverage_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["payloadPolicy"]["forbiddenSensitiveFields"].remove("authorization")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification payload forbidden fields")

    def test_rejects_unbounded_notification_request_timeout(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["deliveryClient"]["requestTimeoutSeconds"] = 0
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification request timeout")

    def test_rejects_receiver_without_ambiguous_retry_duplicate_tolerance(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["deliveryClient"]["receiverMustTolerateDuplicateDeliveryAfterAmbiguousFailure"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "receiverMustTolerateDuplicateDeliveryAfterAmbiguousFailure")

    def test_rejects_notification_reload_without_offline_validation(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["reloadAndEvidence"]["offlineConfigValidationRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "offlineConfigValidationRequired")

    def test_rejects_notification_reload_without_last_known_good(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["reloadAndEvidence"]["failedReloadMustRetainLastKnownGoodConfig"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "failedReloadMustRetainLastKnownGoodConfig")

    def test_rejects_missing_notification_certificate_failure_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove("notification-receiver-certificate-validation-failure")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_notification_secret_redaction_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove("notification_secret_reference_version_and_redaction_proof")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_missing_notification_message_authenticity_policy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"].pop("messageAuthenticityPolicy")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification route security")

    def test_rejects_notification_message_authenticity_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["acceptUnsigned"] = True
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification message authenticity policy")

    def test_rejects_notification_signature_profile_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["profile"] = "custom/v1"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "message authenticity profile")

    def test_rejects_notification_signature_method_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["httpMethod"] = "GET"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "message authenticity httpMethod")

    def test_rejects_notification_signature_content_type_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["contentType"] = "text/plain"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "message authenticity contentType")

    def test_rejects_notification_without_http_message_signature(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["httpMessageSignaturesRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "httpMessageSignaturesRequired")

    def test_rejects_notification_without_content_digest(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["contentDigestRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "contentDigestRequired")

    def test_rejects_notification_content_digest_algorithm_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["contentDigestAlgorithm"] = "sha-512"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "contentDigestAlgorithm")

    def test_rejects_notification_signature_algorithm_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["signatureAlgorithm"] = "rsa-pss-sha512"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "signatureAlgorithm")

    def test_rejects_notification_signature_tag_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["requiredSignatureTag"] = "other/v1"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "requiredSignatureTag")

    def test_rejects_notification_signature_covered_component_removal(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["requiredCoveredComponents"].remove("content-digest")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "requiredCoveredComponents")

    def test_rejects_notification_signature_without_key_id(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["keyIdRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "keyIdRequired")

    def test_rejects_inline_notification_signing_key(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["signingKeyExternalSecretReferenceRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "signingKeyExternalSecretReferenceRequired")

    def test_rejects_notification_signing_key_reused_as_transport_credential(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["signingKeyMustDifferFromTransportCredential"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "signingKeyMustDifferFromTransportCredential")

    def test_rejects_notification_signature_without_created_parameter(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["createdParameterRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "createdParameterRequired")

    def test_rejects_notification_signature_without_expires_parameter(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["expiresParameterRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "expiresParameterRequired")

    def test_rejects_notification_signature_age_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["maximumSignatureAgeSeconds"] = 600
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "maximumSignatureAgeSeconds")

    def test_rejects_notification_signature_clock_skew_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["maximumClockSkewSeconds"] = 120
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "maximumClockSkewSeconds")

    def test_rejects_notification_signature_without_nonce(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["nonceParameterRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "nonceParameterRequired")

    def test_rejects_notification_signature_nonce_reuse(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["nonceMustBeUniquePerHttpAttempt"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "nonceMustBeUniquePerHttpAttempt")

    def test_rejects_notification_delivery_id_header_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["deliveryIdHeader"] = "X-Request-Id"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "deliveryIdHeader")

    def test_rejects_predictable_or_reused_notification_delivery_id(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["deliveryIdMustBeOpaqueAndUniquePerLogicalDelivery"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "deliveryIdMustBeOpaqueAndUniquePerLogicalDelivery")

    def test_rejects_ambiguous_retry_delivery_id_drift(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["deliveryIdStableAcrossAmbiguousRetries"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "deliveryIdStableAcrossAmbiguousRetries")

    def test_rejects_ambiguous_retry_without_fresh_signature_nonce(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["ambiguousRetryMustUseFreshSignatureAndNonce"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "ambiguousRetryMustUseFreshSignatureAndNonce")

    def test_rejects_notification_verification_after_processing(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["receiverMustVerifyDigestAndSignatureBeforeParsingOrProcessing"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "receiverMustVerifyDigestAndSignatureBeforeParsingOrProcessing")

    def test_rejects_non_constant_time_notification_signature_comparison(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["constantTimeSignatureComparisonRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "constantTimeSignatureComparisonRequired")

    def test_rejects_ambiguous_multiple_notification_signatures(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["multipleSignatureAmbiguityForbidden"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "multipleSignatureAmbiguityForbidden")

    def test_rejects_notification_receiver_without_replay_cache(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["receiverReplayCacheRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "receiverReplayCacheRequired")

    def test_rejects_short_notification_replay_cache_retention(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["replayCacheMinimumRetentionSeconds"] = 359
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "replayCacheMinimumRetentionSeconds")

    def test_rejects_notification_receiver_without_idempotency_store(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["receiverIdempotencyStoreRequired"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "receiverIdempotencyStoreRequired")

    def test_rejects_short_notification_idempotency_retention(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["idempotencyRecordMinimumRetentionSeconds"] = 300
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "idempotencyRecordMinimumRetentionSeconds")

    def test_rejects_duplicate_delivery_id_same_digest_reprocessing(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["sameDeliveryIdSameDigestDisposition"] = "process-again"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "sameDeliveryIdSameDigestDisposition")

    def test_rejects_duplicate_delivery_id_different_digest_acceptance(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["sameDeliveryIdDifferentDigestDisposition"] = "accept"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "sameDeliveryIdDifferentDigestDisposition")

    def test_rejects_unsigned_notification_fallback(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["unsignedOrInvalidSignatureFallbackForbidden"] = False
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "unsignedOrInvalidSignatureFallbackForbidden")

    def test_rejects_notification_signature_failure_as_healthy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"]["signatureFreshnessReplayOrIdempotencyFailureDisposition"] = "healthy"
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "signatureFreshnessReplayOrIdempotencyFailureDisposition")

    def test_rejects_missing_notification_tamper_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "tampered-body-or-covered-component-is-rejected")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_notification_replay_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove(
                "notification-receiver-replayed-signature-nonce")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_notification_idempotency_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove(
                "notification_same_delivery_id_different_digest_rejection_proof")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_notification_authenticity_runbook_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root, contract.RUNBOOK_PATH, "notification receiver authenticity/replay drill", "notification drill"),
            "operations runbook",
        )

    def test_rejects_missing_notification_signing_key_lifecycle_policy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"].pop(
                "signingKeyLifecyclePolicy")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification message authenticity policy")

    def test_rejects_notification_signing_key_lifecycle_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            self.signing_key_lifecycle(policy)["acceptAnyKey"] = True
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification signing key lifecycle policy")

    def test_rejects_unversioned_notification_signing_key_id(self) -> None:
        self.validate_lifecycle_mutation("versionedKeyIdRequired", False)

    def test_rejects_signing_key_id_without_exact_secret_version_binding(self) -> None:
        self.validate_lifecycle_mutation("keyIdMustBindExactSecretVersion", False)

    def test_rejects_dynamic_notification_key_algorithm_allowlist(self) -> None:
        self.validate_lifecycle_mutation("keyAndAlgorithmAllowlistMustBeStatic", False)

    def test_rejects_key_id_selected_notification_signature_algorithm(self) -> None:
        self.validate_lifecycle_mutation("keyIdMayNotSelectAlgorithm", False)

    def test_rejects_request_driven_remote_key_discovery(self) -> None:
        self.validate_lifecycle_mutation("remoteKeyDiscoveryFromRequestForbidden", False)

    def test_rejects_multiple_active_notification_signing_keys(self) -> None:
        self.validate_lifecycle_mutation("singleActiveSigningKeyRequired", False)

    def test_rejects_new_signatures_from_retiring_key(self) -> None:
        self.validate_lifecycle_mutation("newSignaturesMustUseActiveKey", False)

    def test_rejects_more_than_two_notification_verification_keys(self) -> None:
        self.validate_lifecycle_mutation("maximumAcceptedVerificationKeys", 3)

    def test_rejects_single_phase_notification_key_rotation(self) -> None:
        self.validate_lifecycle_mutation("twoPhaseRotationRequired", False)

    def test_rejects_notification_key_overlap_shorter_than_freshness_window(self) -> None:
        self.validate_lifecycle_mutation("rotationOverlapSeconds", 359)

    def test_rejects_notification_key_overlap_longer_than_replay_retention(self) -> None:
        self.validate_lifecycle_mutation("rotationOverlapSeconds", 361)

    def test_rejects_old_key_signing_after_activation(self) -> None:
        self.validate_lifecycle_mutation("oldKeySigningForbiddenAfterActivation", False)

    def test_rejects_old_key_verification_after_overlap(self) -> None:
        self.validate_lifecycle_mutation("oldKeyVerificationForbiddenAfterOverlap", False)

    def test_rejects_revocation_that_waits_for_rotation_overlap(self) -> None:
        self.validate_lifecycle_mutation("forcedRevocationBypassesOverlap", False)

    def test_rejects_delayed_revoked_key_rejection(self) -> None:
        self.validate_lifecycle_mutation("revokedKeyMustBeRejectedImmediately", False)

    def test_rejects_notification_secret_version_rollback(self) -> None:
        self.validate_lifecycle_mutation("secretVersionRollbackForbidden", False)

    def test_rejects_key_set_without_offline_validation(self) -> None:
        self.validate_lifecycle_mutation("offlineKeySetValidationRequired", False)

    def test_rejects_non_revocation_reload_without_last_known_good(self) -> None:
        self.validate_lifecycle_mutation("failedNonRevocationReloadMustRetainLastKnownGood", False)

    def test_rejects_failed_revocation_reload_that_keeps_signing(self) -> None:
        self.validate_lifecycle_mutation(
            "failedRevocationReloadMustStopSigningAndBecomeNotHealthy", False)

    def test_rejects_signing_key_values_in_logs_metrics_or_evidence(self) -> None:
        self.validate_lifecycle_mutation("keyValuesForbiddenInLogsMetricsAndEvidence", False)

    def test_rejects_unknown_notification_key_id_acceptance(self) -> None:
        self.validate_lifecycle_mutation("unknownKeyIdDisposition", "fetch-and-retry")

    def test_rejects_retired_or_revoked_notification_key_acceptance(self) -> None:
        self.validate_lifecycle_mutation("retiredOrRevokedKeyDisposition", "accept")

    def test_rejects_uncertain_key_store_or_revocation_state_as_healthy(self) -> None:
        self.validate_lifecycle_mutation(
            "keyStoreReloadOrRevocationStateUncertainDisposition", "healthy")

    def test_rejects_missing_notification_key_rotation_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "signing-key-two-phase-rotation-preserves-valid-in-flight-delivery")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_notification_key_revocation_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove(
                "notification-signing-key-emergency-revocation")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_notification_key_lifecycle_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove(
                "notification_signing_key_reload_rollback_and_failure_disposition_proof")
        self.validate_mutation(lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_notification_key_lifecycle_runbook_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                contract.RUNBOOK_PATH,
                "notification signing-key rotation/revocation drill",
                "notification signing-key drill",
            ),
            "operations runbook",
        )


    def test_rejects_missing_notification_signing_key_custody_policy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"].pop(
                "signingKeyCustodyPolicy")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification message authenticity policy",
        )

    def test_rejects_notification_signing_key_custody_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            self.signing_key_custody(policy)["allowPlaintextExport"] = True
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification signing key custody policy",
        )

    def test_rejects_custody_external_secret_store_required_drift(self) -> None:
        self.validate_custody_mutation("externalSecretStoreRequired", False)

    def test_rejects_custody_plaintext_environment_variable_forbidden_drift(self) -> None:
        self.validate_custody_mutation("plaintextEnvironmentVariableForbidden", False)

    def test_rejects_custody_command_line_argument_forbidden_drift(self) -> None:
        self.validate_custody_mutation("commandLineArgumentForbidden", False)

    def test_rejects_custody_config_map_repository_or_image_storage_forbidden_drift(self) -> None:
        self.validate_custody_mutation("configMapRepositoryOrImageStorageForbidden", False)

    def test_rejects_custody_persistent_local_cache_forbidden_drift(self) -> None:
        self.validate_custody_mutation("persistentLocalCacheForbidden", False)

    def test_rejects_custody_exact_secret_version_read_required_drift(self) -> None:
        self.validate_custody_mutation("exactSecretVersionReadRequired", False)

    def test_rejects_custody_unversioned_or_latest_alias_fallback_forbidden_drift(self) -> None:
        self.validate_custody_mutation("unversionedOrLatestAliasFallbackForbidden", False)

    def test_rejects_custody_workload_bound_identity_required_drift(self) -> None:
        self.validate_custody_mutation("workloadBoundIdentityRequired", False)

    def test_rejects_custody_static_signer_identity_binding_required_drift(self) -> None:
        self.validate_custody_mutation("staticSignerIdentityBindingRequired", False)

    def test_rejects_custody_least_privilege_secret_get_only_required_drift(self) -> None:
        self.validate_custody_mutation("leastPrivilegeSecretGetOnlyRequired", False)

    def test_rejects_custody_secret_list_watch_or_enumerate_permission_forbidden_drift(self) -> None:
        self.validate_custody_mutation("secretListWatchOrEnumeratePermissionForbidden", False)

    def test_rejects_custody_unrelated_secret_access_forbidden_drift(self) -> None:
        self.validate_custody_mutation("unrelatedSecretAccessForbidden", False)

    def test_rejects_custody_signer_receiver_and_transport_credential_identity_separation_required_drift(self) -> None:
        self.validate_custody_mutation("signerReceiverAndTransportCredentialIdentitySeparationRequired", False)

    def test_rejects_custody_signer_only_key_material_access_required_drift(self) -> None:
        self.validate_custody_mutation("signerOnlyKeyMaterialAccessRequired", False)

    def test_rejects_custody_key_material_may_exist_only_in_signer_process_memory_drift(self) -> None:
        self.validate_custody_mutation("keyMaterialMayExistOnlyInSignerProcessMemory", False)

    def test_rejects_custody_bounded_in_memory_lease_required_drift(self) -> None:
        self.validate_custody_mutation("boundedInMemoryLeaseRequired", False)

    def test_rejects_custody_last_known_good_use_requires_unexpired_lease_and_known_non_revoked_state_drift(self) -> None:
        self.validate_custody_mutation("lastKnownGoodUseRequiresUnexpiredLeaseAndKnownNonRevokedState", False)

    def test_rejects_custody_use_after_lease_expiry_forbidden_drift(self) -> None:
        self.validate_custody_mutation("useAfterLeaseExpiryForbidden", False)

    def test_rejects_custody_discard_on_rotation_revocation_or_shutdown_required_drift(self) -> None:
        self.validate_custody_mutation("discardOnRotationRevocationOrShutdownRequired", False)

    def test_rejects_custody_core_crash_and_diagnostic_dump_exposure_forbidden_drift(self) -> None:
        self.validate_custody_mutation("coreCrashAndDiagnosticDumpExposureForbidden", False)

    def test_rejects_custody_plaintext_swap_or_pagefile_exposure_forbidden_drift(self) -> None:
        self.validate_custody_mutation("plaintextSwapOrPagefileExposureForbidden", False)

    def test_rejects_custody_backup_export_or_replication_outside_approved_secret_store_forbidden_drift(self) -> None:
        self.validate_custody_mutation("backupExportOrReplicationOutsideApprovedSecretStoreForbidden", False)

    def test_rejects_custody_key_values_and_derived_authentication_material_forbidden_in_diagnostics_drift(self) -> None:
        self.validate_custody_mutation("keyValuesAndDerivedAuthenticationMaterialForbiddenInDiagnostics", False)

    def test_rejects_custody_audit_metadata_must_exclude_secret_value_ciphertext_and_derived_authenticator_drift(self) -> None:
        self.validate_custody_mutation("auditMetadataMustExcludeSecretValueCiphertextAndDerivedAuthenticator", False)

    def test_rejects_notification_signing_key_memory_lease_drift(self) -> None:
        self.validate_custody_mutation("maximumInMemoryLeaseSeconds", 301)

    def test_rejects_notification_signing_key_audit_allowlist_drift(self) -> None:
        self.validate_custody_mutation(
            "auditMetadataAllowlist",
            ["key_id", "secret_version", "operation", "result", "reason_code", "secret_value"],
        )

    def test_rejects_signing_key_store_failure_as_healthy(self) -> None:
        self.validate_custody_mutation("secretStoreReadFailureDisposition", "healthy")

    def test_rejects_uncertain_signer_identity_that_keeps_signing(self) -> None:
        self.validate_custody_mutation(
            "signerIdentityOrAuthorizationUncertainDisposition", "keep-signing")

    def test_rejects_missing_notification_signing_key_get_only_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "signing-key-exact-version-get-with-workload-bound-get-only-identity")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_notification_signing_key_dump_exposure_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove(
                "notification-signing-key-core-crash-diagnostic-dump-or-swap-exposure")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_notification_signing_key_custody_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove(
                "notification_signing_key_get_only_scope_and_list_unrelated_secret_denial_proof")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_notification_signing_key_custody_runbook_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                contract.RUNBOOK_PATH,
                "notification signing-key custody/runtime exposure drill",
                "notification signing-key drill",
            ),
            "operations runbook",
        )

    def test_rejects_missing_notification_signing_key_strength_policy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"].pop(
                "signingKeyStrengthPolicy")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification message authenticity policy",
        )

    def test_rejects_notification_signing_key_strength_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            self.signing_key_strength(policy)["weakKeyFallbackAllowed"] = True
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification signing key strength policy",
        )

    def test_rejects_signing_key_strength_profile_drift(self) -> None:
        self.validate_strength_mutation("profile", "hmac-sha256/v1")

    def test_rejects_signing_key_generation_boundary_drift(self) -> None:
        self.validate_strength_mutation("approvedGenerationBoundary", "application-process")

    def test_rejects_signing_key_without_csprng_generation(self) -> None:
        self.validate_strength_mutation("cryptographicallySecureRandomGenerationRequired", False)

    def test_rejects_signing_key_entropy_below_256_bits(self) -> None:
        self.validate_strength_mutation("minimumEntropyBits", 255)

    def test_rejects_signing_key_decoded_length_drift(self) -> None:
        self.validate_strength_mutation("decodedKeyBytes", 31)

    def test_rejects_signing_key_storage_encoding_drift(self) -> None:
        self.validate_strength_mutation("storageEncoding", "base64url")

    def test_rejects_signing_key_without_canonical_padding(self) -> None:
        self.validate_strength_mutation("canonicalPaddingRequired", False)

    def test_rejects_signing_key_whitespace_or_alternate_alphabet_acceptance(self) -> None:
        self.validate_strength_mutation("whitespaceOrAlternateAlphabetForbidden", False)

    def test_rejects_human_chosen_signing_key_material(self) -> None:
        self.validate_strength_mutation(
            "humanChosenPasswordPassphraseOrDictionaryMaterialForbidden", False)

    def test_rejects_caller_supplied_arbitrary_signing_key_text(self) -> None:
        self.validate_strength_mutation("callerSuppliedArbitraryTextForbidden", False)

    def test_rejects_public_low_entropy_or_prior_key_derivation(self) -> None:
        self.validate_strength_mutation(
            "derivationFromPublicLowEntropyOrPriorKeyMaterialForbidden", False)

    def test_rejects_non_independent_generation_per_secret_version(self) -> None:
        self.validate_strength_mutation("independentGenerationPerSecretVersionRequired", False)

    def test_rejects_cross_boundary_signing_key_reuse(self) -> None:
        self.validate_strength_mutation(
            "reuseAcrossSecretVersionsEnvironmentsTenantsPurposesOrTransportCredentialsForbidden",
            False,
        )

    def test_rejects_signing_key_hash_fingerprint_or_check_value_exposure(self) -> None:
        self.validate_strength_mutation("keyHashFingerprintOrCheckValueExposureForbidden", False)

    def test_rejects_missing_signing_key_generation_provenance(self) -> None:
        self.validate_strength_mutation("generationProvenanceEvidenceRequired", False)

    def test_rejects_signing_key_generation_evidence_allowlist_drift(self) -> None:
        self.validate_strength_mutation(
            "generationEvidenceAllowlist",
            [
                "key_id", "secret_version", "algorithm", "decoded_key_bits",
                "generator_class", "generation_result", "reason_code", "key_hash",
            ],
        )

    def test_rejects_signing_key_generation_evidence_secret_or_fingerprint_exposure(self) -> None:
        self.validate_strength_mutation(
            "generationEvidenceMustExcludeKeyValueCiphertextHashFingerprintAndCheckValue", False)

    def test_rejects_weak_or_unverifiable_signing_key_fallback(self) -> None:
        self.validate_strength_mutation(
            "invalidWeakReusedOrUnverifiableKeyDisposition", "accept-with-warning")

    def test_rejects_missing_signing_key_csprng_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "signing-key-approved-csprng-generates-independent-256-bit-key-per-secret-version")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_signing_key_noncanonical_encoding_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove(
                "notification-signing-key-non-canonical-encoding-or-decoded-length-mismatch")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_signing_key_generation_strength_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove(
                "notification_signing_key_csprng_generation_boundary_and_256_bit_entropy_proof")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_notification_signing_key_generation_strength_runbook_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                contract.RUNBOOK_PATH,
                "notification signing-key generation/strength drill",
                "notification signing-key drill",
            ),
            "operations runbook",
        )

    def test_rejects_missing_notification_signature_base_canonicalization_policy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"].pop(
                "signatureBaseCanonicalizationPolicy")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification message authenticity policy",
        )

    def test_rejects_notification_signature_base_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            self.signature_base_canonicalization(policy)["normalizationFallbackAllowed"] = True
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification signature-base canonicalization policy",
        )

    def test_rejects_notification_signature_base_profile_drift(self) -> None:
        self.validate_canonicalization_mutation("profile", "rfc9421/default")

    def test_rejects_notification_signature_label_drift(self) -> None:
        self.validate_canonicalization_mutation("signatureLabel", "sig1")

    def test_rejects_notification_signature_input_non_dictionary(self) -> None:
        self.validate_canonicalization_mutation("signatureInputStructuredFieldType", "list")

    def test_rejects_notification_signature_non_dictionary(self) -> None:
        self.validate_canonicalization_mutation("signatureStructuredFieldType", "list")

    def test_rejects_signature_input_member_non_inner_list(self) -> None:
        self.validate_canonicalization_mutation("signatureInputMemberValueType", "item")

    def test_rejects_signature_member_non_byte_sequence(self) -> None:
        self.validate_canonicalization_mutation("signatureMemberValueType", "string")

    def test_rejects_multiple_signature_input_members(self) -> None:
        self.validate_canonicalization_mutation("singleSignatureInputMemberRequired", False)

    def test_rejects_multiple_signature_members(self) -> None:
        self.validate_canonicalization_mutation("singleSignatureMemberRequired", False)

    def test_rejects_signature_and_input_label_mismatch_acceptance(self) -> None:
        self.validate_canonicalization_mutation("signatureAndInputLabelsMustMatchExactly", False)

    def test_rejects_raw_duplicate_dictionary_or_parameter_normalization(self) -> None:
        self.validate_canonicalization_mutation("rawDuplicateDictionaryKeysOrParametersForbidden", False)

    def test_rejects_partial_structured_field_parse_acceptance(self) -> None:
        self.validate_canonicalization_mutation("structuredFieldParsingMustConsumeEntireFieldValue", False)

    def test_rejects_unknown_signature_parameter_acceptance(self) -> None:
        self.validate_canonicalization_mutation("unknownSignatureParametersForbidden", False)

    def test_rejects_signature_base_covered_component_order_drift(self) -> None:
        self.validate_canonicalization_mutation(
            "requiredCoveredComponentsInOrder",
            ["@authority", "@method", "@path", "@query", "content-type",
             "content-digest", "x-coding-agent-delivery-id"],
        )

    def test_rejects_duplicate_covered_component_identifier_acceptance(self) -> None:
        self.validate_canonicalization_mutation("duplicateCoveredComponentIdentifiersForbidden", False)

    def test_rejects_non_exact_covered_component_identifier_matching(self) -> None:
        self.validate_canonicalization_mutation("coveredComponentIdentifiersMustMatchExactly", False)

    def test_rejects_mixed_case_covered_field_names(self) -> None:
        self.validate_canonicalization_mutation("coveredFieldNamesMustBeLowercase", False)

    def test_rejects_covered_component_identifier_parameters(self) -> None:
        self.validate_canonicalization_mutation("coveredComponentIdentifierParametersForbidden", False)

    def test_rejects_covered_field_multi_instance_ambiguity(self) -> None:
        self.validate_canonicalization_mutation(
            "requiredSingleInstanceCoveredFields", ["content-type", "content-digest"])

    def test_rejects_signature_parameter_order_drift(self) -> None:
        self.validate_canonicalization_mutation(
            "requiredSignatureParametersInOrder", ["keyid", "created", "expires", "nonce", "alg", "tag"])

    def test_rejects_non_integer_signature_time_parameters(self) -> None:
        self.validate_canonicalization_mutation("createdAndExpiresMustBeIntegers", False)

    def test_rejects_non_string_signature_identity_parameters(self) -> None:
        self.validate_canonicalization_mutation("nonceKeyIdAlgorithmAndTagMustBeStrings", False)

    def test_rejects_signature_base_algorithm_parameter_drift(self) -> None:
        self.validate_canonicalization_mutation("algorithmParameter", "rsa-pss-sha512")

    def test_rejects_signature_base_tag_parameter_drift(self) -> None:
        self.validate_canonicalization_mutation("tagParameter", "other/v1")

    def test_rejects_signature_params_before_final_base_line(self) -> None:
        self.validate_canonicalization_mutation("signatureParamsMustBeFinalBaseLine", False)

    def test_rejects_non_ascii_signature_base(self) -> None:
        self.validate_canonicalization_mutation("signatureBaseEncoding", "utf-8")

    def test_rejects_crlf_signature_base_separator(self) -> None:
        self.validate_canonicalization_mutation("signatureBaseLineSeparator", "crlf")

    def test_rejects_signature_base_trailing_line_separator(self) -> None:
        self.validate_canonicalization_mutation("signatureBaseMustHaveNoTrailingLineSeparator", False)

    def test_rejects_signed_component_values_not_derived_from_received_request(self) -> None:
        self.validate_canonicalization_mutation("receiverMustDeriveComponentsFromReceivedTargetMessage", False)

    def test_rejects_forwarded_or_reconstructed_target_fallback(self) -> None:
        self.validate_canonicalization_mutation("forwardedOrReconstructedTargetFallbackForbidden", False)

    def test_rejects_signing_before_final_route_or_header_materialization(self) -> None:
        self.validate_canonicalization_mutation("signAfterFinalRoutingAndHeaderMaterializationRequired", False)

    def test_rejects_post_signing_covered_component_mutation(self) -> None:
        self.validate_canonicalization_mutation("postSigningCoveredComponentMutationForbidden", False)

    def test_rejects_authority_path_or_query_reserialization(self) -> None:
        self.validate_canonicalization_mutation("authorityPathAndQuerySerializationMustRemainByteStable", False)

    def test_rejects_rewriting_intermediary_without_distinct_resign(self) -> None:
        self.validate_canonicalization_mutation(
            "rewritingIntermediaryMustVerifyThenResignWithDistinctKeyRequired", False)

    def test_rejects_malformed_signature_base_as_healthy(self) -> None:
        self.validate_canonicalization_mutation(
            "malformedAmbiguousDuplicateUnknownOrUnresolvedInputDisposition", "reject")

    def test_rejects_missing_signature_raw_duplicate_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "raw-duplicate-signature-label-or-parameter-is-rejected-before-structured-field-normalization")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_signature_intermediary_rewrite_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove(
                "notification-post-signing-authority-path-query-or-header-rewrite-without-distinct-resign")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_signature_base_canonicalization_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove(
                "notification_signature_params_final_line_parameter_order_type_algorithm_and_tag_proof")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_notification_signature_base_runbook_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                contract.RUNBOOK_PATH,
                "notification signature-base canonicalization/intermediary rewrite drill",
                "notification signature drill",
            ),
            "operations runbook",
        )

    def test_rejects_missing_content_digest_verification_policy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"].pop(
                "contentDigestVerificationPolicy")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification message authenticity policy",
        )

    def test_rejects_content_digest_verification_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            self.content_digest_verification(policy)["normalizeThenAccept"] = True
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification content-digest verification policy",
        )

    def test_rejects_every_content_digest_verification_field_drift(self) -> None:
        mutations = {
            "profile": "rfc9530-lenient/v1",
            "structuredFieldType": "list",
            "requiredAlgorithm": "sha-512",
            "exactlyOneDigestMemberRequired": False,
            "digestMemberValueType": "string",
            "decodedDigestBytes": 31,
            "singleContentDigestFieldInstanceRequired": False,
            "rawDuplicateDictionaryKeysOrParametersForbidden": False,
            "structuredFieldParsingMustConsumeEntireFieldValue": False,
            "unknownDigestAlgorithmsForbidden": False,
            "digestMemberParametersForbidden": False,
            "canonicalByteSequenceSerializationRequired": False,
            "headerFieldOnlyRequired": False,
            "trailerContentDigestForbidden": False,
            "contentEncodingForbidden": False,
            "digestScope": "decoded-json-text",
            "receiverMustHashExactReceivedContentBytes": False,
            "verifyBeforeJsonParsingOrProcessingRequired": False,
            "digestAndSignatureMustBothSucceedBeforeAcknowledgementOrProcessing": False,
            "boundedStreamingOrBufferingRequired": False,
            "maximumNotificationBodyBytes": 65537,
            "contentLengthIfPresentMustNotExceedMaximumBeforeBodyRead": False,
            "chunkedOrUnknownLengthStillSubjectToExactStreamingLimit": False,
            "oversizeBodyMustBeRejectedBeforeUnboundedAllocation": False,
            "malformedMismatchedUnsupportedOversizedOrUnverifiableDisposition": "reject",
        }
        for key, value in mutations.items():
            with self.subTest(key=key):
                self.validate_content_digest_mutation(key, value)

    def test_rejects_nonpositive_content_digest_body_limit(self) -> None:
        self.validate_content_digest_mutation("maximumNotificationBodyBytes", 0)

    def test_rejects_missing_content_digest_duplicate_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "content-digest-raw-duplicate-algorithm-or-parameter-is-rejected-before-structured-field-normalization")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_content_digest_oversize_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove(
                "notification-content-digest-oversize-known-or-chunked-body-before-unbounded-allocation")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_content_digest_bounded_body_evidence(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove(
                "notification_content_digest_65536_byte_streaming_limit_and_pre_json_verification_proof")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_content_digest_runbook_drill_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                contract.RUNBOOK_PATH,
                "Notification Content-Digest/bounded-body drill",
                "Notification digest drill",
            ),
            "operations runbook",
        )

    def test_rejects_missing_notification_payload_validation_policy(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["routeSecurity"]["messageAuthenticityPolicy"].pop(
                "notificationPayloadValidationPolicy")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification message authenticity policy",
        )

    def test_rejects_notification_payload_validation_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            self.notification_payload_validation(policy)["decodeThenVerify"] = True
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification payload validation policy",
        )

    def test_rejects_every_notification_payload_validation_field_drift(self) -> None:
        mutations = {
            "profile": "json-lenient/v1",
            "acceptedMediaType": "application/*+json",
            "singleContentTypeFieldInstanceRequired": False,
            "contentTypeParametersForbidden": False,
            "mimeSniffingForbidden": False,
            "signedContentTypeMustMatchAcceptedMediaType": False,
            "utf8OnlyRequired": False,
            "byteOrderMarkForbidden": False,
            "invalidUtf8Forbidden": False,
            "singleCompleteJsonValueRequired": False,
            "onlyRfc8259WhitespaceAllowedAfterJsonValue": False,
            "commentsForbidden": False,
            "trailingCommasForbidden": False,
            "duplicateObjectMemberNamesForbiddenAtEveryDepth": False,
            "duplicateNamesMustBeRejectedBeforeObjectMaterialization": False,
            "unescapedControlCharactersForbidden": False,
            "unpairedUnicodeSurrogatesForbidden": False,
            "nonFiniteOrNonRfc8259NumbersForbidden": False,
            "topLevelObjectRequired": False,
            "nestedObjectsForbiddenByEnvelopeSchema": False,
            "arraysForbiddenByEnvelopeSchema": False,
            "typeCoercionForbidden": False,
            "maximumJsonNestingDepth": 3,
            "maximumJsonTokens": 25,
            "maximumMembersPerObject": 12,
            "maximumAggregateStringUtf8Bytes": 4097,
            "maximumSingleStringUtf8Bytes": 2049,
            "maximumNotificationBodyBytes": 65537,
            "digestAndSignatureVerificationBeforeUtf8DecodeOrJsonParsingRequired": False,
            "schemaAndResourceValidationBeforeAcknowledgementOrProcessingRequired": False,
            "schemaValidationBeforeReplayOrIdempotencyStateMutationRequired": False,
            "malformedAmbiguousDuplicateSchemaInvalidOrResourceLimitDisposition": "reject",
        }
        for key, value in mutations.items():
            with self.subTest(key=key):
                self.validate_notification_payload_validation_mutation(key, value)

    def test_rejects_nonpositive_notification_json_resource_limit(self) -> None:
        self.validate_notification_payload_validation_mutation("maximumJsonTokens", 0)

    def test_rejects_notification_payload_policy_unknown_key(self) -> None:
        def mutation(policy: dict) -> None:
            self.notification_payload_policy(policy)["nativeAlertmanagerFallback"] = True
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation),
            "notification payload policy",
        )

    def test_rejects_every_notification_envelope_policy_field_drift(self) -> None:
        payload = self.load_policy(REPOSITORY_ROOT)["notificationDelivery"]["routeSecurity"]["payloadPolicy"]
        mutations = {
            "schemaProfile": "alertmanager-webhook/v4",
            "producerBoundary": "direct-alertmanager-webhook",
            "directNativeAlertmanagerWebhookForbidden": False,
            "alertmanagerInputMustBeValidatedAndNormalizedBeforeDigestAndSignature": False,
            "requiredFields": payload["requiredFields"][:-1],
            "allowedFields": payload["allowedFields"] + ["alerts"],
            "unknownFieldsForbidden": False,
            "fieldTypes": {**payload["fieldTypes"], "policy_id": "number"},
            "nullableFields": ["ends_at", "starts_at"],
            "nonNullFields": payload["nonNullFields"][:-1],
            "allowedSeverityValues": ["info", "warning", "critical"],
            "allowedStatusValues": ["pending", "firing", "resolved"],
            "rfc3339Fields": ["starts_at"],
            "rfc3339TimestampOffsetRequired": False,
            "emptyStringForbidden": False,
            "maximumFieldUtf8Bytes": {**payload["maximumFieldUtf8Bytes"], "runbook_url": 2049},
            "runbookUrlHttpsRequired": False,
            "forbiddenSensitiveFields": payload["forbiddenSensitiveFields"][:-1],
            "freeFormAnnotationsForbidden": False,
            "receiverAcknowledgementMustNotEchoRequestBody": False,
        }
        for key, value in mutations.items():
            with self.subTest(key=key):
                self.validate_notification_payload_policy_mutation(key, value)

    def test_rejects_missing_notification_json_synthetic_scenario(self) -> None:
        def mutation(policy: dict) -> None:
            policy["notificationDelivery"]["requiredSyntheticScenarios"].remove(
                "direct-alertmanager-webhook-or-envelope-schema-drift-is-rejected-before-state-mutation")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "notification synthetic scenarios")

    def test_rejects_missing_notification_json_synthetic_fault(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredSyntheticFaults"].remove(
                "notification-json-invalid-utf8-bom-duplicate-name-or-trailing-data")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter synthetic faults")

    def test_rejects_missing_notification_json_evidence_field(self) -> None:
        def mutation(policy: dict) -> None:
            policy["adapterEvidence"]["requiredFields"].remove(
                "notification_adapter_normalization_exact_envelope_and_pre_state_mutation_validation_proof")
        self.validate_mutation(
            lambda root: self.mutate_policy(root, mutation), "adapter evidence fields")

    def test_rejects_notification_json_runbook_drill_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(
                root,
                contract.RUNBOOK_PATH,
                "Notification JSON/media-type/envelope drill",
                "Notification JSON drill",
            ),
            "operations runbook",
        )

    def test_rejects_operator_security_source_metric_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.ADMISSION_PATH, contract.SECURITY_REJECTION, "coding_agent.operator_listener.security_rejections"),
            "listener admission source",
        )

    def test_rejects_operator_security_source_reason_drift(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.ADMISSION_PATH, 'public const string OperatorServerNameReason = "server_name";', 'public const string OperatorServerNameReason = "sni";'),
            "listener admission source",
        )

    def test_rejects_sparse_counter_runbook_warning_removal(self) -> None:
        self.validate_mutation(
            lambda root: self.replace_once(root, contract.RUNBOOK_PATH, "稀疏 counter 没有 standalone stale-series alert", "counter has a stale alert"),
            "operations runbook",
        )

if __name__ == "__main__":
    unittest.main()
