from __future__ import annotations

import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


GATE = Path(__file__).resolve().parents[1] / "validate_kubernetes_manifests.ps1"
PWSH = shutil.which("pwsh")


def literal(value: str) -> str:
    return "'" + value.replace("'", "''") + "'"


@unittest.skipUnless(sys.platform == "win32" and PWSH, "native Windows PowerShell gate")
class KubernetesPythonSelectionTests(unittest.TestCase):
    def invoke(self, script: str) -> subprocess.CompletedProcess[str]:
        # Evaluate only the actual production resolver and Fail function, never a
        # replacement algorithm or the full download/artifact-producing gate.
        prelude = f"""
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest;
$tokens=$null; $errors=$null;
$ast=[System.Management.Automation.Language.Parser]::ParseFile({literal(str(GATE))}, [ref]$tokens, [ref]$errors);
if ($errors.Count -ne 0) {{ throw 'gate parse failed' }};
foreach ($name in @('Fail','Resolve-PythonExecutable')) {{
    $functions=@($ast.FindAll({{ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }}, $false));
    if ($functions.Count -ne 1) {{ throw "expected one production function: $name" }};
    . ([scriptblock]::Create($functions[0].Extent.Text));
}};
"""
        return subprocess.run(
            [PWSH, "-NoLogo", "-NoProfile", "-Command", prelude + script],
            capture_output=True, text=True, encoding="utf-8", timeout=20, check=False,
        )

    def assert_passes(self, script: str) -> str:
        result = self.invoke(script)
        self.assertEqual(0, result.returncode, result.stderr)
        return result.stdout.strip()

    def test_gate_exposes_explicit_python_parameter_and_uses_resolver(self) -> None:
        output = self.assert_passes("""
if (@($ast.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'PythonExecutable' }).Count -ne 1) { throw 'explicit parameter missing' };
$assignments=@($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -ceq '$python' }, $false));
if ($assignments.Count -ne 1 -or $assignments[0].Right.Extent.Text -cne 'Resolve-PythonExecutable -RequestedPath $PythonExecutable') { throw 'gate must use resolved explicit selection' };
'parameter-and-callsite-ok'
""")
        self.assertEqual("parameter-and-callsite-ok", output)

    def test_explicit_native_interpreter_executes_with_literal_arguments(self) -> None:
        argument = "spaces & pipes | %PATH% ^ < >"
        output = self.assert_passes(f"""
$python=Resolve-PythonExecutable -RequestedPath {literal(sys.executable)};
$output=@(& $python -B -c 'import sys; print(sys.argv[1])' {literal(argument)});
if ($LASTEXITCODE -ne 0) {{ throw 'native interpreter failed' }};
$output
""")
        self.assertEqual(argument, output)

    def test_explicit_selection_does_not_query_or_modify_path(self) -> None:
        output = self.assert_passes(f"""
function Get-Command {{ throw 'explicit selection must not search PATH' }};
$before=$env:PATH;
$selected=Resolve-PythonExecutable -RequestedPath {literal(sys.executable)};
if ($env:PATH -cne $before) {{ throw 'PATH changed' }};
$selected
""")
        self.assertEqual(str(Path(sys.executable).resolve()), output)

    def test_absent_override_retains_python_exe_lookup(self) -> None:
        output = self.assert_passes(f"""
function Get-Command {{ [CmdletBinding()] param([string]$Name); if ($Name -cne 'python.exe') {{ throw 'wrong default lookup' }}; [pscustomobject]@{{Source={literal(sys.executable)}}} }};
Resolve-PythonExecutable -RequestedPath ''
""")
        self.assertEqual(sys.executable, output)

    def test_relative_whitespace_and_expansion_syntax_are_rejected_without_lookup(self) -> None:
        for value in ("python.exe", r".\python.exe", " ", r"%PYTHON_HOME%\python.exe"):
            with self.subTest(value=value):
                output = self.assert_passes(f"""
function Get-Command {{ throw 'forbidden fallback' }};
try {{ Resolve-PythonExecutable -RequestedPath {literal(value)}; throw 'invalid selection accepted' }}
catch {{ if ($_.Exception.Message -notlike '*explicit Python executable must be a fully qualified path*') {{ throw }}; 'rejected' }}
""")
                self.assertEqual("rejected", output)

    def test_missing_file_is_rejected_without_lookup(self) -> None:
        with tempfile.TemporaryDirectory(prefix="python-selection-missing-") as directory:
            missing = str(Path(directory) / "missing.exe")
            output = self.assert_passes(f"""
function Get-Command {{ throw 'forbidden fallback' }};
try {{ Resolve-PythonExecutable -RequestedPath {literal(missing)}; throw 'invalid selection accepted' }}
catch {{ if ($_.Exception.Message -notlike '*explicit Python executable must identify an accessible native .exe file*') {{ throw }}; 'rejected' }}
""")
            self.assertEqual("rejected", output)

    def test_batch_script_and_directory_targets_are_rejected_without_execution(self) -> None:
        with tempfile.TemporaryDirectory(prefix="python-selection-target-") as directory:
            root = Path(directory)
            marker = root / "must-not-exist"
            paths = []
            for suffix in (".cmd", ".BAT", ".ps1", ".py"):
                path = root / ("fake python" + suffix)
                path.write_text(f'echo executed > "{marker}"\n', encoding="utf-8")
                paths.append(path)
            folder = root / "directory.exe"
            folder.mkdir()
            paths.append(folder)
            for path in paths:
                with self.subTest(path=path.name):
                    output = self.assert_passes(f"""
function Get-Command {{ throw 'forbidden fallback' }};
try {{ Resolve-PythonExecutable -RequestedPath {literal(str(path))}; throw 'invalid selection accepted' }}
catch {{ if ($_.Exception.Message -notlike '*explicit Python executable must identify an accessible native .exe file*') {{ throw }}; 'rejected' }}
""")
                    self.assertEqual("rejected", output)
                    self.assertFalse(marker.exists())

    def test_parent_segments_are_canonicalized_to_the_native_file(self) -> None:
        executable = Path(sys.executable)
        requested = str(executable.parent / ".." / executable.parent.name / executable.name)
        output = self.assert_passes(f"Resolve-PythonExecutable -RequestedPath {literal(requested)}")
        self.assertEqual(str(executable.resolve()), output)

    def test_symlink_target_is_checked_not_apparent_exe_extension(self) -> None:
        with tempfile.TemporaryDirectory(prefix="python-selection-link-") as directory:
            root = Path(directory)
            target = root / "blocked.cmd"
            target.write_text("@echo off\necho must-not-run\n", encoding="ascii")
            link = root / "apparent.exe"
            try:
                os.symlink(target, link)
            except OSError as error:
                if getattr(error, "winerror", None) == 1314:
                    self.skipTest("unprivileged symlink creation unavailable; no permission changes")
                raise
            output = self.assert_passes(f"""
try {{ Resolve-PythonExecutable -RequestedPath {literal(str(link))}; throw 'invalid selection accepted' }}
catch {{ if ($_.Exception.Message -notlike '*explicit Python executable must identify an accessible native .exe file*') {{ throw }}; 'rejected' }}
""")
            self.assertEqual("rejected", output)


if __name__ == "__main__":
    unittest.main()
