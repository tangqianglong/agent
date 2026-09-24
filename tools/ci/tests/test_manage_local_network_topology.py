from __future__ import annotations

import copy
import hashlib
import importlib.util
import json
import sys
import tempfile
import unittest
from unittest import mock
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
HELPER = ROOT / "tools/ci/manage_local_network_topology.py"


def load_helper():
    spec = importlib.util.spec_from_file_location("coding_agent_local_network_topology_runtime", HELPER)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load local network topology runtime helper")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class StubRunner:
    def __init__(self, output: str) -> None:
        self.output = output
        self.calls: list[tuple[str, ...]] = []

    def run(self, arguments, **_kwargs) -> str:
        self.calls.append(tuple(arguments))
        return self.output


class LocalNetworkTopologyRuntimeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.helper = load_helper()

    def config_value(self) -> dict:
        return {
            "schema": self.helper.CONFIG_SCHEMA,
            "policySha256": self.helper.EXPECTED_POLICY_SHA256,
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

    @staticmethod
    def encode(value: dict) -> bytes:
        return (json.dumps(value, sort_keys=True, separators=(",", ":")) + "\n").encode("utf-8")

    def parse(self, value: dict | None = None):
        return self.helper.parse_config_bytes(self.encode(self.config_value() if value is None else value))

    def test_valid_config_is_canonicalized_to_fixed_role_order(self) -> None:
        value = self.config_value()
        value["roles"].reverse()
        config = self.parse(value)
        self.assertEqual(["api", "worker"], [role.definition.role_id for role in config.roles])
        self.assertEqual("10.240.0.1/30", config.role("api").host_cidr)
        self.assertEqual("10.240.0.6/30", config.role("worker").namespace_cidr)
        self.assertEqual(self.config_value(), self.helper.config_to_json(config))

    def test_rejects_noncanonical_text_envelopes(self) -> None:
        raw = self.encode(self.config_value())
        mutations = (
            b"\xef\xbb\xbf" + raw,
            raw.replace(b"\n", b"\r\n"),
            raw.rstrip(b"\n"),
            raw + b" " * self.helper.MAX_CONFIG_BYTES,
            b"\x00" + raw,
        )
        for mutated in mutations:
            with self.subTest(prefix=mutated[:8], length=len(mutated)):
                with self.assertRaises(self.helper.TopologyError):
                    self.helper.parse_config_bytes(mutated)

    def test_rejects_duplicate_or_extra_properties(self) -> None:
        raw = self.encode(self.config_value())
        duplicate = raw.replace(
            b'"schema":"coding-agent-local-network-topology-input/v1"',
            b'"schema":"coding-agent-local-network-topology-input/v1","schema":"duplicate"',
            1,
        )
        self.assertNotEqual(raw, duplicate)
        with self.assertRaisesRegex(self.helper.TopologyError, "duplicate JSON property"):
            self.helper.parse_config_bytes(duplicate)

        value = self.config_value()
        value["unexpected"] = True
        with self.assertRaisesRegex(self.helper.TopologyError, "properties differ"):
            self.parse(value)

    def test_rejects_policy_digest_or_role_inventory_drift(self) -> None:
        value = self.config_value()
        value["policySha256"] = "0" * 64
        with self.assertRaisesRegex(self.helper.TopologyError, "policy digest differs"):
            self.parse(value)

        for mutation in ("missing", "duplicate", "unknown"):
            value = self.config_value()
            if mutation == "missing":
                value["roles"].pop()
            elif mutation == "duplicate":
                value["roles"][1]["id"] = "api"
            else:
                value["roles"][1]["id"] = "admin"
            with self.subTest(mutation=mutation):
                with self.assertRaises(self.helper.TopologyError):
                    self.parse(value)

    def test_rejects_non_rfc1918_non_30_or_noncanonical_networks(self) -> None:
        for subnet in ("10.240.0.0/29", "10.240.0.1/30", "192.0.2.0/30", "127.0.0.0/30", "fe80::/126"):
            value = self.config_value()
            value["roles"][0]["subnet"] = subnet
            with self.subTest(subnet=subnet):
                with self.assertRaises(self.helper.TopologyError):
                    self.parse(value)

    def test_rejects_host_or_namespace_address_not_fixed_network_offsets(self) -> None:
        for field, address in (("hostAddress", "10.240.0.2"), ("namespaceAddress", "10.240.0.1")):
            value = self.config_value()
            value["roles"][0][field] = address
            with self.subTest(field=field):
                with self.assertRaisesRegex(self.helper.TopologyError, r"network\+1"):
                    self.parse(value)

    def test_rejects_role_network_overlap(self) -> None:
        value = self.config_value()
        value["roles"][1].update(
            subnet="10.240.0.0/30",
            hostAddress="10.240.0.1",
            namespaceAddress="10.240.0.2",
        )
        with self.assertRaisesRegex(self.helper.TopologyError, "must not overlap"):
            self.parse(value)

    def test_collision_preflight_rejects_existing_address_or_nondefault_route(self) -> None:
        config = self.parse()
        addresses = [{"ifname": "vpn0", "addr_info": [{"family": "inet", "local": "10.240.0.9", "prefixlen": 28}]}]
        with self.assertRaisesRegex(self.helper.TopologyError, "conflicts"):
            self.helper.validate_collision_free(config, addresses, [])

        routes = [{"dst": "10.240.0.4/30", "dev": "docker0"}]
        with self.assertRaisesRegex(self.helper.TopologyError, "conflicts"):
            self.helper.validate_collision_free(config, [], routes)

    def test_collision_preflight_ignores_only_default_and_accepts_disjoint_inventory(self) -> None:
        config = self.parse()
        addresses = [{"ifname": "eth0", "addr_info": [{"family": "inet", "local": "172.19.211.17", "prefixlen": 20}]}]
        routes = [{"dst": "default", "gateway": "172.19.208.1"}, {"dst": "172.19.208.0/20", "dev": "eth0"}]
        self.helper.validate_collision_free(config, addresses, routes)

    def test_api_ruleset_is_default_drop_and_exact_port_scoped(self) -> None:
        ruleset = self.helper.render_nft_ruleset(self.parse().role("api"))
        self.assertEqual(2, ruleset.count("policy drop;"))
        for port in (8080, 8081, 8443):
            self.assertIn(f"input:tcp:{port}", ruleset)
        for port in (53, 1433, 4317):
            self.assertIn(f"output:tcp:{port}", ruleset)
        self.assertIn("output:udp:53", ruleset)
        for forbidden in ("3128", "2376", "accept all", "masquerade", "dnat", "snat"):
            self.assertNotIn(forbidden, ruleset.lower())

    def test_worker_ruleset_has_no_public_or_operator_ingress(self) -> None:
        ruleset = self.helper.render_nft_ruleset(self.parse().role("worker"))
        self.assertIn("input:tcp:8081", ruleset)
        self.assertNotIn("input:tcp:8080", ruleset)
        self.assertNotIn("input:tcp:8443", ruleset)
        for port in (53, 1433, 2376, 3128, 4317):
            self.assertIn(f"output:tcp:{port}", ruleset)

    def test_ruleset_digest_rejects_missing_or_extra_reviewed_markers(self) -> None:
        role = self.parse().role("api")
        output = self.helper.render_nft_ruleset(role)
        expected = hashlib.sha256(output.encode("utf-8")).hexdigest()
        runner = StubRunner(output)
        self.assertEqual(expected, self.helper._nft_ruleset_digest(runner, role))
        self.assertEqual(str(self.helper.IP_BINARY), runner.calls[0][0])
        self.assertIn(str(self.helper.NFT_BINARY), runner.calls[0])

        for mutated in (
            output.replace("policy drop;", "policy accept;", 1),
            output.replace("coding-agent:v1:input:tcp:8080", "removed", 1),
            output.replace("}\n", '  counter comment "coding-agent:v1:extra"\n}\n', 1),
        ):
            with self.subTest(digest=hashlib.sha256(mutated.encode()).hexdigest()):
                with self.assertRaises(self.helper.TopologyError):
                    self.helper._nft_ruleset_digest(StubRunner(mutated), role)

    def test_link_identity_requires_active_cross_namespace_veth(self) -> None:
        valid = [{"ifname": "ca-api-h", "ifindex": 10, "link_index": 11, "flags": ["BROADCAST", "UP"], "linkinfo": {"info_kind": "veth"}}]
        self.assertEqual(10, self.helper._single_link(valid, "ca-api-h", "host")["ifindex"])
        for mutation in ("down", "kind", "name", "peer"):
            candidate = copy.deepcopy(valid)
            if mutation == "down":
                candidate[0]["flags"] = ["BROADCAST"]
            elif mutation == "kind":
                candidate[0]["linkinfo"]["info_kind"] = "bridge"
            elif mutation == "name":
                candidate[0]["ifname"] = "eth0"
            else:
                candidate[0]["link_index"] = 0
            with self.subTest(mutation=mutation):
                with self.assertRaises(self.helper.TopologyError):
                    self.helper._single_link(candidate, "ca-api-h", "host")

    def test_runtime_state_requests_detailed_veth_inventory(self) -> None:
        helper = self.helper
        config = self.parse()
        links = {
            "ca-api-h": {"ifname": "ca-api-h", "ifindex": 10, "link_index": 11, "flags": ["BROADCAST", "UP"], "linkinfo": {"info_kind": "veth"}},
            "ca-api-n": {"ifname": "ca-api-n", "ifindex": 11, "link_index": 10, "flags": ["BROADCAST", "UP"], "linkinfo": {"info_kind": "veth"}},
            "ca-wkr-h": {"ifname": "ca-wkr-h", "ifindex": 12, "link_index": 13, "flags": ["BROADCAST", "UP"], "linkinfo": {"info_kind": "veth"}},
            "ca-wkr-n": {"ifname": "ca-wkr-n", "ifindex": 13, "link_index": 12, "flags": ["BROADCAST", "UP"], "linkinfo": {"info_kind": "veth"}},
        }

        class RuntimeRunner:
            def __init__(self) -> None:
                self.calls: list[tuple[str, ...]] = []

            def json(self, arguments, _label):
                command = tuple(arguments)
                self.calls.append(command)
                if "link" in command:
                    return [copy.deepcopy(links[command[-1]])]
                if "address" in command:
                    return []
                raise AssertionError(f"unexpected runtime inventory command: {command}")

        runner = RuntimeRunner()
        with (
            mock.patch.object(helper, "_require_forwarding_disabled", return_value={"ipv4": 0, "ipv6": 0}),
            mock.patch.object(helper, "_require_exact_interface_address"),
            mock.patch.object(helper, "_require_exact_namespace_route"),
            mock.patch.object(helper, "_nft_ruleset_digest", return_value="d" * 64),
        ):
            state = helper._runtime_state(runner, config, "1" * 64)

        self.assertEqual(2, len(state["roles"]))
        link_calls = [command for command in runner.calls if "link" in command]
        self.assertEqual(
            [
                helper._ip("-details", "-j", "link", "show", "dev", "ca-api-h"),
                helper._ip("-n", "agent-api", "-details", "-j", "link", "show", "dev", "ca-api-n"),
                helper._ip("-details", "-j", "link", "show", "dev", "ca-wkr-h"),
                helper._ip("-n", "agent-worker", "-details", "-j", "link", "show", "dev", "ca-wkr-n"),
            ],
            link_calls,
        )

    def test_interface_address_rejects_ipv6_or_extra_address(self) -> None:
        role = self.parse().role("api")
        valid = [{"ifname": "ca-api-h", "addr_info": [{"family": "inet", "local": "10.240.0.1", "prefixlen": 30}]}]
        self.helper._require_exact_interface_address(valid, role, True)
        invalid = copy.deepcopy(valid)
        invalid[0]["addr_info"].append({"family": "inet6", "local": "fe80::1", "prefixlen": 64})
        with self.assertRaisesRegex(self.helper.TopologyError, "exactly one"):
            self.helper._require_exact_interface_address(invalid, role, True)

    def test_apply_registers_partially_started_role_for_rollback(self) -> None:
        config = self.parse()
        rolled_back: list[str] = []

        def capture_rollback(_runner, roles):
            rolled_back.extend(role.definition.role_id for role in roles)
            return []

        with tempfile.TemporaryDirectory() as temporary_directory:
            state_directory = Path(temporary_directory) / "state"
            with (
                mock.patch.object(self.helper, "STATE_DIRECTORY", state_directory),
                mock.patch.object(self.helper, "STATE_PATH", state_directory / "state.json"),
                mock.patch.object(self.helper, "_preflight"),
                mock.patch.object(
                    self.helper,
                    "_apply_role",
                    side_effect=self.helper.TopologyError("frozen apply failure"),
                ),
                mock.patch.object(self.helper, "_rollback", side_effect=capture_rollback),
            ):
                with self.assertRaisesRegex(self.helper.TopologyError, "frozen apply failure"):
                    self.helper.apply_topology(object(), config, "1" * 64)

        self.assertEqual(["api"], rolled_back)

    def test_state_publication_race_never_replaces_competing_state(self) -> None:
        helper = self.helper
        state = {"schema": helper.STATE_SCHEMA, "configSha256": "1" * 64}
        competitor = b'{"owner":"competing-invocation"}\n'

        with tempfile.TemporaryDirectory() as temporary_directory:
            state_directory = Path(temporary_directory) / "state"
            state_path = state_directory / "state.json"
            state_directory.mkdir()

            def publish_race(_source: Path, destination: Path) -> None:
                destination.write_bytes(competitor)
                raise helper.TopologyError("topology state appeared during admission")

            with (
                mock.patch.object(helper, "STATE_DIRECTORY", state_directory),
                mock.patch.object(helper, "STATE_PATH", state_path),
                mock.patch.object(helper, "_require_state_directory"),
                mock.patch.object(helper.os, "fchmod", create=True),
                mock.patch.object(helper, "_rename_noreplace", side_effect=publish_race),
            ):
                with self.assertRaisesRegex(helper.TopologyError, "appeared during admission"):
                    helper._write_state(state)

            self.assertEqual(competitor, state_path.read_bytes())
            self.assertEqual(["state.json"], sorted(path.name for path in state_directory.iterdir()))

    def test_atomic_state_publication_unavailable_fails_closed(self) -> None:
        helper = self.helper
        with (
            mock.patch.object(helper.sys, "platform", "linux"),
            mock.patch.object(helper.ctypes, "CDLL", side_effect=OSError("frozen unavailable primitive")),
        ):
            with self.assertRaisesRegex(helper.TopologyError, "atomic no-replace state publication is unavailable"):
                helper._rename_noreplace(Path("/tmp/source"), Path("/tmp/destination"))

    def test_atomic_state_publication_maps_existing_destination_without_fallback(self) -> None:
        helper = self.helper
        renameat2 = mock.Mock(return_value=-1)
        library = mock.Mock()
        library.renameat2 = renameat2

        with (
            mock.patch.object(helper.sys, "platform", "linux"),
            mock.patch.object(helper.ctypes, "CDLL", return_value=library),
            mock.patch.object(helper.ctypes, "set_errno"),
            mock.patch.object(helper.ctypes, "get_errno", return_value=helper.errno.EEXIST),
        ):
            with self.assertRaisesRegex(helper.TopologyError, "appeared during admission"):
                helper._rename_noreplace(Path("/tmp/source"), Path("/tmp/destination"))

        renameat2.assert_called_once()
        self.assertEqual(1, renameat2.call_args.args[4])
    def test_post_publication_fsync_failure_removes_only_committed_state(self) -> None:
        helper = self.helper
        state = {"schema": helper.STATE_SCHEMA, "configSha256": "2" * 64}

        with tempfile.TemporaryDirectory() as temporary_directory:
            state_directory = Path(temporary_directory) / "state"
            state_path = state_directory / "state.json"
            state_directory.mkdir()

            def publish(source: Path, destination: Path) -> None:
                source.rename(destination)

            with (
                mock.patch.object(helper, "STATE_DIRECTORY", state_directory),
                mock.patch.object(helper, "STATE_PATH", state_path),
                mock.patch.object(helper, "_require_state_directory"),
                mock.patch.object(helper.os, "fchmod", create=True),
                mock.patch.object(helper, "_rename_noreplace", side_effect=publish),
                mock.patch.object(
                    helper,
                    "_fsync_state_directory",
                    side_effect=(OSError("frozen directory fsync failure"), None),
                ) as directory_fsync,
            ):
                with self.assertRaisesRegex(OSError, "frozen directory fsync failure"):
                    helper._write_state(state)

            self.assertFalse(state_path.exists())
            self.assertEqual([], list(state_directory.iterdir()))
            self.assertEqual(2, directory_fsync.call_count)

    def test_state_publication_fsyncs_file_and_parent_directory(self) -> None:
        helper = self.helper
        state = {"schema": helper.STATE_SCHEMA, "configSha256": "3" * 64}

        with tempfile.TemporaryDirectory() as temporary_directory:
            state_directory = Path(temporary_directory) / "state"
            state_path = state_directory / "state.json"
            state_directory.mkdir()

            def publish(source: Path, destination: Path) -> None:
                source.rename(destination)

            with (
                mock.patch.object(helper, "STATE_DIRECTORY", state_directory),
                mock.patch.object(helper, "STATE_PATH", state_path),
                mock.patch.object(helper, "_require_state_directory"),
                mock.patch.object(helper.os, "fchmod", create=True),
                mock.patch.object(helper, "_rename_noreplace", side_effect=publish),
                mock.patch.object(helper, "_fsync_state_directory") as directory_fsync,
                mock.patch.object(helper.os, "fsync", wraps=helper.os.fsync) as file_fsync,
            ):
                helper._write_state(state)

            self.assertEqual(self.encode(state), state_path.read_bytes())
            self.assertEqual(1, file_fsync.call_count)
            directory_fsync.assert_called_once_with()

    def test_committed_state_cleanup_refuses_unknown_inode(self) -> None:
        helper = self.helper
        competitor = b'{"owner":"unknown"}\n'

        with tempfile.TemporaryDirectory() as temporary_directory:
            state_directory = Path(temporary_directory) / "state"
            state_directory.mkdir()
            state_path = state_directory / "state.json"
            state_path.write_bytes(competitor)
            metadata = state_path.stat()
            unknown_identity = (metadata.st_dev, metadata.st_ino + 1)

            with (
                mock.patch.object(helper, "STATE_DIRECTORY", state_directory),
                mock.patch.object(helper, "STATE_PATH", state_path),
            ):
                with self.assertRaisesRegex(helper.TopologyError, "identity changed"):
                    helper._unlink_published_state(unknown_identity)

            self.assertEqual(competitor, state_path.read_bytes())
    def test_rollback_proves_veth_namespace_and_nft_state_are_clean(self) -> None:
        helper = self.helper
        role = self.parse().role("api")

        class RollbackRunner:
            def __init__(self, *, host_names, namespace_names, table_names):
                self.host_names = host_names
                self.namespace_names = namespace_names
                self.table_names = table_names
                self.calls = []

            def run(self, arguments, **kwargs):
                self.calls.append((tuple(arguments), kwargs))
                return ""

            def json(self, arguments, _label):
                arguments = tuple(arguments)
                self.calls.append((arguments, {}))
                if arguments == helper._ip("-j", "link", "show"):
                    return [{"ifname": name} for name in self.host_names]
                if arguments == helper._ip("-n", "agent-api", "-j", "link", "show"):
                    return [{"ifname": name} for name in self.namespace_names]
                if arguments == helper._namespace_nft("agent-api", "--json", "list", "tables"):
                    entries = [{"metainfo": {"json_schema_version": 1}}]
                    entries.extend(
                        {"table": {"family": family, "name": name}}
                        for family, name in self.table_names
                    )
                    return {"nftables": entries}
                raise AssertionError(f"unexpected inventory command: {arguments}")

        clean = RollbackRunner(
            host_names=("lo", "eth0"),
            namespace_names=("lo",),
            table_names=(),
        )
        self.assertEqual([], helper._rollback(clean, [role]))
        delete_calls = [call for call in clean.calls if call[1].get("accepted_exit_codes") == (0, 1)]
        self.assertEqual(2, len(delete_calls))

        dirty = RollbackRunner(
            host_names=("lo", "eth0", "ca-api-h"),
            namespace_names=("lo", "ca-api-n"),
            table_names=(("inet", helper.TABLE_NAME),),
        )
        failures = helper._rollback(dirty, [role])
        self.assertEqual(1, len(failures))
        self.assertIn("api:host-veth-remains=ca-api-h", failures[0])
        self.assertIn("namespace-not-loopback-only=ca-api-n,lo", failures[0])
        self.assertIn("nft-table-remains=inet/coding_agent", failures[0])

    def test_verify_absent_proves_state_links_and_namespace_policy_are_gone(self) -> None:
        helper = self.helper
        config = self.parse()

        class AbsentRunner:
            def __init__(self, *, host_names=("lo", "eth0"), table_names=()):
                self.host_names = host_names
                self.table_names = table_names

            def run(self, arguments, **_kwargs):
                if tuple(arguments) == helper._ip("netns", "list"):
                    return "agent-api (id: 1)\nagent-worker (id: 2)\n"
                raise AssertionError(f"unexpected command: {arguments}")

            def json(self, arguments, _label):
                arguments = tuple(arguments)
                if arguments == helper._ip("-j", "link", "show"):
                    return [{"ifname": name} for name in self.host_names]
                for namespace in ("agent-api", "agent-worker"):
                    if arguments == helper._ip("-n", namespace, "-j", "link", "show"):
                        return [{"ifname": "lo"}]
                    if arguments == helper._namespace_nft(namespace, "--json", "list", "tables"):
                        entries = [{"metainfo": {"json_schema_version": 1}}]
                        entries.extend(
                            {"table": {"family": family, "name": name}}
                            for family, name in self.table_names
                        )
                        return {"nftables": entries}
                raise AssertionError(f"unexpected inventory command: {arguments}")

        with tempfile.TemporaryDirectory() as temporary_directory, mock.patch.object(
            helper, "STATE_DIRECTORY", Path(temporary_directory) / "absent-state"
        ), mock.patch.object(helper, "_require_forwarding_disabled", return_value={"ipv4": 0, "ipv6": 0}):
            state = helper.verify_absent_topology(AbsentRunner(), config, "1" * 64)
            self.assertEqual([], state["roles"])
            self.assertEqual("1" * 64, state["configSha256"])

            with self.assertRaisesRegex(helper.TopologyError, "interface remains"):
                helper.verify_absent_topology(
                    AbsentRunner(host_names=("lo", "ca-api-h")), config, "1" * 64
                )
            with self.assertRaisesRegex(helper.TopologyError, "nftables table remains"):
                helper.verify_absent_topology(
                    AbsentRunner(table_names=(("inet", helper.TABLE_NAME),)), config, "1" * 64
                )

    def test_remove_uses_verified_cleanup_before_deleting_state(self) -> None:
        helper = self.helper
        config = self.parse()
        state = {"schema": helper.STATE_SCHEMA, "configSha256": "1" * 64, "roles": []}
        state_path = mock.Mock()
        state_directory = mock.Mock()
        with (
            mock.patch.object(helper, "verify_topology", return_value=state),
            mock.patch.object(helper, "_rollback", return_value=[] ) as rollback,
            mock.patch.object(helper, "_require_state_directory"),
            mock.patch.object(helper, "STATE_PATH", state_path),
            mock.patch.object(helper, "STATE_DIRECTORY", state_directory),
            mock.patch.object(helper.os, "rmdir") as rmdir,
            mock.patch.object(helper, "verify_absent_topology", return_value={}) as verify_absent,
        ):
            self.assertIs(state, helper.remove_topology(object(), config, "1" * 64))
        rollback.assert_called_once_with(mock.ANY, list(config.roles))
        state_path.unlink.assert_called_once_with()
        rmdir.assert_called_once_with(state_directory)
        verify_absent.assert_called_once_with(mock.ANY, config, "1" * 64)

        with (
            mock.patch.object(helper, "verify_topology", return_value=state),
            mock.patch.object(helper, "_rollback", return_value=["api:dirty"]),
            mock.patch.object(helper, "STATE_PATH", state_path),
        ):
            with self.assertRaisesRegex(helper.TopologyError, "exact topology removal was incomplete"):
                helper.remove_topology(object(), config, "1" * 64)

    def test_command_runner_rejects_shell_or_unreviewed_binary_before_execution(self) -> None:
        runner = self.helper.CommandRunner()
        with self.assertRaisesRegex(self.helper.TopologyError, "tool inventory"):
            runner.run(("/bin/sh", "-c", "true"))

    def test_receipt_does_not_claim_relay_egress_or_production_acceptance(self) -> None:
        state = {
            "configSha256": "1" * 64,
            "policySha256": self.helper.EXPECTED_POLICY_SHA256,
            "roles": [{"id": "api"}, {"id": "worker"}],
        }
        receipt = self.helper._receipt("apply", state)
        self.assertTrue(receipt["networkPolicyConfigured"])
        self.assertFalse(receipt["relayConfigured"])
        self.assertFalse(receipt["egressConfigured"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])
        self.assertFalse(self.helper._receipt("remove", state)["networkPolicyConfigured"])
        absent_state = dict(state, roles=[])
        self.assertFalse(self.helper._receipt("verify-absent", absent_state)["networkPolicyConfigured"])


if __name__ == "__main__":
    unittest.main()
