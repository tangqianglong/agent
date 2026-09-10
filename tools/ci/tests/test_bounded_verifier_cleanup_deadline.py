"""Cleanup admission uses a monotonic deadline, even after delayed callbacks."""
from __future__ import annotations

import asyncio
from pathlib import Path
import subprocess
from types import SimpleNamespace
import unittest
from unittest import mock

from tools.ci import bounded_verifier_process as engine

ROOT = Path(__file__).resolve().parents[3]


class CleanupDeadlineTests(unittest.TestCase):
    async def exercise(self, *, close_elapsed=0.0, exit_elapsed=None,
                       exit_code=0, prior_failure=None, close_error=False, completion=100.5):
        real_loop = asyncio.get_running_loop()
        clock = SimpleNamespace(now=100.0)
        transport = mock.Mock()
        transport.get_returncode.return_value = exit_code
        waits = []
        captures = []
        real_wait_for = asyncio.wait_for

        async def wait_for(future, timeout):
            waits.append(timeout)
            return await real_wait_for(future, timeout)

        async def launch(factory, *args, **kwargs):
            capture = factory()
            captures.append(capture)
            capture.connection_made(transport)
            clock.now = completion
            capture.pipe_data_received(1, b"private-stdout")
            capture.pipe_data_received(2, b"private-stderr")
            if prior_failure is not None:
                capture.reject(prior_failure)
            # A capture rejection may initiate cleanup before the owned exit.
            if exit_elapsed is None:
                capture.process_exited()
            capture.pipe_connection_lost(1, None)
            capture.pipe_connection_lost(2, None)
            return transport, capture

        def close():
            cleanup_started = clock.now
            clock.now = cleanup_started + close_elapsed
            if exit_elapsed is not None:
                def finish():
                    clock.now = cleanup_started + exit_elapsed
                    captures[0].process_exited()
                real_loop.call_soon(finish)
            if close_error:
                raise OSError("private-cleanup-detail")

        transport.close.side_effect = close
        loop = SimpleNamespace(create_future=real_loop.create_future,
                               time=lambda: clock.now, subprocess_exec=launch)
        try:
            with (mock.patch.object(engine.asyncio, "get_running_loop", return_value=loop),
                  mock.patch.object(engine.asyncio, "wait_for", side_effect=wait_for)):
                result = await engine._run(["private-executable"], cwd=ROOT,
                                          env={}, timeout=1.0, maximum=1024)
                return result, waits
        finally:
            transport.close.assert_called_once_with()
            if close_error:
                self.assertTrue(captures[0].exited.done(), "close errors must not bypass owned-exit observation")

    def reject(self, reason=engine.FailureReason.CLEANUP, **kwargs):
        with self.assertRaises(engine.BoundedProcessError) as caught:
            asyncio.run(self.exercise(**kwargs))
        self.assertIs(caught.exception.reason, reason)
        self.assertEqual(str(caught.exception), engine.REJECTION)
        self.assertIsNone(caught.exception.__cause__)
        self.assertTrue(caught.exception.__suppress_context__)

    def test_already_reaped_child_strictly_before_cleanup_deadline_preserves_result(self):
        for code in (0, 23):
            with self.subTest(code=code):
                result, _ = asyncio.run(self.exercise(close_elapsed=4.999, exit_code=code))
                self.assertEqual(result.returncode, code)
                self.assertEqual(result.stdout, b"private-stdout")
                self.assertEqual(result.stderr, b"private-stderr")

    def test_already_reaped_child_at_cleanup_deadline_is_rejected(self):
        self.reject(close_elapsed=5.0)

    def test_already_reaped_child_after_cleanup_deadline_is_rejected(self):
        self.reject(close_elapsed=6.0)

    def test_nonzero_result_cannot_bypass_cleanup_deadline(self):
        self.reject(close_elapsed=5.0, exit_code=23)

    def test_close_consumes_same_cleanup_budget_as_reap(self):
        _, waits = asyncio.run(self.exercise(close_elapsed=4.0))
        self.assertEqual(waits, [1.0, 0.5, 1.0])

    def test_early_deferred_reap_preserves_original_failure(self):
        self.reject(reason=engine.FailureReason.OUTPUT_LIMIT,
                    prior_failure=engine.FailureReason.OUTPUT_LIMIT, exit_elapsed=4.999)

    def test_late_deferred_reap_dominates_original_failure(self):
        for reason in (engine.FailureReason.OUTPUT_LIMIT, engine.FailureReason.EXECUTION):
            for elapsed in (5.0, 5.001):
                with self.subTest(reason=reason, elapsed=elapsed):
                    self.reject(prior_failure=reason, exit_elapsed=elapsed)

    def test_late_cleanup_dominates_already_observed_capture_failure(self):
        self.reject(prior_failure=engine.FailureReason.OUTPUT_LIMIT, close_elapsed=5.0)

    def test_late_cleanup_dominates_execution_timeout(self):
        self.reject(completion=101.0, close_elapsed=5.0)

    def test_early_cleanup_preserves_execution_timeout(self):
        self.reject(reason=engine.FailureReason.TIMEOUT, completion=101.0, close_elapsed=0.1)

    def test_close_error_is_redacted_and_still_waits_for_exit(self):
        self.reject(prior_failure=engine.FailureReason.EXECUTION, close_error=True,
                    exit_elapsed=0.1)

    def test_zero_cleanup_cost_preserves_result(self):
        result, waits = asyncio.run(self.exercise())
        self.assertIsInstance(result, subprocess.CompletedProcess)
        self.assertEqual(waits[-1], engine.CLEANUP_TIMEOUT_SECONDS)


class CleanupDeadlineContractTests(unittest.TestCase):
    def test_native_and_three_release_gates_reject_cleanup_deadline_regressions(self):
        from tools.ci import validate_release_production_gate as release
        from tools.ci import validate_kubernetes_production_contract as kubernetes
        from tools.ci import validate_azure_key_vault_verifier_runtime_contract as azure
        target = ROOT / "tools/ci/bounded_verifier_process.py"
        collector = target.read_text(encoding="utf-8")
        adapter = (ROOT / "tools/ci/run_bounded_process.py").read_text(encoding="utf-8")
        helper = (ROOT / "tools/ci/remote_buildkit_boundary.py").read_text(encoding="utf-8")
        read_text = Path.read_text
        mutations = (
            ("cleanup_deadline = loop.time() + CLEANUP_TIMEOUT_SECONDS", "cleanup_deadline = 1e20"),
            ("max(0, cleanup_deadline - loop.time())", "CLEANUP_TIMEOUT_SECONDS"),
            ("if loop.time() >= cleanup_deadline:", "if False:"),
            ("if loop.time() >= cleanup_deadline:", "if loop.time() > cleanup_deadline:"),
        )
        for before, after in mutations:
            self.assertEqual(collector.count(before), 1)
            modified = collector.replace(before, after)
            def read(path, *args, **kwargs):
                return modified if path == target else read_text(path, *args, **kwargs)
            validators = (
                lambda: kubernetes.validate_bounded_native_process_contract(adapter, modified),
                lambda: release.validate_remote_buildkit_helper(ROOT),
                lambda: kubernetes.validate(ROOT),
                lambda: azure.validate_remote_buildkit_helper(helper, modified),
            )
            for number, validate in enumerate(validators):
                with self.subTest(mutation=before, validator=number), mock.patch.object(Path, "read_text", read):
                    if number == 2:
                        # Kubernetes' strict source reader uses bytes, not read_text.
                        read_bytes = Path.read_bytes
                        def bytes_read(path):
                            return modified.encode("utf-8") if path == target else read_bytes(path)
                        with mock.patch.object(Path, "read_bytes", bytes_read):
                            with self.assertRaises(ValueError):
                                validate()
                    else:
                        with self.assertRaises(ValueError):
                            validate()


if __name__ == "__main__":
    unittest.main()
