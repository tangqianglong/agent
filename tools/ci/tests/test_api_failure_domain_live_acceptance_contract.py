from __future__ import annotations
import copy, datetime as dt, hashlib, importlib.util, json, shutil, tempfile, unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[3]; MODULE=ROOT/"tools/ci/validate_api_failure_domain_live_acceptance.py"
SPEC=importlib.util.spec_from_file_location("api_failure_domain_live",MODULE); assert SPEC and SPEC.loader
contract=importlib.util.module_from_spec(SPEC); SPEC.loader.exec_module(contract)
FILES=(contract.POLICY_PATH,contract.SOURCE_POLICY_PATH,contract.README_PATH,contract.DEPLOYMENT_DOC_PATH,contract.RUNBOOK_PATH,contract.REFERENCE_PATH,*contract.WORKFLOWS)
H=lambda c:c*64
U=[f"{i}{i}{i}{i}{i}{i}{i}{i}-{i}{i}{i}{i}-4{i}{i}{i}-8{i}{i}{i}-{i}{i}{i}{i}{i}{i}{i}{i}{i}{i}{i}{i}" for i in "1234567"]
EXPECT=contract.EvidenceExpectations(H("1"),*U,"a"*40,H("2"),H("3"),H("4"),contract.canonical_sha(contract.EXPECTED_HPA_SPEC))
def times(seconds:int=600)->tuple[str,str]:
 end=dt.datetime.now(dt.timezone.utc).replace(microsecond=0)-dt.timedelta(minutes=1); start=end-dt.timedelta(seconds=seconds)
 return start.isoformat().replace("+00:00","Z"),end.isoformat().replace("+00:00","Z")
def fixture(root:Path,replicas:int=4)->dict:
 start,end=times(); image="registry.example/coding-agent-api@sha256:"+H("a"); pods=[]
 node_uids=("90000000-0000-4000-8000-000000000001","90000000-0000-4000-8000-000000000002"); node_names=(H("9"),H("a")); zones=(H("b"),H("c"))
 for i in range(replicas):
  node=i%2; pods.append({"uid":f"70000000-0000-4000-8000-{i+1:012d}","nameSha256":H(format(i+1,"x")),"nodeUid":node_uids[node],"nodeNameSha256":node_names[node],"zoneSha256":zones[node],"imageDigest":image,"readyTransitionAtUtc":start})
 services=[]
 for name,u,slice_uid in (("coding-agent",EXPECT.public_service_uid,"b0000000-0000-4000-8000-000000000001"),("coding-agent-operator",EXPECT.operator_service_uid,"c0000000-0000-4000-8000-000000000001")):
  services.append({"name":name,"uid":u,"endpointSliceUid":slice_uid,"readyEndpoints":replicas,"servingEndpoints":replicas,"terminatingEndpoints":0,"observedAtUtc":end})
 scenarios=[]
 for name,(outcome,minimum_policy,pending,colocated,blocked,timeline) in contract.SCENARIOS.items():
  minimum=replicas if minimum_policy=="steadyStateReplicaCount" else max(1,replicas-1)
  scenarios.append({"id":name,"outcome":outcome,"startedAtUtc":start,"completedAtUtc":end,"affectedObjectUidSha256":H("d"),"beforeReadyEndpoints":replicas,"minimumReadyEndpoints":minimum,"afterReadyEndpoints":replicas,"zeroReadyEndpointGap":True,"publicSuccessfulRequests":100,"operatorSuccessfulRequests":100,"failedRequests":0,"maxLatencyMs":500,"pendingReplacementObserved":pending,"coLocationObserved":colocated,"pdbEvictionBlocked":blocked,"endpointRemovalLatencyMs":1000 if timeline else None,"timelineReceiptSha256":H("e"),"cleanupReceiptSha256":H("f")})
 faults=[]
 for name,(alert,severity,minimum) in contract.ALERTS.items():
  a,b=times(max(600,minimum)); faults.append({"id":name,"alertId":alert,"severity":severity,"minimumObservedForSeconds":minimum,"injectedAtUtc":a,"completedAtUtc":b,"alertObserved":True,"notificationObserved":True,"canonicalObjectsMutated":False,"backendReceiptSha256":H("1"),"notificationReceiptSha256":H("2")})
 binding={"apiServerSha256":EXPECT.api_server_sha256,"kubeSystemUid":EXPECT.kube_system_uid,"namespaceUid":EXPECT.namespace_uid,"deploymentUid":EXPECT.deployment_uid,"hpaUid":EXPECT.hpa_uid,"publicServiceUid":EXPECT.public_service_uid,"operatorServiceUid":EXPECT.operator_service_uid,"pdbUid":EXPECT.pdb_uid,"sourceCommit":EXPECT.source_commit,"changeIdSha256":EXPECT.change_id_sha256,"manifestBundleSha256":EXPECT.manifest_bundle_sha256,"trafficEntrypointPolicySha256":EXPECT.traffic_entrypoint_policy_sha256,"serverObservedHpaSpec":copy.deepcopy(contract.EXPECTED_HPA_SPEC),"serverObservedHpaSpecSha256":EXPECT.server_observed_hpa_spec_sha256,"serverObservedHpaSpecReceiptSha256":H("5"),"serverObservedHpaSpecObservedAtUtc":end,"sourcePolicySha256":contract.file_sha(root/contract.SOURCE_POLICY_PATH),"livePolicySha256":contract.file_sha(root/contract.POLICY_PATH),"kubernetesVersion":"v1.36.1","hpaGeneration":5,"deploymentGeneration":7,"deploymentRevision":"42","imageDigest":image}
 hpa={"uid":EXPECT.hpa_uid,"generation":5,"observedGeneration":5,"minReplicas":2,"maxReplicas":8,"currentReplicas":replicas,"desiredReplicas":replicas,"conditions":[{"type":"AbleToScale","status":"True"},{"type":"ScalingActive","status":"True"},{"type":"ScalingLimited","status":"False"}],"observedAtUtc":end}
 deployment={"uid":EXPECT.deployment_uid,"generation":7,"observedGeneration":7,"specReplicas":replicas,"statusReplicas":replicas,"updatedReplicas":replicas,"readyReplicas":replicas,"availableReplicas":replicas,"unavailableReplicas":0,"revision":"42","imageDigest":image,"observedAtUtc":end}
 pdb={"uid":EXPECT.pdb_uid,"generation":3,"observedGeneration":3,"minAvailable":1,"currentHealthy":replicas,"desiredHealthy":1,"expectedPods":replicas,"disruptionsAllowed":replicas-1,"observedAtUtc":end}
 end_at=dt.datetime.fromisoformat(end.replace("Z","+00:00")); elastic_start=end_at-dt.timedelta(seconds=1200); peak_at=elastic_start+dt.timedelta(seconds=120); scaled_at=elastic_start+dt.timedelta(seconds=300); load_removed=elastic_start+dt.timedelta(seconds=360)
 iso=lambda value:value.isoformat().replace("+00:00","Z")
 baseline_replicas=min(replicas,6); scaled_replicas=baseline_replicas+1
 conditions=[{"type":"AbleToScale","status":"True"},{"type":"ScalingActive","status":"True"},{"type":"ScalingLimited","status":"False"}]
 def phase(name:str,observed:dt.datetime,count:int,cpu:int)->dict:
  return {"phase":name,"observedAtUtc":iso(observed),"hpaUid":EXPECT.hpa_uid,"hpaGeneration":5,"hpaObservedGeneration":5,"currentReplicas":count,"desiredReplicas":count,"deploymentSpecReplicas":count,"deploymentReadyReplicas":count,"publicReadyEndpoints":count,"operatorReadyEndpoints":count,"pdbExpectedPods":count,"pdbCurrentHealthy":count,"averageCpuUtilization":cpu,"metricSampleAgeSeconds":15,"missingMetricSamples":0,"conditions":copy.deepcopy(conditions)}
 elasticity={"metricType":"Resource","metricName":"cpu","targetAverageUtilization":65,"metricsApiIdentitySha256":H("b"),"loadGeneratorImage":"registry.example/hpa-load-generator@sha256:"+H("c"),"loadGeneratorReceiptSha256":H("d"),"startedAtUtc":iso(elastic_start),"peakUtilizationObservedAtUtc":iso(peak_at),"loadRemovedAtUtc":iso(load_removed),"completedAtUtc":end,"peakAverageCpuUtilization":90,"baseline":phase("baseline",elastic_start,baseline_replicas,40),"scaleUp":phase("scaleUp",scaled_at,scaled_replicas,90),"recovered":phase("recovered",end_at,baseline_replicas,35),"minimumReadyEndpoints":baseline_replicas,"maximumReadyEndpoints":scaled_replicas,"zeroReadyEndpointGap":True,"publicSuccessfulRequests":150,"operatorSuccessfulRequests":150,"failedRequests":0,"timelineReceiptSha256":H("e"),"cleanupReceiptSha256":H("f")}
 outage_start=end_at-dt.timedelta(seconds=1560); outage_scaled_at=outage_start+dt.timedelta(seconds=120); outage_load_removed=outage_start+dt.timedelta(seconds=180); outage_injected=outage_start+dt.timedelta(seconds=181); outage_observed=outage_injected+dt.timedelta(seconds=660); metrics_restored=outage_observed+dt.timedelta(seconds=1); metrics_recovered_at=outage_start+dt.timedelta(seconds=900)
 outage_conditions=[{"type":"AbleToScale","status":"True","reason":"ReadyForNewScale"},{"type":"ScalingActive","status":"False","reason":"FailedGetResourceMetric"},{"type":"ScalingLimited","status":"False","reason":"DesiredWithinRange"}]
 outage_phase={"phase":"outage","observedAtUtc":iso(outage_observed),"hpaUid":EXPECT.hpa_uid,"hpaGeneration":5,"hpaObservedGeneration":5,"currentReplicas":scaled_replicas,"desiredReplicas":scaled_replicas,"deploymentSpecReplicas":scaled_replicas,"deploymentReadyReplicas":scaled_replicas,"publicReadyEndpoints":scaled_replicas,"operatorReadyEndpoints":scaled_replicas,"pdbExpectedPods":scaled_replicas,"pdbCurrentHealthy":scaled_replicas,"averageCpuUtilization":None,"metricSampleObserved":False,"metricSampleAgeSeconds":None,"missingMetricSamples":scaled_replicas,"conditions":outage_conditions}
 metrics_outage={"metricType":"Resource","metricName":"cpu","targetAverageUtilization":65,"metricsApiIdentitySha256":H("b"),"loadGeneratorImage":"registry.example/hpa-load-generator@sha256:"+H("c"),"loadGeneratorReceiptSha256":H("d"),"startedAtUtc":iso(outage_start),"loadRemovedAtUtc":iso(outage_load_removed),"outageInjectedAtUtc":iso(outage_injected),"outageObservedAtUtc":iso(outage_observed),"metricsRestoredAtUtc":iso(metrics_restored),"metricsRecoveredAtUtc":iso(metrics_recovered_at),"completedAtUtc":end,"baseline":phase("baseline",outage_start,baseline_replicas,40),"scaleUp":phase("scaleUp",outage_scaled_at,scaled_replicas,90),"outage":outage_phase,"metricsRecovered":phase("metricsRecovered",metrics_recovered_at,scaled_replicas,35),"scaleDownRecovered":phase("scaleDownRecovered",end_at,baseline_replicas,35),"minimumReadyEndpoints":scaled_replicas,"maximumReadyEndpoints":scaled_replicas,"minimumHpaCurrentReplicasDuringOutage":scaled_replicas,"minimumHpaDesiredReplicasDuringOutage":scaled_replicas,"minimumDeploymentSpecReplicasDuringOutage":scaled_replicas,"minimumDeploymentReadyReplicasDuringOutage":scaled_replicas,"minimumPublicReadyEndpointsDuringOutage":scaled_replicas,"minimumOperatorReadyEndpointsDuringOutage":scaled_replicas,"zeroReadyEndpointGap":True,"publicSuccessfulRequests":150,"operatorSuccessfulRequests":150,"failedRequests":0,"outageInjectionReceiptSha256":H("1"),"outageObservationReceiptSha256":H("2"),"metricsRecoveryReceiptSha256":H("3"),"trafficTimelineReceiptSha256":H("4"),"cleanupReceiptSha256":H("5")}
 return {"schema":contract.EVIDENCE_SCHEMA,"generatedAtUtc":end,"binding":binding,"steadyState":{"observedAtUtc":end,"eligibleZoneCount":2,"eligibleNodeCount":2,"hpa":hpa,"deployment":deployment,"readyPods":pods,"services":services,"pdb":pdb},"elasticity":elasticity,"metricsOutage":metrics_outage,"scenarios":scenarios,"alerting":{"backendIdentitySha256":H("3"),"ruleSetSha256":H("4"),"engineHealthReceiptSha256":H("5"),"notificationRouteIdentitySha256":H("6"),"faults":faults},"custody":{"producerIdentitySha256":H("7"),"approverIdentitySha256":H("8"),"approvalReceiptSha256":H("9"),"protectedArtifactUriSha256":H("a"),"retentionDays":365,"repositoryFixture":False,"liveCluster":True,"protectedExternalRunner":True},"limitations":contract.LIMITATIONS}
def plus(value:str,seconds:int)->str:
 return (dt.datetime.fromisoformat(value.replace("Z","+00:00"))+dt.timedelta(seconds=seconds)).isoformat().replace("+00:00","Z")
def set_phase_count(phase:dict,count:int)->None:
 for field in ("currentReplicas","desiredReplicas","deploymentSpecReplicas","deploymentReadyReplicas","publicReadyEndpoints","operatorReadyEndpoints","pdbExpectedPods","pdbCurrentHealthy"): phase[field]=count
def set_condition(phase:dict,kind:str,status:str)->None:
 next(item for item in phase["conditions"] if item["type"]==kind)["status"]=status
class ContractTests(unittest.TestCase):
 def make_root(self):
  temp=tempfile.TemporaryDirectory(); root=Path(temp.name)
  for rel in FILES:
   target=root/rel; target.parent.mkdir(parents=True,exist_ok=True); shutil.copy2(ROOT/rel,target)
  return temp,root
 def validate_fixture(self,replicas:int=4):
  temp,root=self.make_root()
  with temp: contract.validate_evidence_document(fixture(root,replicas),EXPECT,root)
 def evidence_mutation(self,mutator,pattern,replicas:int=4):
  temp,root=self.make_root()
  with temp:
   evidence=fixture(root,replicas); mutator(evidence)
   with self.assertRaisesRegex(ValueError,pattern): contract.validate_evidence_document(evidence,EXPECT,root)
 def policy_mutation(self,mutator,pattern,source:bool=False):
  temp,root=self.make_root()
  with temp:
   path=root/(contract.SOURCE_POLICY_PATH if source else contract.POLICY_PATH); policy=json.loads(path.read_text()); mutator(policy); path.write_text(json.dumps(policy),encoding="utf-8")
   with self.assertRaisesRegex(ValueError,pattern): contract.validate_repository(root)
 def test_repository_contract(self): contract.validate_repository(ROOT)
 def test_valid_two_replica_boundary(self): self.validate_fixture(2)
 def test_valid_four_replica_default(self): self.validate_fixture(4)
 def test_valid_eight_replica_boundary_on_two_domains(self): self.validate_fixture(8)
 def test_policy_scenario_removed(self): self.policy_mutation(lambda p:p["requiredScenarios"].pop(),"scenario")
 def test_policy_softens_pending(self): self.policy_mutation(lambda p:p["requiredScenarios"][6].update(pendingReplacementObserved=False),"scenario")
 def test_policy_fixed_steady_minimum(self): self.policy_mutation(lambda p:p["requiredScenarios"][0].update(minimumReadyEndpoints=2),"scenario")
 def test_policy_omits_hpa_expectation(self): self.policy_mutation(lambda p:p["externalBinding"]["requiredExpectations"].remove("hpa_uid"),"external expectations")
 def test_policy_omits_runtime_hpa_spec_expectation(self): self.policy_mutation(lambda p:p["externalBinding"]["requiredExpectations"].remove("server_observed_hpa_spec_sha256"),"external expectations")
 def test_policy_runtime_hpa_spec_opt_out(self): self.policy_mutation(lambda p:p["runtimeHpaSpec"].update(required=False),"runtime HPA spec policy")
 def test_policy_runtime_hpa_digest_expectation_opt_out(self): self.policy_mutation(lambda p:p["externalBinding"].update(serverObservedHpaSpecDigestMustBeIndependentlySupplied=False),"external binding safeguards")
 def test_source_policy_schema_drift(self): self.policy_mutation(lambda p:p.update(schema="coding-agent-kubernetes-api-failure-domain-availability-policy/v5"),"source availability policy schema",True)
 def test_source_policy_taint_eligibility_opt_out(self): self.policy_mutation(lambda p:p["failureDomains"][0].update(nodeTaintsPolicy="Ignore"),"source topology-spread eligible-domain policy",True)
 def test_source_policy_revision_scope_removal(self): self.policy_mutation(lambda p:p["failureDomains"][1].update(matchLabelKeys=[]),"source topology-spread eligible-domain policy",True)
 def test_source_policy_runtime_hpa_spec_opt_out(self): self.policy_mutation(lambda p:p["runtimeHpaSpecAcceptance"].update(required=False),"source runtime HPA spec acceptance",True)
 def test_source_policy_runtime_hpa_behavior_drift(self): self.policy_mutation(lambda p:p["runtimeHpaSpecAcceptance"]["serverObservedSpec"]["behavior"]["scaleDown"].update(stabilizationWindowSeconds=300),"source runtime HPA spec acceptance",True)
 def test_source_policy_omits_hpa_evidence(self): self.policy_mutation(lambda p:p["liveAcceptance"]["requiredEvidenceFields"].remove("hpa_uid_generation_bounds_current_desired_replicas_and_conditions"),"source policy live evidence",True)
 def test_source_policy_omits_runtime_hpa_spec_evidence(self): self.policy_mutation(lambda p:p["liveAcceptance"]["requiredEvidenceFields"].remove("server_observed_hpa_spec_fields_digest_uid_generation_timestamp_and_protected_api_receipt"),"source policy live evidence",True)
 def test_policy_removes_alert_fault(self): self.policy_mutation(lambda p:p["alerting"]["requiredFaults"].pop(),"alert fault")
 def test_policy_allows_fixture(self): self.policy_mutation(lambda p:p["custody"].update(repositoryFixtureMaySatisfyProductionAcceptance=True),"custody")
 def test_policy_elasticity_missing(self): self.policy_mutation(lambda p:p.pop("elasticity"),"policy")
 def test_policy_elasticity_drift(self): self.policy_mutation(lambda p:p["elasticity"].update(maximumStartingReplicas=7),"elasticity policy")
 def test_policy_metrics_outage_continuous_floor_opt_out(self): self.policy_mutation(lambda p:p["metricsOutage"].update(continuousReplicaAndEndpointFloorEvidenceRequired=False),"metrics outage policy")
 def test_source_policy_metrics_outage_continuous_floor_opt_out(self): self.policy_mutation(lambda p:p["metricsOutageAcceptance"].update(continuousReplicaAndEndpointFloorEvidenceRequired=False),"source policy metrics outage acceptance",True)
 def test_evidence_elasticity_missing(self): self.evidence_mutation(lambda e:e.pop("elasticity"),"missing")
 def test_elasticity_unpinned_load_generator(self): self.evidence_mutation(lambda e:e["elasticity"].update(loadGeneratorImage="load:latest"),"load generator image")
 def test_elasticity_zero_load_generator_digest(self): self.evidence_mutation(lambda e:e["elasticity"].update(loadGeneratorImage="registry.example/load@sha256:"+"0"*64),"load generator image")
 def test_elasticity_metrics_identity_not_sha(self): self.evidence_mutation(lambda e:e["elasticity"].update(metricsApiIdentitySha256="metrics-api"),"metrics API identity")
 def test_elasticity_stale_hpa_generation(self): self.evidence_mutation(lambda e:e["elasticity"]["scaleUp"].update(hpaObservedGeneration=4),"HPA status is stale")
 def test_elasticity_hpa_generation_drift(self): self.evidence_mutation(lambda e:e["elasticity"]["recovered"].update(hpaGeneration=6),"HPA generation")
 def test_elasticity_phase_count_not_converged(self): self.evidence_mutation(lambda e:e["elasticity"]["scaleUp"].update(deploymentReadyReplicas=e["elasticity"]["scaleUp"]["currentReplicas"]-1),"convergence")
 def test_elasticity_missing_metric_sample(self): self.evidence_mutation(lambda e:e["elasticity"]["scaleUp"].update(missingMetricSamples=1),"missing metrics")
 def test_elasticity_stale_metric_sample(self): self.evidence_mutation(lambda e:e["elasticity"]["scaleUp"].update(metricSampleAgeSeconds=61),"metric sample age")
 def test_elasticity_scaling_limited_is_not_success(self): self.evidence_mutation(lambda e:set_condition(e["elasticity"]["scaleUp"],"ScalingLimited","True"),"non-limited scaling loop")
 def test_elasticity_scale_up_requires_growth(self): self.evidence_mutation(lambda e:(set_phase_count(e["elasticity"]["scaleUp"],e["elasticity"]["baseline"]["currentReplicas"]),e["elasticity"].update(maximumReadyEndpoints=e["elasticity"]["baseline"]["currentReplicas"])),"replica transition")
 def test_elasticity_scale_up_cannot_use_eight_replica_ceiling(self): self.evidence_mutation(lambda e:(set_phase_count(e["elasticity"]["scaleUp"],8),e["elasticity"].update(maximumReadyEndpoints=8)),"replica transition")
 def test_elasticity_scale_up_deadline(self):
  def mutate(e):
   start=e["elasticity"]["startedAtUtc"]; e["elasticity"]["scaleUp"]["observedAtUtc"]=plus(start,601); e["elasticity"]["loadRemovedAtUtc"]=plus(start,602); recovered=plus(start,1202); e["elasticity"]["recovered"]["observedAtUtc"]=recovered; e["elasticity"]["completedAtUtc"]=recovered; e["generatedAtUtc"]=recovered
  self.evidence_mutation(mutate,"scale-up exceeded")
 def test_elasticity_scale_down_stabilization_floor(self): self.evidence_mutation(lambda e:e["elasticity"].update(loadRemovedAtUtc=plus(e["elasticity"]["completedAtUtc"],-599)),"stabilization floor")
 def test_elasticity_scale_down_deadline(self):
  def mutate(e):
   end=e["elasticity"]["completedAtUtc"]; start=plus(end,-1800); e["elasticity"]["startedAtUtc"]=start; e["elasticity"]["baseline"]["observedAtUtc"]=start; e["elasticity"]["peakUtilizationObservedAtUtc"]=plus(end,-1700); e["elasticity"]["scaleUp"]["observedAtUtc"]=plus(end,-1600); e["elasticity"]["loadRemovedAtUtc"]=plus(end,-1201)
  self.evidence_mutation(mutate,"1200-second deadline")
 def test_elasticity_must_return_to_baseline(self): self.evidence_mutation(lambda e:set_phase_count(e["elasticity"]["recovered"],e["elasticity"]["scaleUp"]["currentReplicas"]),"replica transition")
 def test_elasticity_cpu_must_cross_target(self): self.evidence_mutation(lambda e:e["elasticity"].update(peakAverageCpuUtilization=65),"peak average CPU utilization")
 def test_elasticity_endpoint_floor_cannot_drop(self): self.evidence_mutation(lambda e:e["elasticity"].update(minimumReadyEndpoints=e["elasticity"]["baseline"]["currentReplicas"]-1),"endpoint floor")
 def test_elasticity_failed_request(self): self.evidence_mutation(lambda e:e["elasticity"].update(failedRequests=1),"failed requests")
 def test_elasticity_timestamp_order(self): self.evidence_mutation(lambda e:e["elasticity"].update(peakUtilizationObservedAtUtc=plus(e["elasticity"]["scaleUp"]["observedAtUtc"],1)),"phase timestamps")
 def test_elasticity_invalid_timeline_receipt(self): self.evidence_mutation(lambda e:e["elasticity"].update(timelineReceiptSha256="not-a-digest"),"timeline receipt")
 def test_metrics_outage_missing(self): self.evidence_mutation(lambda e:e.pop("metricsOutage"),"keys differ")
 def test_metrics_outage_observation_too_short(self):
  self.evidence_mutation(lambda e:e["metricsOutage"].update(outageInjectedAtUtc=plus(e["metricsOutage"]["outageObservedAtUtc"],-659)),"between 660 and 900")
 def test_metrics_outage_observation_too_long(self):
  def mutate(e):
   x=e["metricsOutage"]; observed=plus(x["outageInjectedAtUtc"],901); restored=plus(observed,1); recovered=plus(restored,60); completed=plus(recovered,600); x.update(outageObservedAtUtc=observed,metricsRestoredAtUtc=restored,metricsRecoveredAtUtc=recovered,completedAtUtc=completed); x["outage"]["observedAtUtc"]=observed; x["metricsRecovered"]["observedAtUtc"]=recovered; x["scaleDownRecovered"]["observedAtUtc"]=completed; e["generatedAtUtc"]=completed
  self.evidence_mutation(mutate,"between 660 and 900")
 def test_metrics_outage_replica_decrease(self): self.evidence_mutation(lambda e:(set_phase_count(e["metricsOutage"]["outage"],e["metricsOutage"]["scaleUp"]["currentReplicas"]-1),e["metricsOutage"]["outage"].update(missingMetricSamples=e["metricsOutage"]["scaleUp"]["currentReplicas"]-1)),"hold the scaled count")
 def test_metrics_outage_endpoint_floor_decrease(self): self.evidence_mutation(lambda e:e["metricsOutage"].update(minimumReadyEndpoints=e["metricsOutage"]["scaleUp"]["currentReplicas"]-1),"endpoint floor")
 def test_metrics_outage_continuous_replica_and_endpoint_floor_decrease(self):
  fields=("minimumHpaCurrentReplicasDuringOutage","minimumHpaDesiredReplicasDuringOutage","minimumDeploymentSpecReplicasDuringOutage","minimumDeploymentReadyReplicasDuringOutage","minimumPublicReadyEndpointsDuringOutage","minimumOperatorReadyEndpointsDuringOutage")
  for field in fields:
   with self.subTest(field=field): self.evidence_mutation(lambda e,field=field:e["metricsOutage"].update({field:e["metricsOutage"]["scaleUp"]["currentReplicas"]-1}),"continuous replica and endpoint floor")
 def test_metrics_outage_continuous_floor_field_missing(self): self.evidence_mutation(lambda e:e["metricsOutage"].pop("minimumHpaCurrentReplicasDuringOutage"),"keys differ")
 def test_metrics_outage_scaling_active_must_be_false(self): self.evidence_mutation(lambda e:set_condition(e["metricsOutage"]["outage"],"ScalingActive","True"),"FailedGetResourceMetric")
 def test_metrics_outage_reason_is_exact(self): self.evidence_mutation(lambda e:next(c for c in e["metricsOutage"]["outage"]["conditions"] if c["type"]=="ScalingActive").update(reason="FailedComputeMetricsReplicas"),"FailedGetResourceMetric")
 def test_metrics_outage_stale_sample_is_not_absent(self): self.evidence_mutation(lambda e:e["metricsOutage"]["outage"].update(metricSampleObserved=True,metricSampleAgeSeconds=120,averageCpuUtilization=35),"absent metric sample")
 def test_metrics_outage_hpa_uid_drift(self): self.evidence_mutation(lambda e:e["metricsOutage"]["outage"].update(hpaUid=U[0]),"HPA UID expectation")
 def test_metrics_outage_hpa_generation_drift(self): self.evidence_mutation(lambda e:e["metricsOutage"]["outage"].update(hpaGeneration=6,hpaObservedGeneration=6),"HPA generation")
 def test_metrics_outage_metrics_not_restored(self): self.evidence_mutation(lambda e:e["metricsOutage"]["metricsRecovered"].update(missingMetricSamples=1),"missing metrics")
 def test_metrics_outage_restoration_cannot_extend_beyond_window(self):
  def mutate(e):
   x=e["metricsOutage"]; restored=plus(x["outageInjectedAtUtc"],901); recovered=plus(restored,60); completed=plus(recovered,600); x.update(metricsRestoredAtUtc=restored,metricsRecoveredAtUtc=recovered,completedAtUtc=completed); x["metricsRecovered"]["observedAtUtc"]=recovered; x["scaleDownRecovered"]["observedAtUtc"]=completed; e["generatedAtUtc"]=completed
  self.evidence_mutation(mutate,"between 660 and 900")
 def test_metrics_outage_prerequisite_scale_up_deadline(self): self.evidence_mutation(lambda e:e["metricsOutage"]["scaleUp"].update(observedAtUtc=plus(e["metricsOutage"]["startedAtUtc"],601)),"prerequisite scale-up")
 def test_metrics_outage_recovery_deadline(self):
  def mutate(e):
   x=e["metricsOutage"]; recovered=plus(x["metricsRestoredAtUtc"],301); completed=plus(recovered,600); x.update(metricsRecoveredAtUtc=recovered,completedAtUtc=completed); x["metricsRecovered"]["observedAtUtc"]=recovered; x["scaleDownRecovered"]["observedAtUtc"]=completed; e["generatedAtUtc"]=completed
  self.evidence_mutation(mutate,"300-second deadline")
 def test_metrics_outage_recovered_sample_stale(self): self.evidence_mutation(lambda e:e["metricsOutage"]["metricsRecovered"].update(metricSampleAgeSeconds=61),"metric sample age")
 def test_metrics_outage_early_post_recovery_scale_down(self):
  def mutate(e):
   x=e["metricsOutage"]; completed=plus(x["metricsRecoveredAtUtc"],599); x["completedAtUtc"]=completed; x["scaleDownRecovered"]["observedAtUtc"]=completed
  self.evidence_mutation(mutate,"post-recovery 600-second stabilization")
 def test_metrics_outage_failed_request(self): self.evidence_mutation(lambda e:e["metricsOutage"].update(failedRequests=1),"failed requests")
 def test_metrics_outage_endpoint_gap(self): self.evidence_mutation(lambda e:e["metricsOutage"].update(zeroReadyEndpointGap=False),"endpoint continuity")
 def test_metrics_outage_missing_receipt(self): self.evidence_mutation(lambda e:e["metricsOutage"].update(metricsRecoveryReceiptSha256=""),"metricsRecoveryReceiptSha256")
 def test_metrics_outage_alert_missing(self): self.evidence_mutation(lambda e:e["alerting"]["faults"].pop(next(i for i,f in enumerate(e["alerting"]["faults"]) if f["id"]=="api-hpa-metrics-unavailable")),"alert fault set")
 def test_extra_evidence_key(self): self.evidence_mutation(lambda e:e.update(extra=True),"keys differ")
 def test_deployment_uid_mismatch(self): self.evidence_mutation(lambda e:e["binding"].update(deploymentUid=U[0]),"deployment expectation")
 def test_hpa_uid_expectation_mismatch(self): self.evidence_mutation(lambda e:e["binding"].update(hpaUid=U[0]),"HPA expectation")
 def test_runtime_hpa_spec_missing(self): self.evidence_mutation(lambda e:e["binding"].pop("serverObservedHpaSpec"),"missing")
 def test_runtime_hpa_spec_field_drift(self): self.evidence_mutation(lambda e:e["binding"]["serverObservedHpaSpec"].update(maxReplicas=9),"server-observed HPA spec fields")
 def test_runtime_hpa_spec_admission_behavior_drift(self): self.evidence_mutation(lambda e:e["binding"]["serverObservedHpaSpec"]["behavior"]["scaleDown"].update(stabilizationWindowSeconds=300),"server-observed HPA spec fields")
 def test_runtime_hpa_spec_digest_mismatch(self): self.evidence_mutation(lambda e:e["binding"].update(serverObservedHpaSpecSha256=H("f")),"canonical digest")
 def test_runtime_hpa_spec_external_expectation_mismatch(self):
  temp,root=self.make_root()
  with temp:
   unexpected=EXPECT._replace(server_observed_hpa_spec_sha256=H("f"))
   with self.assertRaisesRegex(ValueError,"external expectation"): contract.validate_evidence_document(fixture(root),unexpected,root)
 def test_runtime_hpa_spec_receipt_missing(self): self.evidence_mutation(lambda e:e["binding"].update(serverObservedHpaSpecReceiptSha256=""),"API receipt")
 def test_runtime_hpa_spec_generation_mismatch(self): self.evidence_mutation(lambda e:e["binding"].update(hpaGeneration=6),"HPA binding generation")
 def test_runtime_hpa_spec_timestamp_mismatch(self): self.evidence_mutation(lambda e:e["binding"].update(serverObservedHpaSpecObservedAtUtc=plus(e["steadyState"]["observedAtUtc"],-1)),"observation timestamp")
 def test_hpa_observation_uid_mismatch(self): self.evidence_mutation(lambda e:e["steadyState"]["hpa"].update(uid=U[0]),"HPA UID expectation")
 def test_source_policy_digest_mismatch(self): self.evidence_mutation(lambda e:e["binding"].update(sourcePolicySha256=H("f")),"source policy digest")
 def test_unpinned_image(self): self.evidence_mutation(lambda e:e["binding"].update(imageDigest="api:latest"),"digest-pinned")
 def test_zero_image_digest(self): self.evidence_mutation(lambda e:e["binding"].update(imageDigest="registry.example/api@sha256:"+"0"*64),"non-zero")
 def test_old_kubernetes(self): self.evidence_mutation(lambda e:e["binding"].update(kubernetesVersion="v1.35.9"),"v1.36.0")
 def test_hpa_below_minimum(self): self.evidence_mutation(lambda e:e["steadyState"]["hpa"].update(currentReplicas=1,desiredReplicas=1),r"\[2, 8\]")
 def test_hpa_above_maximum(self): self.evidence_mutation(lambda e:e["steadyState"]["hpa"].update(currentReplicas=9,desiredReplicas=9),r"\[2, 8\]")
 def test_hpa_current_desired_mismatch(self): self.evidence_mutation(lambda e:e["steadyState"]["hpa"].update(currentReplicas=3),"converge")
 def test_hpa_stale_status(self): self.evidence_mutation(lambda e:e["steadyState"]["hpa"].update(observedGeneration=4),"HPA status is stale")
 def test_hpa_inactive_scaling(self): self.evidence_mutation(lambda e:next(c for c in e["steadyState"]["hpa"]["conditions"] if c["type"]=="ScalingActive").update(status="False"),"scaling loop")
 def test_deployment_spec_replica_mismatch(self): self.evidence_mutation(lambda e:e["steadyState"]["deployment"].update(specReplicas=3),"specReplicas convergence")
 def test_deployment_ready_replica_mismatch(self): self.evidence_mutation(lambda e:e["steadyState"]["deployment"].update(readyReplicas=3),"readyReplicas convergence")
 def test_deployment_stale_status(self): self.evidence_mutation(lambda e:e["steadyState"]["deployment"].update(observedGeneration=6),"Deployment status is stale")
 def test_deployment_binding_generation_mismatch(self): self.evidence_mutation(lambda e:e["steadyState"]["deployment"].update(generation=8,observedGeneration=8),"binding generation")
 def test_ready_pod_count_mismatch(self): self.evidence_mutation(lambda e:e["steadyState"]["readyPods"].pop(),"ready pod count")
 def test_single_node(self): self.evidence_mutation(lambda e:[p.update(nodeUid=e["steadyState"]["readyPods"][0]["nodeUid"],nodeNameSha256=e["steadyState"]["readyPods"][0]["nodeNameSha256"],zoneSha256=e["steadyState"]["readyPods"][0]["zoneSha256"]) for p in e["steadyState"]["readyPods"]],"at least two distinct")
 def test_single_zone(self): self.evidence_mutation(lambda e:[p.update(zoneSha256=e["steadyState"]["readyPods"][0]["zoneSha256"]) for p in e["steadyState"]["readyPods"]],"at least two distinct")
 def test_conflicting_node_identity(self): self.evidence_mutation(lambda e:e["steadyState"]["readyPods"][2].update(nodeUid=e["steadyState"]["readyPods"][0]["nodeUid"],nodeNameSha256=H("f")),"one node UID")
 def test_service_endpoint_loss(self): self.evidence_mutation(lambda e:e["steadyState"]["services"][0].update(readyEndpoints=3),"ready endpoints")
 def test_service_serving_drift(self): self.evidence_mutation(lambda e:e["steadyState"]["services"][1].update(servingEndpoints=3),"serving endpoints")
 def test_duplicate_endpoint_slice(self): self.evidence_mutation(lambda e:e["steadyState"]["services"][1].update(endpointSliceUid=e["steadyState"]["services"][0]["endpointSliceUid"]),"distinct EndpointSlice")
 def test_pdb_drift(self): self.evidence_mutation(lambda e:e["steadyState"]["pdb"].update(minAvailable=0),"PDB minAvailable")
 def test_pdb_current_healthy_drift(self): self.evidence_mutation(lambda e:e["steadyState"]["pdb"].update(currentHealthy=3),"PDB currentHealthy")
 def test_pdb_expected_pods_drift(self): self.evidence_mutation(lambda e:e["steadyState"]["pdb"].update(expectedPods=3),"PDB expectedPods")
 def test_pdb_disruption_count_drift(self): self.evidence_mutation(lambda e:e["steadyState"]["pdb"].update(disruptionsAllowed=2),"PDB disruptionsAllowed")
 def test_pdb_stale_status(self): self.evidence_mutation(lambda e:e["steadyState"]["pdb"].update(observedGeneration=2),"PDB status is stale")
 def test_missing_scenario(self): self.evidence_mutation(lambda e:e["scenarios"].pop(),"scenario set")
 def test_scenario_before_baseline_drift(self): self.evidence_mutation(lambda e:e["scenarios"][1].update(beforeReadyEndpoints=3),"steady replica baseline")
 def test_scenario_after_baseline_drift(self): self.evidence_mutation(lambda e:e["scenarios"][1].update(afterReadyEndpoints=3),"steady replica baseline")
 def test_steady_scenario_minimum_drift(self): self.evidence_mutation(lambda e:e["scenarios"][0].update(minimumReadyEndpoints=3),"minimum endpoints must equal")
 def test_failure_scenario_zero_minimum(self): self.evidence_mutation(lambda e:e["scenarios"][1].update(minimumReadyEndpoints=0),"continuity floor")
 def test_ready_endpoint_gap(self): self.evidence_mutation(lambda e:e["scenarios"][1].update(zeroReadyEndpointGap=False),"endpoint continuity")
 def test_failed_request(self): self.evidence_mutation(lambda e:e["scenarios"][2].update(failedRequests=1),"failed requests")
 def test_colocation(self): self.evidence_mutation(lambda e:e["scenarios"][6].update(coLocationObserved=True),"fail-closed flags")
 def test_pending_not_observed(self): self.evidence_mutation(lambda e:e["scenarios"][6].update(pendingReplacementObserved=False),"fail-closed flags")
 def test_pdb_eviction_not_blocked(self): self.evidence_mutation(lambda e:e["scenarios"][5].update(pdbEvictionBlocked=False),"fail-closed flags")
 def test_endpoint_removal_unbounded(self): self.evidence_mutation(lambda e:e["scenarios"][7].update(endpointRemovalLatencyMs=120001),"endpoint removal latency")
 def test_alert_not_observed(self): self.evidence_mutation(lambda e:e["alerting"]["faults"][0].update(alertObserved=False),"observation")
 def test_notification_not_observed(self): self.evidence_mutation(lambda e:e["alerting"]["faults"][0].update(notificationObserved=False),"observation")
 def test_fault_mutates_objects(self): self.evidence_mutation(lambda e:e["alerting"]["faults"][0].update(canonicalObjectsMutated=True),"observation")
 def test_self_approval(self): self.evidence_mutation(lambda e:e["custody"].update(approverIdentitySha256=e["custody"]["producerIdentitySha256"]),"independent")
 def test_repository_fixture(self): self.evidence_mutation(lambda e:e["custody"].update(repositoryFixture=True),"custody environment")
 def test_sensitive_raw_node_name(self): self.evidence_mutation(lambda e:e["steadyState"]["readyPods"][0].update(nodeName="worker-a"),"forbidden")
 def test_exact_sidecar_and_extra_file(self):
  temp,root=self.make_root()
  with temp:
   directory=root/"outside-evidence"; directory.mkdir(); data=(json.dumps(fixture(root),sort_keys=True,separators=(",",":"))+"\n").encode(); (directory/contract.EVIDENCE_NAME).write_bytes(data); (directory/contract.SIDECAR_NAME).write_bytes(f"{hashlib.sha256(data).hexdigest()}  {contract.EVIDENCE_NAME}\n".encode())
   contract.validate_evidence_directory(directory,EXPECT,root); (directory/"extra").write_text("x")
   with self.assertRaisesRegex(ValueError,"contain only"): contract.validate_evidence_directory(directory,EXPECT,root)
 def test_duplicate_json_key(self):
  with self.assertRaisesRegex(ValueError,"duplicate"): contract.parse('{"schema":"a","schema":"b"}',"evidence")
if __name__=="__main__": unittest.main()
