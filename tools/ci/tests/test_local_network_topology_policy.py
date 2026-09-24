from __future__ import annotations

import contextlib
import hashlib
import importlib.util
import io
import json
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
VALIDATOR = ROOT / "tools/ci/validate_local_network_topology_policy.py"


def load_contract():
    spec = importlib.util.spec_from_file_location("coding_agent_local_network_topology_policy", VALIDATOR)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local network topology policy validator")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class LocalNetworkTopologyPolicyTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.contract = load_contract()
        cls.sources = {
            relative: (ROOT / relative).read_text(encoding="utf-8")
            for relative in (
                cls.contract.POLICY_PATH,
                cls.contract.README_PATH,
                cls.contract.MANAGER_PATH,
                cls.contract.RUNTIME_MANAGER_PATH,
                cls.contract.API_UNIT_PATH,
                cls.contract.WORKER_UNIT_PATH,
                cls.contract.HEALTH_CHECK_PATH,
                cls.contract.OPENAI_TRANSPORT_PATH,
                cls.contract.PRODUCTION_CONFIG_PATH,
            )
        }

    def validate_sources(self, replacements: dict[Path, str] | None = None) -> None:
        selected = dict(self.sources)
        if replacements:
            selected.update(replacements)

        def read(_root: Path, relative: Path, _label: str) -> str:
            return selected[relative]

        with patch.object(self.contract, "_read_bounded_text", side_effect=read):
            self.contract.validate(ROOT)

    def mutate_policy(self, mutation) -> str:
        value = json.loads(self.sources[self.contract.POLICY_PATH])
        mutation(value)
        return json.dumps(value, indent=2, ensure_ascii=False) + "\n"

    def assert_policy_rejected(self, mutation) -> None:
        mutated = self.mutate_policy(mutation)
        with self.assertRaisesRegex(self.contract.ContractError, "policy differs"):
            self.validate_sources({self.contract.POLICY_PATH: mutated})

    @staticmethod
    def role(policy: dict, role_id: str) -> dict:
        return next(role for role in policy["roles"] if role["id"] == role_id)

    def test_repository_contract(self) -> None:
        self.contract.validate(ROOT)

    def test_rejects_default_route_forwarding_nat_or_host_fallback(self) -> None:
        for field in ("defaultRoute", "ipForwarding", "nat", "hostNetworkFallback"):
            with self.subTest(field=field):
                self.assert_policy_rejected(lambda value, field=field: value["failClosedDefaults"].update({field: True}))

    def test_rejects_ambient_proxy_unrestricted_dns_or_inter_role_routing(self) -> None:
        for field in ("ambientProxyFallback", "unrestrictedDns", "interRoleRouting"):
            with self.subTest(field=field):
                self.assert_policy_rejected(lambda value, field=field: value["failClosedDefaults"].update({field: True}))

    def test_rejects_unbound_or_collision_unchecked_addressing(self) -> None:
        self.assert_policy_rejected(
            lambda value: value["addressAdmission"].update(collisionPreflightRequired=False)
        )
        self.assert_policy_rejected(
            lambda value: value["addressAdmission"].update(literalAddressesCommitted=True)
        )

    def test_rejects_api_ingress_port_or_source_expansion(self) -> None:
        self.assert_policy_rejected(
            lambda value: self.role(value, "api")["ingress"][0].update(port=80)
        )
        self.assert_policy_rejected(
            lambda value: self.role(value, "api")["ingress"][0].update(source="lan")
        )

    def test_rejects_worker_public_or_operator_ingress(self) -> None:
        self.assert_policy_rejected(
            lambda value: self.role(value, "worker")["ingress"].append(
                {"id": "public", "protocol": "tcp", "port": 8080, "source": "host-local-ingress-relay", "tls": "application-contract"}
            )
        )

    def test_rejects_missing_model_proxy_sandbox_sql_or_otlp_channel(self) -> None:
        for role_id, channel_id in (
            ("worker", "model-connect-proxy"),
            ("worker", "sandbox-daemon"),
            ("worker", "sql"),
            ("api", "otlp"),
        ):
            with self.subTest(role=role_id, channel=channel_id):
                self.assert_policy_rejected(
                    lambda value, role_id=role_id, channel_id=channel_id: self.role(value, role_id)["egress"].__setitem__(
                        slice(None),
                        [entry for entry in self.role(value, role_id)["egress"] if entry["id"] != channel_id],
                    )
                )

    def test_rejects_direct_model_fallback_or_wildcard_relay(self) -> None:
        self.assert_policy_rejected(
            lambda value: value["relayRequirements"].update(modelDirectSocketFallback=True)
        )
        self.assert_policy_rejected(
            lambda value: value["relayRequirements"].update(wildcardListenersForbidden=False)
        )

    def test_rejects_false_live_acceptance(self) -> None:
        self.assert_policy_rejected(
            lambda value: value["runtimeAcceptance"].update(status="passed")
        )
        self.assert_policy_rejected(
            lambda value: value["scope"].update(liveProductionAcceptance="passed")
        )

    def test_rejects_duplicate_json_properties(self) -> None:
        original = self.sources[self.contract.POLICY_PATH]
        mutated = original.replace(
            '  "policyId": "hyperv-guest-local-systemd-first-deployment",\n',
            '  "policyId": "hyperv-guest-local-systemd-first-deployment",\n  "policyId": "duplicate",\n',
            1,
        )
        with self.assertRaisesRegex(self.contract.ContractError, "duplicate JSON property"):
            self.validate_sources({self.contract.POLICY_PATH: mutated})

    def test_rejects_runtime_helper_fail_closed_source_drift(self) -> None:
        runtime_manager = self.sources[self.contract.RUNTIME_MANAGER_PATH]
        mutations = (
            runtime_manager.replace(
                "            applied.append(role)\n            _apply_role(runner, role)",
                "            _apply_role(runner, role)\n            applied.append(role)",
                1,
            ),
            runtime_manager.replace(
                "_require_role_rollback_complete(runner, role)",
                "# rollback verification removed",
                1,
            ),
            runtime_manager.replace(
                '"liveProductionAcceptance": "pending"',
                '"liveProductionAcceptance": "passed"',
                1,
            ),
            runtime_manager.replace(
                hashlib.sha256(self.sources[self.contract.POLICY_PATH].encode("utf-8")).hexdigest(),
                "0" * 64,
                1,
            ),
        )
        for mutated in mutations:
            with self.subTest(digest=hashlib.sha256(mutated.encode()).hexdigest()):
                self.assertNotEqual(runtime_manager, mutated)
                with self.assertRaisesRegex(self.contract.ContractError, "runtime helper digest"):
                    self.validate_sources({self.contract.RUNTIME_MANAGER_PATH: mutated})

    def test_rejects_runtime_manager_helper_bypass_or_weakened_ordering(self) -> None:
        manager = self.sources[self.contract.MANAGER_PATH]
        mutations = (
            manager.replace("  run_topology apply\n  run_topology verify", "  run_topology verify\n  run_topology apply", 1),
            manager.replace("      run_topology verify\n      run_topology remove", "      run_topology remove\n      run_topology verify", 1),
            manager.replace("  run_topology apply", "  run_topology apply || true", 1),
            manager.replace("  trap 'exit 1' HUP INT TERM", "  trap 'exit 1' INT TERM", 1),
            manager.replace("  trap '' HUP INT TERM", "  : # signal commit barrier removed", 1),
            manager.replace("  trap - EXIT HUP INT TERM", "  trap - EXIT INT TERM", 1),
            manager.replace(',"rollbackOnFailure":true', "", 1),
            manager.replace(
                '"liveProductionAcceptance":"pending"}\\n\'\n  trap - EXIT HUP INT TERM',
                '"liveProductionAcceptance":"pending"}\\n\'\n  :\n  trap - EXIT HUP INT TERM',
                1,
            ),
            manager.replace(
                "start_namespaces() {",
                "start_namespaces() {\n  /usr/sbin/ip link add bypass-host type veth peer name bypass-ns",
                1,
            ),
        )
        for mutated in mutations:
            with self.subTest(digest=hashlib.sha256(mutated.encode()).hexdigest()):
                self.assertNotEqual(manager, mutated)
                with self.assertRaisesRegex(
                    self.contract.ContractError,
                    "topology binding|bypasses the hash-pinned topology helper",
                ):
                    self.validate_sources({self.contract.MANAGER_PATH: mutated})

    def test_rejects_runtime_manager_false_acceptance_receipts(self) -> None:
        manager = self.sources[self.contract.MANAGER_PATH]
        for old, new in (
            ('"egressConfigured":false', '"egressConfigured":true'),
            ('"relayConfigured":false', '"relayConfigured":true'),
            ('"liveProductionAcceptance":"pending"', '"liveProductionAcceptance":"passed"'),
        ):
            with self.subTest(field=old):
                mutated = manager.replace(old, new, 1)
                self.assertNotEqual(manager, mutated)
                with self.assertRaisesRegex(self.contract.ContractError, "topology binding"):
                    self.validate_sources({self.contract.MANAGER_PATH: mutated})

    def test_rejects_namespace_or_ambient_proxy_fallback_in_units(self) -> None:
        api = self.sources[self.contract.API_UNIT_PATH]
        mutated = api.replace(
            "NetworkNamespacePath=/run/netns/agent-api",
            "NetworkNamespacePath=/proc/1/ns/net",
            1,
        )
        with self.assertRaisesRegex(self.contract.ContractError, "namespace binding"):
            self.validate_sources({self.contract.API_UNIT_PATH: mutated})

        worker = self.sources[self.contract.WORKER_UNIT_PATH]
        mutated = worker.replace(
            "Environment=HOME=/var/lib/coding-agent/worker TMPDIR=/tmp",
            "Environment=HOME=/var/lib/coding-agent/worker TMPDIR=/tmp HTTPS_PROXY=http://ambient.invalid:3128",
            1,
        )
        with self.assertRaisesRegex(self.contract.ContractError, "network fallback"):
            self.validate_sources({self.contract.WORKER_UNIT_PATH: mutated})

    def test_rejects_worker_explicit_proxy_health_requirement_removal(self) -> None:
        health = self.sources[self.contract.HEALTH_CHECK_PATH]
        mutated = health.replace(
            "if (hostOptions.RunsWorker && transportEvidence.Descriptor?.UsesEgressProxy != true)",
            "if (false)",
            1,
        )
        with self.assertRaisesRegex(self.contract.ContractError, "explicit model proxy requirement"):
            self.validate_sources({self.contract.HEALTH_CHECK_PATH: mutated})

    def test_rejects_openai_ambient_proxy_or_connect_policy_drift(self) -> None:
        transport = self.sources[self.contract.OPENAI_TRANSPORT_PATH]
        mutated = transport.replace('"ambient-proxy=false"', '"ambient-proxy=true"', 1)
        with self.assertRaisesRegex(self.contract.ContractError, "explicit CONNECT"):
            self.validate_sources({self.contract.OPENAI_TRANSPORT_PATH: mutated})

    def test_rejects_sandbox_network_or_otlp_mtls_weakening(self) -> None:
        production = json.loads(self.sources[self.contract.PRODUCTION_CONFIG_PATH])
        production["AgentExecution"]["NetworkMode"] = "bridge"
        mutated = json.dumps(production, indent=2) + "\n"
        with self.assertRaisesRegex(self.contract.ContractError, "sandbox execution network mode"):
            self.validate_sources({self.contract.PRODUCTION_CONFIG_PATH: mutated})

        production = json.loads(self.sources[self.contract.PRODUCTION_CONFIG_PATH])
        production["OpenTelemetry"]["RequireMutualTlsInProduction"] = False
        mutated = json.dumps(production, indent=2) + "\n"
        with self.assertRaisesRegex(self.contract.ContractError, "OTLP mutual TLS"):
            self.validate_sources({self.contract.PRODUCTION_CONFIG_PATH: mutated})

    def test_rejects_documentation_or_command_removal(self) -> None:
        readme = self.sources[self.contract.README_PATH]
        for fragment in (
            self.contract.VALIDATOR_COMMAND,
            self.contract.TEST_COMMAND,
            "Repository validation alone does not establish which revision is installed on a Guest",
            "Worker model traffic must use the application's explicit CONNECT proxy contract",
        ):
            with self.subTest(fragment=fragment):
                mutated = readme.replace(fragment, "removed", 1)
                with self.assertRaisesRegex(self.contract.ContractError, "topology documentation"):
                    self.validate_sources({self.contract.README_PATH: mutated})

    def test_cli_reports_source_only_boundary(self) -> None:
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, self.contract.main([str(ROOT)]))
        receipt = output.getvalue()
        self.assertIn("no links, routes, relays, firewall rules or services changed", receipt)
        self.assertIn("live production acceptance pending", receipt)


if __name__ == "__main__":
    unittest.main()
