"""Fail-closed mutations for the reviewed telemetry shutdown lifetime and logger boundary."""
from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/ci/tests"))
import test_telemetry_pipeline_health_policy_contract as previous

contract = previous.contract

SOURCE = contract.SHUTDOWN_SERVICE_PATH


class TelemetryShutdownIsolationContractTests(unittest.TestCase):
    def fixture(self, root):
        previous.TelemetryPipelineHealthPolicyContractTests().create_fixture(root)
        # A complete old+new fixture must pass before every mutation: no missing-file false green.
        contract.validate(root)

    def mutate(self, old, new):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / SOURCE
            text = path.read_text(encoding="utf-8-sig")
            self.assertEqual(1, text.count(old), old)
            path.write_text(text.replace(old, new), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(ValueError, "shutdown isolation executable contract changed"):
                contract.validate(root)

    def test_repository(self):
        contract.validate(ROOT)

    def test_full_fixture(self):
        with tempfile.TemporaryDirectory() as directory:
            self.fixture(Path(directory))

    def test_single_flight_cannot_be_removed(self):
        self.mutate("Interlocked.CompareExchange(ref _stopStarted, 1, 0) != 0", "false")

    def test_stop_cannot_reset(self):
        self.mutate("_diagnostics.Close();", "_diagnostics.Close(); _stopStarted = 0;")

    def test_trace_cannot_be_detached(self):
        self.mutate("ShutdownSignal(TraceSignal, providerShutdown.ShutdownTraces, startedAt, cancellationToken);",
                    "_ = Task.Run(() => ShutdownSignal(TraceSignal, providerShutdown.ShutdownTraces, startedAt, cancellationToken));")

    def test_trace_shutdown_cannot_downgrade_to_force_flush(self):
        self.mutate("tracerProvider.Shutdown(timeoutMilliseconds);",
                    "tracerProvider.ForceFlush(timeoutMilliseconds);")

    def test_metric_shutdown_cannot_downgrade_to_force_flush(self):
        self.mutate("meterProvider.Shutdown(timeoutMilliseconds);",
                    "meterProvider.ForceFlush(timeoutMilliseconds);")

    def test_shutdown_cannot_ignore_remaining_budget(self):
        self.mutate("shutdown((int)Math.Min(remainingMilliseconds, int.MaxValue))",
                    "shutdown(Timeout.Infinite)")

    def test_metric_cannot_be_detached(self):
        self.mutate("ShutdownSignal(MetricSignal, providerShutdown.ShutdownMetrics, startedAt, cancellationToken);",
                    "_ = Task.Run(() => ShutdownSignal(MetricSignal, providerShutdown.ShutdownMetrics, startedAt, cancellationToken));")

    def test_shared_budget_cannot_be_reset(self):
        self.mutate("ShutdownSignal(MetricSignal, providerShutdown.ShutdownMetrics, startedAt, cancellationToken);",
                    "ShutdownSignal(MetricSignal, providerShutdown.ShutdownMetrics, timeProvider.GetTimestamp(), cancellationToken);")

    def test_cancellation_cannot_be_ignored(self):
        self.mutate("if (cancellationToken.IsCancellationRequested)", "if (false)")

    def test_deadline_rounding_cannot_weaken(self):
        self.mutate("Math.Ceiling(Math.Max(0, elapsed.TotalMilliseconds))", "Math.Floor(Math.Max(0, elapsed.TotalMilliseconds))")

    def test_deadline_exhaustion_cannot_weaken(self):
        self.mutate("remainingMilliseconds <= 0", "remainingMilliseconds < 0")

    def test_extra_diagnostic_producer_rejected(self):
        self.mutate("_diagnostics.Enqueue(new(ShutdownDiagnosticKind.Incomplete, signal));",
                    "_diagnostics.Enqueue(new(ShutdownDiagnosticKind.Incomplete, signal)); _diagnostics.Enqueue(new(ShutdownDiagnosticKind.Incomplete, signal));")

    def test_unbounded_channel_rejected(self):
        self.mutate("new BoundedChannelOptions(2)", "new BoundedChannelOptions(int.MaxValue)")

    def test_inline_continuations_rejected(self):
        self.mutate("AllowSynchronousContinuations = false", "AllowSynchronousContinuations = true")

    def test_multiple_consumers_rejected(self):
        self.mutate("if (!_started)\n            {\n                _started = true;", "if (true)\n            {\n                _started = true;")

    def test_execution_context_leak_rejected(self):
        self.mutate("using (ExecutionContext.SuppressFlow())", "using (new MemoryStream())")

    def test_inline_logger_rejected(self):
        self.mutate("_diagnostics.Enqueue(new(ShutdownDiagnosticKind.Canceled, signal));",
                    'logger.LogWarning("canceled");')

    def test_callback_retry_rejected(self):
        self.mutate("logger.LogWarning(message, diagnostic.Signal);",
                    "logger.LogWarning(message, diagnostic.Signal); logger.LogWarning(message, diagnostic.Signal);")

    def test_recursive_failure_logging_rejected(self):
        self.mutate("Interlocked.Increment(ref _faulted);", 'Interlocked.Increment(ref _faulted); logger.LogWarning("failed");')

    def test_early_retention_release_rejected(self):
        self.mutate("_queue.Writer.TryComplete();", "_retained = 0; _queue.Writer.TryComplete();")

    def test_premature_diagnostic_completion_rejected(self):
        self.mutate("_queue.Writer.TryComplete();", "_completion.TrySetResult(); _queue.Writer.TryComplete();")

    def test_close_cannot_wait_for_logger(self):
        self.mutate("_diagnostics.Close();", "_diagnostics.Close(); _diagnostics.Completion.GetAwaiter().GetResult();")

    def test_cancel_cannot_rebind_owner(self):
        self.mutate("return _stopCompletion.Task;\n        }", "return _stopCompletion.Task.WaitAsync(cancellationToken);\n        }")

    def test_success_not_logged(self):
        self.mutate("if (!shutdown((int)Math.Min(remainingMilliseconds, int.MaxValue)))",
                    "if (shutdown((int)Math.Min(remainingMilliseconds, int.MaxValue)))")

    def test_provider_disposal_not_owned_by_service(self):
        self.mutate("_diagnostics.Close();", "tracerProvider.Dispose(); _diagnostics.Close();")

    def test_comment_and_indentation_do_not_change_executable_contract(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / SOURCE
            text = path.read_text(encoding="utf-8-sig")
            path.write_text("/* review note */\n" + text.replace("    ", "  "), encoding="utf-8")
            contract.validate(root)

    def test_commented_original_cannot_mask_unsafe_code(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / SOURCE
            text = path.read_text(encoding="utf-8-sig")
            path.write_text(text.replace("AllowSynchronousContinuations = false", "AllowSynchronousContinuations = true") + "\n/*\n" + text + "\n*/", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "shutdown isolation executable"):
                contract.validate(root)

    def test_missing_source_fails_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / SOURCE).rename(root / "moved-source.cs")
            with self.assertRaisesRegex(ValueError, "shutdown isolation source is missing"):
                contract.validate(root)

    def test_directory_source_fails_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            path = root / SOURCE
            path.rename(root / "moved-source.cs")
            path.mkdir()
            with self.assertRaisesRegex(ValueError, "shutdown isolation source must be a regular file"):
                contract.validate(root)

    def test_invalid_utf8_fails_closed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.fixture(root)
            (root / SOURCE).write_bytes(b"\xff\xfe")
            with self.assertRaisesRegex(ValueError, "shutdown isolation source is missing or unreadable"):
                contract.validate(root)

    def test_lifecycle_limitation_documents_required(self):
        for relative in (contract.README_PATH, contract.RUNBOOK_PATH):
            with self.subTest(relative=relative), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                self.fixture(root)
                path = root / relative
                text = path.read_text(encoding="utf-8-sig")
                self.assertIn("logging-provider disposal", text)
                path.write_text(text.replace("logging-provider disposal", "provider cleanup"), encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "shutdown isolation documentation"):
                    contract.validate(root)


if __name__ == "__main__":
    unittest.main()
