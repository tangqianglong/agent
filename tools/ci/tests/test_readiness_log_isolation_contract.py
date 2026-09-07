from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_admission_gate_construction as contract
from tools.ci.tests import test_admission_gate_construction as original_tests

ROOT = Path(__file__).resolve().parents[3]
COORDINATOR = contract.READINESS_COORDINATOR
DISPATCHER = Path("src/CodingAgent.Api/Health/ReadinessLogDispatcher.cs")
MUTATIONS = (
    ("unbounded_admission", DISPATCHER, "Interlocked.CompareExchange(ref _state, Retained, 0) != 0", "false"),
    ("context_capture", DISPATCHER, "ThreadPool.UnsafeQueueUserWorkItem", "ThreadPool.QueueUserWorkItem"),
    ("inline_dispatch", DISPATCHER, "if (_enqueue(() => Execute(log)))", "if (RunInline(log))"),
    ("inline_rejection_fallback", DISPATCHER, "Interlocked.Increment(ref _dropped);\n        Release();", "log();\n        Release();"),
    ("early_close_release", DISPATCHER, "Interlocked.Or(ref _state, Closed)", "Interlocked.Exchange(ref _state, Closed)"),
    ("release_loses_closed_fence", DISPATCHER, "Interlocked.And(ref _state, ~Retained)", "Interlocked.Exchange(ref _state, 0)"),
    ("callback_fault_rethrow", DISPATCHER, "Interlocked.Increment(ref _faulted);", "throw;"),
    ("callback_release_removed", DISPATCHER, "            Release();", "            _ = Active;"),
    ("skip_queued_close_check", DISPATCHER, "(Volatile.Read(ref _state) & Closed) != 0", "false"),
    ("drop_accounting_removed", DISPATCHER, "private long _dropped;", "private const long _dropped = 0;"),
    ("active_incorrectly_idle", DISPATCHER, "? 1L : 0L", "? 0L : 0L"),
    ("unbounded_queue_injection", DISPATCHER, "private int _state;", "private int _state; private Queue<Action> _pending = new();"),
    ("timeout_recycles_slot", DISPATCHER, "private int _state;", "private int _state; private Timer _reset = new(_ => Release(), null, 100, 100);"),
    ("independent_cancellation_dispatch", COORDINATOR, "new ReadinessCancellationController(_logger, _logDispatcher)", "new ReadinessCancellationController(_logger, new ReadinessLogDispatcher())"),
    ("cancel_binding_removed", COORDINATOR, "_logDispatcher = logDispatcher;", "_logDispatcher = new();"),
    ("dispose_close_removed", COORDINATOR, "_logDispatcher.Close();", "// close removed"),
    ("active_metric_name", COORDINATOR, '"coding_agent.readiness.logs.active"', '"coding_agent.readiness.logs.active.tenant"'),
    ("drop_metric_name", COORDINATOR, '"coding_agent.readiness.logs.dropped"', '"coding_agent.readiness.logs.lost"'),
    ("fault_metric_name", COORDINATOR, '"coding_agent.readiness.logs.faulted"', '"coding_agent.readiness.logs.exceptions"'),
    ("active_tag_injection", DISPATCHER, "() => Active,", '() => new Measurement<long>(_logDispatcher.Active, new KeyValuePair<string, object?>("tenant", "secret")), '),
    ("drop_as_gauge", DISPATCHER, "meter.CreateObservableCounter(\n            AgentReadinessCoordinator.DroppedLogMetricName,", "meter.CreateObservableGauge(\n            AgentReadinessCoordinator.DroppedLogMetricName,"),
    ("observer_calls_logger", DISPATCHER, "() => Faulted,", "() => LogAndReadFaultCount(),"),
)


class ReadinessLogIsolationContractTests(unittest.TestCase):
    def validate_sources(self, replacements=None):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for relative in (DISPATCHER, COORDINATOR):
                target = root / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                text = (replacements or {}).get(relative, (ROOT / relative).read_text(encoding="utf-8-sig"))
                target.write_bytes(text.encode("utf-8"))
            return contract._validate_readiness_log_isolation_contract(root)

    def test_new_and_existing_contract_counts(self):
        result = contract.validate(ROOT)
        self.assertEqual(24, result.readiness_contracts)
        self.assertEqual(13, result.retained_cancellation_contracts)
        self.assertEqual(15, result.readiness_log_contracts)

    def test_original_admission_mutation_fixture_is_complete_and_passes(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = original_tests.AdmissionGateConstructionTests().create_repository(tmp)
            result = contract.validate(fixture)
            self.assertEqual(15, result.readiness_log_contracts)
            self.assertEqual(24, result.readiness_contracts)

    def test_whitespace_and_comments_are_not_authority(self):
        source = (ROOT / DISPATCHER).read_text(encoding="utf-8-sig")
        self.assertEqual(15, self.validate_sources({DISPATCHER: "/* note */\n" + source.replace("    ", "  ")}))

    def test_old_code_in_comment_cannot_mask_inline_bypass(self):
        source = (ROOT / DISPATCHER).read_text(encoding="utf-8-sig")
        mutated = source.replace("if (_enqueue(() => Execute(log)))", "if (RunInline(log))")
        with self.assertRaises(contract.AdmissionGateConstructionError):
            self.validate_sources({DISPATCHER: mutated + "\n/*\n" + source + "\n*/"})

    def test_inline_coordinator_logger_is_rejected(self):
        source = (ROOT / COORDINATOR).read_text(encoding="utf-8-sig")
        self.assertEqual(2, source.count("private void TryLog(Action log) => _logDispatcher.TryLog(log);"))
        source = source.replace("private void TryLog(Action log) => _logDispatcher.TryLog(log);",
                                "private void TryLog(Action log) => log();", 1)
        with self.assertRaises(contract.AdmissionGateConstructionError):
            self.validate_sources({COORDINATOR: source})

    def test_documented_drop_scope_and_production_boundary(self):
        for relative in ("docs/operations-runbook.md", "deploy/observability/README.md"):
            text = (ROOT / relative).read_text(encoding="utf-8-sig")
            for item in ("coding_agent.readiness.logs.active", "coding_agent.readiness.logs.dropped",
                         "coding_agent.readiness.logs.faulted", "{log}", "productionAccepted=false",
                         "repository/local contract passed; live production acceptance pending"):
                self.assertIn(item, text)


def _mutation_test(relative, old, new):
    def test(self):
        source = (ROOT / relative).read_text(encoding="utf-8-sig")
        self.assertEqual(1, source.count(old), "mutation must hit one reviewed boundary")
        with self.assertRaises(contract.AdmissionGateConstructionError):
            self.validate_sources({relative: source.replace(old, new, 1)})
    return test


for _name, _relative, _old, _new in MUTATIONS:
    setattr(ReadinessLogIsolationContractTests, "test_reject_" + _name, _mutation_test(_relative, _old, _new))

if __name__ == "__main__":
    unittest.main()
