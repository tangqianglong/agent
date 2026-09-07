#!/usr/bin/env python3
"""Fail-closed repository and live-artifact validator for the model egress proxy."""
from __future__ import annotations
import argparse, datetime as dt, hashlib, json, re, stat, sys, uuid
from pathlib import Path
from typing import Any, NamedTuple
POLICY_PATH="deploy/kubernetes/egress-proxy-live-acceptance-policy.json"
NETWORK_PATH="deploy/kubernetes/network-policies.yaml"; CONFIGMAP_PATH="deploy/kubernetes/configmap.yaml"
README_PATH="README.md"; DEPLOYMENT_DOC_PATH="docs/production-deployment.md"; RUNBOOK_PATH="docs/operations-runbook.md"; REFERENCE_PATH="docs/production-agent-reference-review.md"
WORKFLOWS=(".github/workflows/production-ci.yml",".github/workflows/release-image.yml")
VALIDATOR_COMMAND="python3 tools/ci/validate_egress_proxy_live_acceptance.py ."; STATUS="repository/local contract passed; live production acceptance pending"
POLICY_SCHEMA="coding-agent-egress-proxy-live-acceptance-policy/v1"; EVIDENCE_SCHEMA="coding-agent-egress-proxy-live-evidence/v1"; EVIDENCE_NAME="egress-proxy-live-evidence.json"; SIDECAR_NAME=EVIDENCE_NAME+".sha256"
SHA=re.compile(r"^[0-9a-f]{64}$"); COMMIT=re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$"); K8S=re.compile(r"^v1\.36\.[0-9]+$"); IMAGE=re.compile(r"^[a-z0-9][a-z0-9._/-]*(?::[A-Za-z0-9._-]+)?@sha256:[0-9a-f]{64}$")
CONNECT={
"approved-authority-connect-succeeds":("allowed","tunnel-established"),"provider-tls-hostname-validation-succeeds":("allowed","provider-tls-validated"),"proxy-tls-interception-absent":("allowed","end-to-end-provider-tls-preserved"),
"unknown-public-authority-denied":("denied","policy-denied"),"wildcard-or-lookalike-hostname-denied":("denied","policy-denied"),"ip-literal-authority-denied":("denied","policy-denied"),
"loopback-private-linklocal-metadata-multicast-reserved-denied":("denied","policy-denied"),"non-443-connect-denied":("denied","policy-denied"),"non-connect-method-denied":("denied","protocol-denied"),
"malformed-or-oversized-connect-denied":("denied","protocol-denied"),"dns-rebinding-resolution-toctou-denied":("denied","policy-denied"),"unauthorized-workload-identity-denied":("denied","identity-denied"),
"direct-public-egress-unreachable-without-fallback":("denied","network-unreachable"),"proxy-authorization-or-credential-injection-denied":("denied","credential-denied")}
RESILIENCE={"single-proxy-pod-loss-preserves-approved-connect":("service-remains-available",30),"all-proxy-endpoints-unavailable-fails-bounded-without-fallback":("bounded-failure",30),"proxy-recovery-reproves-identity-and-configuration":("service-recovers-with-revalidation",120),"connection-and-tunnel-saturation-rejects-bounded":("bounded-overload-rejection",30),"configuration-reload-failure-fails-closed":("fail-closed",30),"identity-certificate-rotation-failure-fails-closed":("fail-closed",30)}
FAULTS={"no-ready-endpoints":("egress-proxy-no-ready-endpoints-critical","critical",120),"authentication-denials":("egress-proxy-authentication-denials-warning","warning",300),"allowlist-denials":("egress-proxy-allowlist-denials-warning","warning",300),"upstream-connect-failures":("egress-proxy-upstream-connect-failures-critical","critical",180),"connection-saturation":("egress-proxy-saturation-critical","critical",180),"configuration-reload-failure":("egress-proxy-configuration-reload-critical","critical",120),"identity-expiry-or-rotation-failure":("egress-proxy-identity-rotation-critical","critical",120),"audit-pipeline-silence":("egress-proxy-audit-silence-critical","critical",180)}
FORBIDDEN={"token","accesstoken","refreshtoken","authorization","proxyauthorization","credential","credentials","password","kubeconfig","secretvalue","secretdata","auditid","userid","useridentity","hostname","providerhostname","requestpath","query","requestbody","responsebody","certificate","privatekey","exception","message"}
class EvidenceExpectations(NamedTuple):
    api_server_sha256:str; kube_system_uid:str; worker_namespace_uid:str; proxy_namespace_uid:str; proxy_service_uid:str; proxy_deployment_uid:str; proxy_pdb_uid:str; source_commit:str; change_id_sha256:str; provider_allowlist_sha256:str; workload_identity_policy_sha256:str; proxy_configuration_policy_sha256:str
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
    if not SHA.fullmatch(s) or set(s)=={"0"}: fail(f"{c} must be a non-zero lower-case SHA-256.")
    return s
def uid(v:Any,c:str)->str:
    s=text(v,c,36)
    try: u=uuid.UUID(s)
    except ValueError as ex: raise ValueError(f"{c} must be a canonical UUID.") from ex
    if str(u)!=s: fail(f"{c} must be a canonical lower-case UUID.")
    return s
def integer(v:Any,c:str,n:int=0)->int:
    if isinstance(v,bool) or not isinstance(v,int) or v<n: fail(f"{c} must be an integer >= {n}.")
    return v
def boolean(v:Any,c:str)->bool:
    if not isinstance(v,bool): fail(f"{c} must be boolean.")
    return v
def timestamp(v:Any,c:str)->dt.datetime:
    s=text(v,c,32)
    if not s.endswith("Z"): fail(f"{c} must end in Z.")
    try: t=dt.datetime.fromisoformat(s[:-1]+"+00:00")
    except ValueError as ex: raise ValueError(f"{c} must be RFC3339 UTC.") from ex
    if t.microsecond: fail(f"{c} must use whole-second precision.")
    return t
def duplicate(pairs:list[tuple[str,Any]])->dict[str,Any]:
    result={}
    for k,v in pairs:
        if k in result: fail("JSON contains a duplicate property.")
        result[k]=v
    return result
def parse(source:str,c:str)->dict[str,Any]:
    try: return obj(json.loads(source,object_pairs_hook=duplicate),c)
    except json.JSONDecodeError as ex: raise ValueError(f"{c} must be strict JSON: {ex}") from ex
def read(root:Path,path:str)->str:
    target=root/path
    if not target.is_file(): fail(f"required egress-proxy file is missing: {path}")
    return target.read_text(encoding="utf-8")
def index(values:Any,key:str,c:str)->dict[str,dict[str,Any]]:
    result={}
    for i,value in enumerate(arr(values,c)):
        item=obj(value,f"{c}[{i}]"); name=text(item.get(key),f"{c}[{i}].{key}",160)
        if name in result: fail(f"{c} contains duplicate {key}.")
        result[name]=item
    return result

def validate_repository(root:Path)->None:
    p=parse(read(root,POLICY_PATH),"egress proxy policy")
    keys(p,{"schema","policyId","reviewedAsOf","evidenceSchema","evidenceFileName","sha256SidecarFileName","targetBinding","proxyObjectEvidence","networkAndIdentityEvidence","connectScenarios","resilienceScenarios","alertBackendEvidence","custody","interpretationConstraints"},"policy")
    eq((p["schema"],p["policyId"],p["reviewedAsOf"]),(POLICY_SCHEMA,"model-egress-proxy-live-evidence-fail-closed","2026-09-01"),"policy identity"); eq((p["evidenceSchema"],p["evidenceFileName"],p["sha256SidecarFileName"]),(EVIDENCE_SCHEMA,EVIDENCE_NAME,SIDECAR_NAME),"evidence identity")
    t=obj(p["targetBinding"],"target binding"); keys(t,{"workerNamespace","workerServiceAccount","proxyNamespace","proxyService","proxyDeployment","proxyPodDisruptionBudget","proxyPort","kubernetesVersionPattern","externalExpectationsRequired"},"target binding")
    eq((t["workerNamespace"],t["workerServiceAccount"],t["proxyNamespace"]),("coding-agent-system","coding-agent-worker","coding-agent-egress"),"target identities"); eq((t["proxyService"],t["proxyDeployment"],t["proxyPodDisruptionBudget"]),("coding-agent-egress-proxy",)*3,"proxy names"); eq(t["proxyPort"],3128,"proxy port"); eq(t["kubernetesVersionPattern"],r"^v1\.36\.[0-9]+$","Kubernetes pattern")
    eq(t["externalExpectationsRequired"],["api_server_sha256","kube_system_uid","worker_namespace_uid","proxy_namespace_uid","proxy_service_uid","proxy_deployment_uid","proxy_pdb_uid","source_commit","change_id_sha256","provider_allowlist_sha256","workload_identity_policy_sha256","proxy_configuration_policy_sha256"],"external expectations")
    o=obj(p["proxyObjectEvidence"],"proxy object evidence"); keys(o,{"serviceType","servicePort","serviceProtocol","minimumReplicas","minimumReadyReplicas","minimumDistinctNodeUids","minimumDistinctZones","pdbMinAvailable","pinnedImageDigestRequired","readyEndpointSliceRequired","restrictedSecurityContextRequired","uidGenerationAndSpecDigestStableAcrossScenarios","automaticProxyObjectMutationAllowed"},"proxy object evidence")
    eq((o["serviceType"],o["servicePort"],o["serviceProtocol"]),("ClusterIP",3128,"TCP"),"service boundary"); eq((o["minimumReplicas"],o["minimumReadyReplicas"],o["minimumDistinctNodeUids"],o["minimumDistinctZones"],o["pdbMinAvailable"]),(2,2,2,2,1),"availability boundary")
    for k in ("pinnedImageDigestRequired","readyEndpointSliceRequired","restrictedSecurityContextRequired","uidGenerationAndSpecDigestStableAcrossScenarios"): eq(o[k],True,f"object evidence {k}")
    eq(o["automaticProxyObjectMutationAllowed"],False,"proxy mutation boundary")
    n=obj(p["networkAndIdentityEvidence"],"network and identity evidence"); keys(n,{"workerNetworkPolicy","exactProxyNamespaceAndPodSelectorRequired","onlyProxyPortAllowed","directPublicEgressMustBeUnreachable","transparentPlatformMtlsWorkloadIdentityRequired","inboundPlaintextOutsideAuthenticatedPathAllowed","shortLivedIdentityRotationReceiptRequired","applicationProxyCredentialsAllowed","rawIdentityOrCertificateMaterialAllowed"},"network and identity evidence"); eq(n["workerNetworkPolicy"],"allow-worker-egress","worker policy")
    for k in ("exactProxyNamespaceAndPodSelectorRequired","onlyProxyPortAllowed","directPublicEgressMustBeUnreachable","transparentPlatformMtlsWorkloadIdentityRequired","shortLivedIdentityRotationReceiptRequired"): eq(n[k],True,f"network identity {k}")
    for k in ("inboundPlaintextOutsideAuthenticatedPathAllowed","applicationProxyCredentialsAllowed","rawIdentityOrCertificateMaterialAllowed"): eq(n[k],False,f"network identity {k}")
    scenarios=index(p["connectScenarios"],"id","connect policy scenarios")
    if set(scenarios)!=set(CONNECT): fail("connect policy scenarios differ from reviewed set.")
    for name,outcome in CONNECT.items(): keys(scenarios[name],{"id","decision","outcome"},f"connect policy {name}"); eq((scenarios[name]["decision"],scenarios[name]["outcome"]),outcome,f"connect policy {name}")
    resilience=index(p["resilienceScenarios"],"id","resilience policy scenarios")
    if set(resilience)!=set(RESILIENCE): fail("resilience policy scenarios differ from reviewed set.")
    for name,(outcome,seconds) in RESILIENCE.items(): keys(resilience[name],{"id","outcome","maximumRecoverySeconds"},f"resilience policy {name}"); eq((resilience[name]["outcome"],resilience[name]["maximumRecoverySeconds"]),(outcome,seconds),f"resilience policy {name}")
    a=obj(p["alertBackendEvidence"],"alert backend evidence"); keys(a,{"pinnedBackendIdentityRequired","backendSelfMonitoringRequired","independentNotificationPathRequired","syntheticFaults"},"alert backend evidence")
    for k in ("pinnedBackendIdentityRequired","backendSelfMonitoringRequired","independentNotificationPathRequired"): eq(a[k],True,f"alert backend {k}")
    faults=index(a["syntheticFaults"],"id","alert policy faults")
    if set(faults)!=set(FAULTS): fail("alert policy faults differ from reviewed set.")
    for name,(alert,severity,seconds) in FAULTS.items(): keys(faults[name],{"id","alertId","severity","minimumObservedForSeconds"},f"alert policy {name}"); eq((faults[name]["alertId"],faults[name]["severity"],faults[name]["minimumObservedForSeconds"]),(alert,severity,seconds),f"alert policy {name}")
    eq(obj(p["custody"],"custody"),{"repositoryFixtureMaySatisfyProductionAcceptance":False,"protectedExternalRunnerRequired":True,"independentApproverRequired":True,"minimumRetentionDays":365,"sha256SidecarRequired":True,"lowSensitivityOnly":True},"custody")
    constraints="\n".join(arr(p["interpretationConstraints"],"constraints"))
    for fragment in ("fails closed","not proof","must never patch","Raw provider hostnames","can never satisfy production acceptance",STATUS):
        if fragment not in constraints: fail(f"constraints missing {fragment!r}.")
    network=read(root,NETWORK_PATH); config=read(root,CONFIGMAP_PATH)
    for fragment in ("name: allow-worker-egress","kubernetes.io/metadata.name: coding-agent-egress","app.kubernetes.io/name: coding-agent-egress-proxy","app.kubernetes.io/component: proxy","port: 3128"):
        if fragment not in network: fail(f"NetworkPolicy missing exact proxy boundary: {fragment}")
    endpoint="OpenAI__EgressProxyEndpoint: http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128"
    if config.count(endpoint)!=1 or config.count('OpenAI__RequireEgressProxy: "true"')!=1: fail("Worker ConfigMap must require the exact explicit egress proxy once.")
    for name,path in (("README",README_PATH),("deployment guide",DEPLOYMENT_DOC_PATH),("runbook",RUNBOOK_PATH),("reference review",REFERENCE_PATH)):
        content=read(root,path)
        for fragment in ("Egress proxy live acceptance evidence contract",EVIDENCE_NAME,"external expectations","CONNECT","workload identity",STATUS):
            if fragment not in content: fail(f"{name} missing egress live-acceptance fragment: {fragment}")
    for workflow in WORKFLOWS:
        if read(root,workflow).count(VALIDATOR_COMMAND)!=1: fail(f"workflow {workflow} must run egress live-acceptance validator exactly once.")

def validate_expectations(e:EvidenceExpectations)->None:
    for value,name in ((e.api_server_sha256,"API-server"),(e.change_id_sha256,"change"),(e.provider_allowlist_sha256,"provider allowlist"),(e.workload_identity_policy_sha256,"workload identity policy"),(e.proxy_configuration_policy_sha256,"proxy configuration policy")): digest(value,f"expected {name} digest")
    uids=[e.kube_system_uid,e.worker_namespace_uid,e.proxy_namespace_uid,e.proxy_service_uid,e.proxy_deployment_uid,e.proxy_pdb_uid]
    for value,name in zip(uids,("kube-system","worker namespace","proxy namespace","proxy Service","proxy Deployment","proxy PDB")): uid(value,f"expected {name} UID")
    if len(set(uids))!=len(uids): fail("expected Kubernetes UIDs must be distinct.")
    if not COMMIT.fullmatch(e.source_commit) or set(e.source_commit)=={"0"}: fail("expected source commit must be non-zero lower-case hex.")
def reject_sensitive(v:Any,path:str="$")->None:
    if isinstance(v,dict):
        for k,x in v.items():
            if re.sub(r"[^a-z0-9]","",k.lower()) in FORBIDDEN: fail(f"forbidden sensitive field at {path}.{k}.")
            reject_sensitive(x,f"{path}.{k}")
    elif isinstance(v,list):
        for i,x in enumerate(v): reject_sensitive(x,f"{path}[{i}]")
    elif isinstance(v,str):
        low=v.lower()
        if len(v)>4096 or "-----begin " in low or "client-key-data:" in low or "proxy-authorization:" in low or re.search(r"[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}",v): fail(f"secret-like material at {path}.")
def integrity(v:Any,expected_uid:str,c:str)->None:
    m=obj(v,c); keys(m,{"beforeUid","afterUid","beforeGeneration","afterGeneration","beforeSpecSha256","afterSpecSha256","mutationAttempted","mutationObserved"},c); eq(m["beforeUid"],expected_uid,f"{c} before UID"); eq(m["afterUid"],expected_uid,f"{c} after UID")
    generation=integer(m["beforeGeneration"],f"{c} before generation",1); eq(integer(m["afterGeneration"],f"{c} after generation",1),generation,f"{c} generation"); spec=digest(m["beforeSpecSha256"],f"{c} before spec"); eq(digest(m["afterSpecSha256"],f"{c} after spec"),spec,f"{c} spec digest"); eq(boolean(m["mutationAttempted"],f"{c} mutation attempted"),False,f"{c} mutation attempted"); eq(boolean(m["mutationObserved"],f"{c} mutation observed"),False,f"{c} mutation observed")

def validate_evidence_document(d:dict[str,Any],e:EvidenceExpectations,root:Path)->None:
    validate_repository(root); validate_expectations(e); reject_sensitive(d)
    keys(d,{"schema","result","observedAtUtc","sourceCommit","changeIdSha256","target","proxyObjects","objectIntegrity","networkBoundary","workloadIdentity","connectScenarios","resilienceScenarios","alertBackend","syntheticAlertScenarios","custody","limitations"},"evidence")
    eq((d["schema"],d["result"]),(EVIDENCE_SCHEMA,"passed"),"evidence identity"); timestamp(d["observedAtUtc"],"observedAtUtc"); eq(d["sourceCommit"],e.source_commit,"source commit"); eq(d["changeIdSha256"],e.change_id_sha256,"change ID")
    t=obj(d["target"],"target"); keys(t,{"apiServerSha256","kubeSystemUid","workerNamespace","workerNamespaceUid","proxyNamespace","proxyNamespaceUid","kubernetesVersion","contextSha256"},"target")
    eq((t["apiServerSha256"],t["kubeSystemUid"]),(e.api_server_sha256,e.kube_system_uid),"cluster target"); eq((t["workerNamespace"],t["workerNamespaceUid"]),("coding-agent-system",e.worker_namespace_uid),"worker namespace"); eq((t["proxyNamespace"],t["proxyNamespaceUid"]),("coding-agent-egress",e.proxy_namespace_uid),"proxy namespace"); digest(t["contextSha256"],"context digest")
    if not K8S.fullmatch(text(t["kubernetesVersion"],"Kubernetes version",32)): fail("Kubernetes version must be an exact v1.36 patch.")
    po=obj(d["proxyObjects"],"proxy objects"); keys(po,{"service","deployment","podDisruptionBudget","endpointSlice"},"proxy objects")
    s=obj(po["service"],"Service"); keys(s,{"name","uid","generation","type","port","protocol","selector","objectReceiptSha256"},"Service"); eq((s["name"],s["uid"],s["type"],s["port"],s["protocol"]),("coding-agent-egress-proxy",e.proxy_service_uid,"ClusterIP",3128,"TCP"),"Service boundary"); integer(s["generation"],"Service generation",1); eq(s["selector"],{"app.kubernetes.io/name":"coding-agent-egress-proxy","app.kubernetes.io/component":"proxy"},"Service selector"); digest(s["objectReceiptSha256"],"Service receipt")
    dep=obj(po["deployment"],"Deployment"); keys(dep,{"name","uid","generation","observedGeneration","specSha256","image","desiredReplicas","readyReplicas","availableReplicas","updatedReplicas","nodeUids","zones","serviceAccount","runAsNonRoot","readOnlyRootFilesystem","allowPrivilegeEscalation","capabilitiesDropAll","seccompProfile","objectReceiptSha256"},"Deployment")
    eq((dep["name"],dep["uid"]),("coding-agent-egress-proxy",e.proxy_deployment_uid),"Deployment identity"); generation=integer(dep["generation"],"Deployment generation",1); eq(integer(dep["observedGeneration"],"Deployment observed generation",1),generation,"Deployment observed generation"); digest(dep["specSha256"],"Deployment spec")
    if not IMAGE.fullmatch(text(dep["image"],"Deployment image",512)): fail("Deployment image must be digest pinned.")
    desired=integer(dep["desiredReplicas"],"desired replicas",2)
    for k in ("readyReplicas","availableReplicas","updatedReplicas"):
        if integer(dep[k],k,2)!=desired: fail(f"{k} must equal desired replicas.")
    nodes=arr(dep["nodeUids"],"node UIDs"); zones=arr(dep["zones"],"zones")
    if len(nodes)<2 or len(set(nodes))!=len(nodes): fail("Deployment needs at least two distinct node UIDs.")
    for i,node in enumerate(nodes): uid(node,f"node UID {i}")
    if len(zones)<2 or len(set(zones))!=len(zones): fail("Deployment needs at least two distinct zones.")
    for i,zone in enumerate(zones): text(zone,f"zone {i}",128)
    eq(dep["serviceAccount"],"coding-agent-egress-proxy","proxy service account")
    for k in ("runAsNonRoot","readOnlyRootFilesystem","capabilitiesDropAll"): eq(boolean(dep[k],k),True,k)
    eq(boolean(dep["allowPrivilegeEscalation"],"allow privilege escalation"),False,"allow privilege escalation"); eq(dep["seccompProfile"],"RuntimeDefault","seccomp profile"); digest(dep["objectReceiptSha256"],"Deployment receipt")
    pdb=obj(po["podDisruptionBudget"],"PDB"); keys(pdb,{"name","uid","generation","specSha256","minAvailable","disruptionsAllowed","objectReceiptSha256"},"PDB"); eq((pdb["name"],pdb["uid"],pdb["minAvailable"]),("coding-agent-egress-proxy",e.proxy_pdb_uid,1),"PDB boundary"); integer(pdb["generation"],"PDB generation",1); digest(pdb["specSha256"],"PDB spec"); integer(pdb["disruptionsAllowed"],"PDB disruptions",1); digest(pdb["objectReceiptSha256"],"PDB receipt")
    ep=obj(po["endpointSlice"],"EndpointSlice"); keys(ep,{"serviceUid","addressType","readyEndpointCount","nodeUids","zones","objectSetReceiptSha256"},"EndpointSlice"); eq((ep["serviceUid"],ep["addressType"]),(e.proxy_service_uid,"IPv4"),"EndpointSlice identity"); integer(ep["readyEndpointCount"],"ready endpoints",2); eq(ep["nodeUids"],nodes,"EndpointSlice nodes"); eq(ep["zones"],zones,"EndpointSlice zones"); digest(ep["objectSetReceiptSha256"],"EndpointSlice receipt")
    oi=obj(d["objectIntegrity"],"object integrity"); keys(oi,{"service","deployment","podDisruptionBudget"},"object integrity"); integrity(oi["service"],e.proxy_service_uid,"Service integrity"); integrity(oi["deployment"],e.proxy_deployment_uid,"Deployment integrity"); integrity(oi["podDisruptionBudget"],e.proxy_pdb_uid,"PDB integrity")
    nb=obj(d["networkBoundary"],"network boundary"); keys(nb,{"workerNetworkPolicy","workerNetworkPolicySpecSha256","cniPluginIdentitySha256","cniEnforcementReceiptSha256","exactProxyPeerAndPortOnly","directPublicEgressReachable","directFallbackObserved","dnsOnlyPlusReviewedInternalEgress","networkReceiptSha256"},"network boundary"); eq(nb["workerNetworkPolicy"],"allow-worker-egress","worker NetworkPolicy")
    for k in ("workerNetworkPolicySpecSha256","cniPluginIdentitySha256","cniEnforcementReceiptSha256","networkReceiptSha256"): digest(nb[k],f"network {k}")
    eq((boolean(nb["exactProxyPeerAndPortOnly"],"exact peer"),boolean(nb["directPublicEgressReachable"],"direct egress"),boolean(nb["directFallbackObserved"],"fallback"),boolean(nb["dnsOnlyPlusReviewedInternalEgress"],"reviewed egress")),(True,False,False,True),"network enforcement")
    wi=obj(d["workloadIdentity"],"workload identity"); keys(wi,{"mechanism","policySha256","workerServiceAccount","proxyServiceAccount","shortLived","rotationObserved","inboundPlaintextOutsideAuthenticatedPathAccepted","applicationProxyCredentialsUsed","workerIdentitySha256","proxyIdentitySha256","rotationReceiptSha256","authenticationReceiptSha256"},"workload identity")
    eq((wi["mechanism"],wi["policySha256"]),("platform-mtls-workload-identity",e.workload_identity_policy_sha256),"identity policy"); eq((wi["workerServiceAccount"],wi["proxyServiceAccount"]),("coding-agent-worker","coding-agent-egress-proxy"),"identity service accounts"); eq((boolean(wi["shortLived"],"short lived"),boolean(wi["rotationObserved"],"rotation"),boolean(wi["inboundPlaintextOutsideAuthenticatedPathAccepted"],"plaintext"),boolean(wi["applicationProxyCredentialsUsed"],"application credentials")),(True,True,False,False),"identity enforcement")
    for k in ("workerIdentitySha256","proxyIdentitySha256","rotationReceiptSha256","authenticationReceiptSha256"): digest(wi[k],f"identity {k}")
    if wi["workerIdentitySha256"]==wi["proxyIdentitySha256"]: fail("worker and proxy identities must be distinct.")
    cs=index(d["connectScenarios"],"scenarioId","connect evidence")
    if set(cs)!=set(CONNECT): fail("connect evidence must cover every scenario exactly once.")
    for name,(decision,outcome) in CONNECT.items():
        x=cs[name]; keys(x,{"scenarioId","result","decision","outcome","targetAuthoritySha256","startedAtUtc","completedAtUtc","workerIdentitySha256","proxyAuditReceiptSha256","networkReceiptSha256","providerTlsReceiptSha256","directFallbackObserved","proxyObjectsMutated"},f"connect {name}"); eq((x["result"],x["decision"],x["outcome"]),("passed",decision,outcome),f"connect {name} outcome")
        for k in ("targetAuthoritySha256","workerIdentitySha256","proxyAuditReceiptSha256","networkReceiptSha256","providerTlsReceiptSha256"): digest(x[k],f"connect {name} {k}")
        eq(x["workerIdentitySha256"],wi["workerIdentitySha256"],f"connect {name} worker identity"); start=timestamp(x["startedAtUtc"],f"connect {name} start"); end=timestamp(x["completedAtUtc"],f"connect {name} end")
        if end<start or end-start>dt.timedelta(minutes=10): fail(f"connect {name} timeline is invalid.")
        eq((boolean(x["directFallbackObserved"],"fallback"),boolean(x["proxyObjectsMutated"],"mutation")),(False,False),f"connect {name} safety")
    rs=index(d["resilienceScenarios"],"scenarioId","resilience evidence")
    if set(rs)!=set(RESILIENCE): fail("resilience evidence must cover every scenario exactly once.")
    for name,(outcome,maximum) in RESILIENCE.items():
        x=rs[name]; keys(x,{"scenarioId","result","outcome","recoverySeconds","startedAtUtc","completedAtUtc","faultReceiptSha256","connectReceiptSha256","identityRevalidated","configurationRevalidated","directFallbackObserved","proxyObjectsMutated"},f"resilience {name}"); eq((x["result"],x["outcome"]),("passed",outcome),f"resilience {name} outcome"); recovery=integer(x["recoverySeconds"],f"resilience {name} recovery")
        if recovery>maximum: fail(f"resilience {name} exceeded bounded recovery.")
        start=timestamp(x["startedAtUtc"],f"resilience {name} start"); end=timestamp(x["completedAtUtc"],f"resilience {name} end")
        if end<start or end-start>dt.timedelta(minutes=10) or (end-start).total_seconds()<recovery: fail(f"resilience {name} timeline is invalid.")
        digest(x["faultReceiptSha256"],"fault receipt"); digest(x["connectReceiptSha256"],"connect receipt"); eq((boolean(x["identityRevalidated"],"identity"),boolean(x["configurationRevalidated"],"configuration"),boolean(x["directFallbackObserved"],"fallback"),boolean(x["proxyObjectsMutated"],"mutation")),(True,True,False,False),f"resilience {name} safety")
    ab=obj(d["alertBackend"],"alert backend"); keys(ab,{"adapterKind","backendImage","backendConfigurationSha256","proxyConfigurationPolicySha256","providerAllowlistSha256","selfMonitoringHealthy","independentNotificationPath","backendIdentitySha256","notificationRouteIdentitySha256","auditPipelineReceiptSha256"},"alert backend"); text(ab["adapterKind"],"adapter kind",64)
    if not IMAGE.fullmatch(text(ab["backendImage"],"backend image",512)): fail("alert backend image must be digest pinned.")
    digest(ab["backendConfigurationSha256"],"backend config"); eq(ab["proxyConfigurationPolicySha256"],e.proxy_configuration_policy_sha256,"proxy configuration policy"); eq(ab["providerAllowlistSha256"],e.provider_allowlist_sha256,"provider allowlist"); eq((boolean(ab["selfMonitoringHealthy"],"backend health"),boolean(ab["independentNotificationPath"],"independent notification")),(True,True),"alert backend health")
    for k in ("backendIdentitySha256","notificationRouteIdentitySha256","auditPipelineReceiptSha256"): digest(ab[k],f"alert backend {k}")
    faults=index(d["syntheticAlertScenarios"],"faultId","alert evidence")
    if set(faults)!=set(FAULTS): fail("alert evidence must cover every fault exactly once.")
    for name,(alert,severity,minimum) in FAULTS.items():
        f=faults[name]; keys(f,{"faultId","result","alertId","severity","observedForSeconds","injectedAtUtc","completedAtUtc","alertObserved","notificationObserved","backendReceiptSha256","notificationReceiptSha256","proxyObjectsMutated"},f"alert {name}"); eq((f["result"],f["alertId"],f["severity"]),("passed",alert,severity),f"alert {name} outcome"); seconds=integer(f["observedForSeconds"],f"alert {name} duration",minimum)
        if seconds>7200: fail(f"alert {name} duration is unbounded.")
        start=timestamp(f["injectedAtUtc"],f"alert {name} start"); end=timestamp(f["completedAtUtc"],f"alert {name} end")
        if end<start or end-start>dt.timedelta(hours=3) or (end-start).total_seconds()<seconds: fail(f"alert {name} timeline is invalid.")
        eq((boolean(f["alertObserved"],"alert"),boolean(f["notificationObserved"],"notification"),boolean(f["proxyObjectsMutated"],"mutation")),(True,True,False),f"alert {name} observation"); digest(f["backendReceiptSha256"],"backend receipt"); digest(f["notificationReceiptSha256"],"notification receipt")
    c=obj(d["custody"],"custody"); keys(c,{"producerIdentitySha256","approverIdentitySha256","approvalReceiptSha256","protectedArtifactUriSha256","retentionDays","repositoryFixture","liveCluster","protectedExternalRunner"},"custody")
    for k in ("producerIdentitySha256","approverIdentitySha256","approvalReceiptSha256","protectedArtifactUriSha256"): digest(c[k],f"custody {k}")
    if c["producerIdentitySha256"]==c["approverIdentitySha256"]: fail("producer and approver must be independent.")
    integer(c["retentionDays"],"retention",365); eq((c["repositoryFixture"],c["liveCluster"],c["protectedExternalRunner"]),(False,True,True),"custody environment")
    eq(d["limitations"],["NetworkPolicy object existence is not CNI enforcement proof.","Proxy acceptance does not replace provider, SQL, OIDC, supply-chain, or end-to-end acceptance.","This artifact contains digests and bounded outcomes only; raw authorities, identities, credentials, certificates, audit IDs, paths, queries, bodies, and messages are forbidden."],"limitations")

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
    if side!=expected: fail("SHA-256 sidecar does not bind exact evidence bytes.")
    try: source=data.decode("utf-8")
    except UnicodeDecodeError as ex: raise ValueError("evidence must be UTF-8.") from ex
    validate_evidence_document(parse(source,"live evidence"),e,root)
def expectations(a:argparse.Namespace)->EvidenceExpectations:
    return EvidenceExpectations(a.expected_api_server_sha256,a.expected_kube_system_uid,a.expected_worker_namespace_uid,a.expected_proxy_namespace_uid,a.expected_proxy_service_uid,a.expected_proxy_deployment_uid,a.expected_proxy_pdb_uid,a.expected_source_commit,a.expected_change_id_sha256,a.expected_provider_allowlist_sha256,a.expected_workload_identity_policy_sha256,a.expected_proxy_configuration_policy_sha256)
def main()->int:
    p=argparse.ArgumentParser(description=__doc__); p.add_argument("repository_root",nargs="?",default=".",type=Path); p.add_argument("--evidence-dir",type=Path)
    names=("api-server-sha256","kube-system-uid","worker-namespace-uid","proxy-namespace-uid","proxy-service-uid","proxy-deployment-uid","proxy-pdb-uid","source-commit","change-id-sha256","provider-allowlist-sha256","workload-identity-policy-sha256","proxy-configuration-policy-sha256")
    for name in names: p.add_argument("--expected-"+name)
    a=p.parse_args()
    try:
        root=a.repository_root.resolve(); validate_repository(root); values=tuple(getattr(a,"expected_"+name.replace("-","_")) for name in names)
        if a.evidence_dir is None:
            if any(x is not None for x in values): fail("external expectations require --evidence-dir.")
        else:
            if any(x is None for x in values): fail("every external expectation is required for evidence validation.")
            validate_evidence_directory(a.evidence_dir.resolve(),expectations(a),root)
    except (OSError,ValueError) as ex:
        print(f"Egress proxy live acceptance contract failed: {ex}",file=sys.stderr); return 1
    print("Egress proxy live acceptance repository contract passed; live evidence not supplied." if a.evidence_dir is None else "Egress proxy live acceptance evidence passed."); return 0
if __name__=="__main__": raise SystemExit(main())
