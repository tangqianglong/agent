from __future__ import annotations

import shutil
import stat
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/ci"))
import validate_operator_tls_diagnostic_fault_policy as contract

RUNTIME = "src/CodingAgent.Api/Security/AgentOperatorTlsMaterialProvider.cs"
METRICS = "src/CodingAgent.Api/Observability/AgentOperatorTlsRotationMetrics.cs"
TESTS = "tests/CodingAgent.IntegrationTests/OperatorTlsDiagnosticFaultTests.cs"
ISOLATION_TESTS = "tests/CodingAgent.IntegrationTests/OperatorTlsMetricIsolationTests.cs"
LOG_DISPATCHER = "src/CodingAgent.Api/Observability/AgentOperatorTlsLogDispatcher.cs"
LOG_TESTS = "tests/CodingAgent.IntegrationTests/OperatorTlsLogIsolationTests.cs"
OLD_TESTS = "tests/CodingAgent.IntegrationTests/AgentOperatorTlsRotationTests.cs"


class OperatorTlsDiagnosticFaultContractTests(unittest.TestCase):
    def fixture(self, root):
        for relative in (*contract.REVIEWED, contract.DOC):
            path = root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, path)
        contract.validate(root)

    def test_repository_policy(self):
        contract.validate(ROOT)

    def test_comment_only_edit_is_allowed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / RUNTIME
            path.write_text("// harmless comment\n" + path.read_text(encoding="utf-8-sig"), encoding="utf-8")
            contract.validate(root)

    def test_missing_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).rename(root / "saved.cs")
            with self.assertRaisesRegex(ValueError, "operator TLS diagnostic fault"):
                contract.validate(root)

    def test_directory_source_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).rename(root / "saved.cs")
            (root / RUNTIME).mkdir()
            with self.assertRaisesRegex(ValueError, "operator TLS diagnostic fault"):
                contract.validate(root)

    def test_invalid_utf8_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / RUNTIME).write_bytes(b"\xff")
            with self.assertRaisesRegex(ValueError, "operator TLS diagnostic fault"):
                contract.validate(root)

    def metadata_rejected(self, relative, mode, attributes):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            target = root / relative if relative else root
            original = Path.lstat
            def metadata(path):
                if path == target:
                    return SimpleNamespace(st_mode=mode, st_file_attributes=attributes)
                return original(path)
            with patch.object(Path, "lstat", metadata):
                with self.assertRaisesRegex(ValueError, "operator TLS diagnostic fault"):
                    contract.validate(root)

    def test_root_reparse_rejected(self):
        self.metadata_rejected(None, stat.S_IFDIR, 0x400)

    def test_file_reparse_rejected(self):
        self.metadata_rejected(RUNTIME, stat.S_IFREG, 0x400)

    def test_file_symlink_rejected(self):
        self.metadata_rejected(RUNTIME, stat.S_IFLNK, 0)

    def mutate(self, relative, old, new):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / relative
            source = path.read_text(encoding="utf-8-sig")
            self.assertIn(old, source)
            path.write_text(source.replace(old, new, 1), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "operator TLS diagnostic fault"):
                contract.validate(root)

    def test_metric_delivery_not_removed(self):
        self.mutate(RUNTIME, '_metrics.RecordReload(ToMetricOutcome(outcome));', 'return;')

    def test_success_diagnostics_not_removed(self):
        self.mutate(RUNTIME, 'RecordReloadDiagnostics(outcome);', ';')

    def test_failure_diagnostics_not_removed(self):
        self.mutate(RUNTIME, 'RecordReloadDiagnostics(outcome, exception);', ';')

    def test_catch_not_narrowed(self):
        self.mutate(RUNTIME, 'catch (Exception)\n        {', 'catch (InvalidOperationException)\n        {')

    def test_catch_not_rethrowing(self):
        self.mutate(RUNTIME, 'catch (Exception)\n        {', 'catch (Exception)\n        { throw;')

    def test_log_attempt_not_removed(self):
        self.mutate(RUNTIME, 'logger.LogWarning(', 'Console.WriteLine(')

    def test_cleanup_not_removed(self):
        self.mutate(RUNTIME, 'DisposeRetiredGenerationWhenUnused(retired);', ';')

    def test_abort_not_removed(self):
        self.mutate(RUNTIME, 'AbortConnections(connectionsToAbort);', ';')

    def test_stale_not_relaxed(self):
        self.mutate(RUNTIME, 'now < expiry && now < staleDeadline', 'now < expiry || now < staleDeadline')

    def test_initialization_stays_fail_closed(self):
        self.mutate(RUNTIME, 'throw new InvalidOperationException(\n                "The operator listener TLS material could not be initialized.");', 'return;')

    def test_timer_calls_real_reload(self):
        self.mutate(RUNTIME, '_ = materialProvider.Reload();', ';')

    def test_outcome_mapping_fixed(self):
        self.mutate(RUNTIME, 'AgentOperatorTlsReloadOutcome.FailedClosed => "failed_closed"', 'AgentOperatorTlsReloadOutcome.FailedClosed => "unchanged"')

    def test_metric_label_not_dynamic(self):
        self.mutate(METRICS, '("outcome", outcome)', '("outcome", Guid.NewGuid())')

    def test_host_keeps_stophost(self):
        self.mutate(TESTS, 'BackgroundServiceExceptionBehavior.StopHost', 'BackgroundServiceExceptionBehavior.Ignore')

    def test_expiry_assertion_preserved(self):
        self.mutate(TESTS, 'Assert.Equal(AgentOperatorTlsMaterialFailureReason.Expired, status.FailureReason);', 'Assert.True(true);')

    def test_fixed_outcome_metric_assertion_preserved(self):
        self.mutate(OLD_TESTS, 'Assert.Contains(measurements, static measurement => measurement.Outcome == "initialized");', 'Assert.True(true);')

    def test_lease_assertion_preserved(self):
        self.mutate(TESTS, 'Assert.False(retired.IsDisposed);', 'Assert.True(true);')

    def test_log_fallback_not_allowed(self):
        self.mutate(RUNTIME, '// Never report a logging failure through the same logger or metric callback.', '_logger.LogError("recursive fallback");')

    def test_operational_boundary_0_required(self):
        self.mutate(contract.DOC, 'Operator TLS diagnostic fault containment', "removed boundary")

    def test_operational_boundary_1_required(self):
        self.mutate(contract.DOC, 'Metric and log attempts are separately contained', "removed boundary")

    def test_operational_boundary_2_required(self):
        self.mutate(contract.DOC, 'Admitted healthy logs retain the original levels/messages but delivery is asynchronous', "removed boundary")

    def test_operational_boundary_3_required(self):
        self.mutate(contract.DOC, 'There is no retry or recursive failure logging', "removed boundary")

    def test_operational_boundary_4_required(self):
        self.mutate(contract.DOC, 'Genuine TLS load/lifecycle/cleanup failures are not broadly swallowed', "removed boundary")

    def test_operational_boundary_5_required(self):
        self.mutate(contract.DOC, 'bounded best-effort logger callback isolation, not a hard scheduling deadline or durable delivery', "removed boundary")

    def test_operational_boundary_6_required(self):
        self.mutate(contract.DOC, 'metric collection may be missing even while process-local reload totals remain intact', "removed boundary")


    def test_measurement_callbacks_cannot_return_to_reload_path(self):
        self.mutate(METRICS, '_meter.CreateObservableCounter<long>(', '_meter.CreateCounter<long>(')

    def test_cumulative_observation_does_not_reset(self):
        self.mutate(METRICS, 'Interlocked.Read(ref _reloads[index])', 'Interlocked.Exchange(ref _reloads[index], 0)')

    def test_saturation_bound_preserved(self):
        self.mutate(METRICS, 'while (observed < long.MaxValue)', 'while (true)')

    def test_atomic_increment_preserved(self):
        self.mutate(METRICS, 'Interlocked.CompareExchange(ref counter, observed + 1, observed)', '++counter')

    def test_unknown_outcomes_not_misclassified(self):
        self.mutate(METRICS, '_ => -1', '_ => 0')

    def test_failed_closed_counter_has_distinct_slot(self):
        self.mutate(METRICS, '"failed_closed" => 5', '"failed_closed" => 1')

    def test_record_listener_isolation_assertion_preserved(self):
        self.mutate(ISOLATION_TESTS, 'Assert.Equal(0, Volatile.Read(ref calls));', 'Assert.True(true);')

    def test_blocked_collector_retirement_assertion_preserved(self):
        self.mutate(ISOLATION_TESTS, 'Assert.True(connection.Aborted);', 'Assert.True(true);')

    def test_actual_cumulative_sdk_assertion_preserved(self):
        self.mutate(ISOLATION_TESTS, 'Assert.Equal(AggregationTemporality.Cumulative, metric.Temporality);', 'Assert.True(true);')

    def test_blocked_collector_cleanup_not_removed(self):
        self.mutate(ISOLATION_TESTS, 'release.Set();', ';')

    def test_remaining_logger_boundary_required(self):
        self.mutate(contract.DOC, 'Round377 isolates the separate logger from the reload service with one retained callback', 'no remaining gap')

    def test_counter_reset_boundary_required(self):
        self.mutate(contract.DOC, 'Collection does not reset totals', 'Collection resets totals')


    def test_context_free_log_scheduler_preserved(self):
        self.mutate(LOG_DISPATCHER, 'ThreadPool.UnsafeQueueUserWorkItem', 'ThreadPool.QueueUserWorkItem')

    def test_combined_permit_admission_preserved(self):
        self.mutate(LOG_DISPATCHER, 'Interlocked.CompareExchange(ref _state, Retained, 0)', 'Interlocked.Exchange(ref _state, Retained)')

    def test_close_cannot_reclaim_log_permit(self):
        self.mutate(LOG_DISPATCHER, 'Interlocked.Or(ref _state, Closed)', 'Interlocked.Exchange(ref _state, Closed)')

    def test_close_check_before_callback_preserved(self):
        self.mutate(LOG_DISPATCHER, '(Volatile.Read(ref _state) & Closed) != 0', 'false')

    def test_log_settlement_release_preserved(self):
        self.mutate(LOG_DISPATCHER, 'Interlocked.And(ref _state, ~Retained)', 'Interlocked.Exchange(ref _state, 0)')

    def test_rejected_dispatch_never_logs_inline(self):
        self.mutate(LOG_DISPATCHER, '// Queue rejection is best effort too; no inline fallback and no recursive logging.', 'log();')

    def test_drop_saturation_preserved(self):
        self.mutate(LOG_DISPATCHER, 'while (observed < long.MaxValue)', 'while (true)')

    def test_log_observation_is_collection_only(self):
        self.mutate(LOG_DISPATCHER, 'meter.CreateObservableCounter(', 'meter.CreateCounter<long>(')

    def test_provider_closes_log_admission(self):
        self.mutate(RUNTIME, '_metrics.CloseLogs();', ';')

    def test_metrics_disposal_closes_log_admission(self):
        self.mutate(METRICS, '_logs.Close();', ';')

    def test_rotation_generation_is_captured(self):
        self.mutate(RUNTIME, 'var generation = _nextGeneration;', 'var generation = 0;')

    def test_blocked_logger_abort_assertion_preserved(self):
        self.mutate(LOG_TESTS, 'Assert.True(connection.Aborted);', 'Assert.True(true);')

    def test_blocked_logger_worker_release_preserved(self):
        self.mutate(LOG_TESTS, 'logger.Release.Set();', ';')

    def test_logger_host_stophost_not_weakened(self):
        self.mutate(LOG_TESTS, 'BackgroundServiceExceptionBehavior.StopHost', 'BackgroundServiceExceptionBehavior.Ignore')

    def test_no_context_flow_assertion_preserved(self):
        self.mutate(LOG_TESTS, 'Assert.Null(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));', 'Assert.True(true);')

    def test_log_pending_close_assertion_preserved(self):
        self.mutate(LOG_TESTS, 'Assert.Equal(1, dispatcher.Active);', 'Assert.True(true);')

    def test_log_nondurable_close_boundary_required(self):
        self.mutate(contract.DOC, 'close is not physical cancellation', 'close cancels logging')

    def test_log_payload_size_boundary_required(self):
        self.mutate(contract.DOC, 'this bounds item count, not exception-object byte size', 'all payloads are bounded')


if __name__ == "__main__":
    unittest.main()
