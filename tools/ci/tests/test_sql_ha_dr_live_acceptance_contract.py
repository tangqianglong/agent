from __future__ import annotations

import copy
import datetime as dt
import hashlib
import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
MODULE = ROOT / "tools/ci/validate_sql_ha_dr_live_acceptance.py"
SPEC = importlib.util.spec_from_file_location("sql_ha_dr_live", MODULE)
assert SPEC and SPEC.loader
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)
FILES = (
    contract.POLICY_PATH,
    contract.README_PATH,
    contract.DEPLOYMENT_DOC_PATH,
    contract.RUNBOOK_PATH,
    contract.REFERENCE_PATH,
    *contract.WORKFLOWS,
)
H = lambda character: character * 64
DATABASE_GUID = "11111111-1111-4111-8111-111111111111"
IMAGE = "registry.example/coding-agent@sha256:" + H("a")
EXPECT = contract.EvidenceExpectations(
    H("1"), H("2"), H("3"), DATABASE_GUID, "a" * 40, H("4"), H("5"),
    H("6"), H("7"), H("8"), H("9"), IMAGE,
)


def times(seconds: int = 600) -> tuple[str, str]:
    end = dt.datetime.now(dt.timezone.utc).replace(microsecond=0) - dt.timedelta(minutes=1)
    start = end - dt.timedelta(seconds=seconds)
    return start.isoformat().replace("+00:00", "Z"), end.isoformat().replace("+00:00", "Z")


def fixture(root: Path) -> dict:
    start, end = times()
    replicas = [
        {
            "identitySha256": H("b"),
            "failureDomainSha256": H("d"),
            "role": "primary",
            "connected": True,
            "healthy": True,
            "synchronizationState": "synchronized",
            "observedAtUtc": end,
        },
        {
            "identitySha256": H("c"),
            "failureDomainSha256": H("e"),
            "role": "secondary",
            "connected": True,
            "healthy": True,
            "synchronizationState": "synchronized",
            "observedAtUtc": end,
        },
    ]
    scenarios = []
    role_change = {
        "planned-failover-zero-data-loss",
        "abrupt-primary-loss-bounded-recovery",
        "failback-and-resynchronization",
    }
    for name, values in contract.SCENARIOS.items():
        outcome, max_rto, max_rpo, connection, unknown, restore, pitr, checkdb, encryption, failback = values
        scenarios.append({
            "id": name,
            "outcome": outcome,
            "startedAtUtc": start,
            "completedAtUtc": end,
            "beforePrimarySha256": H("b"),
            "afterPrimarySha256": H("c") if name in role_change else H("b"),
            "observedRtoMs": min(1000, max_rto),
            "observedRpoMs": 0 if max_rpo == 0 else min(1000, max_rpo),
            "lostAcknowledgedMutations": 0,
            "connectionRecoveryMs": 1000 if connection else None,
            "unknownOutcomeObserved": unknown,
            "automaticReplayObserved": False,
            "manualReconciliationReceiptSha256": H("f") if unknown else None,
            "singleWritablePrimary": True,
            "formerPrimaryFenced": True,
            "leaseInvariantPreserved": True,
            "projectLockInvariantPreserved": True,
            "ledgerInvariantPreserved": True,
            "backupChecksumVerified": name == "checksum-full-backup" or restore,
            "restoreVerifyOnlyPassed": name == "checksum-full-backup" or restore,
            "isolatedRestoreObserved": restore,
            "pitrBoundaryVerified": pitr,
            "dbccCheckdbClean": checkdb,
            "encryptionRecoveryVerified": encryption,
            "failbackResynchronized": failback,
            "operationReceiptSha256": H("1"),
            "cleanupReceiptSha256": H("2"),
        })
    faults = []
    for name, (alert_id, severity, minimum) in contract.ALERTS.items():
        fault_start, fault_end = times(max(600, minimum))
        faults.append({
            "id": name,
            "alertId": alert_id,
            "severity": severity,
            "minimumObservedForSeconds": minimum,
            "injectedAtUtc": fault_start,
            "completedAtUtc": fault_end,
            "alertObserved": True,
            "notificationObserved": True,
            "canonicalResourcesMutated": False,
            "backendReceiptSha256": H("3"),
            "notificationReceiptSha256": H("4"),
        })
    return {
        "schema": contract.EVIDENCE_SCHEMA,
        "generatedAtUtc": end,
        "binding": {
            "targetEnvironmentSha256": EXPECT.target_environment_sha256,
            "providerControlPlaneSha256": EXPECT.provider_control_plane_sha256,
            "sqlEndpointSha256": EXPECT.sql_endpoint_sha256,
            "databaseGuid": EXPECT.database_guid,
            "sourceCommit": EXPECT.source_commit,
            "changeIdSha256": EXPECT.change_id_sha256,
            "schemaBundleSha256": EXPECT.schema_bundle_sha256,
            "runtimePrincipalPolicySha256": EXPECT.runtime_principal_policy_sha256,
            "haPolicySha256": EXPECT.ha_policy_sha256,
            "backupPitrPolicySha256": EXPECT.backup_pitr_policy_sha256,
            "encryptionRecoveryPolicySha256": EXPECT.encryption_recovery_policy_sha256,
            "releasedImageDigest": EXPECT.released_image_digest,
            "livePolicySha256": contract.file_sha(root / contract.POLICY_PATH),
            "engineFamily": "sql-server",
            "engineVersion": "16.0.4215.2",
            "databaseCompatibilityLevel": 160,
        },
        "topology": {
            "providerMode": "sql-server-availability-group",
            "observedAtUtc": end,
            "writablePrimaryCount": 1,
            "healthyReplicaCount": 2,
            "failureDomainCount": 2,
            "primaryRoleEpoch": 7,
            "primaryReplicaSha256": H("b"),
            "databaseState": "ONLINE",
            "recoveryModel": "FULL",
            "pageVerify": "CHECKSUM",
            "encryptedTransport": True,
            "certificateValidated": True,
            "backupEncryptionEnabled": True,
            "primaryFenced": True,
            "replicas": replicas,
        },
        "scenarios": scenarios,
        "alerting": {
            "backendIdentitySha256": H("5"),
            "ruleSetSha256": H("6"),
            "engineHealthReceiptSha256": H("7"),
            "notificationRouteIdentitySha256": H("8"),
            "faults": faults,
        },
        "custody": {
            "producerIdentitySha256": H("9"),
            "approverIdentitySha256": H("a"),
            "approvalReceiptSha256": H("b"),
            "protectedArtifactUriSha256": H("c"),
            "retentionDays": 365,
            "repositoryFixture": False,
            "liveSql": True,
            "protectedExternalRunner": True,
            "backupRestoreIsolationConfirmed": True,
        },
        "limitations": contract.LIMITATIONS,
    }


class ContractTests(unittest.TestCase):
    def make_root(self):
        temporary = tempfile.TemporaryDirectory()
        root = Path(temporary.name)
        for relative in FILES:
            target = root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(ROOT / relative, target)
        return temporary, root

    def policy_mutation(self, mutate, pattern: str) -> None:
        temporary, root = self.make_root()
        with temporary:
            path = root / contract.POLICY_PATH
            policy = json.loads(path.read_text(encoding="utf-8"))
            mutate(policy)
            path.write_text(json.dumps(policy, indent=2) + "\n", encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, pattern):
                contract.validate_repository(root)

    def evidence_mutation(self, mutate, pattern: str) -> None:
        temporary, root = self.make_root()
        with temporary:
            evidence = fixture(root)
            mutate(evidence)
            with self.assertRaisesRegex(ValueError, pattern):
                contract.validate_evidence_document(evidence, EXPECT, root)

    def test_repository_contract(self):
        contract.validate_repository(ROOT)

    def test_valid_live_evidence(self):
        contract.validate_evidence_document(fixture(ROOT), EXPECT, ROOT)

    def test_policy_schema(self):
        self.policy_mutation(lambda p: p.update(schema="v0"), "policy schema")

    def test_policy_provider_removed(self):
        self.policy_mutation(lambda p: p["providerModes"].pop(), "provider modes")

    def test_policy_binding_disabled(self):
        self.policy_mutation(lambda p: p["binding"].update(haPolicyDigestRequired=False), "binding requirement")

    def test_policy_weakens_replica_count(self):
        self.policy_mutation(lambda p: p["steadyState"].update(minimumHealthyReplicas=1), "steady-state")

    def test_policy_relaxes_planned_rpo(self):
        self.policy_mutation(lambda p: p["objectives"].update(plannedFailoverMaximumRpoMs=1), "recovery objectives")

    def test_policy_removes_scenario(self):
        self.policy_mutation(lambda p: p["requiredScenarios"].pop(), "scenarios")

    def test_policy_disables_unknown_outcome(self):
        self.policy_mutation(lambda p: p["requiredScenarios"][3].update(unknownOutcomeRequired=False), "scenarios")

    def test_policy_removes_alert(self):
        self.policy_mutation(lambda p: p["alerting"]["requiredFaults"].pop(), "alert faults")

    def test_policy_allows_fixture(self):
        self.policy_mutation(lambda p: p["custody"].update(repositoryFixtureMaySatisfyProductionAcceptance=True), "custody")

    def test_extra_evidence_key(self):
        self.evidence_mutation(lambda e: e.update(extra=True), "keys differ")

    def test_binding_mismatch(self):
        self.evidence_mutation(lambda e: e["binding"].update(sqlEndpointSha256=H("f")), "expectation")

    def test_database_guid_mismatch(self):
        self.evidence_mutation(lambda e: e["binding"].update(databaseGuid="22222222-2222-4222-8222-222222222222"), "GUID expectation")

    def test_live_policy_digest_mismatch(self):
        self.evidence_mutation(lambda e: e["binding"].update(livePolicySha256=H("f")), "live policy digest")

    def test_unpinned_image(self):
        self.evidence_mutation(lambda e: e["binding"].update(releasedImageDigest="registry.example/agent:latest"), "digest-pinned")

    def test_old_compatibility_level(self):
        self.evidence_mutation(lambda e: e["binding"].update(databaseCompatibilityLevel=150), "compatibility")

    def test_multiple_writable_primaries(self):
        self.evidence_mutation(lambda e: e["topology"].update(writablePrimaryCount=2), "single writable primary")

    def test_one_replica(self):
        self.evidence_mutation(lambda e: (e["topology"]["replicas"].pop(), e["topology"].update(healthyReplicaCount=1)), "healthy replica count")

    def test_single_failure_domain(self):
        self.evidence_mutation(lambda e: e["topology"]["replicas"][1].update(failureDomainSha256=e["topology"]["replicas"][0]["failureDomainSha256"]), "failure domains")

    def test_two_primary_roles(self):
        self.evidence_mutation(lambda e: e["topology"]["replicas"][1].update(role="primary"), "one named primary")

    def test_simple_recovery_model(self):
        self.evidence_mutation(lambda e: e["topology"].update(recoveryModel="SIMPLE"), "protection state")

    def test_page_checksum_disabled(self):
        self.evidence_mutation(lambda e: e["topology"].update(pageVerify="NONE"), "protection state")

    def test_certificate_not_validated(self):
        self.evidence_mutation(lambda e: e["topology"].update(certificateValidated=False), "topology protections")

    def test_backup_encryption_disabled(self):
        self.evidence_mutation(lambda e: e["topology"].update(backupEncryptionEnabled=False), "topology protections")

    def test_missing_scenario(self):
        self.evidence_mutation(lambda e: e["scenarios"].pop(), "scenario set")

    def test_planned_rto_breach(self):
        self.evidence_mutation(lambda e: e["scenarios"][0].update(observedRtoMs=120001), "RTO")

    def test_planned_rpo_breach(self):
        self.evidence_mutation(lambda e: e["scenarios"][0].update(observedRpoMs=1), "RPO")

    def test_acknowledged_mutation_loss(self):
        self.evidence_mutation(lambda e: e["scenarios"][1].update(lostAcknowledgedMutations=1), "conservation")

    def test_connection_not_recovered(self):
        self.evidence_mutation(lambda e: e["scenarios"][1].update(connectionRecoveryMs=None), "connection recovery")

    def test_automatic_replay(self):
        self.evidence_mutation(lambda e: e["scenarios"][3].update(automaticReplayObserved=True), "no automatic replay")

    def test_unknown_outcome_suppressed(self):
        self.evidence_mutation(lambda e: e["scenarios"][3].update(unknownOutcomeObserved=False), "unknown-outcome")

    def test_reconciliation_receipt_missing(self):
        self.evidence_mutation(lambda e: e["scenarios"][3].update(manualReconciliationReceiptSha256=None), "reconciliation receipt")

    def test_lease_invariant_lost(self):
        self.evidence_mutation(lambda e: e["scenarios"][5].update(leaseInvariantPreserved=False), "fail-closed invariants")

    def test_ledger_invariant_lost(self):
        self.evidence_mutation(lambda e: e["scenarios"][5].update(ledgerInvariantPreserved=False), "fail-closed invariants")


    def test_backup_checksum_not_verified(self):
        self.evidence_mutation(lambda e: e["scenarios"][7].update(backupChecksumVerified=False), "backup checksum expectation")

    def test_isolated_restore_not_observed(self):
        self.evidence_mutation(lambda e: e["scenarios"][8].update(isolatedRestoreObserved=False), "isolated restore expectation")

    def test_pitr_boundary_not_verified(self):
        self.evidence_mutation(lambda e: e["scenarios"][9].update(pitrBoundaryVerified=False), "PITR expectation")

    def test_checkdb_not_clean(self):
        self.evidence_mutation(lambda e: e["scenarios"][10].update(dbccCheckdbClean=False), "CHECKDB expectation")

    def test_encryption_recovery_not_verified(self):
        self.evidence_mutation(lambda e: e["scenarios"][11].update(encryptionRecoveryVerified=False), "encryption recovery expectation")

    def test_failback_not_resynchronized(self):
        self.evidence_mutation(lambda e: e["scenarios"][6].update(failbackResynchronized=False), "failback expectation")

    def test_failover_without_role_change(self):
        self.evidence_mutation(lambda e: e["scenarios"][0].update(afterPrimarySha256=e["scenarios"][0]["beforePrimarySha256"]), "role change")

    def test_missing_alert_fault(self):
        self.evidence_mutation(lambda e: e["alerting"]["faults"].pop(), "alert fault set")

    def test_alert_not_observed(self):
        self.evidence_mutation(lambda e: e["alerting"]["faults"][0].update(alertObserved=False), "observation")

    def test_notification_not_observed(self):
        self.evidence_mutation(lambda e: e["alerting"]["faults"][0].update(notificationObserved=False), "observation")

    def test_fault_mutates_canonical_resources(self):
        self.evidence_mutation(lambda e: e["alerting"]["faults"][0].update(canonicalResourcesMutated=True), "observation")

    def test_self_approval(self):
        self.evidence_mutation(lambda e: e["custody"].update(approverIdentitySha256=e["custody"]["producerIdentitySha256"]), "independent")

    def test_repository_fixture(self):
        self.evidence_mutation(lambda e: e["custody"].update(repositoryFixture=True), "custody environment")

    def test_restore_not_isolated(self):
        self.evidence_mutation(lambda e: e["custody"].update(backupRestoreIsolationConfirmed=False), "custody environment")

    def test_sensitive_endpoint_field(self):
        self.evidence_mutation(lambda e: e["binding"].update(endpoint="sql.example"), "forbidden sensitive field")

    def test_exact_sidecar_and_extra_file(self):
        temporary, root = self.make_root()
        with temporary:
            directory = root / "outside-evidence"
            directory.mkdir()
            data = (json.dumps(fixture(root), sort_keys=True, separators=(",", ":")) + "\n").encode()
            (directory / contract.EVIDENCE_NAME).write_bytes(data)
            (directory / contract.SIDECAR_NAME).write_bytes(
                f"{hashlib.sha256(data).hexdigest()}  {contract.EVIDENCE_NAME}\n".encode()
            )
            contract.validate_evidence_directory(directory, EXPECT, root)
            (directory / "extra").write_text("x", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "contain only"):
                contract.validate_evidence_directory(directory, EXPECT, root)

    def test_duplicate_json_key(self):
        with self.assertRaisesRegex(ValueError, "duplicate"):
            contract.parse('{"schema":"a","schema":"b"}', "evidence")


if __name__ == "__main__":
    unittest.main()
