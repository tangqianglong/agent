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
from unittest import mock

from tools.ci import bounded_verifier_process as engine
from tools.ci import run_bounded_process as runner

LIMIT = 4 * 1024 * 1024


class ActualNativeCaptureTests(unittest.TestCase):
    def invoke(self, code, *, timeout=3, cwd=None):
        return subprocess.run(
            [sys.executable, "-B", str(Path(runner.__file__).resolve()),
             "--timeout-seconds", str(timeout), "--", sys.executable, "-B", "-c", code],
            cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=10, check=False)

    def test_exact_independent_limits_and_nonzero_exit_preserved(self):
        result = self.invoke(f"import os; os.write(1,b'x'*{LIMIT}); os.write(2,b'y'*{LIMIT}); raise SystemExit(23)")
        self.assertEqual(result.returncode, 23)
        self.assertEqual(result.stdout, b"x" * LIMIT)
        self.assertEqual(result.stderr, b"y" * LIMIT)

    def test_one_byte_over_either_limit_is_rejected_not_truncated_to_success(self):
        for fd in (1, 2):
            with self.subTest(fd=fd):
                result = self.invoke(f"import os; os.write({fd},b'P'*{LIMIT + 1})")
                self.assertEqual(result.returncode, 125)
                self.assertEqual(result.stdout, b"")
                self.assertIn(b"capture", result.stderr)
                self.assertLess(len(result.stderr), 512)
                self.assertNotIn(b"PPPP", result.stderr)

    def test_overflow_discards_other_stream_partial_private_bytes(self):
        result = self.invoke(f"import os; os.write(1,b'private-prefix'); os.write(2,b'Q'*{LIMIT + 1})")
        self.assertEqual(result.returncode, 125)
        self.assertEqual(result.stdout, b"")
        self.assertNotIn(b"private-prefix", result.stderr)
        self.assertNotIn(b"QQQQ", result.stderr)

    def test_two_stream_pressure_is_rejected_without_deadlock(self):
        code = f"import os\nfor _ in range({LIMIT // 4096 + 2}): os.write(1,b'x'*4096); os.write(2,b'y'*4096)"
        result = self.invoke(code)
        self.assertEqual(result.returncode, 125)
        self.assertEqual(result.stdout, b"")
        self.assertLess(len(result.stderr), 512)

    def test_timeout_discards_partial_output(self):
        result = self.invoke("import os,time; os.write(1,b'private-out'); os.write(2,b'private-err'); time.sleep(30)", timeout=0.5)
        self.assertEqual(result.returncode, 124)
        self.assertEqual(result.stdout, b"")
        self.assertIn(b"timed out after 0.5 seconds", result.stderr)
        self.assertNotIn(b"private-", result.stderr)

    def test_pipe_eof_without_process_exit_is_still_timed_out(self):
        started = time.monotonic()
        result = self.invoke("import os,time; os.close(1); os.close(2); time.sleep(30)", timeout=0.5)
        self.assertEqual(result.returncode, 124)
        self.assertLess(time.monotonic() - started, 3)

    def test_descendant_pipe_does_not_extend_owned_child_deadline(self):
        # Self-terminating fixture; no PID discovery/kill and no process-tree containment claim.
        with tempfile.TemporaryDirectory(prefix="native-capture-") as directory:
            root = Path(directory)
            marker = root / "descendant-finished"
            # Windows keeps the child's working directory open until process exit.
            # Release that directory before atomically publishing the completion marker;
            # observing a marker is not evidence that the self-terminating child exited.
            descendant = (
                "import os,time; from pathlib import Path; time.sleep(2); "
                + "os.chdir(" + repr(str(root.parent)) + "); "
                + "marker=Path(" + repr(str(marker)) + "); "
                + "stage=marker.with_suffix('.ready'); stage.write_bytes(b'done'); stage.replace(marker)"
            )
            code = ("import subprocess,sys; subprocess.Popen([sys.executable,'-B','-c'," + repr(descendant)
                    + "],stdout=sys.stdout,stderr=sys.stderr)")
            try:
                result = self.invoke(code, timeout=0.5, cwd=root)
                self.assertEqual(result.returncode, 124)
                self.assertFalse(marker.exists(), "runner waited for descendant pipe EOF")
                self.assertEqual(result.stdout, b"")
            finally:
                deadline = time.monotonic() + 6
                while not marker.exists() and time.monotonic() < deadline:
                    time.sleep(0.02)
                self.assertEqual(marker.read_bytes(), b"done")

    def test_binary_output_is_not_decoded_or_corrupted(self):
        result = self.invoke("import os; os.write(1,bytes(range(256))); os.write(2,b'\\xff\\x00'); raise SystemExit(7)")
        self.assertEqual(result.returncode, 7)
        self.assertEqual(result.stdout, bytes(range(256)))
        self.assertEqual(result.stderr, b"\xff\x00")


class SharedEngineReasonAndPinningTests(unittest.TestCase):
    def run_child(self, code, *, timeout=2, maximum=1024):
        return engine.run_bounded([sys.executable, "-B", "-c", code], cwd=Path.cwd(),
                                  env=dict(os.environ), timeout=timeout, maximum=maximum)

    def assert_reason(self, error, name):
        self.assertEqual(str(error), engine.REJECTION)
        self.assertEqual(error.reason, getattr(engine.FailureReason, name))
        self.assertIsNone(error.__cause__)

    def test_timeout_reason_retains_redaction(self):
        with self.assertRaises(engine.BoundedProcessError) as caught:
            self.run_child("import time; time.sleep(30)", timeout=0.2)
        self.assert_reason(caught.exception, "TIMEOUT")

    def test_output_limit_reason_retains_redaction(self):
        for fd in (1, 2):
            with self.subTest(fd=fd), self.assertRaises(engine.BoundedProcessError) as caught:
                self.run_child(f"import os; os.write({fd},b'secret'*200)")
            self.assert_reason(caught.exception, "OUTPUT_LIMIT")

    def test_missing_executable_reason_retains_redaction(self):
        with self.assertRaises(engine.BoundedProcessError) as caught:
            engine.run_bounded([str(Path.cwd() / "private-missing-native.exe")], cwd=Path.cwd(),
                               env=dict(os.environ), timeout=1, maximum=1024)
        self.assert_reason(caught.exception, "NOT_FOUND")
        self.assertNotIn("private-", str(caught.exception))

    def test_exact_native_executable_overrides_only_dispatch_not_argv(self):
        argument = "space & | %PATH% ^ < >"
        command = ["not-a-dispatchable-executable", "-B", "-c", "import sys; print(sys.argv[1])", argument]
        result = engine.run_bounded(command, cwd=Path.cwd(), env=dict(os.environ),
                                    timeout=2, maximum=1024, executable=sys.executable)
        self.assertEqual(result.returncode, 0)
        self.assertEqual(result.stdout.decode().strip(), argument)
        self.assertIs(result.args, command)

    def test_cleanup_failure_reason_is_redacted_and_dominates_success(self):
        async def caller():
            loop = asyncio.get_running_loop()
            async def launch(factory, *args, **kwargs):
                capture = factory()
                transport = mock.Mock()
                transport.get_returncode.return_value = 0
                transport.close.side_effect = OSError("private-cleanup-path")
                capture.connection_made(transport)
                capture.process_exited()
                capture.pipe_connection_lost(1, None)
                capture.pipe_connection_lost(2, None)
                return transport, capture
            with mock.patch.object(loop, "subprocess_exec", side_effect=launch):
                with self.assertRaises(engine.BoundedProcessError) as caught:
                    await engine._run(["never-launched"], cwd=Path.cwd(), env={}, timeout=1, maximum=1024)
            self.assert_reason(caught.exception, "CLEANUP")
        asyncio.run(caller())

    def test_capture_or_cleanup_error_cannot_be_success_or_timeout(self):
        for reason_name in ("OUTPUT_LIMIT", "CLEANUP", "EXECUTION"):
            with self.subTest(reason=reason_name):
                reason = getattr(engine.FailureReason, reason_name)
                with (mock.patch.object(runner, "run_bounded", side_effect=engine.BoundedProcessError(reason)),
                      contextlib.redirect_stderr(io.StringIO()) as errors,
                      contextlib.redirect_stdout(io.StringIO()) as output):
                    self.assertEqual(runner.run(2, [sys.executable, "private-argument"]), 125)
                self.assertEqual(output.getvalue(), "")
                self.assertNotIn("private-argument", errors.getvalue())


if __name__ == "__main__":
    unittest.main()
