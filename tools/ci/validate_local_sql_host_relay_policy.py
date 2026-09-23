#!/usr/bin/env python3
"""Validate the Windows loopback SQL host-relay source contract only."""
from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path
from typing import Any, Sequence

POLICY_RELATIVE = Path("deploy/local-sql-host-relay-policy.json")
MAX_SOURCE_BYTES = 32768
VALIDATOR_COMMAND = "python -B tools/ci/validate_local_sql_host_relay_policy.py"
TEST_COMMAND = "python -B -m unittest tools.ci.tests.test_local_sql_host_relay_policy -v"


class ContractError(ValueError):
    pass


def _reject_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    value: dict[str, Any] = {}
    for key, item in pairs:
        if key in value:
            raise ContractError(f"duplicate JSON key: {key}")
        value[key] = item
    return value


def _load_policy(raw: bytes) -> dict[str, Any]:
    try:
        value = json.loads(raw.decode("utf-8"), object_pairs_hook=_reject_duplicate_keys)
    except (UnicodeError, json.JSONDecodeError) as error:
        raise ContractError("local SQL host-relay policy is not strict UTF-8 JSON") from error
    if not isinstance(value, dict):
        raise ContractError("local SQL host-relay policy root differs")
    return value


def _read_source(path: Path) -> bytes:
    try:
        metadata = path.lstat()
        raw = path.read_bytes()
    except OSError as error:
        raise ContractError("cannot read local SQL host-relay policy") from error
    if path.is_symlink() or not path.is_file() or metadata.st_nlink != 1:
        raise ContractError("local SQL host-relay policy must be a single-link regular file")
    if (
        not raw
        or len(raw) > MAX_SOURCE_BYTES
        or raw.startswith(b"\xef\xbb\xbf")
        or not raw.endswith(b"\n")
        or b"\r" in raw
        or any(byte < 32 and byte not in (9, 10) for byte in raw)
        or b"\x7f" in raw
    ):
        raise ContractError("local SQL host-relay policy must be bounded UTF-8/LF/no-BOM text")
    return raw


EXPECTED_POLICY: dict[str, Any] = {
    "schema": "coding-agent-local-sql-host-relay-policy/v1",
    "policyId": "windows-default-switch-loopback-sql-relay",
    "reviewedAsOf": "2026-09-23",
    "scope": {
        "deployment": "single-ubuntu-hyperv-guest",
        "sourceContractOnly": True,
        "sharedSqlMutationPerformed": False,
        "firewallMutationPerformed": False,
        "serviceMutationPerformed": False,
        "liveProductionAcceptance": "pending",
    },
    "sqlEndpoint": {
        "instanceName": "MSSQLSERVER",
        "instanceId": "MSSQL16.MSSQLSERVER",
        "protocol": "tcp",
        "address": "127.0.0.1",
        "port": 1433,
        "listenOnAllIPs": False,
        "dynamicPortsForbidden": True,
        "onlyLoopbackIpEntryEnabled": True,
        "configurationProvider": "sql-server-configuration-manager-or-wmi",
        "directRegistryWriteForbidden": True,
        "restartBoundary": "separate-explicit-approval",
        "serverCertificateIdentity": "application-contract-pending",
    },
    "hostRelay": {
        "provider": "netsh-interface-portproxy-v4tov4",
        "listenAddressSource": "default-switch-preferred-ipv4-exact-runtime-input",
        "listenPort": 1433,
        "connectAddress": "127.0.0.1",
        "connectPort": 1433,
        "protocol": "tcp",
        "wildcardForbidden": True,
        "unrelatedRulesPreserved": True,
        "ipHelperService": {
            "name": "iphlpsvc", "requiredState": "Running", "requiredStartMode": "Auto"
        },
    },
    "firewall": {
        "provider": "NetSecurity",
        "ruleName": "CodingAgent.LocalSqlRelay.DefaultSwitch.1433",
        "displayName": "Coding Agent local SQL relay (Default Switch TCP 1433)",
        "group": "Coding Agent Local Runtime",
        "direction": "Inbound",
        "action": "Allow",
        "enabled": True,
        "profile": "Any",
        "interfaceAlias": "vEthernet (Default Switch)",
        "protocol": "TCP",
        "localAddressSource": "same-as-host-relay-listen-address",
        "localPort": 1433,
        "remoteAddressSource": "exact-guest-ipv4-runtime-input",
        "remotePrefixLength": 32,
        "remotePort": "Any",
        "program": "Any",
        "service": "Any",
        "edgeTraversal": "Block",
        "looseSourceMapping": False,
        "localOnlyMapping": False,
    },
    "admission": {
        "hostAndGuestAddressesMustBeCanonicalRfc1918Ipv4": True,
        "guestMustBelongToObservedDefaultSwitchPrefix": True,
        "guestMustDifferFromHostNetworkAndBroadcast": True,
        "sqlLoopbackListenerMustBeOwnedByExactInstanceServicePid": True,
        "nonLoopbackSql1433ListenersForbidden": True,
        "wildcardSql1433ListenersForbidden": True,
        "hostRelayListenerMayExistOnlyWithExactPortproxyRule": True,
        "conflictingPortproxyRuleForbidden": True,
        "duplicateFirewallRuleForbidden": True,
        "firewallDriftForbidden": True,
        "unclassifiedObservationStopsWithoutFallback": True,
    },
    "reconciliation": {
        "absentState": "reviewable-create-plan",
        "exactState": "already-converged-no-mutation",
        "partialState": "failed-stopped-no-automatic-repair",
        "driftedState": "failed-stopped-no-automatic-repair",
        "fallbackAllowed": False,
    },
    "applySequence": [
        "revalidate-read-only-admission",
        "create-exact-firewall-rule",
        "add-exact-v4tov4-portproxy-rule",
        "verify-exact-firewall-and-portproxy-state",
        "verify-loopback-and-host-relay-listeners",
        "verify-guest-source-deny-and-allow-boundary",
    ],
    "rollbackSequence": [
        "disable-or-remove-exact-firewall-rule-first",
        "delete-exact-v4tov4-portproxy-rule",
        "verify-relay-listener-absent",
        "preserve-unrelated-firewall-and-portproxy-rules",
        "do-not-change-sql-listener-without-separate-approval",
    ],
    "transportSecurity": {
        "tcpPassthroughOnly": True,
        "relayDoesNotTerminateTls": True,
        "applicationMustRequireEncryptedSqlTransport": True,
        "applicationMustValidateSqlServerIdentity": True,
        "trustServerCertificateForbidden": True,
        "relayDoesNotProveSqlConnectivityOrIdentity": True,
    },
    "runtimeAcceptance": {
        "status": "pending",
        "requiredChecks": [
            "shared-sql-change-approved-applied-and-independently-verified",
            "sql-listens-only-on-127.0.0.1-1433",
            "portproxy-listens-only-on-observed-default-switch-address-1433",
            "firewall-allows-only-the-exact-observed-guest-ipv4-32",
            "non-guest-source-is-denied",
            "api-and-worker-use-distinct-application-sql-identities",
            "application-validates-encrypted-sql-server-identity",
            "host-and-guest-restart-reconciliation-preserves-exact-state",
            "rollback-removes-only-owned-relay-and-firewall-state",
        ],
    },
    "interpretationConstraints": [
        "This source policy does not change SQL Server, firewall, portproxy or service state.",
        "The shared SQL restart remains a separately controlled high-risk boundary.",
        "A source pass is not SQL connectivity, SQL TLS identity or production acceptance evidence.",
        "No wildcard listener, subnet-wide firewall allow rule or automatic partial-state repair is admitted.",
        "repository/local contract passed; live production acceptance pending",
    ],
}


def validate_policy_document(raw: bytes) -> dict[str, Any]:
    value = _load_policy(raw)
    if value != EXPECTED_POLICY:
        raise ContractError("local SQL host-relay policy differs from the reviewed fail-closed contract")
    return value


def validate_repository(root: Path) -> dict[str, Any]:
    policy_path = root / POLICY_RELATIVE
    raw = _read_source(policy_path)
    policy = validate_policy_document(raw)
    return {
        "schema": "coding-agent-local-sql-host-relay-contract-validation/v1",
        "status": "passed",
        "policySha256": hashlib.sha256(raw).hexdigest(),
        "sqlEndpoint": "127.0.0.1:1433",
        "hostRelay": "default-switch-exact-ipv4:1433",
        "firewallRemoteScope": "exact-guest-ipv4/32",
        "mutation": "none",
        "sqlConnectivity": "unverified",
        "sqlTlsIdentity": policy["sqlEndpoint"]["serverCertificateIdentity"],
        "liveProductionAcceptance": policy["scope"]["liveProductionAcceptance"],
    }


def main(argv: Sequence[str] | None = None) -> int:
    args = list(sys.argv[1:] if argv is None else argv)
    if len(args) > 1:
        print("usage: validate_local_sql_host_relay_policy.py [repository-root]", file=sys.stderr)
        return 2
    root = Path(args[0]).resolve() if args else Path(__file__).resolve().parents[2]
    try:
        receipt = validate_repository(root)
    except (ContractError, OSError) as error:
        print(str(error), file=sys.stderr)
        return 1
    print(json.dumps(receipt, sort_keys=True, separators=(",", ":")))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
