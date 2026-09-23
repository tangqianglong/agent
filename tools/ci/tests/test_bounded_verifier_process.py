from __future__ import annotations

import asyncio
import contextlib
import io
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch

from tools.ci import bounded_verifier_process as gate
from tools.ci import validate_node_release_distribution as release
from tools.ci.tests import inherited_pipe_fixture


class CaptureTests(unittest.TestCase):
    def setUp(self):
        self.loop = asyncio.new_event_loop()
        self.addCleanup(self.loop.close)
        self.capture = gate._Capture(self.loop, 8)

    def test_independent_limits_accept_exact_bytes(self):
        self.capture.pipe_data_received(1, b"1234")
        self.capture.pipe_data_received(2, b"abcdefgh")
        self.capture.pipe_data_received(1, b"5678")
        self.assertEqual(self.capture.buffers, {1: b"12345678", 2: b"abcdefgh"})
        self.assertFalse(self.capture.failed)

    def test_reject_one_byte_over_either_pipe(self):
        for fd in (1, 2):
            with self.subTest(fd=fd):
                capture = gate._Capture(self.loop, 8)
                capture.pipe_data_received(fd, b"12345678")
                capture.pipe_data_received(fd, b"9")
                self.assertTrue(capture.failed)
                self.assertTrue(capture.done.done())
                self.assertEqual(capture.buffers, {1: b"", 2: b""})

    def test_reject_large_single_callback_before_extending(self):
        self.capture.pipe_data_received(1, b"x" * 100_000)
        self.assertTrue(self.capture.failed)
        self.assertEqual(self.capture.buffers[1], b"")

    def test_failure_is_sticky_and_discarded_data_is_not_retained(self):
        self.capture.pipe_data_received(1, b"x" * 9)
        for _ in range(20):
            self.capture.pipe_data_received(2, b"secret")
        self.assertEqual(self.capture.buffers, {1: b"", 2: b""})
        self.assertTrue(self.capture.failed)

    def test_unexpected_diagnostic_descriptor_rejected(self):
        self.capture.pipe_data_received(0, b"unexpected")
        self.assertTrue(self.capture.failed)

    def test_exit_does_not_mean_pipe_eof(self):
        self.capture.process_exited()
        self.assertFalse(self.capture.done.done())
        self.capture.pipe_connection_lost(1, None)
        self.assertFalse(self.capture.done.done())
        self.capture.pipe_connection_lost(2, None)
        self.assertTrue(self.capture.done.done())

    def test_eofs_do_not_mean_exit(self):
        for fd in (1, 2):
            self.capture.pipe_connection_lost(fd, None)
        self.assertFalse(self.capture.done.done())
        self.capture.process_exited()
        self.assertTrue(self.capture.done.done())

    def test_trailing_data_after_exit_is_still_checked(self):
        self.capture.pipe_data_received(1, b"12345678")
        self.capture.process_exited()
        self.capture.pipe_data_received(1, b"9")
        self.assertTrue(self.capture.failed)

    def test_pipe_read_error_rejected(self):
        self.capture.pipe_connection_lost(2, OSError("secret path"))
        self.assertTrue(self.capture.failed)

    def test_connection_error_rejected(self):
        self.capture.connection_lost(OSError("secret path"))
        self.assertTrue(self.capture.failed)

    def test_duplicate_completion_callbacks_safe(self):
        for _ in range(2):
            for fd in (0, 1, 2):
                self.capture.pipe_connection_lost(fd, None)
            self.capture.process_exited()
        self.assertTrue(self.capture.done.done())
        self.assertFalse(self.capture.failed)


class ConfigurationTests(unittest.TestCase):
    def test_invalid_limits_rejected_before_launch(self):
        for maximum in (0, -1, 1.0, True, None):
            for timeout in (1,):
                with self.subTest(maximum=maximum), self.assertRaises(gate.BoundedProcessError):
                    gate.run_bounded([], cwd=Path.cwd(), env={}, maximum=maximum, timeout=timeout)

    def test_invalid_timeouts_rejected_before_launch(self):
        for timeout in (0, -1, float("inf"), float("nan"), True, "1", None):
            with self.subTest(timeout=timeout), self.assertRaises(gate.BoundedProcessError):
                gate.run_bounded([], cwd=Path.cwd(), env={}, maximum=1, timeout=timeout)

    def test_active_loop_rejected_without_coroutine_or_thread(self):
        async def caller():
            with self.assertRaises(gate.BoundedProcessError):
                gate.run_bounded([], cwd=Path.cwd(), env={}, maximum=1, timeout=1)
        asyncio.run(caller())

    def test_error_does_not_include_command_output_or_path(self):
        error = gate.BoundedProcessError()
        self.assertEqual(str(error), gate.REJECTION)
        self.assertIsInstance(error, subprocess.SubprocessError)

    def test_cli_rejects_bound_failure_without_receipt_or_diagnostics(self):
        with patch.object(release, "verify_distribution", side_effect=gate.BoundedProcessError()):
            args = [arg for name in ("image", "manifest", "signature", "keyring", "gpgv", "scratch")
                    for arg in ("--" + name, "synthetic-private-path")]
            out, err = io.StringIO(), io.StringIO()
            with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
                self.assertEqual(release.main(args), 1)
            self.assertEqual(out.getvalue(), "")
            self.assertEqual(err.getvalue(), release.REJECTION + "\n")


class RealOwnedProcessTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="bounded-verifier-")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.captures = []
        original = gate._Capture.connection_made
        def observe(capture, transport):
            self.captures.append(capture)
            original(capture, transport)
        self.observer = patch.object(gate._Capture, "connection_made", observe)
        self.observer.start()
        self.addCleanup(self.observer.stop)

    def run_child(self, code, *, timeout=5, maximum=1024):
        return gate.run_bounded([sys.executable, "-B", "-c", code], cwd=self.root,
                                env=dict(os.environ), timeout=timeout, maximum=maximum)

    def assert_reaped(self):
        self.assertTrue(self.captures)
        for capture in self.captures:
            self.assertTrue(capture.exited.done())
            self.assertIsNotNone(capture.transport.get_returncode())
            self.assertTrue(capture.transport.is_closing())
            for fd in (1, 2):
                self.assertTrue(capture.transport.get_pipe_transport(fd).is_closing())
            self.assertTrue(all(len(value) <= 1024 for value in capture.buffers.values()))

    def test_complete_both_pipes_exact_bound_and_nonzero_exit(self):
        result = self.run_child("import os; os.write(1,b'x'*1024); os.write(2,b'y'*1024); raise SystemExit(7)")
        self.assertEqual(result.returncode, 7)
        self.assertEqual(result.stdout, b"x" * 1024)
        self.assertEqual(result.stderr, b"y" * 1024)
        self.assert_reaped()

    def test_empty_output_and_closed_stdin(self):
        result = self.run_child("import sys; assert sys.stdin.buffer.read()==b''")
        self.assertEqual((result.returncode, result.stdout, result.stderr), (0, b"", b""))
        self.assert_reaped()

    def test_stdout_flood_rejected_and_owned_child_reaped(self):
        with self.assertRaises(gate.BoundedProcessError):
            self.run_child("import os\nwhile True: os.write(1,b'x'*65536)")
        self.assert_reaped()

    def test_stderr_flood_rejected_and_owned_child_reaped(self):
        with self.assertRaises(gate.BoundedProcessError):
            self.run_child("import os\nwhile True: os.write(2,b'x'*65536)")
        self.assert_reaped()

    def test_both_pipes_flood_does_not_deadlock(self):
        with self.assertRaises(gate.BoundedProcessError):
            self.run_child("import os\nwhile True: os.write(1,b'x'*512); os.write(2,b'y'*512)")
        self.assert_reaped()

    def test_one_extra_byte_is_not_truncated_to_success(self):
        for fd in (1, 2):
            with self.subTest(fd=fd), self.assertRaises(gate.BoundedProcessError):
                self.run_child(f"import os; os.write({fd},b'x'*1025)")
        self.assert_reaped()

    def test_timeout_reaps_silent_owned_child(self):
        start = time.monotonic()
        with self.assertRaises(gate.BoundedProcessError):
            self.run_child("import time; time.sleep(60)", timeout=0.5)
        self.assertLess(time.monotonic() - start, 5)
        self.assert_reaped()

    def test_timeout_covers_exit_even_after_pipe_eof(self):
        with self.assertRaises(gate.BoundedProcessError):
            self.run_child("import os,time; os.close(1); os.close(2); time.sleep(60)", timeout=0.5)
        self.assert_reaped()

    def test_missing_executable_fixed_redacted_error(self):
        with self.assertRaises(gate.BoundedProcessError) as caught:
            gate.run_bounded([str(self.root / "synthetic-secret-missing.exe")], cwd=self.root,
                             env={}, timeout=1, maximum=1024)
        self.assertEqual(str(caught.exception), gate.REJECTION)
        self.assertIsNone(caught.exception.__cause__)
        self.assertTrue(caught.exception.__suppress_context__)

    def test_binary_diagnostics_preserved_without_text_decoding(self):
        result = self.run_child("import os; os.write(1,bytes(range(256))*4)")
        self.assertEqual(result.stdout, bytes(range(256)) * 4)
        self.assert_reaped()

    def test_cancellation_reaps_owned_child_without_pending_tasks(self):
        async def caller():
            task = asyncio.create_task(gate._run(
                [sys.executable, "-B", "-c", "import time; time.sleep(60)"],
                cwd=self.root, env=dict(os.environ), timeout=5, maximum=1024))
            while not self.captures and not task.done():
                await asyncio.sleep(0.005)
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task
            await asyncio.sleep(0)
            self.assertFalse([other for other in asyncio.all_tasks()
                              if other is not asyncio.current_task() and not other.done()])
        asyncio.run(caller())
        self.assert_reaped()

    def test_inherited_descendant_pipe_does_not_extend_deadline(self):
        # The fixture descendant is self-terminating. No PID discovery/termination
        # is used; production containment of descendants is explicitly not claimed.
        code = inherited_pipe_fixture.command(self.root, completion_delay_seconds=8)
        start = time.monotonic()
        with self.assertRaises(gate.BoundedProcessError):
            self.run_child(code, timeout=5.0)
        self.assertLess(time.monotonic() - start, 8)
        self.assert_reaped()
        started = self.root / "descendant-started"
        finished = self.root / "descendant-finished"
        self.assertFalse(finished.exists())
        start_deadline = time.monotonic() + 2
        while not started.exists() and time.monotonic() < start_deadline:
            time.sleep(0.02)
        self.assertEqual(started.read_bytes(), b"started")
        self.assertFalse(finished.exists())
        deadline = time.monotonic() + 10
        while not finished.exists() and time.monotonic() < deadline:
            time.sleep(0.02)
        self.assertEqual(finished.read_bytes(), b"done")

    def test_repeated_failures_followed_by_success(self):
        for _ in range(4):
            with self.assertRaises(gate.BoundedProcessError):
                self.run_child("import os; os.write(2,b'x'*1025)")
        self.assertEqual(self.run_child("print('ok')").stdout.strip(), b"ok")
        self.assert_reaped()


if __name__ == "__main__":
    unittest.main()
