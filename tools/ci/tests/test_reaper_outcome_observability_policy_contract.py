from __future__ import annotations
import importlib.util
import json
import shutil
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_reaper_outcome_observability_policy.py"
SPEC = importlib.util.spec_from_file_location("reaper_outcome_observability", VALIDATOR)
assert SPEC is not None and SPEC.loader is not None
contract = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(contract)

class ReaperOutcomeObservabilityPolicyTests(unittest.TestCase):
    files = (
        "deploy/observability/reaper-outcome-alert-policy.json",
        "deploy/observability/README.md",
        "docs/operations-runbook.md",
        "docs/production-deployment.md",
        "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
        "src/CodingAgent.Api/CommandApprovals/CommandApprovalExpiryReaper.cs",
        "src/CodingAgent.Api/CommitRetention/RetainedGitReferenceReaper.cs",
        "src/CodingAgent.Infrastructure/Workspaces/DeveloperSessionWorkspaceCleanup.cs",
        "src/CodingAgent.Api/Jobs/DeveloperSessionCleanupReaper.cs",
        "tests/CodingAgent.IntegrationTests/ObservabilityTests.cs",
        "tests/CodingAgent.IntegrationTests/CommandApprovalExpiryReaperTests.cs",
        "tests/CodingAgent.IntegrationTests/RetainedGitReferenceReaperTests.cs",
        "tests/CodingAgent.UnitTests/DeveloperSessionWorkspaceCleanupTests.cs",
        "tests/CodingAgent.IntegrationTests/DeveloperSessionCleanupMetricExportTests.cs",
        ".github/workflows/production-ci.yml",
        ".github/workflows/release-image.yml",
    )

    def fixture(self, root: Path) -> None:
        for relative in self.files:
            target=root/relative; target.parent.mkdir(parents=True,exist_ok=True)
            shutil.copyfile(ROOT/relative,target)

    @staticmethod
    def policy(root: Path) -> dict:
        return json.loads((root/contract.POLICY_PATH).read_text(encoding="utf-8"))

    @staticmethod
    def save(root: Path, value: dict) -> None:
        (root/contract.POLICY_PATH).write_text(json.dumps(value,indent=2)+"\n",encoding="utf-8",newline="\n")

    def reject_policy(self, mutation, message: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory); self.fixture(root); value=self.policy(root); mutation(value); self.save(root,value)
            with self.assertRaisesRegex(ValueError,message): contract.validate(root)

    def replace_and_reject(self, relative: str, old: str, new: str, message: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory); self.fixture(root); path=root/relative; source=path.read_text(encoding="utf-8")
            self.assertEqual(1,source.count(old)); path.write_text(source.replace(old,new),encoding="utf-8",newline="\n")
            with self.assertRaisesRegex(ValueError,message): contract.validate(root)

    def replace_lifecycle_and_reject(self, method: str, old: str, new: str, message: str) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory); self.fixture(root); path=root/contract.DEVELOPER_TEST_PATH; source=path.read_text(encoding="utf-8")
            body=contract.lifecycle_body(source,method,"mutation fixture")
            self.assertEqual(1,body.count(old)); self.assertEqual(1,source.count(body))
            path.write_text(source.replace(body,body.replace(old,new)),encoding="utf-8",newline="\n")
            with self.assertRaisesRegex(ValueError,message): contract.validate(root)

    def test_repository_contract(self) -> None:
        contract.validate(ROOT)

    def test_rejects_outcome_drift(self) -> None:
        self.reject_policy(lambda p:p["dimensions"]["commitRetentionOutcome"].pop(),"dimensions")

    def test_rejects_unreviewed_sql_error(self) -> None:
        self.reject_policy(lambda p:p["dimensions"]["commandApprovalSqlErrorNumber"].append(1205),"dimensions")

    def test_rejects_dynamic_attribute(self) -> None:
        self.reject_policy(lambda p:p["instruments"][1]["allowedAttributes"].append("retention"),"commit-retention attributes")

    def test_rejects_noncritical_alert(self) -> None:
        self.reject_policy(lambda p:p["alerts"][2].update(severity="warning"),"commit-retention-manual-recovery")

    def test_rejects_missing_telemetry_as_healthy(self) -> None:
        self.reject_policy(lambda p:p["pipeline"].update(silenceDisposition="healthy"),"pipeline")

    def test_rejects_command_approval_wrapper_bypass(self) -> None:
        self.replace_and_reject(contract.APPROVAL_REAPER_PATH,"TryRecordCommandApprovalExpiryReaperOutcome(outcome, sqlErrorNumber)","CommandApprovalExpiryReaper.Add(1)","command-approval reaper")

    def test_rejects_hostile_listener_regression_removal(self) -> None:
        self.replace_and_reject(contract.APPROVAL_TEST_PATH,"HostileMetricListenerCannotStopRemainingCandidates","MetricListenerCanStopCandidates","hostile-listener regression")

    def test_rejects_retained_reference_hostile_listener_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.RETENTION_TEST_PATH,
            "HostileMetricListenerCannotStopLaterCandidatesOrAlterDurableResults",
            "MetricListenerCanStopRetainedReferenceCandidates",
            "commit-retention hostile-listener batch-continuation regression",
        )

    def test_rejects_developer_session_cleanup_public_instrument(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            "private static readonly ObservableCounter<long> DeveloperSessionCleanupReaper",
            "public static readonly ObservableCounter<long> DeveloperSessionCleanupReaper",
            "developer-session cleanup failure-isolated diagnostics contract",
        )

    def test_rejects_developer_session_cleanup_wrapper_bypass(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_CLEANUP_PATH,
            'TryRecordDeveloperSessionCleanupAttempt("deleted")',
            "DeveloperSessionCleanupAttempts.Add(1)",
            "developer-session cleanup call sites",
        )

    def test_rejects_developer_session_cleanup_runtime_outcome_allowlist_drift(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"pending-record-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingRecordReadFailed, 1)',
            '"dynamic-failure" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingRecordReadFailed, 1)',
            "developer-session cleanup reaper outcome allowlist",
        )

    def test_rejects_developer_session_cleanup_hostile_listener_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_TEST_PATH,
            "ReapAsync_HostileReaperMetricObserverCannotStopLaterCandidatesOrAlterDurableResults",
            "MetricObserverCanStopDeveloperSessionCleanupCandidates",
            "developer-session cleanup hostile-listener batch-continuation regression",
        )

    def test_rejects_production_ci_gate_removal(self) -> None:
        self.replace_and_reject(".github/workflows/production-ci.yml",contract.COMMAND,"python3 -c \"print('skip')\"","production-ci")

    def test_rejects_release_gate_removal(self) -> None:
        self.replace_and_reject(".github/workflows/release-image.yml",contract.COMMAND,"python3 -c \"print('skip')\"","release-image")

    def test_rejects_immediate_cleanup_attempt_synchronous_instrument(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static readonly ObservableCounter<long> DeveloperSessionCleanupAttempts',
            'private static readonly Counter<long> DeveloperSessionCleanupAttempts',
            'failure-isolated diagnostics contract',
        )

    def test_rejects_immediate_cleanup_quarantine_synchronous_instrument(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static readonly ObservableCounter<long> DeveloperSessionCleanupQuarantined',
            'private static readonly Counter<long> DeveloperSessionCleanupQuarantined',
            'failure-isolated diagnostics contract',
        )

    def test_rejects_immediate_cleanup_attempt_public_instrument(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static readonly ObservableCounter<long> DeveloperSessionCleanupAttempts',
            'public static readonly ObservableCounter<long> DeveloperSessionCleanupAttempts',
            'failure-isolated diagnostics contract',
        )

    def test_rejects_immediate_cleanup_quarantine_public_instrument(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static readonly ObservableCounter<long> DeveloperSessionCleanupQuarantined',
            'public static readonly ObservableCounter<long> DeveloperSessionCleanupQuarantined',
            'failure-isolated diagnostics contract',
        )

    def test_rejects_immediate_cleanup_attempt_recorder_listener_dispatch(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"deleted" => TryAdjustNonNegative(ref _developerSessionCleanupDeleted, 1)',
            '"deleted" => DispatchMeasurementListener()',
            'atomic recorder and typed read-only',
        )

    def test_rejects_immediate_cleanup_quarantine_recorder_task_dispatch(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '? TryAdjustNonNegative(ref _developerSessionCleanupQuarantinedRenamed, 1)',
            '? Task.Run(() => TryAdjustNonNegative(ref _developerSessionCleanupQuarantinedRenamed, 1)).Result',
            'atomic recorder and typed read-only',
        )

    def test_rejects_immediate_cleanup_attempt_nonatomic_increment(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"retry" => TryAdjustNonNegative(ref _developerSessionCleanupRetry, 1)',
            '"retry" => ++_developerSessionCleanupRetry > 0',
            'atomic recorder and typed read-only',
        )

    def test_rejects_immediate_cleanup_quarantine_collection_reset(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'Volatile.Read(ref _developerSessionCleanupQuarantinedOriginal)',
            'Interlocked.Exchange(ref _developerSessionCleanupQuarantinedOriginal, 0)',
            'atomic recorder and typed read-only',
        )

    def test_rejects_immediate_cleanup_renamed_string_tag(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'new KeyValuePair<string, object?>("renamed", false)',
            'new KeyValuePair<string, object?>("renamed", "false")',
            'atomic recorder and typed read-only',
        )

    def test_rejects_immediate_cleanup_attempt_dynamic_outcome(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"deleted" => TryAdjustNonNegative(ref _developerSessionCleanupDeleted, 1)',
            '"dynamic" => TryAdjustNonNegative(ref _developerSessionCleanupDeleted, 1)',
            'atomic recorder and typed read-only',
        )

    def test_rejects_immediate_cleanup_attempt_missing_retry_series(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'new(Volatile.Read(ref _developerSessionCleanupRetry),\n            new KeyValuePair<string, object?>("outcome", "retry"))',
            'new(0, new KeyValuePair<string, object?>("outcome", "dynamic"))',
            'atomic recorder and typed read-only',
        )

    def test_rejects_immediate_cleanup_blocking_lifecycle_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_TEST_PATH,
            'CleanupAsync_BlockingObserverCannotDelayDeletionOrCustodyHandoff',
            'CleanupMayBlockOnObserver',
            'observer lifecycle regression',
        )

    def test_rejects_immediate_cleanup_observer_unreleased_assertion_removal(self) -> None:
        self.replace_lifecycle_and_reject(
            "CleanupAsync_BlockingObserverCannotDelayDeletionOrCustodyHandoff",
            'Assert.False(releaseObserver.IsSet)',
            'Assert.True(true)',
            'observer lifecycle regression',
        )

    def test_rejects_immediate_cleanup_fresh_reaper_recovery_assertion_removal(self) -> None:
        self.replace_lifecycle_and_reject(
            "CleanupAsync_BlockingObserverCannotDelayDeletionOrCustodyHandoff",
            'await CreateSut().ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))',
            'new DeveloperSessionCleanupSweepResult(0, 1, 0, 0)',
            'observer lifecycle regression',
        )

    def test_rejects_immediate_cleanup_sdk_cumulative_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_SDK_TEST_PATH,
            'CleanupCounter_OpenTelemetrySdkExportsTwoTypedCumulativeLongSumSeries',
            'CleanupExportWithoutVerification',
            'typed cumulative SDK regression',
        )

    def test_rejects_immediate_cleanup_sdk_boolean_assertion_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_SDK_TEST_PATH,
            'Assert.IsType<bool>(tag.Value)',
            'Assert.IsType<string>(tag.Value)',
            'typed cumulative SDK regression',
        )

    def test_rejects_reaper_custody_reaper_synchronous_instrument(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static readonly ObservableCounter<long> DeveloperSessionCleanupReaper',
            'private static readonly Counter<long> DeveloperSessionCleanupReaper',
            'failure-isolated diagnostics contract',
        )

    def test_rejects_reaper_custody_custody_synchronous_instrument(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static readonly ObservableCounter<long> DeveloperSessionCleanupCustodyIntegrity',
            'private static readonly Counter<long> DeveloperSessionCleanupCustodyIntegrity',
            'failure-isolated diagnostics contract',
        )

    def test_rejects_reaper_custody_custody_public_instrument(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static readonly ObservableCounter<long> DeveloperSessionCleanupCustodyIntegrity',
            'public static readonly ObservableCounter<long> DeveloperSessionCleanupCustodyIntegrity',
            'failure-isolated diagnostics contract',
        )

    def test_rejects_reaper_custody_reaper_callback_dispatch(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"deleted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperDeleted, 1)',
            '"deleted" => InvokeObserverThenIncrement()',
            'reaper outcome allowlist',
        )

    def test_rejects_reaper_custody_reaper_nonatomic_increment(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"deleted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperDeleted, 1)',
            '"deleted" => ++_developerSessionCleanupReaperDeleted > 0',
            'reaper outcome allowlist',
        )

    def test_rejects_reaper_custody_reaper_misrouted_series(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"deleted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperDeleted, 1)',
            '"deleted" => TryAdjustNonNegative(ref _developerSessionCleanupRetry, 1)',
            'reaper outcome allowlist',
        )

    def test_rejects_reaper_custody_reaper_destructive_collection(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'Volatile.Read(ref _developerSessionCleanupReaperDeleted)',
            'Interlocked.Exchange(ref _developerSessionCleanupReaperDeleted, 0)',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_reaper_nonzero_initial_total(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static long _developerSessionCleanupReaperDeleted;',
            'private static long _developerSessionCleanupReaperDeleted = 1;',
            'reaper custody fixed zero-initialized atomic fields',
        )

    def test_rejects_reaper_custody_reaper_dynamic_collection_dimension(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'new(Volatile.Read(ref _developerSessionCleanupReaperDeleted),\n            new KeyValuePair<string, object?>("outcome", "deleted"))',
            'new(Volatile.Read(ref _developerSessionCleanupReaperDeleted),\n            new KeyValuePair<string, object?>("outcome", Environment.MachineName))',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_custody_callback_dispatch(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"checksum-invalid" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid, 1)',
            '"checksum-invalid" => InvokeObserverThenIncrement()',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_custody_nonatomic_increment(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"checksum-invalid" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid, 1)',
            '"checksum-invalid" => ++_developerSessionCleanupCustodyIntegrityChecksumInvalid > 0',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_custody_misrouted_series(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '"checksum-invalid" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid, 1)',
            '"checksum-invalid" => TryAdjustNonNegative(ref _developerSessionCleanupRetry, 1)',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_custody_destructive_collection(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'Volatile.Read(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid)',
            'Interlocked.Exchange(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid, 0)',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_custody_nonzero_initial_total(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'private static long _developerSessionCleanupCustodyIntegrityChecksumInvalid;',
            'private static long _developerSessionCleanupCustodyIntegrityChecksumInvalid = 1;',
            'reaper custody fixed zero-initialized atomic fields',
        )

    def test_rejects_reaper_custody_custody_dynamic_collection_dimension(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            'new(Volatile.Read(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid),\n            new KeyValuePair<string, object?>("outcome", "checksum-invalid"))',
            'new(Volatile.Read(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid),\n            new KeyValuePair<string, object?>("outcome", Environment.MachineName))',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_reaper_unknown_outcome_accepted(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '    public static bool TryRecordDeveloperSessionCleanupReaperOutcome(string outcome) => outcome switch\n    {\n        "claim-lost" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimLost, 1),\n        "deleted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperDeleted, 1),\n        "exhausted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperExhausted, 1),\n        "retry" => TryAdjustNonNegative(ref _developerSessionCleanupReaperRetry, 1),\n        "invalid" => TryAdjustNonNegative(ref _developerSessionCleanupReaperInvalid, 1),\n        "invalid-quarantine" => TryAdjustNonNegative(ref _developerSessionCleanupReaperInvalidQuarantine, 1),\n        "quarantine-disappeared" => TryAdjustNonNegative(ref _developerSessionCleanupReaperQuarantineDisappeared, 1),\n        "reconciled" => TryAdjustNonNegative(ref _developerSessionCleanupReaperReconciled, 1),\n        "quarantine-reconcile-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperQuarantineReconcileFailed, 1),\n        "stale-recovery-metadata-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleRecoveryMetadataFailed, 1),\n        "stale-prepared-delete-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStalePreparedDeleteFailed, 1),\n        "stale-claim-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimRace, 1),\n        "stale-claim-transition-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimTransitionFailed, 1),\n        "claim-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimRace, 1),\n        "claim-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimMoveFailed, 1),\n        "settlement-conflict" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementConflict, 1),\n        "settlement-prepare-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementPrepareFailed, 1),\n        "settlement-publish-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementPublishFailed, 1),\n        "settlement-destination-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementDestinationReadFailed, 1),\n        "settlement-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementMoveFailed, 1),\n        "settlement-timestamp-refresh-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementTimestampRefreshFailed, 1),\n        "settlement-claim-lost" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementClaimLost, 1),\n        "pending-record-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingRecordReadRace, 1),\n        "pending-record-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingRecordReadFailed, 1),\n        "stale-claim-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimReadRace, 1),\n        "stale-claim-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimReadFailed, 1),\n        "stale-destination-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleDestinationReadRace, 1),\n        "stale-destination-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleDestinationReadFailed, 1),\n        "pending-scan-enumeration-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingScanEnumerationFailed, 1),\n        "administrative-scan-enumeration-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanEnumerationFailed, 1),\n        "administrative-scan-cursor-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanCursorReadFailed, 1),\n        "administrative-scan-cursor-write-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanCursorWriteFailed, 1),\n        "scan-cursor-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperScanCursorReadFailed, 1),\n        "scan-cursor-write-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperScanCursorWriteFailed, 1),\n        "corrupt-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorruptMoveFailed, 1),\n        "corrupt" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorrupt, 1),\n        "corrupt-claim" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorruptClaim, 1),\n        "reaper-lease-unavailable" => TryAdjustNonNegative(ref _developerSessionCleanupReaperReaperLeaseUnavailable, 1),\n        "sweep-error" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSweepError, 1),\n        _ => false\n    };',
            '    public static bool TryRecordDeveloperSessionCleanupReaperOutcome(string outcome) => outcome switch\n    {\n        "claim-lost" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimLost, 1),\n        "deleted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperDeleted, 1),\n        "exhausted" => TryAdjustNonNegative(ref _developerSessionCleanupReaperExhausted, 1),\n        "retry" => TryAdjustNonNegative(ref _developerSessionCleanupReaperRetry, 1),\n        "invalid" => TryAdjustNonNegative(ref _developerSessionCleanupReaperInvalid, 1),\n        "invalid-quarantine" => TryAdjustNonNegative(ref _developerSessionCleanupReaperInvalidQuarantine, 1),\n        "quarantine-disappeared" => TryAdjustNonNegative(ref _developerSessionCleanupReaperQuarantineDisappeared, 1),\n        "reconciled" => TryAdjustNonNegative(ref _developerSessionCleanupReaperReconciled, 1),\n        "quarantine-reconcile-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperQuarantineReconcileFailed, 1),\n        "stale-recovery-metadata-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleRecoveryMetadataFailed, 1),\n        "stale-prepared-delete-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStalePreparedDeleteFailed, 1),\n        "stale-claim-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimRace, 1),\n        "stale-claim-transition-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimTransitionFailed, 1),\n        "claim-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimRace, 1),\n        "claim-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperClaimMoveFailed, 1),\n        "settlement-conflict" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementConflict, 1),\n        "settlement-prepare-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementPrepareFailed, 1),\n        "settlement-publish-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementPublishFailed, 1),\n        "settlement-destination-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementDestinationReadFailed, 1),\n        "settlement-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementMoveFailed, 1),\n        "settlement-timestamp-refresh-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementTimestampRefreshFailed, 1),\n        "settlement-claim-lost" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSettlementClaimLost, 1),\n        "pending-record-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingRecordReadRace, 1),\n        "pending-record-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingRecordReadFailed, 1),\n        "stale-claim-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimReadRace, 1),\n        "stale-claim-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleClaimReadFailed, 1),\n        "stale-destination-read-race" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleDestinationReadRace, 1),\n        "stale-destination-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperStaleDestinationReadFailed, 1),\n        "pending-scan-enumeration-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperPendingScanEnumerationFailed, 1),\n        "administrative-scan-enumeration-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanEnumerationFailed, 1),\n        "administrative-scan-cursor-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanCursorReadFailed, 1),\n        "administrative-scan-cursor-write-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperAdministrativeScanCursorWriteFailed, 1),\n        "scan-cursor-read-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperScanCursorReadFailed, 1),\n        "scan-cursor-write-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperScanCursorWriteFailed, 1),\n        "corrupt-move-failed" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorruptMoveFailed, 1),\n        "corrupt" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorrupt, 1),\n        "corrupt-claim" => TryAdjustNonNegative(ref _developerSessionCleanupReaperCorruptClaim, 1),\n        "reaper-lease-unavailable" => TryAdjustNonNegative(ref _developerSessionCleanupReaperReaperLeaseUnavailable, 1),\n        "sweep-error" => TryAdjustNonNegative(ref _developerSessionCleanupReaperSweepError, 1),\n        _ => true\n    };',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_custody_unknown_outcome_accepted(self) -> None:
        self.replace_and_reject(
            contract.DIAGNOSTICS_PATH,
            '    public static bool TryRecordDeveloperSessionCleanupCustodyIntegrity(string outcome) => outcome switch\n    {\n        "legacy-read" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityLegacyRead, 1),\n        "checksum-invalid" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid, 1),\n        "unsupported-schema" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityUnsupportedSchema, 1),\n        _ => false\n    };',
            '    public static bool TryRecordDeveloperSessionCleanupCustodyIntegrity(string outcome) => outcome switch\n    {\n        "legacy-read" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityLegacyRead, 1),\n        "checksum-invalid" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityChecksumInvalid, 1),\n        "unsupported-schema" => TryAdjustNonNegative(ref _developerSessionCleanupCustodyIntegrityUnsupportedSchema, 1),\n        _ => true\n    };',
            'reaper custody atomic recorder',
        )

    def test_rejects_reaper_custody_lifecycle_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_TEST_PATH,
            'ReapAsync_BlockingObserverCannotDelayDispositionCandidatesOrRelease',
            'RemovedReaperCustodyRegression',
            'reaper custody observer lifecycle regression',
        )

    def test_rejects_reaper_custody_invalid_workspace_delete_guard_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_TEST_PATH,
            'Assert.DoesNotContain(first.WorkspacePath, deletedPaths)',
            'RemovedReaperCustodyRegression',
            'reaper custody observer lifecycle regression',
        )

    def test_rejects_reaper_custody_corrupt_status_guard_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_TEST_PATH,
            'Assert.Equal(invalid ? 1 : 0, status.CorruptRecords)',
            'RemovedReaperCustodyRegression',
            'reaper custody observer lifecycle regression',
        )

    def test_rejects_reaper_custody_gate_reuse_guard_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_TEST_PATH,
            'await sut.ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))',
            'RemovedReaperCustodyRegression',
            'reaper custody observer lifecycle regression',
        )

    def test_rejects_reaper_custody_all_outcome_hostile_recorder_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_TEST_PATH,
            'ReaperCounter_EveryRecorderRemainsIndependentOfHostileCollection',
            'RemovedReaperCustodyRegression',
            'reaper custody observer lifecycle regression',
        )

    def test_rejects_reaper_custody_sdk_finite_series_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_SDK_TEST_PATH,
            'Assert.Equal(dimensions.Length, snapshot.Points.Count)',
            'RemovedSdkRegression',
            'reaper custody cumulative SDK regression',
        )

    def test_rejects_reaper_custody_sdk_custody_recording_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_SDK_TEST_PATH,
            'AgentDiagnostics.TryRecordDeveloperSessionCleanupCustodyIntegrity(dimensions[index])',
            'RemovedSdkRegression',
            'reaper custody cumulative SDK regression',
        )

    def test_rejects_reaper_custody_sdk_regression_removal(self) -> None:
        self.replace_and_reject(
            contract.DEVELOPER_SDK_TEST_PATH,
            'ReaperCounter_OpenTelemetrySdkExportsAllFiniteCumulativeLongSumSeries',
            'RemovedSdkRegression',
            'reaper custody cumulative SDK regression',
        )

    def test_rejects_reaper_custody_observer_unreleased_assertion_removal(self) -> None:
        self.replace_lifecycle_and_reject(
            "ReapAsync_BlockingObserverCannotDelayDispositionCandidatesOrRelease",
            'Assert.False(releaseObserver.IsSet)',
            "RemovedReaperLifecycleAssertion",
            "reaper custody observer lifecycle regression",
        )

    def test_rejects_reaper_custody_fresh_cleaner_recovery_assertion_removal(self) -> None:
        self.replace_lifecycle_and_reject(
            "ReapAsync_BlockingObserverCannotDelayDispositionCandidatesOrRelease",
            'var recovered = await CreateSut().ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))',
            "RemovedReaperLifecycleAssertion",
            "reaper custody observer lifecycle regression",
        )

if __name__ == "__main__": unittest.main()
