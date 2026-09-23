from __future__ import annotations

import contextlib
import hashlib
import io
import json
import unittest
from pathlib import Path

from tools.ci import render_local_sql_relay_units as renderer
from tools.ci import validate_local_sql_relay_contract as contract

ROOT = Path(__file__).resolve().parents[3]
POLICY = ROOT / "deploy/local-sql-relay-policy.json"
TOPOLOGY_POLICY = ROOT / "deploy/local-network-topology-policy.json"
README = ROOT / "deploy/local-systemd/README.md"


def json_bytes(value: object) -> bytes:
    return (json.dumps(value, separators=(",", ":")) + "\n").encode("utf-8")


def topology_value() -> dict[str, object]:
    return {
        "schema": renderer.TOPOLOGY_SCHEMA,
        "policySha256": hashlib.sha256(TOPOLOGY_POLICY.read_bytes()).hexdigest(),
        "roles": [
            {"id": "api", "subnet": "10.240.0.0/30", "hostAddress": "10.240.0.1", "namespaceAddress": "10.240.0.2"},
            {"id": "worker", "subnet": "10.240.0.4/30", "hostAddress": "10.240.0.5", "namespaceAddress": "10.240.0.6"},
        ],
    }


def relay_value(topology_raw: bytes) -> dict[str, object]:
    return {
        "schema": renderer.RELAY_SCHEMA,
        "topologySha256": hashlib.sha256(topology_raw).hexdigest(),
        "socketProxydSha256": "531108f46976f24046072d1b68dd7db0e601911ef2919d6d072a457bf816c9de",
        "roles": [
            {"id": "api", "backendAddress": "172.19.208.1", "backendPort": 1433},
            {"id": "worker", "backendAddress": "172.19.208.1", "backendPort": 1433},
        ],
    }


class LocalSqlRelayContractTests(unittest.TestCase):
    def setUp(self) -> None:
        self.topology_raw = json_bytes(topology_value())
        self.relay = relay_value(self.topology_raw)
        self.relay_raw = json_bytes(self.relay)

    def test_repository_source_contract_passes(self) -> None:
        receipt = contract.validate_repository(ROOT)
        self.assertEqual("passed", receipt["status"])
        self.assertEqual(["api", "worker"], receipt["roles"])
        self.assertEqual(5, receipt["renderedArtifacts"])
        self.assertFalse(receipt["wildcardListeners"])
        self.assertEqual("unverified", receipt["sqlConnectivity"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])

    def test_policy_is_exact_and_rejects_weakened_wildcard_boundary(self) -> None:
        raw = POLICY.read_bytes()
        self.assertEqual(renderer.POLICY_SCHEMA, renderer.validate_policy_document(raw)["schema"])
        value = json.loads(raw)
        value["listener"]["wildcardForbidden"] = False
        with self.assertRaisesRegex(renderer.ContractError, "exact contract"):
            renderer.validate_policy_document(json_bytes(value))

    def test_duplicate_json_property_and_non_lf_input_are_rejected(self) -> None:
        duplicate = self.topology_raw.replace(
            b'"schema":"coding-agent-local-network-topology-input/v1"',
            b'"schema":"coding-agent-local-network-topology-input/v1","schema":"duplicate"',
            1,
        )
        with self.assertRaisesRegex(renderer.ContractError, "duplicate JSON property"):
            renderer.parse_render_input(duplicate, self.relay_raw)
        with self.assertRaisesRegex(renderer.ContractError, "UTF-8/LF/no-BOM"):
            renderer.parse_render_input(self.topology_raw.replace(b"\n", b"\r\n"), self.relay_raw)

    def test_relay_input_is_bound_to_exact_topology_bytes(self) -> None:
        self.relay["topologySha256"] = "0" * 64
        with self.assertRaisesRegex(renderer.ContractError, "not bound"):
            renderer.parse_render_input(self.topology_raw, json_bytes(self.relay))

    def test_topology_role_order_and_link_address_order_are_fail_closed(self) -> None:
        value = topology_value()
        value["roles"].reverse()
        raw = json_bytes(value)
        relay_input = relay_value(raw)
        with self.assertRaisesRegex(renderer.ContractError, "order or identity"):
            renderer.parse_render_input(raw, json_bytes(relay_input))

        value = topology_value()
        value["roles"][0]["hostAddress"] = "10.240.0.2"
        raw = json_bytes(value)
        relay_input = relay_value(raw)
        with self.assertRaisesRegex(renderer.ContractError, "/30 order"):
            renderer.parse_render_input(raw, json_bytes(relay_input))

    def test_backend_requires_canonical_rfc1918_non_link_address(self) -> None:
        for address, message in (
            ("8.8.8.8", "RFC1918"),
            ("127.0.0.1", "RFC1918|unicast"),
            ("10.240.0.1", "collides"),
            ("010.0.0.1", "literal IPv4"),
        ):
            with self.subTest(address=address):
                value = json.loads(self.relay_raw)
                value["roles"][0]["backendAddress"] = address
                with self.assertRaisesRegex(renderer.ContractError, message):
                    renderer.parse_render_input(self.topology_raw, json_bytes(value))

    def test_backend_port_and_role_identity_are_exact(self) -> None:
        value = json.loads(self.relay_raw)
        value["roles"][0]["backendPort"] = 14330
        with self.assertRaisesRegex(renderer.ContractError, "must be 1433"):
            renderer.parse_render_input(self.topology_raw, json_bytes(value))

        value = json.loads(self.relay_raw)
        value["roles"][0]["id"] = "worker"
        with self.assertRaisesRegex(renderer.ContractError, "order or identity"):
            renderer.parse_render_input(self.topology_raw, json_bytes(value))

    def test_renderer_binds_each_socket_only_to_its_role_host_address(self) -> None:
        artifacts = renderer.render_from_bytes(self.topology_raw, self.relay_raw)
        api = artifacts["coding-agent-api-sql-relay.socket"].decode()
        worker = artifacts["coding-agent-worker-sql-relay.socket"].decode()
        self.assertIn("ListenStream=10.240.0.1:1433\n", api)
        self.assertNotIn("10.240.0.5", api)
        self.assertIn("ListenStream=10.240.0.5:1433\n", worker)
        self.assertNotIn("10.240.0.1", worker)
        for unit in (api, worker):
            self.assertNotIn("0.0.0.0", unit)
            self.assertNotIn("[::]", unit)
            self.assertNotIn("[Install]", unit)
            self.assertIn("Accept=no", unit)
            self.assertIn("FreeBind=no", unit)
            self.assertIn("ReusePort=no", unit)

    def test_renderer_uses_dedicated_service_identity_and_bounded_proxy(self) -> None:
        artifacts = renderer.render_from_bytes(self.topology_raw, self.relay_raw)
        for role in renderer.ROLES:
            service = artifacts[f"coding-agent-{role}-sql-relay.service"].decode()
            self.assertIn("Type=notify", service)
            self.assertIn("DynamicUser=yes", service)
            self.assertIn("--connections-max=64 --exit-idle-time=30s", service)
            self.assertIn("NoNewPrivileges=yes", service)
            self.assertIn("CapabilityBoundingSet=\n", service)
            self.assertIn("MemoryMax=64M", service)
            self.assertIn("MemorySwapMax=0", service)
            self.assertIn("TasksMax=64", service)
            self.assertIn(f"PartOf=coding-agent-{role}.service", service)
            self.assertNotIn("Environment=", service)
            self.assertNotIn("ExecStart=/bin/sh", service)
            self.assertNotIn("[Install]", service)

    def test_renderer_emits_exact_proxy_hash_manifest(self) -> None:
        artifacts = renderer.render_from_bytes(self.topology_raw, self.relay_raw)
        self.assertEqual(
            b"531108f46976f24046072d1b68dd7db0e601911ef2919d6d072a457bf816c9de  /usr/lib/systemd/systemd-socket-proxyd\n",
            artifacts["sql-relay-proxyd.sha256"],
        )
        for role in renderer.ROLES:
            service = artifacts[f"coding-agent-{role}-sql-relay.service"]
            self.assertIn(b"sha256sum --check --strict --status /etc/coding-agent/sql-relay-proxyd.sha256", service)

    def test_transport_contract_remains_tcp_passthrough_not_sql_acceptance(self) -> None:
        policy = renderer.validate_policy_document(POLICY.read_bytes())
        self.assertTrue(policy["transportSecurity"]["tcpPassthroughOnly"])
        self.assertTrue(policy["transportSecurity"]["relayDoesNotTerminateTls"])
        self.assertTrue(policy["transportSecurity"]["relayDoesNotProveSqlAcceptance"])
        self.assertEqual("application-contract", policy["transportSecurity"]["sqlTlsAndIdentityValidation"])

    def test_network_policy_requires_both_role_sql_relay_destinations(self) -> None:
        raw = TOPOLOGY_POLICY.read_bytes()
        contract.validate_network_policy(raw)
        value = json.loads(raw)
        value["roles"][1]["egress"] = [entry for entry in value["roles"][1]["egress"] if entry["id"] != "sql"]
        with self.assertRaisesRegex(contract.ContractError, "worker SQL relay"):
            contract.validate_network_policy(json_bytes(value))

    def test_documentation_keeps_commands_and_acceptance_boundary(self) -> None:
        text = README.read_text(encoding="utf-8")
        contract.validate_readme(text)
        with self.assertRaisesRegex(contract.ContractError, "documentation"):
            contract.validate_readme(text.replace(contract.TEST_COMMAND, "removed", 1))

    def test_validator_cli_receipt_never_claims_sql_or_live_acceptance(self) -> None:
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, contract.main([str(ROOT)]))
        receipt = json.loads(output.getvalue())
        self.assertEqual("passed", receipt["status"])
        self.assertEqual("unverified", receipt["sqlConnectivity"])
        self.assertEqual("application-contract-pending", receipt["sqlTlsIdentity"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])
        self.assertEqual("none", receipt["mutation"])


if __name__ == "__main__":
    unittest.main()
