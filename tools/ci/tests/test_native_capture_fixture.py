"""Regression for launch-time cwd ownership, including a live Windows redirector."""
from __future__ import annotations

import ast
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

from tools.ci.tests import inherited_pipe_fixture as fixture


class InheritedPipeFixtureTests(unittest.TestCase):
    def launch_arguments(self, root):
        with mock.patch.object(subprocess, "Popen") as start:
            exec(compile(fixture.command(root), "<inherited-pipe-fixture>", "exec"), {})
        start.assert_called_once()
        args, kwargs = start.call_args
        self.assertEqual(len(args), 1)
        return args[0], kwargs

    def test_completion_delay_is_bounded_integer_configuration(self):
        root = Path(tempfile.gettempdir()) / "unused-fixture"
        for value in (0, -1, 31, 1.0, True, None):
            with self.subTest(value=value), self.assertRaises(ValueError):
                fixture.command(root, completion_delay_seconds=value)

    def test_original_native_argv_pipe_inheritance_and_delay_are_preserved(self):
        argv, options = self.launch_arguments(Path(tempfile.gettempdir()) / "unused-fixture")
        self.assertEqual(argv[:3], [sys.executable, "-B", "-c"])
        self.assertEqual(len(argv), 4)
        self.assertIs(options["stdout"], sys.stdout)
        self.assertIs(options["stderr"], sys.stderr)
        tree = ast.parse(argv[3])
        sleeps = [n for n in ast.walk(tree) if isinstance(n, ast.Call)
                  and isinstance(n.func, ast.Attribute) and n.func.attr == "sleep"]
        self.assertEqual(len(sleeps), 1)
        self.assertEqual(ast.literal_eval(sleeps[0].args[0]), 3)
        self.assertNotIn("shell", options)

    def test_launch_cwd_is_the_resolved_parent_not_a_late_interpreter_chdir(self):
        root = Path(tempfile.gettempdir()) / "unused-fixture"
        _, options = self.launch_arguments(root)
        self.assertIn("cwd", options)
        self.assertEqual(Path(options["cwd"]), root.resolve().parent)
        self.assertNotEqual(Path(options["cwd"]), root.resolve())

    def test_markers_are_absolute_and_published_after_complete_bytes(self):
        root = Path(tempfile.gettempdir()) / "unused-fixture"
        argv, _ = self.launch_arguments(root)
        paths = [n for n in ast.walk(ast.parse(argv[3])) if isinstance(n, ast.Call)
                 and isinstance(n.func, ast.Name) and n.func.id == "Path"]
        self.assertEqual(len(paths), 2)
        markers = {Path(ast.literal_eval(node.args[0])) for node in paths}
        self.assertEqual(markers, {
            root.resolve() / "descendant-started",
            root.resolve() / "descendant-finished",
        })
        self.assertTrue(all(marker.is_absolute() for marker in markers))
        self.assertIn("started_stage.write_bytes(b'started'); started_stage.replace(started)", argv[3])
        self.assertIn("stage.write_bytes(b'done'); stage.replace(marker)", argv[3])

    def exercise_live_directory(self, name, *, inside=False, interpreter_chdir=False,
                                direct_interpreter=False):
        with tempfile.TemporaryDirectory(prefix="native-fixture-contract-") as directory:
            control = Path(directory).resolve()
            temp_root = Path(tempfile.gettempdir()).resolve()
            self.assertTrue(control.is_relative_to(temp_root))
            self.assertNotEqual(control, temp_root)
            root = control / name
            root.mkdir()
            self.assertTrue(root.resolve().is_relative_to(control))
            self.assertNotEqual(root.resolve(), control)
            started = root / "descendant-started"
            marker = root / "descendant-finished"
            ready, release = control / "ready", control / "release"
            argv, options = self.launch_arguments(root)
            if direct_interpreter:
                self.assertTrue(interpreter_chdir)
                argv[0] = getattr(sys, "_base_executable", sys.executable)
            if interpreter_chdir:
                argv[3] = "import os; os.chdir(" + repr(str(control)) + "); " + argv[3]
            # Hold the exact fixture descendant alive AFTER its completion marker.
            # Release is explicit and there is also a bounded self-termination path.
            argv[3] += (
                "; import os; ready=Path(" + repr(str(ready)) + "); "
                + "ready_stage=ready.with_suffix('.ready'); "
                + "ready_stage.write_text(str(os.getpid()),encoding='ascii'); ready_stage.replace(ready); "
                + "release=Path(" + repr(str(release)) + "); deadline=time.monotonic()+6\n"
                + "while not release.exists() and time.monotonic()<deadline: time.sleep(0.01)\n"
            )
            process = subprocess.Popen(
                argv, cwd=root if inside else options.get("cwd", root),
                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
            try:
                deadline = time.monotonic() + 6
                while not ready.exists() and process.poll() is None and time.monotonic() < deadline:
                    time.sleep(0.01)
                self.assertTrue(ready.exists(), "fixture never published its held completion")
                self.assertIsNone(process.poll(), "test must observe a still-running descendant")
                self.assertEqual(started.read_bytes(), b"started")
                self.assertEqual(marker.read_bytes(), b"done")
                self.assertFalse(started.with_suffix(".ready").exists())
                self.assertFalse(marker.with_suffix(".ready").exists())
                self.assertFalse((control / "descendant-finished").exists())
                interpreter_pid = int(ready.read_text(encoding="ascii"))
                self.assertGreater(interpreter_pid, 0)
                self.assertFalse(ready.with_suffix(".ready").exists())
                if direct_interpreter:
                    self.assertEqual(interpreter_pid, process.pid)
                elif inside and interpreter_chdir:
                    # A different executable path can still be a symlink or a
                    # direct interpreter. Require an observed separate launcher.
                    if interpreter_pid == process.pid:
                        self.skipTest("no separate Windows venv redirector observed")
                    self.assertNotEqual(interpreter_pid, process.pid)
                # Only the newly created, verified fixture leaf is removed, never a
                # computed ancestor or unrelated user directory. Child is still alive.
                started.unlink()
                marker.unlink()
                if inside and not direct_interpreter:
                    with self.assertRaises(PermissionError) as caught:
                        root.rmdir()
                    self.assertEqual(caught.exception.winerror, 32)
                else:
                    try:
                        root.rmdir()
                    except OSError as error:
                        self.fail(f"live descendant retained fixture cwd: winerror={getattr(error, 'winerror', None)}")
                    self.assertFalse(root.exists())
                self.assertIsNone(process.poll())
            finally:
                release.touch()
                stdout, stderr = process.communicate(timeout=6)
                self.assertEqual(process.returncode, 0)
                self.assertEqual((stdout, stderr), (b"", b""))

    def test_completed_marker_allows_directory_removal_while_descendant_is_alive(self):
        self.exercise_live_directory("fixture")

    def test_live_directory_release_preserves_spaces_unicode_and_metacharacters(self):
        self.exercise_live_directory("fixture \u4e2d & ^ ' spaces")

    @unittest.skipUnless(os.name == "nt", "Windows cwd sharing contract")
    def test_negative_control_launching_inside_fixture_reproduces_locked_directory(self):
        self.exercise_live_directory("fixture", inside=True)

    @unittest.skipUnless(os.name == "nt", "Windows venv redirector contrast")
    def test_negative_control_interpreter_chdir_does_not_release_launcher_cwd(self):
        self.exercise_live_directory("fixture", inside=True, interpreter_chdir=True)

    @unittest.skipUnless(os.name == "nt", "Windows direct interpreter cwd contrast")
    def test_direct_interpreter_chdir_releases_cwd_while_process_is_alive(self):
        self.exercise_live_directory("fixture", inside=True, interpreter_chdir=True,
                                     direct_interpreter=True)


if __name__ == "__main__":
    unittest.main()
