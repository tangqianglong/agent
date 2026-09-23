from __future__ import annotations

import importlib.util
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_network_namespace_contract.py"
MANAGER = ROOT / "tools/ci/manage_local_network_namespaces.sh"
SERVICE = ROOT / "deploy/local-systemd/coding-agent-network-namespaces.service"
INSTALLER = ROOT / "tools/ci/install_local_network_namespace_lifecycle.sh"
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
        cls.service = SERVICE.read_bytes()
        cls.installer = INSTALLER.read_bytes()
        cls.readme = README.read_bytes()
        cls.shell_lint = SHELL_LINT.read_bytes()

    def validate(self, manager=None, service=None, installer=None, readme=None, shell_lint=None) -> None:
        self.policy.validate_contract(
            self.manager if manager is None else manager,
            self.service if service is None else service,
            self.installer if installer is None else installer,
            self.readme if readme is None else readme,
            self.shell_lint if shell_lint is None else shell_lint,
        )

    def test_repository_contract(self) -> None:
        self.policy.validate_repository(ROOT)

    def test_rejects_lifecycle_ordering_or_mount_namespace_regression(self) -> None:
        mutations = (
            (b"PropagatesStopTo=coding-agent-api.service coding-agent-worker.service", b"# removed"),
            (b"StopWhenUnneeded=yes", b"StopWhenUnneeded=no"),
            (b"RestrictNamespaces=net", b"RestrictNamespaces=yes"),
            (b"[Service]\n", b"[Service]\nPrivateTmp=yes\n"),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.service.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(service=self.service.replace(before, after))

    def test_rejects_manager_cleanup_hash_or_egress_regression(self) -> None:
        mutations = (
            (b"CREATED_API=1", b"CREATED_API=0"),
            (b"CREATED_WORKER=1", b"CREATED_WORKER=0"),
            (b"require_namespace_without_processes \"${API_NAMESPACE}\"", b"/usr/bin/true"),
            (b"/usr/bin/sha256sum --check --strict --status -- \"${INPUT_MANIFEST}\"", b"/usr/bin/true"),
            (b'inventory="$(/usr/sbin/ip netns list)" || fail "cannot enumerate named network namespaces"',
             b'inventory="$(/usr/sbin/ip netns list)"'),
            (b'"egressConfigured":false', b'"egressConfigured":true'),
            (b"start) start_namespaces ;;", b"start) /usr/sbin/ip route add default ;;"),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.manager.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(manager=self.manager.replace(before, after))

    def test_rejects_installer_overwrite_activation_or_dependency_regression(self) -> None:
        mutations = (
            (b"/usr/bin/ln --no-target-directory -- \"${service_stage}\" \"${service_target}\"", b"/usr/bin/cp -- \"${service_stage}\" \"${service_target}\""),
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
                    self.validate(installer=self.installer.replace(before, after))

    def test_rejects_documentation_or_shell_gate_removal(self) -> None:
        lint_entry = b'  "tools/ci/manage_local_network_namespaces.sh"\n'
        command = (b"sudo bash tools/ci/install_local_network_namespace_lifecycle.sh "
                   b"/absolute/root-owned/netns-assets /absolute/root-owned/netns-config "
                   b"<api-resolv-sha256> <api-hosts-sha256> <worker-resolv-sha256> <worker-hosts-sha256>\n")
        self.assertEqual(1, self.shell_lint.count(lint_entry))
        self.assertEqual(1, self.readme.count(command))
        with self.assertRaises(self.policy.ContractError):
            self.validate(shell_lint=self.shell_lint.replace(lint_entry, b""))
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
