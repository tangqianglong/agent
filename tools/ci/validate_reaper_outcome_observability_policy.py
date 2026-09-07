#!/usr/bin/env python3
"""Fail-closed contract for authoritative reaper outcome metrics and alerts."""
from __future__ import annotations
import argparse, json
from pathlib import Path
from typing import Any

POLICY_PATH = "deploy/observability/reaper-outcome-alert-policy.json"
DIAGNOSTICS_PATH = "src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
APPROVAL_REAPER_PATH = "src/CodingAgent.Api/CommandApprovals/CommandApprovalExpiryReaper.cs"
RETENTION_REAPER_PATH = "src/CodingAgent.Api/CommitRetention/RetainedGitReferenceReaper.cs"
DEVELOPER_CLEANUP_PATH = "src/CodingAgent.Infrastructure/Workspaces/DeveloperSessionWorkspaceCleanup.cs"
DEVELOPER_REAPER_PATH = "src/CodingAgent.Api/Jobs/DeveloperSessionCleanupReaper.cs"
OBSERVABILITY_TEST_PATH = "tests/CodingAgent.IntegrationTests/ObservabilityTests.cs"
APPROVAL_TEST_PATH = "tests/CodingAgent.IntegrationTests/CommandApprovalExpiryReaperTests.cs"
RETENTION_TEST_PATH = "tests/CodingAgent.IntegrationTests/RetainedGitReferenceReaperTests.cs"
DEVELOPER_TEST_PATH = "tests/CodingAgent.UnitTests/DeveloperSessionWorkspaceCleanupTests.cs"
DEVELOPER_SDK_TEST_PATH = "tests/CodingAgent.IntegrationTests/DeveloperSessionCleanupMetricExportTests.cs"
README_PATH = "deploy/observability/README.md"
RUNBOOK_PATH = "docs/operations-runbook.md"
DEPLOYMENT_PATH = "docs/production-deployment.md"
WORKFLOWS = (".github/workflows/production-ci.yml", ".github/workflows/release-image.yml")
COMMAND = "python3 tools/ci/validate_reaper_outcome_observability_policy.py ."
APPROVAL_METRIC = "coding_agent.command_approval_expiry.reaper"
RETENTION_METRIC = "coding_agent.commit_retention.reaper"
DEVELOPER_METRIC = "coding_agent.developer_session_cleanup.reaper"
APPROVAL_OUTCOMES = ["expired-requeued","idempotent-replay","split-state-repaired","conflict","integrity-error","sweep-error"]
RETENTION_OUTCOMES = ["deleted","already-missing","retry-scheduled","manual-recovery","claim-conflict","integrity-error","sweep-error"]
DEVELOPER_OUTCOMES = ["claim-lost", "deleted", "exhausted", "retry", "invalid", "invalid-quarantine", "quarantine-disappeared", "reconciled", "quarantine-reconcile-failed", "stale-recovery-metadata-failed", "stale-prepared-delete-failed", "stale-claim-race", "stale-claim-transition-failed", "claim-race", "claim-move-failed", "settlement-conflict", "settlement-prepare-failed", "settlement-publish-failed", "settlement-destination-read-failed", "settlement-move-failed", "settlement-timestamp-refresh-failed", "settlement-claim-lost", "pending-record-read-race", "pending-record-read-failed", "stale-claim-read-race", "stale-claim-read-failed", "stale-destination-read-race", "stale-destination-read-failed", "pending-scan-enumeration-failed", "administrative-scan-enumeration-failed", "administrative-scan-cursor-read-failed", "administrative-scan-cursor-write-failed", "scan-cursor-read-failed", "scan-cursor-write-failed", "corrupt-move-failed", "corrupt", "corrupt-claim", "reaper-lease-unavailable", "sweep-error"]
SQL_ERRORS = [51220,51221,51222,51223,51224,51225,51226,51227]
RUNBOOK = "docs/operations-runbook.md#64-authoritative-reaper-outcome-failures"
FORBIDDEN = {"retention","approval","operation","job","run","workspace","repository","branch","tenant","endpoint","sql.text","exception.message","message"}

def fail(message: str) -> None: raise ValueError(message)
def read(root: Path, relative: str) -> str:
    path=root/relative
    if not path.is_file(): fail(f"required reaper observability file is missing: {relative}")
    return path.read_text(encoding="utf-8")
def exact(value: Any, expected: Any, context: str) -> None:
    if value != expected: fail(f"{context} must equal {expected!r}; observed {value!r}.")
def keys(value: dict[str,Any], expected: set[str], context: str) -> None:
    if set(value) != expected: fail(f"{context} keys must be exact; observed {sorted(value)}.")
def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source: fail(f"{context} must contain {fragment!r}.")

def validate_immediate_cleanup_isolation(diagnostics: str) -> None:
    # A deliberately exact local source contract complements runtime listener/SDK tests.
    # Whitespace-only edits are allowed; callback dispatch, dynamic series or destructive reads are not.
    def checked_slice(start: str, end: str, expected: str, context: str) -> None:
        if diagnostics.count(start) != 1 or diagnostics.count(end) != 1:
            fail(f"{context} requires unique source boundaries.")
        first=diagnostics.index(start); last=diagnostics.index(end,first)
        exact(" ".join(diagnostics[first:last].split())," ".join(expected.split()),context)

    checked_slice(
        "private static readonly ObservableCounter<long> DeveloperSessionCleanupAttempts",
        "private static readonly ObservableCounter<long> DeveloperSessionCleanupReaper",
        """private static readonly ObservableCounter<long> DeveloperSessionCleanupAttempts =
        Meter.CreateObservableCounter<long>(
            DeveloperSessionCleanupAttemptMetricName,
            ObserveDeveloperSessionCleanupAttempts,
            "{attempt}",
            "Process-lifetime immediate workspace deletion attempts, collected without invoking listeners during cleanup.");
    private static readonly ObservableCounter<long> DeveloperSessionCleanupQuarantined =
        Meter.CreateObservableCounter<long>(
            DeveloperSessionCleanupQuarantinedMetricName,
            ObserveDeveloperSessionCleanupQuarantined,
            "{custody}",
            "Process-lifetime durable cleanup custody registrations, collected without invoking listeners during handoff.");""",
        "immediate cleanup observable instrument contract",
    )
    checked_slice(
        "public static bool TryRecordDeveloperSessionCleanupAttempt(",
        "public static bool TryRecordDeveloperSessionCleanupReaperOutcome(",
        """public static bool TryRecordDeveloperSessionCleanupAttempt(string outcome) => outcome switch
    {
        "deleted" => TryAdjustNonNegative(ref _developerSessionCleanupDeleted, 1),
        "retry" => TryAdjustNonNegative(ref _developerSessionCleanupRetry, 1),
        _ => false
    };

    public static bool TryRecordDeveloperSessionCleanupQuarantined(bool renamed) => renamed
        ? TryAdjustNonNegative(ref _developerSessionCleanupQuarantinedRenamed, 1)
        : TryAdjustNonNegative(ref _developerSessionCleanupQuarantinedOriginal, 1);

    private static Measurement<long>[] ObserveDeveloperSessionCleanupAttempts() =>
    [
        new(Volatile.Read(ref _developerSessionCleanupDeleted),
            new KeyValuePair<string, object?>("outcome", "deleted")),
        new(Volatile.Read(ref _developerSessionCleanupRetry),
            new KeyValuePair<string, object?>("outcome", "retry"))
    ];

    private static Measurement<long>[] ObserveDeveloperSessionCleanupQuarantined() =>
    [
        new(Volatile.Read(ref _developerSessionCleanupQuarantinedOriginal),
            new KeyValuePair<string, object?>("renamed", false)),
        new(Volatile.Read(ref _developerSessionCleanupQuarantinedRenamed),
            new KeyValuePair<string, object?>("renamed", true))
    ];

    // Recording must not invoke measurement callbacks while cleanup owns record gates or fenced claims.
""",
        "immediate cleanup atomic recorder and typed read-only collection contract",
    )

def lifecycle_body(source: str, method: str, context: str) -> str:
    marker=f"    public async Task {method}("
    if source.count(marker) != 1:
        fail(f"{context} requires exactly one lifecycle method.")
    body=source.split(marker,1)[1]
    if "\n    }\n" not in body:
        fail(f"{context} lifecycle method boundary is missing.")
    return body.split("\n    }\n",1)[0]

def cleanup_field_name(kind: str, outcome: str) -> str:
    return "_developerSessionCleanup" + kind + "".join(part.title() for part in outcome.split("-"))

def validate_reaper_custody_isolation(diagnostics: str) -> None:
    # Fixed source contract complements runtime blocking, cumulative and SDK regressions.
    dimensions = (
        ("Reaper", "ReaperOutcome", DEVELOPER_OUTCOMES, "{outcome}"),
        ("CustodyIntegrity", "CustodyIntegrity", ["legacy-read", "checksum-invalid", "unsupported-schema"], "{record}"),
    )
    def checked_slice(start: str, end: str, expected: str, context: str) -> None:
        if diagnostics.count(start) != 1 or diagnostics.count(end) != 1:
            fail(f"{context} requires unique source boundaries.")
        first=diagnostics.index(start); last=diagnostics.index(end,first)
        exact(" ".join(diagnostics[first:last].split())," ".join(expected.split()),context)

    fields="".join(f"private static long {cleanup_field_name(kind,outcome)};\n"
        for kind,_,outcomes,_ in dimensions for outcome in outcomes)
    checked_slice("private static long _developerSessionCleanupReaperClaimLost;",
        "public static readonly ObservableGauge<long> WorkerActiveJobs",fields,
        "reaper custody fixed zero-initialized atomic fields")
    declarations=""
    methods=""
    collectors=""
    for kind,method,outcomes,unit in dimensions:
        declarations+=f'''private static readonly ObservableCounter<long> DeveloperSessionCleanup{kind} =
            Meter.CreateObservableCounter<long>( DeveloperSessionCleanup{kind}MetricName,
            ObserveDeveloperSessionCleanup{kind}, "{unit}",
            "Process-lifetime cleanup {kind} outcomes, collected without invoking listeners during custody processing.");
'''
        methods+=f"public static bool TryRecordDeveloperSessionCleanup{method}(string outcome) => outcome switch\n{{\n"
        methods+="".join(f'"{outcome}" => TryAdjustNonNegative(ref {cleanup_field_name(kind,outcome)}, 1),\n' for outcome in outcomes)
        methods+="_ => false\n};\n"
        collectors+=f"private static Measurement<long>[] ObserveDeveloperSessionCleanup{kind}() =>\n[\n"
        collectors+=",\n".join(f'new(Volatile.Read(ref {cleanup_field_name(kind,outcome)}), new KeyValuePair<string, object?>("outcome", "{outcome}"))' for outcome in outcomes)
        collectors+="\n];\n"
    checked_slice("private static readonly ObservableCounter<long> DeveloperSessionCleanupReaper",
        "private static readonly Counter<long> CommandApprovalExpiryReaper",declarations,
        "reaper custody observable identity contract")
    checked_slice("public static bool TryRecordDeveloperSessionCleanupReaperOutcome",
        "public static bool TryRecordCommandReconciliation",methods+collectors,
        "reaper custody atomic recorder and read-only collection contract")

def validate(root: Path) -> None:
    policy=json.loads(read(root,POLICY_PATH))
    keys(policy,{"schema","policyId","reviewedAsOf","scope","pipeline","dimensions","instruments","alerts","interpretationConstraints"},"policy")
    exact(policy["schema"],"coding-agent-reaper-outcome-observability-policy/v1","schema")
    exact(policy["policyId"],"authoritative-reaper-outcomes","policy id")
    exact(policy["reviewedAsOf"],"2026-09-01","review date")
    exact(policy["scope"],{"meterName":"CodingAgent","meterVersion":"1.0.0","processRoles":["Worker"]},"scope")
    exact(policy["pipeline"],{"transport":"otlp-grpc-mtls","metricExportIntervalSeconds":60,"metricTemporality":"Cumulative","maximumTelemetrySilenceSeconds":180,"silenceDisposition":"not-healthy"},"pipeline")
    exact(policy["dimensions"],{"commandApprovalExpiryOutcome":APPROVAL_OUTCOMES,"commandApprovalSqlErrorNumber":SQL_ERRORS,"commitRetentionOutcome":RETENTION_OUTCOMES,"developerSessionCleanupReaperOutcome":DEVELOPER_OUTCOMES},"dimensions")
    instruments=policy["instruments"]
    if not isinstance(instruments,list) or len(instruments)!=3: fail("instruments must contain exactly three entries.")
    by_name={item.get("name"):item for item in instruments if isinstance(item,dict)}
    exact(set(by_name),{APPROVAL_METRIC,RETENTION_METRIC,DEVELOPER_METRIC},"instrument identities")
    exact(by_name[APPROVAL_METRIC]["allowedAttributes"],["outcome","sql.error_number"],"command-approval attributes")
    exact(by_name[RETENTION_METRIC]["allowedAttributes"],["outcome"],"commit-retention attributes")
    exact(by_name[DEVELOPER_METRIC]["allowedAttributes"],["outcome"],"developer-session cleanup attributes")
    for item in instruments:
        keys(item,{"name","kind","unit","allowedAttributes","attributeRules","semantics"},f"instrument {item.get('name')}")
        exact(item["kind"],"counter",f"{item['name']} kind")
        exact(item["unit"],"{outcome}",f"{item['name']} unit")
        if any(attribute.lower() in FORBIDDEN for attribute in item["allowedAttributes"]): fail("instrument permits a forbidden dynamic attribute.")
    expected_alerts=[("command-approval-expiry-integrity-error",APPROVAL_METRIC,"integrity-error"),("command-approval-expiry-sweep-error",APPROVAL_METRIC,"sweep-error"),("commit-retention-manual-recovery",RETENTION_METRIC,"manual-recovery"),("commit-retention-integrity-error",RETENTION_METRIC,"integrity-error"),("commit-retention-sweep-error",RETENTION_METRIC,"sweep-error")]
    alerts=policy["alerts"]
    if not isinstance(alerts,list) or len(alerts)!=len(expected_alerts): fail("alerts must contain the exact five critical failure alerts.")
    for alert,(identity,instrument,outcome) in zip(alerts,expected_alerts,strict=True):
        exact(alert,{"id":identity,"severity":"critical","instrument":instrument,"match":{"outcome":outcome},"condition":"increase-greater-than-zero","evaluationWindowSeconds":120,"onMissingTelemetry":"not-healthy","runbook":RUNBOOK},f"alert {identity}")
    constraints=policy["interpretationConstraints"]
    if not isinstance(constraints,list) or len(constraints)!=5 or not all(isinstance(x,str) and x for x in constraints): fail("interpretation constraints must contain five non-empty strings.")

    diagnostics=read(root,DIAGNOSTICS_PATH)
    for fragment in ("TryRecordCommandApprovalExpiryReaperOutcome","TryRecordCommitRetentionReaperOutcome","simulated hostile reaper metric listener"):
        require(diagnostics if fragment != "simulated hostile reaper metric listener" else read(root,OBSERVABILITY_TEST_PATH),fragment,"failure-isolated diagnostics contract")
    developer_reaper_wrapper=diagnostics.split(
        "public static bool TryRecordDeveloperSessionCleanupReaperOutcome",1
    )[1].split(
        "public static bool TryRecordDeveloperSessionCleanupCustodyIntegrity",1
    )[0]
    for outcome in DEVELOPER_OUTCOMES:
        require(
            developer_reaper_wrapper,
            f'"{outcome}" => TryAdjustNonNegative(ref {cleanup_field_name("Reaper",outcome)}, 1)',
            "developer-session cleanup reaper outcome allowlist",
        )
    approval=read(root,APPROVAL_REAPER_PATH)
    retention=read(root,RETENTION_REAPER_PATH)
    developer_cleanup=read(root,DEVELOPER_CLEANUP_PATH)
    developer_reaper=read(root,DEVELOPER_REAPER_PATH)
    for fragment in (
        "public const string DeveloperSessionCleanupAttemptMetricName",
        "public const string DeveloperSessionCleanupQuarantinedMetricName",
        "public const string DeveloperSessionCleanupReaperMetricName",
        "public const string DeveloperSessionCleanupCustodyIntegrityMetricName",
        "private static readonly ObservableCounter<long> DeveloperSessionCleanupAttempts",
        "private static readonly ObservableCounter<long> DeveloperSessionCleanupQuarantined",
        "private static readonly ObservableCounter<long> DeveloperSessionCleanupReaper",
        "private static readonly ObservableCounter<long> DeveloperSessionCleanupCustodyIntegrity",
        "TryRecordDeveloperSessionCleanupAttempt",
        "TryRecordDeveloperSessionCleanupQuarantined",
        "TryRecordDeveloperSessionCleanupReaperOutcome",
        "TryRecordDeveloperSessionCleanupCustodyIntegrity",
    ):
        require(diagnostics,fragment,"developer-session cleanup failure-isolated diagnostics contract")
    validate_immediate_cleanup_isolation(diagnostics)
    validate_reaper_custody_isolation(diagnostics)
    require(approval,"TryRecordCommandApprovalExpiryReaperOutcome(outcome, sqlErrorNumber)","command-approval reaper")
    require(retention,"TryRecordCommitRetentionReaperOutcome(outcome)","commit-retention reaper")
    if "AgentDiagnostics.CommandApprovalExpiryReaper.Add" in approval or "AgentDiagnostics.CommitRetentionReaper.Add" in retention: fail("reaper call sites must not bypass failure-isolated telemetry wrappers.")
    developer_sources=developer_cleanup+"\n"+developer_reaper
    for instrument in ("Attempts","Quarantined","Reaper","CustodyIntegrity"):
        if f"AgentDiagnostics.DeveloperSessionCleanup{instrument}.Add" in developer_sources:
            fail("developer-session cleanup call sites must not bypass failure-isolated telemetry wrappers.")
    for fragment in (
        'TryRecordDeveloperSessionCleanupAttempt("deleted")',
        'TryRecordDeveloperSessionCleanupAttempt("retry")',
        "TryRecordDeveloperSessionCleanupQuarantined(quarantined)",
        "TryRecordDeveloperSessionCleanupReaperOutcome",
        "TryRecordDeveloperSessionCleanupCustodyIntegrity(outcome)",
    ):
        require(developer_sources,fragment,"developer-session cleanup wrapper call sites")
    require(read(root,APPROVAL_TEST_PATH),"HostileMetricListenerCannotStopRemainingCandidates","command-approval hostile-listener regression")
    retention_test=read(root,RETENTION_TEST_PATH)
    for fragment in (
        "HostileMetricListenerCannotStopLaterCandidatesOrAlterDurableResults",
        "simulated hostile retained-reference reaper listener",
        "RetainedGitReferenceSweepResult(3, 0, 3, 0, 0, 0, 0)",
        "Assert.Equal(3, fixture.Store.ClaimInvocations.Count)",
    ):
        require(retention_test,fragment,"commit-retention hostile-listener batch-continuation regression")
    developer_test=read(root,DEVELOPER_TEST_PATH)
    for fragment in (
        "CleanupAsync_HostileAttemptMetricObserverCannotReplaceSuccessfulDelete",
        "CleanupAsync_HostileQuarantineMetricObserverCannotReplaceDurableCustody",
        "ReapAsync_HostileReaperMetricObserverCannotStopLaterCandidatesOrAlterDurableResults",
        "ReapAsync_HostileCustodyIntegrityMetricObserverCannotReplaceDispositionOrStopLaterCandidate",
        "simulated hostile developer-session cleanup metric listener",
        "DeveloperSessionCleanupSweepResult(0, 3, 0, 0)",
        'expected["deleted"] += 3',
        "AssertReaperTotalsEqual(expected, CollectReaperTotals(false))",
    ):
        require(developer_test,fragment,"developer-session cleanup hostile-listener batch-continuation regression")
    for fragment in (
        "CleanupAsync_BlockingObserverCannotDelayDeletionOrCustodyHandoff",
        "Assert.False(releaseObserver.IsSet)",
        "await CreateSut().ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))",
        "CleanupCounter_PreservesObservableIdentityAndExactlyTwoTypedSeries",
        "CleanupCounter_ConcurrentRecordingAndRepeatedCollectionPreserveTypedTotals",
        "CleanupCounter_RecordsWithoutListenerAndPreservesTypedTotalsAcrossReconnect",
        "CleanupCounter_UnknownAttemptCannotAlterAnySeries",
    ):
        context="immediate cleanup observer lifecycle regression"
        source=lifecycle_body(developer_test,"CleanupAsync_BlockingObserverCannotDelayDeletionOrCustodyHandoff",context) if fragment.startswith(("Assert.","await ")) else developer_test
        require(source,fragment,context)
    sdk_test=read(root,DEVELOPER_SDK_TEST_PATH)
    for fragment in (
        "CleanupCounter_OpenTelemetrySdkExportsTwoTypedCumulativeLongSumSeries",
        "Assert.IsType<bool>(tag.Value)",
        "MetricReaderTemporalityPreference.Cumulative",
        "AggregationTemporality.Cumulative",
        "Assert.Equal(expected[dimension], point.Value)",
    ):
        require(sdk_test,fragment,"immediate cleanup typed cumulative SDK regression")
    for fragment in (
        "ReapAsync_BlockingObserverCannotDelayDispositionCandidatesOrRelease",
        "Assert.DoesNotContain(first.WorkspacePath, deletedPaths)",
        "Assert.Equal(invalid ? 1 : 0, status.CorruptRecords)",
        "await sut.ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))",
        "var recovered = await CreateSut().ReapAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2))",
        "Assert.False(releaseObserver.IsSet)",
        "ReaperCounter_ConcurrentRecordingAndCollectionPreserveAllSeries",
        "ReaperCounter_AllOutcomesRecordedWithoutListenerSurviveReconnect",
        "ReaperCounter_EveryRecorderRemainsIndependentOfHostileCollection",
        "ReaperCounter_UnknownOutcomeCannotAlterAnySeries",
    ):
        context="reaper custody observer lifecycle regression"
        source=lifecycle_body(developer_test,"ReapAsync_BlockingObserverCannotDelayDispositionCandidatesOrRelease",context) if fragment.startswith(("Assert.","await ","var recovered")) else developer_test
        require(source,fragment,context)
    for fragment in (
        "ReaperCounter_OpenTelemetrySdkExportsAllFiniteCumulativeLongSumSeries",
        "Assert.Equal(dimensions.Length, snapshot.Points.Count)",
        "AgentDiagnostics.TryRecordDeveloperSessionCleanupCustodyIntegrity(dimensions[index])",
        "AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome(dimensions[index])",
    ):
        require(sdk_test,fragment,"reaper custody cumulative SDK regression")
    for relative in (README_PATH,RUNBOOK_PATH,DEPLOYMENT_PATH):
        source=read(root,relative)
        require(source,"reaper-outcome-alert-policy.json",relative)
        require(source,"live production acceptance pending",relative)
    require(read(root,RUNBOOK_PATH),"## 64. Authoritative reaper outcome failures","operations runbook")
    for workflow in WORKFLOWS: require(read(root,workflow),COMMAND,workflow)

def main() -> int:
    parser=argparse.ArgumentParser(description=__doc__); parser.add_argument("repository_root",nargs="?",default="."); args=parser.parse_args()
    try: validate(Path(args.repository_root).resolve())
    except (OSError,ValueError,json.JSONDecodeError) as error:
        print(f"Reaper outcome observability policy contract failed: {error}",file=__import__('sys').stderr); return 1
    print("Reaper outcome observability policy contract passed."); return 0
if __name__ == "__main__": raise SystemExit(main())
