"""Fail-closed guard for physical diagnostic initialization ownership and Host lifecycle admission."""
from __future__ import annotations

import argparse
import hashlib
import sys
from pathlib import Path

from validate_cold_telemetry_process_policy import read
from validate_telemetry_pipeline_health_policy import _shutdown_tokens

# Reviewed f721f3e: exact SQL test-probe switch dispatch only; cold/startup paths unchanged.
REVIEWED = {'src/CodingAgent.Api/Observability/AgentDiagnosticsStartupService.cs': '2967d471d5ed6f59f8b59ad07780151825c074e854ab8b91546b15d655b1bf47', 'src/CodingAgent.Api/Configuration/AgentObservabilityServiceCollectionExtensions.cs': '55846c5306e1eb347faa6508903cb9ba385ac9d1465cf615a4bdb8cb56f995a4', 'src/CodingAgent.Application/Observability/AgentDiagnostics.cs': '1d700274d204e3535722614d3f8165e277915209deb7bd995b65dffaeeac4d2c', 'tests/CodingAgent.IntegrationTests/ColdTelemetryProbe.cs': '3339c8ef823bbf947facc0de7d71c5a6571313421bf051942c8ffbfedfa5f765', 'tests/CodingAgent.IntegrationTests/DiagnosticsStartupProbe.cs': 'a3ffd7cc81d753aed24d688947181d8245f6f0ad6ba427440aba483b672d9d9b', 'tests/CodingAgent.IntegrationTests/DiagnosticsStartupProcessTests.cs': 'fbea1a48c6314044e7d4944b3fef358d1740f90f44788304ec46464b0236313a', 'tests/CodingAgent.IntegrationTests/DiagnosticsStartupServiceTests.cs': 'f4e432c4e402388a053941d0cfbdb6aa4e769cceae9cd704c301b32df0455d51'}
DOCS = ("docs/operations-runbook.md", "deploy/observability/README.md")
REQUIRED = ("Diagnostic initialization startup barrier", "before any hosted `StartAsync`", "fixed five-second startup wait", "one retained callback", "This is not callback preemption", "provider/DI-disposal deadline", "not acceptance of the full deployed Agent", "live production acceptance pending")


def validate(root: Path) -> None:
    try:
        for relative, expected in REVIEWED.items():
            source = read(root, relative)
            if hashlib.sha256(_shutdown_tokens(source).encode("utf-8")).hexdigest() != expected:
                raise ValueError("diagnostic startup executable changed; review lifecycle ordering, disabled-export admission, final receipt, physical retention, single-worker ownership, original task outcome and captured Host/child proof")
        for relative in DOCS:
            source = read(root, relative)
            for phrase in REQUIRED:
                if phrase not in source:
                    raise ValueError("diagnostic startup operational limit missing: " + phrase)
    except ValueError as error:
        raise ValueError("diagnostic startup contract: " + str(error)) from error


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).absolute())
    except ValueError as error:
        print(str(error), file=sys.stderr)
        return 1
    print("diagnostic startup policy passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
