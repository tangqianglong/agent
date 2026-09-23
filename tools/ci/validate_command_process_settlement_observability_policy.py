#!/usr/bin/env python3
"""Fail-closed contract for local command process settlement telemetry."""
from __future__ import annotations
import argparse,json,sys
from pathlib import Path
from typing import Any
POLICY_PATH="deploy/observability/command-process-settlement-alert-policy.json"
DIAGNOSTICS_PATH="src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
RUNNER_PATH="src/CodingAgent.Infrastructure/Execution/ProcessRunner.cs"
TEST_PATH="tests/CodingAgent.UnitTests/ProcessRunnerTests.cs"
METRIC_TEST_PATH="tests/CodingAgent.UnitTests/CommandProcessSettlementMetricTests.cs"
METRIC_EXPORT_TEST_PATH="tests/CodingAgent.IntegrationTests/CommandProcessSettlementMetricExportTests.cs"
ADMISSION_PATH="src/CodingAgent.Infrastructure/Execution/ProcessCleanupAdmissionGate.cs"
ADMISSION_TEST_PATH="tests/CodingAgent.UnitTests/ProcessCleanupAdmissionGateTests.cs"
BACKEND_TEST_PATH="tests/CodingAgent.UnitTests/ExecutionBackendTests.cs"
COLLECTION_PATH="tests/CodingAgent.UnitTests/ProcessRunnerTelemetryCollection.cs"
README_PATH="deploy/observability/README.md"
ROOT_README_PATH="README.md"
RUNBOOK_PATH="docs/operations-runbook.md"
DEPLOYMENT_PATH="docs/production-deployment.md"
REFERENCE_REVIEW_PATH="docs/production-agent-reference-review.md"
WORKFLOWS=(".github/workflows/production-ci.yml",".github/workflows/release-image.yml")
COMMAND="python3 tools/ci/validate_command_process_settlement_observability_policy.py ."
OUTCOMES=("terminated","termination-unconfirmed","output-read-limit-exceeded","output-drain-timeout","output-drain-failed","cleanup-completed","cleanup-failed","cleanup-timeout")
RUNBOOK="docs/operations-runbook.md#66-command-process-settlement"

def fail(message:str)->None:raise ValueError(message)
def read(root:Path,relative:str)->str:return (root/relative).read_text(encoding="utf-8")
def equal(actual:Any,expected:Any,label:str)->None:
 if actual!=expected:fail(f"{label} mismatch: expected {expected!r}, got {actual!r}")
def exact_keys(value:dict[str,Any],expected:set[str],label:str)->None:
 if set(value)!=expected:fail(f"{label} keys mismatch")
def require(source:str,fragment:str,label:str)->None:
 if fragment not in source:fail(f"{label} missing {fragment!r}")

def normalize_process(source:str)->str:
 return " ".join("\n".join(line.split("//",1)[0] for line in source.splitlines()).split())

def validate(root:Path)->None:
 policy=json.loads(read(root,POLICY_PATH))
 exact_keys(policy,{"schema","policyId","reviewedAsOf","scope","pipeline","dimensions","instrument","alerts","interpretationConstraints"},"policy")
 equal(policy["schema"],"coding-agent-command-process-settlement-observability-policy/v1","schema")
 equal(policy["policyId"],"command-process-settlement","policyId")
 equal(policy["reviewedAsOf"],"2026-09-01","reviewedAsOf")
 scope=policy["scope"];exact_keys(scope,{"meterName","meterVersion","processRoles"},"scope")
 equal(scope,{"meterName":"CodingAgent","meterVersion":"1.0.0","processRoles":["Worker"]},"scope")
 pipeline=policy["pipeline"];exact_keys(pipeline,{"transport","metricExportIntervalSeconds","metricTemporality","backendMetricNameMappingRequired","maximumTelemetrySilenceSeconds","silenceDisposition"},"pipeline")
 equal(pipeline,{"transport":"otlp-grpc-mtls","metricExportIntervalSeconds":60,"metricTemporality":"Cumulative","backendMetricNameMappingRequired":True,"maximumTelemetrySilenceSeconds":180,"silenceDisposition":"not-healthy"},"pipeline")
 exact_keys(policy["dimensions"],{"outcome"},"dimensions")
 equal(tuple(policy["dimensions"]["outcome"]),OUTCOMES,"process settlement outcomes")
 instrument=policy["instrument"];exact_keys(instrument,{"name","kind","unit","allowedAttributes","semantics"},"instrument")
 equal(instrument["name"],"coding_agent.command_process_settlement.attempts","instrument name")
 equal(instrument["kind"],"counter","instrument kind");equal(instrument["unit"],"{attempt}","instrument unit")
 equal(instrument["allowedAttributes"],["outcome"],"instrument attributes")
 require(instrument["semantics"],"termination, output-drain, and cleanup settlement","instrument semantics")
 expected_alerts=(
  ("command-process-termination-unconfirmed","critical","termination-unconfirmed",120),
  ("command-process-output-read-limit-exceeded","warning","output-read-limit-exceeded",300),
  ("command-process-output-drain-timeout","critical","output-drain-timeout",120),
  ("command-process-output-drain-failed","critical","output-drain-failed",120),
  ("command-process-cleanup-failed","critical","cleanup-failed",120),
  ("command-process-cleanup-timeout","critical","cleanup-timeout",120),
 )
 alerts=policy["alerts"]
 if not isinstance(alerts,list) or len(alerts)!=len(expected_alerts):fail("alerts must contain exactly six reviewed entries")
 for alert,expected in zip(alerts,expected_alerts,strict=True):
  exact_keys(alert,{"id","severity","match","condition","evaluationWindowSeconds","onMissingTelemetry","runbook"},f"alert {expected[0]}")
  equal((alert["id"],alert["severity"],alert["match"].get("outcome"),alert["evaluationWindowSeconds"]),expected,f"alert {expected[0]}")
  equal(alert["match"],{"outcome":expected[2]},f"alert {expected[0]} match")
  equal(alert["condition"],"increase-greater-than-zero",f"alert {expected[0]} condition")
  equal(alert["onMissingTelemetry"],"not-healthy",f"alert {expected[0]} missing telemetry")
  equal(alert["runbook"],RUNBOOK,f"alert {expected[0]} runbook")
 constraints=policy["interpretationConstraints"]
 if not isinstance(constraints,list) or len(constraints)!=5:fail("interpretation constraints must contain exactly five entries")
 joined="\n".join(constraints)
 for fragment in ("never process termination","must not skip cleanup","exact OTLP instrument mapping","free-form attributes are forbidden","does not prove remote container"):
  require(joined,fragment,"interpretation constraints")
 diagnostics=read(root,DIAGNOSTICS_PATH)
 for fragment in (
  'public const string CommandProcessSettlementMetricName',
  'private static readonly ObservableCounter<long> CommandProcessSettlements',
  'public static bool TryRecordCommandProcessSettlement(string outcome)',
  'Process exit, output settlement, cleanup, and the returned result remain authoritative.',
 ):
  require(diagnostics,fragment,"failure-isolated process settlement diagnostics")
 recorder_start='public static bool TryRecordCommandProcessSettlement(string outcome)'
 recorder_end='private static IEnumerable<Measurement<long>> ObserveOperatorRevocationLookups()'
 observer_start='private static Measurement<long>[] ObserveCommandProcessSettlements()'
 observer_end='public static bool TryRecordCommandApprovalExpiryReaperOutcome'
 if any(diagnostics.count(marker)!=1 for marker in (recorder_start,recorder_end,observer_start,observer_end)):
  fail("runtime process settlement method boundaries drifted")
 recorder=diagnostics.split(recorder_start,1)[1].split(recorder_end,1)[0]
 observer=diagnostics.split(observer_start,1)[1].split(observer_end,1)[0]
 expected_process_instrument='private static long _commandProcessTerminated; private static long _commandProcessTerminationUnconfirmed; private static long _commandProcessOutputReadLimitExceeded; private static long _commandProcessOutputDrainTimeout; private static long _commandProcessOutputDrainFailed; private static long _commandProcessCleanupCompleted; private static long _commandProcessCleanupFailed; private static long _commandProcessCleanupTimeout; private static readonly ObservableCounter<long> CommandProcessSettlements = Meter.CreateObservableCounter<long>( CommandProcessSettlementMetricName, ObserveCommandProcessSettlements, "{attempt}", "Bounded local command process termination, output-drain, and cleanup settlement outcomes.");'
 require(normalize_process(diagnostics),expected_process_instrument,"fixed process settlement instrument")
 expected_process_wrapper='=> outcome switch { "terminated" => TryAdjustNonNegative(ref _commandProcessTerminated, 1), "termination-unconfirmed" => TryAdjustNonNegative(ref _commandProcessTerminationUnconfirmed, 1), "output-read-limit-exceeded" => TryAdjustNonNegative(ref _commandProcessOutputReadLimitExceeded, 1), "output-drain-timeout" => TryAdjustNonNegative(ref _commandProcessOutputDrainTimeout, 1), "output-drain-failed" => TryAdjustNonNegative(ref _commandProcessOutputDrainFailed, 1), "cleanup-completed" => TryAdjustNonNegative(ref _commandProcessCleanupCompleted, 1), "cleanup-failed" => TryAdjustNonNegative(ref _commandProcessCleanupFailed, 1), "cleanup-timeout" => TryAdjustNonNegative(ref _commandProcessCleanupTimeout, 1), _ => false }; private static Measurement<long>[] ObserveCommandProcessSettlements() => [ new(Volatile.Read(ref _commandProcessTerminated), new KeyValuePair<string, object?>("outcome", "terminated")), new(Volatile.Read(ref _commandProcessTerminationUnconfirmed), new KeyValuePair<string, object?>("outcome", "termination-unconfirmed")), new(Volatile.Read(ref _commandProcessOutputReadLimitExceeded), new KeyValuePair<string, object?>("outcome", "output-read-limit-exceeded")), new(Volatile.Read(ref _commandProcessOutputDrainTimeout), new KeyValuePair<string, object?>("outcome", "output-drain-timeout")), new(Volatile.Read(ref _commandProcessOutputDrainFailed), new KeyValuePair<string, object?>("outcome", "output-drain-failed")), new(Volatile.Read(ref _commandProcessCleanupCompleted), new KeyValuePair<string, object?>("outcome", "cleanup-completed")), new(Volatile.Read(ref _commandProcessCleanupFailed), new KeyValuePair<string, object?>("outcome", "cleanup-failed")), new(Volatile.Read(ref _commandProcessCleanupTimeout), new KeyValuePair<string, object?>("outcome", "cleanup-timeout")) ];'
 equal(normalize_process(recorder + "private static Measurement<long>[] ObserveCommandProcessSettlements()" + observer),expected_process_wrapper,"runtime process settlement allowlist and collection-only totals")
 require(normalize_process(diagnostics),'private static bool TryAdjustNonNegative(ref long current, long delta) { if (delta is not (1 or -1)) return false; return TryAdjustNonNegativeBy(ref current, delta); } private static bool TryAdjustNonNegativeBy(ref long current, long delta) { while (true) { var observed = Volatile.Read(ref current); if (delta < 0 && (delta == long.MinValue || observed < -delta)) return false; if (delta > 0 && observed > long.MaxValue - delta) return false; var updated = observed + delta; if (Interlocked.CompareExchange(ref current, updated, observed) == observed) return true; } }',"process settlement overflow-safe atomic helper")
 runner=read(root,RUNNER_PATH)
 if runner.count("AgentDiagnostics.TryRecordCommandProcessSettlement(")!=10:fail("process runner wrapper call count mismatch")
 for forbidden in ("AgentDiagnostics.CommandProcessSettlements.Add","private static void RecordProcessSettlement"):
  if forbidden in runner:fail("process runner must not bypass failure-isolated telemetry wrapper")
 # The two old deadline catches collapse to one identity-based deadline branch (11 -> 10 calls).
 cleanup_wrapper_start="    private Task<CleanupOutcome> CleanupAsync("
 cleanup_core_start="    private async Task<CleanupOutcome> CleanupCoreAsync("
 cleanup_end="    private static bool HasExited"
 if any(runner.count(marker)!=1 for marker in (cleanup_wrapper_start,cleanup_core_start,cleanup_end)):
  fail("backend cleanup method boundaries drifted")
 cleanup_wrapper=runner.split(cleanup_wrapper_start,1)[1].split(cleanup_core_start,1)[0]
 expected_cleanup_wrapper='Func<CancellationToken, Task>? cleanup, ProcessCleanupAdmissionGate.Lease? reservation) { if (ExecutionContext.IsFlowSuppressed()) return CleanupCoreAsync(cleanup, reservation); using (ExecutionContext.SuppressFlow()) return CleanupCoreAsync(cleanup, reservation); }'
 equal(normalize_process(cleanup_wrapper),expected_cleanup_wrapper,"backend cleanup execution-context isolation")
 cleanup=runner.split(cleanup_core_start,1)[1].split(cleanup_end,1)[0]
 for fragment in (
  "if (cleanup is null) return CleanupOutcome.NotRequired;",
  "var timeout = new CancellationTokenSource();",
  "cleanupTask = Task.Run(() => cleanup(timeout.Token), CancellationToken.None);",
  "using var deadline = new CancellationTokenSource();",
  "var cancellationTask = Task.CompletedTask;",
  "var deadlineTask = Task.Delay(_cleanupTimeout, deadline.Token);",
  "var completed = await Task.WhenAny(cleanupTask, deadlineTask);",
  "if (completed != cleanupTask)",
  "cancellationTask = timeout.CancelAsync();",
  "await cleanupTask;",
  "deadline.Cancel();",
  "_ = ObserveCleanupSettlementAndDisposeAsync(timeout, cleanupTask, cancellationTask, cleanupLease);",
  "await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false);",
 ):
  require(cleanup,fragment,"backend cleanup cancellation lifetime")
 for forbidden in ("using var timeout", "new CancellationTokenSource(_cleanupTimeout)", "timeout.Cancel();", "timeout.CancelAfter(", "await cancellationTask", "cancellationTask.Wait(", "cleanupTask.WaitAsync(", "catch (TimeoutException)", "catch (OperationCanceledException)"):
  if forbidden in cleanup:fail("backend cleanup cancellation lifetime forbids synchronous callbacks, early disposal or exception-based deadline")
 compact=" ".join("\n".join(line.split("//",1)[0] for line in cleanup.splitlines()).split())
 for fragment in (
  'catch (Exception) { timeout.Dispose(); cleanupLease.Dispose(); AgentDiagnostics.TryRecordCommandProcessSettlement("cleanup-failed"); return CleanupOutcome.Failed; }',
  'if (completed != cleanupTask) { cancellationTask = timeout.CancelAsync(); AgentDiagnostics.TryRecordCommandProcessSettlement("cleanup-timeout"); return CleanupOutcome.TimedOut; }',
  'await cleanupTask; AgentDiagnostics.TryRecordCommandProcessSettlement("cleanup-completed"); return CleanupOutcome.Completed;',
  'catch (Exception) { AgentDiagnostics.TryRecordCommandProcessSettlement("cleanup-failed"); return CleanupOutcome.Failed; }',
 ):
  require(compact,fragment,"backend cleanup outcome authority")
 require(cleanup,"private static async Task ObserveCleanupSettlementAndDisposeAsync(","backend cleanup settlement observer")
 helper=cleanup.split("private static async Task ObserveCleanupSettlementAndDisposeAsync(",1)[1]
 require(" ".join(helper.split()),"finally { timeout.Dispose(); cleanupLease.Dispose(); }","backend cleanup settled disposal")
 require(compact,"finally { deadline.Cancel(); _ = ObserveCleanupSettlementAndDisposeAsync(timeout, cleanupTask, cancellationTask, cleanupLease); }","backend cleanup deferred ownership")
 require(compact,"try { await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false); } catch (Exception) { } finally { timeout.Dispose(); cleanupLease.Dispose(); }","backend cleanup observes both owners")
 if cleanup.count("timeout.Dispose();")!=2:fail("backend cleanup disposal authority mismatch")
 settlement=runner.split("async Task<CommandResult> SettleAbnormalCompletionAsync",1)[1].split("private async Task<bool> TerminateAndConfirmExitAsync",1)[0]
 require(settlement,"if (!await TerminateAndConfirmExitAsync(runningProcess))","backend cleanup termination confirmation")
 require(settlement,"throw new CommandProcessOutcomeIndeterminateException(","backend cleanup indeterminate receipt")
 if settlement.index("if (!await TerminateAndConfirmExitAsync(runningProcess))") > settlement.index("await CleanupAsync(cleanupAction, cleanupReservation)"):
  fail("backend cleanup must follow confirmed process termination")
 tests=read(root,TEST_PATH)
 for fragment in (
  "CommandProcessSettlementMetric_RejectsUnknownOutcomeWithoutPublishing",
  "RunAsync_HostileSettlementMetricListenerDoesNotReplaceTimeoutOrSkipCleanup",
  "simulated hostile command process settlement metric listener",
  "Assert.Equal(CommandExecutionStatus.TimedOut, result.Status)",
  "Assert.Equal(1, Volatile.Read(ref cleanupCalls))",
  "Volatile.Read(ref observerCalls) >= 2",
  "[Collection(ProcessRunnerTelemetryCollection.Name)]",
 ):
  require(tests,fragment,"process settlement hostile-listener regression")
 for fragment in (
  "RunAsync_BlockingSettlementListenerCannotHoldCleanupAdmission",
  "var collection = Task.Run(listener.RecordObservableInstruments);",
  "Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(3))));",
  "Assert.Equal(1, gate.AvailableSlots);",
  "Assert.False(release.Task.IsCompleted);",
  "Assert.Equal(0, Volatile.Read(ref observerCalls));",
  "Assert.Throws<AggregateException>(listener.RecordObservableInstruments);",
 ):
  require(tests,fragment,"process settlement collection isolation regression")
 metric_tests=read(root,METRIC_TEST_PATH)
 for fragment in (
  "[Collection(ProcessRunnerTelemetryCollection.Name)]",
  "UnknownOutcome_DoesNotCreateOrMutateSeries",
  "ConcurrentUpdates_AreExactAndRepeatedCollectionIsReadOnly",
  "Parallel.For(0, 8_000, index =>",
  "iteration < 3",
  "Assert.All(Outcomes, outcome => Assert.Equal(before[outcome] + 1_000, after[outcome]));",
  "Updates_DoNotExecuteThrowingMeasurementCallbacks",
  "Assert.Equal(0, Volatile.Read(ref calls));",
  "Assert.Throws<AggregateException>(listener.RecordObservableInstruments);",
  "Overflow_IsRejectedWithoutResetOrWrapping",
  "field.SetValue(null, long.MaxValue);",
  "Assert.Equal(long.MaxValue, Snapshot()[outcome]);",
  "finally { field.SetValue(null, original); }",
  "Assert.IsType<ObservableCounter<long>>(instrument);",
  'Assert.Equal("{attempt}", instrument.Unit);',
  "Assert.Equal(8, result.Count);",
 ):
  require(metric_tests,fragment,"process settlement atomic totals regression")
 export_tests=read(root,METRIC_EXPORT_TEST_PATH)
 for fragment in (
  "ObservableCounter_SdkExportsEightCumulativeSeriesWithoutResetAcrossReaders",
  "[InlineData(1)]", "[InlineData(2)]", "new PeriodicExportingMetricReader(",
  "Sdk.CreateMeterProviderBuilder()", "BaseExporter<Metric>",
  "Assert.True(provider.ForceFlush(5_000));",
  "Assert.Equal(MetricType.LongSum, snapshot.Type);",
  "Assert.Equal(AggregationTemporality.Cumulative, snapshot.Temporality);",
  "Assert.Equal(8, snapshot.Points.Count);",
  'Assert.Equal("{attempt}", snapshot.Unit);',
  'Assert.Equal("CodingAgent", snapshot.MeterName);',
  'Assert.Equal("1.0.0", snapshot.MeterVersion);',
  'Assert.Equal("outcome", tag.Key);',
  "var tag = Assert.Single(point.Tags);",
  "Assert.Equal(expected[outcome], point.Value);",
 ):
  require(export_tests,fragment,"process settlement real SDK cumulative export regression")
 for fragment in (
  "RunAsync_CleanupDeadlineRetainsTokenUntilLateTaskSettles",
  "RunAsync_CleanupDeadlineDoesNotJoinBlockingCancellationCallback",
  "RunAsync_CleanupDeadlineContainsThrowingCancellationCallbacks",
  "RunAsync_CleanupLocalExceptionIsNotDeadlineExpiry",
  "AssertCleanupTokenEventuallyDisposedAsync",
  "Assert.False(callbackExited.Task.IsCompleted)",
  "Assert.Null(await tokenProbe.Task.WaitAsync(TimeSpan.FromSeconds(5)))",
  "Assert.True(token.WaitHandle.WaitOne(0))",
 ):
  require(tests,fragment,"backend cleanup cancellation regression")
 # Cleanup admission is shared, immediate, and retains a unique owner until both tasks settle.
 admission=read(root,ADMISSION_PATH)
 expected_admission='namespace CodingAgent.Infrastructure.Execution;\n\n\n\n\n\ninternal sealed class ProcessCleanupAdmissionGate\n{\n    internal const int MaximumReservations = 64;\n    internal static ProcessCleanupAdmissionGate Shared { get; } = new(MaximumReservations);\n    private readonly SemaphoreSlim _slots;\n\n    internal ProcessCleanupAdmissionGate(int capacity)\n    {\n        if (capacity is < 1 or > MaximumReservations)\n            throw new ArgumentOutOfRangeException(nameof(capacity));\n        _slots = new SemaphoreSlim(capacity, capacity);\n    }\n\n    internal int AvailableSlots => _slots.CurrentCount;\n\n    internal Lease? TryAcquire() => _slots.Wait(0) ? new Lease(_slots) : null;\n\n    internal sealed class Lease(SemaphoreSlim slots) : IDisposable\n    {\n        private SemaphoreSlim? _slots = slots;\n\n        \n        internal Lease TransferToSettlement()\n        {\n            var slots = Interlocked.Exchange(ref _slots, null)\n                ?? throw new InvalidOperationException("Cleanup admission ownership is no longer available.");\n            return new Lease(slots);\n        }\n\n        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();\n    }\n}'
 equal(" ".join("\n".join(line.split("//",1)[0] for line in admission.splitlines()).split())," ".join(expected_admission.split()),"cleanup admission primitive")
 require(runner,"_cleanupAdmission = cleanupAdmission ?? ProcessCleanupAdmissionGate.Shared;","cleanup admission shared default")
 dispatch='using var cleanupReservation = cleanup is null ? null : _cleanupAdmission.TryAcquire();\n        try\n        {\n            cancellationToken.ThrowIfCancellationRequested();\n            if (cleanup is not null && cleanupReservation is null)\n                return Result(CommandExecutionStatus.Rejected, "命令未启动：process-cleanup-capacity-exhausted。");\n            if (!process.Start())'
 require(" ".join(runner.split())," ".join(dispatch.split()),"cleanup admission before dispatch")
 if runner.count("process.Start()")!=1 or runner.count("_cleanupAdmission.TryAcquire()")!=1:fail("cleanup admission dispatch authority")
 for fragment in ("await CleanupAsync(cleanup, cleanupReservation)","await CleanupAsync(cleanupAction, cleanupReservation)","var cleanupLease = reservation!.TransferToSettlement();","ProcessCleanupAdmissionGate.Lease cleanupLease"):
  require(runner,fragment,"cleanup admission ownership transfer")
 if runner.count("cleanupLease.Dispose();")!=2 or runner.count("TransferToSettlement()")!=1 or "cleanupReservation.Dispose()" in runner:fail("cleanup admission release authority")
 for fragment in (
  "RunAsync_SharedCleanupAdmissionBoundsRetainedTasksAcrossRunners",
  "RunAsync_SaturatedCleanupAdmissionDoesNotDispatchAndPreservesCancellation",
  "RunAsync_SaturatedCleanupAdmissionAllowsMaintenanceWithoutCleanup",
  "RunAsync_UnusedCleanupReservationIsReleased",
  "RunAsync_ActiveCleanupCapableCommandReservesBeforeCompletion",
  "RunAsync_CleanupReservationSurvivesLogicalTimeoutUntilLateTaskSettles",
  "RunAsync_CleanupReservationWaitsForCancellationCallbackAfterCleanupReturns",
  "RunAsync_CleanupCanRunNestedMaintenanceWhileReservationIsHeld",
  "AssertAdmissionRecoveredAsync",
 ):
  require(tests,fragment,"cleanup admission runtime regression")
 admission_tests=read(root,ADMISSION_TEST_PATH)
 for fragment in (
  "Constructor_RejectsCapacityOutsideHardLimit",
  "TryAcquire_IsBoundedWithoutWaitersAndRecovers",
  "TransferToSettlement_PreventsDispatchDisposalFromReleasingCapacity",
  "ConcurrentAcquire_RespectsCapacityAcrossAllCallers",
  "ConcurrentDispose_ReleasesExactlyOnce",
  "TransferRacingDispose_NeverDuplicatesReleaseAuthority",
 ):
  require(admission_tests,fragment,"cleanup admission concurrency regression")
 for relative in (RUNBOOK_PATH,README_PATH):
  for fragment in ("process-cleanup-capacity-exhausted", "process-wide limit of 64", "maintenance commands without cleanup bypass", "both cleanup and cancellation tasks settle", "not a cap on all processes"):
   require(read(root,relative),fragment,"cleanup admission runbook")
 # The backend exception diagnostic is an allowlist, not a general-purpose secret scrubber.
 require(runner,"private static string BackendFailureDiagnostic(","backend diagnostic formatter")
 diagnostic=runner.split("private static string BackendFailureDiagnostic(",1)[1].split("private static string OutputSettlementError(",1)[0]
 expected_diagnostic='''Exception exception) => exception switch
 {
  Win32Exception native => $"命令执行后端不可用：process-os-error (native={native.NativeErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}).",
  IOException => "命令执行后端不可用：process-io-error。",
  _ => "命令执行后端不可用：process-state-error。"
 };'''
 equal(" ".join(diagnostic.split())," ".join(expected_diagnostic.split()),"backend diagnostic bounded allowlist")
 expected_catch='''catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
 {
  return await SettleAbnormalCompletionAsync(
   process, processStarted, outputTask, errorTask, cleanup,
   CommandExecutionStatus.Failed, BackendFailureDiagnostic(exception));
 }'''
 require(" ".join(runner.split())," ".join(expected_catch.split()),"backend diagnostic catch authority")
 for fragment in ("RunAsync_BackendStartFailureDoesNotDisclosePhysicalInputs", "BackendFailureDiagnostic_NativeCodeIsInvariantAndBounded", "BackendFailureDiagnostic_DoesNotReadExceptionPayload", "Assert.InRange(result.StandardError.Length, 1, 96)", "Assert.Empty(outcomes)"):
  require(tests,fragment,"backend diagnostic regression")
 backend_tests=read(root,BACKEND_TEST_PATH)
 for fragment in ("HostBackend_RealStartFailureDoesNotPersistDispatchOnlyPath", "new HostCommandExecutionBackend(new AgentOptions(), executionOptions)", "Assert.DoesNotContain(marker, JsonSerializer.Serialize(result), StringComparison.Ordinal)"):
  require(backend_tests,fragment,"host dispatch-only diagnostic regression")
 for relative in (RUNBOOK_PATH,README_PATH):
  require(read(root,relative),"process-os-error", "backend diagnostic runbook")
 collection=read(root,COLLECTION_PATH);require(collection,"DisableParallelization = true","process settlement telemetry collection")
 for relative in (README_PATH,ROOT_README_PATH,RUNBOOK_PATH,DEPLOYMENT_PATH,REFERENCE_REVIEW_PATH):
  source=read(root,relative);require(source,"command-process-settlement-alert-policy.json",relative);require(source,"live production acceptance pending",relative)
 for relative in (README_PATH,RUNBOOK_PATH):
  for fragment in ("collection-only observable counter", "eight fixed process-lifetime totals", "including zero-valued series", "never reset or increase totals", "measurement callbacks cannot delay", "not a durable ledger", "instrument publication/initialization"):
   require(read(root,relative),fragment,"process settlement collection isolation runbook")
 require(read(root,RUNBOOK_PATH),"## 66. Command process settlement",RUNBOOK_PATH)
 for workflow in WORKFLOWS:require(read(root,workflow),COMMAND,workflow)

def main()->int:
 parser=argparse.ArgumentParser(description=__doc__);parser.add_argument("repository_root",nargs="?",default=".");args=parser.parse_args()
 try:validate(Path(args.repository_root).resolve())
 except (OSError,ValueError,json.JSONDecodeError) as error:
  print(f"Command process settlement observability policy contract failed: {error}",file=sys.stderr);return 1
 print("Command process settlement observability policy contract passed.");return 0
if __name__=="__main__":raise SystemExit(main())
