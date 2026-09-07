from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

import test_telemetry_pipeline_health_policy_contract as previous

contract = previous.contract
PATHS = {
    "listener": "src/CodingAgent.Api/Observability/AgentOpenTelemetrySelfDiagnostics.cs",
    "dispatch": "src/CodingAgent.Api/Observability/SelfDiagnosticDispatcher.cs",
    "state": "src/CodingAgent.Application/Observability/AgentSelfDiagnosticDispatchDiagnostics.cs",
    "instruments": "src/CodingAgent.Application/Observability/AgentDiagnostics.cs",
}


class SelfDiagnosticDispatchContractTests(unittest.TestCase):
    def fixture(self, root):
        previous.TelemetryPipelineHealthPolicyContractTests().create_fixture(root)
        contract.validate(root)  # A complete passing fixture is mandatory before every mutation.

    def mutate(self, role, old, new):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / PATHS[role]
            source = path.read_text(encoding="utf-8-sig")
            self.assertIn(old, source)
            path.write_text(source.replace(old, new, 1), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "self-diagnostic dispatch"):
                contract.validate(root)

    def test_complete_fixture_passes(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory))

    def test_comments_cannot_mask_unsafe_dispatch(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / PATHS["dispatch"]
            source = path.read_text(encoding="utf-8-sig")
            path.write_text(source.replace("_retained >= Capacity", "false") + "\n/*" + source + "*/", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "self-diagnostic dispatch executable"):
                contract.validate(root)

    def test_comment_and_indentation_only_change_preserves_contract(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / PATHS["dispatch"]
            path.write_text("// note\n" + path.read_text(encoding="utf-8-sig").replace("    ", "  "), encoding="utf-8")
            contract.validate(root)

    def test_missing_dispatch_fails_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / PATHS["dispatch"]).rename(root / "moved.cs")
            with self.assertRaisesRegex(ValueError, "self-diagnostic dispatch source missing"):
                contract.validate(root)

    def test_directory_dispatch_fails_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / PATHS["dispatch"]
            path.rename(root / "moved.cs")
            path.mkdir()
            with self.assertRaisesRegex(ValueError, "self-diagnostic dispatch source must be a regular file"):
                contract.validate(root)

    def test_invalid_encoding_fails_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / PATHS["dispatch"]).write_bytes(b"\xff\xfe\xff")
            with self.assertRaisesRegex(ValueError, "self-diagnostic dispatch source missing or unreadable"):
                contract.validate(root)

    def test_documentation_cannot_claim_active_callback_already_released(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / contract.README_PATH
            path.write_text(path.read_text(encoding="utf-8-sig").replace("active retention lasts until the callback actually returns", "already released"), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "self-diagnostic dispatch documentation"):
                contract.validate(root)


MUTATIONS = [('capacity', 'dispatch', 'internal const int Capacity = 64', 'internal const int Capacity = 4096'), ('queued_only_capacity', 'dispatch', '_retained >= Capacity', '_retained - _active >= Capacity'), ('inline_continuations', 'dispatch', 'AllowSynchronousContinuations = false', 'AllowSynchronousContinuations = true'), ('drop_oldest', 'dispatch', 'BoundedChannelFullMode.Wait', 'BoundedChannelFullMode.DropOldest'), ('context_leak', 'dispatch', 'using (ExecutionContext.SuppressFlow())', 'using (new MemoryStream())'), ('multiple_consumers', 'dispatch', 'Completion = Task.Run(ConsumeAsync);', 'Completion = Task.WhenAll(Task.Run(ConsumeAsync), Task.Run(ConsumeAsync));'), ('inline_fallback', 'dispatch', 'if (_closed || _retained >= Capacity)', 'if (_closed || _retained >= Capacity) { _deliver(record); return false; } if (false)'), ('close_early_reclaim', 'dispatch', '_closed = true;', '_closed = true; _retained = 0;'), ('close_wait', 'dispatch', '_queue.Writer.TryComplete();', '_queue.Writer.TryComplete(); Completion.GetAwaiter().GetResult();'), ('claim_outside_gate', 'dispatch', '_active++;', 'Monitor.Exit(_gate); _active++; Monitor.Enter(_gate);'), ('retry_callback', 'dispatch', '_deliver(record);', '_deliver(record); _deliver(record);'), ('failure_not_counted', 'dispatch', 'faulted = true;', 'faulted = false;'), ('recursion_marker_missing', 'dispatch', 'Delivery.Value = _plane;', 'Delivery.Value = null;'), ('closed_acceptance', 'dispatch', '_closed || _retained >= Capacity', '_retained >= Capacity'), ('late_settlement', 'dispatch', 'AgentSelfDiagnosticDispatchDiagnostics.Settle(_plane, faulted);', ''), ('summary_closes_listener', 'listener', 'FlushSuppressedSummaries();', 'FlushSuppressedSummaries(); Dispose();'), ('stop_waits', 'listener', 'return Task.CompletedTask;', 'return DispatchCompletion;'), ('inline_metric', 'listener', 'metrics.TryWrite(record);', 'RecordMetrics(record);'), ('recursive_bypass', 'listener', 'SelfDiagnosticDispatcher.CurrentDelivery is { } deliveryPlane', 'SelfDiagnosticDispatcher.CurrentDelivery is { } deliveryPlane && false'), ('raw_payload_record', 'dispatch', 'long DroppedItems = 0', 'object? Payload = null, long DroppedItems = 0'), ('count_conversion', 'listener', '_ => 0', '_ => Convert.ToInt64(payload[index])'), ('unknown_event_admission', 'listener', '!KnownEvents.TryGetValue(key, out var descriptor)', '!KnownEvents.TryGetValue(key, out var descriptor) && false'), ('primitive_meter_initialization', 'state', 'private static readonly State Metrics = new();', 'private static readonly State Metrics = new(); private static readonly object Eager = AgentDiagnostics.Meter;'), ('counter_wrap', 'state', 'if (observed == long.MaxValue ||', 'if (false ||'), ('non_atomic_admit', 'state', 'Interlocked.Increment(ref Get(plane).Retained)', '++Get(plane).Retained'), ('gauge_changed_to_counter', 'instruments', 'ObservableGauge<long> SelfDiagnosticDispatchRetained', 'ObservableCounter<long> SelfDiagnosticDispatchRetained'), ('high_cardinality_label', 'instruments', '"plane", "metrics"', '"tenant", Environment.UserName'), ('wrong_counter_unit', 'instruments', '"{record}"', '"ms"')]


def mutation_test(role, old, new):
    def test(self):
        self.mutate(role, old, new)
    return test


for name, role, old, new in MUTATIONS:
    setattr(SelfDiagnosticDispatchContractTests, "test_reject_" + name, mutation_test(role, old, new))


if __name__ == "__main__":
    unittest.main()
