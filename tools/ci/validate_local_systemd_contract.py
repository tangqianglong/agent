#!/usr/bin/env python3
"""Validate the bounded local service source profile, never install/query a service.

This intentionally accepts only the reviewed subset, not arbitrary systemd syntax.
It cannot prove systemd support, effective drop-ins, ACLs, namespaces, readiness,
credentials, cgroups, network isolation, or live production acceptance.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import shlex
import stat
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

MAX_UNIT_BYTES = 32768
MAX_GUEST_VERIFIER_BYTES = 32768
MAX_README_BYTES = 48000
GUEST_VERIFIER_RELATIVE = Path("tools/ci/verify_local_systemd_guest.sh")
NETWORK_LIFECYCLE_NAME = "coding-agent-network-namespaces.service"
EXPECTED_NETWORK_LIFECYCLE_SHA256 = "e5c176dcd3eae8cff905cefe01d961a2836254aab382fadbdb211b515343737b"
EXPECTED_GUEST_VERIFIER_SHA256 = "c756ccbeabeba27a022fe3a737da53533941d87c28dc5ab3f808633a8a1f3067"
ROLES = ("api", "worker")
REPEATED = {("Service", name) for name in ("Environment", "LoadCredential", "ExecStartPre")}


class ContractError(ValueError):
    pass


def parse_unit(raw: bytes) -> dict[tuple[str, str], list[str]]:
    if (not raw or len(raw) > MAX_UNIT_BYTES or raw.startswith(b"\xef\xbb\xbf")
            or not raw.endswith(b"\n") or any(b < 32 and b != 10 for b in raw)
            or b"\x7f" in raw):
        raise ContractError("Unit must be bounded UTF-8/LF/no-BOM text")
    try:
        text = raw.decode("utf-8", errors="strict")
    except UnicodeError as error:
        raise ContractError("Invalid unit encoding") from error
    section = None
    seen_sections = set()
    result: dict[tuple[str, str], list[str]] = {}
    for line in text.splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("["):
            if line not in ("[Unit]", "[Service]", "[Install]") or line in seen_sections:
                raise ContractError("Unknown or repeated unit section")
            seen_sections.add(line)
            section = line[1:-1]
            continue
        if section is None or "=" not in line or line.endswith("\\"):
            raise ContractError("Unsupported unit directive syntax")
        key, value = line.split("=", 1)
        if not key or not key.isascii() or not key.isalnum():
            raise ContractError("Invalid unit directive")
        identity = (section, key)
        if identity in result and identity not in REPEATED:
            raise ContractError("Duplicate scalar directive")
        result.setdefault(identity, []).append(value)
    return result


def _words(value: str) -> list[str]:
    try:
        return shlex.split(value, posix=True)
    except ValueError as error:
        raise ContractError("Malformed quoted directive") from error


def validate_unit(raw: bytes, role: str) -> None:
    if role not in ROLES:
        raise ContractError("Unreviewed role")
    entries = parse_unit(raw)
    consumed = set()

    def require(section: str, key: str, expected: str | list[str]) -> None:
        identity = (section, key)
        values = [expected] if isinstance(expected, str) else expected
        if entries.get(identity) != values:
            raise ContractError(f"{role}: required {section}.{key} contract differs")
        consumed.add(identity)

    for key, value in {
        "Description": f"Coding Agent local {role.title()} (isolated production role)",
        "Wants": "network-online.target", "After": "network-online.target",
        "StartLimitIntervalSec": "300s", "StartLimitBurst": "3",
    }.items():
        require("Unit", key, value)
    require("Install", "WantedBy", "multi-user.target")

    other = "worker" if role == "api" else "api"
    writable = f"/var/lib/coding-agent/{role}"
    denied = (f"-/etc/coding-agent/{other} -/var/lib/coding-agent/{other} "
              f"-/run/credentials/coding-agent-{other}.service -/run/docker.sock -/run/user")
    if role == "worker":
        writable += " /var/lib/coding-agent/workspaces"
    else:
        denied += " -/var/lib/coding-agent/workspaces"
    fixed = {
        "Type": "exec", "User": f"coding-agent-{role}", "Group": f"coding-agent-{role}",
        "WorkingDirectory": "/opt/coding-agent/app",
        "NetworkNamespacePath": f"/run/netns/agent-{role}",
        "BindReadOnlyPaths": (f"/etc/netns/agent-{role}/resolv.conf:/etc/resolv.conf "
                              f"/etc/netns/agent-{role}/hosts:/etc/hosts"),
        "LoadCredential": ["appsettings.json:/opt/coding-agent/app/appsettings.json",
                           f"appsettings.Production.json:/etc/coding-agent/{role}/appsettings.Production.json"],
        "ExecStartPre": ["/usr/bin/test -s %d/appsettings.json",
                         "/usr/bin/test -s %d/appsettings.Production.json"],
        "Restart": "on-failure", "RestartSec": "10s", "TimeoutStartSec": "120s",
        "TimeoutStopSec": "240s", "KillSignal": "SIGTERM", "KillMode": "mixed",
        "SendSIGKILL": "yes", "LimitCORE": "0", "UMask": "0077",
        "StateDirectory": f"coding-agent/{role}", "StateDirectoryMode": "0700",
        "ReadWritePaths": writable,
        "ReadOnlyPaths": f"/etc/coding-agent/{role}/tls /opt/coding-agent/deployment-route",
        "InaccessiblePaths": denied,
        "TemporaryFileSystem": ("/tmp:rw,nosuid,nodev,size=256M,mode=1777 "
                                "/var/tmp:rw,nosuid,nodev,noexec,size=32M,mode=1777"),
        "NoNewPrivileges": "yes", "CapabilityBoundingSet": "", "AmbientCapabilities": "",
        "ProtectSystem": "strict", "ProtectHome": "yes", "PrivateDevices": "yes",
        "ProtectKernelTunables": "yes", "ProtectKernelModules": "yes", "ProtectKernelLogs": "yes",
        "ProtectControlGroups": "yes", "ProtectClock": "yes", "ProtectHostname": "yes",
        "ProtectProc": "invisible", "RestrictNamespaces": "yes",
        "RestrictAddressFamilies": "AF_UNIX AF_INET AF_INET6 AF_NETLINK",
        "RestrictRealtime": "yes", "RestrictSUIDSGID": "yes", "LockPersonality": "yes",
        "KeyringMode": "private", "RemoveIPC": "yes",
        "CPUQuota": "100%" if role == "api" else "200%",
        "MemoryHigh": "768M" if role == "api" else "1536M",
        "MemoryMax": "1G" if role == "api" else "2G", "MemorySwapMax": "0",
        "TasksMax": "256" if role == "api" else "512",
        "StandardOutput": "journal", "StandardError": "journal",
        "SyslogIdentifier": f"coding-agent-{role}",
        "LogRateLimitIntervalSec": "30s", "LogRateLimitBurst": "2000",
    }
    for key, value in fixed.items():
        require("Service", key, value)

    environment = {}
    for value in entries.get(("Service", "Environment"), []):
        if not value:
            raise ContractError("Environment reset is not allowed")
        for word in _words(value):
            name, separator, setting = word.partition("=")
            if not separator or name in environment:
                raise ContractError("Invalid or repeated service environment variable")
            environment[name] = setting
    expected_env = {
        "ASPNETCORE_ENVIRONMENT": "Production", "DOTNET_ENVIRONMENT": "Production",
        "AgentHost__Role": role.title(), "DOTNET_EnableDiagnostics": "0",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1",
        "HOME": f"/var/lib/coding-agent/{role}", "TMPDIR": "/tmp",
    }
    if environment != expected_env:
        raise ContractError("Service environment must contain only the reviewed nonsecret values")
    consumed.add(("Service", "Environment"))

    command = entries.get(("Service", "ExecStart"), [])
    expected_command = [
        "/usr/bin/dotnet", "/opt/coding-agent/app/CodingAgent.Api.dll", "--contentRoot=%d",
        "--environment=Production",
        *(["--webroot=/opt/coding-agent/app/wwwroot"] if role == "api" else []),
        f"--AgentHost:Role={role.title()}",
        "--AgentSubmissionAdmission:Mode=Frozen", "--AgentJobs:MaxConcurrentJobs=1",
        "--AgentJobs:ShutdownDrainSeconds=120", "--AgentJobs:ShutdownFinalizationReserveSeconds=30",
        "--OpenTelemetry:ShutdownFlushTimeoutMilliseconds=65000",
    ]
    if len(command) != 1 or _words(command[0]) != expected_command:
        raise ContractError("Direct application entrypoint or pinned startup arguments differ")
    consumed.add(("Service", "ExecStart"))
    if set(entries) != consumed:
        raise ContractError("Unreviewed unit directive; no fallback, hook or privilege override permitted")


def read_bounded_regular(path: Path, maximum_bytes: int, description: str) -> bytes:
    # Inspect only explicit repository inputs; never follow source symlinks/reparse points.
    info = path.lstat()
    if (not stat.S_ISREG(info.st_mode) or stat.S_ISLNK(info.st_mode)
            or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or info.st_size > maximum_bytes):
        raise ContractError(f"Unsafe {description} source file")
    with path.open("rb") as stream:
        return stream.read(maximum_bytes + 1)


def read_unit(path: Path) -> bytes:
    return read_bounded_regular(path, MAX_UNIT_BYTES, "service")


def validate_guest_verifier(
        raw: bytes, api_unit: bytes, worker_unit: bytes, shell_lint: bytes, readme: bytes) -> None:
    if (not raw or len(raw) > MAX_GUEST_VERIFIER_BYTES or raw.startswith(b"\xef\xbb\xbf")
            or not raw.endswith(b"\n") or b"\r" in raw or b"\x00" in raw):
        raise ContractError("Guest verifier must be bounded UTF-8/LF/no-BOM text")
    if hashlib.sha256(raw).hexdigest() != EXPECTED_GUEST_VERIFIER_SHA256:
        raise ContractError("Guest verifier source differs from the reviewed SHA-256")
    try:
        text = raw.decode("utf-8", errors="strict")
        lint_text = shell_lint.decode("utf-8", errors="strict")
        readme_text = readme.decode("utf-8", errors="strict")
    except UnicodeError as error:
        raise ContractError("Invalid guest verifier support encoding") from error

    def constant(name: str) -> str:
        values = re.findall(rf'^readonly {re.escape(name)}="([^"\r\n]+)"$', text, re.MULTILINE)
        if len(values) != 1:
            raise ContractError(f"Guest verifier {name} must be defined exactly once")
        return values[0]

    expected = {
        "EXPECTED_SDK_VERSION": "10.0.400",
        "EXPECTED_RUNTIME_VERSION": "10.0.11",
        "MINIMUM_SYSTEMD_MAJOR": "255",
        "MAX_SECURITY_EXPOSURE_PERCENT": "35",
        "EXPECTED_API_SHA256": hashlib.sha256(api_unit).hexdigest(),
        "EXPECTED_WORKER_SHA256": hashlib.sha256(worker_unit).hexdigest(),
    }
    for name, value in expected.items():
        if constant(name) != value:
            raise ContractError(f"Guest verifier {name} drifted from the reviewed source")

    required_fragments = (
        "#!/usr/bin/env bash\nset -Eeuo pipefail\n",
        "staging directory must contain only the two reviewed service units",
        "api_sha_before=\"$(sha256_file \"${api_unit}\")\"",
        "worker_sha_before=\"$(sha256_file \"${worker_unit}\")\"",
        "/usr/bin/dotnet --info",
        "/usr/bin/systemd-analyze --version",
        "/usr/bin/systemd-analyze --recursive-errors=yes verify \"${api_unit}\" \"${worker_unit}\"",
        "/usr/bin/systemd-analyze --offline=yes --threshold=\"${MAX_SECURITY_EXPOSURE_PERCENT}\" "
        "--no-pager security \"${api_unit}\" \"${worker_unit}\" >/dev/null 2>&1",
        "systemd-analyze security exposure exceeded the reviewed threshold",
        "api_sha_after=\"$(sha256_file \"${api_unit}\")\"",
        "worker_sha_after=\"$(sha256_file \"${worker_unit}\")\"",
        "unit content changed during verification",
        '"schema":"coding-agent-local-systemd-guest-verification/v1"',
        '"verifyExitCode":0',
        '"securityThresholdPercent":%d,"securityExitCode":0',
    )
    for fragment in required_fragments:
        if text.count(fragment) != 1:
            raise ContractError("Guest verifier lost a required fail-closed verification step")
    for forbidden in ("curl ", "wget ", "apt-get ", "systemctl ", "sudo ", "Start-VM", "New-VM"):
        if forbidden in text:
            raise ContractError("Guest verifier must remain read-only and offline")

    lint_entry = '  "tools/ci/verify_local_systemd_guest.sh"\n'
    if lint_text.count(lint_entry) != 1:
        raise ContractError("Guest verifier must remain in the mandatory shell quality gate")
    readme_command = "bash tools/ci/verify_local_systemd_guest.sh /absolute/root-owned/unit-staging\n"
    if readme_text.count(readme_command) != 1:
        raise ContractError("Guest verification command must remain documented exactly once")


def validate_repository(root: Path) -> None:
    assets = root / "deploy" / "local-systemd"
    info = assets.lstat()
    if (not stat.S_ISDIR(info.st_mode) or stat.S_ISLNK(info.st_mode)
            or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
        raise ContractError("Unsafe service source directory")
    # This source profile admits only the two role units, their reviewed lifecycle unit and README.
    expected_names = {"README.md", NETWORK_LIFECYCLE_NAME,
                      *(f"coding-agent-{role}.service" for role in ROLES)}
    if {p.name for p in assets.iterdir()} != expected_names:
        raise ContractError("Unexpected local deployment asset or missing README/unit")
    lifecycle = read_bounded_regular(assets / NETWORK_LIFECYCLE_NAME, MAX_UNIT_BYTES,
                                     "network namespace lifecycle unit")
    if hashlib.sha256(lifecycle).hexdigest() != EXPECTED_NETWORK_LIFECYCLE_SHA256:
        raise ContractError("Network namespace lifecycle unit differs from its reviewed contract")
    units = {role: read_unit(assets / f"coding-agent-{role}.service") for role in ROLES}
    for role, raw in units.items():
        validate_unit(raw, role)
    validate_guest_verifier(
        read_bounded_regular(root / GUEST_VERIFIER_RELATIVE, MAX_GUEST_VERIFIER_BYTES, "guest verifier"),
        units["api"],
        units["worker"],
        read_bounded_regular(root / "tools/ci/lint_shell_scripts.sh", MAX_GUEST_VERIFIER_BYTES, "shell lint"),
        read_bounded_regular(assets / "README.md", MAX_README_BYTES, "local systemd README"),
    )
    project = ET.parse(root / "src/CodingAgent.Api/CodingAgent.Api.csproj").getroot()
    if project.findtext("PropertyGroup/TargetFramework") != "net10.0":
        raise ContractError("Review service runtime requirements for the actual entrypoint")
    if project.find("PropertyGroup/AssemblyName") is not None:
        raise ContractError("Review changed publish assembly name before using this entrypoint")
    production = json.loads((root / "src/CodingAgent.Api/appsettings.Production.json").read_bytes())
    required = {
        "AgentConversations": {"Provider": "SqlServer"}, "AgentJournal": {"Provider": "SqlServer"},
        "AgentJobs": {"Provider": "SqlServer"},
        "AgentSubmissionAdmission": {"Provider": "SqlServer", "Mode": "Frozen"},
        "AgentApi": {"RequireApiKey": True, "RequireHumanApproval": True},
        "AgentExecution": {"Backend": "Docker", "NetworkMode": "none", "RestoreNetworkMode": "none",
                           "ReadOnlyRootFileSystem": True, "PullPolicy": "never"},
        "OpenTelemetry": {"RequireExporterInProduction": True, "RequireMutualTlsInProduction": True},
    }
    for section, values in required.items():
        for name, expected in values.items():
            actual = production.get(section, {}).get(name)
            if type(actual) is not type(expected) or actual != expected:
                raise ContractError("Reviewed production baseline differs; do not generate a weaker local config")


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", type=Path, default=Path.cwd())
    args = parser.parse_args(argv)
    try:
        validate_repository(args.repository_root)
    except (OSError, ContractError, UnicodeError, ET.ParseError, json.JSONDecodeError) as error:
        # No credential files are opened and no config values or secret contents are printed.
        print(f"Local systemd SOURCE contract failed ({type(error).__name__}).", file=sys.stderr)
        return 1
    print("Local systemd SOURCE contract passed: 2 roles; systemd/live deployment NOT executed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
