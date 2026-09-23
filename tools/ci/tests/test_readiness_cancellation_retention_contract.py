from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_admission_gate_construction as contract


ROOT = Path(__file__).resolve().parents[3]
SOURCE = contract.READINESS_COORDINATOR
MUTATIONS = (
    ("detached_final_release", "await cancellation.ReleaseAfterExecutionSettlementAsync();", "_ = cancellation.ReleaseAfterExecutionSettlementAsync();"),
    ("detached_fast_release", "await flight.Cancellation.ReleaseAfterExecutionSettlementAsync();", "_ = flight.Cancellation.ReleaseAfterExecutionSettlementAsync();"),
    ("detached_fast_method", "await CompleteSettledFlightAsync(", "_ = CompleteSettledFlightAsync("),
    ("timeout_recycles_callback", "await cancellationTask.ConfigureAwait(false);", "await cancellationTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);"),
    ("second_cancel_join", "await cancellationTask.ConfigureAwait(false);", "await _source.CancelAsync().ConfigureAwait(false);"),
    ("callback_join_removed", "await cancellationTask.ConfigureAwait(false);", "_ = cancellationTask.Exception;"),
    ("source_disposal_removed", "_source.Dispose();", "// _source.Dispose();"),
    ("source_disposed_early", "if (cancellationTask is not null)\n                    await cancellationTask.ConfigureAwait(false);", "_source.Dispose();\n                if (cancellationTask is not null)\n                    await cancellationTask.ConfigureAwait(false);"),
    ("release_flag_removed", "_released = true;", "_released = false;"),
    ("release_snapshot_before_fence", "_released = true;\n                cancellationTask = _cancellationTask;", "cancellationTask = _cancellationTask;\n                _released = true;"),
    ("repeat_signal_forgets_first", "if (_released || _cancellationTask is not null)", "if (_released)"),
    ("signal_after_disposal", "if (_released || _cancellationTask is not null)", "if (_cancellationTask is not null)"),
    ("completed_task_substitution", "_cancellationTask = cancellationTask;", "_cancellationTask = Task.CompletedTask;"),
    ("unobserved_callback_fault", "ObserveFutureFault(cancellationTask);", "// ObserveFutureFault(cancellationTask);"),
    ("fast_clear_before_join", "await flight.Cancellation.ReleaseAfterExecutionSettlementAsync();\n        var deadlineRelease = flight.Deadline?.ReleaseAsync() ?? Task.CompletedTask;", "ClearFlight(flight);\n        await flight.Cancellation.ReleaseAfterExecutionSettlementAsync();\n        var deadlineRelease = flight.Deadline?.ReleaseAsync() ?? Task.CompletedTask;"),
    ("reuse_slot_removed", "deadlineCleanupPending = _flight.ClosedForNewWaiters;\n                return _flight;", "deadlineCleanupPending = _flight.ClosedForNewWaiters;\n                return null;"),
    ("gauge_renamed", '"coding_agent.readiness.cancellation.retained"', '"coding_agent.readiness.cancellation.accepted"'),
    ("gauge_not_snapshot", "_meter.CreateObservableGauge(", "_meter.CreateObservableCounter("),
    ("gauge_wrong_unit", 'unit: "{cancellation}"', 'unit: "ms"'),
    ("pending_state_inverted", "is { IsCompleted: false }", "is { IsCompleted: true }"),
    ("gauge_suppresses_pending", "IsPending == true ? 1L : 0L", "IsPending == true ? 0L : 0L"),
    ("gauge_payload_tag", "new(Volatile.Read(ref _flight)?.Cancellation.IsPending == true ? 1L : 0L);", 'new(Volatile.Read(ref _flight)?.Cancellation.IsPending == true ? 1L : 0L, new KeyValuePair<string, object?>("tenant", "alice"));'),
)


class ReadinessCancellationRetentionContractTests(unittest.TestCase):
    def test_repository_and_existing_admission_contract_counts(self) -> None:
        result = contract.validate(ROOT)
        self.assertEqual(24, result.readiness_contracts)
        self.assertEqual(13, result.retained_cancellation_contracts)

    def validate_text(self, text: str) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            path = root / SOURCE
            path.parent.mkdir(parents=True)
            path.write_bytes(text.encode("utf-8"))
            self.assertEqual(13, contract._validate_retained_readiness_cancellation_contract(root))

    def test_whitespace_and_comments_are_not_authority(self) -> None:
        source = (ROOT / SOURCE).read_text(encoding="utf-8-sig")
        self.validate_text(source.replace("await cancellationTask.ConfigureAwait(false);",
            "await /* formatting only */ cancellationTask . ConfigureAwait(false) ;"))

    def test_missing_source_is_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            with self.assertRaises(contract.AdmissionGateConstructionError):
                contract._validate_retained_readiness_cancellation_contract(Path(temporary))

    def test_extra_worker_or_release_is_rejected(self) -> None:
        source = (ROOT / SOURCE).read_text(encoding="utf-8-sig")
        for extra in ("Task.Run(() => 0);", "ClearFlight(flight);", "_source.CancelAsync();"):
            with self.subTest(extra=extra):
                with self.assertRaises(contract.AdmissionGateConstructionError):
                    self.validate_text(source + "\n" + extra)

    def test_original_code_in_comments_cannot_mask_a_removed_await(self) -> None:
        source = (ROOT / SOURCE).read_text(encoding="utf-8-sig")
        changed = source.replace("await cancellationTask.ConfigureAwait(false);", "_ = cancellationTask;", 1)
        with self.assertRaises(contract.AdmissionGateConstructionError):
            self.validate_text(changed + "\n/*\n" + source + "\n*/")

    def test_documented_retention_and_live_boundary(self) -> None:
        for relative in ("docs/operations-runbook.md", "deploy/observability/README.md"):
            text = (ROOT / relative).read_text(encoding="utf-8-sig")
            for required in ("coding_agent.readiness.cancellation.retained", "{cancellation}",
                             "productionAccepted=false",
                             "repository/local contract passed; live production acceptance pending"):
                self.assertIn(required, text)


def _make_mutation_test(old: str, new: str):
    def test(self: ReadinessCancellationRetentionContractTests) -> None:
        source = (ROOT / SOURCE).read_text(encoding="utf-8-sig")
        self.assertEqual(1, source.count(old), "mutation must target exactly one reviewed source boundary")
        with self.assertRaises(contract.AdmissionGateConstructionError):
            self.validate_text(source.replace(old, new, 1))
    return test


for _name, _old, _new in MUTATIONS:
    setattr(ReadinessCancellationRetentionContractTests, "test_reject_" + _name,
            _make_mutation_test(_old, _new))


if __name__ == "__main__":
    unittest.main()
