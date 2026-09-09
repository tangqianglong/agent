"""Preserve operator TLS diagnostic exception containment without weakening security decisions."""
from __future__ import annotations

import argparse
import hashlib
import sys
from pathlib import Path

from validate_cold_telemetry_process_policy import read
from validate_telemetry_pipeline_health_policy import _shutdown_tokens

REVIEWED = {'src/CodingAgent.Api/Security/AgentOperatorTlsMaterialProvider.cs': 'd575da7e9ccff3bded2708e2207938529c2dc28062093caeaae24449d853ad16', 'src/CodingAgent.Api/Observability/AgentOperatorTlsRotationMetrics.cs': '42414eec938c0dc7ade3493d6d54a07b2e17243d8c22c0e0ac1ec36d01c69f38', 'tests/CodingAgent.IntegrationTests/OperatorTlsDiagnosticFaultTests.cs': 'fa4d0665f068d95e4ac77b0a7a6707b4d4d931873bad1401250ee47bf60293d3', 'tests/CodingAgent.IntegrationTests/AgentOperatorTlsRotationTests.cs': '4191a724b4278005c2adae0ff2d9eb1a7031f24595bde40645e886540eeebee4', 'tests/CodingAgent.IntegrationTests/OperatorTlsMetricIsolationTests.cs': 'f700030677491dde8e00d786fd3f629d781af7da9c0281ad9f11219935b046f4', 'src/CodingAgent.Api/Observability/AgentOperatorTlsLogDispatcher.cs': '158fb0c51d231058273056bccc716459df04826677f32b7479761d8c09b04a93', 'tests/CodingAgent.IntegrationTests/OperatorTlsLogIsolationTests.cs': '8d5ca98fb0f79addcf4dd23296a198c436b25dddda8b1870f8058689173e6a10'}
REVIEWED.update({'tests/CodingAgent.IntegrationTests/OperatorTlsValidationAuthorityTests.cs': '161f7a9d2720337fd102ba27d87a299909a0ea62c76dd0427e33167322ae098c', 'tests/CodingAgent.IntegrationTests/OperatorTlsValidationCustodyTests.cs': '9632eeeb3addd6d80038cd92830f8983b5b91b38626830cb952af949ba8d7b60'})

DOC = "docs/operations-runbook.md"
REQUIRED = (
    "Operator TLS diagnostic fault containment",
    "Metric and log attempts are separately contained",
    "Admitted healthy logs retain the original levels/messages but delivery is asynchronous",
    "There is no retry or recursive failure logging",
    "Genuine TLS load/lifecycle/cleanup failures are not broadly swallowed",
    "bounded best-effort logger callback isolation, not a hard scheduling deadline or durable delivery",
    "metric collection may be missing even while process-local reload totals remain intact",
    "live production acceptance pending",
    "Operator TLS reload metrics: collection-only accounting",
    "Unknown outcomes do not create series",
    "Collection does not reset totals",
    "Missing or stalled collection is not a healthy zero",
    "Round377 isolates the separate logger from the reload service with one retained callback",
    "LongSum/Cumulative",
    "All 16 raw TLS1.2 wire cases and four independent roots-only peer cases remain mandatory",
    "Operator TLS diagnostic log dispatch: one retained callback",
    "one combined queued/running permit",
    "only physical settlement releases the permit",
    "caller ExecutionContext/AsyncLocal scopes are not flowed",
    "close is not physical cancellation",
    "this bounds item count, not exception-object byte size",
    "coding_agent.operator_tls.log.dropped",
    "coding_agent.operator_tls.log.faulted",
    "Operator TLS leased callback authority",
    "Retained certificates are custody, not authentication authority",
    "UTC and monotonic deadline checks run at validation admission and completion",
    "The state lock is not held across native chain validation",
    "Connection lease counts do not include private validation custody",
)


def validate(root: Path) -> None:
    try:
        for relative, expected in REVIEWED.items():
            source = read(root, relative)
            if hashlib.sha256(_shutdown_tokens(source).encode("utf-8")).hexdigest() != expected:
                raise ValueError("review security-state/cleanup ordering, independent fault containment, collection-only bounded totals, one-retained logger delivery/close/context, original outcomes and real reload Host tests")
        source = read(root, DOC)
        for phrase in REQUIRED:
            if phrase not in source:
                raise ValueError("operational boundary missing: " + phrase)
    except ValueError as error:
        raise ValueError("operator TLS diagnostic fault contract: " + str(error)) from error


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).absolute())
    except ValueError as error:
        print(str(error), file=sys.stderr)
        return 1
    print("operator TLS diagnostic fault policy passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
