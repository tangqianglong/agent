from __future__ import annotations
import importlib.util,json,shutil,tempfile,unittest
from pathlib import Path
ROOT=Path(__file__).resolve().parents[3]
VALIDATOR=ROOT/"tools/ci/validate_durable_command_lifecycle_observability_policy.py"
SPEC=importlib.util.spec_from_file_location("durable_command_lifecycle_observability",VALIDATOR)
assert SPEC is not None and SPEC.loader is not None
contract=importlib.util.module_from_spec(SPEC);SPEC.loader.exec_module(contract)

class DurableCommandLifecycleObservabilityPolicyTests(unittest.TestCase):
 files=(
  contract.PUBLICATION_PATH,contract.PUBLICATION_TEST_PATH,contract.PUBLICATION_POLICY_PATH,
  contract.RECONCILIATION_EXPORT_TEST_PATH,
  contract.ADMISSION_PATH,contract.ADMISSION_TEST_PATH,
  contract.METRIC_TEST_PATH,contract.METRIC_EXPORT_TEST_PATH,
  contract.POLICY_PATH,contract.DIAGNOSTICS_PATH,contract.EXECUTOR_PATH,contract.TEST_PATH,
  contract.COLLECTION_PATH,contract.README_PATH,contract.RUNBOOK_PATH,contract.DEPLOYMENT_PATH,
  *contract.WORKFLOWS,
 )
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
 def test_rejects_reconciliation_outcome_drift(self)->None:self.reject_policy(lambda p:p["dimensions"]["reconciliationOutcome"].pop(),"reconciliation outcomes")
 def test_rejects_cleanup_outcome_drift(self)->None:self.reject_policy(lambda p:p["dimensions"]["externalCleanupOutcome"].append("dynamic"),"external cleanup outcomes")
 def test_rejects_dynamic_attribute(self)->None:self.reject_policy(lambda p:p["instruments"][2]["allowedAttributes"].append("container"),"attributes")
 def test_rejects_cleanup_alert_demotion(self)->None:self.reject_policy(lambda p:p["alerts"][2].update(severity="warning"),"command-external-cleanup-failure")
 def test_rejects_missing_telemetry_as_healthy(self)->None:self.reject_policy(lambda p:p["pipeline"].update(silenceDisposition="healthy"),"pipeline")
 def test_rejects_backend_mapping_opt_out(self)->None:self.reject_policy(lambda p:p["pipeline"].update(backendMetricNameMappingRequired=False),"pipeline")
 def test_rejects_public_reconciliation_instrument(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,"private static readonly Counter<long> CommandReconciliationAttempts","public static readonly Counter<long> CommandReconciliationAttempts","failure-isolated durable-command diagnostics")
 def test_rejects_reconciliation_wrapper_bypass(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,"AgentDiagnostics.TryRecordCommandReconciliation(","AgentDiagnostics.CommandReconciliationAttempts.Add(","wrapper call|bypass")
 def test_rejects_cleanup_wrapper_bypass(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,"AgentDiagnostics.TryRecordCommandExternalCleanup(outcome)","AgentDiagnostics.CommandExternalCleanupAttempts.Add(1)","cleanup wrapper call|bypass")
 def test_rejects_runtime_reconciliation_allowlist_drift(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'"identity_conflict" => "identity_conflict"','"identity_conflict" => "dynamic"',"runtime reconciliation allowlist")
 def test_rejects_runtime_cleanup_allowlist_drift(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'"timeout" => TryAdjustNonNegative(ref _commandExternalCleanupTimeout, 1)','"dynamic" => TryAdjustNonNegative(ref _commandExternalCleanupTimeout, 1)',"runtime cleanup allowlist")
 def test_rejects_reconciliation_hostile_listener_regression_removal(self)->None:
  self.replace_and_reject(contract.TEST_PATH,"ExecuteAsync_HostileReconciliationMetricObserverCannotReplaceVerifiedReceipt","MetricObserverCanReplaceReconciledReceipt","hostile-listener regression")
 def test_rejects_cleanup_hostile_listener_regression_removal(self)->None:
  self.replace_and_reject(contract.TEST_PATH,"ExecuteAsync_VerifiedReplay_HostileCleanupMetricObserverCannotHideReceipt","MetricObserverCanHideVerifiedReceipt","hostile-listener regression")
 def test_rejects_nonparallel_collection_removal(self)->None:
  self.replace_and_reject(contract.COLLECTION_PATH,"DisableParallelization = true","DisableParallelization = false","telemetry collection")
 def test_rejects_production_ci_gate_removal(self)->None:
  self.replace_and_reject(contract.WORKFLOWS[0],contract.COMMAND,"python3 -c \"print('skip')\"","production-ci")
 def test_rejects_release_gate_removal(self)->None:
  self.replace_and_reject(contract.WORKFLOWS[1],contract.COMMAND,"python3 -c \"print('skip')\"","release-image")


 def test_rejects_cleanup_lifetime_execution_context_guard_removal(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'if (ExecutionContext.IsFlowSuppressed()) return TryCleanupCoreAsync(dispatcher, externalIdentity);','if (false) return TryCleanupCoreAsync(dispatcher, externalIdentity);',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_execution_context_flow(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'using (ExecutionContext.SuppressFlow())','using (new MemoryStream())',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_timer_token(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'var timeout = new CancellationTokenSource();','var timeout = new CancellationTokenSource(externalCleanupTimeout);',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_using_token(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'var timeout = new CancellationTokenSource();','using var timeout = new CancellationTokenSource();',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_inline_dispatch(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'cleanupTask = Task.Run(\n                () => dispatcher.CleanupAsync(externalIdentity, timeout.Token),\n                CancellationToken.None);','cleanupTask = dispatcher.CleanupAsync(externalIdentity, timeout.Token);',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_cancelled_dispatch(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'CancellationToken.None);\n        }\n        catch (Exception)\n        {\n            timeout.Dispose();','timeout.Token);\n        }\n        catch (Exception)\n        {\n            timeout.Dispose();',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_sync_cancel(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'cancellationTask = timeout.CancelAsync();','timeout.Cancel();',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_callback_join(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'cancellationTask = timeout.CancelAsync();','cancellationTask = timeout.CancelAsync();\n                await cancellationTask;',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_deadline_identity(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'if (completed != cleanupTask)','if (completed == cleanupTask)',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_exception_inferred_deadline(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'var completed = await Task.WhenAny(cleanupTask, deadlineTask);','var completed = await Task.WhenAny(cleanupTask.WaitAsync(externalCleanupTimeout), deadlineTask);',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_unobserved_backend(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'await cleanupTask;\n            RecordExternalCleanup("completed");','RecordExternalCleanup("completed");',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_deadline_timer_leak(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'deadline.Cancel();','// deadline.Cancel();',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_missing_cleanup_settlement(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false);','await cancellationTask.ConfigureAwait(false);',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_missing_callback_settlement(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false);','await cleanupTask.ConfigureAwait(false);',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_fault_only_observer(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false);','await cleanupTask.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_early_dispose(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'_ = ObserveExternalCleanupSettlementAndDisposeAsync(\n                timeout, cleanupTask, cancellationTask, admission.TransferToSettlement());','timeout.Dispose();\n            _ = ObserveExternalCleanupSettlementAndDisposeAsync(\n                timeout, cleanupTask, cancellationTask, admission.TransferToSettlement());',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_missing_final_dispose(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'finally\n        {\n            try { timeout.Dispose(); }\n            finally { admission.Dispose(); }\n        }','finally\n        {\n            admission.Dispose();\n        }',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_schedule_failure_leak(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'timeout.Dispose();\n            RecordExternalCleanup("failure");','RecordExternalCleanup("failure");',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_unobserved_callback_fault(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'catch (Exception)\n        {\n            // Late backend/callback faults','catch (TimeoutException)\n        {\n            // Late backend/callback faults',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_backend_failure_misclassified(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'RecordExternalCleanup("failure");\n            // The verified command','RecordExternalCleanup("timeout");\n            // The verified command',"durable cleanup cancellation lifetime")
 def test_rejects_cleanup_lifetime_regression_1_removal(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExternalCleanupDeadlineRetainsTokenUntilLateTaskSettles',"RemovedLifetimeRegression1","durable cleanup cancellation lifetime regression")
 def test_rejects_cleanup_lifetime_regression_2_removal(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExternalCleanupLocalTimeoutIsFailure',"RemovedLifetimeRegression2","durable cleanup cancellation lifetime regression")
 def test_rejects_cleanup_lifetime_regression_3_removal(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExternalCleanupDeadlineDoesNotJoinCancellationCallbacks',"RemovedLifetimeRegression3","durable cleanup cancellation lifetime regression")
 def test_rejects_cleanup_lifetime_regression_4_removal(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExternalCleanupLocalCancellationIsFailure',"RemovedLifetimeRegression4","durable cleanup cancellation lifetime regression")
 def test_rejects_cleanup_lifetime_regression_5_removal(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExternalCleanupTerminalTaskDisposesToken',"RemovedLifetimeRegression5","durable cleanup cancellation lifetime regression")
 def test_rejects_cleanup_lifetime_regression_6_removal(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'private static async Task AssertExternalCleanupTokenDisposedAsync(CancellationToken token)',"RemovedLifetimeRegression6","durable cleanup cancellation lifetime regression")
 def test_rejects_cleanup_lifetime_runbook_boundary_removal(self)->None:
  self.replace_and_reject(contract.RUNBOOK_PATH,'The cleanup token source stays alive until both the cleanup task and asynchronous cancellation callbacks settle.',"Dispose cleanup state at deadline.","durable cleanup cancellation lifetime documentation")
 def test_rejects_cleanup_lifetime_readme_boundary_removal(self)->None:
  self.replace_and_reject(contract.README_PATH,'The cleanup token source stays alive until both the cleanup task and asynchronous cancellation callbacks settle.',"Dispose cleanup state at deadline.","durable cleanup cancellation lifetime documentation")


 def test_rejects_cleanup_collection_public_counter(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'private static readonly ObservableCounter<long> CommandExternalCleanupAttempts','public static readonly ObservableCounter<long> CommandExternalCleanupAttempts',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_sync_counter(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'ObservableCounter<long> CommandExternalCleanupAttempts','Counter<long> CommandExternalCleanupAttempts',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_unbound_observer(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'            ObserveCommandExternalCleanupAttempts,','            () => Array.Empty<Measurement<long>>(),',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_public_total(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'private static long _commandExternalCleanupCompleted;','public static long _commandExternalCleanupCompleted;',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_inline_listener(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'"completed" => TryAdjustNonNegative(ref _commandExternalCleanupCompleted, 1)','"completed" => CommandExternalCleanupAttempts.Add(1)',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_wrong_total(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'"completed" => TryAdjustNonNegative(ref _commandExternalCleanupCompleted, 1)','"completed" => TryAdjustNonNegative(ref _commandExternalCleanupFailed, 1)',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_unchecked_increment(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'"completed" => TryAdjustNonNegative(ref _commandExternalCleanupCompleted, 1)','"completed" => Interlocked.Increment(ref _commandExternalCleanupCompleted) > 0',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_unknown_accepted(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'"timeout" => TryAdjustNonNegative(ref _commandExternalCleanupTimeout, 1),\n        _ => false','"timeout" => TryAdjustNonNegative(ref _commandExternalCleanupTimeout, 1),\n        _ => true',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_collection_reset(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'Volatile.Read(ref _commandExternalCleanupCompleted)','Interlocked.Exchange(ref _commandExternalCleanupCompleted, 0)',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_unsynchronized_read(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'Volatile.Read(ref _commandExternalCleanupFailed)','_commandExternalCleanupFailed',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_dynamic_label(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'new(Volatile.Read(ref _commandExternalCleanupCompleted),\n            new KeyValuePair<string, object?>("outcome", "completed"))','new(Volatile.Read(ref _commandExternalCleanupCompleted),\n            new KeyValuePair<string, object?>("operation", "completed"))',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_literal_whitespace_drift(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'new(Volatile.Read(ref _commandExternalCleanupFailed),\n            new KeyValuePair<string, object?>("outcome", "failure"))','new(Volatile.Read(ref _commandExternalCleanupFailed),\n            new KeyValuePair<string, object?>("outcome", "failure "))',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_per_event_task(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'public static bool TryRecordCommandExternalCleanup(string outcome) => outcome switch','public static bool TryRecordCommandExternalCleanup(string outcome) => Task.Run(() => outcome).Result switch',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_unit_drift(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'ObserveCommandExternalCleanupAttempts,\n            "{attempt}",','ObserveCommandExternalCleanupAttempts,\n            "ms",',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_extra_series(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'new(Volatile.Read(ref _commandExternalCleanupTimeout),\n            new KeyValuePair<string, object?>("outcome", "timeout"))','new(Volatile.Read(ref _commandExternalCleanupTimeout),\n            new KeyValuePair<string, object?>("outcome", "timeout")),\n        new(0, new KeyValuePair<string, object?>("outcome", "dynamic"))',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_negative_increment(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'"failure" => TryAdjustNonNegative(ref _commandExternalCleanupFailed, 1)','"failure" => TryAdjustNonNegative(ref _commandExternalCleanupFailed, -1)',"external cleanup collection isolation|runtime cleanup allowlist|failure-isolated durable-command diagnostics")
 def test_rejects_cleanup_collection_blocked_listener_regression(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_BlockingCleanupMetricCannotHoldReceiptOrTokenDisposal','RemovedBlockedListenerRegression',"external cleanup blocked-listener regression|external cleanup metric regression|external cleanup SDK regression")
 def test_rejects_cleanup_collection_unknown_regression(self)->None:
  self.replace_and_reject(contract.METRIC_TEST_PATH,'UnknownOutcome_DoesNotCreateOrMutateSeries','RemovedUnknownOutcomeRegression',"external cleanup blocked-listener regression|external cleanup metric regression|external cleanup SDK regression")
 def test_rejects_cleanup_collection_concurrent_regression(self)->None:
  self.replace_and_reject(contract.METRIC_TEST_PATH,'ConcurrentUpdates_AreExactAndRepeatedCollectionIsReadOnly','RemovedConcurrencyRegression',"external cleanup blocked-listener regression|external cleanup metric regression|external cleanup SDK regression")
 def test_rejects_cleanup_collection_throwing_regression(self)->None:
  self.replace_and_reject(contract.METRIC_TEST_PATH,'Updates_DoNotExecuteThrowingMeasurementCallbacks','RemovedThrowingRegression',"external cleanup blocked-listener regression|external cleanup metric regression|external cleanup SDK regression")
 def test_rejects_cleanup_collection_overflow_regression(self)->None:
  self.replace_and_reject(contract.METRIC_TEST_PATH,'Overflow_IsRejectedWithoutResetOrWrapping','RemovedOverflowRegression',"external cleanup blocked-listener regression|external cleanup metric regression|external cleanup SDK regression")
 def test_rejects_cleanup_collection_collection_regression(self)->None:
  self.replace_and_reject(contract.METRIC_TEST_PATH,'[Collection(DurableCommandTelemetryCollection.Name)]','[Collection("ParallelTelemetry")]',"external cleanup blocked-listener regression|external cleanup metric regression|external cleanup SDK regression")
 def test_rejects_cleanup_collection_sdk_regression(self)->None:
  self.replace_and_reject(contract.METRIC_EXPORT_TEST_PATH,'ObservableCounter_SdkExportsThreeCumulativeSeriesWithoutResetAcrossReaders','RemovedExportRegression',"external cleanup blocked-listener regression|external cleanup metric regression|external cleanup SDK regression")
 def test_rejects_cleanup_collection_temporality_regression(self)->None:
  self.replace_and_reject(contract.METRIC_EXPORT_TEST_PATH,'TemporalityPreference = MetricReaderTemporalityPreference.Cumulative','TemporalityPreference = MetricReaderTemporalityPreference.Delta',"external cleanup blocked-listener regression|external cleanup metric regression|external cleanup SDK regression")
 def test_rejects_cleanup_collection_runbook_boundary_removal(self)->None:
  self.replace_and_reject(contract.RUNBOOK_PATH,'Measurement callbacks run only during observable collection, never on the verified-receipt or cleanup-token disposal path.',"Callbacks may block receipts.","external cleanup collection documentation")
 def test_rejects_cleanup_collection_readme_boundary_removal(self)->None:
  self.replace_and_reject(contract.README_PATH,'Measurement callbacks run only during observable collection, never on the verified-receipt or cleanup-token disposal path.',"Callbacks may block receipts.","external cleanup collection documentation")

 def test_rejects_cleanup_admission_public_gate(self)->None:
  self.replace_and_reject(contract.ADMISSION_PATH,'internal sealed class DurableCleanupAdmissionGate','public sealed class DurableCleanupAdmissionGate','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_unbounded_limit(self)->None:
  self.replace_and_reject(contract.ADMISSION_PATH,'MaximumReservations = 64','MaximumReservations = 65','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_unshared_gate(self)->None:
  self.replace_and_reject(contract.ADMISSION_PATH,'internal static DurableCleanupAdmissionGate Shared','internal DurableCleanupAdmissionGate Shared','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_capacity_waiter(self)->None:
  self.replace_and_reject(contract.ADMISSION_PATH,'_slots.Wait(0)','_slots.Wait(1)','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_transfer_duplicate_authority(self)->None:
  self.replace_and_reject(contract.ADMISSION_PATH,'var slots = Interlocked.Exchange(ref _slots, null)','var slots = _slots','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_repeated_release(self)->None:
  self.replace_and_reject(contract.ADMISSION_PATH,'public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();','public void Dispose() => _slots?.Release();','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_missing_release(self)->None:
  self.replace_and_reject(contract.ADMISSION_PATH,'public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();','public void Dispose() { }','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_per_executor_budget(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'this.cleanupAdmission = cleanupAdmission ?? DurableCleanupAdmissionGate.Shared;','this.cleanupAdmission = cleanupAdmission ?? new DurableCleanupAdmissionGate(64);','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_late_reservation(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'using var admission = cleanupAdmission.TryAcquire();','using var prematureToken = new CancellationTokenSource();\n        using var admission = cleanupAdmission.TryAcquire();','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_saturated_backend_work(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'if (admission is null)\n        {\n            RecordExternalCleanup("failure");','if (admission is null)\n        {\n            _ = dispatcher.CleanupAsync(externalIdentity, CancellationToken.None);\n            RecordExternalCleanup("failure");','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_saturated_success(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'if (admission is null)\n        {\n            RecordExternalCleanup("failure");','if (admission is null)\n        {\n            RecordExternalCleanup("completed");','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_saturated_fallthrough(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'if (admission is null)\n        {\n            RecordExternalCleanup("failure");\n            return;\n        }','if (admission is null)\n        {\n            RecordExternalCleanup("failure");\n        }','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_missing_transfer(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'timeout, cleanupTask, cancellationTask, admission.TransferToSettlement());','timeout, cleanupTask, cancellationTask, admission);','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_receipt_early_release(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'deadline.Cancel();\n            _ = ObserveExternalCleanupSettlementAndDisposeAsync(','deadline.Cancel();\n            admission.Dispose();\n            _ = ObserveExternalCleanupSettlementAndDisposeAsync(','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_observer_missing_release(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'finally { admission.Dispose(); }','finally { }','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_callback_not_retained(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false);','await cleanupTask.ConfigureAwait(false);','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_shared_regression(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_SharedExternalCleanupAdmissionBoundsRetainedTasksAcrossExecutors','RemovedSharedAdmissionRegression','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_saturated_no_work_assertion(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'Assert.Empty(overflow.CleanupIdentities);','Assert.NotNull(overflow.CleanupIdentities);','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_saturated_verified_receipt_assertion(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'Assert.Equal("denied-still-verified", receipt.StandardOutput);','Assert.NotNull(receipt.StandardOutput);','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_owner_regression(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExternalCleanupAdmissionWaitsForAllRetainedOwners','RemovedRetainedOwnerRegression','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_terminal_regression(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExternalCleanupTerminalOutcomeReleasesAdmission','RemovedTerminalRegression','durable cleanup cancellation lifetime|durable cleanup retained admission')
 def test_rejects_cleanup_admission_concurrent_acquire_regression(self)->None:
  self.replace_and_reject(contract.ADMISSION_TEST_PATH,'ConcurrentAcquire_RespectsCapacityAcrossAllCallers','RemovedConcurrentAcquire_RespectsCapacityAcrossAllCallers','durable cleanup admission ownership regression')
 def test_rejects_cleanup_admission_concurrent_dispose_regression(self)->None:
  self.replace_and_reject(contract.ADMISSION_TEST_PATH,'ConcurrentDispose_ReleasesExactlyOnce','RemovedConcurrentDispose_ReleasesExactlyOnce','durable cleanup admission ownership regression')
 def test_rejects_cleanup_admission_transfer_race_regression(self)->None:
  self.replace_and_reject(contract.ADMISSION_TEST_PATH,'TransferRacingDispose_NeverDuplicatesReleaseAuthority','RemovedTransferRacingDispose_NeverDuplicatesReleaseAuthority','durable cleanup admission ownership regression')
 def test_rejects_cleanup_admission_runbook_boundary(self)->None:
  self.replace_and_reject(contract.RUNBOOK_PATH,'This is not a cluster-wide or remote-resource count limit.','All remote cleanup is bounded.','durable cleanup retained admission documentation')
 def test_rejects_cleanup_admission_readme_owner_boundary(self)->None:
  self.replace_and_reject(contract.README_PATH,'The reservation remains owned until both the cleanup task and asynchronous cancellation callbacks settle.','Release reservations when the receipt returns.','durable cleanup retained admission documentation')

 def test_rejects_exception_observation_cancellation_outcome(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'catch (OperationCanceledException)\n            {\n                RecordReconciliation(reconciliationStarted, "unavailable");','catch (OperationCanceledException)\n            {\n                RecordReconciliation(reconciliationStarted, "failure");','exceptional reconciliation observation')
 def test_rejects_exception_observation_exception_outcome(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'catch (Exception ex)\n            {\n                RecordReconciliation(reconciliationStarted, "unavailable");','catch (Exception ex)\n            {\n                RecordReconciliation(reconciliationStarted, "failure");','exceptional reconciliation observation')
 def test_rejects_exception_observation_cancellation_rethrow(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'RecordReconciliation(reconciliationStarted, "unavailable");\n                throw;','RecordReconciliation(reconciliationStarted, "unavailable");\n                throw new IOException();','exceptional reconciliation observation')
 def test_rejects_exception_observation_exception_status(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'Status = CommandDispatchReconciliationStatus.Unavailable,\n                    ErrorCode = "reconciliation-threw"','Status = CommandDispatchReconciliationStatus.Completed,\n                    ErrorCode = "reconciliation-threw"','exceptional reconciliation observation')
 def test_rejects_exception_observation_error_code(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'ErrorCode = "reconciliation-threw"','ErrorCode = "redacted-away"','exceptional reconciliation observation')
 def test_rejects_exception_observation_original_exception(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'dispatchException ??= ex;','dispatchException = null;','exceptional reconciliation observation')
 def test_rejects_exception_observation_double_record(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'reconciliationStarted = 0;','reconciliationStarted = Stopwatch.GetTimestamp();','exceptional reconciliation observation')
 def test_rejects_exception_observation_null_result(self)->None:
  self.replace_and_reject(contract.EXECUTOR_PATH,'throw new InvalidOperationException("Command dispatcher returned no reconciliation result.");','new CommandDispatchReconciliation();','exceptional reconciliation observation')
 def test_rejects_exception_observation_regression_ExecuteAsync_ExceptionalReconciliationEmitsUnavailableWithoutChangingDisposition(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExceptionalReconciliationEmitsUnavailableWithoutChangingDisposition','RemovedExecuteAsync_ExceptionalReconciliationEmitsUnavailableWithoutChangingDisposition','exceptional reconciliation observation')
 def test_rejects_exception_observation_regression_ExecuteAsync_ExceptionalReconciliationCanRecoverWithoutDuplicateMetrics(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_ExceptionalReconciliationCanRecoverWithoutDuplicateMetrics','RemovedExecuteAsync_ExceptionalReconciliationCanRecoverWithoutDuplicateMetrics','exceptional reconciliation observation')
 def test_rejects_exception_observation_regression_ExecuteAsync_CallerCanceledReconciliationPreservesTokenAndDispatchState(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_CallerCanceledReconciliationPreservesTokenAndDispatchState','RemovedExecuteAsync_CallerCanceledReconciliationPreservesTokenAndDispatchState','exceptional reconciliation observation')
 def test_rejects_exception_observation_regression_ExecuteAsync_HostileExceptionalReconciliationMetricsCannotReplaceOriginalDisposition(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_HostileExceptionalReconciliationMetricsCannotReplaceOriginalDisposition','RemovedExecuteAsync_HostileExceptionalReconciliationMetricsCannotReplaceOriginalDisposition','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_export_test(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'UnavailableObservation_SdkPreservesCounterAndHistogramWithoutDuplicateFlush','RemovedUnavailableObservation_SdkPreservesCounterAndHistogramWithoutDuplicateFlush','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_temporality(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative','            TemporalityPreference = MetricReaderTemporalityPreference.Delta','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_counter_type(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'Assert.Equal(MetricType.LongSum, attempts.Type);','Assert.Equal(MetricType.LongGauge, attempts.Type);','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_histogram_type(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'Assert.Equal(MetricType.Histogram, durations.Type);','Assert.Equal(MetricType.DoubleSum, durations.Type);','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_histogram_count(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'point.GetHistogramCount()','point.GetSumLong()','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_histogram_sum(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'point.GetHistogramSum()','0','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_sum_assertion(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'Assert.Equal(sum, Assert.Single(durations.Points).Sum);','Assert.True(true);','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_count_assertion(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'Assert.Equal(count, point.Count);','Assert.True(true);','exceptional reconciliation observation')
 def test_rejects_exception_observation_sdk_repeat_flush(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'AssertExport(observations, expectedSum);\n        AssertExport(observations, expectedSum);','AssertExport(observations, expectedSum);','exceptional reconciliation observation')
 def test_rejects_exception_observation_runbook_cancellation(self)->None:
  self.replace_and_reject(contract.RUNBOOK_PATH,'Cancellation still propagates without retry or manual-recovery mutation.','Removed boundary.','exceptional reconciliation observation')
 def test_rejects_exception_observation_readme_unavailable_ambiguity(self)->None:
  self.replace_and_reject(contract.README_PATH,'The unavailable series cannot distinguish caller cancellation or worker shutdown from backend unavailability.','Removed boundary.','exceptional reconciliation observation')
 def test_rejects_exception_observation_runbook_blocking_boundary(self)->None:
  self.replace_and_reject(contract.RUNBOOK_PATH,'Reconciliation measurement callbacks run on one bounded background publisher, not on the execution or verified-receipt path.','Removed boundary.','exceptional reconciliation observation')
 def test_rejects_exception_observation_readme_authority(self)->None:
  self.replace_and_reject(contract.README_PATH,'These observations never grant redispatch or deletion authority.','Removed boundary.','exceptional reconciliation observation')


 # Bounded publication: fail closed on capacity, worker, health, SDK and operational-boundary drift.
 def test_rejects_publication_capacity(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'MaximumCapacity = 64','MaximumCapacity = 65',"bounded reconciliation publication")
 def test_rejects_publication_unbounded(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'Channel.CreateBounded<Observation>(new BoundedChannelOptions(capacity)','Channel.CreateUnbounded<Observation>(new BoundedChannelOptions(capacity)',"bounded reconciliation publication")
 def test_rejects_publication_single_reader(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'SingleReader = true','SingleReader = false',"bounded reconciliation publication")
 def test_rejects_publication_single_writer(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'SingleWriter = false','SingleWriter = true',"bounded reconciliation publication")
 def test_rejects_publication_drop_policy(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'FullMode = BoundedChannelFullMode.Wait','FullMode = BoundedChannelFullMode.DropOldest',"bounded reconciliation publication")
 def test_rejects_publication_sync_continuations(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'AllowSynchronousContinuations = false','AllowSynchronousContinuations = true',"bounded reconciliation publication")
 def test_rejects_publication_context_flow(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'using var suppressed = ExecutionContext.SuppressFlow();','// execution context leaked',"bounded reconciliation publication")
 def test_rejects_publication_capacity_excludes_active(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'if (retained >= capacity)','if (retained > capacity)',"bounded reconciliation publication")
 def test_rejects_publication_reservation_cas(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'Interlocked.CompareExchange(ref pending, retained + 1, retained)','Interlocked.Exchange(ref pending, retained + 1)',"bounded reconciliation publication")
 def test_rejects_publication_inline_record(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'admitted = channel.Writer.TryWrite(new Observation(outcome, durationMilliseconds));','admitted = record(outcome, durationMilliseconds);',"bounded reconciliation publication")
 def test_rejects_publication_async_write_waiter(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'channel.Writer.TryWrite(new Observation(outcome, durationMilliseconds))','channel.Writer.WriteAsync(new Observation(outcome, durationMilliseconds)).AsTask().GetAwaiter().GetResult()',"bounded reconciliation publication")
 def test_rejects_publication_failed_admission_release(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'Increment(ref rejected);\n                Interlocked.Decrement(ref pending);','Increment(ref rejected);',"bounded reconciliation publication")
 def test_rejects_publication_active_release(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'else Increment(ref failed);\n                Interlocked.Decrement(ref pending);','else Increment(ref failed);',"bounded reconciliation publication")
 def test_rejects_publication_swallowed_failure(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'else Increment(ref failed);','else Increment(ref published);',"bounded reconciliation publication")
 def test_rejects_publication_throw_terminates_consumer(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'catch { /* A hostile observer cannot terminate the sole publication consumer. */ }','catch { throw; }',"bounded reconciliation publication")
 def test_rejects_publication_health_wraparound(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'if (current == long.MaxValue) return;','// overflow allowed',"bounded reconciliation publication")
 def test_rejects_publication_invalid_duration(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'!double.IsFinite(durationMilliseconds)','double.IsNaN(durationMilliseconds)',"bounded reconciliation publication")
 def test_rejects_publication_public_close(self)->None:
  self.replace_and_reject(contract.PUBLICATION_PATH,'internal void Complete()','public void Complete()',"bounded reconciliation publication")
 def test_rejects_publication_binding_bypass(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'return ReconciliationPublisher.TryPublish(stableOutcome, durationMilliseconds);','return RecordCommandReconciliationOnPublisher(stableOutcome, durationMilliseconds);',"bounded reconciliation publication")
 def test_rejects_publication_health_dynamic_outcome(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'new(ReconciliationPublisher.Published, new KeyValuePair<string, object?>("outcome", "published"))','new(ReconciliationPublisher.Published, new KeyValuePair<string, object?>("outcome", Environment.UserName))',"bounded reconciliation publication")
 def test_rejects_publication_health_pending_callback(self)->None:
  self.replace_and_reject(contract.DIAGNOSTICS_PATH,'() => ReconciliationPublisher.Pending','() => { CommandReconciliationAttempts.Add(1); return ReconciliationPublisher.Pending; }',"bounded reconciliation publication")
 def reject_publication_policy(self,change)->None:
  with tempfile.TemporaryDirectory() as directory:
   root=Path(directory);self.fixture(root);path=root/contract.PUBLICATION_POLICY_PATH
   value=json.loads(path.read_text(encoding="utf-8-sig"));change(value)
   path.write_bytes((json.dumps(value,indent=2)+"\n").encode("utf-8"))
   with self.assertRaisesRegex(ValueError,"bounded reconciliation publication"):contract.validate(root)
 def test_rejects_publication_policy_capacity(self)->None:
  self.reject_publication_policy(lambda p:p["publication"].update(maximumRetainedSamples=65))
 def test_rejects_publication_policy_active_bound(self)->None:
  self.reject_publication_policy(lambda p:p["publication"].update(includesActiveCallback=False))
 def test_rejects_publication_policy_workers(self)->None:
  self.reject_publication_policy(lambda p:p["publication"].update(consumersPerProcess=2))
 def test_rejects_publication_policy_bool_type(self)->None:
  self.reject_publication_policy(lambda p:p["publication"].update(executionContextFlow=0))
 def test_rejects_publication_policy_retry(self)->None:
  self.reject_publication_policy(lambda p:p["publication"].update(fullDisposition="retry"))
 def test_rejects_publication_policy_temporality(self)->None:
  self.reject_publication_policy(lambda p:p["pipeline"].update(metricTemporality="Delta"))
 def test_rejects_publication_policy_silence(self)->None:
  self.reject_publication_policy(lambda p:p["pipeline"].update(silenceDisposition="healthy"))
 def test_rejects_publication_policy_pending_labels(self)->None:
  self.reject_publication_policy(lambda p:p["instruments"][1]["allowedAttributes"].append("identity"))
 def test_rejects_publication_policy_outcomes(self)->None:
  self.reject_publication_policy(lambda p:p["instruments"][0]["outcomes"].append("tenant"))
 def test_rejects_publication_policy_failure_alert(self)->None:
  self.reject_publication_policy(lambda p:p["alerts"][0].update(severity="info"))
 def test_rejects_publication_policy_rejected_alert(self)->None:
  self.reject_publication_policy(lambda p:p["alerts"].pop(1))
 def test_rejects_publication_policy_pending_alert(self)->None:
  self.reject_publication_policy(lambda p:p["alerts"][2].update(evaluationWindowSeconds=3600))
 def test_rejects_publication_policy_acceptance(self)->None:
  self.reject_publication_policy(lambda p:p.update(productionAccepted=True))
 def test_rejects_publication_policy_duplicate_key(self)->None:
  self.replace_and_reject(contract.PUBLICATION_POLICY_PATH,'"maximumRetainedSamples": 64,','"maximumRetainedSamples": 65, "maximumRetainedSamples": 64,',"bounded reconciliation publication duplicate JSON key")
 def test_rejects_publication_executor_regression(self)->None:
  self.replace_and_reject(contract.TEST_PATH,'ExecuteAsync_BlockingReconciliationMetricCannotHoldVerifiedReceipt',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_retained_regression(self)->None:
  self.replace_and_reject(contract.PUBLICATION_TEST_PATH,'Assert.Equal(63, accepted);',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_rejected_regression(self)->None:
  self.replace_and_reject(contract.PUBLICATION_TEST_PATH,'Assert.Equal(937, publisher.Rejected);',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_context_regression(self)->None:
  self.replace_and_reject(contract.PUBLICATION_TEST_PATH,'Assert.Null(observed);',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_sdk_pending_regression(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'Assert.Equal(MetricType.LongGauge, gauge.Type);',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_sdk_failure_regression(self)->None:
  self.replace_and_reject(contract.RECONCILIATION_EXPORT_TEST_PATH,'Assert.Equal(baseline["failure"] + 1, failed["failure"]);',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_accepted_boundary(self)->None:
  self.replace_and_reject(contract.RUNBOOK_PATH,'A true TryRecordCommandReconciliation return means accepted, not recorded or remotely delivered.',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_partial_boundary(self)->None:
  self.replace_and_reject(contract.README_PATH,'Failure can be a partial Counter/Histogram publication; no retry avoids duplicate observations.',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_pending_boundary(self)->None:
  self.replace_and_reject(contract.RUNBOOK_PATH,'Persistent pending is a backlog signal, not proof of deadlock; sustained traffic can keep it nonzero.',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_flush_boundary(self)->None:
  self.replace_and_reject(contract.README_PATH,'SDK ForceFlush does not drain this application publication queue.',"RemovedBoundary","bounded reconciliation publication")
 def test_rejects_publication_startup_boundary(self)->None:
  self.replace_and_reject(contract.RUNBOOK_PATH,'This does not isolate instrument initialization, InstrumentPublished, collectors or exporters.',"RemovedBoundary","bounded reconciliation publication")

if __name__=="__main__":unittest.main()
