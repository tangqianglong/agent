"""Manual monotonic clock regressions; no real sleeps or global clock changes."""
from __future__ import annotations

import asyncio
import contextlib
import io
from pathlib import Path
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest import mock

from tools.ci import bounded_verifier_process as engine
from tools.ci import run_bounded_process as runner
from tools.ci import validate_kubernetes_production_contract as policy

ROOT = Path(__file__).resolve().parents[3]


class NativeDeadlineTests(unittest.TestCase):
    async def capture(self, *, completion=100.5, exit_code=0, deferred=False,
                      materialized=None, capture_error=None, cleanup_error=False):
        real_loop = asyncio.get_running_loop()
        clock = SimpleNamespace(now=100.0)
        transport = mock.Mock()
        transport.get_returncode.return_value = exit_code
        if cleanup_error:
            transport.close.side_effect = OSError("private-cleanup-detail")
        completed_process = subprocess.CompletedProcess
        command = ["private-executable", "private-argument"]

        async def launch(factory, *args, **kwargs):
            capture = factory()
            capture.connection_made(transport)

            def finish():
                clock.now = completion
                capture.pipe_data_received(1, b"private-stdout\xff\x00")
                capture.pipe_data_received(2, b"private-stderr\x00\xfe")
                if capture_error is not None:
                    capture.reject(capture_error)
                capture.process_exited()
                capture.pipe_connection_lost(1, None)
                capture.pipe_connection_lost(2, None)

            # Exercise both a completed launch and EOF delivered on a later loop turn.
            # Only the engine's monotonic clock advances, not asyncio's timer clock.
            await asyncio.sleep(0)
            if deferred:
                real_loop.call_soon(finish)
            else:
                finish()
            return transport, capture

        def materialize(*args, **kwargs):
            result = completed_process(*args, **kwargs)
            if materialized is not None:
                clock.now = materialized
            return result

        loop = SimpleNamespace(create_future=real_loop.create_future,
                               time=lambda: clock.now, subprocess_exec=launch)
        try:
            with (mock.patch.object(engine.asyncio, "get_running_loop", return_value=loop),
                  mock.patch.object(engine.subprocess, "CompletedProcess", side_effect=materialize)):
                return await engine._run(command, cwd=ROOT, env={}, timeout=1.0, maximum=1024)
        finally:
            transport.close.assert_called_once_with()

    def reject(self, expected=engine.FailureReason.TIMEOUT, **kwargs):
        with self.assertRaises(engine.BoundedProcessError) as caught:
            asyncio.run(self.capture(**kwargs))
        self.assertIs(caught.exception.reason, expected)
        self.assertEqual(str(caught.exception), engine.REJECTION)
        self.assertIsNone(caught.exception.__cause__)

    def test_complete_result_strictly_before_deadline_is_preserved(self):
        result = asyncio.run(self.capture(completion=100.999))
        self.assertEqual(result.returncode, 0)
        self.assertEqual(result.args, ["private-executable", "private-argument"])
        self.assertEqual(result.stdout, b"private-stdout\xff\x00")
        self.assertEqual(result.stderr, b"private-stderr\x00\xfe")

    def test_already_complete_result_at_deadline_is_rejected(self):
        self.reject(completion=101.0)

    def test_already_complete_result_after_deadline_is_rejected(self):
        self.reject(completion=101.001)

    def test_late_nonzero_exit_cannot_bypass_timeout(self):
        self.reject(completion=102.0, exit_code=23)

    def test_late_deferred_pipe_completion_is_rejected(self):
        self.reject(completion=102.0, deferred=True)

    def test_result_materialization_consumes_same_total_deadline(self):
        self.reject(materialized=101.0)

    def test_early_nonzero_exit_is_preserved(self):
        result = asyncio.run(self.capture(exit_code=23))
        self.assertEqual(result.returncode, 23)
        self.assertEqual(result.stdout, b"private-stdout\xff\x00")

    def test_early_deferred_pipe_completion_is_preserved(self):
        result = asyncio.run(self.capture(deferred=True))
        self.assertEqual(result.returncode, 0)
        self.assertEqual(result.stderr, b"private-stderr\x00\xfe")

    def test_prior_capture_overflow_is_not_reclassified(self):
        self.reject(expected=engine.FailureReason.OUTPUT_LIMIT, completion=102.0,
                    capture_error=engine.FailureReason.OUTPUT_LIMIT)

    def test_prior_capture_error_is_not_reclassified(self):
        self.reject(expected=engine.FailureReason.EXECUTION, completion=102.0,
                    capture_error=engine.FailureReason.EXECUTION)

    def test_cleanup_failure_still_dominates_expired_completion(self):
        self.reject(expected=engine.FailureReason.CLEANUP, completion=102.0, cleanup_error=True)

    def test_native_adapter_late_completion_returns_124_and_forwards_no_private_output(self):
        def invoke(*args, **kwargs):
            return asyncio.run(self.capture(completion=102.0))
        with (mock.patch.object(runner, "run_bounded", side_effect=invoke),
              mock.patch.object(runner, "write_captured") as forward,
              contextlib.redirect_stdout(io.StringIO()) as output,
              contextlib.redirect_stderr(io.StringIO()) as errors):
            self.assertEqual(runner.run(1.0, [sys.executable, "private-argument"]), 124)
        forward.assert_not_called()
        self.assertEqual(output.getvalue(), "")
        self.assertIn("timed out", errors.getvalue())
        self.assertNotIn("private-", errors.getvalue())


class NativeDeadlineContractTests(unittest.TestCase):
    def setUp(self):
        self.capture = (ROOT / "tools/ci/bounded_verifier_process.py").read_text(encoding="utf-8")
        self.runner = (ROOT / "tools/ci/run_bounded_process.py").read_text(encoding="utf-8")

    def reject(self, before, after):
        self.assertEqual(self.capture.count(before), 1)
        with self.assertRaisesRegex(ValueError, "bounded native"):
            policy.validate_bounded_native_process_contract(self.runner, self.capture.replace(before, after))

    def test_current_engine_contract_passes(self):
        policy.validate_bounded_native_process_contract(self.runner, self.capture)

    def test_monotonic_deadline_guard_cannot_be_removed(self):
        self.reject("if loop.time() >= deadline:", "if False:")

    def test_exact_deadline_cannot_be_admitted(self):
        self.reject("if loop.time() >= deadline:", "if loop.time() > deadline:")

    def test_admission_cannot_rebase_deadline(self):
        self.reject("if loop.time() >= deadline:", "if loop.time() >= loop.time() + timeout:")

    def test_result_cannot_be_published_before_deadline_check(self):
        self.reject("completed = subprocess.CompletedProcess(", "return subprocess.CompletedProcess(")


if __name__ == "__main__":
    unittest.main()
