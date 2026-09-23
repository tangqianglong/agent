from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import sys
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
            (b'PROXY_MANIFEST_TARGET="/etc/coding-agent/sql-relay-proxyd.sha256"', b'PROXY_MANIFEST_TARGET="/tmp/proxy.sha256"'),
            (b'/usr/bin/cmp --silent -- "${rendered_path}" "${staging}/${artifact_name}"', b'/usr/bin/true'),
            (b'/usr/bin/ln --no-target-directory -- "${manifest_stage}" "${PROXY_MANIFEST_TARGET}"', b'/usr/bin/cp --force "${manifest_stage}" "${PROXY_MANIFEST_TARGET}"'),
            (b'/usr/bin/systemctl daemon-reload', b'/usr/bin/systemctl enable --now coding-agent-api-sql-relay.socket'),
            (b'require_unit_static "${unit_name}"', b'/usr/bin/true'),
            (b'"active":false,"startStopMutation":"none"', b'"active":true,"startStopMutation":"start"'),
            (b'first installation is incomplete and remains inert', b'partial installation accepted'),
        )
        for before, after in mutations:
            with self.subTest(before=before):
                self.assertGreaterEqual(self.installer.count(before), 1)
                with self.assertRaises(self.validator.ContractError):
                    self.validate(installer_raw=self.installer.replace(before, after, 1))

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
        self.assertEqual("unverified", receipt["sqlConnectivity"])
        self.assertEqual("application-contract-pending", receipt["sqlTlsIdentity"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])


if __name__ == "__main__":
    unittest.main()
