from __future__ import annotations
import copy, hashlib, importlib.util, json, shutil, tempfile, unittest
from pathlib import Path

ROOT=Path(__file__).resolve().parents[3]
PATH=ROOT/"tools/ci/validate_namespace_resource_governance_live_acceptance.py"
SPEC=importlib.util.spec_from_file_location("namespace_governance_live_acceptance",PATH); assert SPEC and SPEC.loader
contract=importlib.util.module_from_spec(SPEC); SPEC.loader.exec_module(contract)
FILES=(contract.POLICY_PATH,contract.GOVERNANCE_POLICY_PATH,contract.ALERT_POLICY_PATH,contract.README_PATH,contract.DEPLOYMENT_DOC_PATH,contract.RUNBOOK_PATH,contract.REFERENCE_PATH,*contract.WORKFLOWS)
H=lambda c:c*64
EXPECT=contract.EvidenceExpectations(H("1"),"11111111-1111-4111-8111-111111111111","22222222-2222-4222-8222-222222222222","33333333-3333-4333-8333-333333333333","44444444-4444-4444-8444-444444444444","a"*40,H("2"))

def fixture(root:Path)->dict:
    governance=json.loads((root/contract.GOVERNANCE_POLICY_PATH).read_text(encoding="utf-8")); policy=json.loads((root/contract.POLICY_PATH).read_text(encoding="utf-8"))
    hard=governance["resourceQuota"]["hard"]; used={k:"0" for k in hard}; used.update(contract.PROTECTED)
    at="2026-09-01T04:00:00Z"; later="2026-09-01T04:30:00Z"
    scenarios=[]
    for item in policy["admissionScenarios"]:
        scenarios.append({"scenarioId":item["id"],"result":"passed","decision":item["decision"],"httpStatus":item["httpStatus"],"startedAtUtc":at,"completedAtUtc":later,"facts":item["facts"],"apiAuditReceiptSha256":H("3"),"eventReceiptSha256":H("4"),"objectIdentityReceiptSha256":H("5"),"cleanupVerified":True,"quotaBypassAttempted":False,"quotaMutationObserved":False})
    faults=[]
    for item in policy["alertBackendEvidence"]["syntheticFaults"]:
        observed=item["id"]!="duplicate-scrape-series"
        faults.append({"faultId":item["id"],"result":"passed","alertId":item["alertId"],"severity":item["severity"],"observedForSeconds":item["minimumObservedForSeconds"],"injectedAtUtc":at,"completedAtUtc":later,"alertObserved":observed,"notificationObserved":observed,"backendReceiptSha256":H("6"),"notificationReceiptSha256":H("7"),"canonicalObjectsMutated":False})
    integrity=lambda u:{"beforeUid":u,"afterUid":u,"beforeGeneration":1,"afterGeneration":1,"beforeSpecSha256":H("8"),"afterSpecSha256":H("8"),"mutationAttempted":False,"mutationObserved":False}
    return {"schema":contract.EVIDENCE_SCHEMA,"result":"passed","observedAtUtc":later,"sourceCommit":EXPECT.source_commit,"changeIdSha256":EXPECT.change_id_sha256,
      "target":{"apiServerSha256":EXPECT.api_server_sha256,"kubeSystemUid":EXPECT.kube_system_uid,"namespace":"coding-agent-system","namespaceUid":EXPECT.namespace_uid,"kubernetesVersion":"v1.36.1","contextSha256":H("9")},
      "governanceObjects":{"resourceQuota":{"name":"coding-agent-namespace-budget","uid":EXPECT.resourcequota_uid,"generation":1,"specHard":copy.deepcopy(hard),"statusHard":copy.deepcopy(hard),"statusUsed":used,"observedAtUtc":at,"objectReceiptSha256":H("a")},"limitRange":{"name":"coding-agent-container-boundaries","uid":EXPECT.limitrange_uid,"generation":1,"limits":governance["limitRange"]["limits"],"observedAtUtc":at,"objectReceiptSha256":H("b")}},
      "objectIntegrity":{"resourceQuota":integrity(EXPECT.resourcequota_uid),"limitRange":integrity(EXPECT.limitrange_uid)},"admissionScenarios":scenarios,
      "alertBackend":{"adapterKind":"prometheus-compatible","adapterConfigSha256":H("c"),"kubeStateMetricsImage":"registry.k8s.io/kube-state-metrics/kube-state-metrics@sha256:"+H("d"),"kubeStateMetricsConfigSha256":H("e"),"alertEngineIdentitySha256":H("f"),"notificationRouteIdentitySha256":H("1"),"hardUsedMappingReceiptSha256":H("2"),"duplicateSeriesReductionReceiptSha256":H("3"),"alertEngineSelfMonitoringHealthy":True,"independentNotificationPath":True},
      "syntheticAlertScenarios":faults,"custody":{"producerIdentitySha256":H("4"),"approverIdentitySha256":H("5"),"approvalReceiptSha256":H("6"),"protectedArtifactUriSha256":H("7"),"retentionDays":365,"repositoryFixture":False,"liveCluster":True,"protectedExternalRunner":True},
      "limitations":["ResourceQuota status.used is not infrastructure or workload capacity proof.","Metric alerts are not API-server admission receipts.","This artifact does not replace independent GitHub, Azure, SQL, OIDC, Sigstore, GHCR, or end-to-end production acceptance."]}

class NamespaceGovernanceLiveAcceptanceTests(unittest.TestCase):
    def make_root(self):
        temp=tempfile.TemporaryDirectory(); root=Path(temp.name)
        for relative in FILES:
            target=root/relative; target.parent.mkdir(parents=True,exist_ok=True); shutil.copyfile(ROOT/relative,target)
        return temp,root
    def evidence_mutation(self,mutate,expected):
        temp,root=self.make_root()
        with temp:
            value=fixture(root); mutate(value)
            with self.assertRaisesRegex(ValueError,expected): contract.validate_evidence_document(value,EXPECT,root)
    def policy_mutation(self,mutate,expected):
        temp,root=self.make_root()
        with temp:
            path=root/contract.POLICY_PATH; value=json.loads(path.read_text(encoding="utf-8")); mutate(value); path.write_text(json.dumps(value),encoding="utf-8")
            with self.assertRaisesRegex(ValueError,expected): contract.validate_repository(root)
    def test_repository_contract_passes(self): contract.validate_repository(ROOT)
    def test_valid_evidence_passes(self): contract.validate_evidence_document(fixture(ROOT),EXPECT,ROOT)
    def test_rejects_policy_schema_drift(self): self.policy_mutation(lambda p:p.update(schema="v2"),"policy schema")
    def test_rejects_external_expectation_removal(self): self.policy_mutation(lambda p:p["targetBinding"]["externalExpectationsRequired"].pop(),"external expectations")
    def test_rejects_policy_scenario_removal(self): self.policy_mutation(lambda p:p["admissionScenarios"].pop(),"policy scenarios")
    def test_rejects_policy_fault_removal(self): self.policy_mutation(lambda p:p["alertBackendEvidence"]["syntheticFaults"].pop(),"policy faults")
    def test_rejects_nested_policy_extension(self): self.policy_mutation(lambda p:p["targetBinding"].update(unreviewed=True),"target binding keys")
    def test_rejects_repository_fixture_authority(self): self.policy_mutation(lambda p:p["custody"].update(repositoryFixtureMaySatisfyProductionAcceptance=True),"custody")
    def test_rejects_extra_evidence_key(self): self.evidence_mutation(lambda e:e.update(extra=True),"evidence keys")
    def test_rejects_source_commit_mismatch(self): self.evidence_mutation(lambda e:e.update(sourceCommit="b"*40),"source commit")
    def test_rejects_namespace_uid_mismatch(self): self.evidence_mutation(lambda e:e["target"].update(namespaceUid="55555555-5555-4555-8555-555555555555"),"namespace UID")
    def test_rejects_kubernetes_version_drift(self): self.evidence_mutation(lambda e:e["target"].update(kubernetesVersion="v1.37.0"),"v1.36")
    def test_rejects_quota_hard_drift(self): self.evidence_mutation(lambda e:e["governanceObjects"]["resourceQuota"]["statusHard"].update({"count/pods":"9"}),"quota status.hard")
    def test_rejects_missing_used_key(self): self.evidence_mutation(lambda e:e["governanceObjects"]["resourceQuota"]["statusUsed"].pop("count/pods"),"cover canonical hard")
    def test_rejects_protected_used_drift(self): self.evidence_mutation(lambda e:e["governanceObjects"]["resourceQuota"]["statusUsed"].update({"services.nodeports":"1"}),"protected status.used")
    def test_rejects_limitrange_drift(self): self.evidence_mutation(lambda e:e["governanceObjects"]["limitRange"]["limits"].pop(),"LimitRange limits")
    def test_rejects_integrity_generation_change(self): self.evidence_mutation(lambda e:e["objectIntegrity"]["resourceQuota"].update(afterGeneration=2),"generation")
    def test_rejects_integrity_mutation_attempt(self): self.evidence_mutation(lambda e:e["objectIntegrity"]["limitRange"].update(mutationAttempted=True),"mutation attempted")
    def test_rejects_missing_admission_scenario(self): self.evidence_mutation(lambda e:e["admissionScenarios"].pop(),"every scenario")
    def test_rejects_denial_status_drift(self): self.evidence_mutation(lambda e:next(x for x in e["admissionScenarios"] if x["decision"]=="denied").update(httpStatus=200),"outcome")
    def test_rejects_quota_bypass(self): self.evidence_mutation(lambda e:e["admissionScenarios"][0].update(quotaBypassAttempted=True),"bypass")
    def test_rejects_incomplete_cleanup(self): self.evidence_mutation(lambda e:e["admissionScenarios"][0].update(cleanupVerified=False),"cleanup")
    def test_rejects_missing_alert_fault(self): self.evidence_mutation(lambda e:e["syntheticAlertScenarios"].pop(),"every fault")
    def test_rejects_short_alert_window(self): self.evidence_mutation(lambda e:e["syntheticAlertScenarios"][0].update(observedForSeconds=10),">= 900")
    def test_rejects_duplicate_series_false_alert(self): self.evidence_mutation(lambda e:next(x for x in e["syntheticAlertScenarios"] if x["faultId"]=="duplicate-scrape-series").update(alertObserved=True),"alert")
    def test_rejects_alert_object_mutation(self): self.evidence_mutation(lambda e:e["syntheticAlertScenarios"][0].update(canonicalObjectsMutated=True),"mutation")
    def test_rejects_unpinned_kube_state_metrics(self): self.evidence_mutation(lambda e:e["alertBackend"].update(kubeStateMetricsImage="registry.k8s.io/kube-state-metrics:latest"),"digest pinned")
    def test_rejects_unhealthy_alert_engine(self): self.evidence_mutation(lambda e:e["alertBackend"].update(alertEngineSelfMonitoringHealthy=False),"alert engine health")
    def test_rejects_self_approval(self): self.evidence_mutation(lambda e:e["custody"].update(approverIdentitySha256=e["custody"]["producerIdentitySha256"]),"independent")
    def test_rejects_repository_fixture(self): self.evidence_mutation(lambda e:e["custody"].update(repositoryFixture=True),"repository fixture")
    def test_rejects_sensitive_token_field(self): self.evidence_mutation(lambda e:e["target"].update(token="secret"),"forbidden sensitive")
    def test_evidence_directory_sidecar_and_extra_file_fail_closed(self):
        temp,root=self.make_root()
        with temp:
            evidence=root/"evidence"; evidence.mkdir(); data=(json.dumps(fixture(root),sort_keys=True)+"\n").encode(); (evidence/contract.EVIDENCE_NAME).write_bytes(data); (evidence/contract.SIDECAR_NAME).write_bytes(f"{hashlib.sha256(data).hexdigest()}  {contract.EVIDENCE_NAME}\n".encode("ascii"))
            contract.validate_evidence_directory(evidence,EXPECT,root)
            (evidence/"extra.txt").write_text("x")
            with self.assertRaisesRegex(ValueError,"contain only"): contract.validate_evidence_directory(evidence,EXPECT,root)
            (evidence/"extra.txt").unlink(); (evidence/contract.SIDECAR_NAME).write_bytes(("0"*64+"  "+contract.EVIDENCE_NAME+"\n").encode("ascii"))
            with self.assertRaisesRegex(ValueError,"sidecar"): contract.validate_evidence_directory(evidence,EXPECT,root)
if __name__=="__main__": unittest.main()
