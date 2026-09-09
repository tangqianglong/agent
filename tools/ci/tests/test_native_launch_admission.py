from __future__ import annotations

import contextlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

from tools.ci import run_bounded_process as runner


class NativeLaunchAdmissionTests(unittest.TestCase):
    def invoke_mocked(self, resolved: str | None, command: list[str]):
        process = subprocess.CompletedProcess([], 0, b"", b"")
        errors = io.StringIO()
        with (
            mock.patch.object(sys, "platform", "win32"),
            mock.patch.object(shutil, "which", return_value=resolved) as lookup,
            mock.patch.object(Path, "resolve", autospec=True, side_effect=lambda path, **_: path),
            mock.patch.object(runner, "run_bounded", return_value=process) as launch,
            contextlib.redirect_stderr(errors),
        ):
            code = runner.run(2, command)
        return code, errors.getvalue(), lookup, launch, process

    def test_rejects_resolved_non_native_targets_before_popen(self) -> None:
        for suffix in (".cmd", ".bat", ".CMD", ".BaT", ".py", ".ps1", ".exe.cmd", ""):
            with self.subTest(suffix=suffix):
                code, error, _, launch, _ = self.invoke_mocked(
                    str(Path.cwd() / ("untrusted-private-name" + suffix)),
                    ["tool", "private-argument"],
                )
                self.assertEqual(126, code)
                launch.assert_not_called()
                self.assertIn("native Windows executable", error)
                self.assertNotIn("untrusted-private-name", error)
                self.assertNotIn("private-argument", error)

    def test_missing_resolution_never_launches(self) -> None:
        code, _, lookup, launch, _ = self.invoke_mocked(None, ["missing-validator"])
        self.assertEqual(127, code)
        lookup.assert_called_once_with("missing-validator")
        launch.assert_not_called()

    def test_pins_exact_resolved_native_executable_and_preserves_argv(self) -> None:
        for suffix in (".exe", ".EXE", ".com", ".COM"):
            with self.subTest(suffix=suffix):
                resolved = str(Path.cwd() / ("verified tool" + suffix))
                command = ["tool", "argument with spaces", "a&b|c%PATH%"]
                code, _, lookup, launch, process = self.invoke_mocked(resolved, command)
                self.assertEqual(0, code)
                lookup.assert_called_once_with("tool")
                self.assertEqual(resolved, launch.call_args.kwargs["executable"])
                self.assertIs(command, launch.call_args.args[0])
                self.assertEqual(2, launch.call_args.kwargs["timeout"])
                self.assertEqual(4 * 1024 * 1024, launch.call_args.kwargs["maximum"])
                self.assertEqual(Path.cwd(), launch.call_args.kwargs["cwd"])
                self.assertEqual(dict(os.environ), launch.call_args.kwargs["env"])
                launch.assert_called_once()

    def test_checks_canonical_target_not_symlink_suffix(self) -> None:
        process = subprocess.CompletedProcess([], 0, b"", b"")
        with (
            mock.patch.object(sys, "platform", "win32"),
            mock.patch.object(shutil, "which", return_value="apparent-native.exe"),
            mock.patch.object(Path, "resolve", return_value=Path("real-target.cmd")) as canonical,
            mock.patch.object(runner, "run_bounded", return_value=process) as launch,
            contextlib.redirect_stderr(io.StringIO()),
        ):
            self.assertEqual(126, runner.run(2, ["apparent-native.exe"]))
        canonical.assert_called_once_with(strict=True)
        launch.assert_not_called()

    def test_resolution_error_fails_closed_without_private_path(self) -> None:
        process = subprocess.CompletedProcess([], 0, b"", b"")
        for error in (PermissionError("private-path"), OSError("private-path"), RuntimeError("private-path")):
            with (
                self.subTest(error=type(error).__name__),
                mock.patch.object(sys, "platform", "win32"),
                mock.patch.object(shutil, "which", return_value="native.exe"),
                mock.patch.object(Path, "resolve", side_effect=error),
                mock.patch.object(runner, "run_bounded", return_value=process) as launch,
                contextlib.redirect_stderr(io.StringIO()) as output,
            ):
                self.assertEqual(127, runner.run(2, ["tool", "private-argument"]))
                launch.assert_not_called()
                self.assertNotIn("private-path", output.getvalue())
                self.assertNotIn("private-argument", output.getvalue())

    def test_posix_search_and_script_behavior_are_not_rewritten(self) -> None:
        process = subprocess.CompletedProcess([], 0, b"", b"")
        with (
            mock.patch.object(sys, "platform", "linux"),
            mock.patch.object(shutil, "which") as lookup,
            mock.patch.object(runner, "run_bounded", return_value=process) as launch,
        ):
            self.assertEqual(0, runner.run(2, ["script-without-extension", "literal&argument"]))
        lookup.assert_not_called()
        self.assertIsNone(launch.call_args.kwargs.get("executable"))
        self.assertEqual(2, launch.call_args.kwargs["timeout"])
        self.assertEqual(4 * 1024 * 1024, launch.call_args.kwargs["maximum"])
        launch.assert_called_once()


@unittest.skipUnless(sys.platform == "win32", "Windows batch dispatch boundary")
class WindowsNativeLaunchAdmissionTests(unittest.TestCase):
    def invoke(self, command: list[str], *, cwd: Path | None = None, env=None):
        return subprocess.run(
            [sys.executable, "-B", str(Path(runner.__file__).resolve()), "--timeout-seconds", "2", "--", *command],
            cwd=cwd, env=env, capture_output=True, text=True, timeout=10, check=False,
        )

    def test_absolute_batch_targets_never_execute(self) -> None:
        with tempfile.TemporaryDirectory(prefix="native-admission-") as directory:
            root = Path(directory)
            marker = root / "must-not-exist.txt"
            for suffix in (".cmd", ".bat", ".CMD", ".BaT"):
                with self.subTest(suffix=suffix):
                    batch = root / ("unsafe target" + suffix)
                    batch.write_text('@echo off\necho executed > "' + str(marker) + '"\n', encoding="ascii")
                    completed = self.invoke([str(batch), "private-argument"])
                    self.assertEqual(126, completed.returncode)
                    self.assertFalse(marker.exists())
                    self.assertEqual("", completed.stdout)
                    self.assertNotIn("private-argument", completed.stderr)
                    self.assertNotIn(str(root), completed.stderr)

    def test_extensionless_path_lookup_cannot_select_batch(self) -> None:
        with tempfile.TemporaryDirectory(prefix="native-path-admission-") as directory:
            root = Path(directory)
            marker = root / "must-not-exist.txt"
            (root / "validator.cmd").write_text('@echo off\necho executed > "' + str(marker) + '"\n', encoding="ascii")
            env = os.environ.copy()
            env["PATH"] = str(root)
            env["PATHEXT"] = ".CMD;.EXE"
            completed = self.invoke(["validator"], cwd=root, env=env)
            self.assertEqual(126, completed.returncode)
            self.assertFalse(marker.exists())

    def test_absolute_native_executable_preserves_literal_shell_metacharacters(self) -> None:
        argument = "spaces & pipes | %PATH% ^ < >"
        completed = self.invoke([sys.executable, "-c", "import sys; print(sys.argv[1])", argument])
        self.assertEqual(0, completed.returncode, completed.stderr)
        self.assertEqual(argument + "\n", completed.stdout)

    def test_extensionless_native_lookup_is_pinned_and_runs(self) -> None:
        env = os.environ.copy()
        env["PATH"] = str(Path(sys.executable).parent)
        env["PATHEXT"] = ".EXE;.CMD;.BAT"
        completed = self.invoke([Path(sys.executable).stem, "-c", "print('native-ok')"], env=env)
        self.assertEqual(0, completed.returncode, completed.stderr)
        self.assertEqual("native-ok\n", completed.stdout)

    def test_relative_native_path_with_parent_segments_is_supported(self) -> None:
        executable = Path(sys.executable)
        command = str(Path("..") / executable.parent.name / executable.name)
        completed = self.invoke([command, "-c", "raise SystemExit(23)"], cwd=executable.parent)
        self.assertEqual(23, completed.returncode, completed.stderr)


if __name__ == "__main__":
    unittest.main()
