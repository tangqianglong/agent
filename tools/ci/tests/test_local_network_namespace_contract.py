from __future__ import annotations

import importlib.util
import sys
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
            (b"/usr/bin/ln --no-target-directory -- \"${service_stage}\" \"${service_target}\"", b"/usr/bin/cp -- \"${service_stage}\" \"${service_target}\""),
            (b"/usr/bin/ln --no-target-directory -- \"${topology_manager_stage}\" \"${TOPOLOGY_MANAGER_TARGET}\"", b"/usr/bin/true"),
            (b"/usr/bin/ln --no-target-directory -- \"${topology_config_stage}\" \"${TOPOLOGY_CONFIG_TARGET}\"", b"/usr/bin/true"),
            (b'  "${topology_config_sha256}" "${TOPOLOGY_CONFIG_TARGET}" > "${manifest_stage}"', b'  > "${manifest_stage}"'),
            (b"/usr/bin/ln --symbolic --no-target-directory -- \"../${LIFECYCLE_UNIT}\" \"${api_requirement}\"", b"/usr/bin/true"),
            (b"/usr/bin/systemctl daemon-reload", b"/usr/bin/systemctl enable --now coding-agent-api.service"),
            (b'trap cleanup EXIT\nservice_stage="$(/usr/bin/mktemp "${UNIT_DIRECTORY}/.coding-agent-netns-unit.XXXXXX")" || fail "cannot stage lifecycle unit"',
             b'service_stage="$(/usr/bin/mktemp "${UNIT_DIRECTORY}/.coding-agent-netns-unit.XXXXXX")" || fail "cannot stage lifecycle unit"\ntrap cleanup EXIT'),
            (b'"namespaceMutation":"none"', b'"namespaceMutation":"created"'),
            (b'"liveProductionAcceptance":"pending"', b'"liveProductionAcceptance":"passed"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.installer.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(installer=self.installer.replace(before, after, 1))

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
