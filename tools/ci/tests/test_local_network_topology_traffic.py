from __future__ import annotations

import importlib.util
import json
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_network_topology_traffic.py"


def load_validator():
    spec = importlib.util.spec_from_file_location("coding_agent_local_network_topology_traffic", VALIDATOR)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local network topology traffic validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def config_bytes() -> bytes:
    value = {
        "schema": "coding-agent-local-network-topology-input/v1",
        "policySha256": "64d1116215d1ae89c7f30bf32c79f2db49e040a92a05e463bac1fe7b169821a6",
        "roles": [
            {
                "id": "api",
                "subnet": "10.240.0.0/30",
                "hostAddress": "10.240.0.1",
                "namespaceAddress": "10.240.0.2",
            },
            {
                "id": "worker",
                "subnet": "10.240.0.4/30",
                "hostAddress": "10.240.0.5",
                "namespaceAddress": "10.240.0.6",
            },
        ],
    }
    return (json.dumps(value, sort_keys=True, separators=(",", ":")) + "\n").encode("utf-8")


class LocalNetworkTopologyTrafficTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.validator = load_validator()

    def test_exact_topology_input_is_admitted(self) -> None:
        roles = self.validator.parse_topology_config(config_bytes())
        self.assertEqual({"api", "worker"}, set(roles))
        self.assertEqual("10.240.0.1", roles["api"].host_address)
        self.assertEqual("10.240.0.6", roles["worker"].namespace_address)

    def test_topology_input_rejects_duplicate_extra_or_offset_drift(self) -> None:
        duplicate = config_bytes().replace(
            b'"schema":"coding-agent-local-network-topology-input/v1"',
            b'"schema":"coding-agent-local-network-topology-input/v1","schema":"duplicate"',
        )
        with self.assertRaisesRegex(self.validator.TrafficValidationError, "duplicate JSON property"):
            self.validator.parse_topology_config(duplicate)

        value = json.loads(config_bytes())
        value["extra"] = True
        with self.assertRaisesRegex(self.validator.TrafficValidationError, "properties differ"):
            self.validator.parse_topology_config(
                (json.dumps(value, sort_keys=True, separators=(",", ":")) + "\n").encode()
            )

        value.pop("extra")
        value["roles"][0]["hostAddress"] = "10.240.0.2"
        with self.assertRaisesRegex(self.validator.TrafficValidationError, "offsets"):
            self.validator.parse_topology_config(
                (json.dumps(value, sort_keys=True, separators=(",", ":")) + "\n").encode()
            )

    def test_case_inventory_freezes_role_specific_allow_and_deny_contract(self) -> None:
        actual = {
            case.case_id: (
                case.listener_context,
                case.client_context,
                case.target,
                case.port,
                case.expected,
            )
            for case in self.validator.TRAFFIC_CASES
        }
        self.assertEqual(
            {
                "api-egress-sql-allowed": ("host", "api", "api-host", 1433, "allowed"),
                "api-egress-model-denied": ("host", "api", "api-host", 3128, "firewall-drop"),
                "worker-egress-model-allowed": ("host", "worker", "worker-host", 3128, "allowed"),
                "worker-egress-public-denied": ("host", "worker", "worker-host", 8080, "firewall-drop"),
                "api-public-ingress-allowed": ("api", "host", "api-namespace", 8080, "allowed"),
                "api-unreviewed-ingress-denied": ("api", "host", "api-namespace", 9999, "firewall-drop"),
                "worker-management-ingress-allowed": ("worker", "host", "worker-namespace", 8081, "allowed"),
                "worker-public-ingress-denied": ("worker", "host", "worker-namespace", 8080, "firewall-drop"),
                "api-to-worker-denied": ("worker", "api", "worker-namespace", 8081, "no-route"),
                "worker-direct-egress-denied": (None, "worker", "documentation-test-net", 443, "no-route"),
            },
            actual,
        )

    def test_execute_cases_requires_every_expected_observation(self) -> None:
        receipt = self.validator.execute_cases(lambda case: case.expected)
        self.assertEqual("passed", receipt["status"])
        self.assertEqual(4, receipt["allowedCases"])
        self.assertEqual(6, receipt["deniedCases"])
        self.assertEqual(4, receipt["firewallDropCases"])
        self.assertEqual(2, receipt["noRouteCases"])
        self.assertEqual(10, len(receipt["cases"]))

        with self.assertRaisesRegex(self.validator.TrafficValidationError, "expected"):
            self.validator.execute_cases(
                lambda case: "allowed" if case.case_id == "worker-public-ingress-denied" else case.expected
            )

    def test_receipt_never_claims_relays_role_mutation_or_production_acceptance(self) -> None:
        receipt = self.validator.execute_cases(lambda case: case.expected)
        self.assertFalse(receipt["relayConfigured"])
        self.assertEqual("none", receipt["apiWorkerMutation"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])
        self.assertFalse(receipt["defaultRoutePresent"])
        self.assertFalse(receipt["interRoleTrafficAllowed"])
        self.assertFalse(receipt["directExternalEgressAllowed"])

    def test_target_addresses_are_derived_only_from_admitted_config_or_test_net(self) -> None:
        roles = self.validator.parse_topology_config(config_bytes())
        expected = {
            "api-host": "10.240.0.1",
            "api-namespace": "10.240.0.2",
            "worker-host": "10.240.0.5",
            "worker-namespace": "10.240.0.6",
            "documentation-test-net": "192.0.2.1",
        }
        for case in self.validator.TRAFFIC_CASES:
            with self.subTest(case=case.case_id):
                self.assertEqual(expected[case.target], self.validator._target_address(case, roles))

    def test_internal_commands_use_absolute_tools_without_shell(self) -> None:
        validator = self.validator
        case = validator.CASE_BY_ID["worker-egress-model-allowed"]
        fake_script = Path("/root/traffic.py")
        self.assertEqual("/usr/bin/python3", validator.PYTHON_BINARY.as_posix())
        self.assertEqual("/usr/sbin/ip", validator.IP_BINARY.as_posix())
        original = validator._script_path
        try:
            validator._script_path = lambda: fake_script
            self.assertEqual(
                [str(validator.PYTHON_BINARY), str(fake_script), "--internal-client", case.case_id],
                validator._command("host", "--internal-client", case),
            )
            self.assertEqual(
                [
                    str(validator.IP_BINARY), "netns", "exec", "agent-worker",
                    str(validator.PYTHON_BINARY), str(fake_script), "--internal-client", case.case_id,
                ],
                validator._command("worker", "--internal-client", case),
            )
        finally:
            validator._script_path = original

    def test_source_is_bounded_utf8_lf_no_bom(self) -> None:
        raw = VALIDATOR.read_bytes()
        self.assertGreater(len(raw), 0)
        self.assertLessEqual(len(raw), 65536)
        self.assertFalse(raw.startswith(b"\xef\xbb\xbf"))
        self.assertTrue(raw.endswith(b"\n"))
        self.assertNotIn(b"\r", raw)
        raw.decode("utf-8", errors="strict")


if __name__ == "__main__":
    unittest.main()
