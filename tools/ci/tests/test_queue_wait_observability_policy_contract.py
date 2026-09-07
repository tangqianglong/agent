from __future__ import annotations
import importlib.util,json,shutil,tempfile,unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[3]
VALIDATOR=ROOT/"tools/ci/validate_queue_wait_observability_policy.py"
SPEC=importlib.util.spec_from_file_location("queue_wait_observability",VALIDATOR)
assert SPEC is not None and SPEC.loader is not None
contract=importlib.util.module_from_spec(SPEC);SPEC.loader.exec_module(contract)
class QueueWaitObservabilityPolicyTests(unittest.TestCase):
 files=(contract.POLICY_PATH,contract.DIAGNOSTICS_PATH,contract.MANAGER_PATH,contract.TEST_PATH,contract.COLLECTION_PATH,contract.OBSERVABILITY_README_PATH,contract.ROOT_README_PATH,contract.RUNBOOK_PATH,contract.DEPLOYMENT_PATH,contract.REFERENCE_REVIEW_PATH,*contract.WORKFLOWS)
 def fixture(self,root:Path)->None:
  for relative in self.files:
   target=root/relative;target.parent.mkdir(parents=True,exist_ok=True);shutil.copyfile(ROOT/relative,target)
 @staticmethod
 def policy(root:Path)->dict:return json.loads((root/contract.POLICY_PATH).read_text(encoding="utf-8"))
 @staticmethod
 def save(root:Path,value:dict)->None:(root/contract.POLICY_PATH).write_text(json.dumps(value,indent=2)+"\n",encoding="utf-8",newline="\n")
 def reject_policy(self,mutation,message:str)->None:
  with tempfile.TemporaryDirectory() as directory:
   root=Path(directory);self.fixture(root);value=self.policy(root);mutation(value);self.save(root,value)
   with self.assertRaisesRegex(ValueError,message):contract.validate(root)
 def replace_and_reject(self,relative:str,old:str,new:str,message:str)->None:
  with tempfile.TemporaryDirectory() as directory:
   root=Path(directory);self.fixture(root);path=root/relative;source=path.read_text(encoding="utf-8");self.assertEqual(1,source.count(old));path.write_text(source.replace(old,new),encoding="utf-8",newline="\n")
   with self.assertRaisesRegex(ValueError,message):contract.validate(root)
 def test_repository_contract(self)->None:contract.validate(ROOT)
 def test_rejects_api_role(self)->None:self.reject_policy(lambda p:p["scope"].update(processRoles=["Api","Worker"]),"scope")
 def test_rejects_lease_allowlist_drift(self)->None:self.reject_policy(lambda p:p.update(leaseAllowlist=[False,True,"unknown"]),"lease allowlist")
 def test_rejects_forbidden_attribute(self)->None:self.reject_policy(lambda p:p["instruments"][0]["allowedAttributes"].append("job_id"),"attributes")
 def test_rejects_missing_telemetry_as_healthy(self)->None:self.reject_policy(lambda p:p["pipeline"].update(silenceDisposition="healthy"),"pipeline")
 def test_rejects_critical_alert_demotion(self)->None:self.reject_policy(lambda p:p["alerts"][1].update(severity="warning"),"queue-wait-latency-critical")
 def test_rejects_alert_removal(self)->None:self.reject_policy(lambda p:p["alerts"].pop(),"alert count")
 def test_rejects_public_histogram(self)->None:self.replace_and_reject(contract.DIAGNOSTICS_PATH,"private static readonly Histogram<double> QueueWaitMilliseconds","public static readonly Histogram<double> QueueWaitMilliseconds","failure-isolated queue-wait diagnostics")
 def test_rejects_manager_direct_publication(self)->None:self.replace_and_reject(contract.MANAGER_PATH,"AgentDiagnostics.TryRecordQueueWait(","AgentDiagnostics.QueueWaitMilliseconds.Record(","manager bypasses")
 def test_rejects_wrapper_validation_removal(self)->None:self.replace_and_reject(contract.DIAGNOSTICS_PATH,"public static bool TryRecordQueueWait(\n        double elapsedMilliseconds,\n        bool hasLease)\n    {\n        if (!double.IsFinite(elapsedMilliseconds) || elapsedMilliseconds < 0)","public static bool TryRecordQueueWait(\n        double elapsedMilliseconds,\n        bool hasLease)\n    {\n        if (elapsedMilliseconds < 0)","queue-wait failure containment")
 def test_rejects_wrapper_catch_removal(self)->None:self.replace_and_reject(contract.DIAGNOSTICS_PATH,"observer fails synchronously before worker settlement begins","observer failure is ignored","queue-wait failure containment")
 def test_rejects_hostile_listener_test_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,"QueueWaitTelemetry_HostileObserverCannotLeakAdmissionWhenClaimNoLongerRunnable","ObserverCanLeakAdmission","queue-wait hostile-listener regression")
 def test_rejects_slot_clear_assertion_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,"Assert.True(observedLease);\n        Assert.Equal(0, GetIntField(state, \"SlotHeld\"));","Assert.True(observedLease);\n        Assert.Equal(1, GetIntField(state, \"SlotHeld\"));","queue-wait hostile-listener regression")
 def test_rejects_admission_count_assertion_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,"Assert.True(observedLease);\n        Assert.Equal(0, GetIntField(state, \"SlotHeld\"));\n        Assert.Equal(1, admission.CurrentCount);","Assert.True(observedLease);\n        Assert.Equal(0, GetIntField(state, \"SlotHeld\"));\n        Assert.Equal(0, admission.CurrentCount);","queue-wait hostile-listener regression")
 def test_rejects_reacquisition_assertion_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,"Assert.True(observedLease);\n        Assert.Equal(0, GetIntField(state, \"SlotHeld\"));\n        Assert.Equal(1, admission.CurrentCount);\n        Assert.True(admission.Wait(0));\n        admission.Release();","Assert.True(observedLease);\n        Assert.Equal(0, GetIntField(state, \"SlotHeld\"));\n        Assert.Equal(1, admission.CurrentCount);\n        Assert.False(admission.Wait(0));\n        admission.Release();","queue-wait capacity reacquisition")
 def test_rejects_nonparallel_collection_removal(self)->None:self.replace_and_reject(contract.COLLECTION_PATH,"DisableParallelization = true","DisableParallelization = false","telemetry collection")
 def test_rejects_runbook_reference_removal(self)->None:self.replace_and_reject(contract.RUNBOOK_PATH,"queue-wait-alert-policy.json","queue-policy.json",contract.RUNBOOK_PATH)
 def test_rejects_production_ci_gate_removal(self)->None:self.replace_and_reject(contract.WORKFLOWS[0],contract.COMMAND,"python3 -c \"print('skip')\"","production-ci")
 def test_rejects_release_gate_removal(self)->None:self.replace_and_reject(contract.WORKFLOWS[1],contract.COMMAND,"python3 -c \"print('skip')\"","release-image")
if __name__=="__main__":unittest.main()
