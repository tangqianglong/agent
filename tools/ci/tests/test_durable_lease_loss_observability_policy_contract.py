#!/usr/bin/env python3
from __future__ import annotations
import importlib.util,json,shutil,tempfile,unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[3]
VALIDATOR=ROOT/"tools/ci/validate_durable_lease_loss_observability_policy.py"
SPEC=importlib.util.spec_from_file_location("durable_lease_loss_observability",VALIDATOR)
assert SPEC is not None and SPEC.loader is not None
contract=importlib.util.module_from_spec(SPEC);SPEC.loader.exec_module(contract)
class DurableLeaseLossObservabilityPolicyTests(unittest.TestCase):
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
   root=Path(directory);self.fixture(root);path=root/relative;source=path.read_text(encoding="utf-8")
   self.assertEqual(1,source.count(old));path.write_text(source.replace(old,new),encoding="utf-8",newline="\n")
   with self.assertRaisesRegex(ValueError,message):contract.validate(root)
 def test_repository_contract(self)->None:contract.validate(ROOT)
 def test_rejects_dynamic_attribute(self)->None:self.reject_policy(lambda p:p["instrument"]["allowedAttributes"].append("job_id"),"instrument identity")
 def test_rejects_api_role_removal(self)->None:self.reject_policy(lambda p:p["scope"].update(processRoles=["Worker"]),"scope")
 def test_rejects_missing_telemetry_as_healthy(self)->None:self.reject_policy(lambda p:p["pipeline"].update(silenceDisposition="healthy"),"pipeline")
 def test_rejects_backend_mapping_opt_out(self)->None:self.reject_policy(lambda p:p["pipeline"].update(backendMetricNameMappingRequired=False),"pipeline")
 def test_rejects_correlation_reason_drift(self)->None:self.reject_policy(lambda p:p["correlation"].update(requiredMatch={"reason":"dynamic"}),"correlation match")
 def test_rejects_critical_alert_demotion(self)->None:self.reject_policy(lambda p:p["alerts"][1].update(severity="warning"),"durable-lease-loss-with-terminal-loser")
 def test_rejects_alert_removal(self)->None:self.reject_policy(lambda p:p["alerts"].pop(),"exactly two")
 def test_rejects_public_instrument(self)->None:self.replace_and_reject(contract.DIAGNOSTICS_PATH,"private static readonly Counter<long> LeaseLosses","public static readonly Counter<long> LeaseLosses","failure-isolated lease-loss diagnostics")
 def test_rejects_wrapper_bypass(self)->None:self.replace_and_reject(contract.MANAGER_PATH,"AgentDiagnostics.TryRecordLeaseLoss();\n                _logger.LogWarning(exception,","AgentDiagnostics.LeaseLosses.Add(1);\n                _logger.LogWarning(exception,","bypasses wrapper")
 def test_rejects_wrapper_call_removal(self)->None:self.replace_and_reject(contract.MANAGER_PATH,"AgentDiagnostics.TryRecordLeaseLoss();\n            activity?.SetStatus","_ = true;\n            activity?.SetStatus","wrapper call count")
 def test_rejects_deadline_wrapper_call_removal(self)->None:self.replace_and_reject(contract.MANAGER_PATH,'AgentDiagnostics.TryRecordLeaseLoss();\n                TryLog(() => notification.Manager._logger.LogWarning(','_ = true;\n                TryLog(() => notification.Manager._logger.LogWarning(',"wrapper call count")
 def test_rejects_deadline_wrapper_bypass(self)->None:self.replace_and_reject(contract.MANAGER_PATH,'AgentDiagnostics.TryRecordLeaseLoss();\n                TryLog(() => notification.Manager._logger.LogWarning(','AgentDiagnostics.LeaseLosses.Add(1);\n                TryLog(() => notification.Manager._logger.LogWarning(',"bypasses wrapper")
 def test_rejects_hostile_listener_test_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,"CancellationReconciliation_HostileLeaseLossObserverCannotBlockAuthorityConvergence","ObserverCanBlockAuthority","hostile-listener regression")
 def test_rejects_cache_convergence_assertion_removal(self)->None:self.replace_and_reject(contract.TEST_PATH,"Assert.NotSame(staleState, cachedState)","Assert.Same(staleState, cachedState)","hostile-listener regression")
 def test_rejects_nonparallel_collection_removal(self)->None:self.replace_and_reject(contract.COLLECTION_PATH,"DisableParallelization = true","DisableParallelization = false","telemetry collection")
 def test_rejects_runbook_policy_reference_removal(self)->None:self.replace_and_reject(contract.RUNBOOK_PATH,"durable-lease-loss-alert-policy.json","lease-loss-policy.json",contract.RUNBOOK_PATH)
 def test_rejects_reference_review_policy_removal(self)->None:self.replace_and_reject(contract.REFERENCE_REVIEW_PATH,"durable-lease-loss-alert-policy.json","lease-loss-policy.json",contract.REFERENCE_REVIEW_PATH)
 def test_rejects_production_ci_gate_removal(self)->None:self.replace_and_reject(contract.WORKFLOWS[0],contract.COMMAND,"python3 -c \"print('skip')\"","production-ci")
 def test_rejects_release_gate_removal(self)->None:self.replace_and_reject(contract.WORKFLOWS[1],contract.COMMAND,"python3 -c \"print('skip')\"","release-image")
if __name__=="__main__":unittest.main()
