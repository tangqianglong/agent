from __future__ import annotations

import contextlib
import copy
import io
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from tools.ci import validate_local_sql_host_relay_policy as contract

ROOT = Path(__file__).resolve().parents[3]
POLICY = ROOT / contract.POLICY_RELATIVE


def json_bytes(value: object) -> bytes:
    return (json.dumps(value, separators=(",", ":")) + "\n").encode("utf-8")


class LocalSqlHostRelayPolicyTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.raw = POLICY.read_bytes()
        cls.value = json.loads(cls.raw)

    def test_repository_policy_and_cli_receipt_pass_without_mutation(self) -> None:
        receipt = contract.validate_repository(ROOT)
        self.assertEqual("passed", receipt["status"])
        self.assertEqual("127.0.0.1:1433", receipt["sqlEndpoint"])
        self.assertEqual("default-switch-exact-ipv4:1433", receipt["hostRelay"])
        self.assertEqual("exact-guest-ipv4/32", receipt["firewallRemoteScope"])
        self.assertEqual("none", receipt["mutation"])
        self.assertEqual("unverified", receipt["sqlConnectivity"])
        self.assertEqual("application-contract-pending", receipt["sqlTlsIdentity"])
        self.assertEqual("pending", receipt["liveProductionAcceptance"])

        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.assertEqual(0, contract.main([str(ROOT)]))
        self.assertEqual(receipt, json.loads(output.getvalue()))

    def test_sql_endpoint_is_loopback_only_and_restart_stays_separately_controlled(self) -> None:
        endpoint = self.value["sqlEndpoint"]
        self.assertEqual("127.0.0.1", endpoint["address"])
        self.assertEqual(1433, endpoint["port"])
        self.assertFalse(endpoint["listenOnAllIPs"])
        self.assertTrue(endpoint["onlyLoopbackIpEntryEnabled"])
        self.assertTrue(endpoint["dynamicPortsForbidden"])
        self.assertTrue(endpoint["directRegistryWriteForbidden"])
        self.assertEqual("separate-explicit-approval", endpoint["restartBoundary"])

    def test_host_relay_and_firewall_are_exact_not_wildcard_or_subnet_wide(self) -> None:
        relay = self.value["hostRelay"]
        firewall = self.value["firewall"]
        self.assertEqual("netsh-interface-portproxy-v4tov4", relay["provider"])
        self.assertEqual("127.0.0.1", relay["connectAddress"])
        self.assertEqual(1433, relay["listenPort"])
        self.assertTrue(relay["wildcardForbidden"])
        self.assertEqual("vEthernet (Default Switch)", firewall["interfaceAlias"])
        self.assertEqual("same-as-host-relay-listen-address", firewall["localAddressSource"])
        self.assertEqual("exact-guest-ipv4-runtime-input", firewall["remoteAddressSource"])
        self.assertEqual(32, firewall["remotePrefixLength"])
        self.assertFalse(firewall["looseSourceMapping"])
        self.assertFalse(firewall["localOnlyMapping"])

    def test_partial_or_drifted_state_never_auto_repairs(self) -> None:
        reconciliation = self.value["reconciliation"]
        self.assertEqual("failed-stopped-no-automatic-repair", reconciliation["partialState"])
        self.assertEqual("failed-stopped-no-automatic-repair", reconciliation["driftedState"])
        self.assertFalse(reconciliation["fallbackAllowed"])
        self.assertEqual("create-exact-firewall-rule", self.value["applySequence"][1])
        self.assertEqual("add-exact-v4tov4-portproxy-rule", self.value["applySequence"][2])
        self.assertEqual(
            "disable-or-remove-exact-firewall-rule-first", self.value["rollbackSequence"][0]
        )
        self.assertEqual("delete-exact-v4tov4-portproxy-rule", self.value["rollbackSequence"][1])

    def test_transport_stays_passthrough_and_application_owns_tls_identity(self) -> None:
        transport = self.value["transportSecurity"]
        self.assertTrue(transport["tcpPassthroughOnly"])
        self.assertTrue(transport["relayDoesNotTerminateTls"])
        self.assertTrue(transport["applicationMustRequireEncryptedSqlTransport"])
        self.assertTrue(transport["applicationMustValidateSqlServerIdentity"])
        self.assertTrue(transport["trustServerCertificateForbidden"])
        self.assertTrue(transport["relayDoesNotProveSqlConnectivityOrIdentity"])

    def test_critical_policy_drift_is_rejected(self) -> None:
        mutations = (
            (("sqlEndpoint", "address"), "0.0.0.0"),
            (("sqlEndpoint", "listenOnAllIPs"), True),
            (("sqlEndpoint", "directRegistryWriteForbidden"), False),
            (("hostRelay", "connectAddress"), "192.168.0.21"),
            (("hostRelay", "wildcardForbidden"), False),
            (("firewall", "interfaceAlias"), "*"),
            (("firewall", "remotePrefixLength"), 20),
            (("reconciliation", "fallbackAllowed"), True),
            (("transportSecurity", "trustServerCertificateForbidden"), False),
            (("runtimeAcceptance", "status"), "passed"),
        )
        for path, replacement in mutations:
            with self.subTest(path=path):
                value = copy.deepcopy(self.value)
                value[path[0]][path[1]] = replacement
                with self.assertRaisesRegex(contract.ContractError, "reviewed fail-closed contract"):
                    contract.validate_policy_document(json_bytes(value))

    def test_sequence_drift_and_extra_fields_are_rejected(self) -> None:
        value = copy.deepcopy(self.value)
        value["applySequence"][1:3] = reversed(value["applySequence"][1:3])
        with self.assertRaisesRegex(contract.ContractError, "reviewed fail-closed contract"):
            contract.validate_policy_document(json_bytes(value))

        value = copy.deepcopy(self.value)
        value["scope"]["unreviewed"] = True
        with self.assertRaisesRegex(contract.ContractError, "reviewed fail-closed contract"):
            contract.validate_policy_document(json_bytes(value))

    def test_duplicate_json_keys_are_rejected(self) -> None:
        raw = self.raw.replace(
            b'"schema": "coding-agent-local-sql-host-relay-policy/v1",',
            b'"schema": "coding-agent-local-sql-host-relay-policy/v1",\n  "schema": "duplicate",',
            1,
        )
        with self.assertRaisesRegex(contract.ContractError, "duplicate JSON key"):
            contract.validate_policy_document(raw)

    def test_repository_reader_rejects_bom_crlf_and_symlink(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            policy = root / contract.POLICY_RELATIVE
            policy.parent.mkdir(parents=True)
            for raw in (b"\xef\xbb\xbf" + self.raw, self.raw.replace(b"\n", b"\r\n")):
                with self.subTest(prefix=raw[:3]):
                    policy.write_bytes(raw)
                    with self.assertRaisesRegex(contract.ContractError, "bounded UTF-8/LF/no-BOM"):
                        contract.validate_repository(root)
            policy.write_bytes(self.raw)
            with mock.patch.object(Path, "is_symlink", return_value=True):
                with self.assertRaisesRegex(contract.ContractError, "single-link regular file"):
                    contract.validate_repository(root)


if __name__ == "__main__":
    unittest.main()
