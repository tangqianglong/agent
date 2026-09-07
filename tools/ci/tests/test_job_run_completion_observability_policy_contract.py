from __future__ import annotations
import importlib.util,json,shutil,tempfile,unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[3]
VALIDATOR=ROOT/"tools/ci/validate_job_run_completion_observability_policy.py"
SPEC=importlib.util.spec_from_file_location("job_run_completion_observability",VALIDATOR)
assert SPEC is not None and SPEC.loader is not None
contract=importlib.util.module_from_spec(SPEC);SPEC.loader.exec_module(contract)
class JobRunCompletionObservabilityPolicyTests(unittest.TestCase):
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
 def test_rejects_status_allowlist_drift(self)->None:self.reject_policy(lambda p:p["statusAllowlist"].append("Dynamic"),"status allowlist")
 def test_rejects_forbidden_attribute(self)->None:self.reject_policy(lambda p:p["instruments"][0]["allowedAttributes"].append("job_id"),"attributes")
 def test_rejects_missing_telemetry_as_healthy(self)->None:self.reject_policy(lambda p:p["pipeline"].update(silenceDisposition="healthy"),"pipeline")
 def test_rejects_critical_alert_demotion(self)->None:self.reject_policy(lambda p:p["alerts"][1].update(severity="warning"),"job-run-duration-critical")
 def test_rejects_alert_removal(self)->None:self.reject_policy(lambda p:p["alerts"].pop(),"alert count")
 def test_rejects_public_counter(self)->None:self.replace_and_reject(contract.DIAGNOSTICS_PATH,"private static readonly Counter<long> JobRunsCompleted","public static readonly Counter<long> JobRunsCompleted","failure-isolated job-run diagnostics")
 def test_rejects_public_histogram(self)->None:self.replace_and_reject(contract.DIAGNOSTICS_PATH,"private static readonly Histogram<double> JobRunMilliseconds","public static readonly Histogram<double> JobRunMilliseconds","failure-isolated job-run diagnostics")
 def test_rejects_manager_direct_publication(self)->None:self.replace_and_reject(contract.MANAGER_PATH,"AgentDiagnostics.TryRecordJobRunCompletion(finalStatus, elapsedMilliseconds);","AgentDiagnostics.JobRunsCompleted.Add(1);","manager bypasses")
 def test_rejects_release_after_telemetry(self)->None:self.replace_and_reject(contract.MANAGER_PATH,"ReleaseAdmissionSlot(state);\n\n        activity?.SetTag","activity?.SetTag", "terminal settlement helper")
 def test_rejects_hostile_listener_test_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,"TerminalSettlement_HostileObserversCannotLeakAdmissionCapacityOrSuppressSiblingMetric","ObserverCanLeakCapacity","hostile-listener regression")
 def test_rejects_admission_count_assertion_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,'Assert.Equal("Failed", completionStatus);\n        Assert.Equal(0, GetIntField(state, "SlotHeld"));\n        Assert.Equal(1, admission.CurrentCount);','Assert.Equal("Failed", completionStatus);\n        Assert.Equal(0, GetIntField(state, "SlotHeld"));\n        Assert.Equal(0, admission.CurrentCount);','hostile-listener regression')
 def test_rejects_sibling_metric_assertion_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,"Assert.Equal(1, Volatile.Read(ref completionObservations));","Assert.Equal(0, Volatile.Read(ref completionObservations));","hostile-listener regression")
 def test_rejects_nonparallel_collection_removal(self)->None:self.replace_and_reject(contract.COLLECTION_PATH,"DisableParallelization = true","DisableParallelization = false","telemetry collection")
 def test_rejects_runbook_reference_removal(self)->None:self.replace_and_reject(contract.RUNBOOK_PATH,"job-run-completion-alert-policy.json","job-run-policy.json",contract.RUNBOOK_PATH)
 def test_rejects_production_ci_gate_removal(self)->None:self.replace_and_reject(contract.WORKFLOWS[0],contract.COMMAND,"python3 -c \"print('skip')\"","production-ci")
 def test_rejects_release_gate_removal(self)->None:self.replace_and_reject(contract.WORKFLOWS[1],contract.COMMAND,"python3 -c \"print('skip')\"","release-image")
if __name__=="__main__":unittest.main()
