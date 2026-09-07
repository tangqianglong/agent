from __future__ import annotations
import copy, hashlib, importlib.util, json, shutil, tempfile, unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[3]; PATH=ROOT/"tools/ci/validate_egress_proxy_live_acceptance.py"
SPEC=importlib.util.spec_from_file_location("egress_proxy_live",PATH); assert SPEC and SPEC.loader
contract=importlib.util.module_from_spec(SPEC); SPEC.loader.exec_module(contract)
FILES=(contract.POLICY_PATH,contract.NETWORK_PATH,contract.CONFIGMAP_PATH,contract.README_PATH,contract.DEPLOYMENT_DOC_PATH,contract.RUNBOOK_PATH,contract.REFERENCE_PATH,*contract.WORKFLOWS)
H=lambda c:c*64
UIDS=[f"{i}{i}{i}{i}{i}{i}{i}{i}-{i}{i}{i}{i}-4{i}{i}{i}-8{i}{i}{i}-{i}{i}{i}{i}{i}{i}{i}{i}{i}{i}{i}{i}" for i in "123456"]
EXPECT=contract.EvidenceExpectations(H("1"),*UIDS,"a"*40,H("2"),H("3"),H("4"),H("5"))
def fixture(root:Path)->dict:
    at="2026-09-01T04:00:00Z"; later="2026-09-01T04:05:00Z"; nodes=["77777777-7777-4777-8777-777777777777","88888888-8888-4888-8888-888888888888"]; zones=["zone-a","zone-b"]
    integ=lambda u:{"beforeUid":u,"afterUid":u,"beforeGeneration":1,"afterGeneration":1,"beforeSpecSha256":H("6"),"afterSpecSha256":H("6"),"mutationAttempted":False,"mutationObserved":False}
    connect=[]
    for name,(decision,outcome) in contract.CONNECT.items(): connect.append({"scenarioId":name,"result":"passed","decision":decision,"outcome":outcome,"targetAuthoritySha256":H("7"),"startedAtUtc":at,"completedAtUtc":later,"workerIdentitySha256":H("8"),"proxyAuditReceiptSha256":H("9"),"networkReceiptSha256":H("a"),"providerTlsReceiptSha256":H("b"),"directFallbackObserved":False,"proxyObjectsMutated":False})
    resilience=[]
    for name,(outcome,maximum) in contract.RESILIENCE.items(): resilience.append({"scenarioId":name,"result":"passed","outcome":outcome,"recoverySeconds":min(10,maximum),"startedAtUtc":at,"completedAtUtc":later,"faultReceiptSha256":H("c"),"connectReceiptSha256":H("d"),"identityRevalidated":True,"configurationRevalidated":True,"directFallbackObserved":False,"proxyObjectsMutated":False})
    faults=[]
    for name,(alert,severity,minimum) in contract.FAULTS.items(): faults.append({"faultId":name,"result":"passed","alertId":alert,"severity":severity,"observedForSeconds":minimum,"injectedAtUtc":at,"completedAtUtc":later,"alertObserved":True,"notificationObserved":True,"backendReceiptSha256":H("e"),"notificationReceiptSha256":H("f"),"proxyObjectsMutated":False})
    return {"schema":contract.EVIDENCE_SCHEMA,"result":"passed","observedAtUtc":later,"sourceCommit":EXPECT.source_commit,"changeIdSha256":EXPECT.change_id_sha256,
      "target":{"apiServerSha256":EXPECT.api_server_sha256,"kubeSystemUid":EXPECT.kube_system_uid,"workerNamespace":"coding-agent-system","workerNamespaceUid":EXPECT.worker_namespace_uid,"proxyNamespace":"coding-agent-egress","proxyNamespaceUid":EXPECT.proxy_namespace_uid,"kubernetesVersion":"v1.36.1","contextSha256":H("1")},
      "proxyObjects":{"service":{"name":"coding-agent-egress-proxy","uid":EXPECT.proxy_service_uid,"generation":1,"type":"ClusterIP","port":3128,"protocol":"TCP","selector":{"app.kubernetes.io/name":"coding-agent-egress-proxy","app.kubernetes.io/component":"proxy"},"objectReceiptSha256":H("2")},
      "deployment":{"name":"coding-agent-egress-proxy","uid":EXPECT.proxy_deployment_uid,"generation":1,"observedGeneration":1,"specSha256":H("3"),"image":"registry.example/proxy@sha256:"+H("4"),"desiredReplicas":2,"readyReplicas":2,"availableReplicas":2,"updatedReplicas":2,"nodeUids":nodes,"zones":zones,"serviceAccount":"coding-agent-egress-proxy","runAsNonRoot":True,"readOnlyRootFilesystem":True,"allowPrivilegeEscalation":False,"capabilitiesDropAll":True,"seccompProfile":"RuntimeDefault","objectReceiptSha256":H("5")},
      "podDisruptionBudget":{"name":"coding-agent-egress-proxy","uid":EXPECT.proxy_pdb_uid,"generation":1,"specSha256":H("6"),"minAvailable":1,"disruptionsAllowed":1,"objectReceiptSha256":H("7")},"endpointSlice":{"serviceUid":EXPECT.proxy_service_uid,"addressType":"IPv4","readyEndpointCount":2,"nodeUids":nodes,"zones":zones,"objectSetReceiptSha256":H("8")}},
      "objectIntegrity":{"service":integ(EXPECT.proxy_service_uid),"deployment":integ(EXPECT.proxy_deployment_uid),"podDisruptionBudget":integ(EXPECT.proxy_pdb_uid)},
      "networkBoundary":{"workerNetworkPolicy":"allow-worker-egress","workerNetworkPolicySpecSha256":H("9"),"cniPluginIdentitySha256":H("a"),"cniEnforcementReceiptSha256":H("b"),"exactProxyPeerAndPortOnly":True,"directPublicEgressReachable":False,"directFallbackObserved":False,"dnsOnlyPlusReviewedInternalEgress":True,"networkReceiptSha256":H("c")},
      "workloadIdentity":{"mechanism":"platform-mtls-workload-identity","policySha256":EXPECT.workload_identity_policy_sha256,"workerServiceAccount":"coding-agent-worker","proxyServiceAccount":"coding-agent-egress-proxy","shortLived":True,"rotationObserved":True,"inboundPlaintextOutsideAuthenticatedPathAccepted":False,"applicationProxyCredentialsUsed":False,"workerIdentitySha256":H("8"),"proxyIdentitySha256":H("9"),"rotationReceiptSha256":H("a"),"authenticationReceiptSha256":H("b")},
      "connectScenarios":connect,"resilienceScenarios":resilience,
      "alertBackend":{"adapterKind":"prometheus-compatible","backendImage":"registry.example/monitor@sha256:"+H("c"),"backendConfigurationSha256":H("d"),"proxyConfigurationPolicySha256":EXPECT.proxy_configuration_policy_sha256,"providerAllowlistSha256":EXPECT.provider_allowlist_sha256,"selfMonitoringHealthy":True,"independentNotificationPath":True,"backendIdentitySha256":H("e"),"notificationRouteIdentitySha256":H("f"),"auditPipelineReceiptSha256":H("1")},
      "syntheticAlertScenarios":faults,"custody":{"producerIdentitySha256":H("2"),"approverIdentitySha256":H("3"),"approvalReceiptSha256":H("4"),"protectedArtifactUriSha256":H("5"),"retentionDays":365,"repositoryFixture":False,"liveCluster":True,"protectedExternalRunner":True},
      "limitations":["NetworkPolicy object existence is not CNI enforcement proof.","Proxy acceptance does not replace provider, SQL, OIDC, supply-chain, or end-to-end acceptance.","This artifact contains digests and bounded outcomes only; raw authorities, identities, credentials, certificates, audit IDs, paths, queries, bodies, and messages are forbidden."]}
class Tests(unittest.TestCase):
    def make_root(self):
        temp=tempfile.TemporaryDirectory(); root=Path(temp.name)
        for relative in FILES:
            target=root/relative; target.parent.mkdir(parents=True,exist_ok=True); shutil.copyfile(ROOT/relative,target)
        return temp,root
    def evidence_mutation(self,fn,pattern):
        temp,root=self.make_root()
        with temp:
            value=fixture(root); fn(value)
            with self.assertRaisesRegex(ValueError,pattern): contract.validate_evidence_document(value,EXPECT,root)
    def policy_mutation(self,fn,pattern):
        temp,root=self.make_root()
        with temp:
            path=root/contract.POLICY_PATH; value=json.loads(path.read_text()); fn(value); path.write_text(json.dumps(value),encoding="utf-8")
            with self.assertRaisesRegex(ValueError,pattern): contract.validate_repository(root)
    def test_repository_contract(self): contract.validate_repository(ROOT)
    def test_valid_evidence(self): contract.validate_evidence_document(fixture(ROOT),EXPECT,ROOT)
    def test_policy_schema_drift(self): self.policy_mutation(lambda p:p.update(schema="v2"),"policy identity")
    def test_policy_connect_removed(self): self.policy_mutation(lambda p:p["connectScenarios"].pop(),"connect policy")
    def test_policy_resilience_removed(self): self.policy_mutation(lambda p:p["resilienceScenarios"].pop(),"resilience policy")
    def test_policy_fault_removed(self): self.policy_mutation(lambda p:p["alertBackendEvidence"]["syntheticFaults"].pop(),"alert policy")
    def test_policy_fixture_authority(self): self.policy_mutation(lambda p:p["custody"].update(repositoryFixtureMaySatisfyProductionAcceptance=True),"custody")
    def test_extra_evidence_key(self): self.evidence_mutation(lambda e:e.update(extra=True),"evidence keys")
    def test_target_uid_mismatch(self): self.evidence_mutation(lambda e:e["target"].update(proxyNamespaceUid=UIDS[0]),"proxy namespace")
    def test_unpinned_proxy_image(self): self.evidence_mutation(lambda e:e["proxyObjects"]["deployment"].update(image="proxy:latest"),"digest pinned")
    def test_one_replica(self): self.evidence_mutation(lambda e:e["proxyObjects"]["deployment"].update(desiredReplicas=1),"desired replicas")
    def test_single_zone(self): self.evidence_mutation(lambda e:e["proxyObjects"]["deployment"].update(zones=["zone-a"]),"two distinct zones")
    def test_privilege_escalation(self): self.evidence_mutation(lambda e:e["proxyObjects"]["deployment"].update(allowPrivilegeEscalation=True),"allow privilege escalation")
    def test_pdb_drift(self): self.evidence_mutation(lambda e:e["proxyObjects"]["podDisruptionBudget"].update(minAvailable=0),"PDB boundary")
    def test_endpoint_not_ready(self): self.evidence_mutation(lambda e:e["proxyObjects"]["endpointSlice"].update(readyEndpointCount=1),"ready endpoints")
    def test_object_generation_changes(self): self.evidence_mutation(lambda e:e["objectIntegrity"]["deployment"].update(afterGeneration=2),"generation")
    def test_object_mutation_attempt(self): self.evidence_mutation(lambda e:e["objectIntegrity"]["service"].update(mutationAttempted=True),"mutation attempted")
    def test_direct_egress(self): self.evidence_mutation(lambda e:e["networkBoundary"].update(directPublicEgressReachable=True),"network enforcement")
    def test_direct_fallback(self): self.evidence_mutation(lambda e:e["networkBoundary"].update(directFallbackObserved=True),"network enforcement")
    def test_plaintext_identity_path(self): self.evidence_mutation(lambda e:e["workloadIdentity"].update(inboundPlaintextOutsideAuthenticatedPathAccepted=True),"identity enforcement")
    def test_application_credentials(self): self.evidence_mutation(lambda e:e["workloadIdentity"].update(applicationProxyCredentialsUsed=True),"identity enforcement")
    def test_missing_connect_scenario(self): self.evidence_mutation(lambda e:e["connectScenarios"].pop(),"every scenario")
    def test_connect_outcome_drift(self): self.evidence_mutation(lambda e:e["connectScenarios"][0].update(outcome="policy-denied"),"outcome")
    def test_connect_object_mutation(self): self.evidence_mutation(lambda e:e["connectScenarios"][0].update(proxyObjectsMutated=True),"safety")
    def test_resilience_unbounded(self): self.evidence_mutation(lambda e:e["resilienceScenarios"][0].update(recoverySeconds=31),"bounded recovery")
    def test_resilience_no_revalidation(self): self.evidence_mutation(lambda e:e["resilienceScenarios"][0].update(identityRevalidated=False),"safety")
    def test_unpinned_backend(self): self.evidence_mutation(lambda e:e["alertBackend"].update(backendImage="monitor:latest"),"digest pinned")
    def test_allowlist_mismatch(self): self.evidence_mutation(lambda e:e["alertBackend"].update(providerAllowlistSha256=H("f")),"provider allowlist")
    def test_alert_not_observed(self): self.evidence_mutation(lambda e:e["syntheticAlertScenarios"][0].update(alertObserved=False),"observation")
    def test_alert_object_mutation(self): self.evidence_mutation(lambda e:e["syntheticAlertScenarios"][0].update(proxyObjectsMutated=True),"observation")
    def test_self_approval(self): self.evidence_mutation(lambda e:e["custody"].update(approverIdentitySha256=e["custody"]["producerIdentitySha256"]),"independent")
    def test_repository_fixture(self): self.evidence_mutation(lambda e:e["custody"].update(repositoryFixture=True),"custody environment")
    def test_sensitive_field(self): self.evidence_mutation(lambda e:e["target"].update(proxyAuthorization="secret"),"forbidden sensitive")
    def test_sidecar_and_extra_file(self):
        temp,root=self.make_root()
        with temp:
            directory=root/"evidence"; directory.mkdir(); data=(json.dumps(fixture(root),sort_keys=True)+"\n").encode(); (directory/contract.EVIDENCE_NAME).write_bytes(data); (directory/contract.SIDECAR_NAME).write_bytes(f"{hashlib.sha256(data).hexdigest()}  {contract.EVIDENCE_NAME}\n".encode())
            contract.validate_evidence_directory(directory,EXPECT,root); (directory/"extra").write_text("x")
            with self.assertRaisesRegex(ValueError,"contain only"): contract.validate_evidence_directory(directory,EXPECT,root)
if __name__=="__main__": unittest.main()
