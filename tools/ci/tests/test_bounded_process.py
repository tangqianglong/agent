from __future__ import annotations

import subprocess
import sys
import time
import unittest
from pathlib import Path


HELPER = Path(__file__).resolve().parents[1] / "run_bounded_process.py"


class BoundedProcessTests(unittest.TestCase):
    def invoke(self, *arguments: str, timeout: float = 5.0) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(HELPER), *arguments],
            check=False,
            capture_output=True,
            text=True,
            timeout=timeout,
        )

    def test_forwards_stdout_stderr_and_success(self) -> None:
        completed = self.invoke(
            "--timeout-seconds",
            "2",
            "--",
            sys.executable,
            "-c",
            "import sys; print('stdout-ok'); print('stderr-ok', file=sys.stderr)",
        )

        self.assertEqual(0, completed.returncode)
        self.assertEqual("stdout-ok\n", completed.stdout)
        self.assertEqual("stderr-ok\n", completed.stderr)

    def test_preserves_nonzero_exit_code(self) -> None:
        completed = self.invoke(
            "--timeout-seconds",
            "2",
            "--",
            sys.executable,
            "-c",
            "raise SystemExit(23)",
        )

        self.assertEqual(23, completed.returncode)

    def test_kills_timed_out_process_and_returns_124(self) -> None:
        started = time.monotonic()
        completed = self.invoke(
            "--timeout-seconds",
            "0.2",
            "--",
            sys.executable,
            "-c",
            "import time; time.sleep(10)",
        )

        self.assertEqual(124, completed.returncode)
        self.assertLess(time.monotonic() - started, 3.0)
        self.assertIn("timed out after 0.2 seconds", completed.stderr)
        self.assertNotIn("time.sleep(10)", completed.stderr)

    def test_missing_executable_returns_127_without_shell_fallback(self) -> None:
        completed = self.invoke(
            "--timeout-seconds",
            "2",
            "--",
            "coding-agent-command-that-does-not-exist",
        )

        self.assertEqual(127, completed.returncode)
        self.assertIn("executable was not found", completed.stderr)

    def test_rejects_unbounded_or_missing_command(self) -> None:
        excessive = self.invoke("--timeout-seconds", "3601", "--", sys.executable)
        missing = self.invoke("--timeout-seconds", "2", "--")

        self.assertEqual(2, excessive.returncode)
        self.assertIn("at most 3600", excessive.stderr)
        self.assertEqual(2, missing.returncode)
        self.assertIn("a command is required", missing.stderr)


if __name__ == "__main__":
    unittest.main()
