#!/usr/bin/env python3
"""Validate the fail-closed local network topology source policy.

This gate reads repository files only. It never creates links, routes, relays,
firewall rules, namespaces, services or live-acceptance evidence.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import stat
import sys
from pathlib import Path
from typing import Any

MAX_SOURCE_BYTES = 131072
POLICY_PATH = Path("deploy/local-network-topology-policy.json")
README_PATH = Path("deploy/local-systemd/README.md")
MANAGER_PATH = Path("tools/ci/manage_local_network_namespaces.sh")
RUNTIME_MANAGER_PATH = Path("tools/ci/manage_local_network_topology.py")
API_UNIT_PATH = Path("deploy/local-systemd/coding-agent-api.service")
WORKER_UNIT_PATH = Path("deploy/local-systemd/coding-agent-worker.service")
HEALTH_CHECK_PATH = Path("src/CodingAgent.Api/Health/AgentConfigurationHealthCheck.cs")
OPENAI_TRANSPORT_PATH = Path("src/CodingAgent.Infrastructure/Agents/OpenAITransportPolicy.cs")
PRODUCTION_CONFIG_PATH = Path("src/CodingAgent.Api/appsettings.Production.json")
VALIDATOR_COMMAND = "python -B tools/ci/validate_local_network_topology_policy.py"
TEST_COMMAND = "python -B -m unittest tools.ci.tests.test_local_network_topology_policy -v"
RUNTIME_TEST_COMMAND = "python -B -m unittest tools.ci.tests.test_manage_local_network_topology -v"
EXPECTED_RUNTIME_MANAGER_SHA256 = "d10f35d155dfe14c4cc056774cc64572962959f4086afb6c2ab3b707229b0d37"


class ContractError(ValueError):
    pass


def _duplicate_rejecting_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise ContractError(f"duplicate JSON property: {key}")
        result[key] = value
    return result


def _read_bounded_text(root: Path, relative: Path, label: str) -> str:
    path = root / relative
    metadata = os.lstat(path)
    reparse = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    if (
        not stat.S_ISREG(metadata.st_mode)
        or stat.S_ISLNK(metadata.st_mode)
        or bool(reparse and getattr(metadata, "st_file_attributes", 0) & reparse)
        or metadata.st_size <= 0
        or metadata.st_size > MAX_SOURCE_BYTES
    ):
        raise ContractError(f"{label} must be a bounded regular non-reparse file")
    raw = path.read_bytes()
    if raw.startswith(b"\xef\xbb\xbf") or not raw.endswith(b"\n") or b"\r" in raw or b"\x00" in raw:
        raise ContractError(f"{label} must be UTF-8/LF/no-BOM text")
    try:
        return raw.decode("utf-8", errors="strict")
    except UnicodeError as error:
        raise ContractError(f"{label} must be valid UTF-8") from error


def _load_json(text: str, label: str) -> dict[str, Any]:
    try:
        value = json.loads(text, object_pairs_hook=_duplicate_rejecting_object)
    except json.JSONDecodeError as error:
        raise ContractError(f"{label} must be strict JSON") from error
    if not isinstance(value, dict):
        raise ContractError(f"{label} must be a JSON object")
    return value


def _require_equal(actual: object, expected: object, label: str) -> None:
    if type(actual) is not type(expected) or actual != expected:
        raise ContractError(f"{label} differs from the reviewed contract")


def _require_once(text: str, fragment: str, label: str) -> None:
    if text.count(fragment) != 1:
        raise ContractError(f"{label} must contain the reviewed fragment exactly once")


def _expected_policy() -> dict[str, Any]:
    return {
        "schema": "coding-agent-local-network-topology-policy/v1",
        "policyId": "hyperv-guest-local-systemd-first-deployment",
        "reviewedAsOf": "2026-09-23",
        "scope": {
            "deployment": "single-ubuntu-hyperv-guest",
            "roles": ["api", "worker"],
            "sourceContractOnly": True,
            "liveProductionAcceptance": "pending",
        },
        "failClosedDefaults": {
            "defaultRoute": False,
            "ipForwarding": False,
            "nat": False,
            "hostNetworkFallback": False,
            "ambientProxyFallback": False,
            "unrestrictedDns": False,
            "interRoleRouting": False,
            "hostVethFirewallDefault": "drop",
        },
        "addressAdmission": {
            "source": "operator-supplied-root-owned-hash-bound-input",
            "literalAddressesCommitted": False,
            "collisionPreflightRequired": True,
            "mustBeDisjointFrom": [
                "host-routes",
                "hyperv-switch-routes",
                "vpn-routes",
                "docker-routes",
                "agent-other-role-link",
            ],
        },
        "roles": [
            {
                "id": "api",
                "namespacePath": "/run/netns/agent-api",
                "ingress": [
                    {"id": "public", "protocol": "tcp", "port": 8080, "source": "host-local-ingress-relay", "tls": "application-contract"},
                    {"id": "management", "protocol": "tcp", "port": 8081, "source": "host-local-health-prober", "tls": "application-contract"},
                    {"id": "operator", "protocol": "tcp", "port": 8443, "source": "host-local-tls-passthrough", "tls": "application-mtls"},
                ],
                "egress": [
                    {"id": "dns-udp", "protocol": "udp", "port": 53, "destination": "api-dns-relay"},
                    {"id": "dns-tcp", "protocol": "tcp", "port": 53, "destination": "api-dns-relay"},
                    {"id": "sql", "protocol": "tcp", "port": 1433, "destination": "api-sql-relay"},
                    {"id": "otlp", "protocol": "tcp", "port": 4317, "destination": "api-otlp-relay"},
                ],
            },
            {
                "id": "worker",
                "namespacePath": "/run/netns/agent-worker",
                "ingress": [
                    {"id": "management", "protocol": "tcp", "port": 8081, "source": "host-local-health-prober", "tls": "application-contract"},
                ],
                "egress": [
                    {"id": "dns-udp", "protocol": "udp", "port": 53, "destination": "worker-dns-relay"},
                    {"id": "dns-tcp", "protocol": "tcp", "port": 53, "destination": "worker-dns-relay"},
                    {"id": "sql", "protocol": "tcp", "port": 1433, "destination": "worker-sql-relay"},
                    {"id": "otlp", "protocol": "tcp", "port": 4317, "destination": "worker-otlp-relay"},
                    {"id": "model-connect-proxy", "protocol": "tcp", "port": 3128, "destination": "worker-model-connect-proxy"},
                    {"id": "sandbox-daemon", "protocol": "tcp", "port": 2376, "destination": "worker-sandboxd-mtls"},
                ],
            },
        ],
        "relayRequirements": {
            "bindAddress": "dedicated-role-host-veth-peer-only",
            "wildcardListenersForbidden": True,
            "roleDedicatedIdentityRequired": True,
            "exactPortFirewallAllowlistRequired": True,
            "dnsHostnameAllowlistSource": "effective-role-config-without-secret-values",
            "modelProxyMode": "explicit-connect-authority-allowlist",
            "modelDirectSocketFallback": False,
            "operatorTlsTermination": "application-only",
            "sqlTlsAndIdentityValidation": "application-contract",
            "otlpMutualTls": "application-contract",
            "sandboxDaemonMutualTlsAndPins": "application-contract",
        },
        "runtimeAcceptance": {
            "status": "pending",
            "requiredChecks": [
                "role-links-use-admitted-disjoint-addresses",
                "role-route-tables-have-no-default-route",
                "host-forwarding-and-nat-remain-disabled",
                "host-veth-firewall-allows-only-reviewed-role-ports",
                "unreviewed-host-ports-and-inter-role-traffic-are-denied",
                "dns-allows-only-admitted-effective-hostnames",
                "api-and-worker-sql-identities-connect-over-validated-tls",
                "both-roles-export-otlp-over-distinct-mtls-identities",
                "worker-model-call-uses-explicit-connect-proxy-and-direct-egress-is-denied",
                "worker-sandbox-daemon-uses-mtls-and-pinned-daemon-identity",
                "api-public-management-and-operator-ingress-use-only-reviewed-host-local-relays",
                "worker-public-and-operator-ingress-remain-denied",
                "restart-and-network-policy-recovery-preserve-the-same-deny-by-default-state",
            ],
        },
        "interpretationConstraints": [
            "This policy does not install links, routes, relays, firewall rules or services.",
            "A passing source validator is not DNS, SQL, model, OTLP, sandbox, readiness or recovery evidence.",
            "The existing loopback-only namespace lifecycle remains the runtime fail-closed baseline until a separately reviewed implementation satisfies this policy.",
            "repository/local contract passed; live production acceptance pending",
        ],
    }


def validate(root: Path) -> None:
    policy_text = _read_bounded_text(root, POLICY_PATH, "local network topology policy")
    policy = _load_json(policy_text, "local network topology policy")
    _require_equal(policy, _expected_policy(), "local network topology policy")

    runtime_manager = _read_bounded_text(root, RUNTIME_MANAGER_PATH, "network topology runtime helper")
    runtime_manager_sha256 = hashlib.sha256(runtime_manager.encode("utf-8")).hexdigest()
    _require_equal(
        runtime_manager_sha256,
        EXPECTED_RUNTIME_MANAGER_SHA256,
        "network topology runtime helper digest",
    )
    policy_sha256 = hashlib.sha256(policy_text.encode("utf-8")).hexdigest()
    _require_once(
        runtime_manager,
        f'EXPECTED_POLICY_SHA256 = "{policy_sha256}"',
        "network topology runtime policy binding",
    )
    for fragment in (
        'STATE_DIRECTORY = Path("/run/coding-agent-network-topology")',
        'RFC1918_NETWORKS = tuple(',
        '            applied.append(role)\n            _apply_role(runner, role)',
        "def verify_absent_topology(",
        "failures = _rollback(runner, list(config.roles))",
        "STATE_PATH.unlink()\n    os.rmdir(STATE_DIRECTORY)\n    verify_absent_topology(runner, config, config_sha256)",
        '"networkPolicyConfigured": action in ("apply", "verify")',
        '"liveProductionAcceptance": "pending"',
    ):
        _require_once(runtime_manager, fragment, "network topology runtime fail-closed implementation")
    for forbidden in ("shell=True", "os.system(", "subprocess.Popen("):
        if forbidden in runtime_manager:
            raise ContractError("network topology runtime helper contains an unreviewed command path")

    manager = _read_bounded_text(root, MANAGER_PATH, "network namespace manager")
    started_receipt = (
        '  printf \'{"schema":"coding-agent-local-network-namespace-lifecycle/v1",'
        '"status":"started-isolated-filtered","apiNamespace":"agent-api",'
        '"workerNamespace":"agent-worker","roleLinks":2,"defaultRoutes":0,'
        '"networkPolicyConfigured":true,"relayConfigured":false,'
        '"egressConfigured":false,"rollbackOnFailure":true,'
        '"liveProductionAcceptance":"pending"}\\n\''
    )
    stopped_receipt = (
        '  printf \'{"schema":"coding-agent-local-network-namespace-lifecycle/v1",'
        '"status":"stopped","apiNamespace":"agent-api","workerNamespace":"agent-worker",'
        '"roleLinks":0,"networkPolicyConfigured":false,"relayConfigured":false,'
        '"egressConfigured":false,"liveProductionAcceptance":"pending"}\\n\''
    )
    for fragment in (
        'readonly TOPOLOGY_MANAGER="/usr/local/libexec/coding-agent/network-topology"',
        f'readonly EXPECTED_TOPOLOGY_MANAGER_SHA256="{EXPECTED_RUNTIME_MANAGER_SHA256}"',
        'output="$(/usr/bin/python3 -B "${TOPOLOGY_MANAGER}" "${action}")"',
        'require_topology_manager\nrequire_input_manifest',
        '  run_topology verify-absent\n  if [[ ! -e "${NETNS_ROOT}" && ! -L "${NETNS_ROOT}" ]]; then',
        "  trap cleanup_created_on_exit EXIT\n  trap 'exit 1' HUP INT TERM",
        "  run_topology apply\n  run_topology verify\n  trap '' HUP INT TERM\n" + started_receipt + '\n  trap - EXIT HUP INT TERM',
        '      run_topology verify\n      run_topology remove\n    else\n      run_topology verify-absent',
        started_receipt,
        stopped_receipt,
    ):
        _require_once(manager, fragment, "network namespace topology binding")
    cleanup_disarm = manager.index("  trap - EXIT HUP INT TERM")
    exit_trap = manager.index("  trap cleanup_created_on_exit EXIT")
    signal_trap = manager.index("  trap 'exit 1' HUP INT TERM", exit_trap)
    commit_barrier = manager.index("  trap '' HUP INT TERM", signal_trap)
    receipt = manager.index(started_receipt, commit_barrier)
    success_disarm = manager.index("  trap - EXIT HUP INT TERM", receipt)
    if not cleanup_disarm < exit_trap < signal_trap < commit_barrier < receipt < success_disarm:
        raise ContractError("network namespace topology binding cancellation ordering differs")
    if (manager.count("  trap cleanup_created_on_exit EXIT") != 1
            or manager.count("  trap 'exit 1' HUP INT TERM") != 1
            or manager.count("  trap '' HUP INT TERM") != 1
            or manager.count("  trap - EXIT HUP INT TERM") != 2):
        raise ContractError("network namespace topology binding cancellation signal inventory differs")

    forbidden_fragments = (
        "iptables ",
        "MASQUERADE",
        "ip_forward=1",
    )
    forbidden_patterns = (
        r'(?m)^[ \t]*/usr/sbin/ip(?: -n "[^"\n]+")? (?:link (?:add|delete)|(?:address|addr|route) (?:add|delete|replace))\b',
        r'(?m)^[ \t]*/usr/sbin/nft[ \t]+(?:add|delete|insert|replace|flush)\b',
        r'(?m)^[^#\n]*run_topology[ \t]+(?:apply|verify|verify-absent|remove)[ \t]*(?:\|\||;)[ \t]*(?:true|:)(?:[ \t]|$)',
    )
    if any(fragment in manager for fragment in forbidden_fragments) or any(
        re.search(pattern, manager) for pattern in forbidden_patterns
    ):
        raise ContractError("network namespace manager bypasses the hash-pinned topology helper")

    units = {
        "api": _read_bounded_text(root, API_UNIT_PATH, "API systemd unit"),
        "worker": _read_bounded_text(root, WORKER_UNIT_PATH, "Worker systemd unit"),
    }
    for role, unit in units.items():
        _require_once(unit, f"NetworkNamespacePath=/run/netns/agent-{role}", f"{role} namespace binding")
        for forbidden in ("NetworkNamespacePath=-", "NetworkNamespacePath=/proc/1/ns/net", "JoinsNamespaceOf=", "HTTP_PROXY=", "HTTPS_PROXY="):
            if forbidden in unit:
                raise ContractError(f"{role} unit contains a network fallback forbidden by the topology policy")

    health = _read_bounded_text(root, HEALTH_CHECK_PATH, "configuration health check")
    _require_once(
        health,
        "if (hostOptions.RunsWorker && transportEvidence.Descriptor?.UsesEgressProxy != true)",
        "Production Worker explicit model proxy requirement",
    )
    _require_once(
        health,
        'failures.Add("OpenAI:EgressProxyEndpoint must be configured for a Production Worker");',
        "Production Worker explicit model proxy diagnostic",
    )

    transport = _read_bounded_text(root, OPENAI_TRANSPORT_PATH, "OpenAI transport policy")
    for fragment in ('"ambient-proxy=false"', '"proxy-routing={(proxyEndpoint is null ? "direct-sockets" : "single-connect-tunnel")}"'):
        _require_once(transport, fragment, "OpenAI explicit CONNECT transport policy")

    production = _load_json(
        _read_bounded_text(root, PRODUCTION_CONFIG_PATH, "Production application configuration"),
        "Production application configuration",
    )
    for section in ("AgentJobs", "AgentConversations", "AgentJournal"):
        _require_equal(production.get(section, {}).get("Provider"), "SqlServer", f"{section} provider")
    _require_equal(production.get("AgentExecution", {}).get("NetworkMode"), "none", "sandbox execution network mode")
    _require_equal(production.get("AgentExecution", {}).get("RestoreNetworkMode"), "none", "sandbox restore network mode")
    _require_equal(
        production.get("OpenTelemetry", {}).get("RequireMutualTlsInProduction"),
        True,
        "OTLP mutual TLS requirement",
    )

    readme = _read_bounded_text(root, README_PATH, "local systemd README")
    for fragment in (
        "### Fail-closed first-deployment network topology policy",
        VALIDATOR_COMMAND,
        TEST_COMMAND,
        RUNTIME_TEST_COMMAND,
        "the hash-pinned helper only after exact input admission",
        "Repository validation does not create veth",
        "Repository validation alone does not establish which revision is installed on a Guest",
        "Worker model traffic must use the application's explicit CONNECT proxy contract",
    ):
        _require_once(readme, fragment, "local network topology documentation")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path.cwd())
    args = parser.parse_args(argv)
    try:
        validate(args.repository_root.resolve())
    except (OSError, UnicodeError, ContractError) as error:
        print(f"Local network topology SOURCE contract failed ({type(error).__name__}).", file=sys.stderr)
        return 1
    print(
        "Local network topology SOURCE contract passed; no links, routes, relays, firewall rules or services changed; live production acceptance pending."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
