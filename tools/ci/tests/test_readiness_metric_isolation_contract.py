#!/usr/bin/env python3
"""Mutation coverage for bounded readiness publication, without weakening prior guards."""
from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools" / "ci"))
sys.path.insert(0, str(ROOT / "tools" / "ci" / "tests"))
import validate_admission_gate_construction as contract
import test_admission_gate_construction as original_tests

PUBLISHER = Path("src/CodingAgent.Api/Health/ReadinessMetricPublisher.cs")
COORDINATOR = Path("src/CodingAgent.Api/Health/AgentReadinessCoordinator.cs")
MUTATIONS = (
    ("capacity", PUBLISHER, "MaximumCapacity = 64", "MaximumCapacity = 4096"),
    ("unbounded", PUBLISHER, "Channel.CreateBounded<Observation>", "Channel.CreateUnbounded<Observation>"),
    ("multiple_readers", PUBLISHER, "SingleReader = true", "SingleReader = false"),
    ("single_writer", PUBLISHER, "SingleWriter = false", "SingleWriter = true"),
    ("drop_oldest", PUBLISHER, "FullMode = BoundedChannelFullMode.Wait", "FullMode = BoundedChannelFullMode.DropOldest"),
    ("synchronous_continuation", PUBLISHER, "AllowSynchronousContinuations = false", "AllowSynchronousContinuations = true"),
    ("context_flow", PUBLISHER, "using var suppressed = ExecutionContext.SuppressFlow();", "// flow enabled"),
    ("already_suppressed", PUBLISHER, "if (ExecutionContext.IsFlowSuppressed())", "if (false)"),
    ("retain_active", PUBLISHER, "if (retained >= _capacity)", "if (retained > _capacity)"),
    ("reserve_cas", PUBLISHER, "Interlocked.CompareExchange(ref _pending, retained + 1, retained)", "Interlocked.Exchange(ref _pending, retained + 1)"),
    ("blocking_enqueue", PUBLISHER, "_channel.Writer.TryWrite(observation)", "_channel.Writer.WriteAsync(observation).AsTask().GetAwaiter().GetResult()"),
    ("inline_fallback", PUBLISHER, "catch { return false; }", "catch { _record(observation); return true; }"),
    ("closed_reopen", PUBLISHER, "Interlocked.Exchange(ref _closed, 1);", "Interlocked.Exchange(ref _closed, 0);"),
    ("close_join", PUBLISHER, "_channel.Writer.TryComplete();", "_channel.Writer.TryComplete(); Completion.Wait();"),
    ("close_reclaim", PUBLISHER, "_channel.Writer.TryComplete();", "_channel.Writer.TryComplete(); Interlocked.Exchange(ref _pending, 0);"),
    ("callback_retry", PUBLISHER, "catch { Increment(ref _faulted); }", "catch { _record(observation); Increment(ref _faulted); }"),
    ("early_release", PUBLISHER, "_record(observation);", "Interlocked.Decrement(ref _pending); _record(observation);"),
    ("enqueue_failure_leak", PUBLISHER, "if (!admitted)", "if (false)"),
    ("saturation", PUBLISHER, "if (current == long.MaxValue) return;", "// permit wrap"),
    ("finite_duration", PUBLISHER, "double.IsFinite(value.Duration)", "true"),
    ("negative_duration", PUBLISHER, "value.Duration >= 0", "value.Duration >= -1"),
    ("outcome_allowlist", PUBLISHER, '"deadline" or "failure"', '"deadline" or "failure" or "tenant-secret"'),
    ("unreviewed_kind", PUBLISHER, "_ => false", "_ => true"),
    ("duration_identity", PUBLISHER, "Kind.Duration => value.Outcome is null", "Kind.Duration => true"),
    ("active_metric_type", PUBLISHER, "meter.CreateObservableGauge(ActiveMetricName", "meter.CreateObservableCounter(ActiveMetricName"),
    ("dropped_metric_type", PUBLISHER, "meter.CreateObservableCounter(DroppedMetricName", "meter.CreateObservableGauge(DroppedMetricName"),
    ("published_tags", PUBLISHER, "() => Published", '() => new Measurement<long>(Published, new KeyValuePair<string, object?>("tenant", "secret"))'),
    ("pending_excludes_active", PUBLISHER, "internal int Pending => Volatile.Read(ref _pending);", "internal int Pending => Volatile.Read(ref _pending) - Active;"),
    ("worker_per_sample", PUBLISHER, "_record(observation);", "Task.Run(() => _record(observation));"),
    ("close_discard", PUBLISHER, "if (Volatile.Read(ref _closed) != 0)", "if (false)"),
    ("registration_removed", COORDINATOR, "_metricPublisher.RegisterMetrics(_meter);", "// removed"),
    ("rejection_inline", COORDINATOR, "_metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.RejectedWaiter));", "_rejectedWaiters.Add(1);"),
    ("execution_inline", COORDINATOR, "_metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.Execution, outcome));", "RecordMetric(new(ReadinessMetricPublisher.Kind.Execution, outcome));"),
    ("completion_join", COORDINATOR, "_metricPublisher.Close();", "_metricPublisher.Close(); _metricPublisher.Completion.Wait();"),
    ("dispose_close_removed", COORDINATOR, "_metricPublisher.Close();", "// removed"),
    ("outcome_tag", COORDINATOR, '"outcome", observation.Outcome', '"tenant", observation.Outcome'),
    ("duration_shape", COORDINATOR, "_duration = _meter.CreateHistogram<double>(", "_duration = _meter.CreateCounter<double>("),
)

class ReadinessMetricIsolationContractTests(unittest.TestCase):
    def validate_sources(self, replacements=None):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for relative in (PUBLISHER, COORDINATOR):
                target = root / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes((replacements or {}).get(relative, (ROOT / relative).read_text(encoding="utf-8-sig")).encode())
            return contract._validate_readiness_metric_isolation_contract(root)

    def test_all_prior_and_new_contracts_pass(self):
        result = contract.validate(ROOT)
        self.assertEqual(24, result.readiness_contracts)
        self.assertEqual(13, result.retained_cancellation_contracts)
        self.assertEqual(15, result.readiness_log_contracts)
        self.assertEqual(20, result.readiness_metric_contracts)

    def test_full_original_mutation_fixture_includes_publisher(self):
        with tempfile.TemporaryDirectory() as tmp:
            fixture = original_tests.AdmissionGateConstructionTests().create_repository(tmp)
            self.assertEqual(20, contract.validate(fixture).readiness_metric_contracts)
            target = fixture / PUBLISHER
            target.write_bytes(target.read_bytes().replace(b"MaximumCapacity = 64", b"MaximumCapacity = 4096"))
            with self.assertRaises(contract.AdmissionGateConstructionError):
                contract.validate(fixture)

    def test_comments_and_whitespace_are_not_authority(self):
        text = (ROOT / PUBLISHER).read_text(encoding="utf-8-sig")
        self.assertEqual(20, self.validate_sources({PUBLISHER: "/* note */\n" + text.replace("    ", "  ")}))

    def test_comment_cannot_hide_inline_bypass(self):
        text = (ROOT / COORDINATOR).read_text(encoding="utf-8-sig")
        changed = text.replace("_metricPublisher.TryPublish(new(ReadinessMetricPublisher.Kind.RejectedWaiter));", "_rejectedWaiters.Add(1);")
        with self.assertRaises(contract.AdmissionGateConstructionError):
            self.validate_sources({COORDINATOR: changed + "\n/*\n" + text + "\n*/"})

    def test_constructor_failure_cannot_leak_worker(self):
        text = (ROOT / COORDINATOR).read_text(encoding="utf-8-sig")
        self.assertEqual(2, text.count("_metricPublisher?.Close();"))
        for count in (1, 2):
            with self.subTest(count=count), self.assertRaises(contract.AdmissionGateConstructionError):
                self.validate_sources({COORDINATOR: text.replace("_metricPublisher?.Close();", "// removed", count)})

    def test_missing_publisher_is_fail_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            with self.assertRaises(contract.AdmissionGateConstructionError):
                contract._validate_readiness_metric_isolation_contract(Path(tmp))

    def test_documented_capacity_loss_units_and_acceptance_boundary(self):
        for relative in ("docs/operations-runbook.md", "deploy/observability/README.md"):
            text = (ROOT / relative).read_text(encoding="utf-8-sig")
            for item in ("64-sample", "running callback", "ExecutionContext", "Int64.MaxValue", "{sample}",
                         "coding_agent.readiness.metrics.pending", "coding_agent.readiness.metrics.active",
                         "coding_agent.readiness.metrics.published", "coding_agent.readiness.metrics.dropped",
                         "coding_agent.readiness.metrics.faulted", "productionAccepted=false",
                         "repository/local contract passed; live production acceptance pending"):
                self.assertIn(item, text)


def _mutation_test(relative, old, new):
    def test(self):
        text = (ROOT / relative).read_text(encoding="utf-8-sig")
        self.assertEqual(1, text.count(old), "mutation must hit exactly one reviewed boundary")
        with self.assertRaises(contract.AdmissionGateConstructionError):
            self.validate_sources({relative: text.replace(old, new, 1)})
    return test

for _name, _relative, _old, _new in MUTATIONS:
    setattr(ReadinessMetricIsolationContractTests, "test_reject_" + _name, _mutation_test(_relative, _old, _new))

if __name__ == "__main__":
    unittest.main()
