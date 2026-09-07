#!/usr/bin/env python3
"""Fail-closed repository and protected live-evidence validator for SQL HA and disaster recovery."""
from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import re
import stat
import sys
import uuid
from pathlib import Path
from typing import Any, NamedTuple

POLICY_PATH = "deploy/sql/sql-ha-dr-live-acceptance-policy.json"
README_PATH = "README.md"
DEPLOYMENT_DOC_PATH = "docs/production-deployment.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
REFERENCE_PATH = "docs/production-agent-reference-review.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
VALIDATOR_COMMAND = "python3 tools/ci/validate_sql_ha_dr_live_acceptance.py ."
STATUS = "repository/local contract passed; live production acceptance pending"
POLICY_SCHEMA = "coding-agent-sql-ha-dr-live-acceptance-policy/v1"
EVIDENCE_SCHEMA = "coding-agent-sql-ha-dr-live-evidence/v1"
EVIDENCE_NAME = "sql-ha-dr-live-evidence.json"
SIDECAR_NAME = EVIDENCE_NAME + ".sha256"
SHA = re.compile(r"^[0-9a-f]{64}$")
COMMIT = re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$")
IMAGE = re.compile(r"^[a-z0-9][a-z0-9._/-]*(?::[A-Za-z0-9._-]+)?@sha256:[0-9a-f]{64}$")
PROVIDER_MODES = [
    "sql-server-availability-group",
    "azure-sql-zone-redundant",
    "provider-managed-zone-redundant",
]
BINDING_POLICY_KEYS = {
    "targetEnvironmentIdentityRequired", "providerControlPlaneIdentityRequired",
    "sqlEndpointIdentityRequired", "databaseGuidRequired", "sourceCommitRequired",
    "changeIdentityRequired", "schemaBundleDigestRequired", "runtimePrincipalPolicyDigestRequired",
    "haPolicyDigestRequired", "backupPitrPolicyDigestRequired", "encryptionRecoveryPolicyDigestRequired",
    "releasedImageDigestRequired", "livePolicyDigestRequired",
}
STEADY_POLICY = {
    "singleWritablePrimaryRequired": True,
    "minimumHealthyReplicas": 2,
    "minimumFailureDomains": 2,
    "primaryFencingRequired": True,
    "fullRecoveryModelRequired": True,
    "pageChecksumRequired": True,
    "encryptedTransportRequired": True,
    "certificateValidationRequired": True,
    "backupEncryptionRequired": True,
}
OBJECTIVES = {
    "plannedFailoverMaximumRtoMs": 120000,
    "plannedFailoverMaximumRpoMs": 0,
    "abruptPrimaryLossMaximumRtoMs": 300000,
    "abruptPrimaryLossMaximumRpoMs": 5000,
    "clientRecoveryMaximumMs": 300000,
    "restoreDrillMaximumMs": 3600000,
    "maximumEvidenceAgeHours": 24,
    "maximumScenarioDurationSeconds": 7200,
    "maximumClockSkewSeconds": 300,
}
# outcome, max RTO, max RPO, connection, unknown, restore, PITR, CHECKDB, encryption, failback
SCENARIOS = {
    "planned-failover-zero-data-loss": ("new-primary-writable", 120000, 0, True, False, False, False, False, False, False),
    "abrupt-primary-loss-bounded-recovery": ("replacement-primary-writable", 300000, 5000, True, False, False, False, False, False, False),
    "client-pool-recovery": ("fresh-and-pooled-connections-recovered", 300000, 5000, True, False, False, False, False, False, False),
    "in-flight-commit-unknown-outcome": ("manual-reconciliation-required", 300000, 5000, True, True, False, False, False, False, False),
    "single-writable-primary-fencing": ("former-primary-fenced", 300000, 5000, False, False, False, False, False, False, False),
    "lease-project-lock-ledger-invariants": ("application-invariants-preserved", 300000, 5000, False, False, False, False, False, False, False),
    "failback-and-resynchronization": ("replicas-resynchronized", 300000, 0, True, False, False, False, False, False, True),
    "checksum-full-backup": ("checksum-backup-readable", 3600000, 0, False, False, False, False, False, False, False),
    "isolated-full-restore": ("isolated-database-restored", 3600000, 0, False, False, True, False, False, False, False),
    "isolated-point-in-time-restore": ("target-commit-boundary-restored", 3600000, 300000, False, False, True, True, False, False, False),
    "restored-database-integrity-check": ("dbcc-checkdb-clean", 3600000, 0, False, False, True, False, True, False, False),
    "encryption-key-certificate-recovery": ("encrypted-backup-restored-with-recovered-key", 3600000, 0, False, False, True, False, True, True, False),
}
ALERTS = {
    "no-healthy-secondary": ("sql-no-healthy-secondary-critical", "critical", 60),
    "replication-lag-rpo-breach": ("sql-replication-rpo-breach-critical", "critical", 60),
    "multiple-writable-primary": ("sql-multiple-writable-primary-critical", "critical", 0),
    "backup-age-breach": ("sql-backup-age-breach-critical", "critical", 300),
    "backup-checksum-failure": ("sql-backup-checksum-failure-critical", "critical", 0),
    "restore-drill-overdue-or-failed": ("sql-restore-drill-unhealthy-critical", "critical", 300),
    "database-integrity-check-failure": ("sql-integrity-check-failure-critical", "critical", 0),
    "encryption-recovery-failure": ("sql-encryption-recovery-failure-critical", "critical", 0),
    "alert-engine-or-notification-route-failure": ("sql-ha-dr-alerting-path-unhealthy", "critical", 180),
}
LIMITATIONS = [
    "HA configuration and RESTORE VERIFYONLY do not prove an actual isolated restore, application recovery, or database integrity.",
    "Forced or asynchronous failover can lose data and must not be represented as zero-RPO without observed proof.",
    "This artifact contains digests, GUIDs, bounded counts, outcomes, and timestamps only; raw endpoints, server names, identities, connection strings, credentials, backup paths, queries, bodies, messages, keys, and certificates are forbidden.",
]
FORBIDDEN = {
    "token", "accesstoken", "refreshtoken", "authorization", "credential", "credentials",
    "password", "secret", "secretvalue", "secretdata", "connectionstring", "endpoint", "servername",
    "hostname", "clientidentity", "userid", "useridentity", "backuppath", "auditid", "query",
    "requestbody", "responsebody", "exception", "message", "privatekey", "certificate", "keymaterial",
}


class EvidenceExpectations(NamedTuple):
    target_environment_sha256: str
    provider_control_plane_sha256: str
    sql_endpoint_sha256: str
    database_guid: str
    source_commit: str
    change_id_sha256: str
    schema_bundle_sha256: str
    runtime_principal_policy_sha256: str
    ha_policy_sha256: str
    backup_pitr_policy_sha256: str
    encryption_recovery_policy_sha256: str
    released_image_digest: str


def fail(message: str) -> None:
    raise ValueError(message)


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
        fail(f"{context} keys differ: missing={sorted(expected-set(value))}, unexpected={sorted(set(value)-expected)}.")


def eq(value: Any, expected: Any, context: str) -> None:
    if value != expected:
        fail(f"{context} must equal {expected!r}; observed {value!r}.")


def text(value: Any, context: str, maximum: int = 4096) -> str:
    if not isinstance(value, str) or not value or len(value) > maximum or any(ord(ch) < 32 or ord(ch) == 127 for ch in value):
        fail(f"{context} must be a bounded printable string.")
    return value


def digest(value: Any, context: str) -> str:
    result = text(value, context, 64)
    if not SHA.fullmatch(result) or result == "0" * 64:
        fail(f"{context} must be a non-zero lowercase SHA-256 digest.")
    return result


def commit(value: Any, context: str) -> str:
    result = text(value, context, 64)
    if not COMMIT.fullmatch(result) or set(result) == {"0"}:
        fail(f"{context} must be a non-zero lowercase 40- or 64-character commit identity.")
    return result


def guid(value: Any, context: str) -> str:
    result = text(value, context, 36)
    try:
        parsed = uuid.UUID(result)
    except ValueError as ex:
        raise ValueError(f"{context} must be a UUID.") from ex
    if parsed.int == 0 or str(parsed) != result:
        fail(f"{context} must be a canonical non-zero UUID.")
    return result


def image(value: Any, context: str) -> str:
    result = text(value, context, 512)
    if not IMAGE.fullmatch(result) or result.endswith("@sha256:" + "0" * 64):
        fail(f"{context} must be a non-zero digest-pinned image reference.")
    return result


def integer(value: Any, context: str, minimum: int = 0, maximum: int = 2_000_000_000) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value < minimum or value > maximum:
        fail(f"{context} must be an integer from {minimum} through {maximum}.")
    return value


def boolean(value: Any, context: str) -> bool:
    if not isinstance(value, bool):
        fail(f"{context} must be a boolean.")
    return value


def timestamp(value: Any, context: str) -> dt.datetime:
    source = text(value, context, 32)
    if not source.endswith("Z"):
        fail(f"{context} must be UTC with a Z suffix.")
    try:
        parsed = dt.datetime.fromisoformat(source[:-1] + "+00:00")
    except ValueError as ex:
        raise ValueError(f"{context} must be an ISO-8601 timestamp.") from ex
    if parsed.tzinfo != dt.timezone.utc or parsed.microsecond != 0:
        fail(f"{context} must use whole UTC seconds.")
    return parsed


def parse(source: str, context: str) -> dict[str, Any]:
    def hook(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                fail(f"{context} contains duplicate JSON key {key!r}.")
            result[key] = value
        return result
    try:
        value = json.loads(source, object_pairs_hook=hook)
    except json.JSONDecodeError as ex:
        raise ValueError(f"{context} must be strict JSON: {ex.msg}.") from ex
    return obj(value, context)


def file_sha(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def reject_sensitive(value: Any, context: str = "evidence") -> None:
    if isinstance(value, dict):
        for key, child in value.items():
            normalized = re.sub(r"[^a-z0-9]", "", key.lower())
            if normalized in FORBIDDEN:
                fail(f"{context} contains forbidden sensitive field {key!r}.")
            reject_sensitive(child, context)
    elif isinstance(value, list):
        for child in value:
            reject_sensitive(child, context)


def validate_hygiene(path: Path) -> str:
    data = path.read_bytes()
    if data.startswith(b"\xef\xbb\xbf") or b"\r" in data or not data.endswith(b"\n"):
        fail(f"{path.as_posix()} must be UTF-8 without BOM, LF-only, and newline-terminated.")
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError as ex:
        raise ValueError(f"{path.as_posix()} must be UTF-8.") from ex


def validate_policy(policy: dict[str, Any]) -> None:
    keys(policy, {"schema", "minimumEngineVersion", "providerModes", "binding", "steadyState", "objectives", "requiredScenarios", "alerting", "custody", "officialReferences", "interpretationConstraints"}, "SQL HA/DR policy")
    eq(policy["schema"], POLICY_SCHEMA, "policy schema")
    eq(policy["minimumEngineVersion"], "SQL Server 2022 or provider-managed equivalent", "minimum engine version")
    eq(policy["providerModes"], PROVIDER_MODES, "provider modes")
    binding = obj(policy["binding"], "policy binding")
    keys(binding, BINDING_POLICY_KEYS, "policy binding")
    if any(value is not True for value in binding.values()):
        fail("every policy binding requirement must remain enabled.")
    eq(policy["steadyState"], STEADY_POLICY, "steady-state policy")
    eq(policy["objectives"], OBJECTIVES, "recovery objectives")
    observed_scenarios: dict[str, tuple[Any, ...]] = {}
    scenario_keys = {"id", "outcome", "maximumRtoMs", "maximumRpoMs", "connectionRecoveryRequired", "unknownOutcomeRequired", "restoreRequired", "pitrRequired", "checkdbRequired", "encryptionRecoveryRequired", "failbackRequired"}
    for index, raw in enumerate(arr(policy["requiredScenarios"], "required scenarios")):
        scenario = obj(raw, f"required scenario {index}")
        keys(scenario, scenario_keys, f"required scenario {index}")
        name = text(scenario["id"], f"required scenario {index} id", 96)
        if name in observed_scenarios:
            fail("required scenario ids must be unique.")
        observed_scenarios[name] = (scenario["outcome"], scenario["maximumRtoMs"], scenario["maximumRpoMs"], scenario["connectionRecoveryRequired"], scenario["unknownOutcomeRequired"], scenario["restoreRequired"], scenario["pitrRequired"], scenario["checkdbRequired"], scenario["encryptionRecoveryRequired"], scenario["failbackRequired"])
    eq(observed_scenarios, SCENARIOS, "required SQL HA/DR scenarios")
    alerting = obj(policy["alerting"], "policy alerting")
    keys(alerting, {"pinnedBackendIdentityRequired", "pinnedRuleSetRequired", "engineSelfMonitoringRequired", "independentNotificationPathRequired", "requiredFaults", "canonicalResourcesMayBeMutatedByFaultInjection"}, "policy alerting")
    eq((alerting["pinnedBackendIdentityRequired"], alerting["pinnedRuleSetRequired"], alerting["engineSelfMonitoringRequired"], alerting["independentNotificationPathRequired"], alerting["canonicalResourcesMayBeMutatedByFaultInjection"]), (True, True, True, True, False), "alerting protections")
    observed_alerts: dict[str, tuple[Any, ...]] = {}
    for index, raw in enumerate(arr(alerting["requiredFaults"], "required alert faults")):
        fault = obj(raw, f"required alert fault {index}")
        keys(fault, {"id", "alertId", "severity", "minimumObservedForSeconds"}, f"required alert fault {index}")
        name = text(fault["id"], f"required alert fault {index} id", 96)
        if name in observed_alerts:
            fail("required alert fault ids must be unique.")
        observed_alerts[name] = (fault["alertId"], fault["severity"], fault["minimumObservedForSeconds"])
    eq(observed_alerts, ALERTS, "required SQL HA/DR alert faults")
    custody = obj(policy["custody"], "policy custody")
    eq(custody, {"repositoryFixtureMaySatisfyProductionAcceptance": False, "protectedExternalRunnerRequired": True, "independentApproverRequired": True, "minimumRetentionDays": 365, "sha256SidecarRequired": True, "lowSensitivityOnly": True}, "custody policy")
    references = arr(policy["officialReferences"], "official references")
    if len(references) < 7 or any(not text(item, "official reference", 512).startswith("https://learn.microsoft.com/") for item in references):
        fail("official references must contain the required Microsoft primary sources.")
    constraints = arr(policy["interpretationConstraints"], "interpretation constraints")
    if len(constraints) != 7 or STATUS not in constraints[-1] or not any("unknown outcome" in item.lower() and "automatically replayed" in item.lower() for item in constraints):
        fail("interpretation constraints must preserve pending status and unknown-outcome no-replay semantics.")


def validate_repository(root: Path) -> None:
    required = [POLICY_PATH, README_PATH, DEPLOYMENT_DOC_PATH, RUNBOOK_PATH, REFERENCE_PATH, *WORKFLOWS]
    sources = {relative: validate_hygiene(root / relative) for relative in required}
    validate_policy(parse(sources[POLICY_PATH], "SQL HA/DR policy"))
    for workflow in WORKFLOWS:
        if sources[workflow].count(VALIDATOR_COMMAND) != 1:
            fail(f"{workflow} must invoke the SQL HA/DR live acceptance validator exactly once.")
    markers = {
        README_PATH: ("Round 245", "SQL HA/DR live acceptance"),
        DEPLOYMENT_DOC_PATH: ("2.245", "SQL HA/DR live acceptance"),
        RUNBOOK_PATH: ("## 61", "SQL HA/DR live acceptance"),
        REFERENCE_PATH: ("Round 245", "SQL HA/DR live acceptance"),
    }
    for path, required_markers in markers.items():
        if any(marker not in sources[path] for marker in required_markers) or STATUS not in sources[path]:
            fail(f"{path} must document the Round 245 SQL HA/DR live acceptance contract and pending status.")


def validate_binding(raw: Any, expected: EvidenceExpectations, root: Path) -> str:
    binding = obj(raw, "binding")
    keys(binding, {"targetEnvironmentSha256", "providerControlPlaneSha256", "sqlEndpointSha256", "databaseGuid", "sourceCommit", "changeIdSha256", "schemaBundleSha256", "runtimePrincipalPolicySha256", "haPolicySha256", "backupPitrPolicySha256", "encryptionRecoveryPolicySha256", "releasedImageDigest", "livePolicySha256", "engineFamily", "engineVersion", "databaseCompatibilityLevel"}, "binding")
    digest_fields = {
        "targetEnvironmentSha256": expected.target_environment_sha256,
        "providerControlPlaneSha256": expected.provider_control_plane_sha256,
        "sqlEndpointSha256": expected.sql_endpoint_sha256,
        "changeIdSha256": expected.change_id_sha256,
        "schemaBundleSha256": expected.schema_bundle_sha256,
        "runtimePrincipalPolicySha256": expected.runtime_principal_policy_sha256,
        "haPolicySha256": expected.ha_policy_sha256,
        "backupPitrPolicySha256": expected.backup_pitr_policy_sha256,
        "encryptionRecoveryPolicySha256": expected.encryption_recovery_policy_sha256,
    }
    for field, value in digest_fields.items():
        eq(digest(binding[field], f"binding {field}"), value, f"binding {field} expectation")
    eq(guid(binding["databaseGuid"], "binding databaseGuid"), expected.database_guid, "database GUID expectation")
    eq(commit(binding["sourceCommit"], "binding sourceCommit"), expected.source_commit, "source commit expectation")
    released = image(binding["releasedImageDigest"], "binding released image")
    eq(released, expected.released_image_digest, "released image expectation")
    eq(digest(binding["livePolicySha256"], "binding live policy digest"), file_sha(root / POLICY_PATH), "live policy digest")
    if text(binding["engineFamily"], "engine family", 64) not in {"sql-server", "azure-sql-database", "azure-sql-managed-instance"}:
        fail("engine family is unsupported.")
    text(binding["engineVersion"], "engine version", 128)
    integer(binding["databaseCompatibilityLevel"], "database compatibility level", 160, 200)
    return released


def validate_topology(raw: Any) -> None:
    topology = obj(raw, "topology")
    keys(topology, {"providerMode", "observedAtUtc", "writablePrimaryCount", "healthyReplicaCount", "failureDomainCount", "primaryRoleEpoch", "primaryReplicaSha256", "databaseState", "recoveryModel", "pageVerify", "encryptedTransport", "certificateValidated", "backupEncryptionEnabled", "primaryFenced", "replicas"}, "topology")
    if topology["providerMode"] not in PROVIDER_MODES:
        fail("topology provider mode is unsupported.")
    timestamp(topology["observedAtUtc"], "topology observation timestamp")
    eq(integer(topology["writablePrimaryCount"], "writable primary count", 0, 8), 1, "single writable primary")
    healthy_count = integer(topology["healthyReplicaCount"], "healthy replica count", 2, 9)
    domain_count = integer(topology["failureDomainCount"], "failure domain count", 2, 9)
    integer(topology["primaryRoleEpoch"], "primary role epoch", 1)
    primary = digest(topology["primaryReplicaSha256"], "primary replica identity")
    eq((topology["databaseState"], topology["recoveryModel"], topology["pageVerify"]), ("ONLINE", "FULL", "CHECKSUM"), "database protection state")
    eq((boolean(topology["encryptedTransport"], "encrypted transport"), boolean(topology["certificateValidated"], "certificate validation"), boolean(topology["backupEncryptionEnabled"], "backup encryption"), boolean(topology["primaryFenced"], "primary fencing")), (True, True, True, True), "topology protections")
    replicas = arr(topology["replicas"], "topology replicas")
    if len(replicas) != healthy_count:
        fail("healthy replica count must equal the bounded replica evidence set.")
    identities: set[str] = set()
    domains: set[str] = set()
    primaries = 0
    for index, raw_replica in enumerate(replicas):
        replica = obj(raw_replica, f"replica {index}")
        keys(replica, {"identitySha256", "failureDomainSha256", "role", "connected", "healthy", "synchronizationState", "observedAtUtc"}, f"replica {index}")
        identity = digest(replica["identitySha256"], f"replica {index} identity")
        domain = digest(replica["failureDomainSha256"], f"replica {index} failure domain")
        if identity in identities:
            fail("replica identities must be unique.")
        identities.add(identity)
        domains.add(domain)
        role = replica["role"]
        if role not in {"primary", "secondary"}:
            fail("replica role must be primary or secondary.")
        primaries += role == "primary"
        eq((replica["connected"], replica["healthy"]), (True, True), f"replica {index} health")
        if replica["synchronizationState"] not in {"synchronized", "provider-managed-healthy"}:
            fail("replica synchronization state is not production-acceptable.")
        timestamp(replica["observedAtUtc"], f"replica {index} timestamp")
    if primaries != 1 or primary not in identities or len(domains) != domain_count or len(domains) < 2:
        fail("topology must prove one named primary and healthy replicas across at least two failure domains.")


def validate_scenarios(raw: Any) -> None:
    items = arr(raw, "scenarios")
    if len(items) != len(SCENARIOS):
        fail("scenario set must contain every required SQL HA/DR scenario exactly once.")
    observed: set[str] = set()
    expected_keys = {"id", "outcome", "startedAtUtc", "completedAtUtc", "beforePrimarySha256", "afterPrimarySha256", "observedRtoMs", "observedRpoMs", "lostAcknowledgedMutations", "connectionRecoveryMs", "unknownOutcomeObserved", "automaticReplayObserved", "manualReconciliationReceiptSha256", "singleWritablePrimary", "formerPrimaryFenced", "leaseInvariantPreserved", "projectLockInvariantPreserved", "ledgerInvariantPreserved", "backupChecksumVerified", "restoreVerifyOnlyPassed", "isolatedRestoreObserved", "pitrBoundaryVerified", "dbccCheckdbClean", "encryptionRecoveryVerified", "failbackResynchronized", "operationReceiptSha256", "cleanupReceiptSha256"}
    for index, raw_item in enumerate(items):
        item = obj(raw_item, f"scenario {index}")
        keys(item, expected_keys, f"scenario {index}")
        name = text(item["id"], f"scenario {index} id", 96)
        if name not in SCENARIOS or name in observed:
            fail("scenario set contains an unknown or duplicate id.")
        observed.add(name)
        outcome, max_rto, max_rpo, connection, unknown, restore, pitr, checkdb, encryption, failback = SCENARIOS[name]
        eq(item["outcome"], outcome, f"scenario {name} outcome")
        started = timestamp(item["startedAtUtc"], f"scenario {name} start")
        completed = timestamp(item["completedAtUtc"], f"scenario {name} completion")
        if completed < started or completed - started > dt.timedelta(seconds=OBJECTIVES["maximumScenarioDurationSeconds"]):
            fail(f"scenario {name} duration is invalid.")
        before = digest(item["beforePrimarySha256"], f"scenario {name} before primary")
        after = digest(item["afterPrimarySha256"], f"scenario {name} after primary")
        if name in {"planned-failover-zero-data-loss", "abrupt-primary-loss-bounded-recovery", "failback-and-resynchronization"} and before == after:
            fail(f"scenario {name} must prove a primary role change.")
        integer(item["observedRtoMs"], f"scenario {name} RTO", 0, max_rto)
        integer(item["observedRpoMs"], f"scenario {name} RPO", 0, max_rpo)
        eq(integer(item["lostAcknowledgedMutations"], f"scenario {name} acknowledged loss", 0, 1000000), 0, f"scenario {name} acknowledged mutation conservation")
        if connection:
            integer(item["connectionRecoveryMs"], f"scenario {name} connection recovery", 1, OBJECTIVES["clientRecoveryMaximumMs"])
        elif item["connectionRecoveryMs"] is not None:
            fail(f"scenario {name} connection recovery must be null when not required.")
        eq(boolean(item["unknownOutcomeObserved"], f"scenario {name} unknown outcome"), unknown, f"scenario {name} unknown-outcome contract")
        eq(boolean(item["automaticReplayObserved"], f"scenario {name} automatic replay"), False, f"scenario {name} no automatic replay")
        if unknown:
            digest(item["manualReconciliationReceiptSha256"], f"scenario {name} reconciliation receipt")
        elif item["manualReconciliationReceiptSha256"] is not None:
            fail(f"scenario {name} reconciliation receipt must be null.")
        eq((item["singleWritablePrimary"], item["formerPrimaryFenced"], item["leaseInvariantPreserved"], item["projectLockInvariantPreserved"], item["ledgerInvariantPreserved"]), (True, True, True, True, True), f"scenario {name} fail-closed invariants")
        backup_required = name == "checksum-full-backup" or restore
        eq(boolean(item["backupChecksumVerified"], f"scenario {name} backup checksum"), backup_required, f"scenario {name} backup checksum expectation")
        eq(boolean(item["restoreVerifyOnlyPassed"], f"scenario {name} VERIFYONLY"), backup_required, f"scenario {name} VERIFYONLY expectation")
        eq(boolean(item["isolatedRestoreObserved"], f"scenario {name} isolated restore"), restore, f"scenario {name} isolated restore expectation")
        eq(boolean(item["pitrBoundaryVerified"], f"scenario {name} PITR"), pitr, f"scenario {name} PITR expectation")
        eq(boolean(item["dbccCheckdbClean"], f"scenario {name} CHECKDB"), checkdb, f"scenario {name} CHECKDB expectation")
        eq(boolean(item["encryptionRecoveryVerified"], f"scenario {name} encryption recovery"), encryption, f"scenario {name} encryption recovery expectation")
        eq(boolean(item["failbackResynchronized"], f"scenario {name} failback"), failback, f"scenario {name} failback expectation")
        digest(item["operationReceiptSha256"], f"scenario {name} operation receipt")
        digest(item["cleanupReceiptSha256"], f"scenario {name} cleanup receipt")
    eq(observed, set(SCENARIOS), "scenario ids")


def validate_alerting(raw: Any) -> None:
    alerting = obj(raw, "alerting")
    keys(alerting, {"backendIdentitySha256", "ruleSetSha256", "engineHealthReceiptSha256", "notificationRouteIdentitySha256", "faults"}, "alerting")
    for field in ("backendIdentitySha256", "ruleSetSha256", "engineHealthReceiptSha256", "notificationRouteIdentitySha256"):
        digest(alerting[field], f"alerting {field}")
    faults = arr(alerting["faults"], "alert faults")
    if len(faults) != len(ALERTS):
        fail("alert fault set must contain every required fault exactly once.")
    observed: set[str] = set()
    for index, raw_fault in enumerate(faults):
        fault = obj(raw_fault, f"alert fault {index}")
        keys(fault, {"id", "alertId", "severity", "minimumObservedForSeconds", "injectedAtUtc", "completedAtUtc", "alertObserved", "notificationObserved", "canonicalResourcesMutated", "backendReceiptSha256", "notificationReceiptSha256"}, f"alert fault {index}")
        name = text(fault["id"], f"alert fault {index} id", 96)
        if name not in ALERTS or name in observed:
            fail("alert fault set contains an unknown or duplicate id.")
        observed.add(name)
        alert_id, severity, minimum = ALERTS[name]
        eq((fault["alertId"], fault["severity"], fault["minimumObservedForSeconds"]), (alert_id, severity, minimum), f"alert fault {name} contract")
        started = timestamp(fault["injectedAtUtc"], f"alert fault {name} injection")
        completed = timestamp(fault["completedAtUtc"], f"alert fault {name} completion")
        if completed < started or (completed - started).total_seconds() < minimum or completed - started > dt.timedelta(hours=2):
            fail(f"alert fault {name} observation duration is invalid.")
        eq((fault["alertObserved"], fault["notificationObserved"], fault["canonicalResourcesMutated"]), (True, True, False), f"alert fault {name} observation")
        digest(fault["backendReceiptSha256"], f"alert fault {name} backend receipt")
        digest(fault["notificationReceiptSha256"], f"alert fault {name} notification receipt")
    eq(observed, set(ALERTS), "alert fault ids")


def validate_evidence_document(document: dict[str, Any], expected: EvidenceExpectations, root: Path) -> None:
    reject_sensitive(document)
    keys(document, {"schema", "generatedAtUtc", "binding", "topology", "scenarios", "alerting", "custody", "limitations"}, "live evidence")
    eq(document["schema"], EVIDENCE_SCHEMA, "evidence schema")
    generated = timestamp(document["generatedAtUtc"], "generation timestamp")
    now = dt.datetime.now(dt.timezone.utc)
    if generated > now + dt.timedelta(seconds=OBJECTIVES["maximumClockSkewSeconds"]) or generated < now - dt.timedelta(hours=OBJECTIVES["maximumEvidenceAgeHours"]):
        fail("evidence generation timestamp must be within the protected-run freshness window.")
    validate_binding(document["binding"], expected, root)
    validate_topology(document["topology"])
    validate_scenarios(document["scenarios"])
    validate_alerting(document["alerting"])
    custody = obj(document["custody"], "custody")
    keys(custody, {"producerIdentitySha256", "approverIdentitySha256", "approvalReceiptSha256", "protectedArtifactUriSha256", "retentionDays", "repositoryFixture", "liveSql", "protectedExternalRunner", "backupRestoreIsolationConfirmed"}, "custody")
    for field in ("producerIdentitySha256", "approverIdentitySha256", "approvalReceiptSha256", "protectedArtifactUriSha256"):
        digest(custody[field], f"custody {field}")
    if custody["producerIdentitySha256"] == custody["approverIdentitySha256"]:
        fail("producer and approver identities must be independent.")
    integer(custody["retentionDays"], "retention days", 365)
    eq((custody["repositoryFixture"], custody["liveSql"], custody["protectedExternalRunner"], custody["backupRestoreIsolationConfirmed"]), (False, True, True, True), "custody environment")
    eq(document["limitations"], LIMITATIONS, "evidence limitations")


def stable(path: Path, maximum: int) -> bytes:
    if path.is_symlink():
        fail(f"{path.name} must not be a symlink.")
    before = path.stat()
    if not stat.S_ISREG(before.st_mode) or before.st_size <= 0 or before.st_size > maximum:
        fail(f"{path.name} must be a bounded regular file.")
    data = path.read_bytes()
    after = path.stat()
    if len(data) > maximum or (before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns) != (after.st_dev, after.st_ino, after.st_size, after.st_mtime_ns):
        fail(f"{path.name} changed during validation.")
    return data


def validate_evidence_directory(directory: Path, expected: EvidenceExpectations, root: Path) -> None:
    if directory.is_symlink() or not directory.is_dir():
        fail("evidence directory must be a real directory.")
    if {entry.name for entry in directory.iterdir()} != {EVIDENCE_NAME, SIDECAR_NAME}:
        fail("evidence directory must contain only the evidence and SHA-256 sidecar.")
    data = stable(directory / EVIDENCE_NAME, 3 * 1024 * 1024)
    sidecar = stable(directory / SIDECAR_NAME, 256)
    expected_sidecar = f"{hashlib.sha256(data).hexdigest()}  {EVIDENCE_NAME}\n".encode("ascii")
    if sidecar != expected_sidecar:
        fail("SHA-256 sidecar must bind the exact evidence bytes with one LF line.")
    try:
        source = data.decode("utf-8")
    except UnicodeDecodeError as ex:
        raise ValueError("evidence must be UTF-8.") from ex
    validate_evidence_document(parse(source, "live evidence"), expected, root)


def expectations(args: argparse.Namespace) -> EvidenceExpectations:
    return EvidenceExpectations(
        args.expected_target_environment_sha256,
        args.expected_provider_control_plane_sha256,
        args.expected_sql_endpoint_sha256,
        args.expected_database_guid,
        args.expected_source_commit,
        args.expected_change_id_sha256,
        args.expected_schema_bundle_sha256,
        args.expected_runtime_principal_policy_sha256,
        args.expected_ha_policy_sha256,
        args.expected_backup_pitr_policy_sha256,
        args.expected_encryption_recovery_policy_sha256,
        args.expected_released_image_digest,
    )


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".", type=Path)
    parser.add_argument("--evidence-dir", type=Path)
    names = (
        "target-environment-sha256", "provider-control-plane-sha256", "sql-endpoint-sha256",
        "database-guid", "source-commit", "change-id-sha256", "schema-bundle-sha256",
        "runtime-principal-policy-sha256", "ha-policy-sha256", "backup-pitr-policy-sha256",
        "encryption-recovery-policy-sha256", "released-image-digest",
    )
    for name in names:
        parser.add_argument("--expected-" + name)
    args = parser.parse_args()
    try:
        root = args.repository_root.resolve()
        validate_repository(root)
        values = tuple(getattr(args, "expected_" + name.replace("-", "_")) for name in names)
        if args.evidence_dir is None:
            if any(value is not None for value in values):
                fail("external expectations require --evidence-dir.")
        else:
            if any(value is None for value in values):
                fail("every external expectation is required for evidence validation.")
            validate_evidence_directory(args.evidence_dir.resolve(), expectations(args), root)
    except (OSError, UnicodeError, ValueError) as ex:
        print(f"SQL HA/DR live acceptance contract failed: {ex}", file=sys.stderr)
        return 1
    print("SQL HA/DR live acceptance repository contract passed; live evidence not supplied." if args.evidence_dir is None else "SQL HA/DR live acceptance evidence passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
