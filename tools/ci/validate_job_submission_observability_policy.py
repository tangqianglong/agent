#!/usr/bin/env python3
"""Fail-closed contract for job-submission telemetry and committed-create authority."""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/job-submission-alert-policy.json"
DIAGNOSTICS_PATH = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
MANAGER_PATH = "src/CodingAgent.Api/Jobs/AgentJobManager.cs"
TEST_PATH = "tests/CodingAgent.IntegrationTests/JobSubmissionTelemetryTests.cs"
COLLECTION_PATH = "tests/CodingAgent.IntegrationTests/JobRunCompletionTelemetryCollection.cs"
OBSERVABILITY_README_PATH = "deploy/observability/README.md"
ROOT_README_PATH = "README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_PATH = "docs/production-deployment.md"
REFERENCE_REVIEW_PATH = "docs/production-agent-reference-review.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
COMMAND = "python3 tools/ci/validate_job_submission_observability_policy.py ."
RUNBOOK = "docs/operations-runbook.md#70-job-submission-telemetry-and-committed-create-authority"


def fail(message: str) -> None:
    raise ValueError(message)


def read(root: Path, relative: str) -> str:
    return (root / relative).read_text(encoding="utf-8")


def equal(actual: Any, expected: Any, label: str) -> None:
    if actual != expected:
        fail(f"{label} mismatch: expected {expected!r}, got {actual!r}")


def exact_keys(value: dict[str, Any], expected: set[str], label: str) -> None:
    if set(value) != expected:
        fail(f"{label} keys mismatch: expected {sorted(expected)!r}, got {sorted(value)!r}")


def require(source: str, fragment: str, label: str) -> None:
    if fragment not in source:
        fail(f"{label} missing {fragment!r}")


def validate(root: Path) -> None:
    policy = json.loads(read(root, POLICY_PATH))
    exact_keys(
        policy,
        {
            "schema",
            "policyId",
            "reviewedAsOf",
            "scope",
            "pipeline",
            "storageAllowlist",
            "instruments",
            "alerts",
            "interpretationConstraints",
        },
        "policy",
    )
    equal(
        (policy["schema"], policy["policyId"], policy["reviewedAsOf"]),
        ("coding-agent-job-submission-observability-policy/v1", "job-submission", "2026-09-01"),
        "identity",
    )
    equal(
        policy["scope"],
        {"meterName": "CodingAgent", "meterVersion": "1.0.0", "processRoles": ["Api", "Worker"]},
        "scope",
    )
    equal(
        policy["pipeline"],
        {
            "transport": "otlp-grpc-mtls",
            "metricExportIntervalSeconds": 60,
            "metricTemporality": "Cumulative",
            "backendMetricNameMappingRequired": True,
            "maximumTelemetrySilenceSeconds": 180,
            "silenceDisposition": "not-healthy",
        },
        "pipeline",
    )
    equal(policy["storageAllowlist"], ["durable", "local"], "storage allowlist")

    expected_instruments = [
        ("coding_agent.jobs.created", "counter", "{job}", ["storage"]),
        ("coding_agent.job_submission.local_admission_unavailable", "counter", "{submission}", []),
    ]
    equal(len(policy["instruments"]), 2, "instrument count")
    for item, expected in zip(policy["instruments"], expected_instruments, strict=True):
        exact_keys(item, {"name", "kind", "unit", "allowedAttributes", "semantics"}, f"instrument {expected[0]}")
        equal(
            (item["name"], item["kind"], item["unit"], item["allowedAttributes"]),
            expected,
            f"instrument {expected[0]} contract",
        )
        require(item["semantics"], "authoritative", f"instrument {expected[0]} semantics")

    equal(len(policy["alerts"]), 1, "alert count")
    alert = policy["alerts"][0]
    exact_keys(
        alert,
        {"id", "severity", "condition", "evaluationWindowSeconds", "onMissingTelemetry", "runbook"},
        "local submission admission alert",
    )
    equal(
        (
            alert["id"],
            alert["severity"],
            alert["condition"],
            alert["evaluationWindowSeconds"],
            alert["onMissingTelemetry"],
            alert["runbook"],
        ),
        (
            "local-submission-admission-divergence",
            "critical",
            "local-admission-unavailable-delta-greater-than-0",
            300,
            "not-healthy",
            RUNBOOK,
        ),
        "local submission admission alert",
    )
    constraints = " ".join(policy["interpretationConstraints"])
    equal(len(policy["interpretationConstraints"]), 6, "constraint count")
    for phrase in (
        "admission-slot ownership remain authoritative",
        "hostile observer",
        "stable queue-full exception",
        "storage=durable|local",
        "attribute-free",
        "Unknown storage values fail closed",
        "pipeline heartbeat",
        "exact cumulative OTLP",
    ):
        require(constraints, phrase, "interpretation constraints")

    diagnostics = read(root, DIAGNOSTICS_PATH)
    for fragment in (
        "public const string JobsCreatedMetricName =",
        "public const string JobLocalAdmissionUnavailableMetricName =",
        "private static readonly Counter<long> JobsCreated =",
        "private static readonly Counter<long> JobLocalAdmissionUnavailable =",
        'JobsCreatedMetricName,\n            "{job}"',
        'JobLocalAdmissionUnavailableMetricName,\n            "{submission}"',
        "public static bool TryRecordJobCreated(string storage)",
        "public static bool TryRecordJobLocalAdmissionUnavailable()",
    ):
        require(diagnostics, fragment, "failure-isolated job-submission diagnostics")
    equal(diagnostics.count("JobsCreated.Add("), 1, "jobs-created publication boundary")
    equal(
        diagnostics.count("JobLocalAdmissionUnavailable.Add("),
        1,
        "local-admission-unavailable publication boundary",
    )
    wrappers = diagnostics[
        diagnostics.index("public static bool TryRecordJobCreated(string storage)") :
        diagnostics.index("public static bool TryChangeWorkerActiveJobs(")
    ]
    for fragment in (
        'storage is not ("durable" or "local")',
        'new KeyValuePair<string, object?>("storage", storage)',
        "if an in-process metric observer fails synchronously",
        "stable queue-full contract",
        "catch",
    ):
        require(wrappers, fragment, "job-submission wrapper validation and containment")
    local_wrapper = wrappers[wrappers.index("public static bool TryRecordJobLocalAdmissionUnavailable()") :]
    if "KeyValuePair" in local_wrapper:
        fail("local-admission-unavailable wrapper must remain attribute-free")
    for forbidden in (
        '"job"',
        '"tenant"',
        '"principal"',
        '"conversation"',
        '"project"',
        '"idempotency"',
        '"exception"',
        '"message"',
    ):
        if forbidden in wrappers:
            fail(f"job-submission wrappers contain forbidden attribute {forbidden}")

    manager = read(root, MANAGER_PATH)
    if "AgentDiagnostics.JobsCreated" in manager or "AgentDiagnostics.JobLocalAdmissionUnavailable" in manager:
        fail("manager bypasses job-submission wrappers")
    equal(manager.count("AgentDiagnostics.TryRecordJobCreated("), 2, "manager jobs-created wrapper calls")
    equal(
        manager.count("AgentDiagnostics.TryRecordJobLocalAdmissionUnavailable();"),
        1,
        "manager local-admission wrapper calls",
    )
    local_rejection = manager[
        manager.index("case AgentJobCreateDisposition.LocalAdmissionUnavailable:") :
        manager.index("case AgentJobCreateDisposition.Created:")
    ]
    if not local_rejection.index("TryRecordJobLocalAdmissionUnavailable") < local_rejection.index("throw new AgentJobQueueFullException"):
        fail("local-admission observation must precede the stable queue-full response")
    atomic_created = manager[
        manager.index("submissionCacheEntryAdded = _jobs.TryAdd(job.JobId, state);") :
        manager.index("submissionCacheEntryAdded = _jobs.TryAdd(job.JobId, state);", manager.index("submissionCacheEntryAdded = _jobs.TryAdd(job.JobId, state);") + 1)
    ]
    for fragment in ("_jobs.TryAdd", "_queue.Enqueue(job.JobId);", "TryRecordJobCreated(", "return new AgentJobSubmissionResult"):
        require(atomic_created, fragment, "atomic committed-create publication order")
    if not atomic_created.index("_jobs.TryAdd") < atomic_created.index("_queue.Enqueue") < atomic_created.index("TryRecordJobCreated") < atomic_created.index("return new AgentJobSubmissionResult"):
        fail("atomic jobs-created telemetry must follow cache/queue publication and precede success return")
    non_atomic_created = manager[manager.index("submissionCacheEntryAdded = _jobs.TryAdd(job.JobId, state);", manager.index("submissionCacheEntryAdded = _jobs.TryAdd(job.JobId, state);") + 1) : manager.index("catch\n        {", manager.index("submissionCacheEntryAdded = _jobs.TryAdd(job.JobId, state);") + 1)]
    for fragment in ("AppendProgressAsync", "_queue.Enqueue(job.JobId);", 'TryRecordJobCreated("local")', "return new AgentJobSubmissionResult"):
        require(non_atomic_created, fragment, "non-atomic committed-create publication order")
    if not non_atomic_created.index("AppendProgressAsync") < non_atomic_created.index("_queue.Enqueue") < non_atomic_created.index("TryRecordJobCreated") < non_atomic_created.index("return new AgentJobSubmissionResult"):
        fail("non-atomic jobs-created telemetry must follow persistence/queue publication and precede success return")

    tests = read(root, TEST_PATH)
    durable_name = "DurableCommittedCreate_HostileObserverCannotReplaceSuccessOrLoseProjection"
    local_name = "LocalCommittedCreate_HostileObserverCannotReleaseAdmissionOrOrphanQueueSignal"
    divergence_name = "LocalAdmissionDivergence_HostileObserverCannotReplaceStableQueueFullContract"
    unknown_name = "JobCreatedWrapper_RejectsUnknownStorageWithoutPublishing"
    for test_name in (durable_name, local_name, divergence_name, unknown_name):
        require(tests, test_name, "job-submission hostile-listener regression")
    durable_test = tests[tests.index(durable_name) : tests.index(local_name)]
    for fragment in ('Assert.Equal("durable", observedStorage);', "LoadJobAsync", "manager.GetAsync"):
        require(durable_test, fragment, "durable committed-create regression")
    local_test = tests[tests.index(local_name) : tests.index(divergence_name)]
    for fragment in (
        'Assert.Equal("local", observedStorage);',
        "Assert.Equal(0, GetAdmissionSlots(manager).CurrentCount);",
        "Assert.True(LocalQueueContains(manager, created.Job.JobId));",
        "Assert.Single(await store.LoadAsync(CancellationToken.None));",
        "Assert.ThrowsAsync<AgentJobQueueFullException>",
    ):
        require(local_test, fragment, "local committed-create regression")
    divergence_test = tests[tests.index(divergence_name) : tests.index(unknown_name)]
    for fragment in (
        "Assert.Equal(0, tags.Length);",
        "Assert.ThrowsAsync<AgentJobQueueFullException>",
        "Assert.Empty(await store.LoadAsync(CancellationToken.None));",
        "Assert.Equal(0, admission.CurrentCount);",
    ):
        require(divergence_test, fragment, "local admission divergence regression")
    for fragment in (
        'throw new InvalidOperationException("simulated hostile job-submission observer")',
        '[InlineData("")]','[InlineData("sql")]','[InlineData("LOCAL")]','[InlineData("remote")]',
        "Assert.False(AgentDiagnostics.TryRecordJobCreated(storage));",
        "Assert.Equal(0, Volatile.Read(ref observations));",
    ):
        require(tests, fragment, "job-submission hostile-listener regression")
    require(read(root, COLLECTION_PATH), "DisableParallelization = true", "telemetry collection")

    for path in (
        OBSERVABILITY_README_PATH,
        ROOT_README_PATH,
        RUNBOOK_PATH,
        DEPLOYMENT_PATH,
        REFERENCE_REVIEW_PATH,
    ):
        require(read(root, path), "job-submission-alert-policy.json", path)
    for workflow in WORKFLOWS:
        equal(read(root, workflow).count(COMMAND), 1, workflow)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", nargs="?", default=".")
    args = parser.parse_args()
    try:
        validate(Path(args.root).resolve())
    except (OSError, json.JSONDecodeError, ValueError) as exc:
        print(f"job-submission observability policy validation failed: {exc}", file=sys.stderr)
        return 1
    print("job-submission observability policy validation passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
