#!/usr/bin/env python3
"""Fail-closed repository and protected live-evidence validator for API failure-domain availability."""
from __future__ import annotations
import argparse, datetime as dt, hashlib, json, re, stat, sys, uuid
from pathlib import Path
from typing import Any, NamedTuple
POLICY_PATH="deploy/kubernetes/api-failure-domain-live-acceptance-policy.json"; SOURCE_POLICY_PATH="deploy/kubernetes/api-failure-domain-availability-policy.json"
README_PATH="README.md"; DEPLOYMENT_DOC_PATH="docs/production-deployment.md"; RUNBOOK_PATH="docs/operations-runbook.md"; REFERENCE_PATH="docs/production-agent-reference-review.md"
WORKFLOWS=(".github/workflows/production-ci.yml",".github/workflows/release-image.yml"); VALIDATOR_COMMAND="python3 tools/ci/validate_api_failure_domain_live_acceptance.py ."
STATUS="repository/local contract passed; live production acceptance pending"; POLICY_SCHEMA="coding-agent-kubernetes-api-failure-domain-live-acceptance-policy/v5"; EVIDENCE_SCHEMA="coding-agent-kubernetes-api-failure-domain-live-evidence/v5"
EVIDENCE_NAME="api-failure-domain-live-evidence.json"; SIDECAR_NAME=EVIDENCE_NAME+".sha256"
SHA=re.compile(r"^[0-9a-f]{64}$"); COMMIT=re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$"); IMAGE=re.compile(r"^[a-z0-9][a-z0-9._/-]*(?::[A-Za-z0-9._-]+)?@sha256:[0-9a-f]{64}$")
SCENARIOS={
"steady-state-two-zone-two-node-placement":("placement-observed","steadyStateReplicaCount",False,False,False,False),"rolling-update-zero-ready-endpoint-gap":("rollout-completed",1,False,False,False,True),
"single-api-pod-termination":("traffic-preserved",1,False,False,False,True),"single-node-loss":("traffic-preserved",1,False,False,False,True),"single-zone-loss":("traffic-preserved",1,False,False,False,True),
"voluntary-node-drain-pdb-enforcement":("unsafe-eviction-blocked",1,False,False,True,False),"second-domain-unavailable":("replacement-pending-without-colocation",1,True,False,False,False),
"ingress-load-balancer-endpoint-removal":("stale-backend-removed-bounded",1,False,False,False,True)}
ALERTS={"api-ready-endpoint-gap":("api-ready-endpoint-gap-critical","critical",60),"api-rollout-stalled":("api-rollout-stalled-critical","critical",120),"api-topology-replacement-pending":("api-topology-replacement-pending-warning","warning",300),"api-pdb-unsafe-eviction-attempt":("api-pdb-unsafe-eviction-warning","warning",60),"api-endpoint-removal-latency-breach":("api-endpoint-removal-latency-critical","critical",120),"api-hpa-metrics-unavailable":("api-hpa-metrics-unavailable-critical","critical",300),"alert-engine-or-notification-route-failure":("api-availability-alerting-path-unhealthy","critical",180)}
LIMITATIONS=["Topology spread and a PodDisruptionBudget are repository intent, not live provider, endpoint, traffic, or recovery proof.","The PodDisruptionBudget limits voluntary eviction only and does not prevent involuntary node or zone failure.","A successful controlled HPA elasticity exercise does not prove sustained production capacity, metrics-pipeline durability, or behavior under real production traffic.","This artifact contains digests, UIDs, counts, bounded outcomes, and timestamps only; raw node names, hostnames, identities, credentials, audit IDs, paths, queries, bodies, and messages are forbidden."]
FORBIDDEN={"token","accesstoken","refreshtoken","authorization","credential","credentials","password","kubeconfig","secret","secretvalue","secretdata","auditid","userid","useridentity","nodename","hostname","clientidentity","requestpath","query","requestbody","responsebody","exception","message","privatekey","certificate"}
EXPECTED_HPA_SPEC={"scaleTargetRef":{"apiVersion":"apps/v1","kind":"Deployment","name":"coding-agent-api"},"minReplicas":2,"maxReplicas":8,"metrics":[{"type":"Resource","resource":{"name":"cpu","target":{"type":"Utilization","averageUtilization":65}}}],"behavior":{"scaleUp":{"stabilizationWindowSeconds":0,"selectPolicy":"Max","policies":[{"type":"Percent","value":100,"periodSeconds":60},{"type":"Pods","value":2,"periodSeconds":60}]},"scaleDown":{"stabilizationWindowSeconds":600,"selectPolicy":"Min","policies":[{"type":"Percent","value":25,"periodSeconds":60},{"type":"Pods","value":1,"periodSeconds":60}]}}}
RUNTIME_HPA_SPEC_POLICY={"required":True,"source":"kubernetes-api-server","canonicalization":"json-sort-keys-compact-utf8-v1","protectedExternalDigestExpectationRequired":True,"protectedApiReceiptRequired":True,"uidGenerationAndObservationTimestampMatchRequired":True,"serverObservedSpec":EXPECTED_HPA_SPEC}
SOURCE_POLICY_SCHEMA="coding-agent-kubernetes-api-failure-domain-availability-policy/v6"
EXPECTED_FAILURE_DOMAINS=[{"name":"zone","topologyKey":"topology.kubernetes.io/zone","maxSkew":1,"minDomains":2,"whenUnsatisfiable":"DoNotSchedule","selector":{"app.kubernetes.io/name":"coding-agent","app.kubernetes.io/component":"api"},"nodeAffinityPolicy":"Honor","nodeTaintsPolicy":"Honor","matchLabelKeys":["pod-template-hash"]},{"name":"node","topologyKey":"kubernetes.io/hostname","maxSkew":1,"minDomains":2,"whenUnsatisfiable":"DoNotSchedule","selector":{"app.kubernetes.io/name":"coding-agent","app.kubernetes.io/component":"api"},"nodeAffinityPolicy":"Honor","nodeTaintsPolicy":"Honor","matchLabelKeys":["pod-template-hash"]}]
class EvidenceExpectations(NamedTuple):
 api_server_sha256:str; kube_system_uid:str; namespace_uid:str; deployment_uid:str; hpa_uid:str; public_service_uid:str; operator_service_uid:str; pdb_uid:str; source_commit:str; change_id_sha256:str; manifest_bundle_sha256:str; traffic_entrypoint_policy_sha256:str; server_observed_hpa_spec_sha256:str
def fail(m:str)->None: raise ValueError(m)
def obj(v:Any,c:str)->dict[str,Any]:
 if not isinstance(v,dict): fail(f"{c} must be an object.")
 return v
def arr(v:Any,c:str)->list[Any]:
 if not isinstance(v,list): fail(f"{c} must be an array.")
 return v
def keys(v:dict[str,Any],e:set[str],c:str)->None:
 if set(v)!=e: fail(f"{c} keys differ: missing={sorted(e-set(v))}, unexpected={sorted(set(v)-e)}.")
def eq(v:Any,e:Any,c:str)->None:
 if v!=e: fail(f"{c} must equal {e!r}; observed {v!r}.")
def text(v:Any,c:str,n:int=4096)->str:
 if not isinstance(v,str) or not v or len(v)>n or any(ord(x)<32 or ord(x)==127 for x in v): fail(f"{c} must be a bounded printable string.")
 return v
def digest(v:Any,c:str)->str:
 s=text(v,c,64)
 if not SHA.fullmatch(s): fail(f"{c} must be a lowercase SHA-256 digest.")
 return s
def commit(v:Any,c:str)->str:
 s=text(v,c,64)
 if not COMMIT.fullmatch(s): fail(f"{c} must be a lowercase 40- or 64-character commit identity.")
 return s
def uid(v:Any,c:str)->str:
 s=text(v,c,36)
 try: u=uuid.UUID(s)
 except ValueError as ex: raise ValueError(f"{c} must be a UUID.") from ex
 if u.int==0 or str(u)!=s: fail(f"{c} must be a canonical non-zero UUID.")
 return s
def integer(v:Any,c:str,lo:int=0,hi:int=2_000_000_000)->int:
 if isinstance(v,bool) or not isinstance(v,int) or v<lo or v>hi: fail(f"{c} must be an integer in [{lo}, {hi}].")
 return v
def boolean(v:Any,c:str)->bool:
 if not isinstance(v,bool): fail(f"{c} must be a boolean.")
 return v
def timestamp(v:Any,c:str)->dt.datetime:
 s=text(v,c,40)
 if not s.endswith("Z"): fail(f"{c} must use UTC Z form.")
 try: t=dt.datetime.fromisoformat(s[:-1]+"+00:00")
 except ValueError as ex: raise ValueError(f"{c} must be ISO-8601.") from ex
 if t.microsecond: fail(f"{c} must use whole-second precision.")
 return t
def parse(s:str,c:str)->dict[str,Any]:
 if s.startswith("\ufeff"): fail(f"{c} must not contain a BOM.")
 def hook(pairs:list[tuple[str,Any]])->dict[str,Any]:
  out={}
  for k,v in pairs:
   if k in out: fail(f"{c} contains duplicate JSON property {k!r}.")
   out[k]=v
  return out
 try: return obj(json.loads(s,object_pairs_hook=hook,parse_constant=lambda x:fail(f"{c} contains non-finite number {x}.")),c)
 except json.JSONDecodeError as ex: raise ValueError(f"{c} is not valid JSON: {ex.msg}.") from ex
def read_json(p:Path,c:str)->dict[str,Any]:
 b=p.read_bytes()
 if b.startswith(b"\xef\xbb\xbf"): fail(f"{c} must not contain a BOM.")
 return parse(b.decode("utf-8"),c)
def file_sha(p:Path)->str: return hashlib.sha256(p.read_bytes()).hexdigest()
def canonical_sha(v:Any)->str: return hashlib.sha256(json.dumps(v,sort_keys=True,separators=(",",":"),ensure_ascii=True).encode("utf-8")).hexdigest()
def reject_sensitive(v:Any,c:str="evidence")->None:
 if isinstance(v,dict):
  for k,x in v.items():
   if re.sub(r"[^a-z0-9]","",k.lower()) in FORBIDDEN: fail(f"{c} contains forbidden raw/sensitive key {k!r}.")
   reject_sensitive(x,f"{c}.{k}")
 elif isinstance(v,list):
  for i,x in enumerate(v): reject_sensitive(x,f"{c}[{i}]")
 elif isinstance(v,str) and (v.startswith("Bearer ") or "-----begin " in v.lower()): fail(f"{c} contains credential or key material.")
def validate_policy(root:Path)->None:
 p=read_json(root/POLICY_PATH,"API failure-domain live policy")
 keys(p,{"schema","policyId","reviewedAsOf","sourcePolicy","evidence","externalBinding","runtimeHpaSpec","steadyState","trafficProbe","elasticity","metricsOutage","requiredScenarios","alerting","custody","officialReferences","interpretationConstraints"},"policy")
 eq((p["schema"],p["policyId"],p["reviewedAsOf"],p["sourcePolicy"]),(POLICY_SCHEMA,"api-hpa-two-domain-live-failure-recovery-elasticity-and-metrics-outage-proof","2026-09-01",SOURCE_POLICY_PATH),"policy identity")
 eq(obj(p["evidence"],"policy evidence"),{"schema":EVIDENCE_SCHEMA,"fileName":EVIDENCE_NAME,"sha256Sidecar":SIDECAR_NAME,"maximumBytes":2097152,"strictJson":True,"exactLfSidecar":True},"policy evidence")
 binding=obj(p["externalBinding"],"external binding"); keys(binding,{"requiredExpectations","uidGenerationAndSourceMustBeCapturedInOneProtectedRun","repositoryDerivedIdentityIsForbidden","serverObservedHpaSpecMustMatchSourcePolicy","serverObservedHpaSpecDigestMustBeIndependentlySupplied"},"external binding")
 eq(binding["requiredExpectations"],["api_server_sha256","kube_system_uid","namespace_uid","deployment_uid","hpa_uid","public_service_uid","operator_service_uid","pdb_uid","source_commit","change_id_sha256","manifest_bundle_sha256","traffic_entrypoint_policy_sha256","server_observed_hpa_spec_sha256"],"external expectations")
 eq((binding["uidGenerationAndSourceMustBeCapturedInOneProtectedRun"],binding["repositoryDerivedIdentityIsForbidden"],binding["serverObservedHpaSpecMustMatchSourcePolicy"],binding["serverObservedHpaSpecDigestMustBeIndependentlySupplied"]),(True,True,True,True),"external binding safeguards")
 eq(obj(p["runtimeHpaSpec"],"runtime HPA spec policy"),RUNTIME_HPA_SPEC_POLICY,"runtime HPA spec policy")
 eq(obj(p["steadyState"],"steady state"),{"namespace":"coding-agent-system","deployment":"coding-agent-api","horizontalPodAutoscaler":"coding-agent-api","publicService":"coding-agent","operatorService":"coding-agent-operator","podDisruptionBudget":"coding-agent-api","minimumReadyPodCount":2,"maximumReadyPodCount":8,"minimumEligibleZones":2,"minimumEligibleNodes":2,"minimumDistinctReadyPodZones":2,"minimumDistinctReadyPodNodes":2,"readyPodsMustEqualHpaDesiredReplicas":True,"deploymentReplicasMustEqualHpaDesiredReplicas":True,"serviceReadyEndpointsMustEqualReadyPods":True,"pdbStatusMustMatchExpectedPods":True,"singleDigestPinnedImage":True,"pdbMinAvailable":1},"steady state")
 eq(obj(p["trafficProbe"],"traffic probe"),{"publicAndOperatorRequired":True,"maximumIntervalSeconds":2,"maximumScenarioSeconds":1800,"failedRequestsAllowedForContinuityScenarios":0,"zeroReadyEndpointGapRequired":True,"maximumEndpointRemovalLatencyMs":120000,"requestAndLatencyTimelineDigestOnly":True},"traffic probe")
 elasticity=obj(p["elasticity"],"elasticity policy"); eq(elasticity,{"required":True,"metricType":"Resource","metricName":"cpu","targetAverageUtilization":65,"minimumScaleUpDelta":1,"maximumStartingReplicas":6,"maximumScaleUpReplicas":7,"maximumScaleUpSeconds":600,"minimumScaleDownStabilizationSeconds":600,"maximumScaleDownSeconds":1200,"minimumTrafficProbeRequestsPerSurface":100,"failedRequestsAllowed":0,"zeroReadyEndpointGapRequired":True,"returnToStartingReplicaCountRequired":True,"metricsApiSamplesRequired":True,"digestPinnedLoadGeneratorRequired":True,"phaseConvergenceRequired":["hpa_current_desired","deployment_spec_ready","public_operator_ready_endpoints","pdb_expected_current_healthy"]},"elasticity policy")
 outage=obj(p["metricsOutage"],"metrics outage policy"); eq(outage,{"required":True,"mustFollowSuccessfulScaleUp":True,"loadMustBeRemovedBeforeOutage":True,"minimumOutageObservationSeconds":660,"maximumOutageObservationSeconds":900,"replicaDecreaseAllowedDuringOutage":0,"continuousReplicaAndEndpointFloorEvidenceRequired":True,"minimumTrafficProbeRequestsPerSurface":100,"failedRequestsAllowed":0,"zeroReadyEndpointGapRequired":True,"metricsSampleStateDuringOutage":"absent","hpaAbleToScaleStatusDuringOutage":"True","hpaScalingActiveStatusDuringOutage":"False","hpaScalingActiveReasonDuringOutage":"FailedGetResourceMetric","hpaUidAndGenerationDriftAllowed":False,"maximumMetricsRecoverySeconds":300,"freshMetricSampleMaximumAgeSeconds":60,"minimumPostRecoveryScaleDownStabilizationSeconds":600,"returnToStartingReplicaCountRequired":True,"alertFaultId":"api-hpa-metrics-unavailable","alertId":"api-hpa-metrics-unavailable-critical","independentNotificationReceiptRequired":True,"maximumExerciseSeconds":1800,"phaseConvergenceRequired":["hpa_current_desired","deployment_spec_ready","public_operator_ready_endpoints","pdb_expected_current_healthy"],"requiredReceipts":["outage_injection","outage_observation","metrics_recovery","traffic_timeline","cleanup"]},"metrics outage policy")
 scenarios=arr(p["requiredScenarios"],"required scenarios")
 if len(scenarios)!=len(SCENARIOS): fail("required scenarios must contain the exact canonical set.")
 seen=set()
 for raw in scenarios:
  item=obj(raw,"policy scenario"); keys(item,{"id","outcome","minimumReadyEndpoints","pendingReplacementObserved","coLocationObserved","pdbEvictionBlocked","endpointRemovalTimelineRequired"},"policy scenario"); name=text(item["id"],"scenario id",96)
  if name in seen or name not in SCENARIOS: fail("policy scenario ids must be unique and canonical.")
  seen.add(name); eq((item["outcome"],item["minimumReadyEndpoints"],item["pendingReplacementObserved"],item["coLocationObserved"],item["pdbEvictionBlocked"],item["endpointRemovalTimelineRequired"]),SCENARIOS[name],f"policy scenario {name}")
 alerting=obj(p["alerting"],"policy alerting"); keys(alerting,{"pinnedBackendIdentityRequired","pinnedRuleSetRequired","engineSelfMonitoringRequired","independentNotificationPathRequired","requiredFaults","canonicalObjectsMayBeMutatedByFaultInjection"},"policy alerting")
 eq((alerting["pinnedBackendIdentityRequired"],alerting["pinnedRuleSetRequired"],alerting["engineSelfMonitoringRequired"],alerting["independentNotificationPathRequired"],alerting["canonicalObjectsMayBeMutatedByFaultInjection"]),(True,True,True,True,False),"alert safeguards")
 faults=arr(alerting["requiredFaults"],"required alert faults")
 if len(faults)!=len(ALERTS): fail("required alert faults must contain the exact canonical set.")
 seen=set()
 for raw in faults:
  item=obj(raw,"policy alert fault"); keys(item,{"id","alertId","severity","minimumObservedForSeconds"},"policy alert fault"); name=text(item["id"],"fault id",96)
  if name in seen or name not in ALERTS: fail("policy alert fault ids must be unique and canonical.")
  seen.add(name); eq((item["alertId"],item["severity"],item["minimumObservedForSeconds"]),ALERTS[name],f"policy alert fault {name}")
 eq(obj(p["custody"],"policy custody"),{"repositoryFixtureMaySatisfyProductionAcceptance":False,"protectedExternalRunnerRequired":True,"independentApproverRequired":True,"minimumRetentionDays":365,"sha256SidecarRequired":True,"lowSensitivityOnly":True},"policy custody")
 refs=arr(p["officialReferences"],"official references")
 expected_refs=["https://kubernetes.io/docs/tasks/run-application/horizontal-pod-autoscale/","https://github.com/kubernetes/kubernetes/blob/v1.36.1/pkg/controller/podautoscaler/horizontal.go","https://kubernetes.io/docs/concepts/scheduling-eviction/topology-spread-constraints/","https://kubernetes.io/docs/concepts/workloads/pods/disruptions/","https://kubernetes.io/docs/concepts/services-networking/endpoint-slices/","https://kubernetes.io/docs/concepts/cluster-administration/node-shutdown/"]
 eq(refs,expected_refs,"official references")
 constraints=arr(p["interpretationConstraints"],"interpretation constraints")
 if len(constraints)<7 or STATUS not in constraints[-1]: fail("interpretation constraints must preserve the maturity boundary.")
 source=read_json(root/SOURCE_POLICY_PATH,"source availability policy"); source_live=obj(source.get("liveAcceptance"),"source liveAcceptance")
 eq(source.get("schema"),SOURCE_POLICY_SCHEMA,"source availability policy schema")
 eq(arr(source.get("failureDomains"),"source failure domains"),EXPECTED_FAILURE_DOMAINS,"source topology-spread eligible-domain policy")
 eq(obj(source.get("runtimeHpaSpecAcceptance"),"source runtime HPA spec acceptance"),RUNTIME_HPA_SPEC_POLICY,"source runtime HPA spec acceptance")
 source_outage=obj(source.get("metricsOutageAcceptance"),"source policy metrics outage acceptance")
 eq(source_outage,{"required":True,"mustFollowSuccessfulScaleUp":True,"loadMustBeRemovedBeforeOutage":True,"minimumOutageObservationSeconds":660,"maximumOutageObservationSeconds":900,"replicaDecreaseAllowedDuringOutage":0,"continuousReplicaAndEndpointFloorEvidenceRequired":True,"minimumTrafficProbeRequestsPerSurface":100,"failedRequestsAllowed":0,"zeroReadyEndpointGapRequired":True,"metricsSampleStateDuringOutage":"absent","hpaAbleToScaleStatusDuringOutage":"True","hpaScalingActiveStatusDuringOutage":"False","hpaScalingActiveReasonDuringOutage":"FailedGetResourceMetric","hpaUidAndGenerationDriftAllowed":False,"maximumMetricsRecoverySeconds":300,"freshMetricSampleMaximumAgeSeconds":60,"minimumPostRecoveryScaleDownStabilizationSeconds":600,"returnToStartingReplicaCountRequired":True,"alertFaultId":"api-hpa-metrics-unavailable","alertId":"api-hpa-metrics-unavailable-critical","independentNotificationReceiptRequired":True},"source policy metrics outage acceptance")
 expected={"steady-state-pods-observed-on-two-distinct-zones-and-two-distinct-nodes","rolling-update-completes-with-zero-ready-endpoint-gap","single-api-pod-termination-preserves-public-and-operator-smoke-traffic","single-node-loss-preserves-one-ready-api-endpoint","single-zone-loss-preserves-one-ready-api-endpoint","voluntary-node-drain-honors-the-api-pod-disruption-budget","replacement-remains-pending-rather-than-co-locating-when-a-second-domain-is-unavailable","load-balancer-and-ingress-endpoint-removal-timeline-is-captured","controlled-cpu-load-causes-hpa-scale-up-with-endpoint-convergence","load-removal-honors-scale-down-stabilization-and-returns-to-baseline","metrics-api-outage-after-scale-up-prevents-scale-down-and-preserves-traffic","metrics-api-recovery-restores-fresh-samples-before-stabilized-scale-down"}
 eq(set(source_live.get("requiredScenarios",[])),expected,"source policy live scenario set")
 fields=arr(source_live.get("requiredEvidenceFields"),"source policy live evidence fields")
 for required in ("hpa_uid_generation_bounds_current_desired_replicas_and_conditions","server_observed_hpa_spec_fields_digest_uid_generation_timestamp_and_protected_api_receipt","deployment_uid_generation_revision_scale_status_and_image_digest","metrics_api_identity_digest_pinned_load_generator_cpu_samples_hpa_phase_convergence_and_scale_timestamps","metrics_api_outage_absent_sample_failed_get_resource_metric_replica_hold_recovery_and_alert_receipts","endpoint_slice_ready_serving_terminating_transition_timestamps","pod_disruption_budget_status_before_during_and_after_drain"):
  if required not in fields: fail(f"source policy live evidence fields must include {required!r}.")
def validate_repository(root:Path)->None:
 validate_policy(root)
 markers={README_PATH:"## Round 270: API-server-observed HPA spec binding",DEPLOYMENT_DOC_PATH:"### 2.270 API-server-observed HPA spec binding",RUNBOOK_PATH:"## 70 API-server-observed HPA spec drift response",REFERENCE_PATH:"### Round 270 — API-server-observed HPA spec binding"}
 for relative,marker in markers.items():
  content=(root/relative).read_text(encoding="utf-8")
  if marker not in content or STATUS not in content: fail(f"{relative} must document the HPA-aware live acceptance contract and maturity boundary.")
 for workflow in WORKFLOWS:
  if (root/workflow).read_text(encoding="utf-8").count(VALIDATOR_COMMAND)!=1: fail(f"workflow {workflow} must invoke the live validator exactly once.")
 for candidate in root.rglob(EVIDENCE_NAME):
  if "artifacts" not in {part.lower() for part in candidate.parts}: fail("repository must not contain a production acceptance evidence fixture.")
def validate_binding(value:Any,e:EvidenceExpectations,root:Path,generated:dt.datetime)->tuple[str,int,str,int,dt.datetime]:
 b=obj(value,"binding"); keys(b,{"apiServerSha256","kubeSystemUid","namespaceUid","deploymentUid","hpaUid","publicServiceUid","operatorServiceUid","pdbUid","sourceCommit","changeIdSha256","manifestBundleSha256","trafficEntrypointPolicySha256","serverObservedHpaSpec","serverObservedHpaSpecSha256","serverObservedHpaSpecReceiptSha256","serverObservedHpaSpecObservedAtUtc","sourcePolicySha256","livePolicySha256","kubernetesVersion","hpaGeneration","deploymentGeneration","deploymentRevision","imageDigest"},"binding")
 eq(digest(b["apiServerSha256"],"API server digest"),e.api_server_sha256,"API server expectation")
 for field,wanted,label in (("kubeSystemUid",e.kube_system_uid,"kube-system"),("namespaceUid",e.namespace_uid,"namespace"),("deploymentUid",e.deployment_uid,"deployment"),("hpaUid",e.hpa_uid,"HPA"),("publicServiceUid",e.public_service_uid,"public service"),("operatorServiceUid",e.operator_service_uid,"operator service"),("pdbUid",e.pdb_uid,"PDB")):
  eq(uid(b[field],f"{label} UID"),wanted,f"{label} expectation")
 eq(commit(b["sourceCommit"],"source commit"),e.source_commit,"source commit expectation")
 for field,wanted,label in (("changeIdSha256",e.change_id_sha256,"change"),("manifestBundleSha256",e.manifest_bundle_sha256,"manifest bundle"),("trafficEntrypointPolicySha256",e.traffic_entrypoint_policy_sha256,"traffic entrypoint policy")):
  eq(digest(b[field],f"{label} digest"),wanted,f"{label} expectation")
 spec=obj(b["serverObservedHpaSpec"],"server-observed HPA spec"); eq(spec,EXPECTED_HPA_SPEC,"server-observed HPA spec fields"); actual_spec_sha=canonical_sha(spec)
 eq(digest(b["serverObservedHpaSpecSha256"],"server-observed HPA spec digest"),actual_spec_sha,"server-observed HPA spec canonical digest"); eq(actual_spec_sha,e.server_observed_hpa_spec_sha256,"server-observed HPA spec external expectation"); digest(b["serverObservedHpaSpecReceiptSha256"],"server-observed HPA spec API receipt")
 spec_observed_at=timestamp(b["serverObservedHpaSpecObservedAtUtc"],"server-observed HPA spec observation timestamp")
 if spec_observed_at>generated or spec_observed_at<generated-dt.timedelta(hours=24): fail("server-observed HPA spec observation must be within the protected-run freshness window.")
 eq(digest(b["sourcePolicySha256"],"source policy digest"),file_sha(root/SOURCE_POLICY_PATH),"source policy digest"); eq(digest(b["livePolicySha256"],"live policy digest"),file_sha(root/POLICY_PATH),"live policy digest")
 version=text(b["kubernetesVersion"],"Kubernetes version",24); match=re.fullmatch(r"v1\.(\d+)\.(\d+)",version)
 if not match or int(match.group(1))<36: fail("Kubernetes version must be v1.36.0 or newer.")
 hpa_generation=integer(b["hpaGeneration"],"binding HPA generation",1); generation=integer(b["deploymentGeneration"],"deployment generation",1); revision=text(b["deploymentRevision"],"deployment revision",128)
 image=text(b["imageDigest"],"image digest",512)
 if not IMAGE.fullmatch(image) or image.endswith("@sha256:"+"0"*64): fail("image digest must be a non-zero digest-pinned OCI reference.")
 return image,generation,revision,hpa_generation,spec_observed_at
def validate_hpa(value:Any,e:EvidenceExpectations,expected_generation:int,expected_observed_at:dt.datetime)->tuple[int,int]:
 h=obj(value,"HPA observation"); keys(h,{"uid","generation","observedGeneration","minReplicas","maxReplicas","currentReplicas","desiredReplicas","conditions","observedAtUtc"},"HPA observation")
 eq(uid(h["uid"],"HPA UID"),e.hpa_uid,"HPA UID expectation")
 generation=integer(h["generation"],"HPA generation",1); eq(generation,expected_generation,"HPA binding generation"); observed=integer(h["observedGeneration"],"HPA observed generation",1)
 if observed<generation: fail("HPA status is stale relative to its generation.")
 eq(integer(h["minReplicas"],"HPA minReplicas",1),2,"HPA minimum replicas"); eq(integer(h["maxReplicas"],"HPA maxReplicas",1),8,"HPA maximum replicas")
 current=integer(h["currentReplicas"],"HPA current replicas",2,8); desired=integer(h["desiredReplicas"],"HPA desired replicas",2,8)
 if current!=desired: fail("HPA currentReplicas and desiredReplicas must converge to one steady replica count.")
 conditions=arr(h["conditions"],"HPA conditions")
 if len(conditions)!=3: fail("HPA conditions must contain the exact canonical set.")
 statuses={}
 for raw in conditions:
  condition=obj(raw,"HPA condition"); keys(condition,{"type","status"},"HPA condition"); kind=text(condition["type"],"HPA condition type",32); status=text(condition["status"],"HPA condition status",7)
  if kind not in {"AbleToScale","ScalingActive","ScalingLimited"} or kind in statuses: fail("HPA conditions must be unique and canonical.")
  if status not in {"True","False","Unknown"}: fail("HPA condition status is invalid.")
  statuses[kind]=status
 if set(statuses)!={"AbleToScale","ScalingActive","ScalingLimited"}: fail("HPA conditions must be complete.")
 if statuses["AbleToScale"]!="True" or statuses["ScalingActive"]!="True": fail("HPA metrics-backed scaling loop must be active and able to scale.")
 if statuses["ScalingLimited"] not in {"True","False"}: fail("HPA ScalingLimited condition must be known in steady state.")
 eq(timestamp(h["observedAtUtc"],"HPA observation timestamp"),expected_observed_at,"HPA spec and status observation timestamp"); return desired,generation

def validate_steady(value:Any,e:EvidenceExpectations,image:str,binding_generation:int,binding_revision:str,binding_hpa_generation:int,spec_observed_at:dt.datetime)->tuple[int,int]:
 s=obj(value,"steadyState"); keys(s,{"observedAtUtc","eligibleZoneCount","eligibleNodeCount","hpa","deployment","readyPods","services","pdb"},"steadyState"); eq(timestamp(s["observedAtUtc"],"steady observation"),spec_observed_at,"steady state and HPA spec observation timestamp")
 eligible_zones=integer(s["eligibleZoneCount"],"eligible zones",2); eligible_nodes=integer(s["eligibleNodeCount"],"eligible nodes",2); replicas,hpa_generation=validate_hpa(s["hpa"],e,binding_hpa_generation,spec_observed_at)
 dep=obj(s["deployment"],"Deployment observation"); keys(dep,{"uid","generation","observedGeneration","specReplicas","statusReplicas","updatedReplicas","readyReplicas","availableReplicas","unavailableReplicas","revision","imageDigest","observedAtUtc"},"Deployment observation")
 eq(uid(dep["uid"],"Deployment UID"),e.deployment_uid,"Deployment UID expectation"); generation=integer(dep["generation"],"Deployment generation",1); eq(generation,binding_generation,"Deployment binding generation")
 if integer(dep["observedGeneration"],"Deployment observed generation",1)<generation: fail("Deployment status is stale relative to its generation.")
 for field in ("specReplicas","statusReplicas","updatedReplicas","readyReplicas","availableReplicas"): eq(integer(dep[field],f"Deployment {field}",0,8),replicas,f"Deployment {field} convergence")
 eq(integer(dep["unavailableReplicas"],"Deployment unavailableReplicas",0,8),0,"Deployment unavailable replicas"); eq(text(dep["revision"],"Deployment revision",128),binding_revision,"Deployment binding revision"); eq(text(dep["imageDigest"],"Deployment image digest",512),image,"Deployment image"); timestamp(dep["observedAtUtc"],"Deployment observation timestamp")
 pods=arr(s["readyPods"],"ready pods")
 if len(pods)!=replicas: fail("ready pod count must equal the converged HPA desired replica count.")
 pod_uids=set(); pod_names=set(); nodes={}; zones=set()
 for raw in pods:
  pod=obj(raw,"ready pod"); keys(pod,{"uid","nameSha256","nodeUid","nodeNameSha256","zoneSha256","imageDigest","readyTransitionAtUtc"},"ready pod")
  pod_uid=uid(pod["uid"],"pod UID"); pod_name=digest(pod["nameSha256"],"pod name digest")
  if pod_uid in pod_uids or pod_name in pod_names: fail("ready pods must have unique UIDs and name digests.")
  pod_uids.add(pod_uid); pod_names.add(pod_name); node_uid=uid(pod["nodeUid"],"node UID"); node_name=digest(pod["nodeNameSha256"],"node name digest"); zone=digest(pod["zoneSha256"],"zone digest"); prior=nodes.setdefault(node_uid,(node_name,zone))
  if prior!=(node_name,zone): fail("one node UID must map to one node-name digest and one zone digest.")
  zones.add(zone); eq(pod["imageDigest"],image,"ready pod image"); timestamp(pod["readyTransitionAtUtc"],"ready transition")
 if len(nodes)<2 or len(zones)<2: fail("ready pods must span at least two distinct nodes and two distinct zones.")
 if len(nodes)>eligible_nodes or len(zones)>eligible_zones: fail("ready pod placement cannot exceed the observed eligible node or zone inventory.")
 services=arr(s["services"],"services")
 if len(services)!=2: fail("steady state must contain exactly public and operator services.")
 expected={"coding-agent":e.public_service_uid,"coding-agent-operator":e.operator_service_uid}; seen=set(); slices=set()
 for raw in services:
  service=obj(raw,"service observation"); keys(service,{"name","uid","endpointSliceUid","readyEndpoints","servingEndpoints","terminatingEndpoints","observedAtUtc"},"service observation"); name=text(service["name"],"service name",64)
  if name in seen or name not in expected: fail("service observations must be unique and canonical.")
  seen.add(name); eq(uid(service["uid"],"service UID"),expected[name],f"{name} UID"); slice_uid=uid(service["endpointSliceUid"],"EndpointSlice UID")
  if slice_uid in slices: fail("public and operator services must bind distinct EndpointSlice UIDs.")
  slices.add(slice_uid); eq(integer(service["readyEndpoints"],f"{name} ready endpoints",0,8),replicas,f"{name} ready endpoints"); eq(integer(service["servingEndpoints"],f"{name} serving endpoints",0,8),replicas,f"{name} serving endpoints"); eq(integer(service["terminatingEndpoints"],f"{name} terminating endpoints",0,8),0,f"{name} terminating endpoints"); timestamp(service["observedAtUtc"],"service observation timestamp")
 pdb=obj(s["pdb"],"PDB observation"); keys(pdb,{"uid","generation","observedGeneration","minAvailable","currentHealthy","desiredHealthy","expectedPods","disruptionsAllowed","observedAtUtc"},"PDB observation"); eq(uid(pdb["uid"],"PDB UID"),e.pdb_uid,"PDB UID expectation"); generation=integer(pdb["generation"],"PDB generation",1)
 if integer(pdb["observedGeneration"],"PDB observed generation",1)<generation: fail("PDB status is stale relative to its generation.")
 eq(integer(pdb["minAvailable"],"PDB minAvailable",0,8),1,"PDB minAvailable"); eq(integer(pdb["currentHealthy"],"PDB currentHealthy",0,8),replicas,"PDB currentHealthy"); eq(integer(pdb["desiredHealthy"],"PDB desiredHealthy",0,8),1,"PDB desiredHealthy"); eq(integer(pdb["expectedPods"],"PDB expectedPods",0,8),replicas,"PDB expectedPods"); eq(integer(pdb["disruptionsAllowed"],"PDB disruptionsAllowed",0,8),replicas-1,"PDB disruptionsAllowed"); timestamp(pdb["observedAtUtc"],"PDB observation timestamp")
 return replicas,hpa_generation

def validate_elasticity_conditions(value:Any,context:str)->None:
 conditions=arr(value,context+" conditions")
 if len(conditions)!=3: fail(f"{context} conditions must contain the exact canonical set.")
 statuses={}
 for raw in conditions:
  condition=obj(raw,context+" condition"); keys(condition,{"type","status"},context+" condition"); kind=text(condition["type"],context+" condition type",32); status=text(condition["status"],context+" condition status",7)
  if kind not in {"AbleToScale","ScalingActive","ScalingLimited"} or kind in statuses: fail(f"{context} conditions must be unique and canonical.")
  if status not in {"True","False","Unknown"}: fail(f"{context} condition status is invalid.")
  statuses[kind]=status
 if statuses!={"AbleToScale":"True","ScalingActive":"True","ScalingLimited":"False"}: fail(f"{context} must prove an active, able, non-limited scaling loop.")

def validate_elasticity_phase(value:Any,phase:str,e:EvidenceExpectations,expected_generation:int)->tuple[int,dt.datetime,int]:
 item=obj(value,f"elasticity {phase}"); keys(item,{"phase","observedAtUtc","hpaUid","hpaGeneration","hpaObservedGeneration","currentReplicas","desiredReplicas","deploymentSpecReplicas","deploymentReadyReplicas","publicReadyEndpoints","operatorReadyEndpoints","pdbExpectedPods","pdbCurrentHealthy","averageCpuUtilization","metricSampleAgeSeconds","missingMetricSamples","conditions"},f"elasticity {phase}")
 eq(item["phase"],phase,f"elasticity {phase} name"); observed_at=timestamp(item["observedAtUtc"],f"elasticity {phase} observation"); eq(uid(item["hpaUid"],f"elasticity {phase} HPA UID"),e.hpa_uid,f"elasticity {phase} HPA UID expectation")
 generation=integer(item["hpaGeneration"],f"elasticity {phase} HPA generation",1); eq(generation,expected_generation,f"elasticity {phase} HPA generation")
 if integer(item["hpaObservedGeneration"],f"elasticity {phase} HPA observed generation",1)<generation: fail(f"elasticity {phase} HPA status is stale.")
 replicas=integer(item["currentReplicas"],f"elasticity {phase} current replicas",2,8); eq(integer(item["desiredReplicas"],f"elasticity {phase} desired replicas",2,8),replicas,f"elasticity {phase} HPA convergence")
 for field in ("deploymentSpecReplicas","deploymentReadyReplicas","publicReadyEndpoints","operatorReadyEndpoints","pdbExpectedPods","pdbCurrentHealthy"): eq(integer(item[field],f"elasticity {phase} {field}",0,8),replicas,f"elasticity {phase} {field} convergence")
 utilization=integer(item["averageCpuUtilization"],f"elasticity {phase} average CPU utilization",0,1000); integer(item["metricSampleAgeSeconds"],f"elasticity {phase} metric sample age",0,60); eq(integer(item["missingMetricSamples"],f"elasticity {phase} missing metric samples",0,8),0,f"elasticity {phase} missing metrics"); validate_elasticity_conditions(item["conditions"],f"elasticity {phase}")
 return replicas,observed_at,utilization

def validate_elasticity(value:Any,e:EvidenceExpectations,expected_generation:int,generated:dt.datetime)->str:
 x=obj(value,"elasticity evidence"); keys(x,{"metricType","metricName","targetAverageUtilization","metricsApiIdentitySha256","loadGeneratorImage","loadGeneratorReceiptSha256","startedAtUtc","peakUtilizationObservedAtUtc","loadRemovedAtUtc","completedAtUtc","peakAverageCpuUtilization","baseline","scaleUp","recovered","minimumReadyEndpoints","maximumReadyEndpoints","zeroReadyEndpointGap","publicSuccessfulRequests","operatorSuccessfulRequests","failedRequests","timelineReceiptSha256","cleanupReceiptSha256"},"elasticity evidence")
 eq((x["metricType"],x["metricName"],x["targetAverageUtilization"]),("Resource","cpu",65),"elasticity metric"); digest(x["metricsApiIdentitySha256"],"metrics API identity"); image=text(x["loadGeneratorImage"],"load generator image",512)
 if not IMAGE.fullmatch(image) or image.endswith("@sha256:"+"0"*64): fail("load generator image must be a non-zero digest-pinned OCI reference.")
 digest(x["loadGeneratorReceiptSha256"],"load generator receipt"); start=timestamp(x["startedAtUtc"],"elasticity start"); peak_at=timestamp(x["peakUtilizationObservedAtUtc"],"elasticity peak utilization"); load_removed=timestamp(x["loadRemovedAtUtc"],"elasticity load removal"); completed=timestamp(x["completedAtUtc"],"elasticity completion")
 baseline,baseline_at,baseline_cpu=validate_elasticity_phase(x["baseline"],"baseline",e,expected_generation); scaled,scaled_at,_=validate_elasticity_phase(x["scaleUp"],"scaleUp",e,expected_generation); recovered,recovered_at,recovered_cpu=validate_elasticity_phase(x["recovered"],"recovered",e,expected_generation)
 if baseline_at!=start or not start<=peak_at<=scaled_at<=load_removed<=recovered_at or completed!=recovered_at or completed>generated: fail("elasticity phase timestamps must be monotonic, bounded, and complete before evidence generation.")
 if scaled_at-start>dt.timedelta(seconds=600): fail("elasticity scale-up exceeded the 600-second deadline.")
 scale_down=recovered_at-load_removed
 if scale_down<dt.timedelta(seconds=600) or scale_down>dt.timedelta(seconds=1200): fail("elasticity scale-down must honor the 600-second stabilization floor and 1200-second deadline.")
 if completed-start>dt.timedelta(seconds=1800): fail("elasticity exercise duration is unbounded.")
 if not 2<=baseline<=6 or not baseline+1<=scaled<=7 or recovered!=baseline: fail("elasticity replica transition must scale up from 2-6 to a larger non-limited count no greater than 7 and return to baseline.")
 if baseline_cpu>=65 or recovered_cpu>=65 or integer(x["peakAverageCpuUtilization"],"elasticity peak average CPU utilization",66,1000)<66: fail("elasticity CPU samples must cross above the 65 percent target and recover below it.")
 eq(integer(x["minimumReadyEndpoints"],"elasticity minimum ready endpoints",0,8),baseline,"elasticity endpoint floor"); eq(integer(x["maximumReadyEndpoints"],"elasticity maximum ready endpoints",0,8),scaled,"elasticity endpoint maximum"); eq(boolean(x["zeroReadyEndpointGap"],"elasticity zero endpoint gap"),True,"elasticity endpoint continuity")
 integer(x["publicSuccessfulRequests"],"elasticity public successful requests",100); integer(x["operatorSuccessfulRequests"],"elasticity operator successful requests",100); eq(integer(x["failedRequests"],"elasticity failed requests"),0,"elasticity failed requests")
 digest(x["timelineReceiptSha256"],"elasticity timeline receipt"); digest(x["cleanupReceiptSha256"],"elasticity cleanup receipt"); return digest(x["metricsApiIdentitySha256"],"metrics API identity")


def validate_metrics_outage_conditions(value:Any,context:str)->None:
 conditions=arr(value,context+" conditions")
 if len(conditions)!=3: fail(f"{context} conditions must contain the exact canonical set.")
 observed={}
 for raw in conditions:
  condition=obj(raw,context+" condition"); keys(condition,{"type","status","reason"},context+" condition"); kind=text(condition["type"],context+" condition type",32); status=text(condition["status"],context+" condition status",7); reason=text(condition["reason"],context+" condition reason",96)
  if kind not in {"AbleToScale","ScalingActive","ScalingLimited"} or kind in observed: fail(f"{context} conditions must be unique and canonical.")
  if status not in {"True","False","Unknown"}: fail(f"{context} condition status is invalid.")
  observed[kind]=(status,reason)
 if set(observed)!={"AbleToScale","ScalingActive","ScalingLimited"}: fail(f"{context} conditions must be complete.")
 if observed["AbleToScale"][0]!="True" or observed["ScalingActive"]!=("False","FailedGetResourceMetric") or observed["ScalingLimited"][0]!="False": fail(f"{context} must prove fail-closed FailedGetResourceMetric semantics while remaining able to scale and not range-limited.")

def validate_metrics_outage_phase(value:Any,e:EvidenceExpectations,expected_generation:int)->tuple[int,dt.datetime]:
 item=obj(value,"metrics outage phase"); keys(item,{"phase","observedAtUtc","hpaUid","hpaGeneration","hpaObservedGeneration","currentReplicas","desiredReplicas","deploymentSpecReplicas","deploymentReadyReplicas","publicReadyEndpoints","operatorReadyEndpoints","pdbExpectedPods","pdbCurrentHealthy","averageCpuUtilization","metricSampleObserved","metricSampleAgeSeconds","missingMetricSamples","conditions"},"metrics outage phase")
 eq(item["phase"],"outage","metrics outage phase name"); observed_at=timestamp(item["observedAtUtc"],"metrics outage observation"); eq(uid(item["hpaUid"],"metrics outage HPA UID"),e.hpa_uid,"metrics outage HPA UID expectation")
 generation=integer(item["hpaGeneration"],"metrics outage HPA generation",1); eq(generation,expected_generation,"metrics outage HPA generation")
 if integer(item["hpaObservedGeneration"],"metrics outage HPA observed generation",1)<generation: fail("metrics outage HPA status is stale.")
 replicas=integer(item["currentReplicas"],"metrics outage current replicas",2,8); eq(integer(item["desiredReplicas"],"metrics outage desired replicas",2,8),replicas,"metrics outage HPA convergence")
 for field in ("deploymentSpecReplicas","deploymentReadyReplicas","publicReadyEndpoints","operatorReadyEndpoints","pdbExpectedPods","pdbCurrentHealthy"): eq(integer(item[field],f"metrics outage {field}",0,8),replicas,f"metrics outage {field} convergence")
 if item["averageCpuUtilization"] is not None or boolean(item["metricSampleObserved"],"metrics outage sample observed") or item["metricSampleAgeSeconds"] is not None: fail("metrics outage must prove an absent metric sample rather than a stale sample.")
 eq(integer(item["missingMetricSamples"],"metrics outage missing metric samples",1,8),replicas,"metrics outage missing metrics"); validate_metrics_outage_conditions(item["conditions"],"metrics outage")
 return replicas,observed_at

def validate_metrics_outage(value:Any,e:EvidenceExpectations,expected_generation:int,generated:dt.datetime,expected_metrics_identity:str)->None:
 x=obj(value,"metrics outage evidence"); keys(x,{"metricType","metricName","targetAverageUtilization","metricsApiIdentitySha256","loadGeneratorImage","loadGeneratorReceiptSha256","startedAtUtc","loadRemovedAtUtc","outageInjectedAtUtc","outageObservedAtUtc","metricsRestoredAtUtc","metricsRecoveredAtUtc","completedAtUtc","baseline","scaleUp","outage","metricsRecovered","scaleDownRecovered","minimumReadyEndpoints","maximumReadyEndpoints","minimumHpaCurrentReplicasDuringOutage","minimumHpaDesiredReplicasDuringOutage","minimumDeploymentSpecReplicasDuringOutage","minimumDeploymentReadyReplicasDuringOutage","minimumPublicReadyEndpointsDuringOutage","minimumOperatorReadyEndpointsDuringOutage","zeroReadyEndpointGap","publicSuccessfulRequests","operatorSuccessfulRequests","failedRequests","outageInjectionReceiptSha256","outageObservationReceiptSha256","metricsRecoveryReceiptSha256","trafficTimelineReceiptSha256","cleanupReceiptSha256"},"metrics outage evidence")
 eq((x["metricType"],x["metricName"],x["targetAverageUtilization"]),("Resource","cpu",65),"metrics outage metric"); eq(digest(x["metricsApiIdentitySha256"],"metrics outage metrics API identity"),expected_metrics_identity,"metrics outage metrics API identity binding"); image=text(x["loadGeneratorImage"],"metrics outage load generator image",512)
 if not IMAGE.fullmatch(image) or image.endswith("@sha256:"+"0"*64): fail("metrics outage load generator image must be a non-zero digest-pinned OCI reference.")
 digest(x["loadGeneratorReceiptSha256"],"metrics outage load generator receipt"); start=timestamp(x["startedAtUtc"],"metrics outage start"); load_removed=timestamp(x["loadRemovedAtUtc"],"metrics outage load removal"); injected=timestamp(x["outageInjectedAtUtc"],"metrics outage injection"); observed=timestamp(x["outageObservedAtUtc"],"metrics outage observation timestamp"); restored=timestamp(x["metricsRestoredAtUtc"],"metrics restoration"); metrics_recovered_at=timestamp(x["metricsRecoveredAtUtc"],"metrics recovery"); completed=timestamp(x["completedAtUtc"],"metrics outage completion")
 baseline,baseline_at,baseline_cpu=validate_elasticity_phase(x["baseline"],"baseline",e,expected_generation); scaled,scaled_at,scaled_cpu=validate_elasticity_phase(x["scaleUp"],"scaleUp",e,expected_generation); outage_replicas,outage_at=validate_metrics_outage_phase(x["outage"],e,expected_generation); metrics_recovered,metrics_phase_at,metrics_cpu=validate_elasticity_phase(x["metricsRecovered"],"metricsRecovered",e,expected_generation); recovered,recovered_at,recovered_cpu=validate_elasticity_phase(x["scaleDownRecovered"],"scaleDownRecovered",e,expected_generation)
 if scaled_at-start>dt.timedelta(seconds=600): fail("metrics outage prerequisite scale-up exceeded the 600-second deadline.")
 if baseline_at!=start or not start<scaled_at<load_removed<injected<=observed<=restored<=metrics_recovered_at<=recovered_at or outage_at!=observed or metrics_phase_at!=metrics_recovered_at or completed!=recovered_at or completed>generated: fail("metrics outage phase timestamps must be monotonic, bound load removal before injection, and complete before evidence generation.")
 outage_seconds=(observed-injected).total_seconds(); actual_outage_seconds=(restored-injected).total_seconds()
 if outage_seconds<660 or outage_seconds>900 or actual_outage_seconds<660 or actual_outage_seconds>900: fail("metrics outage observation and restoration must remain between 660 and 900 seconds.")
 if metrics_recovered_at-restored>dt.timedelta(seconds=300): fail("metrics outage recovery exceeded the 300-second deadline.")
 if recovered_at-metrics_recovered_at<dt.timedelta(seconds=600): fail("metrics outage scale-down occurred before the post-recovery 600-second stabilization floor.")
 if completed-start>dt.timedelta(seconds=1800): fail("metrics outage exercise duration is unbounded.")
 if not 2<=baseline<=6 or not baseline+1<=scaled<=7 or outage_replicas!=scaled or metrics_recovered!=scaled or recovered!=baseline: fail("metrics outage replica transition must scale up, hold the scaled count throughout outage and metrics recovery, then return to baseline.")
 if baseline_cpu>=65 or scaled_cpu<=65 or metrics_cpu>=65 or recovered_cpu>=65: fail("metrics outage CPU samples must prove scale-up above target and fresh below-target recovery samples.")
 for field in ("minimumHpaCurrentReplicasDuringOutage","minimumHpaDesiredReplicasDuringOutage","minimumDeploymentSpecReplicasDuringOutage","minimumDeploymentReadyReplicasDuringOutage","minimumPublicReadyEndpointsDuringOutage","minimumOperatorReadyEndpointsDuringOutage"):
  eq(integer(x[field],f"metrics outage {field}",0,8),scaled,"metrics outage continuous replica and endpoint floor")
 eq(integer(x["minimumReadyEndpoints"],"metrics outage minimum ready endpoints",0,8),scaled,"metrics outage endpoint floor"); eq(integer(x["maximumReadyEndpoints"],"metrics outage maximum ready endpoints",0,8),scaled,"metrics outage endpoint maximum"); eq(boolean(x["zeroReadyEndpointGap"],"metrics outage zero endpoint gap"),True,"metrics outage endpoint continuity")
 integer(x["publicSuccessfulRequests"],"metrics outage public successful requests",100); integer(x["operatorSuccessfulRequests"],"metrics outage operator successful requests",100); eq(integer(x["failedRequests"],"metrics outage failed requests"),0,"metrics outage failed requests")
 for field in ("outageInjectionReceiptSha256","outageObservationReceiptSha256","metricsRecoveryReceiptSha256","trafficTimelineReceiptSha256","cleanupReceiptSha256"): digest(x[field],f"metrics outage {field}")

def validate_scenarios(value:Any,steady_replicas:int)->None:
 scenarios=arr(value,"scenarios")
 if len(scenarios)!=len(SCENARIOS): fail("evidence must contain the exact scenario set.")
 seen=set()
 for raw in scenarios:
  item=obj(raw,"scenario"); keys(item,{"id","outcome","startedAtUtc","completedAtUtc","affectedObjectUidSha256","beforeReadyEndpoints","minimumReadyEndpoints","afterReadyEndpoints","zeroReadyEndpointGap","publicSuccessfulRequests","operatorSuccessfulRequests","failedRequests","maxLatencyMs","pendingReplacementObserved","coLocationObserved","pdbEvictionBlocked","endpointRemovalLatencyMs","timelineReceiptSha256","cleanupReceiptSha256"},"scenario"); name=text(item["id"],"scenario id",96)
  if name in seen or name not in SCENARIOS: fail("scenario ids must be unique and canonical.")
  seen.add(name); outcome,minimum_policy,pending,colocated,blocked,timeline=SCENARIOS[name]; eq(item["outcome"],outcome,f"scenario {name} outcome")
  start=timestamp(item["startedAtUtc"],f"scenario {name} start"); end=timestamp(item["completedAtUtc"],f"scenario {name} end")
  if end<start or end-start>dt.timedelta(seconds=1800): fail(f"scenario {name} duration is invalid or unbounded.")
  digest(item["affectedObjectUidSha256"],f"scenario {name} affected object"); before=integer(item["beforeReadyEndpoints"],f"scenario {name} before endpoints",0,8); after=integer(item["afterReadyEndpoints"],f"scenario {name} after endpoints",0,8)
  if before!=steady_replicas or after!=steady_replicas: fail(f"scenario {name} before/after endpoints must equal the steady replica baseline.")
  observed=integer(item["minimumReadyEndpoints"],f"scenario {name} minimum endpoints",0,8)
  if minimum_policy=="steadyStateReplicaCount":
   if observed!=steady_replicas: fail(f"scenario {name} minimum endpoints must equal the steady replica baseline.")
  elif not minimum_policy<=observed<=steady_replicas: fail(f"scenario {name} minimum endpoints fell below the required continuity floor.")
  eq(boolean(item["zeroReadyEndpointGap"],"zero endpoint gap"),True,f"scenario {name} endpoint continuity"); integer(item["publicSuccessfulRequests"],"public successful requests",1); integer(item["operatorSuccessfulRequests"],"operator successful requests",1); eq(integer(item["failedRequests"],"failed requests"),0,f"scenario {name} failed requests"); integer(item["maxLatencyMs"],"maximum latency",1,120000)
  eq((boolean(item["pendingReplacementObserved"],"pending replacement"),boolean(item["coLocationObserved"],"co-location"),boolean(item["pdbEvictionBlocked"],"PDB eviction")),(pending,colocated,blocked),f"scenario {name} fail-closed flags")
  if timeline: integer(item["endpointRemovalLatencyMs"],f"scenario {name} endpoint removal latency",1,120000)
  elif item["endpointRemovalLatencyMs"] is not None: fail(f"scenario {name} endpoint removal latency must be null when not required.")
  digest(item["timelineReceiptSha256"],f"scenario {name} timeline receipt"); digest(item["cleanupReceiptSha256"],f"scenario {name} cleanup receipt")
def validate_alerting(value:Any)->None:
 a=obj(value,"alerting"); keys(a,{"backendIdentitySha256","ruleSetSha256","engineHealthReceiptSha256","notificationRouteIdentitySha256","faults"},"alerting")
 for field in ("backendIdentitySha256","ruleSetSha256","engineHealthReceiptSha256","notificationRouteIdentitySha256"): digest(a[field],f"alerting {field}")
 faults=arr(a["faults"],"alert faults")
 if len(faults)!=len(ALERTS): fail("evidence must contain the exact alert fault set.")
 seen=set()
 for raw in faults:
  f=obj(raw,"alert fault"); keys(f,{"id","alertId","severity","minimumObservedForSeconds","injectedAtUtc","completedAtUtc","alertObserved","notificationObserved","canonicalObjectsMutated","backendReceiptSha256","notificationReceiptSha256"},"alert fault"); name=text(f["id"],"alert fault id",96)
  if name in seen or name not in ALERTS: fail("alert fault ids must be unique and canonical.")
  seen.add(name); alert_id,severity,minimum=ALERTS[name]; eq((f["alertId"],f["severity"],f["minimumObservedForSeconds"]),(alert_id,severity,minimum),f"alert fault {name}")
  start=timestamp(f["injectedAtUtc"],f"alert fault {name} start"); end=timestamp(f["completedAtUtc"],f"alert fault {name} end")
  if end<start or end-start>dt.timedelta(hours=3) or (end-start).total_seconds()<minimum: fail(f"alert fault {name} observation duration is invalid.")
  eq((boolean(f["alertObserved"],"alert observed"),boolean(f["notificationObserved"],"notification observed"),boolean(f["canonicalObjectsMutated"],"canonical objects mutated")),(True,True,False),f"alert fault {name} observation"); digest(f["backendReceiptSha256"],f"alert fault {name} backend receipt"); digest(f["notificationReceiptSha256"],f"alert fault {name} notification receipt")
def validate_evidence_document(d:dict[str,Any],e:EvidenceExpectations,root:Path)->None:
 reject_sensitive(d); keys(d,{"schema","generatedAtUtc","binding","steadyState","elasticity","metricsOutage","scenarios","alerting","custody","limitations"},"live evidence"); eq(d["schema"],EVIDENCE_SCHEMA,"evidence schema")
 generated=timestamp(d["generatedAtUtc"],"generation timestamp"); now=dt.datetime.now(dt.timezone.utc)
 if generated>now+dt.timedelta(minutes=5) or generated<now-dt.timedelta(hours=24): fail("evidence generation timestamp must be within the protected-run freshness window.")
 image,generation,revision,binding_hpa_generation,spec_observed_at=validate_binding(d["binding"],e,root,generated); replicas,hpa_generation=validate_steady(d["steadyState"],e,image,generation,revision,binding_hpa_generation,spec_observed_at); metrics_identity=validate_elasticity(d["elasticity"],e,hpa_generation,generated); validate_metrics_outage(d["metricsOutage"],e,hpa_generation,generated,metrics_identity); validate_scenarios(d["scenarios"],replicas); validate_alerting(d["alerting"])
 c=obj(d["custody"],"custody"); keys(c,{"producerIdentitySha256","approverIdentitySha256","approvalReceiptSha256","protectedArtifactUriSha256","retentionDays","repositoryFixture","liveCluster","protectedExternalRunner"},"custody")
 for field in ("producerIdentitySha256","approverIdentitySha256","approvalReceiptSha256","protectedArtifactUriSha256"): digest(c[field],f"custody {field}")
 if c["producerIdentitySha256"]==c["approverIdentitySha256"]: fail("producer and approver identities must be independent.")
 integer(c["retentionDays"],"retention days",365); eq((c["repositoryFixture"],c["liveCluster"],c["protectedExternalRunner"]),(False,True,True),"custody environment"); eq(d["limitations"],LIMITATIONS,"evidence limitations")
def stable(path:Path,maximum:int)->bytes:
 if path.is_symlink(): fail(f"{path.name} must not be a symlink.")
 before=path.stat()
 if not stat.S_ISREG(before.st_mode) or before.st_size<=0 or before.st_size>maximum: fail(f"{path.name} must be a bounded regular file.")
 data=path.read_bytes(); after=path.stat()
 if len(data)>maximum or (before.st_dev,before.st_ino,before.st_size,before.st_mtime_ns)!=(after.st_dev,after.st_ino,after.st_size,after.st_mtime_ns): fail(f"{path.name} changed during validation.")
 return data
def validate_evidence_directory(directory:Path,e:EvidenceExpectations,root:Path)->None:
 if directory.is_symlink() or not directory.is_dir(): fail("evidence directory must be a real directory.")
 if {x.name for x in directory.iterdir()}!={EVIDENCE_NAME,SIDECAR_NAME}: fail("evidence directory must contain only the evidence and SHA-256 sidecar.")
 data=stable(directory/EVIDENCE_NAME,2*1024*1024); side=stable(directory/SIDECAR_NAME,256); expected=f"{hashlib.sha256(data).hexdigest()}  {EVIDENCE_NAME}\n".encode("ascii")
 if side!=expected: fail("SHA-256 sidecar must bind the exact evidence bytes with one LF line.")
 try: source=data.decode("utf-8")
 except UnicodeDecodeError as ex: raise ValueError("evidence must be UTF-8.") from ex
 validate_evidence_document(parse(source,"live evidence"),e,root)
def expectations(a:argparse.Namespace)->EvidenceExpectations:
 return EvidenceExpectations(a.expected_api_server_sha256,a.expected_kube_system_uid,a.expected_namespace_uid,a.expected_deployment_uid,a.expected_hpa_uid,a.expected_public_service_uid,a.expected_operator_service_uid,a.expected_pdb_uid,a.expected_source_commit,a.expected_change_id_sha256,a.expected_manifest_bundle_sha256,a.expected_traffic_entrypoint_policy_sha256,a.expected_server_observed_hpa_spec_sha256)
def main()->int:
 p=argparse.ArgumentParser(description=__doc__); p.add_argument("repository_root",nargs="?",default=".",type=Path); p.add_argument("--evidence-dir",type=Path)
 names=("api-server-sha256","kube-system-uid","namespace-uid","deployment-uid","hpa-uid","public-service-uid","operator-service-uid","pdb-uid","source-commit","change-id-sha256","manifest-bundle-sha256","traffic-entrypoint-policy-sha256","server-observed-hpa-spec-sha256")
 for name in names: p.add_argument("--expected-"+name)
 a=p.parse_args()
 try:
  root=a.repository_root.resolve(); validate_repository(root); values=tuple(getattr(a,"expected_"+name.replace("-","_")) for name in names)
  if a.evidence_dir is None:
   if any(x is not None for x in values): fail("external expectations require --evidence-dir.")
  else:
   if any(x is None for x in values): fail("every external expectation is required for evidence validation.")
   validate_evidence_directory(a.evidence_dir.resolve(),expectations(a),root)
 except (OSError,UnicodeError,ValueError) as ex:
  print(f"API failure-domain live acceptance contract failed: {ex}",file=sys.stderr); return 1
 print("API failure-domain live acceptance repository contract passed; live evidence not supplied." if a.evidence_dir is None else "API failure-domain live acceptance evidence passed."); return 0
if __name__=="__main__": raise SystemExit(main())
