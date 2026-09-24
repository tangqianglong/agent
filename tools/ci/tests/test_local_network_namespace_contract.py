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
VALIDATOR = ROOT / "tools/ci/validate_local_network_namespace_contract.py"
MANAGER = ROOT / "tools/ci/manage_local_network_namespaces.sh"
TOPOLOGY_MANAGER = ROOT / "tools/ci/manage_local_network_topology.py"
SERVICE = ROOT / "deploy/local-systemd/coding-agent-network-namespaces.service"
INSTALLER = ROOT / "tools/ci/install_local_network_namespace_lifecycle.sh"
RUNTIME_VERIFIER = ROOT / "tools/ci/verify_local_network_namespace_runtime.sh"
TRAFFIC_VALIDATOR = ROOT / "tools/ci/validate_local_network_topology_traffic.py"
RUNTIME_CYCLE = ROOT / "tools/ci/validate_local_network_namespace_runtime_cycle.sh"
README = ROOT / "deploy/local-systemd/README.md"
SHELL_LINT = ROOT / "tools/ci/lint_shell_scripts.sh"


def load_policy():
    spec = importlib.util.spec_from_file_location("coding_agent_local_network_namespace_contract", VALIDATOR)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local network namespace contract validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class LocalNetworkNamespaceContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.policy = load_policy()
        cls.manager = MANAGER.read_bytes()
        cls.topology_manager = TOPOLOGY_MANAGER.read_bytes()
        cls.service = SERVICE.read_bytes()
        cls.installer = INSTALLER.read_bytes()
        cls.runtime_verifier = RUNTIME_VERIFIER.read_bytes()
        cls.traffic_validator = TRAFFIC_VALIDATOR.read_bytes()
        cls.runtime_cycle = RUNTIME_CYCLE.read_bytes()
        cls.readme = README.read_bytes()
        cls.shell_lint = SHELL_LINT.read_bytes()

    def validate(self, manager=None, topology_manager=None, service=None, installer=None,
                 runtime_verifier=None, traffic_validator=None, runtime_cycle=None,
                 readme=None, shell_lint=None) -> None:
        self.policy.validate_contract(
            self.manager if manager is None else manager,
            self.topology_manager if topology_manager is None else topology_manager,
            self.service if service is None else service,
            self.installer if installer is None else installer,
            self.runtime_verifier if runtime_verifier is None else runtime_verifier,
            self.traffic_validator if traffic_validator is None else traffic_validator,
            self.runtime_cycle if runtime_cycle is None else runtime_cycle,
            self.readme if readme is None else readme,
            self.shell_lint if shell_lint is None else shell_lint,
        )

    def test_repository_contract(self) -> None:
        self.policy.validate_repository(ROOT)

    def test_rejects_lifecycle_ordering_or_mount_namespace_regression(self) -> None:
        mutations = (
            (b"PropagatesStopTo=coding-agent-api.service coding-agent-worker.service", b"# removed"),
            (b"StopWhenUnneeded=yes", b"StopWhenUnneeded=no"),
            (b"RestrictNamespaces=mnt net", b"RestrictNamespaces=net"),
            (b"[Service]\n", b"[Service]\nPrivateTmp=yes\n"),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.service.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(service=self.service.replace(before, after))

    def test_rejects_manager_helper_order_cleanup_or_acceptance_regression(self) -> None:
        mutations = (
            (b"CREATED_API=1", b"CREATED_API=0"),
            (b"CREATED_WORKER=1", b"CREATED_WORKER=0"),
            (b"require_namespace_without_processes \"${API_NAMESPACE}\"", b"/usr/bin/true"),
            (b"/usr/bin/sha256sum --check --strict --status -- \"${INPUT_MANIFEST}\"", b"/usr/bin/true"),
            (b'inventory="$(/usr/sbin/ip netns list)" || fail "cannot enumerate named network namespaces"',
             b'inventory="$(/usr/sbin/ip netns list)"'),
            (b'namespace_identity /proc/self/ns/net', b'namespace_identity /proc/1/ns/net'),
            (b'  run_topology apply\n  run_topology verify', b'  run_topology verify\n  run_topology apply'),
            (b'      run_topology verify\n      run_topology remove', b'      run_topology remove\n      run_topology verify'),
            (b'  run_topology apply', b'  run_topology apply || true'),
            (b"  trap 'exit 1' HUP INT TERM", b"  trap 'exit 1' INT TERM"),
            (b"  trap '' HUP INT TERM", b"  : # signal commit barrier removed"),
            (b"  trap - EXIT HUP INT TERM", b"  trap - EXIT INT TERM"),
            (b'"rollbackOnFailure":true', b'"rollbackOnFailure":false'),
            (b'"egressConfigured":false', b'"egressConfigured":true'),
            (b'"relayConfigured":false', b'"relayConfigured":true'),
            (b'"liveProductionAcceptance":"pending"', b'"liveProductionAcceptance":"passed"'),
            (b"start) start_namespaces ;;", b"start) /usr/sbin/ip route add default ;;"),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertGreaterEqual(self.manager.count(before), 1)
                with self.assertRaises(self.policy.ContractError):
                    self.validate(manager=self.manager.replace(before, after, 1))

    def test_manager_keeps_failure_cleanup_armed_through_started_receipt(self) -> None:
        text = self.manager.decode("utf-8")
        receipt_fragment = (
            'printf \'{"schema":"coding-agent-local-network-namespace-lifecycle/v1",'
            '"status":"started-isolated-filtered"'
        )
        receipt = text.index(receipt_fragment)
        apply = text.index("  run_topology apply")
        trap_disable = text.index("  trap - EXIT HUP INT TERM", apply)

        with self.subTest(boundary="receipt-contract"):
            self.assertIn('"rollbackOnFailure":true', text[receipt:trap_disable])
        with self.subTest(boundary="publication-order"):
            self.assertLess(receipt, trap_disable)

    def test_manager_cancellation_commit_barrier_prevents_post_receipt_rollback(self) -> None:
        text = self.manager.decode("utf-8")
        exit_trap = "  trap cleanup_created_on_exit EXIT"
        signal_trap = "  trap 'exit 1' HUP INT TERM"
        commit_barrier = "  trap '' HUP INT TERM"
        cleanup_disarm = "  trap - EXIT HUP INT TERM"
        apply = text.index("  run_topology apply")
        verify = text.index("  run_topology verify", apply)
        receipt = text.index(
            'printf \'{"schema":"coding-agent-local-network-namespace-lifecycle/v1",'
            '"status":"started-isolated-filtered"',
            verify,
        )

        self.assertEqual(1, text.count(exit_trap))
        self.assertEqual(1, text.count(signal_trap))
        self.assertEqual(1, text.count(commit_barrier))
        self.assertEqual(2, text.count(cleanup_disarm))
        cleanup_disarm_index = text.index(cleanup_disarm)
        exit_trap_index = text.index(exit_trap)
        signal_trap_index = text.index(signal_trap, exit_trap_index)
        commit_barrier_index = text.index(commit_barrier, verify)
        success_disarm_index = text.index(cleanup_disarm, receipt)
        self.assertLess(
            (cleanup_disarm_index, exit_trap_index, signal_trap_index, apply, verify, commit_barrier_index, receipt),
            (exit_trap_index, signal_trap_index, apply, verify, commit_barrier_index, receipt, success_disarm_index),
        )

    def test_rejects_topology_manager_hash_or_fail_closed_drift(self) -> None:
        mutations = (
            (b'choices=("apply", "verify", "verify-absent", "remove")', b'choices=("apply", "verify", "remove")'),
            (b'"networkPolicyConfigured": action in ("apply", "verify")', b'"networkPolicyConfigured": True'),
            (b'"liveProductionAcceptance": "pending"', b'"liveProductionAcceptance": "passed"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.topology_manager.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(topology_manager=self.topology_manager.replace(before, after, 1))

    def test_rejects_installer_overwrite_activation_topology_or_dependency_regression(self) -> None:
        mutations = (
            (b"if (( $# != 7 )); then", b"if (( $# != 6 )); then"),
            (b'admit_hard_link "${service_stage}" "${service_target}" "lifecycle unit"',
             b'/usr/bin/cp -- "${service_stage}" "${service_target}"'),
            (b'admit_hard_link "${topology_manager_stage}" "${TOPOLOGY_MANAGER_TARGET}" "topology manager"',
             b'/usr/bin/true'),
            (b'admit_hard_link "${topology_config_stage}" "${TOPOLOGY_CONFIG_TARGET}" "network topology input"',
             b'/usr/bin/true'),
            (b'  "${topology_config_sha256}" "${TOPOLOGY_CONFIG_TARGET}" > "${manifest_stage}"',
             b'  > "${manifest_stage}"'),
            (b'admit_symbolic_link "../${LIFECYCLE_UNIT}" "${api_requirement}" "API lifecycle requirement"',
             b'/usr/bin/true'),
            (b'daemon_reload_attempted=1\n/usr/bin/systemctl daemon-reload || fail "systemd daemon-reload failed"',
             b'/usr/bin/systemctl enable --now coding-agent-api.service'),
            (b"trap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM\n\ncreate_tracked_exact_directory \"${EXEC_PARENT}\"",
             b"create_tracked_exact_directory \"${EXEC_PARENT}\"\ntrap cleanup_on_exit EXIT\ntrap 'exit 1' HUP INT TERM"),
            (b'"rollbackOnFailure":true', b'"rollbackOnFailure":false'),
            (b'"namespaceMutation":"none"', b'"namespaceMutation":"created"'),
            (b'"liveProductionAcceptance":"pending"', b'"liveProductionAcceptance":"passed"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.installer.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(installer=self.installer.replace(before, after, 1))

    def test_installer_keeps_identity_bound_rollback_until_receipt_publication(self) -> None:
        text = self.installer.decode("utf-8")
        for fragment in (
            "install_committed=0",
            "daemon_reload_attempted=0",
            "rollback_admitted_hard_link() {",
            "rollback_admitted_symbolic_link() {",
            "rollback_created_directory() {",
            "trap cleanup_on_exit EXIT",
            '[[ ! -f "${target}" || -L "${target}" || ! "${target}" -ef "${source}" ]]',
            '[[ "$(/usr/bin/readlink -- "${target}")" != "${expected_target}" ]]',
            '[[ "$(/usr/bin/stat --format=\'%d:%i\' -- "${path}")" != "${identity}" ]]',
            '"rollbackOnFailure":true',
        ):
            with self.subTest(fragment=fragment):
                self.assertIn(fragment, text)

        receipt = text.index('printf \'{"schema":"coding-agent-local-network-namespace-installation/v1"')
        commit = text.index("install_committed=1")
        trap_disable = text.index("trap - EXIT", commit)
        staging_cleanup = text.index("cleanup_staging", trap_disable)
        post_admission_validation = text.index(
            'require_exact_file "${service_target}" 644 "${EXPECTED_SERVICE_SHA256}" "installed lifecycle unit"'
        )
        self.assertLess(post_admission_validation, receipt)
        self.assertLess(receipt, commit)
        self.assertLess(commit, trap_disable)
        self.assertLess(trap_disable, staging_cleanup)

    def test_installer_cancellation_keeps_rollback_armed_through_receipt(self) -> None:
        text = self.installer.decode("utf-8", errors="strict")
        cleanup_disarm = "  trap - EXIT HUP INT TERM"
        exit_trap = "trap cleanup_on_exit EXIT"
        signal_trap = "trap 'exit 1' HUP INT TERM"
        first_mutation = 'create_tracked_exact_directory "${EXEC_PARENT}"'
        receipt = '"schema":"coding-agent-local-network-namespace-installation/v1"'
        commit_and_disarm = "install_committed=1\ntrap - EXIT HUP INT TERM"

        self.assertEqual(1, text.count(cleanup_disarm))
        self.assertEqual(1, text.count(signal_trap))
        self.assertEqual(1, text.count(commit_and_disarm))
        positions = (
            text.index("cleanup_on_exit() {"),
            text.index(cleanup_disarm),
            text.index(exit_trap),
            text.index(signal_trap),
            text.index(first_mutation),
            text.index(receipt),
            text.index(commit_and_disarm),
        )
        self.assertEqual(tuple(sorted(positions)), positions)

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
        hard_end = source.index("\n}\n\nrollback_admitted_symbolic_link()", hard_start) + 2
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

        with tempfile.TemporaryDirectory(prefix="coding-agent-netns-install-rollback-") as temporary:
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

            nonempty_directory = root / "nonempty-directory"
            nonempty_directory.mkdir()
            (nonempty_directory / "unknown").write_bytes(b"preserve")
            result = run(command, TARGET=str(nonempty_directory))
            self.assertEqual(1, result.returncode)
            self.assertIn("could not remove empty", result.stderr)
            self.assertEqual(b"preserve", (nonempty_directory / "unknown").read_bytes())

    def test_identity_bound_symbolic_link_rollback_executes_when_supported(self) -> None:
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
        start = source.index("rollback_admitted_symbolic_link() {")
        end = source.index("\n}\n\nrollback_created_directory()", start) + 2
        rollback_function = source[start:end]

        def run(target: Path, expected_target: str):
            command = (
                rollback_function
                + "\nIDENTITY=\"$(/usr/bin/stat --format='%d:%i' -- \"$TARGET\")\""
                + '\nrollback_admitted_symbolic_link "$TARGET" "$EXPECTED" "$IDENTITY" "test symbolic link"'
            )
            return subprocess.run(
                [bash, "-c", command],
                env={**os.environ, "TARGET": str(target), "EXPECTED": expected_target},
                capture_output=True,
                text=True,
                check=False,
            )

        with tempfile.TemporaryDirectory(prefix="coding-agent-netns-symlink-rollback-") as temporary:
            root = Path(temporary)
            admitted = root / "admitted-link"
            try:
                os.symlink("reviewed-target", admitted)
            except OSError as error:
                self.skipTest(f"symlink creation is unavailable: {error}")
            result = run(admitted, "reviewed-target")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertFalse(admitted.is_symlink())

            drift = root / "drift-link"
            os.symlink("unknown-target", drift)
            result = run(drift, "reviewed-target")
            self.assertEqual(1, result.returncode)
            self.assertIn("target drift", result.stderr)
            self.assertTrue(drift.is_symlink())
            self.assertEqual("unknown-target", os.readlink(drift))

    def test_runtime_verifier_required_by_contract_is_exact_for_both_installation_phases(self) -> None:
        text = self.runtime_verifier.decode("utf-8", errors="strict")
        for fragment in (
            'coding-agent-api-sql-relay.socket) ((found_api_sql_relay_required_by += 1)) ;;',
            'coding-agent-worker-sql-relay.socket) ((found_worker_sql_relay_required_by += 1)) ;;',
            '*) fail "lifecycle unit has an unreviewed RequiredBy relationship" ;;',
            '[[ ${#required_by_units[@]} == 2',
            '${found_api_sql_relay_required_by} == 0',
            '${found_worker_sql_relay_required_by} == 0',
            '[[ ${#required_by_units[@]} == 4',
            '${found_api_sql_relay_required_by} == 1',
            '${found_worker_sql_relay_required_by} == 1',
            'lifecycle RequiredBy relationships differ from the admitted pre-relay or relay-bound sets',
        ):
            with self.subTest(fragment=fragment):
                self.assertIn(fragment, text)
    def test_rejects_runtime_verifier_topology_mutation_or_false_acceptance(self) -> None:
        mutations = (
            (b'/usr/sbin/ip netns pids "${name}"', b'/usr/bin/true'),
            (b'require_installed_file "${TOPOLOGY_MANAGER}" 644 "${EXPECTED_TOPOLOGY_MANAGER_SHA256}" "network topology manager"', b'/usr/bin/true'),
            (b'    "${TOPOLOGY_CONFIG}"', b'    "/tmp/unreviewed-topology.json"'),
            (b'  run_topology_verification verify\n  printf', b'  run_topology_verification apply\n  printf'),
            (b'  run_topology_verification verify-absent\n  printf', b'  run_topology_verification remove\n  printf'),
            (b'require_unit_state coding-agent-network-namespaces.service inactive dead', b'/usr/bin/systemctl start coding-agent-network-namespaces.service'),
            (b'"egressConfigured":false', b'"egressConfigured":true'),
            (b'"relayConfigured":false', b'"relayConfigured":true'),
            (b'"liveProductionAcceptance":"pending"', b'"liveProductionAcceptance":"passed"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertGreaterEqual(self.runtime_verifier.count(before), 1)
                with self.assertRaises(self.policy.ContractError):
                    self.validate(runtime_verifier=self.runtime_verifier.replace(before, after, 1))

    def test_rejects_traffic_validator_allowlist_context_or_acceptance_regression(self) -> None:
        mutations = (
            (b'CONFIG_PATH = Path("/etc/coding-agent/network-topology.json")', b'CONFIG_PATH = Path("/tmp/topology.json")'),
            (b'getattr(os, "O_NOFOLLOW", 0)', b'0'),
            (b'TrafficCase("api-egress-sql-allowed", "host", "api", "api-host", 1433, "allowed")',
             b'TrafficCase("api-egress-sql-allowed", "host", "api", "api-host", 1434, "allowed")'),
            (b'if current != host:', b'if False:'),
            (b'"relayConfigured": False', b'"relayConfigured": True'),
            (b'"liveProductionAcceptance": "pending"', b'"liveProductionAcceptance": "passed"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertGreaterEqual(self.traffic_validator.count(before), 1)
                with self.assertRaises(self.policy.ContractError):
                    self.validate(traffic_validator=self.traffic_validator.replace(before, after, 1))

    def test_rejects_runtime_cycle_anchor_cleanup_or_acceptance_regression(self) -> None:
        mutations = (
            (b'--property="Upholds=${LIFECYCLE}"', b'--property="Wants=${LIFECYCLE}"'),
            (b'--property=RuntimeMaxSec=30s', b'--property=RuntimeMaxSec=infinity'),
            (b'SCRIPT_PATH="$(/usr/bin/readlink -e -- "${BASH_SOURCE[0]}")" || fail "cannot resolve validation cycle path"\nreadonly SCRIPT_PATH',
             b'readonly SCRIPT_PATH="$(/usr/bin/readlink -e -- "${BASH_SOURCE[0]}")"'),
            (b'wait_load_state() {\n  local unit="$1"\n  local expected="$2"\n  for _ in {1..100}; do',
             b'wait_load_state() {\n  local unit="$1"\n  local expected="$2"\n  for attempt in {1..100}; do'),
            (b'/bin/bash "${VERIFIER}" started --validation-anchor', b'/bin/bash "${VERIFIER}" started'),
            (b'/usr/bin/python3 -B "${TRAFFIC_VALIDATOR}"', b'/usr/bin/true'),
            (b'/usr/bin/systemctl stop -- "${ANCHOR}"\nwait_state "${LIFECYCLE}" inactive dead',
             b'/usr/bin/true\nwait_state "${LIFECYCLE}" inactive dead'),
            (b'"liveProductionAcceptance":"pending"', b'"liveProductionAcceptance":"passed"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.runtime_cycle.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(runtime_cycle=self.runtime_cycle.replace(before, after))

    def test_runtime_cycle_keeps_signal_cleanup_armed_through_receipt(self) -> None:
        text = self.runtime_cycle.decode("utf-8", errors="strict")
        cleanup_start = "cleanup_on_exit() {"
        cleanup_disarm = "  trap - EXIT HUP INT TERM"
        exit_trap = "trap cleanup_on_exit EXIT"
        signal_trap = "trap 'exit 1' HUP INT TERM"
        receipt = '"schema":"coding-agent-local-network-namespace-runtime-cycle/v1"'
        rollback_receipt = '"rollbackOnFailure":true'
        final_disarm = "\ntrap - EXIT HUP INT TERM\n"

        self.assertEqual(1, text.count(cleanup_disarm))
        self.assertEqual(1, text.count(signal_trap))
        self.assertEqual(1, text.count(rollback_receipt))
        self.assertEqual(1, text.count(final_disarm))

        positions = (
            text.index(cleanup_start),
            text.index(cleanup_disarm),
            text.index(exit_trap),
            text.index(signal_trap),
            text.index(receipt),
            text.index(rollback_receipt),
            text.index(final_disarm),
        )
        self.assertEqual(tuple(sorted(positions)), positions)

    def test_rejects_documentation_or_shell_gate_removal(self) -> None:
        lint_entries = (
            b'  "tools/ci/verify_local_network_namespace_runtime.sh"\n',
            b'  "tools/ci/validate_local_network_namespace_runtime_cycle.sh"\n',
        )
        install_command = (b"sudo bash tools/ci/install_local_network_namespace_lifecycle.sh "
                           b"/absolute/root-owned/netns-assets /absolute/root-owned/netns-config "
                           b"<api-resolv-sha256> <api-hosts-sha256> <worker-resolv-sha256> <worker-hosts-sha256> "
                           b"<topology-config-sha256>\n")
        runtime_command = b"sudo bash tools/ci/validate_local_network_namespace_runtime_cycle.sh\n"
        for lint_entry in lint_entries:
            self.assertEqual(1, self.shell_lint.count(lint_entry))
            with self.assertRaises(self.policy.ContractError):
                self.validate(shell_lint=self.shell_lint.replace(lint_entry, b""))
        for command in (install_command, runtime_command):
            self.assertEqual(1, self.readme.count(command))
            with self.assertRaises(self.policy.ContractError):
                self.validate(readme=self.readme.replace(command, b""))

    def test_cli_reports_static_boundary(self) -> None:
        import contextlib
        import io
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.policy.main([str(ROOT)]))
        self.assertIn("does not infer Guest mutation", output.getvalue())


if __name__ == "__main__":
    unittest.main()
