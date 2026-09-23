from __future__ import annotations

import contextlib
import importlib.util
import io
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_service_prerequisite_contract.py"
INSTALLER = ROOT / "tools/ci/install_local_service_prerequisites.sh"
API_UNIT = ROOT / "deploy/local-systemd/coding-agent-api.service"
WORKER_UNIT = ROOT / "deploy/local-systemd/coding-agent-worker.service"
README = ROOT / "deploy/local-systemd/README.md"
SHELL_LINT = ROOT / "tools/ci/lint_shell_scripts.sh"


def load_policy():
    spec = importlib.util.spec_from_file_location("coding_agent_local_service_prerequisite_contract", VALIDATOR)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local service prerequisite contract validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class LocalServicePrerequisiteContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.policy = load_policy()
        cls.installer = INSTALLER.read_bytes()
        cls.api_unit = API_UNIT.read_bytes()
        cls.worker_unit = WORKER_UNIT.read_bytes()
        cls.readme = README.read_bytes()
        cls.shell_lint = SHELL_LINT.read_bytes()

    def validate(self, installer=None, api_unit=None, worker_unit=None, readme=None, shell_lint=None) -> None:
        self.policy.validate_prerequisite_contract(
            self.installer if installer is None else installer,
            self.api_unit if api_unit is None else api_unit,
            self.worker_unit if worker_unit is None else worker_unit,
            self.readme if readme is None else readme,
            self.shell_lint if shell_lint is None else shell_lint,
        )

    def test_repository_prerequisite_contract(self) -> None:
        self.policy.validate_repository(ROOT)

    def test_installer_contract(self) -> None:
        self.validate()

    def test_rejects_unit_binding_drift(self) -> None:
        for label, api_unit, worker_unit in (
            ("api", self.api_unit + b"# drift\n", self.worker_unit),
            ("worker", self.api_unit, self.worker_unit + b"# drift\n"),
        ):
            with self.subTest(label=label):
                with self.assertRaises(self.policy.ContractError):
                    self.validate(api_unit=api_unit, worker_unit=worker_unit)

    def test_rejects_weakened_or_side_effect_expanded_installer(self) -> None:
        mutations = (
            (b'[[ "$(/usr/bin/id -u)" == "0" ]]', b'/usr/bin/true'),
            (b'/usr/sbin/groupadd --system -- "${API_GROUP}"', b'/usr/bin/true'),
            (b'/usr/sbin/useradd --system --gid "${API_GROUP}"', b'/usr/sbin/useradd --gid "${API_GROUP}"'),
            (b'/usr/bin/passwd --lock "${WORKER_USER}" >/dev/null', b'/usr/bin/true'),
            (b'/usr/bin/mkdir --mode=0755 -- "${APP_PARENT}"', b'/usr/bin/install -d "${APP_PARENT}"'),
            (b'require_unit_inert "coding-agent-worker.service"', b'/usr/bin/true'),
            (b'"namespaceMutation":"none"', b'"namespaceMutation":"created"'),
            (b'"liveProductionAcceptance":"pending"', b'"liveProductionAcceptance":"accepted"'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                expected_count = 2 if before == b'require_unit_inert "coding-agent-worker.service"' else 1
                self.assertEqual(expected_count, self.installer.count(before))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(installer=self.installer.replace(before, after, 1))

    def test_rejects_numeric_nss_collision_check_removal(self) -> None:
        required = b'passwd_by_uid="$(/usr/bin/getent passwd "${uid}")" || fail "numeric UID ${uid} is not resolvable"'
        self.assertEqual(1, self.installer.count(required))
        with self.assertRaisesRegex(self.policy.ContractError, "lost a required fail-closed step"):
            self.validate(installer=self.installer.replace(required, b'/usr/bin/true', 1))

    def test_rejects_shell_gate_or_documentation_removal(self) -> None:
        lint_entry = b'  "tools/ci/install_local_service_prerequisites.sh"\n'
        self.assertEqual(1, self.shell_lint.count(lint_entry))
        with self.assertRaises(self.policy.ContractError):
            self.validate(shell_lint=self.shell_lint.replace(lint_entry, b""))
        command = b"sudo bash tools/ci/install_local_service_prerequisites.sh\n"
        self.assertEqual(1, self.readme.count(command))
        with self.assertRaises(self.policy.ContractError):
            self.validate(readme=self.readme.replace(command, b""))
        for boundary, weakened in (
            (
                b"exact local-files entries must then round-trip uniquely through both name and\nnumeric NSS lookups",
                b"numeric IDs are trusted without NSS checks",
            ),
            (b"does not enable or start either service", b"enables both services"),
        ):
            with self.subTest(boundary=boundary):
                self.assertEqual(1, self.readme.count(boundary))
                with self.assertRaises(self.policy.ContractError):
                    self.validate(readme=self.readme.replace(boundary, weakened))

    def test_cli_reports_source_contract_only(self) -> None:
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.policy.main([str(ROOT)]))
        self.assertIn("static validation does not infer Guest mutation or runtime state", output.getvalue())


if __name__ == "__main__":
    unittest.main()
