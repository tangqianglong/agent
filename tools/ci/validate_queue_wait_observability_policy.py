#!/usr/bin/env python3
"""Fail-closed contract for queue-wait telemetry and pre-execution admission safety."""
from __future__ import annotations
import argparse,json,sys
from pathlib import Path
from typing import Any
POLICY_PATH="deploy/observability/queue-wait-alert-policy.json"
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
COMMAND="python3 tools/ci/validate_queue_wait_observability_policy.py ."
RUNBOOK="docs/operations-runbook.md#69-queue-wait-telemetry-and-pre-execution-admission-safety"
def fail(message:str)->None: raise ValueError(message)
def read(root:Path,relative:str)->str: return (root/relative).read_text(encoding="utf-8")
def equal(actual:Any,expected:Any,label:str)->None:
 if actual!=expected: fail(f"{label} mismatch: expected {expected!r}, got {actual!r}")
def exact_keys(value:dict[str,Any],expected:set[str],label:str)->None:
 if set(value)!=expected: fail(f"{label} keys mismatch")
def require(source:str,fragment:str,label:str)->None:
 if fragment not in source: fail(f"{label} missing {fragment!r}")
def validate(root:Path)->None:
 p=json.loads(read(root,POLICY_PATH));exact_keys(p,{"schema","policyId","reviewedAsOf","scope","pipeline","leaseAllowlist","instruments","alerts","interpretationConstraints"},"policy")
 equal((p["schema"],p["policyId"],p["reviewedAsOf"]),("coding-agent-queue-wait-observability-policy/v1","queue-wait","2026-09-01"),"identity")
 equal(p["scope"],{"meterName":"CodingAgent","meterVersion":"1.0.0","processRoles":["Worker"]},"scope")
 equal(p["pipeline"],{"transport":"otlp-grpc-mtls","metricExportIntervalSeconds":60,"metricTemporality":"Cumulative","backendMetricNameMappingRequired":True,"maximumTelemetrySilenceSeconds":180,"silenceDisposition":"not-healthy"},"pipeline")
 equal(p["leaseAllowlist"],[False,True],"lease allowlist")
 equal(len(p["instruments"]),1,"instrument count");item=p["instruments"][0]
 exact_keys(item,{"name","kind","unit","allowedAttributes","semantics"},"queue-wait instrument")
 equal((item["name"],item["kind"],item["unit"]),("coding_agent.queue.wait","histogram","ms"),"queue-wait identity")
 equal(item["allowedAttributes"],["lease"],"queue-wait attributes");require(item["semantics"],"observation only","queue-wait semantics")
 alerts=p["alerts"];equal(len(alerts),2,"alert count")
 wants=[("queue-wait-latency-warning","warning","queue-wait-p95-greater-than-300000ms",300),("queue-wait-latency-critical","critical","queue-wait-p99-greater-than-900000ms",900)]
 for alert,want in zip(alerts,wants,strict=True):
  exact_keys(alert,{"id","severity","condition","evaluationWindowSeconds","onMissingTelemetry","runbook"},f"alert {want[0]}")
  equal((alert["id"],alert["severity"],alert["condition"],alert["evaluationWindowSeconds"]),want,f"alert {want[0]}");equal(alert["onMissingTelemetry"],"not-healthy",f"alert {want[0]} missing telemetry");equal(alert["runbook"],RUNBOOK,f"alert {want[0]} runbook")
 joined=" ".join(p["interpretationConstraints"]);equal(len(p["interpretationConstraints"]),6,"constraint count")
 for phrase in ("Admission-slot ownership","hostile observer","SlotHeld","boolean lease","free-form attributes","non-finite","pipeline heartbeat","exact cumulative OTLP"): require(joined,phrase,"constraints")
 d=read(root,DIAGNOSTICS_PATH)
 for fragment in ('public const string QueueWaitDurationMetricName =','private static readonly Histogram<double> QueueWaitMilliseconds =','Meter.CreateHistogram<double>(QueueWaitDurationMetricName, "ms")','public static bool TryRecordQueueWait('): require(d,fragment,"failure-isolated queue-wait diagnostics")
 equal(d.count('QueueWaitMilliseconds.Record('),1,"queue-wait publication boundary")
 wrapper=d[d.index('public static bool TryRecordQueueWait('):d.index('public static bool TryRecordJobRunCompletion(')]
 for forbidden in ('"job"','"tenant"','"principal"','"worker"','"lease_owner"','"fencing"','"exception"','"message"'): 
  if forbidden in wrapper: fail(f"queue-wait wrapper contains forbidden attribute {forbidden}")
 for fragment in ('double elapsedMilliseconds','bool hasLease','double.IsFinite(elapsedMilliseconds)','elapsedMilliseconds < 0','new KeyValuePair<string, object?>("lease", hasLease)','observer fails synchronously before worker settlement begins','catch'): require(wrapper,fragment,"queue-wait failure containment")
 m=read(root,MANAGER_PATH)
 if 'AgentDiagnostics.QueueWaitMilliseconds' in m: fail("manager bypasses queue-wait wrapper")
 equal(m.count('AgentDiagnostics.TryRecordQueueWait('),1,"manager queue-wait wrapper call")
 execution=m[m.index('private async Task ExecuteManagedJobAsync('):m.index('private async Task<PreparedRunExecution?> PrepareRunExecutionContextAsync(')]
 require(execution,'AgentDiagnostics.TryRecordQueueWait(','managed execution queue-wait publication')
 if not execution.index('using var activeExecution = TryBeginWorkerExecution("run");') < execution.index('AgentDiagnostics.TryRecordQueueWait(') < execution.index('var shouldRun = false;'): fail("queue-wait publication placement drifted")
 t=read(root,TEST_PATH)
 test_name='QueueWaitTelemetry_HostileObserverCannotLeakAdmissionWhenClaimNoLongerRunnable'
 require(t,test_name,"queue-wait hostile-listener regression")
 queue_test=t[t.index(test_name):t.index('public void QueueWaitWrapper_RejectsInvalidElapsedValuesWithoutPublishing')]
 for fragment in ('simulated hostile queue-wait observer','Assert.Equal("lease", tags[0].Key)','Assert.True(observedLease)','Assert.Equal(0, GetIntField(state, "SlotHeld"))','Assert.Equal(1, admission.CurrentCount)','Assert.True(admission.Wait(0))','await InvokeManagedExecutionAsync(manager, state)'): require(queue_test,fragment,"queue-wait hostile-listener regression")
 require(queue_test,'Assert.Equal(1, admission.CurrentCount);\n        Assert.True(admission.Wait(0));\n        admission.Release();',"queue-wait capacity reacquisition")
 invalid_method=t.index('public void QueueWaitWrapper_RejectsInvalidElapsedValuesWithoutPublishing')
 invalid_test=t[t.rindex('[Theory]',0,invalid_method):t.index('public void TerminalSettlement_HostileObserversCannotLeakAdmissionCapacityOrSuppressSiblingMetric')]
 for fragment in ('double.NaN','double.PositiveInfinity','double.NegativeInfinity','-0.001','Assert.False(AgentDiagnostics.TryRecordQueueWait(elapsedMilliseconds, hasLease: true))'): require(invalid_test,fragment,"queue-wait invalid-input regression")
 require(read(root,COLLECTION_PATH),"DisableParallelization = true","telemetry collection")
 for path in (OBSERVABILITY_README_PATH,ROOT_README_PATH,RUNBOOK_PATH,DEPLOYMENT_PATH,REFERENCE_REVIEW_PATH): require(read(root,path),"queue-wait-alert-policy.json",path)
 for workflow in WORKFLOWS: equal(read(root,workflow).count(COMMAND),1,workflow)
def main()->int:
 parser=argparse.ArgumentParser();parser.add_argument("root",nargs="?",default=".");args=parser.parse_args()
 try:validate(Path(args.root).resolve())
 except (OSError,json.JSONDecodeError,ValueError) as exc: print(f"queue-wait observability policy validation failed: {exc}",file=sys.stderr);return 1
 print("queue-wait observability policy validation passed");return 0
if __name__=="__main__":raise SystemExit(main())
