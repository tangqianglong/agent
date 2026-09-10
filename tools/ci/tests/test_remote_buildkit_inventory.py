from __future__ import annotations

import contextlib
import io
import json
import subprocess
import sys
import time
import unittest
from pathlib import Path
from unittest import mock

from tools.ci.tests.test_remote_buildkit_boundary import remote_buildkit as gate


CONTAINER = "coding-agent-primary-buildkit-123-1"
BUILDER = "coding-agent-primary-123-1"
CONTAINERS = ("docker", "container", "ls", "--all", "--no-trunc", "--format", "{{json .Names}}")
BUILDERS = ("docker", "buildx", "ls", "--no-trunc", "--format", "json")


def result(stdout="", *, code=0, stderr=""):
    return subprocess.CompletedProcess([], code, stdout, stderr)


def builder_line(name="default", **extra):
    return json.dumps(dict(Name=name, Current=False, Driver="remote", Nodes=[], **extra)) + "\n"


def inspect(kind):
    return ("docker", kind, "inspect", CONTAINER if kind == "container" else BUILDER)


class InventoryTests(unittest.TestCase):
    def test_exit_one_is_unknown_not_absence(self):
        for kind in ("container", "buildx"):
            with self.subTest(kind=kind), mock.patch.object(
                gate, "run", return_value=result(code=1, stderr="private-socket-error")
            ):
                with self.assertRaises(gate.BoundaryError) as caught:
                    gate.resource_exists(inspect(kind))
                self.assertNotIn("private-socket-error", str(caught.exception))

    def test_other_nonzero_statuses_are_redacted(self):
        for code in (-9, 2, 125):
            with self.subTest(code=code), mock.patch.object(
                gate, "run", return_value=result(code=code, stderr="private-daemon-error")
            ):
                with self.assertRaises(gate.BoundaryError) as caught:
                    gate.resource_exists(inspect("container"))
                self.assertNotIn("private-daemon-error", str(caught.exception))

    def test_empty_successful_container_inventory_proves_absence(self):
        with mock.patch.object(gate, "run", return_value=result()) as run:
            self.assertFalse(gate.resource_exists(inspect("container")))
        run.assert_called_once_with(CONTAINERS, check=False)

    def test_complete_container_inventory_matches_exact_names_not_alias_suffixes(self):
        for names, expected in (
            (CONTAINER, True),
            (CONTAINER + ",parent/link", True),
            ("parent,parent/" + CONTAINER, False),
            (CONTAINER + "-peer", False),
            ("UPPERCASE", False),
        ):
            with self.subTest(names=names), mock.patch.object(
                gate, "run", return_value=result(json.dumps(names) + "\n")
            ):
                self.assertIs(gate.resource_exists(inspect("container")), expected)

    def test_builder_inventory_is_json_not_node_or_current_marker_output(self):
        payload = builder_line() + json.dumps({"Name": BUILDER, "Current": True,
                   "Nodes": [{"Name": "not-the-builder"}]}) + "\n"
        with mock.patch.object(gate, "run", return_value=result(payload)) as run:
            self.assertTrue(gate.resource_exists(inspect("buildx")))
        run.assert_called_once_with(BUILDERS, check=False)
        payload = json.dumps({"Name": "default", "Current": True,
                             "Nodes": [{"Name": BUILDER}]}) + "\n"
        with mock.patch.object(gate, "run", return_value=result(payload)):
            self.assertFalse(gate.resource_exists(inspect("buildx")))

    def test_unreachable_listed_builder_is_still_present(self):
        with mock.patch.object(gate, "run", return_value=result(
            builder_line(BUILDER, Err="cannot reach daemon")
        )):
            self.assertTrue(gate.resource_exists(inspect("buildx")))

    def test_builder_absence_requires_complete_nonempty_inventory(self):
        with mock.patch.object(gate, "run", return_value=result(builder_line())):
            self.assertFalse(gate.resource_exists(inspect("buildx")))
        with mock.patch.object(gate, "run", return_value=result()):
            with self.assertRaises(gate.BoundaryError):
                gate.resource_exists(inspect("buildx"))

    def test_malformed_container_inventory_never_proves_absence(self):
        for payload in ('[]\n', '{}\n', 'null\n', '1\n', '""\n', '"one"',
                        '"one"\n\n', '"one"\nnot-json\n', '"one"\n"one"\n',
                        '"one,two"\n', '"one,one/link,one/link"\n',
                        '"one/link"\n', '"one with space"\n', '"/one"\n'):
            with self.subTest(payload=payload), mock.patch.object(gate, "run", return_value=result(payload)):
                with self.assertRaises(gate.BoundaryError):
                    gate.resource_exists(inspect("container"))

    def test_malformed_builder_inventory_never_proves_absence(self):
        for payload in ('[]\n', 'null\n', '"default"\n', '{}\n',
                        '{"Name":"default"}\n', '{"Name":1,"Current":true}\n',
                        '{"Name":"","Current":true}\n', '{"Name":"default","Current":1}\n',
                        '{"Name":"x","Name":"default","Current":false}\n',
                        '{"Name":"default","Current":true,"Nested":{"x":1,"x":2}}\n',
                        '{"Name":"default","Current":true,"x":NaN}\n',
                        builder_line() + builder_line(), builder_line().rstrip("\n"),
                        builder_line() + "{truncated\n", builder_line() + "\n", '[' * 2000 + '\n'):
            with self.subTest(payload=payload[:100]), mock.patch.object(gate, "run", return_value=result(payload)):
                with self.assertRaises(gate.BoundaryError):
                    gate.resource_exists(inspect("buildx"))

    def test_invalid_or_unreviewed_resource_command_is_not_executed(self):
        for command in (("docker", "image", "inspect", "x"),
                        ("docker", "container", "inspect", "../escape"),
                        ("docker", "buildx", "inspect", BUILDER, "--bootstrap")):
            with self.subTest(command=command), mock.patch.object(gate, "run") as run:
                with self.assertRaises(gate.BoundaryError):
                    gate.resource_exists(command)
                run.assert_not_called()

    def test_unknown_initial_absence_never_starts_privileged_daemon(self):
        with mock.patch.object(gate, "run", return_value=result(code=1)) as run, mock.patch.object(
            gate, "write_github_output"
        ) as output:
            with self.assertRaises(gate.BoundaryError):
                gate.start(CONTAINER, Path("unused"))
        run.assert_called_once_with(CONTAINERS, check=False)
        output.assert_not_called()

    def test_cleanup_never_reports_success_for_any_failed_inventory_phase(self):
        for failed_phase in range(4):
            calls = []
            phase = 0
            def execute(command, *, check=True):
                nonlocal phase
                calls.append(command)
                if command in (BUILDERS, CONTAINERS):
                    current = phase
                    phase += 1
                    if current == failed_phase:
                        return result(code=1, stderr="private-error")
                    if command == BUILDERS:
                        return result(builder_line(BUILDER if current == 0 else "default"))
                    return result(json.dumps(CONTAINER) + "\n" if current == 1 else "")
                return result()
            with self.subTest(phase=failed_phase), mock.patch.object(gate, "run", side_effect=execute):
                with self.assertRaises(gate.BoundaryError):
                    gate.cleanup(CONTAINER, BUILDER)
                self.assertEqual(phase, 4)
                self.assertEqual(calls[-2:], [BUILDERS, CONTAINERS])
                if failed_phase == 0:
                    self.assertNotIn(("docker", "buildx", "rm", BUILDER), calls)
                    self.assertIn(("docker", "container", "rm", "--force", CONTAINER), calls)
                if failed_phase == 1:
                    self.assertNotIn(("docker", "container", "rm", "--force", CONTAINER), calls)

    def test_cleanup_accepts_genuinely_absent_resources(self):
        with mock.patch.object(gate, "run", side_effect=(
            result(builder_line()), result(), result(builder_line()), result()
        )) as run:
            gate.cleanup(CONTAINER, BUILDER)
        self.assertEqual([c.args[0] for c in run.call_args_list],
                         [BUILDERS, CONTAINERS, BUILDERS, CONTAINERS])

    def test_cleanup_removes_observed_resources_then_rechecks_full_inventories(self):
        with mock.patch.object(gate, "run", side_effect=(
            result(builder_line(BUILDER)), result(),
            result(json.dumps(CONTAINER) + "\r\n"), result(),
            result(builder_line()), result()
        )) as run:
            gate.cleanup(CONTAINER, BUILDER)
        self.assertEqual([c.args[0] for c in run.call_args_list], [
            BUILDERS, ("docker", "buildx", "rm", BUILDER), CONTAINERS,
            ("docker", "container", "rm", "--force", CONTAINER), BUILDERS, CONTAINERS,
        ])

    def test_nonzero_inventory_with_plausible_output_is_not_trusted(self):
        for kind, payload in (("container", ""), ("buildx", builder_line())):
            with self.subTest(kind=kind), mock.patch.object(gate, "run", return_value=result(payload, code=1)):
                with self.assertRaises(gate.BoundaryError):
                    gate.resource_exists(inspect(kind))

    def test_late_malformed_record_invalidates_even_an_already_matched_name(self):
        for kind, payload in (("container", json.dumps(CONTAINER) + "\n"),
                              ("buildx", builder_line(BUILDER))):
            with self.subTest(kind=kind), mock.patch.object(gate, "run", return_value=result(payload + "broken\n")):
                with self.assertRaises(gate.BoundaryError):
                    gate.resource_exists(inspect(kind))


class ExecutionBudgetTests(unittest.TestCase):
    def test_exact_per_pipe_limit_succeeds_without_truncation(self):
        with mock.patch.object(gate, "MAX_COMMAND_OUTPUT_BYTES", 4096):
            completed = gate.run([sys.executable, "-B", "-c",
                                 "import os; os.write(1,b'x'*4096); os.write(2,b'y'*4096)"])
        self.assertEqual(completed.stdout, "x" * 4096)
        self.assertEqual(completed.stderr, "y" * 4096)

    def test_either_pipe_overflow_is_failure_even_when_check_false(self):
        for fd in (1, 2):
            with self.subTest(fd=fd), mock.patch.object(gate, "MAX_COMMAND_OUTPUT_BYTES", 4096):
                with self.assertRaises(gate.BoundaryError):
                    gate.run([sys.executable, "-B", "-c", f"import os; os.write({fd},b'x'*4097)"], check=False)

    def test_nonzero_command_is_redacted_and_capture_can_observe_status(self):
        command = [sys.executable, "-B", "-c", "import sys; print('private-output'); sys.exit(7)"]
        with self.assertRaises(gate.BoundaryError) as caught:
            gate.run(command)
        self.assertNotIn("private-output", str(caught.exception))
        self.assertEqual(gate.run(command, check=False).returncode, 7)

    def test_invalid_utf8_on_either_pipe_is_redacted_failure(self):
        for fd in (1, 2):
            with self.subTest(fd=fd), self.assertRaises(gate.BoundaryError) as caught:
                gate.run([sys.executable, "-B", "-c", f"import os; os.write({fd},bytes([255]))"], check=False)
            self.assertNotIn("255", str(caught.exception))

    def test_deadline_terminates_owned_child_without_waiting_for_normal_exit(self):
        before = time.monotonic()
        with mock.patch.object(gate, "COMMAND_TIMEOUT_SECONDS", 0.1):
            with self.assertRaises(gate.BoundaryError):
                gate.run([sys.executable, "-B", "-c", "import time; time.sleep(30)"])
        self.assertLess(time.monotonic() - before, 8)

    def test_main_reports_unknown_absence_as_redacted_failure(self):
        stream = io.StringIO()
        with mock.patch.object(gate, "run", return_value=result(code=1, stderr="private-token")), contextlib.redirect_stderr(stream):
            code = gate.main(["cleanup", "--container", CONTAINER, "--builder", BUILDER])
        self.assertEqual(code, 1)
        self.assertNotIn("private-token", stream.getvalue())

    def test_budget_failure_prevents_evidence_from_partial_result(self):
        with mock.patch.object(gate, "run", side_effect=gate.BoundaryError("bounded failure")), mock.patch.object(
            gate, "write_evidence"
        ) as write:
            for command in (gate.verify, gate.capture):
                with self.assertRaises(gate.BoundaryError):
                    command(CONTAINER, BUILDER, Path("unused"), Path("unused"), "primary")
            write.assert_not_called()


class ReleaseGateTests(unittest.TestCase):
    def test_static_gate_rejects_inventory_and_collector_contract_regressions(self):
        from tools.ci import validate_release_production_gate as release_gate
        root = Path(__file__).resolve().parents[3]
        helper_path = root / "tools/ci/remote_buildkit_boundary.py"
        collector_path = root / "tools/ci/bounded_verifier_process.py"
        read_text = Path.read_text
        cases = (
            (helper_path, "MAX_COMMAND_OUTPUT_BYTES = 4 * 1024 * 1024", "MAX_COMMAND_OUTPUT_BYTES = 0"),
            (helper_path, "result = run_bounded(", "result = subprocess.run("),
            (helper_path, '"--all", "--no-trunc"', '"--no-trunc"'),
            (helper_path, "if result.returncode != 0:", "if result.returncode > 1:"),
            (helper_path, "object_pairs_hook=inventory_object", "object_pairs_hook=dict"),
            (collector_path, "shell=False", "shell=True"),
            (collector_path, "stdin=subprocess.DEVNULL", "stdin=None"),
            (collector_path, "if loop.time() >= deadline:", "if False:"),
        )
        for path, before, after in cases:
            original = read_text(path, encoding="utf-8")
            self.assertIn(before, original)
            mutated = original.replace(before, after, 1)
            def read(candidate, *args, **kwargs):
                return mutated if candidate == path else read_text(candidate, *args, **kwargs)
            with self.subTest(fragment=before), mock.patch.object(Path, "read_text", read):
                with self.assertRaises(ValueError):
                    release_gate.validate_remote_buildkit_helper(root)

    def test_csi_and_azure_release_gates_follow_actual_collector_contract(self):
        from tools.ci import validate_azure_key_vault_verifier_runtime_contract as azure
        from tools.ci import validate_kubernetes_production_contract as kubernetes
        root = Path(__file__).resolve().parents[3]
        read_text = Path.read_text
        for validator in (azure, kubernetes):
            validator.validate(root)
            for relative, before, after in (
                ("tools/ci/remote_buildkit_boundary.py", "result = run_bounded(", "result = subprocess.run("),
                ("tools/ci/bounded_verifier_process.py", "shell=False", "shell=True"),
                ("tools/ci/bounded_verifier_process.py", "stdin=subprocess.DEVNULL", "stdin=None"),
                ("tools/ci/bounded_verifier_process.py", "if loop.time() >= deadline:", "if False:"),
            ):
                target = root / relative
                original = read_text(target, encoding="utf-8")
                self.assertIn(before, original)
                mutated = original.replace(before, after, 1)
                hits = []
                read_bytes = Path.read_bytes
                read_contract = azure.read_text
                def read(path):
                    if path == target:
                        hits.append(path)
                        return mutated.encode("utf-8")
                    return read_bytes(path)
                def read_azure(repository, relative):
                    if repository / relative == target:
                        hits.append(target)
                        return mutated
                    return read_contract(repository, relative)
                patcher = (mock.patch.object(azure, "read_text", read_azure) if validator is azure
                           else mock.patch.object(Path, "read_bytes", read))
                with self.subTest(validator=validator.__name__, fragment=before), patcher:
                    with self.assertRaisesRegex(ValueError, "remote BuildKit|bounded native process capture"):
                        validator.validate(root)
                    self.assertTrue(hits, "mutation must reach the actual source reader")
                    self.assertEqual(set(hits), {target})


if __name__ == "__main__":
    unittest.main()
