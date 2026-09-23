from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_sql_relay_install_contract.py"
INSTALLER = ROOT / "tools/ci/install_local_sql_relay_units.sh"
RENDERER = ROOT / "tools/ci/render_local_sql_relay_units.py"
POLICY = ROOT / "deploy/local-sql-relay-policy.json"
API_UNIT = ROOT / "deploy/local-systemd/coding-agent-api.service"
WORKER_UNIT = ROOT / "deploy/local-systemd/coding-agent-worker.service"
LIFECYCLE_UNIT = ROOT / "deploy/local-systemd/coding-agent-network-namespaces.service"
README = ROOT / "deploy/local-systemd/README.md"
SHELL_LINT = ROOT / "tools/ci/lint_shell_scripts.sh"


def load_validator():
    spec = importlib.util.spec_from_file_location("coding_agent_local_sql_relay_install_contract", VALIDATOR)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local SQL relay install contract validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class LocalSqlRelayInstallContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.validator = load_validator()
        cls.installer = INSTALLER.read_bytes()
        cls.renderer = RENDERER.read_bytes()
        cls.policy = POLICY.read_bytes()
        cls.api_unit = API_UNIT.read_bytes()
        cls.worker_unit = WORKER_UNIT.read_bytes()
        cls.lifecycle_unit = LIFECYCLE_UNIT.read_bytes()
        cls.readme = README.read_bytes()
        cls.shell_lint = SHELL_LINT.read_bytes()

    def validate(self, **changes) -> None:
        values = {
            "installer_raw": self.installer,
            "renderer_raw": self.renderer,
            "policy_raw": self.policy,
            "api_unit_raw": self.api_unit,
            "worker_unit_raw": self.worker_unit,
            "lifecycle_unit_raw": self.lifecycle_unit,
            "readme_raw": self.readme,
            "shell_lint_raw": self.shell_lint,
        }
        values.update(changes)
        self.validator.validate_install_contract(**values)

    def test_repository_install_contract_passes(self) -> None:
        receipt = self.validator.validate_repository(ROOT)
        self.assertEqual("passed", receipt["status"])
        self.assertEqual(5, receipt["stagedArtifacts"])
        self.assertTrue(receipt["roleDependencyDropIns"])
        self.assertEqual("static", receipt["unitFileState"])
        self.assertTrue(receipt["rollbackOnFailure"])
        self.assertFalse(receipt["installed"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])

    def test_installer_contract_passes(self) -> None:
        self.validate()

    def test_rejects_stale_renderer_or_dependency_unit_binding(self) -> None:
        mutations = (
            ("renderer_raw", self.renderer.replace(b"BACKLOG = 64", b"BACKLOG = 63", 1)),
            ("api_unit_raw", self.api_unit.replace(b"RestartSec=10s", b"RestartSec=11s", 1)),
            ("worker_unit_raw", self.worker_unit.replace(b"RestartSec=10s", b"RestartSec=11s", 1)),
            (
                "lifecycle_unit_raw",
                self.lifecycle_unit.replace(b"StopWhenUnneeded=yes", b"StopWhenUnneeded=no", 1),
            ),
        )
        for name, changed in mutations:
            with self.subTest(name=name):
                self.assertNotEqual(changed, getattr(self, name.removesuffix("_raw")))
                with self.assertRaises(self.validator.ContractError):
                    self.validate(**{name: changed})

    def test_rejects_weakened_or_side_effect_expanded_installer(self) -> None:
        mutations = (
            (b'[[ "$(/usr/bin/id -u)" == "0" ]]', b"/usr/bin/true"),
            (b'PROXY_MANIFEST_TARGET="/etc/coding-agent/sql-relay-proxyd.sha256"',
             b'PROXY_MANIFEST_TARGET="/tmp/proxy.sha256"'),
            (b'/usr/bin/cmp --silent -- "${rendered_path}" "${staging}/${artifact_name}"', b'/usr/bin/true'),
            (b'admit_hard_link "${manifest_stage}" "${PROXY_MANIFEST_TARGET}" "SQL relay proxy manifest"',
             b'/usr/bin/cp --force "${manifest_stage}" "${PROXY_MANIFEST_TARGET}"'),
            (b'daemon_reload_attempted=1\n/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"',
             b'/usr/bin/systemctl enable --now coding-agent-api-sql-relay.socket'),
            (b'trap cleanup_on_exit EXIT\n\ninstall_directory="$(/usr/bin/mktemp',
             b'install_directory="$(/usr/bin/mktemp'),
            (b'require_unit_static "${unit_name}"', b'/usr/bin/true'),
            (b'"active":false,"startStopMutation":"none"', b'"active":true,"startStopMutation":"start"'),
            (b'"rollbackOnFailure":true', b'"rollbackOnFailure":false'),
            (b'"liveProductionAcceptance":"pending"', b'"liveProductionAcceptance":"passed"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertGreaterEqual(self.installer.count(before), 1)
                with self.assertRaises(self.validator.ContractError):
                    self.validate(installer_raw=self.installer.replace(before, after, 1))

    def test_installer_keeps_identity_bound_rollback_until_receipt_publication(self) -> None:
        text = self.installer.decode("utf-8", errors="strict")
        for fragment in (
            "install_committed=0",
            "daemon_reload_attempted=0",
            "rollback_admitted_hard_link() {",
            "rollback_created_directory() {",
            "trap cleanup_on_exit EXIT",
            '[[ ! -f "${target}" || -L "${target}" || ! "${target}" -ef "${source}" ]]',
            "[[ \"$(/usr/bin/stat --format='%d:%i' -- \"${path}\")\" != \"${identity}\" ]]",
            'if (( daemon_reload_attempted == 1 && rollback_failed == 0 )); then',
            '"rollbackOnFailure":true',
        ):
            with self.subTest(fragment=fragment):
                self.assertIn(fragment, text)

        self.assertEqual(4, text.count("admit_hard_link "))
        self.assertEqual(2, text.count('create_tracked_exact_directory "'))
        self.assertEqual(2, text.count("/usr/bin/systemctl daemon-reload"))
        receipt = text.index('printf \'{"schema":"coding-agent-local-sql-relay-installation/v1"')
        commit = text.index("install_committed=1")
        trap_disable = text.index("trap - EXIT", commit)
        install_cleanup = text.index("cleanup_install || true", trap_disable)
        render_cleanup = text.index("cleanup_render || true", install_cleanup)
        post_admission_validation = text.index(
            '/usr/bin/sha256sum --check --strict --status -- "${PROXY_MANIFEST_TARGET}"'
        )
        self.assertLess(post_admission_validation, receipt)
        self.assertLess(receipt, commit)
        self.assertLess(commit, trap_disable)
        self.assertLess(trap_disable, install_cleanup)
        self.assertLess(install_cleanup, render_cleanup)

    def test_cancellation_signals_keep_render_and_install_rollback_armed_through_receipt(self) -> None:
        text = self.installer.decode("utf-8", errors="strict")
        render_disarm = "  trap - EXIT HUP INT TERM"
        render_exit_trap = "trap cleanup_render_on_exit EXIT"
        signal_trap = "trap 'exit 1' HUP INT TERM"
        first_render_mutation = 'render_directory="$(/usr/bin/mktemp'
        install_exit_trap = "trap cleanup_on_exit EXIT"
        first_install_mutation = 'install_directory="$(/usr/bin/mktemp'
        receipt = 'printf \'{"schema":"coding-agent-local-sql-relay-installation/v1"'
        commit_and_disarm = "install_committed=1\ntrap - EXIT HUP INT TERM"

        self.assertEqual(2, text.count(render_disarm))
        self.assertEqual(1, text.count(signal_trap))
        self.assertEqual(1, text.count(commit_and_disarm))

        render_exit_position = text.index(render_exit_trap)
        signal_position = text.index(signal_trap)
        render_mutation_position = text.index(first_render_mutation)
        install_exit_position = text.index(install_exit_trap)
        install_mutation_position = text.index(first_install_mutation)
        receipt_position = text.index(receipt)
        commit_position = text.index(commit_and_disarm)

        self.assertLess(render_exit_position, signal_position)
        self.assertLess(signal_position, render_mutation_position)
        self.assertLess(render_mutation_position, install_exit_position)
        self.assertLess(install_exit_position, install_mutation_position)
        self.assertLess(install_mutation_position, receipt_position)
        self.assertLess(receipt_position, commit_position)

    def test_identity_bound_hard_link_and_directory_rollback_execute_on_temp_paths(self) -> None:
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
        hard_start = source.index("rollback_admitted_hard_link() {")
        hard_end = source.index("\n}\n\nrollback_created_directory()", hard_start) + 2
        hard_function = source[hard_start:hard_end]
        directory_start = source.index("rollback_created_directory() {")
        directory_end = source.index("\n}\n\ncleanup_on_exit()", directory_start) + 2
        directory_function = source[directory_start:directory_end]

        def run(command: str, **environment: str):
            return subprocess.run(
                [bash, "-c", command],
                env={**os.environ, **environment},
                capture_output=True,
                text=True,
                check=False,
            )

        with tempfile.TemporaryDirectory(prefix="coding-agent-sql-relay-install-rollback-") as temporary:
            root = Path(temporary)
            admitted_source = root / "admitted-source"
            admitted_target = root / "admitted-target"
            admitted_source.write_bytes(b"reviewed-input")
            os.link(admitted_source, admitted_target)
            result = run(
                hard_function + '\nrollback_admitted_hard_link "$SOURCE" "$TARGET" "test hard link"',
                SOURCE=str(admitted_source), TARGET=str(admitted_target),
            )
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertTrue(admitted_source.is_file())
            self.assertFalse(admitted_target.exists())

            drift_source = root / "drift-source"
            drift_target = root / "drift-target"
            drift_source.write_bytes(b"reviewed-input")
            drift_target.write_bytes(b"unknown-input")
            result = run(
                hard_function + '\nrollback_admitted_hard_link "$SOURCE" "$TARGET" "test hard link"',
                SOURCE=str(drift_source), TARGET=str(drift_target),
            )
            self.assertEqual(1, result.returncode)
            self.assertIn("identity drift", result.stderr)
            self.assertEqual(b"unknown-input", drift_target.read_bytes())

            empty_directory = root / "empty-directory"
            empty_directory.mkdir()
            command = (
                directory_function
                + "\nIDENTITY=\"$(/usr/bin/stat --format='%d:%i' -- \"$TARGET\")\""
                + '\nrollback_created_directory "$TARGET" "$IDENTITY" "test directory"'
            )
            result = run(command, TARGET=str(empty_directory))
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertFalse(empty_directory.exists())

            drift_directory = root / "drift-directory"
            identity_source = root / "identity-source"
            drift_directory.mkdir()
            identity_source.mkdir()
            command = (
                directory_function
                + "\nIDENTITY=\"$(/usr/bin/stat --format='%d:%i' -- \"$IDENTITY_SOURCE\")\""
                + '\nrollback_created_directory "$TARGET" "$IDENTITY" "test directory"'
            )
            result = run(command, TARGET=str(drift_directory), IDENTITY_SOURCE=str(identity_source))
            self.assertEqual(1, result.returncode)
            self.assertIn("inode drift", result.stderr)
            self.assertTrue(drift_directory.is_dir())

            nonempty_directory = root / "nonempty-directory"
            nonempty_directory.mkdir()
            (nonempty_directory / "unknown").write_bytes(b"preserve")
            command = (
                directory_function
                + "\nIDENTITY=\"$(/usr/bin/stat --format='%d:%i' -- \"$TARGET\")\""
                + '\nrollback_created_directory "$TARGET" "$IDENTITY" "test directory"'
            )
            result = run(command, TARGET=str(nonempty_directory))
            self.assertEqual(1, result.returncode)
            self.assertIn("could not remove empty", result.stderr)
            self.assertEqual(b"preserve", (nonempty_directory / "unknown").read_bytes())

    def test_rejects_policy_dependency_downgrade(self) -> None:
        value = json.loads(self.policy)
        value["lifecycle"]["roleServiceRequiresSocket"] = False
        changed = (json.dumps(value, separators=(",", ":")) + "\n").encode()
        with self.assertRaisesRegex(self.validator.ContractError, "require each role service"):
            self.validate(policy_raw=changed)

    def test_rejects_shell_gate_or_documentation_removal(self) -> None:
        lint_entry = b'  "tools/ci/install_local_sql_relay_units.sh"\n'
        self.assertEqual(1, self.shell_lint.count(lint_entry))
        with self.assertRaises(self.validator.ContractError):
            self.validate(shell_lint_raw=self.shell_lint.replace(lint_entry, b""))
        for statement in (
            self.validator.TEST_COMMAND,
            self.validator.INSTALL_COMMAND,
            self.validator.BOUNDARY,
        ):
            encoded = statement.encode()
            self.assertEqual(1, self.readme.count(encoded))
            with self.assertRaises(self.validator.ContractError):
                self.validate(readme_raw=self.readme.replace(encoded, b"removed", 1))

    def test_cli_receipt_keeps_live_acceptance_pending(self) -> None:
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.validator.main([str(ROOT)]))
        receipt = json.loads(output.getvalue())
        self.assertEqual("passed", receipt["status"])
        self.assertFalse(receipt["installed"])
        self.assertTrue(receipt["rollbackOnFailure"])
        self.assertEqual("unverified", receipt["sqlConnectivity"])
        self.assertEqual("application-contract-pending", receipt["sqlTlsIdentity"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])


if __name__ == "__main__":
    unittest.main()
