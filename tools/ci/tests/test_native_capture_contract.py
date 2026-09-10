from pathlib import Path
import unittest
from unittest import mock

from tools.ci import validate_kubernetes_production_contract as policy

ROOT = Path(__file__).resolve().parents[3]


class NativeCaptureContractTests(unittest.TestCase):
    def setUp(self):
        self.runner = (ROOT / "tools/ci/run_bounded_process.py").read_text(encoding="utf-8")
        self.capture = (ROOT / "tools/ci/bounded_verifier_process.py").read_text(encoding="utf-8")

    def validate(self, runner=None, capture=None):
        policy.validate_bounded_native_process_contract(
            self.runner if runner is None else runner,
            self.capture if capture is None else capture)

    def reject(self, part, before, after):
        source = getattr(self, part)
        self.assertEqual(source.count(before), 1, "mutation must reach the exact real boundary")
        with self.assertRaisesRegex(ValueError, "bounded native"):
            self.validate(**{part: source.replace(before, after)})

    def test_current_real_implementation_passes(self):
        self.validate()

    def test_output_limit_cannot_be_increased(self):
        self.reject("runner", "MAX_OUTPUT_BYTES = 4 * 1024 * 1024", "MAX_OUTPUT_BYTES = 1024 * 1024 * 1024")

    def test_native_final_target_pinning_cannot_be_removed(self):
        self.reject("runner", "executable=resolve_native_executable(command[0])", "executable=None")

    def test_runner_timeout_cannot_be_omitted(self):
        self.reject("runner", "timeout=timeout_seconds", "timeout=3600")

    def test_runner_capture_limit_cannot_be_omitted(self):
        self.reject("runner", "maximum=MAX_OUTPUT_BYTES", "maximum=1024 ** 4")

    def test_implicit_shell_cannot_be_enabled(self):
        self.reject("capture", "shell=False", "shell=True")

    def test_stdin_cannot_be_inherited(self):
        self.reject("capture", "stdin=subprocess.DEVNULL", "stdin=None")

    def test_independent_output_capacity_guard_cannot_be_removed(self):
        self.reject("capture", "len(data) > self.maximum - len(self.buffers[fd])", "False")

    def test_failed_capture_cannot_keep_partial_buffers(self):
        self.reject("capture", "buffer.clear()", "pass")

    def test_exit_without_pipe_eof_cannot_be_accepted(self):
        self.reject("capture", "self.exited.done() and not self.open_pipes and not self.done.done()", "self.exited.done() and not self.done.done()")

    def test_owned_process_and_pipe_close_cannot_be_removed(self):
        self.reject("capture", "transport.close()", "pass")

    def test_cleanup_wait_cannot_be_unbounded(self):
        self.reject("capture", "await asyncio.wait_for(asyncio.shield(capture.exited),\n                                           max(0, cleanup_deadline - loop.time()))", "await capture.exited")

    def test_cleanup_timeout_cannot_be_increased(self):
        self.reject("capture", "CLEANUP_TIMEOUT_SECONDS = 5.0", "CLEANUP_TIMEOUT_SECONDS = 600.0")

    def test_total_launch_and_drain_deadline_cannot_be_reset(self):
        self.reject("capture", "max(0, deadline - loop.time())", "timeout")

    def test_capture_failure_cannot_become_cli_success(self):
        self.reject("runner", "return CAPTURE_FAILURE_EXIT_CODE", "return 0")

    def test_full_repository_gate_reaches_the_real_bounded_boundary(self):
        with mock.patch.object(policy, "validate_bounded_native_process_contract", side_effect=ValueError("native-boundary-sentinel")) as boundary:
            with self.assertRaisesRegex(ValueError, "native-boundary-sentinel"):
                policy.validate(ROOT)
        boundary.assert_called_once_with(self.runner, self.capture)


if __name__ == "__main__":
    unittest.main()
