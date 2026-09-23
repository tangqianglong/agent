#!/usr/bin/env python3
"""Fail-closed contract for durable lease-loss telemetry and authority convergence."""
from __future__ import annotations
import argparse,json,sys
from pathlib import Path
from typing import Any
POLICY_PATH="deploy/observability/durable-lease-loss-alert-policy.json"
DIAGNOSTICS_PATH="src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
MANAGER_PATH="src/CodingAgent.Api/Jobs/AgentJobManager.cs"
TEST_PATH="tests/CodingAgent.IntegrationTests/DurableLeaseLossTelemetryTests.cs"
COLLECTION_PATH="tests/CodingAgent.IntegrationTests/DurableLeaseLossTelemetryCollection.cs"
OBSERVABILITY_README_PATH="deploy/observability/README.md"
ROOT_README_PATH="README.md"
RUNBOOK_PATH="docs/operations-runbook.md"
DEPLOYMENT_PATH="docs/production-deployment.md"
REFERENCE_REVIEW_PATH="docs/production-agent-reference-review.md"
WORKFLOWS=(".github/workflows/production-ci.yml",".github/workflows/release-image.yml")
COMMAND="python3 tools/ci/validate_durable_lease_loss_observability_policy.py ."
RUNBOOK="docs/operations-runbook.md#67-durable-lease-loss-authority-convergence"

def fail(message:str)->None: raise ValueError(message)
def read(root:Path,relative:str)->str: return (root/relative).read_text(encoding="utf-8")
def equal(actual:Any,expected:Any,label:str)->None:
 if actual!=expected: fail(f"{label} mismatch: expected {expected!r}, got {actual!r}")
def exact_keys(value:dict[str,Any],expected:set[str],label:str)->None:
 if set(value)!=expected: fail(f"{label} keys mismatch")
def require(source:str,fragment:str,label:str)->None:
 if fragment not in source: fail(f"{label} missing {fragment!r}")

def validate(root:Path)->None:
 policy=json.loads(read(root,POLICY_PATH))
 exact_keys(policy,{"schema","policyId","reviewedAsOf","scope","pipeline","instrument","correlation","alerts","interpretationConstraints"},"policy")
 equal(policy["schema"],"coding-agent-durable-lease-loss-observability-policy/v1","schema")
 equal(policy["policyId"],"durable-lease-loss","policyId")
 equal(policy["reviewedAsOf"],"2026-09-01","reviewedAsOf")
 equal(policy["scope"],{"meterName":"CodingAgent","meterVersion":"1.0.0","processRoles":["Api","Worker"]},"scope")
 equal(policy["pipeline"],{"transport":"otlp-grpc-mtls","metricExportIntervalSeconds":60,"metricTemporality":"Cumulative","backendMetricNameMappingRequired":True,"maximumTelemetrySilenceSeconds":180,"silenceDisposition":"not-healthy"},"pipeline")
 instrument=policy["instrument"]
 exact_keys(instrument,{"name","kind","unit","allowedAttributes","semantics"},"instrument")
 equal((instrument["name"],instrument["kind"],instrument["unit"],instrument["allowedAttributes"]),("coding_agent.leases.lost","counter","{lease}",[]),"instrument identity")
 require(instrument["semantics"],"never durable authority","instrument semantics")
 correlation=policy["correlation"]
 exact_keys(correlation,{"instrumentName","requiredMatch","purpose"},"correlation")
 equal(correlation["instrumentName"],"coding_agent.job_cache.terminal_evictions","correlation instrument")
 equal(correlation["requiredMatch"],{"reason":"lease-rejected"},"correlation match")
 alerts=policy["alerts"]
 if not isinstance(alerts,list) or len(alerts)!=2: fail("alerts must contain exactly two reviewed entries")
 expected=(("durable-lease-loss-detected","warning","increase-greater-than-zero"),("durable-lease-loss-with-terminal-loser","critical","lease-loss-increase-and-correlated-terminal-eviction-increase-greater-than-zero"))
 for alert,want in zip(alerts,expected,strict=True):
  exact_keys(alert,{"id","severity","condition","evaluationWindowSeconds","onMissingTelemetry","runbook"},f"alert {want[0]}")
  equal((alert["id"],alert["severity"],alert["condition"]),want,f"alert {want[0]}")
  equal(alert["evaluationWindowSeconds"],300,f"alert {want[0]} window")
  equal(alert["onMissingTelemetry"],"not-healthy",f"alert {want[0]} missing telemetry")
  equal(alert["runbook"],RUNBOOK,f"alert {want[0]} runbook")
 constraints=policy["interpretationConstraints"]
 if not isinstance(constraints,list) or len(constraints)!=5: fail("interpretation constraints must contain exactly five entries")
 joined=" ".join(constraints)
 for phrase in ("observer failure","no attributes","pipeline heartbeat","fencing tokens","exact cumulative OTLP"):
  require(joined,phrase,"interpretation constraints")
 diagnostics=read(root,DIAGNOSTICS_PATH)
 require(diagnostics,'public const string LeaseLossMetricName =','lease-loss metric constant')
 require(diagnostics,'"coding_agent.leases.lost";','lease-loss metric constant')
 require(diagnostics,'private static readonly Counter<long> LeaseLosses =','failure-isolated lease-loss diagnostics')
 require(diagnostics,'public static bool TryRecordLeaseLoss()','lease-loss telemetry wrapper')
 require(diagnostics,'LeaseLosses.Add(1);','lease-loss telemetry wrapper')
 require(diagnostics,'in-process telemetry observer fails synchronously','lease-loss telemetry wrapper')
 manager=read(root,MANAGER_PATH)
 if 'AgentDiagnostics.LeaseLosses.Add' in manager: fail("direct lease-loss metric publication bypasses wrapper")
 reviewed_sites=(
  ('AgentDiagnostics.TryRecordLeaseLoss();\n                _logger.LogWarning(exception,\n                    "Approval recovery worker lost lease',"approval recovery lease loss"),
  ('AgentDiagnostics.TryRecordLeaseLoss();\n            activity?.SetStatus(ActivityStatusCode.Error, "lease_lost");',"worker execution lease loss"),
  ('AgentDiagnostics.TryRecordLeaseLoss();\n                TryLog(() => notification.Manager._logger.LogWarning(\n                    "Durable lease deadline expired',"local lease deadline loss"),
  ('AgentDiagnostics.TryRecordLeaseLoss();\n            _logger.LogWarning(\n                "Durable terminal snapshot superseded',"terminal authority reconciliation lease loss"),
  ('AgentDiagnostics.TryRecordLeaseLoss();\n                _logger.LogWarning(\n                    "Cancellation reconciliation superseded',"cancellation reconciliation lease loss"),
 )
 equal(manager.count('AgentDiagnostics.TryRecordLeaseLoss();'),len(reviewed_sites),"lease-loss wrapper call count")
 for fragment,label in reviewed_sites:
  equal(manager.count(fragment),1,f"{label} wrapper authority")
 test=read(root,TEST_PATH)
 for fragment in ("CancellationReconciliation_HostileLeaseLossObserverCannotBlockAuthorityConvergence","simulated hostile durable lease-loss observer","AgentDiagnostics.LeaseLossMetricName","Assert.NotSame(staleState, cachedState)",'Assert.Null(GetProperty(staleState, "Lease"))'):
  require(test,fragment,"hostile-listener regression")
 collection=read(root,COLLECTION_PATH)
 require(collection,"DisableParallelization = true","telemetry collection")
 for path in (OBSERVABILITY_README_PATH,ROOT_README_PATH,RUNBOOK_PATH,DEPLOYMENT_PATH,REFERENCE_REVIEW_PATH):
  require(read(root,path),"durable-lease-loss-alert-policy.json",path)
 for workflow in WORKFLOWS:
  equal(read(root,workflow).count(COMMAND),1,workflow)

def main()->int:
 parser=argparse.ArgumentParser();parser.add_argument("root",nargs="?",default=".");args=parser.parse_args()
 try: validate(Path(args.root).resolve())
 except (OSError,json.JSONDecodeError,ValueError) as exc:
  print(f"durable lease-loss observability policy validation failed: {exc}",file=sys.stderr);return 1
 print("durable lease-loss observability policy validation passed");return 0
if __name__=="__main__": raise SystemExit(main())
