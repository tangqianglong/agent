#!/usr/bin/env python3
"""Fail-closed contract for SQL deadlock retry metrics and production alerts."""
from __future__ import annotations
import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/sql-deadlock-retry-alert-policy.json"
DIAGNOSTICS_PATH = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
RETRY_PATH = "src/CodingAgent.Api/Journal/SqlServerDeadlockRetryPolicy.cs"
README_PATH = "deploy/observability/README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_PATH = "docs/production-deployment.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
COMMAND = "python3 tools/ci/validate_sql_deadlock_observability_policy.py ."
COMPONENTS = [
    "action-journal", "command-operation-store", "command-approval-resolver",
    "llm-operation-store", "workspace-checkpoint-store",
    "developer-session-checkpoint-store", "developer-session-step-store",
    "agent-job-store", "conversation-memory", "source-integration-journal",
    "command-approval-expiry-reaper", "commit-retention-reaper",
]
RETRY = "coding_agent.sql.deadlock.retries"
DELAY = "coding_agent.sql.deadlock.retry_delay"
EXHAUSTION = "coding_agent.sql.deadlock.exhaustions"
RUNBOOK = "docs/operations-runbook.md#63-sql-server-deadlock-retry-and-exhaustion"
FORBIDDEN = {"endpoint", "server", "database", "user", "tenant", "job", "session", "request", "sql", "exception", "message"}

def fail(message: str) -> None:
    raise ValueError(message)

def read(root: Path, relative: str) -> str:
    path = root / relative
    if not path.is_file():
        fail(f"required SQL deadlock observability file is missing: {relative}")
    return path.read_text(encoding="utf-8")

def exact(value: Any, expected: Any, context: str) -> None:
    if value != expected:
        fail(f"{context} must equal {expected!r}; observed {value!r}.")

def keys(value: dict[str, Any], expected: set[str], context: str) -> None:
    if set(value) != expected:
        fail(f"{context} keys must be exact; observed {sorted(value)}.")

def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} must contain {fragment!r}.")

def validate(root: Path) -> None:
    policy = json.loads(read(root, POLICY_PATH))
    keys(policy, {"schema","policyId","reviewedAsOf","scope","pipeline","dimensions","instruments","alerts","interpretationConstraints"}, "policy")
    exact(policy["schema"], "coding-agent-sql-deadlock-observability-policy/v1", "schema")
    exact(policy["policyId"], "sql-deadlock-runtime", "policy id")
    exact(policy["reviewedAsOf"], "2026-09-01", "review date")
    exact(policy["scope"], {"meterName":"CodingAgent","meterVersion":"1.0.0","processRoles":["API","Worker"],"maximumAttempts":10}, "scope")
    exact(policy["pipeline"], {"transport":"otlp-grpc-mtls","metricExportIntervalSeconds":60,"metricTemporality":"Cumulative","backendMetricNameMappingRequired":True,"maximumTelemetrySilenceSeconds":180,"silenceDisposition":"not-healthy"}, "pipeline")
    exact(policy["dimensions"], {"component":COMPONENTS,"retryAttempt":list(range(2,11)),"exhaustionAttempt":list(range(1,11))}, "dimensions")

    instruments = policy["instruments"]
    if not isinstance(instruments, list) or len(instruments) != 3:
        fail("instruments must contain exactly three entries.")
    by_name = {item.get("name"): item for item in instruments if isinstance(item, dict)}
    exact(set(by_name), {RETRY, DELAY, EXHAUSTION}, "instrument identities")
    for name, kind, unit in ((RETRY,"counter","{retry}"),(DELAY,"histogram","ms"),(EXHAUSTION,"counter","{exhaustion}")):
        item = by_name[name]
        keys(item, {"name","kind","unit","allowedAttributes","semantics"}, f"instrument {name}")
        exact(item["kind"], kind, f"{name} kind")
        exact(item["unit"], unit, f"{name} unit")
        exact(item["allowedAttributes"], ["component","attempt"], f"{name} attributes")
        if any(attribute.lower() in FORBIDDEN for attribute in item["allowedAttributes"]):
            fail("instruments permit a forbidden dynamic attribute.")

    alerts = policy["alerts"]
    if not isinstance(alerts, list) or len(alerts) != 1 or not isinstance(alerts[0], dict):
        fail("alerts must contain exactly one exhaustion alert.")
    exact(alerts[0], {"id":"sql-deadlock-retry-exhausted","severity":"critical","instrument":EXHAUSTION,"condition":"increase-greater-than-zero","evaluationWindowSeconds":120,"requiredAttributeCoverage":{"component":COMPONENTS,"attempt":list(range(1,11))},"onMissingTelemetry":"not-healthy","runbook":RUNBOOK}, "exhaustion alert")

    constraints = policy["interpretationConstraints"]
    if not isinstance(constraints, list) or not all(isinstance(item, str) for item in constraints):
        fail("interpretation constraints must be strings.")
    joined = "\n".join(constraints)
    for fragment in ("SQL state and the thrown exception remain authoritative", "not a commit, rollback, lock-release, durable-settlement, or safe-replay receipt", "unknown commit outcome", "must never be automatically replayed", "must not interrupt retry or replace the terminal SQL deadlock exception", "No metric or alert may add endpoint"):
        require(joined, fragment, "interpretation constraints")

    diagnostics = read(root, DIAGNOSTICS_PATH)
    retry = read(root, RETRY_PATH)
    for identity in (RETRY, DELAY, EXHAUSTION):
        require(diagnostics, f'"{identity}"', "AgentDiagnostics")
    for fragment in ("TryRecordSqlDeadlockRetry", "TryRecordSqlDeadlockExhaustion", "IsStableSqlDeadlockComponent", "catch"):
        require(diagnostics, fragment, "AgentDiagnostics")
    for component in COMPONENTS:
        require(diagnostics, f'"{component}"', "AgentDiagnostics component allowlist")
        require(retry, f'=> "{component}"', "retry component mapping")
    require(retry, "if (attempt >= MaximumAttempts)", "terminal retry boundary")
    require(retry, "TryRecordSqlDeadlockExhaustion(componentName, attempt)", "terminal exhaustion telemetry")
    require(retry, "TryRecordSqlDeadlockRetry(componentName, attempt + 1, delay)", "retry telemetry")
    require(retry, "throw;", "authoritative terminal exception preservation")

    for relative in (README_PATH, RUNBOOK_PATH, DEPLOYMENT_PATH):
        source = read(root, relative)
        require(source, "sql-deadlock-retry-alert-policy.json", relative)
        require(source, "unknown commit outcome", relative)
    require(read(root, RUNBOOK_PATH), "## 63. SQL Server deadlock retry and exhaustion", "operations runbook")
    for workflow in WORKFLOWS:
        require(read(root, workflow), COMMAND, workflow)

def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository_root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.repository_root).resolve())
    except (OSError, ValueError, json.JSONDecodeError) as error:
        print(f"SQL deadlock observability policy contract failed: {error}", file=sys.stderr)
        return 1
    print("SQL deadlock observability policy contract passed.")
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
