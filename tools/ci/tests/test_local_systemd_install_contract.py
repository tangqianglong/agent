from __future__ import annotations

import importlib.util
import sys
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
            (b'/usr/bin/systemctl daemon-reload', b'/usr/bin/systemctl enable --now coding-agent-api.service'),
            (b'"enabled":false,"active":false', b'"enabled":true,"active":true'),
            (b'first installation is incomplete and remains disabled', b'partial installation accepted'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertEqual(1, self.installer.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(installer=self.installer.replace(before, after))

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
        boundary = b"Service enablement and startup have not yet been executed on the Guest."
        self.assertEqual(1, self.readme.count(boundary))
        with self.assertRaises(self.policy.ContractError):
            self.validate(readme=self.readme.replace(boundary, b"Services were started."))

    def test_cli_reports_contract_only(self) -> None:
        import contextlib
        import io
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.policy.main([str(ROOT)]))
        self.assertIn("static validation does not infer Guest runtime state", output.getvalue())


if __name__ == "__main__":
    unittest.main()
