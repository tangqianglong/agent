using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace CodingAgent.UnitTests;

[Collection(DurableCommandTelemetryCollection.Name)]
public sealed partial class DurableCommandExecutorTests : IAsyncLifetime
{
    public Task InitializeAsync() => AwaitReconciliationPublicationAsync();
    public Task DisposeAsync() => AwaitReconciliationPublicationAsync();

    private static async Task AwaitReconciliationPublicationAsync()
    {
        var deadline = Stopwatch.StartNew();
        while (AgentDiagnostics.ReconciliationPublicationPending != 0 && deadline.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(5);
        Assert.Equal(0, AgentDiagnostics.ReconciliationPublicationPending);
    }

    private static readonly Guid JobId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid WorkspaceId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid WorkspaceGeneration = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly AgentWriterArtifactIdentity ToolArtifactIdentity = new(
        AgentWriterArtifactIdentityProtocol.CurrentSchemaVersion,
        new string('d', 64));

    private static readonly AgentJournalExecutionLease Lease = new(
        JobId,
        OperationIdentity.CreateRunId(JobId, 1),
        OperationIdentity.CreateRunAttemptId(JobId, 1),
        1,
        "unit-test-worker",
        7,
        "unit-test-worker/v1",
        "unit-test-orchestrator/v1",
        8);

    [Fact]
    public void DurableOperationContext_ForActionPreservesWorkspaceIncarnation()
    {
        var context = new DurableOperationContext(
            "validation/isolated/pass/0",
            "test",
            "isolated-workspace",
            WorkspaceId,
            WorkspaceGeneration);

        var child = context.ForAction("test/project/stable");

        Assert.Equal("test/project/stable", child.ActionKey);
        Assert.Equal(context.NodeKey, child.NodeKey);
        Assert.Equal(context.WorkingDirectoryIdentity, child.WorkingDirectoryIdentity);
        Assert.Equal(WorkspaceId, child.WorkspaceId);
        Assert.Equal(WorkspaceGeneration, child.WorkspaceGeneration);
        Assert.True(child.HasWorkspaceIncarnation);
    }

    [Fact]
    public void DurableOperationContext_RejectsPartialOrEmptyWorkspaceIncarnation()
    {
        Assert.Throws<ArgumentException>(() =>
            new DurableOperationContext("node", "action", "workspace", WorkspaceId, null));
        Assert.Throws<ArgumentException>(() =>
            new DurableOperationContext("node", "action", "workspace", null, WorkspaceGeneration));
        Assert.Throws<ArgumentException>(() =>
            new DurableOperationContext("node", "action", "workspace", Guid.Empty, WorkspaceGeneration));
        Assert.Throws<ArgumentException>(() =>
            new DurableOperationContext("node", "action", "workspace", WorkspaceId, Guid.Empty));
        Assert.Throws<ArgumentException>(() =>
            new DurableOperationContext("node", "action", "workspace", Guid.Empty, Guid.Empty));
    }

    [Fact]
    public void DeveloperCommandWorkspaceFactory_IsStableAndExcludesPhysicalMountPaths()
    {
        var parentWorkspaceId = Guid.Parse("c738490e-b819-4222-ad73-119fa852fd80");
        var parentGeneration = Guid.Parse("0b902195-7caa-4d0f-bf37-d537544edbf0");
        const string nodeKey = "work-item/hash/developer/candidate/hash";

        var first = DeveloperDurableOperationContextFactory.CreateWorkspace(
            parentWorkspaceId,
            parentGeneration,
            nodeKey);
        var replay = DeveloperDurableOperationContextFactory.CreateWorkspace(
            parentWorkspaceId,
            parentGeneration,
            nodeKey);

        Assert.Equal(first, replay);
        Assert.StartsWith("developer-session/", first.WorkingDirectoryIdentity, StringComparison.Ordinal);
        Assert.False(Path.IsPathRooted(first.WorkingDirectoryIdentity));
        Assert.DoesNotContain(@"F:\", first.WorkingDirectoryIdentity, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/mnt/", first.WorkingDirectoryIdentity, StringComparison.Ordinal);
    }

    [Fact]
    public void DeveloperCommandWorkspaceFactory_IsolatesCandidateNodesAndParentIncarnations()
    {
        var parentWorkspaceId = Guid.Parse("5f57e40f-521a-460d-88c5-3e3e2e52ca52");
        var parentGeneration = Guid.Parse("a4b68f82-295e-4b84-9416-4a449d7146ae");
        var candidateA = DeveloperDurableOperationContextFactory.CreateWorkspace(
            parentWorkspaceId,
            parentGeneration,
            "developer/candidate/a");
        var candidateB = DeveloperDurableOperationContextFactory.CreateWorkspace(
            parentWorkspaceId,
            parentGeneration,
            "developer/candidate/b");
        var nextParentGeneration = DeveloperDurableOperationContextFactory.CreateWorkspace(
            parentWorkspaceId,
            Guid.Parse("e89774c5-62f9-4d5b-a753-4f30fd12f5f0"),
            "developer/candidate/a");
        var nextParentWorkspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("dd2a3226-5331-419f-a1cb-d11e8ae6025a"),
            parentGeneration,
            "developer/candidate/a");

        Assert.NotEqual(candidateA.WorkspaceId, candidateB.WorkspaceId);
        Assert.NotEqual(candidateA.WorkspaceGeneration, candidateB.WorkspaceGeneration);
        Assert.Equal(candidateA.WorkspaceId, nextParentGeneration.WorkspaceId);
        Assert.NotEqual(candidateA.WorkspaceGeneration, nextParentGeneration.WorkspaceGeneration);
        Assert.NotEqual(candidateA.WorkspaceId, nextParentWorkspace.WorkspaceId);
    }

    [Fact]
    public void DeveloperCommandToolAction_UsesDistinctStableNodePerSessionRound()
    {
        const string developerNodeKey = "work-item/hash/developer/candidate/hash";
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("d46a73c2-b671-44b4-b839-e9b6164a1232"),
            Guid.Parse("79fbfbe9-47c2-479e-bf96-fef52f77aaee"),
            developerNodeKey);

        var first = DeveloperDurableOperationContextFactory.CreateCommandAction(
            developerNodeKey,
            1,
            workspace);
        var second = DeveloperDurableOperationContextFactory.CreateCommandAction(
            developerNodeKey,
            2,
            workspace);
        var replay = DeveloperDurableOperationContextFactory.CreateCommandAction(
            developerNodeKey,
            1,
            workspace);

        Assert.Equal(replay, first);
        Assert.Equal($"{developerNodeKey}/session/command/0001", first.NodeKey);
        Assert.Equal($"{developerNodeKey}/session/command/0002", second.NodeKey);
        Assert.NotEqual(first.NodeKey, second.NodeKey);
        Assert.Equal("execute", first.ActionKey);
        Assert.Equal(workspace.WorkspaceId, first.WorkspaceId);
        Assert.Equal(workspace.WorkspaceGeneration, first.WorkspaceGeneration);
    }

    [Fact]
    public void DeveloperCommandFactory_RejectsEmptyParentIdentityAndInvalidRound()
    {
        var workspace = new DeveloperCommandWorkspaceContext(
            "developer-session/fixed",
            Guid.Parse("f04f151e-bfea-478f-a007-b856ac98c2b8"),
            Guid.Parse("1485f882-3beb-4dd3-84b0-c4b41dfe586e"));

        Assert.Throws<ArgumentException>(() =>
            DeveloperDurableOperationContextFactory.CreateWorkspace(
                Guid.Empty,
                WorkspaceGeneration,
                "developer/candidate/a"));
        Assert.Throws<ArgumentException>(() =>
            DeveloperDurableOperationContextFactory.CreateWorkspace(
                WorkspaceId,
                Guid.Empty,
                "developer/candidate/a"));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DeveloperDurableOperationContextFactory.CreateCommandAction(
                "developer/candidate/a",
                0,
                workspace));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DeveloperDurableOperationContextFactory.CreateCommandAction(
                "developer/candidate/a",
                -1,
                workspace));
    }

    [Fact]
    public async Task ExecuteAsync_DurableContextWithoutWorkspaceIncarnationFailsClosedBeforeJournalOrDispatch()
    {
        var request = CreateRequest() with
        {
            Context = new DurableOperationContext(
                "validation/isolated/pass/0",
                "test",
                "isolated-workspace")
        };
        var store = new RecordingCommandOperationStore();
        var dispatchCount = 0;

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            ExecuteAsync(
                store,
                request,
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("unexpected"));
                }));

        Assert.Contains("WorkspaceId", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, store.GetOrPrepareCount);
        Assert.Equal(0, dispatchCount);
    }

    [Fact]
    public async Task ExecuteAsync_WithoutDurableLeaseAllowsLegacyContextAndContractVersions()
    {
        var store = new RecordingCommandOperationStore();
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        var executor = new DurableCommandExecutor(
            store,
            leaseAccessor,
            StaticEnvironmentFingerprintProvider.Default,
                ToolArtifactIdentity);
        var request = CreateRequest() with
        {
            Context = new DurableOperationContext(
                "validation/isolated/pass/0",
                "test",
                "isolated-workspace"),
            OperationSchemaVersion = 1,
            ReceiptSchemaVersion = 1
        };
        var dispatchCount = 0;

        var result = await executor.ExecuteAsync(
            request,
            new TestDurableCommandDispatcher(_ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("local"));
            }),
            CancellationToken.None);

        Assert.Equal("local", result.StandardOutput);
        Assert.Equal(1, dispatchCount);
        Assert.Equal(0, store.GetOrPrepareCount);
    }

    [Fact]
    public async Task ExecuteAsync_VerifiedCacheHit_RestoresReceiptWithoutDispatchOrStoreMutation()
    {
        var expected = SuccessResult("cached");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        var dispatchCount = 0;

        var result = await ExecuteAsync(
            store,
            CreateRequest(),
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("unexpected"));
            });

        Assert.Equal("cached", result.StandardOutput);
        Assert.Equal(0, dispatchCount);
        Assert.Equal(0, store.AuthorizeDispatchCount);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        Assert.Equal(0, store.MarkManualRecoveryCount);
    }

    [Fact]
    public async Task ExecuteAsync_ObservedReceipt_VerifiesWithoutRedispatch()
    {
        var expected = SuccessResult("observed");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Observed, expected)
        };
        var dispatchCount = 0;

        var result = await ExecuteAsync(
            store,
            CreateRequest(),
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("unexpected"));
            });

        Assert.Equal("observed", result.StandardOutput);
        Assert.Equal(0, dispatchCount);
        Assert.Equal(0, store.AuthorizeDispatchCount);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(1, store.VerifyCount);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.Equal(store.Snapshot.ReceiptHash, store.LastVerificationHash);
    }

    [Fact]
    public async Task ExecuteAsync_DispatchedWithoutReceipt_MarksManualRecoveryAndNeverRedispatches()
    {
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatchCount = 0;

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() =>
            ExecuteAsync(
                store,
                CreateRequest(),
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("unexpected"));
                }));

        Assert.Contains("manual recovery", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, dispatchCount);
        Assert.Equal(1, store.AuthorizeDispatchCount);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        Assert.Equal(1, store.MarkManualRecoveryCount);
        Assert.Equal("unknown_dispatch", store.LastFailureClass);
        Assert.Equal("reconciliation-unsupported", store.LastErrorCode);
        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_TakeoverCompletedReconciliation_CheckpointsWithoutRedispatchAndCleansUp()
    {
        var expected = SuccessResult("reconciled");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")),
            Completed(expected));

        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);

        Assert.Equal("reconciled", result.StandardOutput);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Single(dispatcher.ReconciliationIdentities);
        Assert.Single(dispatcher.CleanupIdentities);
        Assert.Equal(dispatcher.ReconciliationIdentities[0], dispatcher.CleanupIdentities[0]);
        Assert.Equal(1, store.ObserveCount);
        Assert.Equal(1, store.VerifyCount);
        Assert.Equal(0, store.MarkManualRecoveryCount);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_TakeoverCompletedReconciliation_EmitsLowCardinalityMetrics()
    {
        var attempts = new ConcurrentQueue<MetricSample<long>>();
        var durations = new ConcurrentQueue<MetricSample<double>>();
        using var listener = ListenForMetrics(
            AgentDiagnostics.CommandReconciliationAttemptMetricName,
            attempts,
            AgentDiagnostics.CommandReconciliationDurationMetricName,
            durations);
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")),
            Completed(SuccessResult("metric-reconciled")));

        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);

        Assert.Equal("metric-reconciled", result.StandardOutput);
        Assert.Contains(attempts, measurement =>
            measurement.Value == 1 && measurement.Outcome == "completed" && measurement.TagCount == 1);
        Assert.Contains(durations, measurement =>
            measurement.Value >= 0 && measurement.Outcome == "completed" && measurement.TagCount == 1);
    }

    [Theory]
    [InlineData("sync_exception")]
    [InlineData("faulted_task")]
    [InlineData("null_result")]
    [InlineData("backend_timeout")]
    [InlineData("canceled_exception")]
    [InlineData("canceled_task")]
    public async Task ExecuteAsync_ExceptionalReconciliationEmitsUnavailableWithoutChangingDisposition(string failureKind)
    {
        var attempts = new ConcurrentQueue<MetricSample<long>>();
        var durations = new ConcurrentQueue<MetricSample<double>>();
        using var listener = ListenForMetrics(
            AgentDiagnostics.CommandReconciliationAttemptMetricName, attempts,
            AgentDiagnostics.CommandReconciliationDurationMetricName, durations);
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var failure = new IOException("private backend failure must never become a metric dimension");
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Reconcile = _ => failureKind switch
            {
                "sync_exception" => throw failure,
                "faulted_task" => Task.FromException<CommandDispatchReconciliation>(failure),
                "null_result" => Task.FromResult<CommandDispatchReconciliation>(null!),
                "backend_timeout" => Task.FromException<CommandDispatchReconciliation>(new TimeoutException("backend timed out")),
                "canceled_exception" => throw new OperationCanceledException("probe canceled"),
                _ => Task.FromCanceled<CommandDispatchReconciliation>(new CancellationToken(canceled: true))
            }
        };
        var canceled = failureKind.StartsWith("canceled_", StringComparison.Ordinal);
        if (canceled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteAsync(store, CreateRequest(), dispatcher));
            Assert.Equal(DurableOperationStatus.Dispatched, store.Snapshot!.Status);
            Assert.Equal(0, store.MarkManualRecoveryCount);
        }
        else
        {
            var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() =>
                ExecuteAsync(store, CreateRequest(), dispatcher));
            if (failureKind is "sync_exception" or "faulted_task") Assert.Same(failure, error.InnerException);
            Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
            Assert.Equal(1, store.MarkManualRecoveryCount);
            Assert.Equal("unknown_dispatch", store.LastFailureClass);
            Assert.Equal("reconciliation-threw", store.LastErrorCode);
        }
        var expectedProbes = canceled ? 1 : 3;
        Assert.Equal(expectedProbes, dispatcher.ReconciliationIdentities.Count);
        Assert.Single(dispatcher.ReconciliationIdentities.Distinct());
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Empty(dispatcher.CleanupIdentities);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        Assert.Equal(expectedProbes, attempts.Count);
        Assert.Equal(expectedProbes, durations.Count);
        Assert.All(attempts, sample =>
        {
            Assert.Equal(1, sample.Value);
            Assert.Equal("unavailable", sample.Outcome);
            Assert.Equal(1, sample.TagCount);
        });
        Assert.All(durations, sample =>
        {
            Assert.True(double.IsFinite(sample.Value) && sample.Value >= 0);
            Assert.Equal("unavailable", sample.Outcome);
            Assert.Equal(1, sample.TagCount);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ExceptionalReconciliationCanRecoverWithoutDuplicateMetrics(bool asynchronousFailure)
    {
        var attempts = new ConcurrentQueue<MetricSample<long>>();
        var durations = new ConcurrentQueue<MetricSample<double>>();
        using var listener = ListenForMetrics(
            AgentDiagnostics.CommandReconciliationAttemptMetricName, attempts,
            AgentDiagnostics.CommandReconciliationDurationMetricName, durations);
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var probes = 0;
        var failure = new IOException("transient private backend failure");
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Reconcile = _ => ++probes == 1
                ? asynchronousFailure ? Task.FromException<CommandDispatchReconciliation>(failure) : throw failure
                : Task.FromResult(Completed(SuccessResult("recovered-receipt")))
        };
        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);
        Assert.Equal("recovered-receipt", result.StandardOutput);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.Equal(0, store.MarkManualRecoveryCount);
        Assert.Equal(1, store.ObserveCount);
        Assert.Equal(1, store.VerifyCount);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Equal(2, dispatcher.ReconciliationIdentities.Count);
        Assert.Single(dispatcher.ReconciliationIdentities.Distinct());
        Assert.Equal(dispatcher.ReconciliationIdentities[0], Assert.Single(dispatcher.CleanupIdentities));
        Assert.Equal(new[] { "unavailable", "completed" }, attempts.Select(sample => sample.Outcome));
        Assert.Equal(new[] { "unavailable", "completed" }, durations.Select(sample => sample.Outcome));
        Assert.All(attempts, sample => { Assert.Equal(1, sample.Value); Assert.Equal(1, sample.TagCount); });
        Assert.All(durations, sample =>
        {
            Assert.True(double.IsFinite(sample.Value) && sample.Value >= 0);
            Assert.Equal(1, sample.TagCount);
        });
    }

    [Fact]
    public async Task ExecuteAsync_CallerCanceledReconciliationPreservesTokenAndDispatchState()
    {
        var attempts = new ConcurrentQueue<MetricSample<long>>();
        var durations = new ConcurrentQueue<MetricSample<double>>();
        using var listener = ListenForMetrics(
            AgentDiagnostics.CommandReconciliationAttemptMetricName, attempts,
            AgentDiagnostics.CommandReconciliationDurationMetricName, durations);
        using var cancellation = new CancellationTokenSource();
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Reconcile = token =>
            {
                Assert.Equal(cancellation.Token, token);
                cancellation.Cancel();
                return Task.FromCanceled<CommandDispatchReconciliation>(token);
            }
        };
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        using var scope = leaseAccessor.Push(Lease);
        var executor = new DurableCommandExecutor(store, leaseAccessor,
            StaticEnvironmentFingerprintProvider.Default, TimeSpan.FromSeconds(20), ToolArtifactIdentity);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            executor.ExecuteAsync(CreateRequest(), dispatcher, cancellation.Token));
        await AwaitReconciliationPublicationAsync();
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(DurableOperationStatus.Dispatched, store.Snapshot!.Status);
        Assert.Single(dispatcher.ReconciliationIdentities);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Empty(dispatcher.CleanupIdentities);
        Assert.Equal(0, store.MarkManualRecoveryCount);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        var attempt = Assert.Single(attempts);
        Assert.Equal("unavailable", attempt.Outcome);
        Assert.Equal(1, attempt.Value);
        Assert.Equal(1, attempt.TagCount);
        var duration = Assert.Single(durations);
        Assert.Equal("unavailable", duration.Outcome);
        Assert.True(double.IsFinite(duration.Value) && duration.Value >= 0);
        Assert.Equal(1, duration.TagCount);
    }

    [Theory]
    [InlineData(AgentDiagnostics.CommandReconciliationAttemptMetricName, false)]
    [InlineData(AgentDiagnostics.CommandReconciliationDurationMetricName, false)]
    [InlineData(AgentDiagnostics.CommandReconciliationAttemptMetricName, true)]
    [InlineData(AgentDiagnostics.CommandReconciliationDurationMetricName, true)]
    public async Task ExecuteAsync_HostileExceptionalReconciliationMetricsCannotReplaceOriginalDisposition(
        string metricName, bool canceled)
    {
        using var listener = CreateThrowingMetricListener(metricName,
            "hostile exceptional reconciliation observer must not replace original disposition");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var failure = new IOException("original reconciliation backend failure");
        var cancellation = new OperationCanceledException(new CancellationToken(canceled: true));
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Reconcile = _ => Task.FromException<CommandDispatchReconciliation>(canceled ? cancellation : failure)
        };
        if (canceled)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteAsync(store, CreateRequest(), dispatcher));
            Assert.Same(cancellation, error);
            Assert.Equal(DurableOperationStatus.Dispatched, store.Snapshot!.Status);
            Assert.Equal(0, store.MarkManualRecoveryCount);
        }
        else
        {
            var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => ExecuteAsync(store, CreateRequest(), dispatcher));
            Assert.Same(failure, error.InnerException);
            Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
            Assert.Equal(1, store.MarkManualRecoveryCount);
            Assert.Equal("reconciliation-threw", store.LastErrorCode);
        }
        Assert.Equal(canceled ? 1 : 3, dispatcher.ReconciliationIdentities.Count);
        Assert.Single(dispatcher.ReconciliationIdentities.Distinct());
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Empty(dispatcher.CleanupIdentities);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
    }

    [Theory]
    [InlineData(AgentDiagnostics.CommandReconciliationAttemptMetricName)]
    [InlineData(AgentDiagnostics.CommandReconciliationDurationMetricName)]
    public async Task ExecuteAsync_BlockingReconciliationMetricCannotHoldVerifiedReceipt(string metricName)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == metricName)
                current.EnableMeasurementEvents(instrument);
        };
        void Block()
        {
            entered.TrySetResult();
            release.Wait();
        }
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Block());
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => Block());
        listener.Start();
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")),
            Completed(SuccessResult("receipt-not-held-by-metric")));
        var execution = Task.Run(async () =>
        {
            var leaseAccessor = new AgentExecutionLeaseAccessor();
            using var scope = leaseAccessor.Push(Lease);
            var executor = new DurableCommandExecutor(store, leaseAccessor,
                StaticEnvironmentFingerprintProvider.Default, TimeSpan.FromSeconds(20), ToolArtifactIdentity);
            return await executor.ExecuteAsync(CreateRequest(), dispatcher, CancellationToken.None);
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await execution.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal("receipt-not-held-by-metric", result.StandardOutput);
            Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
            Assert.Equal(1, store.ObserveCount);
            Assert.Equal(1, store.VerifyCount);
            Assert.Equal(0, store.MarkManualRecoveryCount);
            Assert.Empty(dispatcher.DispatchIdentities);
            Assert.Equal(Assert.Single(dispatcher.ReconciliationIdentities), Assert.Single(dispatcher.CleanupIdentities));
        }
        finally
        {
            release.Set();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void CommandLifecycleMetrics_RejectUnknownDimensionsWithoutPublishing()
    {
        var callbacks = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                instrument.Name is AgentDiagnostics.CommandReconciliationAttemptMetricName or
                    AgentDiagnostics.CommandReconciliationDurationMetricName or
                    AgentDiagnostics.CommandExternalCleanupAttemptMetricName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref callbacks));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref callbacks));
        listener.Start();

        Assert.False(AgentDiagnostics.TryRecordCommandReconciliation("tenant-controlled", 1));
        Assert.False(AgentDiagnostics.TryRecordCommandReconciliation("completed", double.NaN));
        Assert.False(AgentDiagnostics.TryRecordCommandReconciliation("completed", double.PositiveInfinity));
        Assert.False(AgentDiagnostics.TryRecordCommandReconciliation("completed", -1));
        Assert.False(AgentDiagnostics.TryRecordCommandExternalCleanup("tenant-controlled"));
        Assert.Equal(0, Volatile.Read(ref callbacks));
    }

    [Theory]
    [InlineData(AgentDiagnostics.CommandReconciliationAttemptMetricName)]
    [InlineData(AgentDiagnostics.CommandReconciliationDurationMetricName)]
    public async Task ExecuteAsync_HostileReconciliationMetricObserverCannotReplaceVerifiedReceipt(
        string metricName)
    {
        using var listener = CreateThrowingMetricListener(
            metricName,
            "simulated hostile durable-command reconciliation metric listener");
        var expected = SuccessResult("hostile-reconciliation-observer");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")),
            Completed(expected));

        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);

        Assert.Equal("hostile-reconciliation-observer", result.StandardOutput);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Single(dispatcher.ReconciliationIdentities);
        Assert.Single(dispatcher.CleanupIdentities);
        Assert.Equal(1, store.ObserveCount);
        Assert.Equal(1, store.VerifyCount);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_TakeoverRunningThenCompleted_PollsWithoutRedispatch()
    {
        var expected = SuccessResult("after-running");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")),
            Reconciliation(CommandDispatchReconciliationStatus.Running, "container-running"),
            Completed(expected));

        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);

        Assert.Equal("after-running", result.StandardOutput);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Equal(2, dispatcher.ReconciliationIdentities.Count);
        Assert.Single(dispatcher.CleanupIdentities);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_DispatchThrowsButReconciliationCompletes_CheckpointsRecoveredReceipt()
    {
        var expected = SuccessResult("recovered-after-dispatch-error");
        var store = new RecordingCommandOperationStore();
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromException<CommandResult>(new IOException("docker client disconnected")),
            Completed(expected));

        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);

        Assert.Equal("recovered-after-dispatch-error", result.StandardOutput);
        Assert.Single(dispatcher.DispatchIdentities);
        Assert.Single(dispatcher.ReconciliationIdentities);
        Assert.Equal(dispatcher.DispatchIdentities[0], dispatcher.ReconciliationIdentities[0]);
        Assert.Single(dispatcher.CleanupIdentities);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Theory]
    [InlineData(CommandDispatchReconciliationStatus.Unsupported, "reconciliation-unsupported")]
    [InlineData(CommandDispatchReconciliationStatus.NotFound, "container-not-found")]
    [InlineData(CommandDispatchReconciliationStatus.IdentityConflict, "container-identity-conflict")]
    public async Task ExecuteAsync_UnprovableReconciliation_EntersManualRecovery(
        CommandDispatchReconciliationStatus status,
        string errorCode)
    {
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")),
            Reconciliation(status, errorCode));

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() =>
            ExecuteAsync(store, CreateRequest(), dispatcher));

        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Single(dispatcher.ReconciliationIdentities);
        Assert.Equal(1, store.MarkManualRecoveryCount);
        Assert.Equal(errorCode, store.LastErrorCode);
        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_ReconciliationUnavailable_RetriesThreeTimesThenEntersManualRecovery()
    {
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var unavailable = Reconciliation(
            CommandDispatchReconciliationStatus.Unavailable,
            "docker-daemon-unavailable");
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")),
            unavailable,
            unavailable,
            unavailable);

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() =>
            ExecuteAsync(store, CreateRequest(), dispatcher));

        Assert.Equal(3, dispatcher.ReconciliationIdentities.Count);
        Assert.Equal(1, store.MarkManualRecoveryCount);
        Assert.Equal("docker-daemon-unavailable", store.LastErrorCode);
    }

    [Fact]
    public async Task ExecuteAsync_ReconciliationPayloadInvalid_MarksManualRecovery()
    {
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched)
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")),
            new CommandDispatchReconciliation
            {
                Status = CommandDispatchReconciliationStatus.Completed
            });

        await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() =>
            ExecuteAsync(store, CreateRequest(), dispatcher));

        Assert.Equal(1, store.MarkManualRecoveryCount);
        Assert.Equal("reconciliation-payload-invalid", store.LastErrorCode);
        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_DispatchedExternalIdentityDrift_MarksManualRecoveryWithoutSideEffects()
    {
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                Snapshot(lease, definition, DurableOperationStatus.Dispatched) with
                {
                    ExternalIdentity = "command://00000000000000000000000000000000"
                }
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")));

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            ExecuteAsync(store, CreateRequest(), dispatcher));

        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Empty(dispatcher.ReconciliationIdentities);
        Assert.Empty(dispatcher.CleanupIdentities);
        Assert.Equal(0, store.AuthorizeDispatchCount);
        Assert.Equal(1, store.MarkManualRecoveryCount);
        Assert.Equal("external-identity-mismatch", store.LastErrorCode);
        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
    }

    [Theory]
    [InlineData("cleanup")]
    [InlineData("callback")]
    [InlineData("both")]
    public async Task ExecuteAsync_ExternalCleanupAdmissionWaitsForAllRetainedOwners(string retainedOwner)
    {
        var gate = new DurableCleanupAdmissionGate(1);
        var cleanupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken cleanupToken = default;
        if (retainedOwner == "cleanup") callbackRelease.TrySetResult();
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => ReceiptSnapshot(
                lease, definition, DurableOperationStatus.Verified, SuccessResult("retained-owner-verified"))
        };
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = async token =>
            {
                cleanupToken = token;
                token.Register(() =>
                {
                    callbackEntered.TrySetResult();
                    callbackRelease.Task.GetAwaiter().GetResult();
                    callbackExited.TrySetResult();
                    throw new InvalidOperationException("late retained callback failure");
                });
                await cleanupRelease.Task;
                cleanupExited.TrySetResult();
                throw new IOException("late retained cleanup failure");
            }
        };
        var execution = ExecuteAsync(store, CreateRequest(), dispatcher,
            externalCleanupTimeout: TimeSpan.FromMilliseconds(150), cleanupAdmission: gate);
        try
        {
            Assert.Equal("retained-owner-verified", (await execution.WaitAsync(TimeSpan.FromSeconds(5))).StandardOutput);
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (retainedOwner == "callback")
            {
                cleanupRelease.TrySetResult();
                await cleanupExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else if (retainedOwner == "cleanup")
                await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, gate.AvailableSlots);
            Assert.True(cleanupToken.WaitHandle.WaitOne(0));
            for (var i = 0; i < 3; i++)
            {
                var deniedStore = new RecordingCommandOperationStore
                {
                    SeedFactory = (lease, definition) => ReceiptSnapshot(
                        lease, definition, DurableOperationStatus.Verified, SuccessResult("denied-still-verified"))
                };
                var denied = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
                {
                    Cleanup = _ => throw new InvalidOperationException("must-not-cleanup")
                };
                var receipt = await ExecuteAsync(deniedStore, CreateRequest(), denied,
                    externalCleanupTimeout: TimeSpan.FromSeconds(5), cleanupAdmission: gate).WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal("denied-still-verified", receipt.StandardOutput);
                Assert.Empty(denied.CleanupIdentities);
                Assert.Empty(denied.DispatchIdentities);
                Assert.Equal(0, deniedStore.ObserveCount);
                Assert.Equal(0, deniedStore.VerifyCount);
                Assert.Equal(0, gate.AvailableSlots);
            }
            if (retainedOwner == "both")
            {
                cleanupRelease.TrySetResult();
                await cleanupExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(callbackExited.Task.IsCompleted);
                Assert.Equal(0, gate.AvailableSlots);
                Assert.True(cleanupToken.WaitHandle.WaitOne(0));
            }
            Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
            Assert.Empty(dispatcher.DispatchIdentities);
            Assert.Single(dispatcher.CleanupIdentities);
        }
        finally
        {
            cleanupRelease.TrySetResult();
            callbackRelease.TrySetResult();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
            await AssertExternalCleanupTokenDisposedAsync(cleanupToken);
            await AssertExternalCleanupCapacityAsync(gate, 1);
        }
        using var recovered = gate.TryAcquire();
        Assert.NotNull(recovered);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failure")]
    [InlineData("canceled")]
    [InlineData("local_timeout")]
    public async Task ExecuteAsync_ExternalCleanupTerminalOutcomeReleasesAdmission(string outcome)
    {
        var gate = new DurableCleanupAdmissionGate(1);
        CancellationToken cleanupToken = default;
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => ReceiptSnapshot(
                lease, definition, DurableOperationStatus.Verified, SuccessResult("terminal-owner-verified"))
        };
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = token =>
            {
                cleanupToken = token;
                return outcome switch
                {
                    "completed" => Task.CompletedTask,
                    "failure" => Task.FromException(new IOException("local failure")),
                    "canceled" => Task.FromCanceled(new CancellationToken(canceled: true)),
                    _ => Task.FromException(new TimeoutException("backend timeout"))
                };
            }
        };
        var receipt = await ExecuteAsync(store, CreateRequest(), dispatcher,
            externalCleanupTimeout: TimeSpan.FromSeconds(5), cleanupAdmission: gate);
        Assert.Equal("terminal-owner-verified", receipt.StandardOutput);
        Assert.False(cleanupToken.IsCancellationRequested);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.Single(dispatcher.CleanupIdentities);
        Assert.Empty(dispatcher.DispatchIdentities);
        await AssertExternalCleanupTokenDisposedAsync(cleanupToken);
        await AssertExternalCleanupCapacityAsync(gate, 1);
    }

    private static async Task AssertExternalCleanupCapacityAsync(DurableCleanupAdmissionGate gate, int expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (gate.AvailableSlots != expected) await Task.Delay(10, limit.Token);
        Assert.Equal(expected, gate.AvailableSlots);
    }

    [Fact]
    public async Task ExecuteAsync_SharedExternalCleanupAdmissionBoundsRetainedTasksAcrossExecutors()
    {
        const int capacity = 64;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new ConcurrentBag<CancellationToken>();
        var stores = new ConcurrentBag<RecordingCommandOperationStore>();
        var holders = new ConcurrentBag<TestDurableCommandDispatcher>();
        var measurements = new ConcurrentQueue<MetricSample<long>>();
        using var listener = ListenForMetrics(AgentDiagnostics.CommandExternalCleanupAttemptMetricName, measurements);
        Task<CommandResult>[] executions = [];
        var overflowCalls = 0;
        async Task<CommandResult> ExecuteHolderAsync()
        {
            var store = new RecordingCommandOperationStore
            {
                SeedFactory = (lease, definition) => ReceiptSnapshot(
                    lease, definition, DurableOperationStatus.Verified, SuccessResult("retained-verified"))
            };
            var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
            {
                Cleanup = token => { tokens.Add(token); return release.Task; }
            };
            stores.Add(store);
            holders.Add(dispatcher);
            return await ExecuteAsync(store, CreateRequest(), dispatcher,
                externalCleanupTimeout: TimeSpan.FromMilliseconds(150));
        }
        try
        {
            executions = Enumerable.Range(0, capacity).Select(_ => ExecuteHolderAsync()).ToArray();
            var results = await Task.WhenAll(executions).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(results, result => Assert.Equal("retained-verified", result.StandardOutput));
            Assert.Equal(capacity, tokens.Count);
            Assert.All(holders, holder => { Assert.Empty(holder.DispatchIdentities); Assert.Single(holder.CleanupIdentities); });
            Assert.All(stores, store =>
            {
                Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
                Assert.Equal(0, store.ObserveCount);
                Assert.Equal(0, store.VerifyCount);
            });
            var overflowStore = new RecordingCommandOperationStore
            {
                SeedFactory = (lease, definition) => ReceiptSnapshot(
                    lease, definition, DurableOperationStatus.Verified, SuccessResult("overflow-verified"))
            };
            var overflow = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
            {
                Cleanup = _ => { Interlocked.Increment(ref overflowCalls); return Task.CompletedTask; }
            };
            var receipt = await ExecuteAsync(overflowStore, CreateRequest(), overflow,
                externalCleanupTimeout: TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("overflow-verified", receipt.StandardOutput);
            Assert.Empty(overflow.DispatchIdentities);
            Assert.Empty(overflow.CleanupIdentities);
            Assert.Equal(0, Volatile.Read(ref overflowCalls));
            Assert.Equal(DurableOperationStatus.Verified, overflowStore.Snapshot!.Status);
            Assert.Equal(0, overflowStore.ObserveCount);
            Assert.Equal(0, overflowStore.VerifyCount);
            listener.RecordObservableInstruments();
            Assert.Contains(measurements, sample => sample.Outcome == "failure" && sample.Value == 1 && sample.TagCount == 1);
            Assert.Contains(measurements, sample => sample.Outcome == "timeout" && sample.Value == capacity && sample.TagCount == 1);
            Assert.False(release.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(executions).WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var token in tokens) await AssertExternalCleanupTokenDisposedAsync(token);
        }
        var recoveredCalls = 0;
        var recoveredStore = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => ReceiptSnapshot(
                lease, definition, DurableOperationStatus.Verified, SuccessResult("recovered-verified"))
        };
        var recovered = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = _ => { Interlocked.Increment(ref recoveredCalls); return Task.CompletedTask; }
        };
        Assert.Equal("recovered-verified", (await ExecuteAsync(recoveredStore, CreateRequest(), recovered)).StandardOutput);
        Assert.Equal(1, recoveredCalls);
        Assert.Single(recovered.CleanupIdentities);
        Assert.Empty(recovered.DispatchIdentities);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failure")]
    [InlineData("timeout")]
    public async Task ExecuteAsync_BlockingCleanupMetricCannotHoldReceiptOrTokenDisposal(string outcome)
    {
        var expected = SuccessResult("verified-blocked-cleanup-observer");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken cleanupToken = default;
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = token =>
            {
                cleanupToken = token;
                return outcome switch
                {
                    "completed" => Task.CompletedTask,
                    "failure" => Task.FromException(new IOException("local cleanup failure")),
                    _ => Task.Delay(Timeout.InfiniteTimeSpan, token)
                };
            }
        };
        _ = AgentDiagnostics.Meter;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.CommandExternalCleanupAttemptMetricName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key != "outcome" || !Equals(tag.Value, outcome)) continue;
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
        });
        listener.Start();
        var execution = Task.Run(() => ExecuteAsync(store, CreateRequest(), dispatcher,
            externalCleanupTimeout: TimeSpan.FromMilliseconds(150)));
        // Old Counter blocks execution; ObservableCounter blocks only this explicit collector.
        var collection = Task.Run(listener.RecordObservableInstruments);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(3))));
            Assert.Equal("verified-blocked-cleanup-observer", (await execution).StandardOutput);
            Assert.Empty(dispatcher.DispatchIdentities);
            Assert.Single(dispatcher.CleanupIdentities);
            Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
            Assert.Equal(0, store.ObserveCount);
            Assert.Equal(0, store.VerifyCount);
            await AssertExternalCleanupTokenDisposedAsync(cleanupToken);
            Assert.False(release.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(execution, collection).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ExternalCleanupDeadlineRetainsTokenUntilLateTaskSettles(bool lateFailure)
    {
        var expected = SuccessResult("verified-late-cleanup");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        var captured = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = async token =>
            {
                captured.TrySetResult(token);
                await release.Task;
                try { _ = token.WaitHandle; probe.TrySetResult(null); }
                catch (Exception error) { probe.TrySetResult(error); }
                if (lateFailure) throw new IOException("late backend cleanup failure");
            }
        };
        var execution = Task.Run(() => ExecuteAsync(store, CreateRequest(), dispatcher,
            externalCleanupTimeout: TimeSpan.FromMilliseconds(150)));
        var token = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var result = await execution.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("verified-late-cleanup", result.StandardOutput);
            Assert.Empty(dispatcher.DispatchIdentities);
            Assert.Single(dispatcher.CleanupIdentities);
            Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
            Assert.Equal(0, store.ObserveCount);
            Assert.Equal(0, store.VerifyCount);
            Assert.True(token.IsCancellationRequested);
            Assert.True(token.WaitHandle.WaitOne(0));
            release.TrySetResult();
            Assert.Null(await probe.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await AssertExternalCleanupTokenDisposedAsync(token);
        }
        finally
        {
            release.TrySetResult();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
            await probe.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ExternalCleanupLocalTimeoutIsFailure(bool synchronous)
    {
        var measurements = new ConcurrentQueue<MetricSample<long>>();
        using var listener = ListenForMetrics(AgentDiagnostics.CommandExternalCleanupAttemptMetricName, measurements);
        var expected = SuccessResult("verified-local-timeout");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        CancellationToken cleanupToken = default;
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = token =>
            {
                cleanupToken = token;
                var error = new TimeoutException("backend-local timeout is not the executor deadline");
                if (synchronous) throw error;
                return Task.FromException(error);
            }
        };
        var result = await ExecuteAsync(store, CreateRequest(), dispatcher,
            externalCleanupTimeout: TimeSpan.FromSeconds(5));
        Assert.Equal("verified-local-timeout", result.StandardOutput);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Single(dispatcher.CleanupIdentities);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.False(cleanupToken.IsCancellationRequested);
        listener.RecordObservableInstruments();
        Assert.Contains(measurements, sample => sample.Value == 1 && sample.Outcome == "failure" && sample.TagCount == 1);
        Assert.DoesNotContain(measurements, sample => sample.Outcome == "timeout");
        await AssertExternalCleanupTokenDisposedAsync(cleanupToken);
    }

    private static async Task AssertExternalCleanupTokenDisposedAsync(CancellationToken token)
    {
        var deadline = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(deadline) < TimeSpan.FromSeconds(5))
        {
            try { _ = token.WaitHandle; }
            catch (ObjectDisposedException) { return; }
            await Task.Delay(10);
        }
        Assert.Fail("External cleanup token source was not disposed after both owners settled.");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExecuteAsync_ExternalCleanupDeadlineDoesNotJoinCancellationCallbacks(
        bool cleanupReturnsFirst, bool callbackThrows)
    {
        var measurements = new ConcurrentQueue<MetricSample<long>>();
        using var listener = ListenForMetrics(AgentDiagnostics.CommandExternalCleanupAttemptMetricName, measurements);
        var expected = SuccessResult("verified-callback-isolation");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackProbe = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken cleanupToken = default;
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = async token =>
            {
                cleanupToken = token;
                _ = token.Register(() =>
                {
                    callbackEntered.TrySetResult();
                    try
                    {
                        releaseCallback.Task.GetAwaiter().GetResult();
                        try { _ = token.WaitHandle; callbackProbe.TrySetResult(null); }
                        catch (Exception error) { callbackProbe.TrySetResult(error); }
                        if (callbackThrows) throw new IOException("hostile external cleanup cancellation callback");
                    }
                    finally { callbackExited.TrySetResult(); }
                });
                await releaseCleanup.Task;
                cleanupExited.TrySetResult();
            }
        };
        var execution = Task.Run(() => ExecuteAsync(store, CreateRequest(), dispatcher,
            externalCleanupTimeout: TimeSpan.FromMilliseconds(150)));
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await execution.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("verified-callback-isolation", result.StandardOutput);
            Assert.Empty(dispatcher.DispatchIdentities);
            Assert.Single(dispatcher.CleanupIdentities);
            Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
            Assert.Equal(0, store.ObserveCount);
            Assert.Equal(0, store.VerifyCount);
            Assert.False(callbackExited.Task.IsCompleted);
            Assert.True(cleanupToken.WaitHandle.WaitOne(0));
            if (cleanupReturnsFirst)
            {
                releaseCleanup.TrySetResult();
                await cleanupExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(cleanupToken.WaitHandle.WaitOne(0));
                Assert.False(callbackExited.Task.IsCompleted);
                releaseCallback.TrySetResult();
            }
            else
            {
                releaseCallback.TrySetResult();
                await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(cleanupToken.WaitHandle.WaitOne(0));
                Assert.False(cleanupExited.Task.IsCompleted);
                releaseCleanup.TrySetResult();
            }
            Assert.Null(await callbackProbe.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await AssertExternalCleanupTokenDisposedAsync(cleanupToken);
            listener.RecordObservableInstruments();
            Assert.Single(measurements, sample => sample.Value == 1 && sample.Outcome == "timeout" && sample.TagCount == 1);
            Assert.DoesNotContain(measurements, sample => sample.Outcome is "failure" or "completed");
        }
        finally
        {
            releaseCallback.TrySetResult();
            releaseCleanup.TrySetResult();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
            await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cleanupExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ExternalCleanupLocalCancellationIsFailure(bool synchronous)
    {
        var measurements = new ConcurrentQueue<MetricSample<long>>();
        using var listener = ListenForMetrics(AgentDiagnostics.CommandExternalCleanupAttemptMetricName, measurements);
        var expected = SuccessResult("verified-local-cancellation");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        CancellationToken cleanupToken = default;
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = token =>
            {
                cleanupToken = token;
                var error = new OperationCanceledException("backend-local cancellation", token);
                if (synchronous) throw error;
                return Task.FromException(error);
            }
        };
        var result = await ExecuteAsync(store, CreateRequest(), dispatcher,
            externalCleanupTimeout: TimeSpan.FromSeconds(5));
        Assert.Equal("verified-local-cancellation", result.StandardOutput);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.False(cleanupToken.IsCancellationRequested);
        listener.RecordObservableInstruments();
        Assert.Contains(measurements, sample => sample.Value == 1 && sample.Outcome == "failure");
        Assert.DoesNotContain(measurements, sample => sample.Outcome == "timeout");
        await AssertExternalCleanupTokenDisposedAsync(cleanupToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ExternalCleanupTerminalTaskDisposesToken(bool cleanupFails)
    {
        var expected = SuccessResult("verified-terminal-cleanup");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        CancellationToken cleanupToken = default;
        var dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = token =>
            {
                cleanupToken = token;
                return cleanupFails ? Task.FromException(new IOException("local cleanup failure")) : Task.CompletedTask;
            }
        };
        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);
        Assert.Equal("verified-terminal-cleanup", result.StandardOutput);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.False(cleanupToken.IsCancellationRequested);
        await AssertExternalCleanupTokenDisposedAsync(cleanupToken);
    }

    [Fact]
    public async Task ExecuteAsync_VerifiedReplay_CleanupFailureDoesNotRedispatchOrHideReceipt()
    {
        var cleanupMeasurements = new ConcurrentQueue<MetricSample<long>>();
        using var listener = ListenForMetrics(
            AgentDiagnostics.CommandExternalCleanupAttemptMetricName,
            cleanupMeasurements);
        var expected = SuccessResult("verified-cleanup-failure");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            CleanupException = new IOException("cleanup unavailable")
        };

        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);

        Assert.Equal("verified-cleanup-failure", result.StandardOutput);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Single(dispatcher.CleanupIdentities);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        listener.RecordObservableInstruments();
        Assert.Contains(cleanupMeasurements, measurement =>
            measurement.Value == 1 && measurement.Outcome == "failure" && measurement.TagCount == 1);
    }

    [Fact]
    public async Task ExecuteAsync_VerifiedReplay_HostileCleanupMetricObserverCannotHideReceipt()
    {
        using var listener = CreateThrowingMetricListener(
            AgentDiagnostics.CommandExternalCleanupAttemptMetricName,
            "simulated hostile durable-command external-cleanup metric listener");
        var expected = SuccessResult("verified-hostile-cleanup-observer");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            CleanupException = new IOException("cleanup unavailable")
        };

        var result = await ExecuteAsync(store, CreateRequest(), dispatcher);

        Assert.Throws<AggregateException>(listener.RecordObservableInstruments);
        Assert.Equal("verified-hostile-cleanup-observer", result.StandardOutput);
        Assert.Empty(dispatcher.DispatchIdentities);
        Assert.Single(dispatcher.CleanupIdentities);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_VerifiedReplay_CleanupIgnoringCancellationTimesOutWithoutHidingReceipt()
    {
        var cleanupMeasurements = new ConcurrentQueue<MetricSample<long>>();
        using var listener = ListenForMetrics(
            AgentDiagnostics.CommandExternalCleanupAttemptMetricName,
            cleanupMeasurements);
        var expected = SuccessResult("verified-cleanup-timeout");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = _ => neverCompletes.Task
        };
        var started = Stopwatch.GetTimestamp();

        try
        {
            var result = await ExecuteAsync(
                store,
                CreateRequest(),
                dispatcher,
                externalCleanupTimeout: TimeSpan.FromMilliseconds(150));

            Assert.Equal("verified-cleanup-timeout", result.StandardOutput);
            Assert.Empty(dispatcher.DispatchIdentities);
            Assert.Single(dispatcher.CleanupIdentities);
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2));
            listener.RecordObservableInstruments();
            Assert.Contains(cleanupMeasurements, measurement =>
                measurement.Value == 1 && measurement.Outcome == "timeout" && measurement.TagCount == 1);
        }
        finally
        {
            neverCompletes.TrySetResult();
        }
    }

    [Fact]
    public async Task ExecuteAsync_VerifiedReplay_SynchronouslyBlockingCleanupCannotBlockReceiptReplay()
    {
        var expected = SuccessResult("verified-cleanup-sync-block");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        using var releaseCleanup = new ManualResetEventSlim();
        var dispatcher = new TestDurableCommandDispatcher(
            _ => Task.FromResult(SuccessResult("must-not-dispatch")))
        {
            Cleanup = _ =>
            {
                releaseCleanup.Wait();
                return Task.CompletedTask;
            }
        };
        var started = Stopwatch.GetTimestamp();

        try
        {
            var result = await ExecuteAsync(
                store,
                CreateRequest(),
                dispatcher,
                externalCleanupTimeout: TimeSpan.FromMilliseconds(150));

            Assert.Equal("verified-cleanup-sync-block", result.StandardOutput);
            Assert.Empty(dispatcher.DispatchIdentities);
            Assert.Single(dispatcher.CleanupIdentities);
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2));
        }
        finally
        {
            releaseCleanup.Set();
        }
    }
    [Fact]
    public async Task ExecuteAsync_Prepared_AuthorizesDispatchObservesAndVerifies()
    {
        var expected = SuccessResult("fresh");
        var store = new RecordingCommandOperationStore();
        var dispatchCount = 0;

        var result = await ExecuteAsync(
            store,
            CreateRequest(),
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(expected);
            });

        Assert.Equal("fresh", result.StandardOutput);
        Assert.Equal(1, dispatchCount);
        Assert.Equal(1, store.AuthorizeDispatchCount);
        Assert.Equal(1, store.ObserveCount);
        Assert.Equal(1, store.VerifyCount);
        Assert.Equal(0, store.MarkManualRecoveryCount);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
        Assert.Equal($"command://{store.Snapshot.OperationId:N}", store.LastExternalIdentity);
        Assert.Equal(store.LastObservedReceiptHash, store.LastVerificationHash);
        Assert.Equal(DurableCommandContractVersions.ReceiptSchemaVersion, store.LastObservedReceiptSchemaVersion);
        Assert.Equal("durable-command-node/v5", store.LastDefinition!.NodeHandlerVersion);
        Assert.Equal(5, store.LastDefinition.NodeSchemaVersion);
        Assert.Equal("dotnet-tool-command/v3", store.LastDefinition.HandlerVersion);
    }

    [Fact]
    public async Task ExecuteAsync_ConcurrentExecutorsUnderSameLease_DispatchesExactlyOnceAndSharesReceipt()
    {
        var store = new ConcurrentCommandOperationStore(Lease);
        var dispatchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchCount = 0;

        async Task<CommandResult> RunAsync()
        {
            var leaseAccessor = new AgentExecutionLeaseAccessor();
            using var scope = leaseAccessor.Push(Lease);
            var executor = new DurableCommandExecutor(
                store,
                leaseAccessor,
                StaticEnvironmentFingerprintProvider.Default,
                ToolArtifactIdentity);
            return await executor.ExecuteAsync(
                CreateRequest(),
                new TestDurableCommandDispatcher(async cancellationToken =>
                {
                    Assert.Equal(1, Interlocked.Increment(ref dispatchCount));
                    dispatchStarted.TrySetResult();
                    await releaseDispatch.Task.WaitAsync(cancellationToken);
                    return SuccessResult("shared");
                }),
                CancellationToken.None);
        }

        var first = RunAsync();
        await dispatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = RunAsync();
        await store.DispatchDenied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref dispatchCount));
        Assert.Equal(0, store.MarkManualRecoveryCount);

        releaseDispatch.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.All(results, result => Assert.Equal("shared", result.StandardOutput));
        Assert.Equal(1, dispatchCount);
        Assert.Equal(1, store.DispatchGrantedCount);
        Assert.Equal(1, store.DispatchDeniedCount);
        Assert.Equal(0, store.MarkManualRecoveryCount);
        Assert.Equal(DurableOperationStatus.Verified, store.CurrentSnapshot.Status);
    }

    [Fact]
    public async Task ExecuteAsync_TakeoverOfInFlightDispatch_DoesNotRedispatchAndMarksUnknownOutcome()
    {
        var takeoverLease = Lease with
        {
            LeaseOwner = "unit-test-worker-takeover",
            FencingToken = Lease.FencingToken + 1
        };
        var store = new ConcurrentCommandOperationStore(Lease);
        var dispatchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchCount = 0;

        async Task<CommandResult> RunAsync(
            AgentJournalExecutionLease lease,
            Func<CancellationToken, Task<CommandResult>> dispatch)
        {
            var leaseAccessor = new AgentExecutionLeaseAccessor();
            using var scope = leaseAccessor.Push(lease);
            var executor = new DurableCommandExecutor(
                store,
                leaseAccessor,
                StaticEnvironmentFingerprintProvider.Default,
                ToolArtifactIdentity);
            return await executor.ExecuteAsync(
                CreateRequest(),
                new TestDurableCommandDispatcher(dispatch),
                CancellationToken.None);
        }

        var original = RunAsync(
            Lease,
            async cancellationToken =>
            {
                Assert.Equal(1, Interlocked.Increment(ref dispatchCount));
                dispatchStarted.TrySetResult();
                await releaseDispatch.Task.WaitAsync(cancellationToken);
                return SuccessResult("original-result");
            });
        await dispatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.TakeOver(takeoverLease);

        var takeover = RunAsync(
            takeoverLease,
            _ =>
            {
                Interlocked.Increment(ref dispatchCount);
                return Task.FromResult(SuccessResult("must-not-dispatch"));
            });
        var takeoverError = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => takeover);

        Assert.Contains("manual recovery", takeoverError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, dispatchCount);
        Assert.Equal(1, store.DispatchGrantedCount);
        Assert.Equal(1, store.DispatchDeniedCount);
        Assert.Equal(1, store.MarkManualRecoveryCount);
        Assert.Equal(DurableOperationStatus.ManualRecovery, store.CurrentSnapshot.Status);

        releaseDispatch.SetResult();
        var originalError = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => original);
        Assert.IsType<DurableOperationLeaseRejectedException>(originalError.InnerException);
        Assert.Equal(1, dispatchCount);
    }

    [Fact]
    public async Task ExecuteAsync_NonZeroExitCode_IsVerifiedAndRestoredWithoutSecondDispatch()
    {
        var failedResult = new CommandResult
        {
            Status = CommandExecutionStatus.Failed,
            FileName = "dotnet",
            Arguments = "test failing.csproj --no-build",
            ExitCode = 17,
            StandardOutput = "partial output",
            StandardError = "tests failed",
            Duration = TimeSpan.FromSeconds(2),
            TotalTests = 4,
            PassedTests = 3,
            FailedTests = 1,
            SkippedTests = 0
        };
        var store = new RecordingCommandOperationStore();
        var dispatchCount = 0;
        var request = CreateRequest();

        var first = await ExecuteAsync(
            store,
            request,
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(failedResult);
            });
        var second = await ExecuteAsync(
            store,
            request,
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("must not execute"));
            });

        Assert.Equal(CommandExecutionStatus.Failed, first.Status);
        Assert.Equal(17, first.ExitCode);
        Assert.Equal(CommandExecutionStatus.Failed, second.Status);
        Assert.Equal(17, second.ExitCode);
        Assert.Equal("tests failed", second.StandardError);
        Assert.Equal(1, dispatchCount);
        Assert.Equal(1, store.AuthorizeDispatchCount);
        Assert.Equal(1, store.ObserveCount);
        Assert.Equal(1, store.VerifyCount);
        Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_ObserveCheckpointFailure_ThrowsUnknownDispatchAndDoesNotVerify()
    {
        var store = new RecordingCommandOperationStore
        {
            ObserveException = new IOException("journal unavailable")
        };
        var dispatchCount = 0;

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() =>
            ExecuteAsync(
                store,
                CreateRequest(),
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("completed externally"));
                }));

        Assert.Contains("checkpoint failed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<IOException>(error.InnerException);
        Assert.Equal(1, dispatchCount);
        Assert.Equal(1, store.AuthorizeDispatchCount);
        Assert.Equal(1, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        Assert.Equal(DurableOperationStatus.Dispatched, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_WorkspaceGenerationDriftCannotRestoreVerifiedReceipt()
    {
        var store = new RecordingCommandOperationStore();
        var firstRequest = CreateRequest();
        var changedGeneration = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var changedRequest = firstRequest with
        {
            Context = new DurableOperationContext(
                firstRequest.Context.NodeKey,
                firstRequest.Context.ActionKey,
                firstRequest.Context.WorkingDirectoryIdentity,
                WorkspaceId,
                changedGeneration)
        };
        var dispatchCount = 0;

        await ExecuteAsync(
            store,
            firstRequest,
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("first"));
            });
        var originalDefinition = store.LastDefinition!;

        var error = await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            ExecuteAsync(
                store,
                changedRequest,
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("must-not-dispatch"));
                }));

        Assert.Contains("input", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, dispatchCount);
        Assert.NotEqual(originalDefinition.OperationId, store.LastDefinition!.OperationId);
        Assert.NotEqual(originalDefinition.InputHash, store.LastDefinition.InputHash);
        Assert.NotEqual(originalDefinition.NodeInputHash, store.LastDefinition.NodeInputHash);
    }

    [Fact]
    public async Task ExecuteAsync_ReceiptHashDrift_IsRejectedWithoutDispatch()
    {
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
            {
                var seeded = ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, SuccessResult("cached"));
                var mismatchedHash = seeded.ReceiptHash == new string('0', 64)
                    ? new string('1', 64)
                    : new string('0', 64);
                return seeded with { ReceiptHash = mismatchedHash };
            }
        };
        var dispatchCount = 0;

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            ExecuteAsync(
                store,
                CreateRequest(),
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("unexpected"));
                }));

        Assert.Contains("hash", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, dispatchCount);
        Assert.Equal(0, store.VerifyCount);
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("input")]
    [InlineData("workspace")]
    [InlineData("generation")]
    public async Task ExecuteAsync_ReceiptIdentityDrift_IsRejectedWithoutDispatch(string drift)
    {
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
            {
                var operationId = drift == "operation" ? Guid.NewGuid() : definition.OperationId;
                var inputHash = drift == "input" ? new string('f', 64) : definition.InputHash;
                var receiptJson = CreateReceiptJson(
                    definition,
                    SuccessResult("cached"),
                    operationId: operationId,
                    inputHash: inputHash,
                    workspaceId: drift == "workspace" ? Guid.NewGuid() : null,
                    workspaceGeneration: drift == "generation" ? Guid.NewGuid() : null);
                return Snapshot(
                    lease,
                    definition,
                    DurableOperationStatus.Verified,
                    receiptJson,
                    ComputeSha256(receiptJson),
                    DurableCommandContractVersions.ReceiptSchemaVersion);
            }
        };
        var dispatchCount = 0;

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            ExecuteAsync(
                store,
                CreateRequest(),
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("unexpected"));
                }));

        Assert.Contains("identity or schema", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, dispatchCount);
    }

    [Fact]
    public async Task ExecuteAsync_ReceiptSchemaDrift_IsRejectedWithoutDispatch()
    {
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
            {
                var receiptJson = CreateReceiptJson(definition, SuccessResult("cached"), schemaVersion: 1);
                return Snapshot(
                    lease,
                    definition,
                    DurableOperationStatus.Verified,
                    receiptJson,
                    ComputeSha256(receiptJson),
                    DurableCommandContractVersions.ReceiptSchemaVersion);
            }
        };
        var dispatchCount = 0;

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            ExecuteAsync(
                store,
                CreateRequest(),
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("unexpected"));
                }));

        Assert.Contains("identity or schema", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, dispatchCount);
    }

    [Fact]
    public async Task ExecuteAsync_OversizedReceipt_FailsClosedAndMarksManualRecovery()
    {
        var store = new RecordingCommandOperationStore();
        var oversized = SuccessResult(new string('x', DurableOperationPayloadLimits.MaximumReceiptCharacters));
        var dispatchCount = 0;

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() =>
            ExecuteAsync(
                store,
                CreateRequest(),
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(oversized);
                }));

        Assert.Contains("larger than", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, dispatchCount);
        Assert.Equal(1, store.AuthorizeDispatchCount);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        Assert.Equal(1, store.MarkManualRecoveryCount);
        Assert.Equal("command_result_too_large", store.LastErrorCode);
        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_CommandEnvironmentOrderDoesNotChangeFrozenInputOrExposeValues()
    {
        const string firstSecret = "first-production-secret";
        const string secondSecret = "second-production-secret";
        var firstRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with
            {
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["TOKEN_B"] = secondSecret,
                    ["TOKEN_A"] = firstSecret
                }
            }
        };
        var secondRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with
            {
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["TOKEN_A"] = firstSecret,
                    ["TOKEN_B"] = secondSecret
                }
            }
        };
        var firstStore = new RecordingCommandOperationStore();
        var secondStore = new RecordingCommandOperationStore();

        await ExecuteAsync(firstStore, firstRequest, _ => Task.FromResult(SuccessResult("first")));
        await ExecuteAsync(secondStore, secondRequest, _ => Task.FromResult(SuccessResult("second")));

        Assert.Equal(firstStore.LastDefinition!.InputHash, secondStore.LastDefinition!.InputHash);
        Assert.Equal(firstStore.LastDefinition.OperationId, secondStore.LastDefinition.OperationId);
        Assert.DoesNotContain(firstSecret, firstStore.LastDefinition.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secondSecret, firstStore.LastDefinition.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_InheritedEnvironmentResetChangesFrozenActionIdentityOnly()
    {
        var inheritedStore = new RecordingCommandOperationStore();
        var clearedStore = new RecordingCommandOperationStore();
        var inherited = CreateRequest();
        var cleared = CreateRequest() with
        {
            Command = CreateRequest().Command with { ClearInheritedEnvironment = true }
        };

        await ExecuteAsync(inheritedStore, inherited, _ => Task.FromResult(SuccessResult("inherited")));
        await ExecuteAsync(clearedStore, cleared, _ => Task.FromResult(SuccessResult("cleared")));

        Assert.NotEqual(inheritedStore.LastDefinition!.InputHash, clearedStore.LastDefinition!.InputHash);
        Assert.Equal(inheritedStore.LastDefinition.NodeInputHash, clearedStore.LastDefinition.NodeInputHash);
        Assert.NotEqual(inheritedStore.LastDefinition.OperationId, clearedStore.LastDefinition.OperationId);
    }

    [Fact]
    public async Task ExecuteAsync_CommandEnvironmentValueChangeCausesConflictWithoutLeakingValues()
    {
        const string firstSecret = "first-command-secret-63f4";
        const string secondSecret = "second-command-secret-9a21";
        var firstRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with
            {
                EnvironmentVariables = new Dictionary<string, string?> { ["TOKEN"] = firstSecret }
            }
        };
        var changedRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with
            {
                EnvironmentVariables = new Dictionary<string, string?> { ["TOKEN"] = secondSecret }
            }
        };
        var store = new RecordingCommandOperationStore();
        var dispatchCount = 0;

        await ExecuteAsync(
            store,
            firstRequest,
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("first"));
            });
        var originalDefinition = store.LastDefinition!;

        var error = await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            ExecuteAsync(
                store,
                changedRequest,
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("unexpected"));
                }));

        Assert.Equal(1, dispatchCount);
        Assert.NotEqual(originalDefinition.InputHash, store.LastDefinition!.InputHash);
        Assert.NotEqual(originalDefinition.OperationId, store.LastDefinition.OperationId);
        Assert.DoesNotContain(firstSecret, originalDefinition.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secondSecret, store.LastDefinition.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(firstSecret, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secondSecret, error.ToString(), StringComparison.Ordinal);
    }


    [Fact]
    public async Task DependencyInjection_ConfiguredDefaultTimeoutParticipatesInDurableIdentity()
    {
        var store = new RecordingCommandOperationStore();
        var request = CreateRequest() with
        {
            Command = CreateRequest().Command with
            {
                WorkingDirectory = Directory.GetCurrentDirectory(),
                Timeout = null,
                EnvironmentVariables = null
            }
        };
        var dispatchCount = 0;

        await using (var firstProvider = CreateProvider(41, store))
        {
            var accessor = firstProvider.GetRequiredService<IAgentExecutionLeaseAccessor>();
            using var lease = accessor.Push(Lease);
            var executor = firstProvider.GetRequiredService<IDurableCommandExecutor>();
            await executor.ExecuteAsync(
                request,
                new TestDurableCommandDispatcher(_ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("first"));
                }),
                CancellationToken.None);
        }

        var originalDefinition = store.LastDefinition!;
        await using (var changedProvider = CreateProvider(42, store))
        {
            var accessor = changedProvider.GetRequiredService<IAgentExecutionLeaseAccessor>();
            using var lease = accessor.Push(Lease);
            var executor = changedProvider.GetRequiredService<IDurableCommandExecutor>();

            var error = await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
                executor.ExecuteAsync(
                    request,
                    new TestDurableCommandDispatcher(_ =>
                    {
                        dispatchCount++;
                        return Task.FromResult(SuccessResult("unexpected"));
                    }),
                    CancellationToken.None));

            Assert.Contains("input", error.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(1, dispatchCount);
        Assert.NotEqual(originalDefinition.InputHash, store.LastDefinition!.InputHash);
        Assert.NotEqual(originalDefinition.OperationId, store.LastDefinition.OperationId);

        static ServiceProvider CreateProvider(int timeoutSeconds, IDurableOperationStore store)
        {
            var configuration = new ConfigurationBuilder()
                .AddValidAgentSecurityDefaults()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Agent:CommandTimeoutSeconds"] = timeoutSeconds.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["AgentSecurity:AllowedWorkspaceRoots:0"] = Directory.GetCurrentDirectory()
                })
                .Build();
            var services = new ServiceCollection();
            services.AddSingleton(ToolArtifactIdentity);
            services.AddCodingAgent(configuration, runsWorker: false);
            services.Replace(ServiceDescriptor.Singleton(store));
            return services.BuildServiceProvider();
        }
    }

    [Fact]
    public async Task ExecuteAsync_ExecutionEnvironmentChangeCausesDeterminismConflict()
    {
        var store = new RecordingCommandOperationStore();
        var firstEnvironment = new StaticEnvironmentFingerprintProvider(
            new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                "docker",
                new string('b', 64)));
        var changedEnvironment = new StaticEnvironmentFingerprintProvider(
            new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                "docker",
                new string('c', 64)));
        var dispatchCount = 0;

        await ExecuteAsync(
            store,
            CreateRequest(),
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("first"));
            },
            firstEnvironment);
        var originalDefinition = store.LastDefinition!;

        var error = await Assert.ThrowsAsync<DurableOperationDeterminismException>(() =>
            ExecuteAsync(
                store,
                CreateRequest(),
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("unexpected"));
                },
                changedEnvironment));

        Assert.Contains("input", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, dispatchCount);
        Assert.NotEqual(originalDefinition.InputHash, store.LastDefinition!.InputHash);
        Assert.NotEqual(originalDefinition.OperationId, store.LastDefinition.OperationId);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidExecutionEnvironmentFingerprintFailsClosedBeforeJournalOrDispatch()
    {
        var invalidFingerprints = new[]
        {
            new CommandExecutionEnvironmentFingerprint(0, "host", new string('b', 64)),
            new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                "invalid",
                new string('b', 64)),
            new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                "host",
                "not-a-sha256")
        };

        foreach (var fingerprint in invalidFingerprints)
        {
            var store = new RecordingCommandOperationStore();
            var dispatchCount = 0;

            await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                ExecuteAsync(
                    store,
                    CreateRequest(),
                    _ =>
                    {
                        dispatchCount++;
                        return Task.FromResult(SuccessResult("unexpected"));
                    },
                    new StaticEnvironmentFingerprintProvider(fingerprint)));

            Assert.Equal(0, store.GetOrPrepareCount);
            Assert.Equal(0, dispatchCount);
        }
    }

    [Fact]
    public async Task ExecuteAsync_OversizedOrIllegalCommandEnvironmentFailsClosedWithoutLeakingValues()
    {
        var oversized = "sensitive-" + new string(
            'x',
            CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentValueCharacters);
        var oversizedRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with
            {
                EnvironmentVariables = new Dictionary<string, string?> { ["TOKEN"] = oversized }
            }
        };
        var illegalRequest = CreateRequest() with
        {
            Command = CreateRequest().Command with
            {
                EnvironmentVariables = new Dictionary<string, string?> { ["TOKEN"] = "secret\nvalue" }
            }
        };
        var store = new RecordingCommandOperationStore();
        var dispatchCount = 0;

        var oversizedError = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            ExecuteAsync(
                store,
                oversizedRequest,
                _ =>
                {
                    dispatchCount++;
                    return Task.FromResult(SuccessResult("unexpected"));
                }));
        var illegalError = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            ExecuteAsync(
                store,
                illegalRequest,
                _ => Task.FromResult(SuccessResult("unexpected"))));

        Assert.DoesNotContain(oversized, oversizedError.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret\nvalue", illegalError.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, store.GetOrPrepareCount);
        Assert.Equal(0, dispatchCount);
    }
    [Fact]
    public async Task ExecuteAsync_OversizedCommandArgumentsFailBeforeJournalOrDispatch()
    {
        var request = CreateRequest() with
        {
            Command = CreateRequest().Command with
            {
                Arguments = Enumerable.Repeat(
                    "a",
                    CommandArgumentPolicy.MaximumArgumentCount + 1).ToArray()
            }
        };
        var store = new RecordingCommandOperationStore();
        var dispatchCount = 0;

        await Assert.ThrowsAsync<ArgumentException>(() => ExecuteAsync(
            store,
            request,
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("unexpected"));
            }));

        Assert.Equal(0, store.GetOrPrepareCount);
        Assert.Equal(0, dispatchCount);
    }

    [Fact]
    public async Task ExecuteAsync_OversizedResultArgumentsAreRejectedBeforeReceiptSerialization()
    {
        var store = new RecordingCommandOperationStore();
        var result = SuccessResult(new string('\uD800', 1));
        result.Arguments = new string(
            'a',
            CommandArgumentPolicy.MaximumFormattedArgumentCharacters + 1);
        var dispatchCount = 0;

        var error = await Assert.ThrowsAsync<DurableOperationUnknownDispatchException>(() => ExecuteAsync(
            store,
            CreateRequest(),
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(result);
            }));

        Assert.Contains("production boundary", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, dispatchCount);
        Assert.Equal(0, store.ObserveCount);
        Assert.Equal(0, store.VerifyCount);
        Assert.Equal(1, store.MarkManualRecoveryCount);
        Assert.Equal("command_arguments_policy_rejected", store.LastErrorCode);
        Assert.Equal(DurableOperationStatus.ManualRecovery, store.Snapshot!.Status);
    }

    [Fact]
    public async Task ExecuteAsync_OversizedReceiptArgumentsFailIntegrityValidationBeforeVerification()
    {
        var expected = SuccessResult("cached");
        expected.Arguments = new string(
            'a',
            CommandArgumentPolicy.MaximumFormattedArgumentCharacters + 1);
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) =>
                ReceiptSnapshot(lease, definition, DurableOperationStatus.Observed, expected)
        };
        var dispatchCount = 0;

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => ExecuteAsync(
            store,
            CreateRequest(),
            _ =>
            {
                dispatchCount++;
                return Task.FromResult(SuccessResult("unexpected"));
            }));

        Assert.Equal(0, dispatchCount);
        Assert.Equal(0, store.VerifyCount);
    }

    private static Task<CommandResult> ExecuteAsync(
        IDurableOperationStore store,
        DurableCommandRequest request,
        Func<CancellationToken, Task<CommandResult>> dispatch,
        ICommandExecutionEnvironmentFingerprintProvider? environmentFingerprintProvider = null) =>
        ExecuteAsync(
            store,
            request,
            new TestDurableCommandDispatcher(dispatch),
            environmentFingerprintProvider);

    private static async Task<CommandResult> ExecuteAsync(
        IDurableOperationStore store,
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        ICommandExecutionEnvironmentFingerprintProvider? environmentFingerprintProvider = null,
        TimeSpan? externalCleanupTimeout = null,
        DurableCleanupAdmissionGate? cleanupAdmission = null)
    {
        var leaseAccessor = new AgentExecutionLeaseAccessor();
        using var scope = leaseAccessor.Push(Lease);
        var executor = new DurableCommandExecutor(
            store,
            leaseAccessor,
            environmentFingerprintProvider ?? StaticEnvironmentFingerprintProvider.Default,
            externalCleanupTimeout ?? TimeSpan.FromSeconds(20),
            ToolArtifactIdentity,
            cleanupAdmission);
        try { return await executor.ExecuteAsync(request, dispatcher, CancellationToken.None); }
        finally { await AwaitReconciliationPublicationAsync(); }
    }

    private static DurableCommandRequest CreateRequest() => new(
        new DurableOperationContext(
            "validation/isolated/pass/0",
            "test",
            "isolated-workspace",
            WorkspaceId,
            WorkspaceGeneration),
        new ShellCommand(
            "dotnet",
            ["test", "tests/Agent.Tests/Agent.Tests.csproj", "--nologo"],
            "C:\\workspace",
            TimeSpan.FromMinutes(5),
            new Dictionary<string, string?> { ["DOTNET_NOLOGO"] = "1" }),
        new string('a', 64),
        DurableReplayClass.Never,
        "dotnet-tool-command/v3");

    private static MeterListener ListenForMetrics(
        string longInstrumentName,
        ConcurrentQueue<MetricSample<long>> longMeasurements,
        string? doubleInstrumentName = null,
        ConcurrentQueue<MetricSample<double>>? doubleMeasurements = null)
    {
        _ = AgentDiagnostics.Meter;
        var previousTotals = new Dictionary<string, long>(StringComparer.Ordinal);
        var collectingBaseline = true;
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                (string.Equals(instrument.Name, longInstrumentName, StringComparison.Ordinal) ||
                 string.Equals(instrument.Name, doubleInstrumentName, StringComparison.Ordinal)))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!instrument.IsObservable)
            {
                longMeasurements.Enqueue(CreateMetricSample(value, tags));
                return;
            }
            var sample = CreateMetricSample(value, tags);
            previousTotals.TryGetValue(sample.Outcome!, out var previous);
            previousTotals[sample.Outcome!] = value;
            if (!collectingBaseline && value != previous)
                longMeasurements.Enqueue(CreateMetricSample(value - previous, tags));
        });
        if (doubleMeasurements is not null)
        {
            listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
                doubleMeasurements.Enqueue(CreateMetricSample(value, tags)));
        }
        listener.Start();
        listener.RecordObservableInstruments();
        collectingBaseline = false;
        return listener;
    }

    private static MeterListener CreateThrowingMetricListener(
        string metricName,
        string message)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(instrument.Name, metricName, StringComparison.Ordinal))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException(message));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException(message));
        listener.Start();
        return listener;
    }

    private static MetricSample<T> CreateMetricSample<T>(
        T value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
        where T : struct
    {
        string? outcome = null;
        var tagCount = 0;
        foreach (var tag in tags)
        {
            tagCount++;
            if (string.Equals(tag.Key, "outcome", StringComparison.Ordinal))
                outcome = tag.Value as string;
        }

        return new MetricSample<T>(value, outcome, tagCount);
    }

    private readonly record struct MetricSample<T>(T Value, string? Outcome, int TagCount)
        where T : struct;

    private static CommandDispatchReconciliation Completed(CommandResult result) => new()
    {
        Status = CommandDispatchReconciliationStatus.Completed,
        Result = result
    };

    private static CommandDispatchReconciliation Reconciliation(
        CommandDispatchReconciliationStatus status,
        string errorCode) => new()
        {
            Status = status,
            ErrorCode = errorCode
        };

    private static CommandResult SuccessResult(string output) => new()
    {
        Status = CommandExecutionStatus.Succeeded,
        FileName = "dotnet",
        Arguments = "test tests/Agent.Tests/Agent.Tests.csproj --nologo",
        ExitCode = 0,
        StandardOutput = output,
        StandardError = string.Empty,
        Duration = TimeSpan.FromMilliseconds(125),
        TotalTests = 3,
        PassedTests = 3,
        FailedTests = 0,
        SkippedTests = 0
    };

    private static DurableOperationSnapshot ReceiptSnapshot(
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        DurableOperationStatus status,
        CommandResult result)
    {
        var receiptJson = CreateReceiptJson(definition, result);
        return Snapshot(
            lease,
            definition,
            status,
            receiptJson,
            ComputeSha256(receiptJson),
            definition.ReceiptSchemaVersion);
    }

    private static string CreateReceiptJson(
        DurableOperationDefinition definition,
        CommandResult result,
        short schemaVersion = DurableCommandContractVersions.ReceiptSchemaVersion,
        Guid? operationId = null,
        string? inputHash = null,
        Guid? workspaceId = null,
        Guid? workspaceGeneration = null) =>
        CanonicalJsonV1.Serialize(new
        {
            SchemaVersion = schemaVersion,
            OperationId = operationId ?? definition.OperationId,
            InputHash = inputHash ?? definition.InputHash,
            WorkspaceId = workspaceId ?? WorkspaceId,
            WorkspaceGeneration = workspaceGeneration ?? WorkspaceGeneration,
            Status = (int)result.Status,
            result.FileName,
            result.Arguments,
            result.ExitCode,
            result.StandardOutput,
            result.StandardError,
            DurationTicks = result.Duration.Ticks,
            result.TotalTests,
            result.PassedTests,
            result.FailedTests,
            result.SkippedTests
        });

    private static DurableOperationSnapshot Snapshot(
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        DurableOperationStatus status,
        string? receiptJson = null,
        string? receiptHash = null,
        short? receiptSchemaVersion = null) =>
        new(
            definition.OperationId,
            lease.RunAttemptId,
            definition.NodeExecutionId,
            definition.NodeKey,
            definition.ActionKey,
            definition.InputHash,
            status,
            definition.ReplayClass,
            status == DurableOperationStatus.Prepared ? 0 : 1,
            status == DurableOperationStatus.Prepared ? null : $"command://{definition.OperationId:N}",
            receiptJson,
            receiptHash,
            receiptSchemaVersion,
            null,
            null,
            null);

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class ConcurrentCommandOperationStore(AgentJournalExecutionLease initialLease)
        : IDurableOperationStore
    {
        private readonly object sync = new();
        private AgentJournalExecutionLease activeLease = initialLease;
        private AgentJournalExecutionLease? dispatchLease;
        private DurableOperationDefinition? definition;
        private DurableOperationSnapshot? snapshot;

        public bool IsDurable => true;
        public TaskCompletionSource DispatchDenied { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int DispatchGrantedCount { get; private set; }
        public int DispatchDeniedCount { get; private set; }
        public int MarkManualRecoveryCount { get; private set; }
        public DurableOperationSnapshot CurrentSnapshot
        {
            get
            {
                lock (sync)
                    return snapshot ?? throw new InvalidOperationException("No command operation has been prepared.");
            }
        }

        public void TakeOver(AgentJournalExecutionLease lease)
        {
            lock (sync)
            {
                if (lease.JobId != activeLease.JobId ||
                    lease.RunId != activeLease.RunId ||
                    lease.RunAttemptId != activeLease.RunAttemptId ||
                    lease.AttemptNo != activeLease.AttemptNo ||
                    lease.FencingToken <= activeLease.FencingToken)
                {
                    throw new InvalidOperationException("Takeover lease must fence the current command lease.");
                }

                activeLease = lease;
            }
        }

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition requestedDefinition,
            CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateLease(lease);
                if (definition is not null && definition != requestedDefinition)
                    throw new DurableOperationDeterminismException("Command definition changed during concurrent execution.");
                definition ??= requestedDefinition;
                snapshot ??= DurableCommandExecutorTests.Snapshot(
                    lease,
                    requestedDefinition,
                    DurableOperationStatus.Prepared);
                return Task.FromResult(snapshot);
            }
        }

        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string externalIdentity,
            CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default)
        {
            lock (sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateLease(lease);
                EnsureOperation(operationId);
                if (snapshot!.Status == DurableOperationStatus.Prepared)
                {
                    dispatchLease = lease;
                    snapshot = snapshot with
                    {
                        Status = DurableOperationStatus.Dispatched,
                        DispatchCount = 1,
                        ExternalIdentity = externalIdentity
                    };
                    DispatchGrantedCount++;
                    return Task.FromResult(new DurableDispatchAuthorization(snapshot, true, true));
                }

                if (snapshot.DispatchCount != 1 ||
                    !string.Equals(snapshot.ExternalIdentity, externalIdentity, StringComparison.Ordinal))
                {
                    throw new DurableOperationDeterminismException(
                        "Concurrent authorization used a different external command identity.");
                }

                var ownedByCurrentLease = dispatchLease is not null &&
                    dispatchLease.FencingToken == lease.FencingToken &&
                    string.Equals(dispatchLease.LeaseOwner, lease.LeaseOwner, StringComparison.Ordinal);
                DispatchDeniedCount++;
                DispatchDenied.TrySetResult();
                return Task.FromResult(new DurableDispatchAuthorization(
                    snapshot,
                    false,
                    ownedByCurrentLease));
            }
        }

        public Task<DurableOperationSnapshot> ObserveAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string observationType,
            string receiptJson,
            string receiptHash,
            short receiptSchemaVersion,
            CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateLease(lease);
                EnsureOperation(operationId);
                if (snapshot!.Status != DurableOperationStatus.Dispatched)
                    throw new DurableOperationIntegrityException(
                        $"Cannot observe command operation from {snapshot.Status}.");
                snapshot = snapshot with
                {
                    Status = DurableOperationStatus.Observed,
                    ReceiptJson = receiptJson,
                    ReceiptHash = receiptHash,
                    ReceiptSchemaVersion = receiptSchemaVersion
                };
                return Task.FromResult(snapshot);
            }
        }

        public Task<DurableOperationSnapshot> VerifyAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string verificationHash,
            CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateLease(lease);
                EnsureOperation(operationId);
                if (snapshot!.Status == DurableOperationStatus.Verified)
                {
                    if (!string.Equals(snapshot.ReceiptHash, verificationHash, StringComparison.OrdinalIgnoreCase))
                        throw new DurableOperationDeterminismException("Verification hash changed.");
                    return Task.FromResult(snapshot);
                }
                if (snapshot.Status != DurableOperationStatus.Observed)
                    throw new DurableOperationIntegrityException(
                        $"Cannot verify command operation from {snapshot.Status}.");
                snapshot = snapshot with { Status = DurableOperationStatus.Verified };
                return Task.FromResult(snapshot);
            }
        }

        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateLease(lease);
                EnsureOperation(operationId);
                if (snapshot!.Status != DurableOperationStatus.Dispatched)
                    throw new DurableOperationIntegrityException(
                        $"Cannot mark command operation for manual recovery from {snapshot.Status}.");
                MarkManualRecoveryCount++;
                snapshot = snapshot with
                {
                    Status = DurableOperationStatus.ManualRecovery,
                    FailureClass = failureClass,
                    ErrorCode = errorCode,
                    RetryDisposition = "manual_recovery"
                };
                return Task.FromResult(snapshot);
            }
        }

        private void ValidateLease(AgentJournalExecutionLease lease)
        {
            if (lease.JobId != activeLease.JobId ||
                lease.RunId != activeLease.RunId ||
                lease.RunAttemptId != activeLease.RunAttemptId ||
                lease.AttemptNo != activeLease.AttemptNo ||
                lease.FencingToken != activeLease.FencingToken ||
                !string.Equals(lease.LeaseOwner, activeLease.LeaseOwner, StringComparison.Ordinal))
            {
                throw new DurableOperationLeaseRejectedException("The command execution lease is stale.");
            }
        }

        private void EnsureOperation(Guid operationId)
        {
            if (snapshot is null || snapshot.OperationId != operationId)
                throw new DurableOperationIntegrityException("The durable command operation does not exist.");
        }
    }

    private sealed class RecordingCommandOperationStore : IDurableOperationStore
    {
        public bool IsDurable => true;
        public Func<AgentJournalExecutionLease, DurableOperationDefinition, DurableOperationSnapshot>? SeedFactory { get; init; }
        public Exception? ObserveException { get; init; }
        public bool ExistingDispatchOwnedByCurrentLease { get; init; }
        public DurableOperationSnapshot? Snapshot { get; private set; }
        public DurableOperationDefinition? LastDefinition { get; private set; }
        public int GetOrPrepareCount { get; private set; }
        public int AuthorizeDispatchCount { get; private set; }
        public int ObserveCount { get; private set; }
        public int VerifyCount { get; private set; }
        public int MarkManualRecoveryCount { get; private set; }
        public string? LastExternalIdentity { get; private set; }
        public string? LastObservedReceiptHash { get; private set; }
        public short? LastObservedReceiptSchemaVersion { get; private set; }
        public string? LastVerificationHash { get; private set; }
        public string? LastFailureClass { get; private set; }
        public string? LastErrorCode { get; private set; }

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(
            AgentJournalExecutionLease lease,
            DurableOperationDefinition definition,
            CancellationToken cancellationToken = default)
        {
            GetOrPrepareCount++;
            LastDefinition = definition;
            if (Snapshot is not null &&
                Snapshot.NodeExecutionId == definition.NodeExecutionId &&
                string.Equals(Snapshot.ActionKey, definition.ActionKey, StringComparison.Ordinal) &&
                (!string.Equals(Snapshot.InputHash, definition.InputHash, StringComparison.OrdinalIgnoreCase) ||
                 Snapshot.OperationId != definition.OperationId))
            {
                return Task.FromException<DurableOperationSnapshot>(
                    new DurableOperationDeterminismException(
                        "Command operation input changed for an existing logical action."));
            }

            Snapshot ??= SeedFactory?.Invoke(lease, definition) ??
                         DurableCommandExecutorTests.Snapshot(lease, definition, DurableOperationStatus.Prepared);
            return Task.FromResult(Snapshot);
        }

        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string externalIdentity,
            CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default)
        {
            AuthorizeDispatchCount++;
            LastExternalIdentity = externalIdentity;
            EnsureOperation(operationId);
            var dispatchGranted = Snapshot!.Status == DurableOperationStatus.Prepared;
            if (dispatchGranted)
            {
                Snapshot = Snapshot with
                {
                    Status = DurableOperationStatus.Dispatched,
                    DispatchCount = 1,
                    ExternalIdentity = externalIdentity
                };
            }

            return Task.FromResult(new DurableDispatchAuthorization(
                Snapshot,
                dispatchGranted,
                dispatchGranted || ExistingDispatchOwnedByCurrentLease));
        }

        public Task<DurableOperationSnapshot> ObserveAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string observationType,
            string receiptJson,
            string receiptHash,
            short receiptSchemaVersion,
            CancellationToken cancellationToken = default)
        {
            ObserveCount++;
            EnsureOperation(operationId);
            if (ObserveException is not null)
                return Task.FromException<DurableOperationSnapshot>(ObserveException);

            LastObservedReceiptHash = receiptHash;
            LastObservedReceiptSchemaVersion = receiptSchemaVersion;
            Snapshot = Snapshot! with
            {
                Status = DurableOperationStatus.Observed,
                ReceiptJson = receiptJson,
                ReceiptHash = receiptHash,
                ReceiptSchemaVersion = receiptSchemaVersion
            };
            return Task.FromResult(Snapshot);
        }

        public Task<DurableOperationSnapshot> VerifyAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string verificationHash,
            CancellationToken cancellationToken = default)
        {
            VerifyCount++;
            EnsureOperation(operationId);
            LastVerificationHash = verificationHash;
            Snapshot = Snapshot! with { Status = DurableOperationStatus.Verified };
            return Task.FromResult(Snapshot);
        }

        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            Guid operationId,
            string failureClass,
            string errorCode,
            CancellationToken cancellationToken = default)
        {
            MarkManualRecoveryCount++;
            EnsureOperation(operationId);
            LastFailureClass = failureClass;
            LastErrorCode = errorCode;
            Snapshot = Snapshot! with
            {
                Status = DurableOperationStatus.ManualRecovery,
                FailureClass = failureClass,
                ErrorCode = errorCode,
                RetryDisposition = "manual"
            };
            return Task.FromResult(Snapshot);
        }

        private void EnsureOperation(Guid operationId)
        {
            Assert.NotNull(Snapshot);
            Assert.Equal(Snapshot!.OperationId, operationId);
        }
    }

    private sealed class TestDurableCommandDispatcher : IDurableCommandDispatcher
    {
        private readonly Func<CancellationToken, Task<CommandResult>> dispatch;
        private readonly Queue<CommandDispatchReconciliation> reconciliations;

        public TestDurableCommandDispatcher(
            Func<CancellationToken, Task<CommandResult>> dispatch,
            params CommandDispatchReconciliation[] reconciliations)
        {
            this.dispatch = dispatch;
            this.reconciliations = new Queue<CommandDispatchReconciliation>(reconciliations);
        }

        public List<string> DispatchIdentities { get; } = [];
        public List<string> ReconciliationIdentities { get; } = [];
        public List<string> CleanupIdentities { get; } = [];
        public Exception? CleanupException { get; init; }
        public Func<CancellationToken, Task>? Cleanup { get; init; }
        public Func<CancellationToken, Task<CommandDispatchReconciliation>>? Reconcile { get; init; }

        public Task<CommandResult> DispatchAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken)
        {
            DispatchIdentities.Add(externalExecutionIdentity);
            return dispatch(cancellationToken);
        }

        public Task<CommandDispatchReconciliation> ReconcileAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken)
        {
            ReconciliationIdentities.Add(externalExecutionIdentity);
            cancellationToken.ThrowIfCancellationRequested();
            if (Reconcile is not null) return Reconcile(cancellationToken);
            if (reconciliations.Count > 0) return Task.FromResult(reconciliations.Dequeue());
            return Task.FromResult(Reconciliation(
                CommandDispatchReconciliationStatus.Unsupported,
                "reconciliation-unsupported"));
        }

        public Task CleanupAsync(
            string externalExecutionIdentity,
            CancellationToken cancellationToken)
        {
            CleanupIdentities.Add(externalExecutionIdentity);
            cancellationToken.ThrowIfCancellationRequested();
            if (Cleanup is not null) return Cleanup(cancellationToken);
            return CleanupException is null
                ? Task.CompletedTask
                : Task.FromException(CleanupException);
        }
    }

    private sealed class StaticEnvironmentFingerprintProvider(
        CommandExecutionEnvironmentFingerprint fingerprint)
        : ICommandExecutionEnvironmentFingerprintProvider
    {
        public static StaticEnvironmentFingerprintProvider Default { get; } = new(
            new CommandExecutionEnvironmentFingerprint(
                CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion,
                "host",
                new string('b', 64)));

        public CommandExecutionEnvironmentFingerprint Compute(
            ShellCommand command,
            string workingDirectoryIdentity) => fingerprint;

        public CommandTargetEnvironmentFingerprint ComputeTarget() => new(
            CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
            CommandTargetEnvironmentContractProtocol.DescriptorContractId,
            new string('c', 64));
    }
}








