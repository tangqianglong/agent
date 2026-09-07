#!/usr/bin/env python3
"""Fail-closed contract and artifact validator for live Namespace governance acceptance."""
from __future__ import annotations
import argparse, datetime as dt, hashlib, json, re, stat, sys, uuid
from pathlib import Path
from typing import Any, NamedTuple

POLICY_PATH="deploy/kubernetes/namespace-resource-governance-live-acceptance-policy.json"
GOVERNANCE_POLICY_PATH="deploy/kubernetes/namespace-resource-governance-policy.json"
ALERT_POLICY_PATH="deploy/observability/namespace-resource-governance-alert-policy.json"
README_PATH="README.md"; DEPLOYMENT_DOC_PATH="docs/production-deployment.md"; RUNBOOK_PATH="docs/operations-runbook.md"; REFERENCE_PATH="docs/production-agent-reference-review.md"
WORKFLOWS=(".github/workflows/production-ci.yml",".github/workflows/release-image.yml")
VALIDATOR_COMMAND="python3 tools/ci/validate_namespace_resource_governance_live_acceptance.py ."
STATUS="repository/local contract passed; live production acceptance pending"
POLICY_SCHEMA="coding-agent-kubernetes-namespace-resource-governance-live-acceptance-policy/v1"
EVIDENCE_SCHEMA="coding-agent-kubernetes-namespace-resource-governance-live-evidence/v1"
EVIDENCE_NAME="namespace-resource-governance-live-evidence.json"; SIDECAR_NAME=EVIDENCE_NAME+".sha256"
SHA=re.compile(r"^[0-9a-f]{64}$"); COMMIT=re.compile(r"^(?:[0-9a-f]{40}|[0-9a-f]{64})$"); K8S=re.compile(r"^v1\.36\.[0-9]+$")
IMAGE=re.compile(r"^[a-z0-9][a-z0-9._/-]*(?::[A-Za-z0-9._-]+)?@sha256:[0-9a-f]{64}$"); QUANTITY=re.compile(r"^(?:0|[1-9][0-9]*)(?:m|Ki|Mi|Gi|Ti|Pi|Ei|n|u|k|M|G|T|P|E)?$")
SCENARIOS={
"resourcequota-and-limitrange-admission-enforced-by-real-apiserver":("enforced",201),"api-three-pod-rolling-surge-admitted-with-reviewed-headroom":("admitted",201),
"worker-and-migration-concurrent-peak-admitted":("admitted",201),"workspace-pvc-replacement-with-two-claims-admitted":("admitted",201),
"secret-two-generation-rotation-admitted":("admitted",201),"nodeport-and-loadbalancer-service-creation-denied":("denied",403),
"quota-exhaustion-denies-new-object-without-quota-bypass":("denied",403),"platform-injected-quota-or-limitrange-conflict-detected":("detected",409)}
FAULTS={
"eligible-resource-warning-ratio":("namespace-quota-sustained-warning","warning",900),"eligible-resource-critical-ratio":("namespace-quota-near-capacity-critical","critical",300),
"eligible-resource-fully-used":("namespace-quota-fully-used-critical","critical",120),"eligible-resource-exceeded":("namespace-quota-exceeded-critical","critical",120),
"canonical-hard-value-drift":("namespace-quota-hard-drift-critical","critical",120),"canonical-hard-series-missing":("namespace-quota-hard-drift-critical","critical",120),
"protected-used-state-drift":("namespace-quota-protected-state-drift-critical","critical",120),"hard-series-silence":("namespace-quota-telemetry-stale-critical","critical",180),
"used-series-silence":("namespace-quota-telemetry-stale-critical","critical",180),"duplicate-scrape-series":(None,None,180),
"alert-engine-or-notification-route-failure":("namespace-quota-alerting-path-unhealthy","critical",180)}
PROTECTED={"count/resourcequotas":"1","count/limitranges":"1","services.loadbalancers":"0","services.nodeports":"0"}
FORBIDDEN={"token","accesstoken","refreshtoken","authorization","kubeconfig","secretvalue","secretdata","auditid","userid","useridentity","requestbody","responsebody","exception","message"}

class EvidenceExpectations(NamedTuple):
    api_server_sha256:str; kube_system_uid:str; namespace_uid:str; resourcequota_uid:str; limitrange_uid:str; source_commit:str; change_id_sha256:str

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
    except ValueError as e: raise ValueError(f"{c} must be a canonical UUID.") from e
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
    except ValueError as e: raise ValueError(f"{c} must be RFC3339 UTC.") from e
    if t.microsecond: fail(f"{c} must use whole-second precision.")
    return t
def duplicate(pairs:list[tuple[str,Any]])->dict[str,Any]:
    r={}
    for k,v in pairs:
        if k in r: fail("JSON contains a duplicate property.")
        r[k]=v
    return r
def parse(s:str,c:str)->dict[str,Any]:
    try: return obj(json.loads(s,object_pairs_hook=duplicate),c)
    except json.JSONDecodeError as e: raise ValueError(f"{c} must be strict JSON: {e}") from e
def read(root:Path,p:str)->str:
    q=root/p
    if not q.is_file(): fail(f"required live-acceptance file is missing: {p}")
    return q.read_text(encoding="utf-8")
def index(values:Any,k:str,c:str)->dict[str,dict[str,Any]]:
    r={}
    for i,v in enumerate(arr(values,c)):
        item=obj(v,f"{c}[{i}]"); name=text(item.get(k),f"{c}[{i}].{k}",160)
        if name in r: fail(f"{c} contains duplicate {k}.")
        r[name]=item
    return r

def validate_repository(root:Path)->None:
    p=parse(read(root,POLICY_PATH),"live-acceptance policy")
    keys(p,{"schema","policyId","reviewedAsOf","evidenceSchema","evidenceFileName","sha256SidecarFileName","targetBinding","objectEvidence","admissionScenarios","alertBackendEvidence","custody","interpretationConstraints"},"policy")
    eq(p["schema"],POLICY_SCHEMA,"policy schema"); eq(p["policyId"],"namespace-governance-live-evidence-fail-closed","policy id"); eq(p["reviewedAsOf"],"2026-09-01","review date")
    eq(p["evidenceSchema"],EVIDENCE_SCHEMA,"evidence schema"); eq(p["evidenceFileName"],EVIDENCE_NAME,"evidence name"); eq(p["sha256SidecarFileName"],SIDECAR_NAME,"sidecar name")
    target=obj(p["targetBinding"],"target binding"); keys(target,{"namespace","resourceQuota","limitRange","kubernetesVersionPattern","externalExpectationsRequired"},"target binding"); eq(target["namespace"],"coding-agent-system","namespace"); eq(target["resourceQuota"],"coding-agent-namespace-budget","quota name"); eq(target["limitRange"],"coding-agent-container-boundaries","limit name")
    eq(target["kubernetesVersionPattern"],r"^v1\.36\.[0-9]+$","Kubernetes pattern"); eq(target["externalExpectationsRequired"],["api_server_sha256","kube_system_uid","namespace_uid","resourcequota_uid","limitrange_uid","source_commit","change_id_sha256"],"external expectations")
    oe=obj(p["objectEvidence"],"object evidence"); keys(oe,{"resourceQuotaSpecAndStatusHardMustEqualCanonical","statusUsedMustCoverEveryHardKey","protectedStatusUsed","limitRangeSpecMustEqualCanonical","uidGenerationAndSpecDigestStableAcrossScenarios","resourceVersionEqualityRequired","automaticQuotaOrLimitRangeMutationAllowed"},"object evidence");
    for k in ("resourceQuotaSpecAndStatusHardMustEqualCanonical","statusUsedMustCoverEveryHardKey","limitRangeSpecMustEqualCanonical","uidGenerationAndSpecDigestStableAcrossScenarios") : eq(oe[k],True,f"object evidence {k}")
    eq(oe["protectedStatusUsed"],PROTECTED,"protected status.used"); eq(oe["resourceVersionEqualityRequired"],False,"resourceVersion boundary"); eq(oe["automaticQuotaOrLimitRangeMutationAllowed"],False,"mutation boundary")
    scenarios=index(p["admissionScenarios"],"id","policy scenarios")
    if set(scenarios)!=set(SCENARIOS): fail("policy scenarios differ from reviewed set.")
    for n,(d,s) in SCENARIOS.items(): keys(scenarios[n],{"id","decision","httpStatus","facts"},f"policy scenario {n}"); eq((scenarios[n]["decision"],scenarios[n]["httpStatus"]),(d,s),f"policy scenario {n}")
    abe=obj(p["alertBackendEvidence"],"alert backend evidence"); keys(abe,{"liveBackendAdapterRequired","kubeStateMetricsImageDigestRequired","exactHardUsedMappingReceiptRequired","duplicateSeriesReductionReceiptRequired","alertEngineSelfMonitoringRequired","independentNotificationPathRequired","syntheticFaults","canonicalObjectsMayBeMutatedByFaultInjection"},"alert backend evidence")
    for k in ("liveBackendAdapterRequired","kubeStateMetricsImageDigestRequired","exactHardUsedMappingReceiptRequired","duplicateSeriesReductionReceiptRequired","alertEngineSelfMonitoringRequired","independentNotificationPathRequired"): eq(abe[k],True,f"alert backend {k}")
    eq(abe["canonicalObjectsMayBeMutatedByFaultInjection"],False,"fault mutation boundary")
    faults=index(abe["syntheticFaults"],"id","policy faults")
    if set(faults)!=set(FAULTS): fail("policy faults differ from reviewed set.")
    for n,(a,s,m) in FAULTS.items(): keys(faults[n],{"id","outcome","alertId","severity","minimumObservedForSeconds"},f"policy fault {n}"); eq((faults[n]["alertId"],faults[n]["severity"],faults[n]["minimumObservedForSeconds"]),(a,s,m),f"policy fault {n}")
    custody=obj(p["custody"],"custody"); keys(custody,{"repositoryFixtureMaySatisfyProductionAcceptance","protectedExternalRunnerRequired","independentApproverRequired","minimumRetentionDays","sha256SidecarRequired","lowSensitivityOnly"},"custody"); eq(custody,{"repositoryFixtureMaySatisfyProductionAcceptance":False,"protectedExternalRunnerRequired":True,"independentApproverRequired":True,"minimumRetentionDays":365,"sha256SidecarRequired":True,"lowSensitivityOnly":True},"custody")
    constraints="\n".join(arr(p["interpretationConstraints"],"constraints"))
    for f in ("not an admission rejection receipt","must never be deleted, patched, raised, or silently merged","can never satisfy production acceptance","Raw tokens, kubeconfigs, Secret values",STATUS):
        if f not in constraints: fail(f"constraints missing {f!r}.")
    g=parse(read(root,GOVERNANCE_POLICY_PATH),"governance policy"); a=parse(read(root,ALERT_POLICY_PATH),"alert policy")
    if set(g["liveAcceptance"]["requiredScenarios"])!=set(SCENARIOS): fail("governance scenarios diverge.")
    if set(a["adapterEvidence"]["requiredSyntheticFaults"])!=set(FAULTS): fail("alert faults diverge.")
    eq(a["canonicalHard"],g["resourceQuota"]["hard"],"canonical hard cross-binding")
    for name,path in (("README",README_PATH),("deployment guide",DEPLOYMENT_DOC_PATH),("runbook",RUNBOOK_PATH),("reference review",REFERENCE_PATH)):
        content=read(root,path)
        for f in ("Namespace governance live acceptance evidence contract",EVIDENCE_NAME,"external expectations","API-server","synthetic alert",STATUS):
            if f not in content: fail(f"{name} missing live-acceptance fragment: {f}")
    for w in WORKFLOWS:
        if read(root,w).count(VALIDATOR_COMMAND)!=1: fail(f"workflow {w} must run live-acceptance validator exactly once.")

def validate_expectations(e:EvidenceExpectations)->None:
    digest(e.api_server_sha256,"expected API-server digest"); digest(e.change_id_sha256,"expected change digest")
    for value,name in ((e.kube_system_uid,"kube-system"),(e.namespace_uid,"namespace"),(e.resourcequota_uid,"ResourceQuota"),(e.limitrange_uid,"LimitRange")): uid(value,f"expected {name} UID")
    if len({e.kube_system_uid,e.namespace_uid,e.resourcequota_uid,e.limitrange_uid})!=4: fail("expected object UIDs must be distinct.")
    if not COMMIT.fullmatch(e.source_commit) or set(e.source_commit)=={"0"}: fail("expected source commit must be non-zero lower-case hex.")
def reject_sensitive(v:Any,p:str="$")->None:
    if isinstance(v,dict):
        for k,x in v.items():
            if re.sub(r"[^a-z0-9]","",k.lower()) in FORBIDDEN: fail(f"forbidden sensitive field at {p}.{k}.")
            reject_sensitive(x,f"{p}.{k}")
    elif isinstance(v,list):
        for i,x in enumerate(v): reject_sensitive(x,f"{p}[{i}]")
    elif isinstance(v,str):
        low=v.lower()
        if len(v)>4096 or "-----begin " in low or "client-key-data:" in low or re.search(r"[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}",v): fail(f"secret-like material at {p}.")
def quantities(v:Any,expected:set[str],c:str)->dict[str,str]:
    m=obj(v,c)
    if set(m)!=expected: fail(f"{c} must exactly cover canonical hard keys.")
    for k,x in m.items():
        if not QUANTITY.fullmatch(text(x,f"{c}.{k}",64)): fail(f"{c}.{k} is not a bounded canonical quantity.")
    return m
def integrity(v:Any,expected_uid:str,c:str)->None:
    m=obj(v,c); keys(m,{"beforeUid","afterUid","beforeGeneration","afterGeneration","beforeSpecSha256","afterSpecSha256","mutationAttempted","mutationObserved"},c)
    eq(m["beforeUid"],expected_uid,f"{c} before UID"); eq(m["afterUid"],expected_uid,f"{c} after UID")
    g=integer(m["beforeGeneration"],f"{c} before generation",1); eq(integer(m["afterGeneration"],f"{c} after generation",1),g,f"{c} generation")
    h=digest(m["beforeSpecSha256"],f"{c} before digest"); eq(digest(m["afterSpecSha256"],f"{c} after digest"),h,f"{c} spec digest")
    eq(boolean(m["mutationAttempted"],f"{c} mutation attempted"),False,f"{c} mutation attempted"); eq(boolean(m["mutationObserved"],f"{c} mutation observed"),False,f"{c} mutation observed")

def validate_evidence_document(d:dict[str,Any],e:EvidenceExpectations,root:Path)->None:
    validate_expectations(e); reject_sensitive(d)
    keys(d,{"schema","result","observedAtUtc","sourceCommit","changeIdSha256","target","governanceObjects","objectIntegrity","admissionScenarios","alertBackend","syntheticAlertScenarios","custody","limitations"},"evidence")
    eq(d["schema"],EVIDENCE_SCHEMA,"evidence schema"); eq(d["result"],"passed","evidence result"); timestamp(d["observedAtUtc"],"observedAtUtc"); eq(d["sourceCommit"],e.source_commit,"source commit"); eq(d["changeIdSha256"],e.change_id_sha256,"change ID")
    t=obj(d["target"],"target"); keys(t,{"apiServerSha256","kubeSystemUid","namespace","namespaceUid","kubernetesVersion","contextSha256"},"target")
    eq(t["apiServerSha256"],e.api_server_sha256,"API-server digest"); eq(t["kubeSystemUid"],e.kube_system_uid,"kube-system UID"); eq(t["namespace"],"coding-agent-system","namespace"); eq(t["namespaceUid"],e.namespace_uid,"namespace UID"); digest(t["contextSha256"],"context digest")
    if not K8S.fullmatch(text(t["kubernetesVersion"],"Kubernetes version",32)): fail("Kubernetes version must be an exact v1.36 patch.")
    g=parse(read(root,GOVERNANCE_POLICY_PATH),"governance policy"); hard=obj(g["resourceQuota"]["hard"],"canonical hard"); limits=arr(g["limitRange"]["limits"],"canonical limits")
    go=obj(d["governanceObjects"],"governance objects"); keys(go,{"resourceQuota","limitRange"},"governance objects")
    q=obj(go["resourceQuota"],"quota evidence"); keys(q,{"name","uid","generation","specHard","statusHard","statusUsed","observedAtUtc","objectReceiptSha256"},"quota evidence")
    eq(q["name"],"coding-agent-namespace-budget","quota name"); eq(q["uid"],e.resourcequota_uid,"quota UID"); integer(q["generation"],"quota generation",1); eq(q["specHard"],hard,"quota spec.hard"); eq(q["statusHard"],hard,"quota status.hard")
    used=quantities(q["statusUsed"],set(hard),"quota status.used")
    for k,v in PROTECTED.items(): eq(used[k],v,f"protected status.used {k}")
    timestamp(q["observedAtUtc"],"quota observedAtUtc"); digest(q["objectReceiptSha256"],"quota receipt")
    lr=obj(go["limitRange"],"LimitRange evidence"); keys(lr,{"name","uid","generation","limits","observedAtUtc","objectReceiptSha256"},"LimitRange evidence")
    eq(lr["name"],"coding-agent-container-boundaries","LimitRange name"); eq(lr["uid"],e.limitrange_uid,"LimitRange UID"); integer(lr["generation"],"LimitRange generation",1); eq(lr["limits"],limits,"LimitRange limits"); timestamp(lr["observedAtUtc"],"LimitRange observedAtUtc"); digest(lr["objectReceiptSha256"],"LimitRange receipt")
    oi=obj(d["objectIntegrity"],"object integrity"); keys(oi,{"resourceQuota","limitRange"},"object integrity"); integrity(oi["resourceQuota"],e.resourcequota_uid,"quota integrity"); integrity(oi["limitRange"],e.limitrange_uid,"LimitRange integrity")
    scenarios=index(d["admissionScenarios"],"scenarioId","admission evidence")
    if set(scenarios)!=set(SCENARIOS): fail("admission evidence must contain every scenario exactly once.")
    policy=index(parse(read(root,POLICY_PATH),"live policy")["admissionScenarios"],"id","policy scenarios")
    for n,(decision,status) in SCENARIOS.items():
        s=scenarios[n]; keys(s,{"scenarioId","result","decision","httpStatus","startedAtUtc","completedAtUtc","facts","apiAuditReceiptSha256","eventReceiptSha256","objectIdentityReceiptSha256","cleanupVerified","quotaBypassAttempted","quotaMutationObserved"},f"scenario {n}")
        eq((s["result"],s["decision"],s["httpStatus"]),("passed",decision,status),f"scenario {n} outcome"); eq(s["facts"],policy[n]["facts"],f"scenario {n} facts")
        start=timestamp(s["startedAtUtc"],f"scenario {n} start"); end=timestamp(s["completedAtUtc"],f"scenario {n} end")
        if end<start or end-start>dt.timedelta(hours=2): fail(f"scenario {n} timeline is invalid.")
        for k in ("apiAuditReceiptSha256","eventReceiptSha256","objectIdentityReceiptSha256"): digest(s[k],f"scenario {n} {k}")
        eq(boolean(s["cleanupVerified"],f"scenario {n} cleanup"),True,f"scenario {n} cleanup"); eq(boolean(s["quotaBypassAttempted"],f"scenario {n} bypass"),False,f"scenario {n} bypass"); eq(boolean(s["quotaMutationObserved"],f"scenario {n} mutation"),False,f"scenario {n} mutation")
    b=obj(d["alertBackend"],"alert backend"); keys(b,{"adapterKind","adapterConfigSha256","kubeStateMetricsImage","kubeStateMetricsConfigSha256","alertEngineIdentitySha256","notificationRouteIdentitySha256","hardUsedMappingReceiptSha256","duplicateSeriesReductionReceiptSha256","alertEngineSelfMonitoringHealthy","independentNotificationPath"},"alert backend")
    text(b["adapterKind"],"adapter kind",80)
    for k in ("adapterConfigSha256","kubeStateMetricsConfigSha256","alertEngineIdentitySha256","notificationRouteIdentitySha256","hardUsedMappingReceiptSha256","duplicateSeriesReductionReceiptSha256"): digest(b[k],f"alert backend {k}")
    image=text(b["kubeStateMetricsImage"],"kube-state-metrics image",512)
    if not IMAGE.fullmatch(image) or image.endswith("@sha256:"+"0"*64): fail("kube-state-metrics image must be digest pinned.")
    eq(boolean(b["alertEngineSelfMonitoringHealthy"],"alert engine health"),True,"alert engine health"); eq(boolean(b["independentNotificationPath"],"notification path"),True,"notification path")
    faults=index(d["syntheticAlertScenarios"],"faultId","synthetic alert evidence")
    if set(faults)!=set(FAULTS): fail("synthetic alert evidence must contain every fault exactly once.")
    for n,(alert,severity,minimum) in FAULTS.items():
        f=faults[n]; keys(f,{"faultId","result","alertId","severity","observedForSeconds","injectedAtUtc","completedAtUtc","alertObserved","notificationObserved","backendReceiptSha256","notificationReceiptSha256","canonicalObjectsMutated"},f"fault {n}")
        eq((f["result"],f["alertId"],f["severity"]),("passed",alert,severity),f"fault {n} outcome"); seconds=integer(f["observedForSeconds"],f"fault {n} duration",minimum)
        if seconds>7200: fail(f"fault {n} duration is unbounded.")
        start=timestamp(f["injectedAtUtc"],f"fault {n} start"); end=timestamp(f["completedAtUtc"],f"fault {n} end")
        if end<start or end-start>dt.timedelta(hours=3) or (end-start).total_seconds()<seconds: fail(f"fault {n} timeline is invalid.")
        observed=n!="duplicate-scrape-series"; eq(boolean(f["alertObserved"],f"fault {n} alert"),observed,f"fault {n} alert"); eq(boolean(f["notificationObserved"],f"fault {n} notification"),observed,f"fault {n} notification")
        digest(f["backendReceiptSha256"],f"fault {n} backend receipt"); digest(f["notificationReceiptSha256"],f"fault {n} notification receipt"); eq(boolean(f["canonicalObjectsMutated"],f"fault {n} mutation"),False,f"fault {n} mutation")
    c=obj(d["custody"],"custody"); keys(c,{"producerIdentitySha256","approverIdentitySha256","approvalReceiptSha256","protectedArtifactUriSha256","retentionDays","repositoryFixture","liveCluster","protectedExternalRunner"},"custody")
    for k in ("producerIdentitySha256","approverIdentitySha256","approvalReceiptSha256","protectedArtifactUriSha256"): digest(c[k],f"custody {k}")
    if c["producerIdentitySha256"]==c["approverIdentitySha256"]: fail("producer and approver must be independent.")
    integer(c["retentionDays"],"retention",365); eq(c["repositoryFixture"],False,"repository fixture"); eq(c["liveCluster"],True,"live cluster"); eq(c["protectedExternalRunner"],True,"protected runner")
    eq(d["limitations"],["ResourceQuota status.used is not infrastructure or workload capacity proof.","Metric alerts are not API-server admission receipts.","This artifact does not replace independent GitHub, Azure, SQL, OIDC, Sigstore, GHCR, or end-to-end production acceptance."],"limitations")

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
    data=stable(directory/EVIDENCE_NAME,2*1024*1024); side=stable(directory/SIDECAR_NAME,256)
    expected=f"{hashlib.sha256(data).hexdigest()}  {EVIDENCE_NAME}\n".encode("ascii")
    if side!=expected: fail("SHA-256 sidecar does not bind exact evidence bytes.")
    try: source=data.decode("utf-8")
    except UnicodeDecodeError as ex: raise ValueError("evidence must be UTF-8.") from ex
    validate_evidence_document(parse(source,"live evidence"),e,root)
def expectations(args:argparse.Namespace)->EvidenceExpectations:
    return EvidenceExpectations(args.expected_api_server_sha256,args.expected_kube_system_uid,args.expected_namespace_uid,args.expected_resourcequota_uid,args.expected_limitrange_uid,args.expected_source_commit,args.expected_change_id_sha256)
def main()->int:
    p=argparse.ArgumentParser(description=__doc__); p.add_argument("repository_root",nargs="?",default=".",type=Path); p.add_argument("--evidence-dir",type=Path)
    for name in ("api-server-sha256","kube-system-uid","namespace-uid","resourcequota-uid","limitrange-uid","source-commit","change-id-sha256"): p.add_argument("--expected-"+name)
    a=p.parse_args()
    try:
        root=a.repository_root.resolve(); validate_repository(root)
        values=(a.expected_api_server_sha256,a.expected_kube_system_uid,a.expected_namespace_uid,a.expected_resourcequota_uid,a.expected_limitrange_uid,a.expected_source_commit,a.expected_change_id_sha256)
        if a.evidence_dir is None:
            if any(x is not None for x in values): fail("external expectations require --evidence-dir.")
        else:
            if any(x is None for x in values): fail("every external expectation is required for evidence validation.")
            validate_evidence_directory(a.evidence_dir.resolve(),expectations(a),root)
    except (OSError,ValueError) as ex:
        print(f"Namespace governance live acceptance contract failed: {ex}",file=sys.stderr); return 1
    print("Namespace governance live acceptance repository contract passed; live evidence not supplied." if a.evidence_dir is None else "Namespace governance live acceptance evidence passed."); return 0
if __name__=="__main__": raise SystemExit(main())
