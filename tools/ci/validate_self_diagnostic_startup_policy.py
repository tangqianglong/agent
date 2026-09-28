"""Fail-closed guard for deferred self-diagnostic subscription ownership and Host lifecycle admission."""
from __future__ import annotations

import argparse
import hashlib
import sys
from pathlib import Path

from validate_cold_telemetry_process_policy import read
from validate_telemetry_pipeline_health_policy import _shutdown_tokens

# Reviewed f721f3e: exact SQL test-probe switch dispatch only; existing startup paths unchanged.
REVIEWED = {'src/CodingAgent.Api/Observability/AgentSelfDiagnosticsStartupService.cs': '20347976fd4fa49a1a3286584612369592d2dba75861483350c22623246edda4', 'src/CodingAgent.Api/Observability/AgentOpenTelemetrySelfDiagnostics.cs': '81f9cd66e308eba525f59232a7a5039c95c00604aff11edd14479224f7c0fbc0', 'src/CodingAgent.Api/Observability/AgentDiagnosticsStartupService.cs': '2967d471d5ed6f59f8b59ad07780151825c074e854ab8b91546b15d655b1bf47', 'src/CodingAgent.Api/Configuration/AgentObservabilityServiceCollectionExtensions.cs': '55846c5306e1eb347faa6508903cb9ba385ac9d1465cf615a4bdb8cb56f995a4', 'tests/CodingAgent.IntegrationTests/SelfDiagnosticsStartupProbe.cs': '125a2d1be2fac3d5d5b578fab3d5bfde1ab921c36d0a59418546b8ba378a9953', 'tests/CodingAgent.IntegrationTests/SelfDiagnosticsStartupProcessTests.cs': 'b4a1d1392581027ae24a3c8241cd4e6f6f03497cc9347cc58ef596d7d9ce7737', 'tests/CodingAgent.IntegrationTests/SelfDiagnosticsStartupServiceTests.cs': 'dc78819cc6eddaf809a1426054f237cb24822cd6311e465c9ac5a8c4fb87142a', 'tests/CodingAgent.IntegrationTests/TelemetryLifecycleTests.cs': '691997d4b64e60f5ee36fea9c02ba8ab1354f703f17eebba9ad3f23746ec6bb7', 'tests/CodingAgent.IntegrationTests/ColdTelemetryProbe.cs': '3339c8ef823bbf947facc0de7d71c5a6571313421bf051942c8ffbfedfa5f765'}
DOCS = ("docs/operations-runbook.md",)
REQUIRED = ('Self-diagnostic EventListener startup ownership', 'Resolving all hosted services does not construct an EventListener', 'fixed five-second `StartingAsync` barrier', 'retention lasts until construction and worker-owned cleanup really return', 'already published before rejection remains owned until disposal', 'not callback preemption', 'global EventSource lock', 'partially constructed objects', 'productionAccepted=false', 'live production acceptance pending')

def validate(root: Path) -> None:
    try:
        for relative, expected in REVIEWED.items():
            source = read(root, relative)
            if hashlib.sha256(_shutdown_tokens(source).encode("utf-8")).hexdigest() != expected:
                raise ValueError("self diagnostic startup executable changed; review lifecycle ordering, disabled-export admission, final receipt, physical retention, single-worker ownership, original task outcome and captured Host/child proof")
        for relative in DOCS:
            source = read(root, relative)
            for phrase in REQUIRED:
                if phrase not in source:
                    raise ValueError("self diagnostic startup operational limit missing: " + phrase)
    except ValueError as error:
        raise ValueError("self diagnostic startup contract: " + str(error)) from error


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).absolute())
    except ValueError as error:
        print(str(error), file=sys.stderr)
        return 1
    print("self diagnostic startup policy passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
