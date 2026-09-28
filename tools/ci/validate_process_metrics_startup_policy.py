"""Fail-closed process metric startup, deferred cleanup and native resource ownership contract."""
from __future__ import annotations

import argparse
import hashlib
import sys
from pathlib import Path

from validate_cold_telemetry_process_policy import read
from validate_telemetry_pipeline_health_policy import _shutdown_tokens

# Reviewed f721f3e: exact SQL test-probe switch dispatch only; existing startup paths unchanged.
REVIEWED = {'src/CodingAgent.Api/Observability/AgentProcessMetrics.cs': '3bcb3a535880c9bf20057744929a4f3fd78eaf2e7c2634f52e0548f43abcb58e', 'src/CodingAgent.Api/Observability/AgentDiagnosticsStartupService.cs': '2967d471d5ed6f59f8b59ad07780151825c074e854ab8b91546b15d655b1bf47', 'src/CodingAgent.Api/Configuration/AgentObservabilityServiceCollectionExtensions.cs': '55846c5306e1eb347faa6508903cb9ba385ac9d1465cf615a4bdb8cb56f995a4', 'tests/CodingAgent.IntegrationTests/ColdTelemetryProbe.cs': '3339c8ef823bbf947facc0de7d71c5a6571313421bf051942c8ffbfedfa5f765', 'tests/CodingAgent.IntegrationTests/ProcessMetricsStartupProbe.cs': '41d3e875d99ed18c9f75559dd1568c64a0f922e9980355675e2735ff2d67a810', 'tests/CodingAgent.IntegrationTests/ProcessMetricsStartupProcessTests.cs': '5ebb64258c23943112e76f471975ce2688bcfaab826ef8247394ac8796f50e5b', 'tests/CodingAgent.IntegrationTests/ProcessMetricsLifecycleTests.cs': 'ef0a7086261e50cb609cdd4fd2958833b985ac1d275d4813d8a215bd9bed036e'}
DOCS = ("docs/operations-runbook.md", "deploy/observability/README.md")
REQUIRED = ('Process metrics startup ownership', 'constructor is inert', 'fixed five-second startup wait', 'one retained callback', 'cleanup remains worker-owned', 'native Process handle', 'not a hard disposal deadline', 'does not repair arbitrary listener bookkeeping', 'live production acceptance pending')


def validate(root: Path) -> None:
    try:
        for relative, expected in REVIEWED.items():
            source = read(root, relative)
            if hashlib.sha256(_shutdown_tokens(source).encode("utf-8")).hexdigest() != expected:
                raise ValueError("process metrics startup executable changed; review lifecycle ordering, disabled-export admission, final receipt, physical retention, single-worker ownership, original task outcome and captured Host/child proof")
        for relative in DOCS:
            source = read(root, relative)
            for phrase in REQUIRED:
                if phrase not in source:
                    raise ValueError("process metrics startup operational limit missing: " + phrase)
    except ValueError as error:
        raise ValueError("process metrics startup contract: " + str(error)) from error


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).absolute())
    except ValueError as error:
        print(str(error), file=sys.stderr)
        return 1
    print("process metrics startup policy passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
