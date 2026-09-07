#!/usr/bin/env python3
"""Fail-closed contract for endpoint-scoped listener connection alerting."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/listener-connection-admission-policy.json"
README_PATH = "deploy/observability/README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
ROOT_README_PATH = "README.md"
REFERENCE_REVIEW_PATH = "docs/production-agent-reference-review.md"
ADMISSION_PATH = "src/CodingAgent.Api/Security/AgentListenerConnectionAdmission.cs"
OBSERVABILITY_PATH = "src/CodingAgent.Api/Configuration/AgentObservabilityServiceCollectionExtensions.cs"
APPSETTINGS_PATH = "src/CodingAgent.Api/appsettings.Production.json"
CONFIGMAP_PATH = "deploy/kubernetes/configmap.yaml"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
VALIDATOR_COMMAND = "python3 tools/ci/validate_listener_connection_admission_policy.py ."
RUNBOOK_TARGET = "docs/operations-runbook.md#54-listener-connection-admission-and-saturation"
METER = "CodingAgent.ListenerConnections"
ADMISSION = "coding_agent.listener_connections.admission"
ACTIVE = "coding_agent.listener_connections.active"
SECURITY_REJECTION = "coding_agent.operator_listener.security_rejection"
PLANES = ["public", "management", "operator"]
OUTCOMES = ["accepted", "rejected"]
REJECTION_REASONS = ["connection_limit", "server_name", "client_certificate"]
SECURITY_ALERT_IDS = [
    "operator-security-connection-limit-critical",
    "operator-security-server-name-critical",
    "operator-security-client-certificate-critical",
]
LIMITS = {"public": 256, "management": 8, "operator": 32}
FORBIDDEN_ATTRIBUTES = {
    "request", "path", "route", "host", "remote_ip", "remoteIp", "client_ip",
    "tenant", "credential", "connection_id", "connectionId", "exception", "message",
}


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    path = root / relative
    if not path.is_file():
        fail(f"required listener-alert contract file is missing: {relative}")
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


def index_by(values: list[Any], key: str, context: str) -> dict[str, dict[str, Any]]:
    result: dict[str, dict[str, Any]] = {}
    for index, raw in enumerate(values):
        value = require_object(raw, f"{context}[{index}]")
        identifier = value.get(key)
        if not isinstance(identifier, str) or not identifier or identifier in result:
            fail(f"{context} {key}s must be unique non-empty strings.")
        result[identifier] = value
    return result


def parse_policy(root: Path) -> dict[str, Any]:
    try:
        value = json.loads(read(root, POLICY_PATH))
    except (json.JSONDecodeError, UnicodeDecodeError) as error:
        fail(f"listener connection admission policy must be strict JSON: {error}")
    return require_object(value, "listener connection admission policy root")


def validate(root: Path) -> None:
    policy = parse_policy(root)
    require_exact_keys(
        policy,
        {"schema", "policyId", "reviewedAsOf", "scope", "pipeline", "instruments", "alerts", "notificationDelivery", "adapterEvidence", "interpretationConstraints"},
        "listener connection admission policy",
    )
    require_equal(policy["schema"], "coding-agent-listener-connection-admission-policy/v1", "policy schema")
    require_equal(policy["policyId"], "endpoint-scoped-listener-connection-admission", "policy id")
    require_equal(policy["reviewedAsOf"], "2026-09-04", "policy review date")

    scope = require_object(policy["scope"], "policy scope")
    require_exact_keys(scope, {"meterName", "meterVersion", "serviceNames", "listenerLimits"}, "policy scope")
    require_equal(scope["meterName"], METER, "meter name")
    require_equal(scope["meterVersion"], "1.0.0", "meter version")
    require_equal(scope["serviceNames"], ["coding-agent-api"], "service names")
    require_equal(scope["listenerLimits"], LIMITS, "listener limits")

    pipeline = require_object(policy["pipeline"], "policy pipeline")
    require_exact_keys(
        pipeline,
        {"transport", "metricExportIntervalSeconds", "counterTemporality", "counterQuerySemantics", "backendMetricNameMappingRequired", "maximumTelemetrySilenceSeconds", "silenceDisposition"},
        "policy pipeline",
    )
    expected_pipeline = {
        "transport": "otlp-grpc-mtls",
        "metricExportIntervalSeconds": 60,
        "counterTemporality": "Cumulative",
        "counterQuerySemantics": "increase-or-rate-over-window",
        "backendMetricNameMappingRequired": True,
        "maximumTelemetrySilenceSeconds": 180,
        "silenceDisposition": "not-healthy",
    }
    for key, expected in expected_pipeline.items():
        require_equal(pipeline[key], expected, f"pipeline {key}")

    instruments = index_by(require_list(policy["instruments"], "policy instruments"), "name", "policy instruments")
    require_equal(set(instruments), {ADMISSION, ACTIVE, SECURITY_REJECTION}, "instrument identities")
    instrument_keys = {"name", "kind", "unit", "allowedAttributes", "attributeValues", "semantics"}
    admission = instruments[ADMISSION]
    require_exact_keys(admission, instrument_keys, "admission instrument")
    require_equal(admission["kind"], "counter", "admission instrument kind")
    require_equal(admission["unit"], "{connection}", "admission instrument unit")
    require_equal(admission["allowedAttributes"], ["plane", "outcome"], "admission allowed attributes")
    require_equal(admission["attributeValues"], {"plane": PLANES, "outcome": OUTCOMES}, "admission attribute values")
    require(admission["semantics"], "increase or rate", "admission counter semantics")
    require(admission["semantics"], "never compare the raw total", "admission counter semantics")
    security = instruments[SECURITY_REJECTION]
    require_exact_keys(security, instrument_keys, "operator security rejection instrument")
    require_equal(security["kind"], "counter", "operator security rejection instrument kind")
    require_equal(security["unit"], "{connection}", "operator security rejection instrument unit")
    require_equal(security["allowedAttributes"], ["reason"], "operator security rejection allowed attributes")
    require_equal(security["attributeValues"], {"reason": REJECTION_REASONS}, "operator security rejection attribute values")
    require(security["semantics"], "Cumulative sparse", "operator security rejection counter semantics")
    require(security["semantics"], "increase or rate", "operator security rejection counter semantics")
    require(security["semantics"], "never compare the raw total", "operator security rejection counter semantics")
    require(security["semantics"], "always-observed active gauge", "operator security rejection counter semantics")
    active = instruments[ACTIVE]
    require_exact_keys(active, instrument_keys, "active instrument")
    require_equal(active["kind"], "observable-gauge", "active instrument kind")
    require_equal(active["unit"], "{connection}", "active instrument unit")
    require_equal(active["allowedAttributes"], ["plane"], "active allowed attributes")
    require_equal(active["attributeValues"], {"plane": PLANES}, "active attribute values")
    for instrument in instruments.values():
        forbidden = set(instrument["allowedAttributes"]) & FORBIDDEN_ATTRIBUTES
        if forbidden:
            fail(f"high-cardinality listener attributes are forbidden: {sorted(forbidden)}")

    alerts = index_by(require_list(policy["alerts"], "policy alerts"), "id", "policy alerts")
    expected_ids = {
        "management-admission-rejected-critical", "operator-admission-rejected-critical",
        "operator-security-connection-limit-critical", "operator-security-server-name-critical",
        "operator-security-client-certificate-critical",
        "public-admission-rejected-warning", "public-admission-rejected-critical",
        "public-active-sustained-warning", "public-active-near-saturation-critical",
        "management-active-sustained-warning", "management-active-saturated-critical",
        "operator-active-sustained-warning", "operator-active-near-saturation-critical",
        "listener-admission-telemetry-stale-critical",
    }
    require_equal(set(alerts), expected_ids, "alert identities")

    rejection_keys = {"id", "severity", "instrument", "condition", "requiredFilter", "evaluationWindowSeconds", "onMissingTelemetry", "runbook"}
    for plane in ("management", "operator"):
        alert = alerts[f"{plane}-admission-rejected-critical"]
        require_exact_keys(alert, rejection_keys, f"{plane} rejection alert")
        expected = {
            "severity": "critical", "instrument": ADMISSION,
            "condition": "counter-increase-greater-than-zero",
            "requiredFilter": {"plane": plane, "outcome": "rejected"},
            "evaluationWindowSeconds": 120, "onMissingTelemetry": "not-healthy", "runbook": RUNBOOK_TARGET,
        }
        for key, value in expected.items():
            require_equal(alert[key], value, f"{plane} rejection alert {key}")

    for identifier, reason in (
        ("operator-security-connection-limit-critical", "connection_limit"),
        ("operator-security-server-name-critical", "server_name"),
        ("operator-security-client-certificate-critical", "client_certificate"),
    ):
        alert = alerts[identifier]
        require_exact_keys(alert, rejection_keys, identifier)
        expected = {
            "severity": "critical", "instrument": SECURITY_REJECTION,
            "condition": "counter-increase-greater-than-zero",
            "requiredFilter": {"reason": reason}, "evaluationWindowSeconds": 120,
            "onMissingTelemetry": "not-healthy", "runbook": RUNBOOK_TARGET,
        }
        for key, value in expected.items():
            require_equal(alert[key], value, f"{identifier} {key}")

    public_rejection_keys = rejection_keys | {"threshold", "requiredConsecutiveEvaluations"}
    for identifier, severity, threshold, window, evaluations in (
        ("public-admission-rejected-warning", "warning", 1, 300, 3),
        ("public-admission-rejected-critical", "critical", 10, 120, 2),
    ):
        alert = alerts[identifier]
        require_exact_keys(alert, public_rejection_keys, identifier)
        expected = {
            "severity": severity, "instrument": ADMISSION,
            "condition": "counter-increase-greater-than-or-equal", "threshold": threshold,
            "requiredFilter": {"plane": "public", "outcome": "rejected"},
            "evaluationWindowSeconds": window, "requiredConsecutiveEvaluations": evaluations,
            "onMissingTelemetry": "not-healthy", "runbook": RUNBOOK_TARGET,
        }
        for key, value in expected.items():
            require_equal(alert[key], value, f"{identifier} {key}")
        if window < pipeline["metricExportIntervalSeconds"] * evaluations:
            fail(f"{identifier} window cannot contain its required export evaluations.")

    gauge_keys = {"id", "severity", "instrument", "condition", "threshold", "requiredFilter", "evaluationWindowSeconds", "requiredConsecutiveEvaluations", "onMissingTelemetry", "runbook"}
    gauge_expectations = (
        ("public-active-sustained-warning", "warning", "public", 205, 300, 5),
        ("public-active-near-saturation-critical", "critical", "public", 244, 120, 2),
        ("management-active-sustained-warning", "warning", "management", 7, 300, 5),
        ("management-active-saturated-critical", "critical", "management", 8, 120, 2),
        ("operator-active-sustained-warning", "warning", "operator", 26, 300, 5),
        ("operator-active-near-saturation-critical", "critical", "operator", 31, 120, 2),
    )
    for identifier, severity, plane, threshold, window, evaluations in gauge_expectations:
        alert = alerts[identifier]
        require_exact_keys(alert, gauge_keys, identifier)
        expected = {
            "severity": severity, "instrument": ACTIVE, "condition": "greater-than-or-equal",
            "threshold": threshold, "requiredFilter": {"plane": plane},
            "evaluationWindowSeconds": window, "requiredConsecutiveEvaluations": evaluations,
            "onMissingTelemetry": "not-healthy", "runbook": RUNBOOK_TARGET,
        }
        for key, value in expected.items():
            require_equal(alert[key], value, f"{identifier} {key}")
        if threshold > LIMITS[plane]:
            fail(f"{identifier} threshold cannot exceed the listener limit.")
        if window < pipeline["metricExportIntervalSeconds"] * evaluations:
            fail(f"{identifier} window cannot contain its required export evaluations.")

    stale = alerts["listener-admission-telemetry-stale-critical"]
    require_exact_keys(stale, {"id", "severity", "instrument", "condition", "requiredAttributeCoverage", "maximumSampleAgeSeconds", "onMissingTelemetry", "runbook"}, "telemetry stale alert")
    expected_stale = {
        "severity": "critical", "instrument": ACTIVE, "condition": "series-absent-or-stale",
        "requiredAttributeCoverage": {"plane": PLANES}, "maximumSampleAgeSeconds": 180,
        "onMissingTelemetry": "not-healthy", "runbook": RUNBOOK_TARGET,
    }
    for key, value in expected_stale.items():
        require_equal(stale[key], value, f"telemetry stale alert {key}")


    notification = require_object(policy["notificationDelivery"], "notification delivery")
    require_exact_keys(
        notification,
        {"incidentIdentity", "timing", "stormControl", "failover", "routeSecurity", "requiredSyntheticScenarios"},
        "notification delivery",
    )
    identity = require_object(notification["incidentIdentity"], "notification incident identity")
    require_exact_keys(
        identity,
        {"groupBy", "forbiddenGroupBy", "crossAlertEngineReplicaDeduplicationRequired",
         "securityReasonAlertIdsRemainDistinct"},
        "notification incident identity",
    )
    required_group_by = [
        "policy_id", "alert_id", "deployment_environment", "cluster", "namespace", "workload",
    ]
    forbidden_group_by = [
        "pod", "instance", "replica", "container", "node", "host", "sni", "remote_ip",
        "client_ip", "tenant", "credential", "certificate_identity", "certificate_fingerprint",
        "connection_id", "exception", "message",
    ]
    require_equal(identity["groupBy"], required_group_by, "notification incident groupBy")
    require_equal(identity["forbiddenGroupBy"], forbidden_group_by, "notification incident forbiddenGroupBy")
    require_equal(
        identity["crossAlertEngineReplicaDeduplicationRequired"], True,
        "notification cross-alert-engine-replica deduplication",
    )
    require_equal(
        identity["securityReasonAlertIdsRemainDistinct"], SECURITY_ALERT_IDS,
        "notification security reason incident identities",
    )
    if set(identity["groupBy"]) & set(identity["forbiddenGroupBy"]):
        fail("notification groupBy must not contain forbidden high-cardinality or sensitive identity fields.")

    timing = require_object(notification["timing"], "notification timing")
    require_exact_keys(
        timing,
        {"initialNotificationDelaySeconds", "groupIntervalSeconds", "repeatIntervalSeconds",
         "repeatIntervalMustBeMultipleOfGroupInterval", "sendResolvedRequired",
         "resolvedNotificationDeadlineSeconds"},
        "notification timing",
    )
    expected_timing = {
        "initialNotificationDelaySeconds": 30,
        "groupIntervalSeconds": 300,
        "repeatIntervalSeconds": 14400,
        "repeatIntervalMustBeMultipleOfGroupInterval": True,
        "sendResolvedRequired": True,
        "resolvedNotificationDeadlineSeconds": 300,
    }
    for key, expected in expected_timing.items():
        require_equal(timing[key], expected, f"notification timing {key}")
    if timing["repeatIntervalSeconds"] % timing["groupIntervalSeconds"] != 0:
        fail("notification repeat interval must be an integer multiple of group interval.")

    storm = require_object(notification["stormControl"], "notification storm control")
    require_exact_keys(
        storm,
        {"sameIncidentBurstMustNotDuplicateInitialNotification",
         "firstFiringNotificationMustNotBeSuppressed", "firstResolvedNotificationMustNotBeSuppressed",
         "aggregateOperatorAdmissionMayNotInhibitReasonAlerts", "reasonAlertsMayNotInhibitEachOther"},
        "notification storm control",
    )
    for key in storm:
        require_equal(storm[key], True, f"notification storm control {key}")

    failover = require_object(notification["failover"], "notification failover")
    require_exact_keys(
        failover,
        {"independentNotificationRouteRequired", "alertEngineSelfMonitoringRequired",
         "alertEngineReplicaFailoverMustPreserveIncidentIdentity",
         "notificationRouteFailoverMustPreserveIncidentIdentity", "deliveryFailureDisposition"},
        "notification failover",
    )
    for key in (
        "independentNotificationRouteRequired", "alertEngineSelfMonitoringRequired",
        "alertEngineReplicaFailoverMustPreserveIncidentIdentity",
        "notificationRouteFailoverMustPreserveIncidentIdentity",
    ):
        require_equal(failover[key], True, f"notification failover {key}")
    require_equal(failover["deliveryFailureDisposition"], "not-healthy", "notification delivery failure disposition")

    route_security = require_object(notification["routeSecurity"], "notification route security")
    require_exact_keys(
        route_security,
        {"endpointPolicy", "credentialPolicy", "payloadPolicy", "deliveryClient", "reloadAndEvidence",
         "messageAuthenticityPolicy"},
        "notification route security",
    )
    endpoint = require_object(route_security["endpointPolicy"], "notification endpoint policy")
    require_exact_keys(endpoint, {
        "tlsRequired", "certificateValidationRequired", "insecureSkipVerifyForbidden",
        "crossOriginRedirectsForbidden", "proxyFromEnvironmentForbidden",
        "egressAllowlistRequired", "destinationPinnedBySchemeHostPort", "resolvedAddressPolicy",
    }, "notification endpoint policy")
    for key in (
        "tlsRequired", "certificateValidationRequired", "insecureSkipVerifyForbidden",
        "crossOriginRedirectsForbidden", "proxyFromEnvironmentForbidden",
        "egressAllowlistRequired", "destinationPinnedBySchemeHostPort",
    ):
        require_equal(endpoint[key], True, f"notification endpoint policy {key}")

    resolved_address = require_object(
        endpoint["resolvedAddressPolicy"], "notification resolved-address policy")
    require_exact_keys(resolved_address, {
        "trustedResolverBoundaryRequired", "resolvedAddressAllowlistRequired",
        "resolveBeforeEveryNewConnection", "allResolvedAddressesMustBeApproved",
        "mixedApprovedAndUnapprovedAnswerSetDisposition",
        "validatedAddressMustBeDialedWithoutSecondResolution",
        "connectedPeerAddressMustMatchValidatedAddress",
        "connectionReuseMayOnlyUsePreviouslyValidatedPeer", "ipv4AndIpv6ValidationRequired",
        "ipLiteralDestinationRequiresExplicitAddressAllowlist",
        "nonGlobalAddressRequiresExplicitAddressAllowlist",
        "loopbackLinkLocalAndMetadataEndpointsForbidden", "dnsRebindingProtectionRequired",
        "staleDnsAnswerFallbackForbidden", "directIpFallbackForbidden",
        "sameOriginRedirectMustRevalidateOnNewConnection",
        "tlsServerNameAndHttpHostMustUseReviewedHostname",
        "resolvedIpMayNotReplaceTlsServerNameOrHttpHost",
        "resolutionOrEgressValidationFailureDisposition",
    }, "notification resolved-address policy")
    for key in (
        "trustedResolverBoundaryRequired", "resolvedAddressAllowlistRequired",
        "resolveBeforeEveryNewConnection", "allResolvedAddressesMustBeApproved",
        "validatedAddressMustBeDialedWithoutSecondResolution",
        "connectedPeerAddressMustMatchValidatedAddress",
        "connectionReuseMayOnlyUsePreviouslyValidatedPeer", "ipv4AndIpv6ValidationRequired",
        "ipLiteralDestinationRequiresExplicitAddressAllowlist",
        "nonGlobalAddressRequiresExplicitAddressAllowlist",
        "loopbackLinkLocalAndMetadataEndpointsForbidden", "dnsRebindingProtectionRequired",
        "staleDnsAnswerFallbackForbidden", "directIpFallbackForbidden",
        "sameOriginRedirectMustRevalidateOnNewConnection",
        "tlsServerNameAndHttpHostMustUseReviewedHostname",
        "resolvedIpMayNotReplaceTlsServerNameOrHttpHost",
    ):
        require_equal(resolved_address[key], True, f"notification resolved-address policy {key}")
    require_equal(
        resolved_address["mixedApprovedAndUnapprovedAnswerSetDisposition"],
        "reject-entire-resolution", "notification mixed DNS answer disposition")
    require_equal(
        resolved_address["resolutionOrEgressValidationFailureDisposition"],
        "not-healthy", "notification resolution or egress validation failure disposition")

    authenticity = require_object(
        route_security["messageAuthenticityPolicy"], "notification message authenticity policy")
    require_exact_keys(authenticity, {
        "profile", "httpMethod", "contentType", "httpMessageSignaturesRequired",
        "contentDigestRequired", "contentDigestAlgorithm", "contentDigestVerificationPolicy",
        "signatureAlgorithm",
        "requiredSignatureTag", "requiredCoveredComponents", "keyIdRequired",
        "signingKeyExternalSecretReferenceRequired",
        "signingKeyMustDifferFromTransportCredential", "createdParameterRequired",
        "expiresParameterRequired", "maximumSignatureAgeSeconds", "maximumClockSkewSeconds",
        "nonceParameterRequired", "nonceMustBeUniquePerHttpAttempt", "deliveryIdHeader",
        "deliveryIdMustBeOpaqueAndUniquePerLogicalDelivery",
        "deliveryIdStableAcrossAmbiguousRetries", "ambiguousRetryMustUseFreshSignatureAndNonce",
        "receiverMustVerifyDigestAndSignatureBeforeParsingOrProcessing",
        "constantTimeSignatureComparisonRequired", "multipleSignatureAmbiguityForbidden",
        "receiverReplayCacheRequired", "replayCacheMinimumRetentionSeconds",
        "receiverIdempotencyStoreRequired", "idempotencyRecordMinimumRetentionSeconds",
        "sameDeliveryIdSameDigestDisposition", "sameDeliveryIdDifferentDigestDisposition",
        "unsignedOrInvalidSignatureFallbackForbidden",
        "signatureFreshnessReplayOrIdempotencyFailureDisposition",
        "signatureBaseCanonicalizationPolicy", "notificationPayloadValidationPolicy",
        "signingKeyLifecyclePolicy",
        "signingKeyCustodyPolicy", "signingKeyStrengthPolicy",
    }, "notification message authenticity policy")
    expected_authenticity_values = {
        "profile": "rfc9421-hmac-sha256/v1",
        "httpMethod": "POST",
        "contentType": "application/json",
        "contentDigestAlgorithm": "sha-256",
        "signatureAlgorithm": "hmac-sha256",
        "requiredSignatureTag": "coding-agent-notification/v1",
        "requiredCoveredComponents": [
            "@method", "@authority", "@path", "@query", "content-type",
            "content-digest", "x-coding-agent-delivery-id",
        ],
        "maximumSignatureAgeSeconds": 300,
        "maximumClockSkewSeconds": 30,
        "deliveryIdHeader": "X-Coding-Agent-Delivery-Id",
        "replayCacheMinimumRetentionSeconds": 360,
        "idempotencyRecordMinimumRetentionSeconds": 86400,
        "sameDeliveryIdSameDigestDisposition": "acknowledge-without-reprocessing",
        "sameDeliveryIdDifferentDigestDisposition": "reject",
        "signatureFreshnessReplayOrIdempotencyFailureDisposition": "not-healthy",
    }
    for key, expected in expected_authenticity_values.items():
        require_equal(authenticity[key], expected, f"notification message authenticity {key}")
    for key in (
        "httpMessageSignaturesRequired", "contentDigestRequired", "keyIdRequired",
        "signingKeyExternalSecretReferenceRequired",
        "signingKeyMustDifferFromTransportCredential", "createdParameterRequired",
        "expiresParameterRequired", "nonceParameterRequired", "nonceMustBeUniquePerHttpAttempt",
        "deliveryIdMustBeOpaqueAndUniquePerLogicalDelivery",
        "deliveryIdStableAcrossAmbiguousRetries", "ambiguousRetryMustUseFreshSignatureAndNonce",
        "receiverMustVerifyDigestAndSignatureBeforeParsingOrProcessing",
        "constantTimeSignatureComparisonRequired", "multipleSignatureAmbiguityForbidden",
        "receiverReplayCacheRequired", "receiverIdempotencyStoreRequired",
        "unsignedOrInvalidSignatureFallbackForbidden",
    ):
        require_equal(authenticity[key], True, f"notification message authenticity {key}")
    minimum_replay_retention = (
        authenticity["maximumSignatureAgeSeconds"] + 2 * authenticity["maximumClockSkewSeconds"])
    if authenticity["replayCacheMinimumRetentionSeconds"] < minimum_replay_retention:
        fail("notification replay cache retention must cover signature age and both clock-skew margins.")
    if authenticity["idempotencyRecordMinimumRetentionSeconds"] < timing["repeatIntervalSeconds"]:
        fail("notification idempotency retention must cover the configured repeat interval.")


    digest_verification = require_object(
        authenticity["contentDigestVerificationPolicy"],
        "notification content-digest verification policy")
    expected_digest_verification_values = {
        "profile": "rfc9530-rfc9651-sha256-strict-content-digest/v1",
        "structuredFieldType": "dictionary",
        "requiredAlgorithm": "sha-256",
        "exactlyOneDigestMemberRequired": True,
        "digestMemberValueType": "byte-sequence",
        "decodedDigestBytes": 32,
        "singleContentDigestFieldInstanceRequired": True,
        "rawDuplicateDictionaryKeysOrParametersForbidden": True,
        "structuredFieldParsingMustConsumeEntireFieldValue": True,
        "unknownDigestAlgorithmsForbidden": True,
        "digestMemberParametersForbidden": True,
        "canonicalByteSequenceSerializationRequired": True,
        "headerFieldOnlyRequired": True,
        "trailerContentDigestForbidden": True,
        "contentEncodingForbidden": True,
        "digestScope":
            "received-representation-data-after-transfer-coding-removal-before-any-content-decoding",
        "receiverMustHashExactReceivedContentBytes": True,
        "verifyBeforeJsonParsingOrProcessingRequired": True,
        "digestAndSignatureMustBothSucceedBeforeAcknowledgementOrProcessing": True,
        "boundedStreamingOrBufferingRequired": True,
        "maximumNotificationBodyBytes": 65536,
        "contentLengthIfPresentMustNotExceedMaximumBeforeBodyRead": True,
        "chunkedOrUnknownLengthStillSubjectToExactStreamingLimit": True,
        "oversizeBodyMustBeRejectedBeforeUnboundedAllocation": True,
        "malformedMismatchedUnsupportedOversizedOrUnverifiableDisposition":
            "reject-and-not-healthy",
    }
    require_exact_keys(
        digest_verification, set(expected_digest_verification_values),
        "notification content-digest verification policy")
    for key, expected in expected_digest_verification_values.items():
        require_equal(
            digest_verification[key], expected,
            f"notification content-digest verification {key}")
    if digest_verification["requiredAlgorithm"] != authenticity["contentDigestAlgorithm"]:
        fail("notification content-digest algorithm must match the authenticity profile.")
    if digest_verification["decodedDigestBytes"] != 32:
        fail("notification content-digest SHA-256 value must decode to exactly 32 bytes.")
    if digest_verification["maximumNotificationBodyBytes"] <= 0:
        fail("notification content-digest body limit must be positive.")
    if not authenticity["receiverMustVerifyDigestAndSignatureBeforeParsingOrProcessing"]:
        fail("notification content-digest verification must remain before parsing or processing.")



    json_validation = require_object(
        authenticity["notificationPayloadValidationPolicy"],
        "notification payload validation policy")
    expected_json_validation_values = {
        "profile": "rfc8259-rfc9110-strict-json-payload/v1",
        "acceptedMediaType": "application/json",
        "singleContentTypeFieldInstanceRequired": True,
        "contentTypeParametersForbidden": True,
        "mimeSniffingForbidden": True,
        "signedContentTypeMustMatchAcceptedMediaType": True,
        "utf8OnlyRequired": True,
        "byteOrderMarkForbidden": True,
        "invalidUtf8Forbidden": True,
        "singleCompleteJsonValueRequired": True,
        "onlyRfc8259WhitespaceAllowedAfterJsonValue": True,
        "commentsForbidden": True,
        "trailingCommasForbidden": True,
        "duplicateObjectMemberNamesForbiddenAtEveryDepth": True,
        "duplicateNamesMustBeRejectedBeforeObjectMaterialization": True,
        "unescapedControlCharactersForbidden": True,
        "unpairedUnicodeSurrogatesForbidden": True,
        "nonFiniteOrNonRfc8259NumbersForbidden": True,
        "topLevelObjectRequired": True,
        "nestedObjectsForbiddenByEnvelopeSchema": True,
        "arraysForbiddenByEnvelopeSchema": True,
        "typeCoercionForbidden": True,
        "maximumJsonNestingDepth": 2,
        "maximumJsonTokens": 24,
        "maximumMembersPerObject": 11,
        "maximumAggregateStringUtf8Bytes": 4096,
        "maximumSingleStringUtf8Bytes": 2048,
        "maximumNotificationBodyBytes": 65536,
        "digestAndSignatureVerificationBeforeUtf8DecodeOrJsonParsingRequired": True,
        "schemaAndResourceValidationBeforeAcknowledgementOrProcessingRequired": True,
        "schemaValidationBeforeReplayOrIdempotencyStateMutationRequired": True,
        "malformedAmbiguousDuplicateSchemaInvalidOrResourceLimitDisposition":
            "reject-and-not-healthy",
    }
    require_exact_keys(
        json_validation, set(expected_json_validation_values),
        "notification payload validation policy")
    for key, expected in expected_json_validation_values.items():
        require_equal(
            json_validation[key], expected,
            f"notification payload validation {key}")
    if json_validation["acceptedMediaType"] != authenticity["contentType"]:
        fail("notification payload media type must match the signed authenticity content type.")
    if json_validation["maximumNotificationBodyBytes"] != digest_verification["maximumNotificationBodyBytes"]:
        fail("notification JSON and Content-Digest body limits must match exactly.")
    for key in (
        "maximumJsonNestingDepth", "maximumJsonTokens", "maximumMembersPerObject",
        "maximumAggregateStringUtf8Bytes", "maximumSingleStringUtf8Bytes",
        "maximumNotificationBodyBytes",
    ):
        if json_validation[key] <= 0:
            fail(f"notification payload validation {key} must be positive.")
    if json_validation["maximumSingleStringUtf8Bytes"] > json_validation["maximumAggregateStringUtf8Bytes"]:
        fail("notification JSON single-string limit must not exceed the aggregate string limit.")
    if json_validation["maximumAggregateStringUtf8Bytes"] > json_validation["maximumNotificationBodyBytes"]:
        fail("notification JSON aggregate string limit must not exceed the body limit.")

    canonicalization = require_object(
        authenticity["signatureBaseCanonicalizationPolicy"],
        "notification signature-base canonicalization policy")
    expected_canonicalization_values = {
        "profile": "rfc9421-rfc9651-strict-signature-base/v1",
        "signatureLabel": "coding-agent-notification",
        "signatureInputStructuredFieldType": "dictionary",
        "signatureStructuredFieldType": "dictionary",
        "signatureInputMemberValueType": "inner-list",
        "signatureMemberValueType": "byte-sequence",
        "singleSignatureInputMemberRequired": True,
        "singleSignatureMemberRequired": True,
        "signatureAndInputLabelsMustMatchExactly": True,
        "rawDuplicateDictionaryKeysOrParametersForbidden": True,
        "structuredFieldParsingMustConsumeEntireFieldValue": True,
        "unknownSignatureParametersForbidden": True,
        "requiredCoveredComponentsInOrder": [
            "@method", "@authority", "@path", "@query", "content-type",
            "content-digest", "x-coding-agent-delivery-id",
        ],
        "duplicateCoveredComponentIdentifiersForbidden": True,
        "coveredComponentIdentifiersMustMatchExactly": True,
        "coveredFieldNamesMustBeLowercase": True,
        "coveredComponentIdentifierParametersForbidden": True,
        "requiredSingleInstanceCoveredFields": [
            "content-type", "content-digest", "x-coding-agent-delivery-id",
        ],
        "requiredSignatureParametersInOrder": [
            "created", "expires", "nonce", "keyid", "alg", "tag",
        ],
        "createdAndExpiresMustBeIntegers": True,
        "nonceKeyIdAlgorithmAndTagMustBeStrings": True,
        "algorithmParameter": "hmac-sha256",
        "tagParameter": "coding-agent-notification/v1",
        "signatureParamsMustBeFinalBaseLine": True,
        "signatureBaseEncoding": "ascii",
        "signatureBaseLineSeparator": "lf",
        "signatureBaseMustHaveNoTrailingLineSeparator": True,
        "receiverMustDeriveComponentsFromReceivedTargetMessage": True,
        "forwardedOrReconstructedTargetFallbackForbidden": True,
        "signAfterFinalRoutingAndHeaderMaterializationRequired": True,
        "postSigningCoveredComponentMutationForbidden": True,
        "authorityPathAndQuerySerializationMustRemainByteStable": True,
        "rewritingIntermediaryMustVerifyThenResignWithDistinctKeyRequired": True,
        "malformedAmbiguousDuplicateUnknownOrUnresolvedInputDisposition":
            "reject-and-not-healthy",
    }
    require_exact_keys(
        canonicalization, set(expected_canonicalization_values),
        "notification signature-base canonicalization policy")
    for key, expected in expected_canonicalization_values.items():
        require_equal(
            canonicalization[key], expected,
            f"notification signature-base canonicalization {key}")
    if canonicalization["requiredCoveredComponentsInOrder"] != authenticity["requiredCoveredComponents"]:
        fail("notification signature-base covered-component order must match the authenticity profile.")
    if canonicalization["algorithmParameter"] != authenticity["signatureAlgorithm"]:
        fail("notification signature-base algorithm parameter must match the fixed signature algorithm.")
    if canonicalization["tagParameter"] != authenticity["requiredSignatureTag"]:
        fail("notification signature-base tag parameter must match the fixed signature tag.")
    field_components = [
        component for component in canonicalization["requiredCoveredComponentsInOrder"]
        if not component.startswith("@")
    ]
    if canonicalization["requiredSingleInstanceCoveredFields"] != field_components:
        fail("notification signature-base single-instance fields must exactly match covered field components.")

    lifecycle = require_object(
        authenticity["signingKeyLifecyclePolicy"], "notification signing key lifecycle policy")
    expected_lifecycle_values = {
        "versionedKeyIdRequired": True,
        "keyIdMustBindExactSecretVersion": True,
        "keyAndAlgorithmAllowlistMustBeStatic": True,
        "keyIdMayNotSelectAlgorithm": True,
        "remoteKeyDiscoveryFromRequestForbidden": True,
        "singleActiveSigningKeyRequired": True,
        "newSignaturesMustUseActiveKey": True,
        "maximumAcceptedVerificationKeys": 2,
        "twoPhaseRotationRequired": True,
        "rotationOverlapSeconds": 360,
        "oldKeySigningForbiddenAfterActivation": True,
        "oldKeyVerificationForbiddenAfterOverlap": True,
        "forcedRevocationBypassesOverlap": True,
        "revokedKeyMustBeRejectedImmediately": True,
        "secretVersionRollbackForbidden": True,
        "offlineKeySetValidationRequired": True,
        "failedNonRevocationReloadMustRetainLastKnownGood": True,
        "failedRevocationReloadMustStopSigningAndBecomeNotHealthy": True,
        "keyValuesForbiddenInLogsMetricsAndEvidence": True,
        "unknownKeyIdDisposition": "reject",
        "retiredOrRevokedKeyDisposition": "reject",
        "keyStoreReloadOrRevocationStateUncertainDisposition": "not-healthy",
    }
    require_exact_keys(
        lifecycle, set(expected_lifecycle_values), "notification signing key lifecycle policy")
    for key, expected in expected_lifecycle_values.items():
        require_equal(lifecycle[key], expected, f"notification signing key lifecycle {key}")
    if lifecycle["rotationOverlapSeconds"] < minimum_replay_retention:
        fail("notification signing key overlap must cover signature age and both clock-skew margins.")
    if lifecycle["rotationOverlapSeconds"] > authenticity["replayCacheMinimumRetentionSeconds"]:
        fail("notification signing key overlap must not exceed replay cache retention.")

    custody = require_object(
        authenticity["signingKeyCustodyPolicy"], "notification signing key custody policy")
    expected_custody_values = {
        "externalSecretStoreRequired": True,
        "plaintextEnvironmentVariableForbidden": True,
        "commandLineArgumentForbidden": True,
        "configMapRepositoryOrImageStorageForbidden": True,
        "persistentLocalCacheForbidden": True,
        "exactSecretVersionReadRequired": True,
        "unversionedOrLatestAliasFallbackForbidden": True,
        "workloadBoundIdentityRequired": True,
        "staticSignerIdentityBindingRequired": True,
        "leastPrivilegeSecretGetOnlyRequired": True,
        "secretListWatchOrEnumeratePermissionForbidden": True,
        "unrelatedSecretAccessForbidden": True,
        "signerReceiverAndTransportCredentialIdentitySeparationRequired": True,
        "signerOnlyKeyMaterialAccessRequired": True,
        "keyMaterialMayExistOnlyInSignerProcessMemory": True,
        "boundedInMemoryLeaseRequired": True,
        "maximumInMemoryLeaseSeconds": 300,
        "lastKnownGoodUseRequiresUnexpiredLeaseAndKnownNonRevokedState": True,
        "useAfterLeaseExpiryForbidden": True,
        "discardOnRotationRevocationOrShutdownRequired": True,
        "coreCrashAndDiagnosticDumpExposureForbidden": True,
        "plaintextSwapOrPagefileExposureForbidden": True,
        "backupExportOrReplicationOutsideApprovedSecretStoreForbidden": True,
        "keyValuesAndDerivedAuthenticationMaterialForbiddenInDiagnostics": True,
        "auditMetadataAllowlist": [
            "key_id", "secret_version", "operation", "result", "reason_code",
        ],
        "auditMetadataMustExcludeSecretValueCiphertextAndDerivedAuthenticator": True,
        "secretStoreReadFailureDisposition":
            "retain-bounded-last-known-good-and-not-healthy",
        "signerIdentityOrAuthorizationUncertainDisposition":
            "stop-signing-and-not-healthy",
    }
    require_exact_keys(
        custody, set(expected_custody_values), "notification signing key custody policy")
    for key, expected in expected_custody_values.items():
        require_equal(custody[key], expected, f"notification signing key custody {key}")
    if custody["maximumInMemoryLeaseSeconds"] <= 0:
        fail("notification signing key memory lease must be positive.")
    if custody["maximumInMemoryLeaseSeconds"] > authenticity["maximumSignatureAgeSeconds"]:
        fail("notification signing key memory lease must not exceed signature age.")
    if not lifecycle["keyIdMustBindExactSecretVersion"]:
        fail("notification signing key custody requires exact lifecycle version binding.")
    if not lifecycle["failedNonRevocationReloadMustRetainLastKnownGood"]:
        fail("notification signing key custody requires bounded last-known-good reload behavior.")
    if not lifecycle["failedRevocationReloadMustStopSigningAndBecomeNotHealthy"]:
        fail("notification signing key custody requires revocation uncertainty to stop signing.")

    strength = require_object(
        authenticity["signingKeyStrengthPolicy"], "notification signing key strength policy")
    expected_strength_values = {
        "profile": "hmac-sha256-256-bit-random/v1",
        "approvedGenerationBoundary": "approved-secret-store-or-cryptographic-module",
        "cryptographicallySecureRandomGenerationRequired": True,
        "minimumEntropyBits": 256,
        "decodedKeyBytes": 32,
        "storageEncoding": "base64-rfc4648-canonical",
        "canonicalPaddingRequired": True,
        "whitespaceOrAlternateAlphabetForbidden": True,
        "humanChosenPasswordPassphraseOrDictionaryMaterialForbidden": True,
        "callerSuppliedArbitraryTextForbidden": True,
        "derivationFromPublicLowEntropyOrPriorKeyMaterialForbidden": True,
        "independentGenerationPerSecretVersionRequired": True,
        "reuseAcrossSecretVersionsEnvironmentsTenantsPurposesOrTransportCredentialsForbidden": True,
        "keyHashFingerprintOrCheckValueExposureForbidden": True,
        "generationProvenanceEvidenceRequired": True,
        "generationEvidenceAllowlist": [
            "key_id", "secret_version", "algorithm", "decoded_key_bits",
            "generator_class", "generation_result", "reason_code",
        ],
        "generationEvidenceMustExcludeKeyValueCiphertextHashFingerprintAndCheckValue": True,
        "invalidWeakReusedOrUnverifiableKeyDisposition": "reject-and-not-healthy",
    }
    require_exact_keys(
        strength, set(expected_strength_values), "notification signing key strength policy")
    for key, expected in expected_strength_values.items():
        require_equal(strength[key], expected, f"notification signing key strength {key}")
    if strength["minimumEntropyBits"] <= 0 or strength["decodedKeyBytes"] <= 0:
        fail("notification signing key entropy and decoded length must be positive.")
    if strength["minimumEntropyBits"] != strength["decodedKeyBytes"] * 8:
        fail("notification signing key entropy bits must exactly match decoded key bytes.")
    if strength["minimumEntropyBits"] < 256:
        fail("notification signing key entropy must be at least 256 bits for HMAC-SHA256.")
    if authenticity["signatureAlgorithm"] != "hmac-sha256":
        fail("notification signing key strength profile requires HMAC-SHA256.")
    if not custody["externalSecretStoreRequired"]:
        fail("notification signing key generation requires the approved external secret boundary.")
    if not lifecycle["keyIdMustBindExactSecretVersion"]:
        fail("notification signing key independent generation requires exact secret-version binding.")

    credentials = require_object(route_security["credentialPolicy"], "notification credential policy")
    require_exact_keys(credentials, {
        "inlineSecretsForbidden", "secretFileOrExternalSecretReferenceRequiredWhenAuthenticationEnabled",
        "leastPrivilegeRequired", "rotationAndRevocationRunbookRequired",
        "secretValuesForbiddenInRenderedEvidence",
    }, "notification credential policy")
    for key in credentials:
        require_equal(credentials[key], True, f"notification credential policy {key}")

    payload = require_object(route_security["payloadPolicy"], "notification payload policy")
    require_exact_keys(payload, {
        "schemaProfile", "producerBoundary", "directNativeAlertmanagerWebhookForbidden",
        "alertmanagerInputMustBeValidatedAndNormalizedBeforeDigestAndSignature",
        "requiredFields", "allowedFields", "unknownFieldsForbidden", "fieldTypes",
        "nullableFields", "nonNullFields", "allowedSeverityValues", "allowedStatusValues",
        "rfc3339Fields", "rfc3339TimestampOffsetRequired", "emptyStringForbidden",
        "maximumFieldUtf8Bytes", "runbookUrlHttpsRequired", "forbiddenSensitiveFields",
        "freeFormAnnotationsForbidden", "receiverAcknowledgementMustNotEchoRequestBody",
    }, "notification payload policy")
    allowed_payload_fields = [
        "policy_id", "alert_id", "deployment_environment", "cluster", "namespace", "workload",
        "severity", "status", "starts_at", "ends_at", "runbook_url",
    ]
    forbidden_payload_fields = [
        "pod", "instance", "replica", "container", "node", "host", "sni", "remote_ip",
        "client_ip", "tenant", "credential", "authorization", "cookie", "set_cookie",
        "webhook_url", "certificate_identity", "certificate_fingerprint", "connection_id",
        "exception", "message",
    ]
    expected_field_types = {
        "policy_id": "string", "alert_id": "string", "deployment_environment": "string",
        "cluster": "string", "namespace": "string", "workload": "string",
        "severity": "string", "status": "string", "starts_at": "string",
        "ends_at": "string-or-null", "runbook_url": "string",
    }
    expected_non_null_fields = [
        "policy_id", "alert_id", "deployment_environment", "cluster", "namespace", "workload",
        "severity", "status", "starts_at", "runbook_url",
    ]
    expected_field_limits = {
        "policy_id": 128, "alert_id": 128, "deployment_environment": 64,
        "cluster": 253, "namespace": 253, "workload": 253, "severity": 16,
        "status": 16, "starts_at": 64, "ends_at": 64, "runbook_url": 2048,
    }
    expected_payload_values = {
        "schemaProfile": "coding-agent-notification-envelope-json/v1",
        "producerBoundary": "reviewed-notification-adapter-or-egress-gateway-output",
        "directNativeAlertmanagerWebhookForbidden": True,
        "alertmanagerInputMustBeValidatedAndNormalizedBeforeDigestAndSignature": True,
        "requiredFields": allowed_payload_fields,
        "allowedFields": allowed_payload_fields,
        "unknownFieldsForbidden": True,
        "fieldTypes": expected_field_types,
        "nullableFields": ["ends_at"],
        "nonNullFields": expected_non_null_fields,
        "allowedSeverityValues": ["warning", "critical"],
        "allowedStatusValues": ["firing", "resolved"],
        "rfc3339Fields": ["starts_at", "ends_at"],
        "rfc3339TimestampOffsetRequired": True,
        "emptyStringForbidden": True,
        "maximumFieldUtf8Bytes": expected_field_limits,
        "runbookUrlHttpsRequired": True,
        "forbiddenSensitiveFields": forbidden_payload_fields,
        "freeFormAnnotationsForbidden": True,
        "receiverAcknowledgementMustNotEchoRequestBody": True,
    }
    for key, expected in expected_payload_values.items():
        context = {
            "allowedFields": "notification payload allowed fields",
            "forbiddenSensitiveFields": "notification payload forbidden fields",
        }.get(key, f"notification payload policy {key}")
        require_equal(payload[key], expected, context)
    if not set(required_group_by).issubset(payload["allowedFields"]):
        fail("notification payload must retain every stable incident identity field.")
    if payload["requiredFields"] != payload["allowedFields"]:
        fail("notification payload required and allowed fields must match exactly.")
    if set(payload["nullableFields"]) | set(payload["nonNullFields"]) != set(payload["requiredFields"]):
        fail("notification payload nullability must cover every required field exactly.")
    if set(payload["nullableFields"]) & set(payload["nonNullFields"]):
        fail("notification payload nullable and non-null fields must not overlap.")
    if set(payload["fieldTypes"]) != set(payload["requiredFields"]):
        fail("notification payload field types must cover the exact envelope.")
    if set(payload["maximumFieldUtf8Bytes"]) != set(payload["requiredFields"]):
        fail("notification payload string limits must cover the exact envelope.")
    if any(value <= 0 for value in payload["maximumFieldUtf8Bytes"].values()):
        fail("notification payload field string limits must be positive.")
    if max(payload["maximumFieldUtf8Bytes"].values()) != json_validation["maximumSingleStringUtf8Bytes"]:
        fail("notification envelope and JSON single-string limits must match.")
    if sum(payload["maximumFieldUtf8Bytes"].values()) > json_validation["maximumAggregateStringUtf8Bytes"]:
        fail("notification envelope field limits must fit the aggregate JSON string limit.")
    if len(payload["requiredFields"]) != json_validation["maximumMembersPerObject"]:
        fail("notification envelope member count must match the JSON object limit.")
    expected_json_tokens = 2 + 2 * len(payload["requiredFields"])
    if expected_json_tokens != json_validation["maximumJsonTokens"]:
        fail("notification envelope token count must match the strict JSON token limit.")
    if set(payload["allowedFields"]) & set(payload["forbiddenSensitiveFields"]):
        fail("notification payload allowed fields must not contain forbidden sensitive fields.")

    delivery_client = require_object(route_security["deliveryClient"], "notification delivery client")
    require_exact_keys(delivery_client, {
        "requestTimeoutSeconds", "zeroOrUnboundedTimeoutForbidden", "boundedRetryRequired",
        "retryMustPreserveIncidentIdentity",
        "receiverMustTolerateDuplicateDeliveryAfterAmbiguousFailure",
    }, "notification delivery client")
    require_equal(delivery_client["requestTimeoutSeconds"], 10, "notification request timeout")
    for key in (
        "zeroOrUnboundedTimeoutForbidden", "boundedRetryRequired",
        "retryMustPreserveIncidentIdentity",
        "receiverMustTolerateDuplicateDeliveryAfterAmbiguousFailure",
    ):
        require_equal(delivery_client[key], True, f"notification delivery client {key}")

    reload_policy = require_object(route_security["reloadAndEvidence"], "notification reload and evidence")
    require_exact_keys(reload_policy, {
        "offlineConfigValidationRequired", "failedReloadMustRetainLastKnownGoodConfig",
        "renderedRouteDigestRequired", "secretVersionIdentifierWithoutSecretValueRequired",
    }, "notification reload and evidence")
    for key in reload_policy:
        require_equal(reload_policy[key], True, f"notification reload and evidence {key}")

    require_equal(notification["requiredSyntheticScenarios"], [
        "same-security-reason-burst-deduplicates-without-dropping-first-firing",
        "three-security-reasons-create-three-distinct-incidents",
        "alert-engine-replica-failover-does-not-duplicate-incident",
        "notification-route-failover-preserves-incident-and-retries",
        "resolved-transition-sends-first-resolved-notification",
        "repeat-notifications-remain-bounded-by-repeat-interval",
        "mixed-approved-and-unapproved-dns-answer-set-is-rejected",
        "dns-rebinding-address-change-is-rejected-before-connect",
        "ipv4-ipv6-non-global-and-metadata-targets-are-rejected",
        "validated-address-dial-and-connected-peer-mismatch-is-rejected",
        "stale-dns-and-direct-ip-fallback-remain-forbidden",
        "same-origin-redirect-new-connection-revalidates-address",
        "resolver-or-egress-validation-unavailable-is-not-healthy",
        "signed-body-and-covered-components-are-verified-before-processing",
        "tampered-body-or-covered-component-is-rejected",
        "expired-future-or-missing-signature-parameters-are-rejected",
        "repeated-signature-nonce-is-rejected",
        "ambiguous-retry-preserves-delivery-id-and-uses-fresh-signature-nonce",
        "duplicate-delivery-id-same-digest-is-acknowledged-without-reprocessing",
        "duplicate-delivery-id-different-digest-is-rejected",
        "wrong-key-algorithm-tag-or-multiple-signature-ambiguity-is-rejected",
        "verifier-clock-replay-cache-or-idempotency-store-unavailable-is-not-healthy",
        "signing-key-two-phase-rotation-preserves-valid-in-flight-delivery",
        "new-signatures-use-only-active-key-after-activation",
        "retired-key-is-rejected-after-bounded-overlap",
        "emergency-revocation-rejects-key-without-overlap",
        "unknown-key-id-does-not-trigger-remote-key-discovery",
        "secret-version-rollback-is-rejected",
        "invalid-non-revocation-keyset-reload-retains-last-known-good",
        "key-store-or-revocation-state-uncertainty-is-not-healthy",
        "signing-key-exact-version-get-with-workload-bound-get-only-identity",
        "signing-key-unversioned-list-or-cross-purpose-access-is-denied",
        "signing-key-memory-lease-expiry-rotation-revocation-and-shutdown-discard",
        "signing-key-diagnostic-dump-swap-and-persistent-cache-exposure-is-blocked",
        "signing-key-store-outage-retains-only-bounded-known-non-revoked-last-known-good",
        "signing-key-identity-or-authorization-uncertainty-stops-signing",
        "signing-key-approved-csprng-generates-independent-256-bit-key-per-secret-version",
        "signing-key-short-empty-human-chosen-or-low-entropy-material-is-rejected",
        "signing-key-non-canonical-base64-padding-alphabet-whitespace-or-length-is-rejected",
        "signing-key-reuse-across-version-environment-tenant-purpose-or-transport-credential-is-rejected",
        "signing-key-generation-evidence-excludes-value-ciphertext-hash-fingerprint-and-check-value",
        "signing-key-strength-generation-or-provenance-uncertainty-is-not-healthy",
        "raw-duplicate-signature-label-or-parameter-is-rejected-before-structured-field-normalization",
        "signature-and-signature-input-label-member-type-order-or-value-drift-is-rejected",
        "covered-component-order-duplication-case-parameter-instance-or-resolution-drift-is-rejected",
        "signature-params-final-line-order-type-algorithm-or-tag-drift-is-rejected",
        "post-signing-authority-path-query-header-or-body-rewrite-is-rejected-or-distinctly-resigned",
        "signature-base-parser-or-component-resolution-uncertainty-is-not-healthy",
        "content-digest-raw-duplicate-algorithm-or-parameter-is-rejected-before-structured-field-normalization",
        "content-digest-noncanonical-wrong-length-unknown-or-multiple-member-is-rejected",
        "content-digest-trailer-content-coding-and-body-size-ambiguity-is-rejected",
        "content-digest-exact-received-body-is-bounded-and-verified-before-json-processing",
        "notification-content-type-duplicate-parameterized-or-signed-value-mismatch-is-rejected",
        "notification-invalid-utf8-bom-duplicate-name-or-trailing-json-data-is-rejected",
        "notification-json-comment-trailing-comma-surrogate-number-or-type-coercion-is-rejected",
        "notification-json-depth-token-member-string-or-body-resource-limit-is-rejected",
        "direct-alertmanager-webhook-or-envelope-schema-drift-is-rejected-before-state-mutation",
    ], "notification synthetic scenarios")

    evidence = require_object(policy["adapterEvidence"], "adapter evidence")
    require_exact_keys(evidence, {"backendSpecificAdapterRequired", "repositoryBaseContainsBackendSpecificRules", "independentNotificationRouteRequired", "alertEngineSelfMonitoringRequired", "requiredSyntheticFaults", "requiredFields", "liveFaultEvidenceRequired"}, "adapter evidence")
    for key, expected in (
        ("backendSpecificAdapterRequired", True),
        ("repositoryBaseContainsBackendSpecificRules", False),
        ("independentNotificationRouteRequired", True),
        ("alertEngineSelfMonitoringRequired", True),
        ("liveFaultEvidenceRequired", True),
    ):
        require_equal(evidence[key], expected, f"adapter evidence {key}")
    require_equal(evidence["requiredSyntheticFaults"], [
        "public-listener-sustained-saturation",
        "management-listener-single-rejection",
        "operator-listener-single-rejection",
        "operator-security-connection-limit-rejection",
        "operator-security-server-name-rejection",
        "operator-security-client-certificate-rejection",
        "listener-active-series-silence",
        "alert-engine-or-notification-route-failure",
        "same-security-reason-notification-burst",
        "concurrent-security-reason-notifications",
        "alert-engine-replica-failover",
        "notification-route-failover",
        "security-rejection-resolved-notification",
        "bounded-security-rejection-repeat-notification",
        "notification-receiver-certificate-validation-failure",
        "notification-receiver-timeout-and-ambiguous-retry",
        "notification-route-secret-rotation",
        "notification-config-invalid-reload-retains-last-known-good",
        "notification-receiver-mixed-dns-answer-set",
        "notification-receiver-dns-rebinding-address-change",
        "notification-receiver-ipv6-and-metadata-address",
        "notification-receiver-validated-address-peer-mismatch",
        "notification-receiver-stale-dns-and-direct-ip-fallback",
        "notification-receiver-same-origin-redirect-address-revalidation",
        "notification-receiver-resolver-or-egress-validation-unavailable",
        "notification-receiver-body-or-covered-component-tampering",
        "notification-receiver-expired-future-or-missing-signature-parameters",
        "notification-receiver-replayed-signature-nonce",
        "notification-receiver-ambiguous-retry-with-stable-delivery-id",
        "notification-receiver-duplicate-delivery-id-same-digest",
        "notification-receiver-duplicate-delivery-id-different-digest",
        "notification-receiver-wrong-key-algorithm-tag-or-multiple-signature",
        "notification-receiver-verifier-clock-replay-cache-or-idempotency-store-unavailable",
        "notification-signing-key-two-phase-rotation",
        "notification-signing-key-retired-after-overlap",
        "notification-signing-key-emergency-revocation",
        "notification-signing-key-unknown-key-id",
        "notification-signing-key-secret-version-rollback",
        "notification-signing-key-invalid-non-revocation-reload",
        "notification-signing-key-store-or-revocation-state-unavailable",
        "notification-signing-key-unversioned-or-latest-alias-request",
        "notification-signing-key-list-enumerate-or-unrelated-secret-access",
        "notification-signing-key-memory-lease-expiry",
        "notification-signing-key-core-crash-diagnostic-dump-or-swap-exposure",
        "notification-signing-key-persistent-cache-backup-or-export",
        "notification-signing-key-workload-identity-or-authorization-uncertain",
        "notification-signing-key-short-empty-human-chosen-or-low-entropy",
        "notification-signing-key-non-canonical-encoding-or-decoded-length-mismatch",
        "notification-signing-key-prior-key-derived-or-reused-secret-version",
        "notification-signing-key-cross-environment-tenant-purpose-or-transport-credential-reuse",
        "notification-signing-key-generation-evidence-key-hash-fingerprint-or-check-value-exposure",
        "notification-signing-key-generation-strength-or-provenance-unverifiable",
        "notification-signature-input-raw-duplicate-dictionary-key-or-parameter",
        "notification-signature-label-member-type-order-or-signature-params-drift",
        "notification-covered-component-duplicate-case-parameter-instance-or-unresolved-identifier",
        "notification-post-signing-authority-path-query-or-header-rewrite-without-distinct-resign",
        "notification-signature-base-parser-or-component-resolution-unavailable",
        "notification-content-digest-raw-duplicate-or-trailing-structured-field-data",
        "notification-content-digest-unknown-multiple-parameterized-noncanonical-or-wrong-length-member",
        "notification-content-digest-trailer-or-content-encoding-ambiguity",
        "notification-content-digest-oversize-known-or-chunked-body-before-unbounded-allocation",
        "notification-content-type-duplicate-parameterized-sniffed-or-signed-value-mismatch",
        "notification-json-invalid-utf8-bom-duplicate-name-or-trailing-data",
        "notification-json-comment-trailing-comma-surrogate-number-or-type-coercion",
        "notification-json-depth-token-member-string-or-aggregate-resource-limit",
        "notification-direct-alertmanager-webhook-or-envelope-schema-drift-before-state-mutation",
    ], "adapter synthetic faults")
    require_equal(evidence["requiredFields"], [
        "backend_and_adapter_version",
        "exact_otlp_instrument_to_query_mapping",
        "cumulative_counter_increase_or_rate_queries",
        "fixed_plane_and_outcome_label_mapping",
        "fixed_operator_security_reason_label_mapping",
        "alert_windows_thresholds_and_missing_data_behavior",
        "notification_route_and_alert_engine_self_monitoring",
        "operator_security_reason_alert_notification_timelines",
        "exact_notification_grouping_and_cross_replica_deduplication",
        "notification_timing_repeat_and_resolved_delivery",
        "notification_storm_control_and_inhibition_proof",
        "synthetic_fault_timeline_and_notification_evidence",
        "owner_approver_and_review_timestamp",
        "notification_receiver_endpoint_allowlist_and_tls_validation",
        "notification_secret_reference_version_and_redaction_proof",
        "notification_payload_allowlist_and_sensitive_field_absence",
        "notification_timeout_retry_and_duplicate_tolerance",
        "offline_notification_config_validation_and_last_known_good_reload",
        "notification_trusted_resolver_identity_and_configuration_digest",
        "notification_per_connection_all_answer_address_allowlist_proof",
        "notification_validated_address_dial_and_connected_peer_match_proof",
        "notification_ipv4_ipv6_non_global_and_metadata_rejection_proof",
        "notification_dns_rebinding_stale_answer_direct_ip_and_redirect_revalidation_proof",
        "notification_tls_server_name_http_host_and_certificate_hostname_binding_proof",
        "notification_resolution_and_egress_failure_not_healthy_proof",
        "notification_rfc9421_profile_key_id_algorithm_and_tag_proof",
        "notification_content_digest_and_covered_component_verification_proof",
        "notification_signature_created_expires_clock_skew_and_nonce_replay_proof",
        "notification_delivery_id_retry_and_fresh_signature_nonce_proof",
        "notification_same_delivery_id_same_digest_idempotent_ack_proof",
        "notification_same_delivery_id_different_digest_rejection_proof",
        "notification_signature_constant_time_and_multiple_signature_ambiguity_proof",
        "notification_verifier_dependency_failure_not_healthy_proof",
        "notification_signing_key_ids_and_exact_secret_versions_without_values",
        "notification_signing_key_rotation_timeline_and_overlap",
        "notification_signing_key_active_only_signing_proof",
        "notification_signing_key_retirement_and_post_overlap_rejection_proof",
        "notification_signing_key_emergency_revocation_proof",
        "notification_signing_key_unknown_id_and_no_remote_discovery_proof",
        "notification_signing_key_reload_rollback_and_failure_disposition_proof",
        "notification_signing_key_external_store_exact_version_and_workload_identity_binding_proof",
        "notification_signing_key_get_only_scope_and_list_unrelated_secret_denial_proof",
        "notification_signing_key_process_memory_lease_and_discard_proof",
        "notification_signing_key_dump_swap_cache_backup_and_export_absence_proof",
        "notification_signing_key_audit_metadata_allowlist_and_secret_absence_proof",
        "notification_signing_key_store_outage_identity_uncertainty_and_fail_closed_disposition_proof",
        "notification_signing_key_csprng_generation_boundary_and_256_bit_entropy_proof",
        "notification_signing_key_canonical_base64_and_exact_32_byte_decode_proof",
        "notification_signing_key_independent_per_version_generation_and_no_prior_key_derivation_proof",
        "notification_signing_key_cross_environment_tenant_purpose_and_transport_credential_non_reuse_proof",
        "notification_signing_key_generation_evidence_allowlist_and_value_hash_fingerprint_absence_proof",
        "notification_signing_key_weak_reused_or_unverifiable_rejection_not_healthy_proof",
        "notification_signature_and_signature_input_raw_field_capture_and_duplicate_rejection_proof",
        "notification_signature_dictionary_label_member_type_and_exact_match_proof",
        "notification_covered_component_exact_order_case_parameter_and_single_instance_proof",
        "notification_signature_params_final_line_parameter_order_type_algorithm_and_tag_proof",
        "notification_final_route_header_materialization_and_post_signing_rewrite_resign_proof",
        "notification_signature_base_parse_component_resolution_failure_not_healthy_proof",
        "notification_content_digest_raw_field_single_instance_and_duplicate_rejection_proof",
        "notification_content_digest_sha256_canonical_byte_sequence_and_exact_32_byte_decode_proof",
        "notification_content_digest_header_only_trailer_content_encoding_and_exact_scope_proof",
        "notification_content_digest_65536_byte_streaming_limit_and_pre_json_verification_proof",
        "notification_content_type_single_parameter_free_signed_application_json_proof",
        "notification_utf8_bom_json_single_value_and_recursive_duplicate_name_rejection_proof",
        "notification_json_strict_grammar_surrogate_number_and_no_type_coercion_proof",
        "notification_json_depth_token_member_string_aggregate_and_body_limit_proof",
        "notification_adapter_normalization_exact_envelope_and_pre_state_mutation_validation_proof",
    ], "adapter evidence fields")

    constraints = require_list(policy["interpretationConstraints"], "interpretation constraints")
    if not all(isinstance(item, str) for item in constraints):
        fail("interpretation constraints must contain only strings.")
    constraints_text = "\n".join(constraints)
    for fragment in (
        "not connection release receipts or listener health proof",
        "does not by itself distinguish attack traffic",
        "neither confirmed attack evidence nor client identity, authentication, or authorization proof",
        "must never automatically block, authorize, revoke, release, or otherwise decide a connection",
        "sparse: absence of a reason series is normal",
        "must not have a standalone stale-series alert",
        "always-observed active gauge is the telemetry-silence authority",
        "missing telemetry is not-healthy",
        "host, SNI, remote IP, tenant, credential, certificate identity or fingerprint, connection ID, exception, and free-form labels are forbidden",
        "grouping is fixed to policy_id, alert_id, deployment_environment, cluster, namespace, and workload",
        "must never suppress the first firing or first resolved notification",
        "aggregate operator admission alert must not inhibit reason-specific security alerts",
        "Cross-alert-engine-replica and notification-route failover must preserve incident identity",
        "allowlisted scheme/host/port destinations with TLS certificate validation",
        "Inline credentials and secret values in rendered evidence are forbidden",
        "closed field allowlist",
        "receiver that tolerates duplicate delivery",
        "failed reload must retain the last-known-good route",
        "resolve through the reviewed resolver boundary",
        "validate every IPv4 and IPv6 answer against the resolved-address allowlist",
        "reject a mixed answer set in full",
        "dial the exact validated address without a second resolution",
        "connected peer matches it",
        "loopback, link-local, and cloud metadata endpoints remain forbidden",
        "DNS rebinding, stale-answer, direct-IP, ambient-proxy, and unvalidated connection-reuse fallbacks are prohibited",
        "TLS server name and HTTP Host remain the reviewed receiver hostname",
        "unavailable resolver or egress validation is not-healthy",
        "reviewed RFC 9421 HMAC-SHA-256 profile and RFC 9530 Content-Digest",
        "receiver verifies exact body bytes before parsing or processing",
        "exactly one parameter-free sha-256 byte sequence",
        "single header field and never a trailer",
        "limited to 65536 bytes with bounded streaming or buffering",
        "every HTTP attempt uses a fresh created/expires window and nonce",
        "acknowledges the same delivery identifier and digest without reprocessing",
        "rejects the same delivery identifier with a different digest",
        "Unavailable verifier clock, replay cache, idempotency store, or signature verification is not-healthy",
        "key IDs bind an exact immutable secret version",
        "at most one retiring verification key is accepted during a bounded two-phase rotation overlap",
        "emergency revocation bypasses overlap immediately",
        "uncertain revocation state stops signing and is not-healthy",
        "Signing key values are forbidden in logs, metrics, rendered configuration, and evidence",
        "external secret store by a statically bound workload identity with exact-version get-only authorization",
        "maximum 300-second lease",
        "core or crash dumps, plaintext swap or pagefiles",
        "Only key ID, exact secret version, operation, result, and bounded reason code",
        "uncertain signer identity or authorization stops signing and is not-healthy",
        "exactly 256 bits of approved cryptographically secure random material",
        "canonical padded RFC 4648 Base64",
        "same key bytes may not be reused across versions",
        "Weak, reused, or unverifiable generation state is rejected and not-healthy",
        "malformed, ambiguous, duplicate, unknown, unresolved, or unverifiable input is reject-and-not-healthy",
        "live fault acceptance remain pending",
    ):
        require(constraints_text, fragment, "interpretation constraints")

    source = read(root, ADMISSION_PATH)
    require(source, f'public const string MeterName = "{METER}";', "listener admission source")
    require(source, f'public const string AdmissionMetricName = "{ADMISSION}";', "listener admission source")
    require(source, f'public const string ActiveMetricName = "{ACTIVE}";', "listener admission source")
    require(source, f'        "{SECURITY_REJECTION}";', "listener admission source")
    require(source, 'public const string OperatorConnectionLimitReason = "connection_limit";', "listener admission source")
    require(source, 'public const string OperatorServerNameReason = "server_name";', "listener admission source")
    require(source, 'public const string OperatorClientCertificateReason = "client_certificate";', "listener admission source")
    require(source, 'unit: "{connection}",', "operator security rejection source unit")
    require(source, 'new KeyValuePair<string, object?>("reason", GetOperatorRejectionReason(reason))', "listener admission source")
    require(source, 'private const string MeterVersion = "1.0.0";', "listener admission source")
    for plane in PLANES:
        require(source, f'("plane", "{plane}")', "listener active gauge labels")
    require(source, 'TryRecordAdmission(plane, "rejected")', "listener rejection recording")
    require(source, 'TryRecordAdmission(plane, "accepted")', "listener accepted recording")
    require(source, 'new KeyValuePair<string, object?>("outcome", outcome)', "listener outcome label")
    require(source, "Telemetry observers are non-authoritative and must never change admission semantics.", "listener telemetry authority boundary")
    observability = read(root, OBSERVABILITY_PATH)
    require(observability, "AgentListenerConnectionAdmission.MeterName", "OpenTelemetry meter registration")

    appsettings = read(root, APPSETTINGS_PATH)
    configmap = read(root, CONFIGMAP_PATH)
    for source_text, context in ((appsettings, "production appsettings"), (configmap, "Kubernetes ConfigMap")):
        for key, limit in (
            ("MaxConcurrentConnections", 256),
            ("ManagementMaxConcurrentConnections", 8),
            ("OperatorMaxConcurrentConnections", 32),
        ):
            if context == "production appsettings":
                require(source_text, f'"{key}": {limit}', context)
            else:
                require(source_text, f'AgentHttpTransport__{key}: "{limit}"', context)
    require(configmap, 'OpenTelemetry__Otlp__MetricExportIntervalMilliseconds: "60000"', "Kubernetes telemetry configuration")
    require(configmap, "OpenTelemetry__Otlp__MetricTemporalityPreference: Cumulative", "Kubernetes telemetry configuration")

    readme = read(root, README_PATH)
    runbook = read(root, RUNBOOK_PATH)
    deployment = read(root, DEPLOYMENT_DOC_PATH)
    root_readme = read(root, ROOT_README_PATH)
    reference_review = read(root, REFERENCE_REVIEW_PATH)
    require(readme, "Listener connection admission alert policy", "observability README")
    require(readme, "three application instruments", "observability README")
    require(readme, "does not require Prometheus", "observability README")
    require(readme, "missing telemetry is `not-healthy`", "observability README")
    require(readme, "sparse security-rejection counter", "observability README")
    require(readme, "Notification delivery contract", "observability README")
    require(readme, "policy_id + alert_id + deployment_environment + cluster + namespace + workload", "observability README")
    require(readme, "Notification route security boundary", "observability README")
    require(readme, "no ambient proxy inheritance", "observability README")
    require(readme, "Notification DNS and resolved-address SSRF boundary", "observability README")
    require(readme, "reject the entire mixed answer set", "observability README")
    require(readme, "connected peer address", "observability README")
    require(readme, "allResolvedAddressesMustBeApproved=true", "observability README")
    require(readme, "Notification message authenticity and replay boundary", "observability README")
    require(readme, "rfc9421-hmac-sha256/v1", "observability README")
    require(readme, "acknowledge-without-reprocessing", "observability README")
    require(readme, "Notification signing-key lifecycle boundary", "observability README")
    require(readme, "maximumAcceptedVerificationKeys=2", "observability README")
    require(readme, "failedRevocationReloadMustStopSigningAndBecomeNotHealthy=true", "observability README")
    require(readme, "Notification signing-key custody and runtime exposure boundary", "observability README")
    require(readme, "maximumInMemoryLeaseSeconds=300", "observability README")
    require(readme, "secretListWatchOrEnumeratePermissionForbidden=true", "observability README")
    require(readme, "minimumEntropyBits=256", "observability README")
    require(readme, "storageEncoding=base64-rfc4648-canonical", "observability README")
    require(readme, "Notification signature-base canonicalization and intermediary boundary", "observability README")
    require(readme, "rawDuplicateDictionaryKeysOrParametersForbidden=true", "observability README")
    require(readme, "signatureParamsMustBeFinalBaseLine=true", "observability README")
    require(runbook, "## 54 Listener connection admission and saturation", "operations runbook")
    require(runbook, "management/operator 的任意 capacity rejection", "operations runbook")
    require(runbook, "稀疏 counter 没有 standalone stale-series alert", "operations runbook")
    require(runbook, "不能证明连接已释放或 listener 健康", "operations runbook")
    require(runbook, "first firing and first resolved notifications", "operations runbook")
    require(runbook, "aggregate operator admission alert must not inhibit", "operations runbook")
    require(runbook, "notification receiver security drill", "operations runbook")
    require(runbook, "last-known-good route", "operations runbook")
    require(runbook, "notification receiver DNS/SSRF drill", "operations runbook")
    require(runbook, "reject the entire mixed answer set", "operations runbook")
    require(runbook, "connected peer address", "operations runbook")
    require(runbook, "notification receiver authenticity/replay drill", "operations runbook")
    require(runbook, "same delivery identifier with a different digest", "operations runbook")
    require(runbook, "fresh signature nonce", "operations runbook")
    require(runbook, "notification signing-key rotation/revocation drill", "operations runbook")
    require(runbook, "retiring key", "operations runbook")
    require(runbook, "emergency revocation", "operations runbook")
    require(runbook, "notification signing-key custody/runtime exposure drill", "operations runbook")
    require(runbook, "exact-version get-only", "operations runbook")
    require(runbook, "notification signing-key generation/strength drill", "operations runbook")
    require(runbook, "non-canonical Base64", "operations runbook")
    require(runbook, "notification signature-base canonicalization/intermediary rewrite drill", "operations runbook")
    require(runbook, "raw duplicate dictionary keys or parameters", "operations runbook")
    require(runbook, "distinct key identity", "operations runbook")
    require(deployment, "listener-connection-admission-policy.json", "production deployment guide")
    require(deployment, "operator-security-connection-limit-critical", "production deployment guide")
    require(deployment, "sparse counter absence is not telemetry silence", "production deployment guide")
    require(deployment, "cross-alert-engine-replica deduplication", "production deployment guide")
    require(deployment, "sendResolvedRequired=true", "production deployment guide")
    require(deployment, "notification route security acceptance", "production deployment guide")
    require(deployment, "receiverMustTolerateDuplicateDeliveryAfterAmbiguousFailure", "production deployment guide")
    require(deployment, "Listener notification DNS and resolved-address security acceptance", "production deployment guide")
    require(deployment, "allResolvedAddressesMustBeApproved=true", "production deployment guide")
    require(deployment, "connected peer address", "production deployment guide")
    require(deployment, "Listener notification message authenticity and replay acceptance", "production deployment guide")
    require(deployment, "receiverMustVerifyDigestAndSignatureBeforeParsingOrProcessing=true", "production deployment guide")
    require(deployment, "sameDeliveryIdDifferentDigestDisposition=reject", "production deployment guide")
    require(deployment, "Listener notification signing-key lifecycle acceptance", "production deployment guide")
    require(deployment, "keyIdMustBindExactSecretVersion=true", "production deployment guide")
    require(deployment, "failedRevocationReloadMustStopSigningAndBecomeNotHealthy=true", "production deployment guide")
    require(deployment, "Listener notification signing-key custody and runtime exposure acceptance", "production deployment guide")
    require(deployment, "signerIdentityOrAuthorizationUncertainDisposition=stop-signing-and-not-healthy", "production deployment guide")
    require(deployment, "Listener notification signing-key generation and strength acceptance", "production deployment guide")
    require(deployment, "invalidWeakReusedOrUnverifiableKeyDisposition=reject-and-not-healthy", "production deployment guide")
    require(deployment, "Listener notification signature-base canonicalization and intermediary acceptance", "production deployment guide")
    require(deployment, "signatureBaseCanonicalizationPolicy", "production deployment guide")
    require(deployment, "malformedAmbiguousDuplicateUnknownOrUnresolvedInputDisposition=reject-and-not-healthy", "production deployment guide")
    require(deployment, "live production acceptance pending", "production deployment guide")
    require(root_readme, "Round 304 notification-delivery contract", "root README")
    require(root_readme, "Round 305 notification-route security", "root README")
    require(root_readme, "Round 306 notification DNS / resolved-address SSRF boundary", "root README")
    require(root_readme, "Round 307 notification message authenticity / replay boundary", "root README")
    require(root_readme, "Round 308 notification signing-key lifecycle", "root README")
    require(root_readme, "Round 309 notification signing-key custody / least-privilege runtime boundary", "root README")
    require(root_readme, "Round 310 notification signing-key generation / strength / purpose separation", "root README")
    require(root_readme, "Round 311 notification signature-base canonicalization / intermediary rewrite boundary", "root README")
    require(reference_review, "Round 304 notification-delivery review", "production reference review")
    require(reference_review, "Round 305 notification-route security review", "production reference review")
    require(reference_review, "Round 306 notification DNS and resolved-address security review", "production reference review")
    require(reference_review, "Round 307 notification message authenticity and replay review", "production reference review")
    require(reference_review, "Round 308 notification signing-key lifecycle review", "production reference review")
    require(reference_review, "Round 309 notification signing-key custody and runtime exposure review", "production reference review")
    require(reference_review, "Round 310 notification signing-key generation and strength review", "production reference review")
    require(reference_review, "Round 311 notification signature-base canonicalization and intermediary review", "production reference review")

    require(readme, "Strict notification Content-Digest and bounded body contract", "observability README")
    require(readme, "maximumNotificationBodyBytes=65536", "observability README")
    require(runbook, "Notification Content-Digest/bounded-body drill", "operations runbook")
    require(runbook, "65535, 65536, and 65537 bytes", "operations runbook")
    require(deployment, "Listener notification Content-Digest and bounded-body acceptance", "production deployment guide")
    require(deployment, "contentEncodingForbidden=true", "production deployment guide")
    require(root_readme, "Round 312 strict Content-Digest / bounded body boundary", "root README")
    require(reference_review, "Round 312 notification Content-Digest and bounded-body review", "production reference review")
    require(reference_review, "whole-body example buffering is not production evidence", "production reference review")

    require(readme, "Strict notification JSON/media-type/envelope contract", "observability README")
    require(readme, "profile=rfc8259-rfc9110-strict-json-payload/v1", "observability README")
    require(runbook, "Notification JSON/media-type/envelope drill", "operations runbook")
    require(runbook, "duplicate object member names", "operations runbook")
    require(deployment, "Listener notification JSON/media-type/envelope acceptance", "production deployment guide")
    require(deployment, "directNativeAlertmanagerWebhookForbidden=true", "production deployment guide")
    require(root_readme, "Round 313 strict notification JSON / media-type / envelope boundary", "root README")
    require(reference_review, "Round 313 notification JSON/media-type/envelope review", "production reference review")
    require(reference_review, "native Alertmanager webhook is not the receiver schema", "production reference review")

    for workflow_path in WORKFLOWS:
        require(read(root, workflow_path), VALIDATOR_COMMAND, f"workflow {workflow_path}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.repository_root).resolve())
    except (OSError, ValueError) as error:
        print(f"Listener connection admission alert policy contract failed: {error}", file=sys.stderr)
        return 1
    print("Listener connection admission alert policy contract passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
