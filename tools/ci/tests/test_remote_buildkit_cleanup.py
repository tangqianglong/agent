from __future__ import annotations

import contextlib
import io
import itertools
import json
import subprocess
import unittest
from pathlib import Path
from unittest import mock

from tools.ci.tests.test_remote_buildkit_boundary import remote_buildkit as gate


ROOT = Path(__file__).resolve().parents[3]
CONTAINER = "coding-agent-primary-buildkit-123-1"
BUILDER = "coding-agent-primary-123-1"
SECRET = "private-daemon-token-must-not-escape"
PHASES = ("builder-list-1", "builder-remove", "container-list-1",
          "container-remove", "builder-list-2", "container-list-2")


class DockerSimulation:
    """Simulate Docker at the collector boundary; no real resources are deleted."""

    def __init__(self, faults=None, *, present=True, survives=(), effect_before_failure=()):
        self.faults = faults or {}
        self.present = {"builder": present, "container": present}
        self.survives = set(survives)
        self.effect_before_failure = set(effect_before_failure)
        self.counts = {"builder": 0, "container": 0}
        self.events = []

    def __call__(self, command, *, cwd, env, timeout, maximum):
        assert cwd == Path.cwd() and isinstance(env, dict)
        assert timeout == 300 and maximum == 4 * 1024 * 1024
        command = tuple(command)
        if command == gate.BUILDER_INVENTORY:
            kind, operation = "builder", "list"
        elif command == gate.CONTAINER_INVENTORY:
            kind, operation = "container", "list"
        elif command == ("docker", "buildx", "rm", BUILDER):
            kind, operation = "builder", "remove"
        elif command == ("docker", "container", "rm", "--force", CONTAINER):
            kind, operation = "container", "remove"
        else:
            raise AssertionError("unexpected command: " + repr(command))
        event = kind + "-" + operation
        if operation == "list":
            self.counts[kind] += 1
            event += "-" + str(self.counts[kind])
        self.events.append(event)
        if event in self.effect_before_failure:
            self.present[kind] = False
        failure = self.faults.get(event)
        if isinstance(failure, BaseException):
            raise failure
        if failure is not None:
            return subprocess.CompletedProcess(command, *failure)
        if operation == "remove":
            if kind not in self.survives:
                self.present[kind] = False
            payload = b""
        elif kind == "builder":
            payload = (json.dumps({"Name": BUILDER if self.present[kind] else "default",
                                   "Current": False}) + "\n").encode()
        else:
            payload = (json.dumps(CONTAINER) + "\n").encode() if self.present[kind] else b""
        return subprocess.CompletedProcess(command, 0, payload, b"")


class CleanupFaultIsolationTests(unittest.TestCase):
    def execute(self, state, *, failure=True):
        with mock.patch.object(gate, "run_bounded", side_effect=state):
            if not failure:
                gate.cleanup(CONTAINER, BUILDER)
                return ""
            with self.assertRaises(gate.BoundaryError) as caught:
                gate.cleanup(CONTAINER, BUILDER)
            text = str(caught.exception)
            self.assertNotIn(SECRET, text)
            return text

    def test_all_six_operational_failure_points_preserve_independent_cleanup_and_postchecks(self):
        for phase in PHASES:
            for failure in ((1, b"", SECRET.encode()), gate.BoundedProcessError(),
                            OSError(SECRET), subprocess.TimeoutExpired([SECRET], 300)):
                with self.subTest(phase=phase, error=type(failure).__name__):
                    state = DockerSimulation({phase: failure})
                    self.execute(state)
                    expected = [p for p in PHASES if not (
                        p == "builder-remove" and phase == "builder-list-1" or
                        p == "container-remove" and phase == "container-list-1")]
                    self.assertEqual(state.events, expected)
                    if not phase.startswith("container-"):
                        self.assertFalse(state.present["container"])
                    if not phase.startswith("builder-"):
                        self.assertFalse(state.present["builder"])

    def test_all_63_nonempty_failure_combinations_remain_fail_closed_without_cross_resource_short_circuit(self):
        for mask in itertools.product((False, True), repeat=len(PHASES)):
            faults = {phase: (1, b"", SECRET.encode()) for phase, failed in zip(PHASES, mask) if failed}
            if not faults:
                continue
            with self.subTest(failed=tuple(faults)):
                state = DockerSimulation(faults)
                self.execute(state)
                expected = [p for p in PHASES if not (
                    p == "builder-remove" and "builder-list-1" in faults or
                    p == "container-remove" and "container-list-1" in faults)]
                self.assertEqual(state.events, expected)
                self.assertEqual(state.counts, {"builder": 2, "container": 2})

    def test_success_and_already_absent_resources_are_verified_independently(self):
        for present in (True, False):
            with self.subTest(present=present):
                state = DockerSimulation(present=present)
                self.execute(state, failure=False)
                self.assertEqual(state.events, list(PHASES) if present else
                                 [p for p in PHASES if "-list-" in p])
                self.assertFalse(any(state.present.values()))

    def test_inventory_corruption_never_authorizes_that_resource_removal(self):
        for kind in ("builder", "container"):
            for payload in (b"broken\n", b'{}', b'{}\n', b'\xff', b'{"Name":"x","Name":"y"}\n'):
                with self.subTest(kind=kind, payload=payload):
                    state = DockerSimulation({kind + "-list-1": (0, payload, b"")})
                    self.execute(state)
                    self.assertNotIn(kind + "-remove", state.events)
                    other = "builder" if kind == "container" else "container"
                    self.assertIn(other + "-remove", state.events)
                    self.assertFalse(state.present[other])
                    self.assertEqual(state.events[-2:], ["builder-list-2", "container-list-2"])

    def test_nonzero_plausible_empty_inventory_still_fails_after_later_absence(self):
        state = DockerSimulation({"builder-list-1": (1, b'{"Name":"default","Current":false}\n', SECRET.encode())},
                                 present=False)
        self.execute(state)
        self.assertEqual(state.events, [p for p in PHASES if "-list-" in p])

    def test_removal_error_is_not_erased_by_successful_later_absence(self):
        for phase in ("builder-remove", "container-remove"):
            with self.subTest(phase=phase):
                state = DockerSimulation({phase: (1, b"", SECRET.encode())}, effect_before_failure=(phase,))
                self.execute(state)
                self.assertFalse(any(state.present.values()))
                self.assertEqual(state.events, list(PHASES))

    def test_every_surviving_resource_is_reported_after_both_postchecks(self):
        for survives in (("builder",), ("container",), ("builder", "container")):
            with self.subTest(survives=survives):
                state = DockerSimulation(survives=survives)
                text = self.execute(state)
                for name in survives:
                    self.assertIn("builder survived" if name == "builder" else "container survived", text)
                self.assertEqual(state.events, list(PHASES))

    def test_expected_operational_error_categories_are_redacted_and_aggregated(self):
        state = DockerSimulation({"builder-list-1": OSError(SECRET),
                                  "container-remove": subprocess.CalledProcessError(1, [SECRET], stderr=SECRET),
                                  "builder-list-2": gate.BoundaryError(SECRET),
                                  "container-list-2": subprocess.SubprocessError(SECRET)})
        text = self.execute(state)
        for stage in ("builder cleanup", "container cleanup", "builder absence verification", "container absence verification"):
            self.assertIn(stage, text)
        self.assertLess(len(text), 600)
        self.assertEqual(state.counts, {"builder": 2, "container": 2})

    def test_cli_exits_nonzero_with_redacted_combined_failure_after_all_postchecks(self):
        state = DockerSimulation({phase: OSError(SECRET) for phase in PHASES})
        output = io.StringIO()
        with mock.patch.object(gate, "run_bounded", side_effect=state), contextlib.redirect_stderr(output):
            code = gate.main(["cleanup", "--container", CONTAINER, "--builder", BUILDER])
        self.assertEqual(code, 1)
        self.assertNotIn(SECRET, output.getvalue())
        self.assertIn("container absence verification", output.getvalue())
        self.assertEqual(state.counts, {"builder": 2, "container": 2})

    def test_both_names_are_validated_before_any_external_command(self):
        for container, builder in (("../escape", BUILDER), (CONTAINER, ""), (CONTAINER, "UPPERCASE")):
            with self.subTest(container=container, builder=builder), mock.patch.object(gate, "run_bounded") as run:
                with self.assertRaises(gate.BoundaryError):
                    gate.cleanup(container, builder)
                run.assert_not_called()

    def test_cancellation_and_programming_errors_are_not_recast_as_operational_success(self):
        for error in (KeyboardInterrupt(), SystemExit(130), AssertionError(SECRET), TypeError(SECRET)):
            with self.subTest(error=type(error).__name__):
                state = DockerSimulation({"builder-list-1": error})
                with mock.patch.object(gate, "run_bounded", side_effect=state):
                    with self.assertRaises(type(error)) as caught:
                        gate.cleanup(CONTAINER, BUILDER)
                self.assertIs(caught.exception, error)
                self.assertEqual(state.events, ["builder-list-1"])


class CleanupReleaseGateTests(unittest.TestCase):
    def test_all_three_release_gates_reject_cleanup_isolation_regressions(self):
        from tools.ci import validate_release_production_gate as release
        from tools.ci import validate_kubernetes_production_contract as kubernetes
        from tools.ci import validate_azure_key_vault_verifier_runtime_contract as azure

        target = ROOT / "tools/ci/remote_buildkit_boundary.py"
        original = target.read_text(encoding="utf-8")
        read_text, read_bytes, read_azure = Path.read_text, Path.read_bytes, azure.read_text
        mutations = (
            ('failures.append("builder cleanup")', 'pass'),
            ('except (BoundaryError, OSError, subprocess.SubprocessError):', 'except (BoundaryError,):'),
            ('if resource_exists(("docker", "container", "inspect", container)):', 'if True:'),
            ('if resource_exists(("docker", "buildx", "inspect", builder)):\n            failures.append',
             'if False:\n            failures.append'),
            ('failures.append("builder cleanup")', 'failures.append("builder cleanup")\n        return'),
            ('failures.append("container cleanup")',
             'failures.append("container cleanup")\n        raise BoundaryError("early exit")'),
            ('if failures:', 'if False:'),
            ('raise BoundaryError("Remote BuildKit cleanup failed: " + "; ".join(failures)) from None',
             'raise BoundaryError("Remote BuildKit cleanup failed: " + "; ".join(failures))'),
        )
        for validator in (release, kubernetes, azure):
            check = (lambda: release.validate_remote_buildkit_helper(ROOT)) if validator is release else (lambda: validator.validate(ROOT))
            check()
            for before, after in mutations:
                self.assertIn(before, original)
                # Restrict mutation to cleanup, not verify/start or another caller.
                prefix, marker, cleanup = original.partition("def cleanup(")
                self.assertIn(before, cleanup)
                candidate = prefix + marker + cleanup.replace(before, after, 1)
                hits = []
                def text_reader(path, *args, **kwargs):
                    if path == target:
                        hits.append(path)
                        return candidate
                    return read_text(path, *args, **kwargs)
                def bytes_reader(path):
                    if path == target:
                        hits.append(path)
                        return candidate.encode("utf-8")
                    return read_bytes(path)
                def azure_reader(repository, relative):
                    if repository / relative == target:
                        hits.append(target)
                        return candidate
                    return read_azure(repository, relative)
                if validator is release:
                    patcher = mock.patch.object(Path, "read_text", text_reader)
                elif validator is kubernetes:
                    patcher = mock.patch.object(Path, "read_bytes", bytes_reader)
                else:
                    patcher = mock.patch.object(azure, "read_text", azure_reader)
                with self.subTest(gate=validator.__name__, mutation=before), patcher:
                    with self.assertRaisesRegex(ValueError, "remote BuildKit"):
                        check()
                    self.assertTrue(hits, "negative control must reach the real source reader")
                    self.assertEqual(set(hits), {target})


if __name__ == "__main__":
    unittest.main()
