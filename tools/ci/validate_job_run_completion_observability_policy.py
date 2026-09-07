#!/usr/bin/env python3
"""Fail-closed contract for terminal job-run metrics and admission-capacity settlement."""
from __future__ import annotations
import argparse,json,sys
from pathlib import Path
from typing import Any
POLICY_PATH="deploy/observability/job-run-completion-alert-policy.json"
DIAGNOSTICS_PATH="src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
MANAGER_PATH="src/CodingAgent.Api/Jobs/AgentJobManager.cs"
TEST_PATH="tests/CodingAgent.IntegrationTests/JobRunCompletionTelemetryTests.cs"
COLLECTION_PATH="tests/CodingAgent.IntegrationTests/JobRunCompletionTelemetryCollection.cs"
OBSERVABILITY_README_PATH="deploy/observability/README.md"
ROOT_README_PATH="README.md"
RUNBOOK_PATH="docs/operations-runbook.md"
DEPLOYMENT_PATH="docs/production-deployment.md"
REFERENCE_REVIEW_PATH="docs/production-agent-reference-review.md"
WORKFLOWS=(".github/workflows/production-ci.yml",".github/workflows/release-image.yml")
COMMAND="python3 tools/ci/validate_job_run_completion_observability_policy.py ."
RUNBOOK="docs/operations-runbook.md#68-job-run-terminal-telemetry-and-admission-capacity"
STATUSES=["Queued","Running","AwaitingApproval","Succeeded","Failed","Cancelled","ApprovalIntegrating","Rejecting"]
def fail(message:str)->None: raise ValueError(message)
def read(root:Path,relative:str)->str: return (root/relative).read_text(encoding="utf-8")
def equal(actual:Any,expected:Any,label:str)->None:
 if actual!=expected: fail(f"{label} mismatch: expected {expected!r}, got {actual!r}")
def exact_keys(value:dict[str,Any],expected:set[str],label:str)->None:
 if set(value)!=expected: fail(f"{label} keys mismatch")
def require(source:str,fragment:str,label:str)->None:
 if fragment not in source: fail(f"{label} missing {fragment!r}")
def validate(root:Path)->None:
 p=json.loads(read(root,POLICY_PATH));exact_keys(p,{"schema","policyId","reviewedAsOf","scope","pipeline","statusAllowlist","instruments","alerts","interpretationConstraints"},"policy")
 equal((p["schema"],p["policyId"],p["reviewedAsOf"]),("coding-agent-job-run-completion-observability-policy/v1","job-run-completion","2026-09-01"),"identity")
 equal(p["scope"],{"meterName":"CodingAgent","meterVersion":"1.0.0","processRoles":["Worker"]},"scope")
 equal(p["pipeline"],{"transport":"otlp-grpc-mtls","metricExportIntervalSeconds":60,"metricTemporality":"Cumulative","backendMetricNameMappingRequired":True,"maximumTelemetrySilenceSeconds":180,"silenceDisposition":"not-healthy"},"pipeline")
 equal(p["statusAllowlist"],STATUSES,"status allowlist")
 expected=[("coding_agent.job_runs.completed","counter",None),("coding_agent.job_run.duration","histogram","ms")]
 equal(len(p["instruments"]),2,"instrument count")
 for item,want in zip(p["instruments"],expected,strict=True):
  exact_keys(item,{"name","kind","unit","allowedAttributes","semantics"},f"instrument {want[0]}")
  equal((item["name"],item["kind"],item["unit"]),want,f"instrument {want[0]} identity");equal(item["allowedAttributes"],["status"],f"instrument {want[0]} attributes");require(item["semantics"],"observation only",f"instrument {want[0]} semantics")
 alerts=p["alerts"];equal(len(alerts),2,"alert count")
 wants=[("job-run-failure-observed","warning","completed-increase-with-status-failed-greater-than-zero",300),("job-run-duration-critical","critical","duration-p99-greater-than-1800000ms",900)]
 for alert,want in zip(alerts,wants,strict=True):
  exact_keys(alert,{"id","severity","condition","evaluationWindowSeconds","onMissingTelemetry","runbook"},f"alert {want[0]}")
  equal((alert["id"],alert["severity"],alert["condition"],alert["evaluationWindowSeconds"]),want,f"alert {want[0]}");equal(alert["onMissingTelemetry"],"not-healthy",f"alert {want[0]} missing telemetry");equal(alert["runbook"],RUNBOOK,f"alert {want[0]} runbook")
 joined=" ".join(p["interpretationConstraints"]);equal(len(p["interpretationConstraints"]),6,"constraint count")
 for phrase in ("Admission-slot release","hostile observer","sibling metric","free-form attributes","non-finite","pipeline heartbeat","exact cumulative OTLP"): require(joined,phrase,"constraints")
 d=read(root,DIAGNOSTICS_PATH)
 for fragment in ('public const string JobRunsCompletedMetricName =','public const string JobRunDurationMetricName =','private static readonly Counter<long> JobRunsCompleted =','private static readonly Histogram<double> JobRunMilliseconds =','public static bool TryRecordJobRunCompletion(','AgentJobStatus status','double.IsFinite(elapsedMilliseconds)','elapsedMilliseconds < 0') : require(d,fragment,"failure-isolated job-run diagnostics")
 for status in STATUSES: require(d,f'AgentJobStatus.{status} => "{status}"',"fixed status mapping")
 equal(d.count('JobRunMilliseconds.Record('),1,"duration publication boundary");equal(d.count('JobRunsCompleted.Add('),1,"completion publication boundary")
 m=read(root,MANAGER_PATH)
 if 'AgentDiagnostics.JobRunMilliseconds' in m or 'AgentDiagnostics.JobRunsCompleted' in m: fail("manager bypasses job-run completion wrapper")
 equal(m.count('CompleteJobRunAndReleaseAdmission(state, runStarted, activity);'),1,"terminal settlement helper call")
 helper=m[m.index('private void CompleteJobRunAndReleaseAdmission('):m.index('private static DurableLlmRunBudget CaptureDurableLlmRunBudget(')]
 for fragment in ('ReleaseAdmissionSlot(state);','activity?.SetTag','AgentDiagnostics.TryRecordJobRunCompletion(finalStatus, elapsedMilliseconds);'): require(helper,fragment,"terminal settlement helper")
 if not helper.index('ReleaseAdmissionSlot(state);') < helper.index('activity?.SetTag') < helper.index('AgentDiagnostics.TryRecordJobRunCompletion'): fail("admission release must precede observer-facing telemetry")
 t=read(root,TEST_PATH)
 test_name='TerminalSettlement_HostileObserversCannotLeakAdmissionCapacityOrSuppressSiblingMetric'
 require(t,test_name,"hostile-listener regression")
 terminal_test=t[t.index(test_name):t.index('public void CompletionWrapper_RejectsInvalidElapsedValuesWithoutPublishing')]
 for fragment in ('simulated hostile duration observer','simulated hostile completion observer','Assert.Equal(0, GetIntField(state, "SlotHeld"))','Assert.Equal(1, admission.CurrentCount)','Assert.True(admission.Wait(0))','Assert.Equal(1, Volatile.Read(ref durationObservations))','Assert.Equal(1, Volatile.Read(ref completionObservations))'): require(terminal_test,fragment,"hostile-listener regression")
 for fragment in ('CompletionWrapper_RejectsUnknownStatusWithoutPublishing','double.PositiveInfinity'): require(t,fragment,"completion wrapper regression")
 require(read(root,COLLECTION_PATH),"DisableParallelization = true","telemetry collection")
 for path in (OBSERVABILITY_README_PATH,ROOT_README_PATH,RUNBOOK_PATH,DEPLOYMENT_PATH,REFERENCE_REVIEW_PATH): require(read(root,path),"job-run-completion-alert-policy.json",path)
 for workflow in WORKFLOWS: equal(read(root,workflow).count(COMMAND),1,workflow)
def main()->int:
 parser=argparse.ArgumentParser();parser.add_argument("root",nargs="?",default=".");args=parser.parse_args()
 try:validate(Path(args.root).resolve())
 except (OSError,json.JSONDecodeError,ValueError) as exc: print(f"job-run completion observability policy validation failed: {exc}",file=sys.stderr);return 1
 print("job-run completion observability policy validation passed");return 0
if __name__=="__main__":raise SystemExit(main())
