from __future__ import annotations

import importlib.util
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_systemd_install_contract.py"
INSTALLER = ROOT / "tools/ci/install_local_systemd_units.sh"
VERIFIER = ROOT / "tools/ci/verify_local_systemd_guest.sh"
README = ROOT / "deploy/local-systemd/README.md"
SHELL_LINT = ROOT / "tools/ci/lint_shell_scripts.sh"


def load_policy():
    spec = importlib.util.spec_from_file_location("coding_agent_local_systemd_install_contract", VALIDATOR)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local systemd install contract validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class LocalSystemdInstallContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.policy = load_policy()
        cls.installer = INSTALLER.read_bytes()
        cls.verifier = VERIFIER.read_bytes()
        cls.readme = README.read_bytes()
        cls.shell_lint = SHELL_LINT.read_bytes()

    def validate(self, installer=None, verifier=None, readme=None, shell_lint=None) -> None:
        self.policy.validate_install_contract(
            self.installer if installer is None else installer,
            self.verifier if verifier is None else verifier,
            self.readme if readme is None else readme,
            self.shell_lint if shell_lint is None else shell_lint,
        )

    def test_repository_install_contract(self) -> None:
        self.policy.validate_repository(ROOT)

    def test_installer_contract(self) -> None:
        self.validate()

    def test_rejects_stale_guest_verifier_binding(self) -> None:
        changed = self.verifier.replace(b'MAX_SECURITY_EXPOSURE_PERCENT="35"',
                                        b'MAX_SECURITY_EXPOSURE_PERCENT="34"')
        self.assertNotEqual(changed, self.verifier)
        with self.assertRaises(self.policy.ContractError):
            self.validate(verifier=changed)

    def test_rejects_weakened_or_side_effect_expanded_installer(self) -> None:
        mutations = (
            (b'EXPECTED_GUEST_VERIFIER_SHA256="', b'EXPECTED_GUEST_VERIFIER_SHA256="0'),
            (b'INSTALL_DIRECTORY="/etc/systemd/system"', b'INSTALL_DIRECTORY="/tmp/systemd"'),
            (b'/etc/systemd/system.control', b'/tmp/systemd/system.control'),
            (b'"coding-agent-.service.d" "coding-.service.d" "service.d"',
             b'"coding-agent-.service.d"'),
            (b'[[ "$(/usr/bin/id -u)" == "0" ]]', b'/usr/bin/true'),
            (b'/usr/bin/ln --no-target-directory -- "${staged_api}" "${target_api}"',
             b'/usr/bin/cp -- "${staged_api}" "${target_api}"'),
            (b'/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"',
             b'/usr/bin/systemctl enable --now coding-agent-api.service'),
            (b'"enabled":false,"active":false', b'"enabled":true,"active":true'),
            (b'first installation is incomplete and must be rolled back', b'partial installation accepted'),
            (b'trap cleanup_on_exit EXIT', b'trap cleanup_staging EXIT'),
            (b'! "${target}" -ef "${source}"', b'"${target}" -ef "${source}"'),
            (b'"rollbackOnFailure":true', b'"rollbackOnFailure":false'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.installer.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(installer=self.installer.replace(before, after))

    def test_success_receipt_publication_precedes_commit_and_trap_disable(self) -> None:
        source = self.installer.decode("utf-8", errors="strict")
        publication = source.index(
            "printf '{\"schema\":\"coding-agent-local-systemd-unit-installation/v1\""
        )
        commit = source.index("install_committed=1")
        trap_disabled = source.rindex("trap - EXIT")
        cleanup = source.rindex("cleanup_staging")
        self.assertLess(publication, commit)
        self.assertLess(commit, trap_disabled)
        self.assertLess(trap_disabled, cleanup)

    def test_cancellation_signals_keep_unit_rollback_armed_through_receipt(self) -> None:
        source = self.installer.decode("utf-8", errors="strict")
        cleanup_disarm = "  trap - EXIT HUP INT TERM"
        exit_trap = "trap cleanup_on_exit EXIT"
        signal_trap = "trap 'exit 1' HUP INT TERM"
        first_staging_write = (
            '/usr/bin/install --owner=root --group=root --mode=0644 '
            '--no-target-directory -- "${api_unit}" "${staged_api}"'
        )
        publication = '"schema":"coding-agent-local-systemd-unit-installation/v1"'
        commit_and_disarm = "install_committed=1\ntrap - EXIT HUP INT TERM"

        self.assertEqual(1, source.count(cleanup_disarm))
        self.assertEqual(1, source.count(signal_trap))
        self.assertEqual(1, source.count(commit_and_disarm))
        positions = (
            source.index("cleanup_on_exit() {"),
            source.index(cleanup_disarm),
            source.index(exit_trap),
            source.index(signal_trap),
            source.index(first_staging_write),
            source.index(publication),
            source.index(commit_and_disarm),
        )
        self.assertEqual(tuple(sorted(positions)), positions)

    def test_transactional_rollback_is_identity_bound_and_ordered(self) -> None:
        source = self.installer.decode("utf-8", errors="strict")
        unique_fragments = (
            'rollback_admitted_target() {',
            '[[ ! -f "${target}" || -L "${target}" || ! "${target}" -ef "${source}" ]]',
            '/usr/bin/rm --force -- "${target}" || {',
            'rollback_admitted_target "${worker_admitted}" "${staged_worker}" "${target_worker}" "Worker unit"',
            'rollback_admitted_target "${api_admitted}" "${staged_api}" "${target_api}" "API unit"',
            'if (( daemon_reload_attempted == 1 && rollback_failed == 0 )); then',
            '"rollbackOnFailure":true',
        )
        for fragment in unique_fragments:
            with self.subTest(fragment=fragment):
                self.assertEqual(1, source.count(fragment))

        ordered_fragments = (
            'trap cleanup_on_exit EXIT',
            '/usr/bin/ln --no-target-directory -- "${staged_api}" "${target_api}"',
            'api_admitted=1',
            '/usr/bin/ln --no-target-directory -- "${staged_worker}" "${target_worker}"',
            'worker_admitted=1',
            'daemon_reload_attempted=1',
            '/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"',
            "printf '{\"schema\":\"coding-agent-local-systemd-unit-installation/v1\"",
            'install_committed=1\ntrap - EXIT HUP INT TERM\ncleanup_staging',
        )
        positions = [source.index(fragment) for fragment in ordered_fragments]
        self.assertEqual(sorted(positions), positions)
        self.assertNotIn('/usr/bin/rm --force -- "${target_api}"', source)
        self.assertNotIn('/usr/bin/rm --force -- "${target_worker}"', source)

    def test_transactional_rollback_executes_only_for_matching_admitted_inode(self) -> None:
        bash = shutil.which("bash")
        if bash is None and os.name == "nt":
            for candidate in (
                Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Git/bin/bash.exe",
                Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Git/usr/bin/bash.exe",
            ):
                if candidate.is_file():
                    bash = str(candidate)
                    break
        if bash is None:
            self.fail("Bash is required to execute the rollback contract")

        source = self.installer.decode("utf-8", errors="strict")
        start = source.index("rollback_admitted_target() {")
        end = source.index("\n}\n\ncleanup_on_exit()", start) + 2
        rollback_function = source[start:end]

        def run_rollback(admitted: int, source_path: Path, target_path: Path):
            command = (rollback_function
                       + f'\nrollback_admitted_target {admitted} "$SOURCE" "$TARGET" "test unit"')
            return subprocess.run(
                [bash, "-c", command],
                env={**os.environ, "SOURCE": str(source_path), "TARGET": str(target_path)},
                capture_output=True,
                text=True,
                check=False,
            )

        with tempfile.TemporaryDirectory(prefix="coding-agent-systemd-rollback-") as temporary:
            root = Path(temporary)
            admitted_source = root / "admitted-source"
            admitted_target = root / "admitted-target"
            admitted_source.write_bytes(b"reviewed-unit")
            os.link(admitted_source, admitted_target)
            result = run_rollback(1, admitted_source, admitted_target)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertTrue(admitted_source.is_file())
            self.assertFalse(admitted_target.exists())

            drift_source = root / "drift-source"
            drift_target = root / "drift-target"
            drift_source.write_bytes(b"reviewed-unit")
            drift_target.write_bytes(b"unknown-unit")
            result = run_rollback(1, drift_source, drift_target)
            self.assertEqual(1, result.returncode)
            self.assertIn("identity drift", result.stderr)
            self.assertTrue(drift_source.is_file())
            self.assertEqual(b"unknown-unit", drift_target.read_bytes())

            unadmitted_source = root / "unadmitted-source"
            unadmitted_target = root / "unadmitted-target"
            unadmitted_source.write_bytes(b"reviewed-unit")
            os.link(unadmitted_source, unadmitted_target)
            result = run_rollback(0, unadmitted_source, unadmitted_target)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertTrue(unadmitted_source.is_file())
            self.assertTrue(unadmitted_target.is_file())

    def test_rejects_shell_gate_or_documentation_removal(self) -> None:
        lint_entry = b'  "tools/ci/install_local_systemd_units.sh"\n'
        self.assertEqual(1, self.shell_lint.count(lint_entry))
        with self.assertRaises(self.policy.ContractError):
            self.validate(shell_lint=self.shell_lint.replace(lint_entry, b""))
        command = (b"sudo bash tools/ci/install_local_systemd_units.sh "
                   b"/absolute/root-owned/unit-staging /absolute/root-owned/verify_local_systemd_guest.sh\n")
        self.assertEqual(1, self.readme.count(command))
        with self.assertRaises(self.policy.ContractError):
            self.validate(readme=self.readme.replace(command, b""))
        boundaries = (
            b"Service enablement and startup have not yet been executed on the Guest.",
            b"it never deletes\nor overwrites an unknown path.",
        )
        for boundary in boundaries:
            with self.subTest(boundary=boundary):
                self.assertEqual(1, self.readme.count(boundary))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(readme=self.readme.replace(boundary, b"boundary removed"))

    def test_cli_reports_contract_only(self) -> None:
        import contextlib
        import io
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.policy.main([str(ROOT)]))
        self.assertIn("static validation does not infer Guest runtime state", output.getvalue())


if __name__ == "__main__":
    unittest.main()
