#!/usr/bin/env python3
"""Fail-closed contract for durable-command reconciliation and cleanup telemetry."""
from __future__ import annotations
import argparse,json,re,sys
from pathlib import Path
from typing import Any
POLICY_PATH="deploy/observability/durable-command-lifecycle-alert-policy.json"
DIAGNOSTICS_PATH="src/CodingAgent.Application/Observability/AgentDiagnostics.cs"
EXECUTOR_PATH="src/CodingAgent.Infrastructure/Execution/DurableCommandExecutor.cs"
TEST_PATH="tests/CodingAgent.UnitTests/DurableCommandExecutorTests.cs"
COLLECTION_PATH="tests/CodingAgent.UnitTests/DurableCommandTelemetryCollection.cs"
METRIC_TEST_PATH="tests/CodingAgent.UnitTests/CommandExternalCleanupMetricTests.cs"
METRIC_EXPORT_TEST_PATH="tests/CodingAgent.IntegrationTests/CommandExternalCleanupMetricExportTests.cs"
ADMISSION_PATH="src/CodingAgent.Infrastructure/Execution/DurableCleanupAdmissionGate.cs"
ADMISSION_TEST_PATH="tests/CodingAgent.UnitTests/DurableCleanupAdmissionGateTests.cs"
README_PATH="deploy/observability/README.md"
RUNBOOK_PATH="docs/operations-runbook.md"
DEPLOYMENT_PATH="docs/production-deployment.md"
WORKFLOWS=(".github/workflows/production-ci.yml",".github/workflows/release-image.yml")
COMMAND="python3 tools/ci/validate_durable_command_lifecycle_observability_policy.py ."
RECONCILIATION_OUTCOMES=["completed","running","not_found","unsupported","identity_conflict","unavailable","invalid"]
CLEANUP_OUTCOMES=["completed","failure","timeout"]
RUNBOOK="docs/operations-runbook.md#65-durable-command-reconciliation-and-external-cleanup"

def fail(message:str)->None: raise ValueError(message)
def read(root:Path,relative:str)->str:
 p=root/relative
 if not p.is_file(): fail(f"required durable-command observability file is missing: {relative}")
 return p.read_text(encoding="utf-8")
def require(source:str,fragment:str,context:str)->None:
 if fragment not in source: fail(f"{context} is missing required fragment: {fragment}")
def exact_keys(value:dict[str,Any],expected:set[str],context:str)->None:
 if not isinstance(value,dict) or set(value)!=expected: fail(f"{context} keys must be exactly {sorted(expected)}")
def equal(observed:Any,expected:Any,context:str)->None:
 if observed!=expected: fail(f"{context} must be {expected!r}; observed {observed!r}")

# Reviewed lifetime contract: only the logical deadline may request cancellation;
# cleanup and callback settlement jointly own token-source disposal.
REVIEWED_CLEANUP_LIFETIME = r"""
    private Task TryCleanupAsync(
        IDurableCommandDispatcher dispatcher,
        string? externalIdentity)
    {
        // Cleanup may outlive the verified receipt; do not flow request scopes or execution leases.
        // Restore flow synchronously; AsyncFlowControl must never cross an await.
        if (ExecutionContext.IsFlowSuppressed()) return TryCleanupCoreAsync(dispatcher, externalIdentity);
        using (ExecutionContext.SuppressFlow())
            return TryCleanupCoreAsync(dispatcher, externalIdentity);
    }

    private async Task TryCleanupCoreAsync(
        IDurableCommandDispatcher dispatcher,
        string? externalIdentity)
    {
        if (string.IsNullOrWhiteSpace(externalIdentity)) return;

        // Reserve before scheduling or allocating cleanup state; saturation never changes a verified receipt.
        using var admission = cleanupAdmission.TryAcquire();
        if (admission is null)
        {
            RecordExternalCleanup("failure");
            return;
        }

        // Cleanup and cancellation callbacks may outlive the logical deadline; neither owns early disposal.
        var timeout = new CancellationTokenSource();
        Task cleanupTask;
        try
        {
            cleanupTask = Task.Run(
                () => dispatcher.CleanupAsync(externalIdentity, timeout.Token),
                CancellationToken.None);
        }
        catch (Exception)
        {
            timeout.Dispose();
            RecordExternalCleanup("failure");
            return;
        }

        using var deadline = new CancellationTokenSource();
        var cancellationTask = Task.CompletedTask;
        try
        {
            var deadlineTask = Task.Delay(externalCleanupTimeout, deadline.Token);
            var completed = await Task.WhenAny(cleanupTask, deadlineTask);
            if (completed != cleanupTask)
            {
                cancellationTask = timeout.CancelAsync();
                RecordExternalCleanup("timeout");
                return;
            }

            await cleanupTask;
            RecordExternalCleanup("completed");
        }
        catch (Exception)
        {
            RecordExternalCleanup("failure");
            // The verified command receipt is authoritative. Workspace sandbox cleanup remains the
            // durable fallback for an orphaned container, so cleanup failure must not redispatch it.
        }
        finally
        {
            deadline.Cancel();
            _ = ObserveExternalCleanupSettlementAndDisposeAsync(
                timeout, cleanupTask, cancellationTask, admission.TransferToSettlement());
        }
    }

    private static async Task ObserveExternalCleanupSettlementAndDisposeAsync(
        CancellationTokenSource timeout,
        Task cleanupTask,
        Task cancellationTask,
        DurableCleanupAdmissionGate.Lease admission)
    {
        try
        {
            await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Late backend/callback faults are observed; they cannot replace the verified receipt.
        }
        finally
        {
            try { timeout.Dispose(); }
            finally { admission.Dispose(); }
        }
    }
"""

def cleanup_code(source:str)->str:
 return re.sub(r"\s+","",re.sub(r"//[^\n]*|/\*.*?\*/","",source,flags=re.S))

def validate_cleanup_lifetime(executor:str,tests:str,root:Path)->None:
 start="    private Task TryCleanupAsync("
 end="    private static void RecordExternalCleanup("
 if executor.count(start)!=1 or executor.count(end)!=1:
  fail("durable cleanup cancellation lifetime method boundaries drifted")
 region=executor.split(start,1)[1].split(end,1)[0]
 if cleanup_code(start+region)!=cleanup_code(REVIEWED_CLEANUP_LIFETIME):
  fail("durable cleanup cancellation lifetime must preserve identity-based deadlines and joint settlement disposal")
 for fragment in ('ExecuteAsync_ExternalCleanupDeadlineRetainsTokenUntilLateTaskSettles', 'ExecuteAsync_ExternalCleanupLocalTimeoutIsFailure', 'ExecuteAsync_ExternalCleanupDeadlineDoesNotJoinCancellationCallbacks', 'ExecuteAsync_ExternalCleanupLocalCancellationIsFailure', 'ExecuteAsync_ExternalCleanupTerminalTaskDisposesToken', 'private static async Task AssertExternalCleanupTokenDisposedAsync(CancellationToken token)'):
  require(tests,fragment,"durable cleanup cancellation lifetime regression")
 for fragment in (
  'Assert.True(token.WaitHandle.WaitOne(0));',
  'Assert.Null(await probe.Task.WaitAsync(TimeSpan.FromSeconds(5)));',
  'Assert.False(callbackExited.Task.IsCompleted);',
  'Assert.False(cleanupExited.Task.IsCompleted);',
  'Assert.Null(await callbackProbe.Task.WaitAsync(TimeSpan.FromSeconds(5)));',
  'Assert.DoesNotContain(measurements, sample => sample.Outcome is "failure" or "completed");',
  'hostile external cleanup cancellation callback',
 ):
  require(tests,fragment,"durable cleanup cancellation lifetime assertions")
 for relative in (RUNBOOK_PATH,README_PATH):
  source=read(root,relative)
  for fragment in (
   "The executor recognizes its logical deadline by task identity, not by backend exception type.",
   "The cleanup token source stays alive until both the cleanup task and asynchronous cancellation callbacks settle.",
   "neither a global external-cleanup backlog bound nor isolation from blocking synchronous cleanup telemetry observers",
   "not live Docker/SQL deletion or OTLP acceptance",
  ):
   require(source,fragment,"durable cleanup cancellation lifetime documentation")

# Exact reviewed recording/collection shape; whitespace normalization preserves C# string contents.
REVIEWED_CLEANUP_INSTRUMENT = r"""
    // Fixed process-lifetime totals; verified receipts must not invoke measurement callbacks.
    private static long _commandExternalCleanupCompleted;
    private static long _commandExternalCleanupFailed;
    private static long _commandExternalCleanupTimeout;
    private static readonly ObservableCounter<long> CommandExternalCleanupAttempts =
        Meter.CreateObservableCounter<long>(
            CommandExternalCleanupAttemptMetricName,
            ObserveCommandExternalCleanupAttempts,
            "{attempt}",
            "Best-effort exact-identity external cleanup after an authoritative command receipt.");
"""
REVIEWED_CLEANUP_RECORDER = r"""
    // Verified receipts and durable cleanup fallback remain authoritative.
    // Writers only adjust fixed totals; collection cannot hold the cleanup-token settlement path.
    public static bool TryRecordCommandExternalCleanup(string outcome) => outcome switch
    {
        "completed" => TryAdjustNonNegative(ref _commandExternalCleanupCompleted, 1),
        "failure" => TryAdjustNonNegative(ref _commandExternalCleanupFailed, 1),
        "timeout" => TryAdjustNonNegative(ref _commandExternalCleanupTimeout, 1),
        _ => false
    };

    private static Measurement<long>[] ObserveCommandExternalCleanupAttempts() =>
    [
        new(Volatile.Read(ref _commandExternalCleanupCompleted),
            new KeyValuePair<string, object?>("outcome", "completed")),
        new(Volatile.Read(ref _commandExternalCleanupFailed),
            new KeyValuePair<string, object?>("outcome", "failure")),
        new(Volatile.Read(ref _commandExternalCleanupTimeout),
            new KeyValuePair<string, object?>("outcome", "timeout"))
    ];

"""

def cleanup_metric_code(source:str)->str:
 tokens=re.findall(r'"(?:\\.|[^"\\])*"|//[^\n]*|/\*.*?\*/|[^\s]',source,flags=re.S)
 return "".join(token for token in tokens if not token.startswith(("//","/*")))

def validate_cleanup_collection(diagnostics:str,tests:str,root:Path)->None:
 for start,end,expected in (
  ("    // Fixed process-lifetime totals; verified receipts", "    // Fixed process-lifetime totals; command execution", REVIEWED_CLEANUP_INSTRUMENT),
  ("    // Verified receipts and durable cleanup fallback remain authoritative.", "    public static bool TryRecordLeaseLoss()", REVIEWED_CLEANUP_RECORDER),
 ):
  if diagnostics.count(start)!=1 or diagnostics.count(end)!=1:
   fail("external cleanup collection isolation boundaries drifted")
  region=diagnostics[diagnostics.index(start):diagnostics.index(end,diagnostics.index(start))]
  if cleanup_metric_code(region)!=cleanup_metric_code(expected):
   fail("external cleanup collection isolation requires fixed atomic totals and read-only observable publication")
 for fragment in (
  "ExecuteAsync_BlockingCleanupMetricCannotHoldReceiptOrTokenDisposal",
  'Assert.Equal("verified-blocked-cleanup-observer", (await execution).StandardOutput);',
  "await AssertExternalCleanupTokenDisposedAsync(cleanupToken);",
  "Assert.False(release.Task.IsCompleted);",
 ):
  require(tests,fragment,"external cleanup blocked-listener regression")
 metric=read(root,METRIC_TEST_PATH)
 for fragment in (
  "[Collection(DurableCommandTelemetryCollection.Name)]",
  "UnknownOutcome_DoesNotCreateOrMutateSeries",
  "ConcurrentUpdates_AreExactAndRepeatedCollectionIsReadOnly",
  "Updates_DoNotExecuteThrowingMeasurementCallbacks",
  "Overflow_IsRejectedWithoutResetOrWrapping",
  "Assert.Equal(3, result.Count);",
  "Assert.Equal(0, Volatile.Read(ref calls));",
  "Assert.IsType<ObservableCounter<long>>(instrument);",
 ):
  require(metric,fragment,"external cleanup metric regression")
 sdk=read(root,METRIC_EXPORT_TEST_PATH)
 for fragment in (
  "ObservableCounter_SdkExportsThreeCumulativeSeriesWithoutResetAcrossReaders",
  "TemporalityPreference = MetricReaderTemporalityPreference.Cumulative",
  "Assert.Equal(MetricType.LongSum, snapshot.Type);",
  "Assert.Equal(3, snapshot.Points.Count);",
  "Assert.Equal(expected[outcome], point.Value);",
 ):
  require(sdk,fragment,"external cleanup SDK regression")
 for relative in (RUNBOOK_PATH,README_PATH):
  doc=read(root,relative)
  for fragment in (
   "Measurement callbacks run only during observable collection, never on the verified-receipt or cleanup-token disposal path.",
   "Collectors see all three series including zeros.",
   "Reconciliation instruments remain synchronous.",
  ):
   require(doc,fragment,"external cleanup collection documentation")

# Retained cleanup admission is independent of dispatch capacity and has no capacity waiters.
REVIEWED_CLEANUP_ADMISSION = r"""
namespace CodingAgent.Infrastructure.Execution;

/// <summary>
/// Bounds post-receipt external cleanup tasks and their retained cancellation owners in this process.
/// No capacity waiters are queued. This gate is independent of process execution admission.
/// </summary>
internal sealed class DurableCleanupAdmissionGate
{
    internal const int MaximumReservations = 64;
    internal static DurableCleanupAdmissionGate Shared { get; } = new(MaximumReservations);
    private readonly SemaphoreSlim _slots;

    internal DurableCleanupAdmissionGate(int capacity)
    {
        if (capacity is < 1 or > MaximumReservations)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _slots = new SemaphoreSlim(capacity, capacity);
    }

    internal int AvailableSlots => _slots.CurrentCount;

    internal Lease? TryAcquire() => _slots.Wait(0) ? new Lease(_slots) : null;

    internal sealed class Lease(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        // Move the single release authority; disposing the receipt owner must not release late work.
        internal Lease TransferToSettlement()
        {
            var slots = Interlocked.Exchange(ref _slots, null)
                ?? throw new InvalidOperationException("Cleanup admission ownership is no longer available.");
            return new Lease(slots);
        }

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
"""

def validate_cleanup_admission(executor:str,tests:str,root:Path)->None:
 if cleanup_metric_code(read(root,ADMISSION_PATH))!=cleanup_metric_code(REVIEWED_CLEANUP_ADMISSION):
  fail("durable cleanup retained admission must preserve the shared hard limit and single settlement release authority")
 for fragment in (
  "private readonly DurableCleanupAdmissionGate cleanupAdmission;",
  "this.cleanupAdmission = cleanupAdmission ?? DurableCleanupAdmissionGate.Shared;",
  "DurableCleanupAdmissionGate? cleanupAdmission = null",
 ):
  require(executor,fragment,"durable cleanup retained admission binding")
 for fragment in (
  "ExecuteAsync_SharedExternalCleanupAdmissionBoundsRetainedTasksAcrossExecutors",
  "Assert.Empty(overflow.CleanupIdentities);",
  "Assert.Equal(0, Volatile.Read(ref overflowCalls));",
  "ExecuteAsync_ExternalCleanupAdmissionWaitsForAllRetainedOwners",
  "ExecuteAsync_ExternalCleanupTerminalOutcomeReleasesAdmission",
  "await AssertExternalCleanupCapacityAsync(gate, 1);",
  'Assert.Equal("denied-still-verified", receipt.StandardOutput);',
 ):
  require(tests,fragment,"durable cleanup retained admission regression")
 gate_tests=read(root,ADMISSION_TEST_PATH)
 for fragment in (
  "Constructor_RejectsCapacityOutsideHardLimit",
  "TryAcquire_IsBoundedWithoutWaitersAndRecovers",
  "TransferToSettlement_PreventsDispatchDisposalFromReleasingCapacity",
  "ConcurrentAcquire_RespectsCapacityAcrossAllCallers",
  "ConcurrentDispose_ReleasesExactlyOnce",
  "TransferRacingDispose_NeverDuplicatesReleaseAuthority",
 ):
  require(gate_tests,"void "+fragment+"(","durable cleanup admission ownership regression")
 for relative in (RUNBOOK_PATH,README_PATH):
  doc=read(root,relative)
  for fragment in (
   "At most 64 external-cleanup reservations are retained per process across executor instances.",
   "Capacity exhaustion starts no cleanup task and allocates no cleanup token source or deadline timer.",
   "The reservation remains owned until both the cleanup task and asynchronous cancellation callbacks settle.",
   "This is not a cluster-wide or remote-resource count limit.",
  ):
   require(doc,fragment,"durable cleanup retained admission documentation")


RECONCILIATION_EXPORT_TEST_PATH="tests/CodingAgent.IntegrationTests/CommandReconciliationMetricExportTests.cs"
REVIEWED_EXCEPTIONAL_RECONCILIATION = r"""
            try
            {
                reconciliation = await dispatcher.ReconcileAsync(externalIdentity, cancellationToken) ??
                                 throw new InvalidOperationException("Command dispatcher returned no reconciliation result.");
            }
            catch (OperationCanceledException)
            {
                RecordReconciliation(reconciliationStarted, "unavailable");
                throw;
            }
            catch (Exception ex)
            {
                RecordReconciliation(reconciliationStarted, "unavailable");
                reconciliation = new CommandDispatchReconciliation
                {
                    Status = CommandDispatchReconciliationStatus.Unavailable,
                    ErrorCode = "reconciliation-threw"
                };
                dispatchException ??= ex;
                reconciliationStarted = 0;
            }

"""

def validate_exceptional_reconciliation(executor:str,tests:str,root:Path)->None:
 context="exceptional reconciliation observation"
 start="private async Task<CommandResult> ReconcileDispatchedAsync("
 if executor.count(start)!=1: fail(context+" method boundary drifted")
 region=executor.split(start,1)[1]
 if "            try" not in region: fail(context+" probe boundary missing")
 region=region[region.index("            try"):]
 if "\n            try" not in region: fail(context+" validation boundary missing")
 region=region.split("\n            try",1)[0]
 if cleanup_metric_code(region)!=cleanup_metric_code(REVIEWED_EXCEPTIONAL_RECONCILIATION):
  fail(context+" must record unavailable exactly once while preserving cancel/retry/exception semantics")
 for method in (
  "ExecuteAsync_ExceptionalReconciliationEmitsUnavailableWithoutChangingDisposition",
  "ExecuteAsync_ExceptionalReconciliationCanRecoverWithoutDuplicateMetrics",
  "ExecuteAsync_CallerCanceledReconciliationPreservesTokenAndDispatchState",
  "ExecuteAsync_HostileExceptionalReconciliationMetricsCannotReplaceOriginalDisposition",
 ):
  require(tests,"Task "+method+"(",context+" regression")
 export=read(root,RECONCILIATION_EXPORT_TEST_PATH)
 for fragment in (
  "Task UnavailableObservation_SdkPreservesCounterAndHistogramWithoutDuplicateFlush(",
  "            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative",
  'AgentDiagnostics.TryRecordCommandReconciliation("unavailable", duration)',
  "Assert.Equal(MetricType.LongSum, attempts.Type);",
  "Assert.Equal(MetricType.Histogram, durations.Type);",
  "point.GetHistogramCount()",
  "point.GetHistogramSum()",
  "Assert.Equal(sum, Assert.Single(durations.Points).Sum);",
  "Assert.Equal(count, point.Count);",
  "AssertExport(observations, expectedSum);\n        AssertExport(observations, expectedSum);",
 ):
  require(export,fragment,context+" SDK regression")
 for relative in (RUNBOOK_PATH,README_PATH):
  doc=read(root,relative)
  for fragment in (
   "Exceptional or canceled reconciliation probes submit the existing unavailable outcome exactly once per probe; bounded admission may reject the observation.",
   "Cancellation still propagates without retry or manual-recovery mutation.",
   "The unavailable series cannot distinguish caller cancellation or worker shutdown from backend unavailability.",
   "These observations never grant redispatch or deletion authority.",
   "Reconciliation measurement callbacks run on one bounded background publisher, not on the execution or verified-receipt path.",
  ):
   require(doc,fragment,context+" documentation")


# Bounded publisher contract: intentional changes require review and adversarial regressions.
PUBLICATION_POLICY_PATH='deploy/observability/command-reconciliation-publication-policy.json'
PUBLICATION_PATH="src/CodingAgent.Application/Observability/CommandReconciliationMetricPublisher.cs"
PUBLICATION_TEST_PATH="tests/CodingAgent.UnitTests/CommandReconciliationMetricPublisherTests.cs"
REVIEWED_PUBLICATION_POLICY={'schema': 'coding-agent-reconciliation-publication-policy/v1', 'reviewedAsOf': '2026-09-05', 'scope': {'meterName': 'CodingAgent', 'meterVersion': '1.0.0', 'processRoles': ['Api', 'Worker']}, 'publication': {'maximumRetainedSamples': 64, 'includesActiveCallback': True, 'consumersPerProcess': 1, 'capacityAdmission': 'try-write-no-wait', 'executionContextFlow': False, 'fullDisposition': 'reject-without-retry', 'shutdownDisposition': 'best-effort-process-lifetime-not-durable', 'counterOverflow': 'saturate-at-int64-max'}, 'pipeline': {'transport': 'otlp-grpc-mtls', 'metricExportIntervalSeconds': 60, 'metricTemporality': 'Cumulative', 'backendMetricNameMappingRequired': True, 'maximumTelemetrySilenceSeconds': 180, 'silenceDisposition': 'not-healthy'}, 'instruments': [{'name': 'coding_agent.command_reconciliation.publication', 'kind': 'observable-counter', 'sdkType': 'LongSum', 'unit': '{observation}', 'allowedAttributes': ['outcome'], 'outcomes': ['published', 'failure', 'rejected']}, {'name': 'coding_agent.command_reconciliation.publication_pending', 'kind': 'observable-gauge', 'sdkType': 'LongGauge', 'unit': '{observation}', 'allowedAttributes': [], 'range': [0, 64]}], 'alerts': [{'id': 'reconciliation-publication-failure', 'severity': 'warning', 'instrument': 'coding_agent.command_reconciliation.publication', 'match': {'outcome': 'failure'}, 'condition': 'increase-greater-than-zero', 'evaluationWindowSeconds': 120, 'onMissingTelemetry': 'not-healthy', 'runbook': 'docs/operations-runbook.md#65-durable-command-reconciliation-and-external-cleanup'}, {'id': 'reconciliation-publication-rejected', 'severity': 'warning', 'instrument': 'coding_agent.command_reconciliation.publication', 'match': {'outcome': 'rejected'}, 'condition': 'increase-greater-than-zero', 'evaluationWindowSeconds': 120, 'onMissingTelemetry': 'not-healthy', 'runbook': 'docs/operations-runbook.md#65-durable-command-reconciliation-and-external-cleanup'}, {'id': 'reconciliation-publication-persistent-pending', 'severity': 'warning', 'instrument': 'coding_agent.command_reconciliation.publication_pending', 'match': {}, 'condition': 'greater-than-zero-for-entire-window', 'evaluationWindowSeconds': 300, 'onMissingTelemetry': 'not-healthy', 'runbook': 'docs/operations-runbook.md#65-durable-command-reconciliation-and-external-cleanup'}], 'productionAccepted': False, 'stageConclusion': 'repository/local contract passed; live production acceptance pending'}
REVIEWED_PUBLICATION_SOURCE = r"""
using System.Threading.Channels;

namespace CodingAgent.Application.Observability;

// One consumer and at most 64 retained samples, INCLUDING the callback currently publishing.
// The execution path never waits for capacity or invokes the measurement delegate.
internal sealed class CommandReconciliationMetricPublisher
{
    internal const int MaximumCapacity = 64;
    private readonly Channel<Observation> channel;
    private readonly Func<string, double, bool> record;
    private readonly int capacity;
    private int pending;
    private long published;
    private long failed;
    private long rejected;

    internal CommandReconciliationMetricPublisher(Func<string, double, bool> record, int capacity = MaximumCapacity)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (capacity is < 1 or > MaximumCapacity) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.record = record;
        this.capacity = capacity;
        channel = Channel.CreateBounded<Observation>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        // Do not carry caller AsyncLocal identity, lease or request context into the process-lifetime worker.
        if (ExecutionContext.IsFlowSuppressed()) Completion = Task.Run(ConsumeAsync);
        else
        {
            using var suppressed = ExecutionContext.SuppressFlow();
            Completion = Task.Run(ConsumeAsync);
        }
    }

    internal int Pending => Volatile.Read(ref pending);
    internal long Published => Volatile.Read(ref published);
    internal long Failed => Volatile.Read(ref failed);
    internal long Rejected => Volatile.Read(ref rejected);
    internal Task Completion { get; }
    internal void Complete() => channel.Writer.TryComplete();

    internal bool TryPublish(string outcome, double durationMilliseconds)
    {
        if (outcome is not ("completed" or "running" or "not_found" or "unsupported" or
            "identity_conflict" or "unavailable" or "invalid") ||
            !double.IsFinite(durationMilliseconds) || durationMilliseconds < 0)
            return false;
        while (true)
        {
            var retained = Volatile.Read(ref pending);
            if (retained >= capacity)
            {
                Increment(ref rejected);
                return false;
            }
            if (Interlocked.CompareExchange(ref pending, retained + 1, retained) == retained) break;
        }
        var admitted = false;
        try
        {
            admitted = channel.Writer.TryWrite(new Observation(outcome, durationMilliseconds));
            return admitted;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!admitted)
            {
                Increment(ref rejected);
                Interlocked.Decrement(ref pending);
            }
        }
    }

    private async Task ConsumeAsync()
    {
        await foreach (var observation in channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var success = false;
            try { success = record(observation.Outcome, observation.DurationMilliseconds); }
            catch { /* A hostile observer cannot terminate the sole publication consumer. */ }
            finally
            {
                if (success) Increment(ref published);
                else Increment(ref failed);
                Interlocked.Decrement(ref pending);
            }
        }
    }

    // Cumulative process-lifetime health totals saturate instead of wrapping or becoming negative.
    private static void Increment(ref long total)
    {
        while (true)
        {
            var current = Volatile.Read(ref total);
            if (current == long.MaxValue) return;
            if (Interlocked.CompareExchange(ref total, current + 1, current) == current) return;
        }
    }

    private readonly record struct Observation(string Outcome, double DurationMilliseconds);
}
"""
REVIEWED_PUBLICATION_BINDINGS=[('    private static readonly CommandReconciliationMetricPublisher ReconciliationPublisher =', '    // Fixed process-lifetime totals; verified receipts', '\n        new(RecordCommandReconciliationOnPublisher);\n    private static readonly ObservableCounter<long> CommandReconciliationPublication =\n        Meter.CreateObservableCounter<long>(CommandReconciliationPublicationMetricName,\n            ObserveCommandReconciliationPublication, "{observation}", "Bounded reconciliation publication outcomes.");\n    private static readonly ObservableGauge<int> CommandReconciliationPublicationPending =\n        Meter.CreateObservableGauge<int>(CommandReconciliationPublicationPendingMetricName,\n            () => ReconciliationPublisher.Pending, "{observation}", "Retained reconciliation samples including the active callback.");\n\n    private static readonly Counter<long> CommandReconciliationAttempts =\n        Meter.CreateCounter<long>(\n            CommandReconciliationAttemptMetricName,\n            "{attempt}",\n            "Durable command reconciliation attempts by fixed terminal observation.");\n    private static readonly Histogram<double> CommandReconciliationDurationMilliseconds =\n        Meter.CreateHistogram<double>(\n            CommandReconciliationDurationMetricName,\n            "ms",\n            "Durable command reconciliation latency by fixed terminal observation.");\n'), ('    public static bool TryRecordCommandReconciliation(', '    // Verified receipts and durable cleanup fallback remain authoritative.', '\n        string outcome,\n        double durationMilliseconds)\n    {\n        var stableOutcome = outcome switch\n        {\n            "completed" => "completed",\n            "running" => "running",\n            "not_found" => "not_found",\n            "unsupported" => "unsupported",\n            "identity_conflict" => "identity_conflict",\n            "unavailable" => "unavailable",\n            "invalid" => "invalid",\n            _ => null\n        };\n        if (stableOutcome is null ||\n            !double.IsFinite(durationMilliseconds) ||\n            durationMilliseconds < 0)\n            return false;\n\n        return ReconciliationPublisher.TryPublish(stableOutcome, durationMilliseconds);\n    }\n\n    internal static int ReconciliationPublicationPending => ReconciliationPublisher.Pending;\n\n    private static Measurement<long>[] ObserveCommandReconciliationPublication() =>\n    [\n        new(ReconciliationPublisher.Published, new KeyValuePair<string, object?>("outcome", "published")),\n        new(ReconciliationPublisher.Failed, new KeyValuePair<string, object?>("outcome", "failure")),\n        new(ReconciliationPublisher.Rejected, new KeyValuePair<string, object?>("outcome", "rejected"))\n    ];\n\n    private static bool RecordCommandReconciliationOnPublisher(string stableOutcome, double durationMilliseconds)\n    {\n        var attemptRecorded = false;\n        try\n        {\n            CommandReconciliationAttempts.Add(\n                1,\n                new KeyValuePair<string, object?>("outcome", stableOutcome));\n            attemptRecorded = true;\n        }\n        catch\n        {\n            // Durable reconciliation state remains authoritative if an in-process observer fails.\n        }\n\n        var durationRecorded = false;\n        try\n        {\n            CommandReconciliationDurationMilliseconds.Record(\n                durationMilliseconds,\n                new KeyValuePair<string, object?>("outcome", stableOutcome));\n            durationRecorded = true;\n        }\n        catch\n        {\n            // A second instrument is isolated independently so one observer cannot suppress both signals.\n        }\n\n        return attemptRecorded && durationRecorded;\n    }\n\n')]

def validate_bounded_publication(diagnostics:str,tests:str,root:Path)->None:
 context="bounded reconciliation publication"
 def unique(pairs):
  value={}
  for key,item in pairs:
   if key in value: fail(context+" duplicate JSON key: "+key)
   value[key]=item
  return value
 policy=json.loads(read(root,PUBLICATION_POLICY_PATH),object_pairs_hook=unique)
 if json.dumps(policy,sort_keys=True)!=json.dumps(REVIEWED_PUBLICATION_POLICY,sort_keys=True):
  fail(context+" policy shape, limits, metrics, alerts or acceptance boundary drifted")
 if cleanup_metric_code(read(root,PUBLICATION_PATH))!=cleanup_metric_code(REVIEWED_PUBLICATION_SOURCE):
  fail(context+" worker, retained bound, admission, release or health accounting drifted")
 for start,end,expected in REVIEWED_PUBLICATION_BINDINGS:
  if diagnostics.count(start)!=1 or diagnostics.count(end)!=1: fail(context+" diagnostics boundary drifted")
  region=diagnostics.split(start,1)[1].split(end,1)[0]
  if cleanup_metric_code(region)!=cleanup_metric_code(expected): fail(context+" diagnostics binding drifted")
 for symbol,suffix in (("CommandReconciliationPublicationMetricName","publication"),("CommandReconciliationPublicationPendingMetricName","publication_pending")):
  require(cleanup_metric_code(diagnostics),cleanup_metric_code(f'public const string {symbol} = "coding_agent.command_reconciliation.{suffix}";'),context+" instrument name")
 require(tests,"Task ExecuteAsync_BlockingReconciliationMetricCannotHoldVerifiedReceipt(",context+" executor regression")
 publisher_tests=read(root,PUBLICATION_TEST_PATH)
 for fragment in (
  "BlockedConsumer_RetainedBoundIncludesActiveSampleAndHasNoCapacityWaiters",
  "FailedObservation_ReleasesCapacityAndConsumerContinues",
  "SequentialSamples_PreserveAllSevenOutcomesDurationAndOrder",
  "InvalidSamples_DoNotReserveOrPublishOrCreateHealthSeries",
  "HealthTotals_SaturateWithoutResetOrOverflow",
  "Assert.Equal(63, accepted);", "Assert.Equal(64, publisher.Pending);",
  "Assert.Equal(937, publisher.Rejected);", "Assert.Equal(0, publisher.Pending);",
  "Assert.Null(observed);", "publisher.Completion.WaitAsync(TimeSpan.FromSeconds(5))",
  "[Collection(DurableCommandTelemetryCollection.Name)]",
 ): require(publisher_tests,fragment,context+" publisher regression")
 export=read(root,RECONCILIATION_EXPORT_TEST_PATH)
 for fragment in (
  "Task PublicationHealth_SdkExportsBoundedPendingAndRejectedDuringBlockedMeasurement(",
  "Task PublicationHealth_SdkReportsPartialRecorderFailureWithoutRetry(",
  'Assert.Equal(baseline["rejected"] + 1, blocked["rejected"]);',
  'Assert.Equal(baseline["published"] + 64, settled["published"]);',
  'Assert.Equal(baseline["failure"] + 1, failed["failure"]);',
  "Assert.Equal(MetricType.LongGauge, gauge.Type);", "Assert.Empty(retained.Tags);",
  "Assert.Equal(MetricType.LongSum, counter.Type);", "point.GetGaugeLastValueLong()",
  "GC.KeepAlive(AgentDiagnostics.Meter);", "finally { release.Set(); await AwaitPublicationAsync(); }",
 ): require(export,fragment,context+" SDK regression")
 for relative in (RUNBOOK_PATH,README_PATH):
  doc=read(root,relative)
  for fragment in (
   "command-reconciliation-publication-policy.json",
   "One process-wide consumer retains at most 64 observations including its active callback.",
   "A true TryRecordCommandReconciliation return means accepted, not recorded or remotely delivered.",
   "Failure can be a partial Counter/Histogram publication; no retry avoids duplicate observations.",
   "This does not isolate instrument initialization, InstrumentPublished, collectors or exporters.",
   "Missing telemetry is not healthy; preserve exact backend mapping and the 180-second silence boundary.",
   "Persistent pending is a backlog signal, not proof of deadlock; sustained traffic can keep it nonzero.",
   "SDK ForceFlush does not drain this application publication queue.",
   "Health totals saturate at Int64.MaxValue; separate reads are not a transactional snapshot.",
  ): require(doc,fragment,context+" documentation")

def validate(root:Path)->None:
 policy=json.loads(read(root,POLICY_PATH))
 exact_keys(policy,{"schema","policyId","reviewedAsOf","scope","pipeline","dimensions","instruments","alerts","interpretationConstraints"},"policy")
 equal(policy["schema"],"coding-agent-durable-command-observability-policy/v1","schema")
 equal(policy["policyId"],"durable-command-reconciliation-and-cleanup","policy id")
 equal(policy["reviewedAsOf"],"2026-09-01","review date")
 scope=policy["scope"]; exact_keys(scope,{"meterName","meterVersion","processRoles"},"scope")
 equal(scope,{"meterName":"CodingAgent","meterVersion":"1.0.0","processRoles":["Api","Worker"]},"scope")
 pipeline=policy["pipeline"]; exact_keys(pipeline,{"transport","metricExportIntervalSeconds","metricTemporality","backendMetricNameMappingRequired","maximumTelemetrySilenceSeconds","silenceDisposition"},"pipeline")
 equal(pipeline,{"transport":"otlp-grpc-mtls","metricExportIntervalSeconds":60,"metricTemporality":"Cumulative","backendMetricNameMappingRequired":True,"maximumTelemetrySilenceSeconds":180,"silenceDisposition":"not-healthy"},"pipeline")
 dimensions=policy["dimensions"]; exact_keys(dimensions,{"reconciliationOutcome","externalCleanupOutcome"},"dimensions")
 equal(dimensions["reconciliationOutcome"],RECONCILIATION_OUTCOMES,"reconciliation outcomes")
 equal(dimensions["externalCleanupOutcome"],CLEANUP_OUTCOMES,"external cleanup outcomes")
 instruments=policy["instruments"]
 if not isinstance(instruments,list) or len(instruments)!=3: fail("instruments must contain exactly three entries")
 expected_instruments=[
  ("coding_agent.command_reconciliation.attempts","counter","{attempt}"),
  ("coding_agent.command_reconciliation.duration","histogram","ms"),
  ("coding_agent.command_external_cleanup.attempts","counter","{attempt}"),]
 for instrument,expected in zip(instruments,expected_instruments,strict=True):
  exact_keys(instrument,{"name","kind","unit","allowedAttributes","semantics"},f"instrument {expected[0]}")
  equal((instrument["name"],instrument["kind"],instrument["unit"]),expected,f"instrument {expected[0]}")
  equal(instrument["allowedAttributes"],["outcome"],f"instrument {expected[0]} attributes")
  if not isinstance(instrument["semantics"],str) or not instrument["semantics"].strip(): fail("instrument semantics must be non-empty")
 alerts=policy["alerts"]
 expected_alerts=[
  ("command-reconciliation-identity-conflict","critical","coding_agent.command_reconciliation.attempts","identity_conflict",120),
  ("command-reconciliation-unavailable","warning","coding_agent.command_reconciliation.attempts","unavailable",300),
  ("command-external-cleanup-failure","critical","coding_agent.command_external_cleanup.attempts","failure",120),
  ("command-external-cleanup-timeout","critical","coding_agent.command_external_cleanup.attempts","timeout",120),]
 if not isinstance(alerts,list) or len(alerts)!=len(expected_alerts): fail("alerts must contain exactly four reviewed entries")
 for alert,expected in zip(alerts,expected_alerts,strict=True):
  exact_keys(alert,{"id","severity","instrument","match","condition","evaluationWindowSeconds","onMissingTelemetry","runbook"},f"alert {expected[0]}")
  equal((alert["id"],alert["severity"],alert["instrument"],alert["match"].get("outcome"),alert["evaluationWindowSeconds"]),expected,f"alert {expected[0]}")
  equal(alert["match"],{"outcome":expected[3]},f"alert {expected[0]} match")
  equal(alert["condition"],"increase-greater-than-zero",f"alert {expected[0]} condition")
  equal(alert["onMissingTelemetry"],"not-healthy",f"alert {expected[0]} missing telemetry")
  equal(alert["runbook"],RUNBOOK,f"alert {expected[0]} runbook")
 constraints=policy["interpretationConstraints"]
 if not isinstance(constraints,list) or len(constraints)!=5: fail("interpretation constraints must contain exactly five entries")
 joined="\n".join(constraints)
 for fragment in ("never dispatch","never invalidates or hides","exact OTLP instrument mapping","free-form attributes are forbidden","hostile in-process telemetry observer"):
  require(joined,fragment,"interpretation constraints")
 diagnostics=read(root,DIAGNOSTICS_PATH)
 for fragment in (
  'public const string CommandReconciliationAttemptMetricName',
  'public const string CommandReconciliationDurationMetricName',
  'public const string CommandExternalCleanupAttemptMetricName',
  'private static readonly Counter<long> CommandReconciliationAttempts',
  'private static readonly Histogram<double> CommandReconciliationDurationMilliseconds',
  'private static readonly ObservableCounter<long> CommandExternalCleanupAttempts',
  'public static bool TryRecordCommandReconciliation(',
  'public static bool TryRecordCommandExternalCleanup(string outcome)',
  '!double.IsFinite(durationMilliseconds)',
  'durationMilliseconds < 0',
  'var attemptRecorded = false;',
  'var durationRecorded = false;',
  'return attemptRecorded && durationRecorded;',
 ):
  require(diagnostics,fragment,"failure-isolated durable-command diagnostics")
 recon_wrapper=diagnostics.split('public static bool TryRecordCommandReconciliation(',1)[1].split('public static bool TryRecordCommandExternalCleanup',1)[0]
 cleanup_wrapper=diagnostics.split('public static bool TryRecordCommandExternalCleanup',1)[1].split('public static bool TryRecordCommandApprovalExpiryReaperOutcome',1)[0]
 for outcome in RECONCILIATION_OUTCOMES: require(recon_wrapper,f'"{outcome}" => "{outcome}"',"runtime reconciliation allowlist")
 for outcome,field in zip(CLEANUP_OUTCOMES,("Completed","Failed","Timeout"),strict=True): require(cleanup_wrapper,f'"{outcome}" => TryAdjustNonNegative(ref _commandExternalCleanup{field}, 1)',"runtime cleanup allowlist")
 executor=read(root,EXECUTOR_PATH)
 require(executor,"TryRecordCommandReconciliation(","durable command runtime wrapper call")
 require(executor,"TryRecordCommandExternalCleanup(outcome)","durable command cleanup wrapper call")
 for forbidden in ("AgentDiagnostics.CommandReconciliationAttempts.Add","AgentDiagnostics.CommandReconciliationDurationMilliseconds.Record","AgentDiagnostics.CommandExternalCleanupAttempts.Add"):
  if forbidden in executor: fail("durable command runtime must not bypass failure-isolated telemetry wrappers")
 tests=read(root,TEST_PATH)
 for fragment in (
  "CommandLifecycleMetrics_RejectUnknownDimensionsWithoutPublishing",
  "ExecuteAsync_HostileReconciliationMetricObserverCannotReplaceVerifiedReceipt",
  "ExecuteAsync_VerifiedReplay_HostileCleanupMetricObserverCannotHideReceipt",
  "simulated hostile durable-command reconciliation metric listener",
  "simulated hostile durable-command external-cleanup metric listener",
  "Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status)",
 ):
  require(tests,fragment,"durable-command hostile-listener regression")
 collection=read(root,COLLECTION_PATH)
 require(collection,"DisableParallelization = true","durable-command telemetry collection")
 require(tests,"[Collection(DurableCommandTelemetryCollection.Name)]","durable-command telemetry collection binding")
 validate_cleanup_lifetime(executor,tests,root)
 validate_cleanup_collection(diagnostics,tests,root)
 validate_cleanup_admission(executor,tests,root)
 validate_exceptional_reconciliation(executor,tests,root)
 validate_bounded_publication(diagnostics,tests,root)
 for relative in (README_PATH,RUNBOOK_PATH,DEPLOYMENT_PATH):
  source=read(root,relative);require(source,"durable-command-lifecycle-alert-policy.json",relative);require(source,"live production acceptance pending",relative)
 require(read(root,RUNBOOK_PATH),"## 65. Durable command reconciliation and external cleanup",RUNBOOK_PATH)
 for workflow in WORKFLOWS: require(read(root,workflow),COMMAND,workflow)

def main()->int:
 parser=argparse.ArgumentParser(description=__doc__);parser.add_argument("repository_root",nargs="?",default=".");args=parser.parse_args()
 try:validate(Path(args.repository_root).resolve())
 except (OSError,ValueError,json.JSONDecodeError) as error:
  print(f"Durable-command lifecycle observability policy contract failed: {error}",file=sys.stderr);return 1
 print("Durable-command lifecycle observability policy contract passed.");return 0
if __name__=="__main__":raise SystemExit(main())
