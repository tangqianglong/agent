using System.Collections.Concurrent;
using System.Diagnostics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.Logging;

namespace CodingAgent.UnitTests;

public sealed partial class DurableCommandExecutorTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task CleanupContext_TerminalWorkIsDetachedAndPreservesCaller(bool suppressFlow, bool cleanupFails) =>
        CleanupContextScenarios.TerminalAsync(CreateCleanupContextFixture(TimeSpan.FromSeconds(5)), suppressFlow, cleanupFails);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task CleanupContext_DeadlineDoesNotReleaseLateOwnerOrCarryCaller(bool retainCallback, bool lateFailure) =>
        CleanupContextScenarios.DeadlineAsync(CreateCleanupContextFixture(TimeSpan.FromMilliseconds(150)), retainCallback, lateFailure);

    [Fact]
    public Task CleanupContext_LateSettlementDoesNotRestoreCallerOnReleaseThread() =>
        CleanupContextScenarios.LateSettlementAsync(CreateCleanupContextFixture(TimeSpan.FromMilliseconds(150)));

    private static CleanupContextFixture CreateCleanupContextFixture(TimeSpan timeout)
    {
        var expected = SuccessResult("verified-context-fixture");
        var store = new RecordingCommandOperationStore
        {
            SeedFactory = (lease, definition) => ReceiptSnapshot(lease, definition, DurableOperationStatus.Verified, expected)
        };
        var gate = new DurableCleanupAdmissionGate(1);
        var accessor = new AgentExecutionLeaseAccessor();
        var executor = new DurableCommandExecutor(store, accessor, StaticEnvironmentFingerprintProvider.Default,
            timeout, ToolArtifactIdentity, gate);
        TestDurableCommandDispatcher? dispatcher = null;
        async Task<CommandResult> Run(Func<CancellationToken, Task> cleanup)
        {
            using var scope = accessor.Push(Lease);
            dispatcher = new TestDurableCommandDispatcher(_ => Task.FromResult(SuccessResult("must-not-dispatch")))
            {
                Cleanup = cleanup
            };
            try { return await executor.ExecuteAsync(CreateRequest(), dispatcher, CancellationToken.None); }
            finally { await AwaitReconciliationPublicationAsync(); }
        }
        return new CleanupContextFixture(Run, () => gate.AvailableSlots, result =>
        {
            Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
            Assert.Equal("verified-context-fixture", result.StandardOutput);
            Assert.NotNull(dispatcher);
            Assert.Empty(dispatcher.DispatchIdentities);
            Assert.Single(dispatcher.CleanupIdentities);
            Assert.Equal(DurableOperationStatus.Verified, store.Snapshot!.Status);
            Assert.Equal(0, store.ObserveCount);
            Assert.Equal(0, store.VerifyCount);
        }, () => accessor.Current is not null);
    }
}

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class ProcessRunnerCleanupExecutionContextTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task CleanupContext_TerminalWorkIsDetachedAndPreservesCaller(bool suppressFlow, bool cleanupFails) =>
        CleanupContextScenarios.TerminalAsync(CreateFixture(TimeSpan.FromSeconds(5)), suppressFlow, cleanupFails);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task CleanupContext_DeadlineDoesNotReleaseLateOwnerOrCarryCaller(bool retainCallback, bool lateFailure) =>
        CleanupContextScenarios.DeadlineAsync(CreateFixture(TimeSpan.FromMilliseconds(150)), retainCallback, lateFailure);

    [Fact]
    public Task CleanupContext_LateSettlementDoesNotRestoreCallerOnReleaseThread() =>
        CleanupContextScenarios.LateSettlementAsync(CreateFixture(TimeSpan.FromMilliseconds(150)));

    private static CleanupContextFixture CreateFixture(TimeSpan timeout)
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = new ProcessRunner(new AgentOptions(), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1),
            timeout, cleanupAdmission: gate);
        // Existing runner starts/terminates only this owned child with CreateNoWindow; no fixture/user files.
        var executable = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";
        string[] arguments = OperatingSystem.IsWindows()
            ? ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30"]
            : ["-c", "exec sleep 30"];
        var invocation = new ProcessInvocation(executable, arguments, Path.GetTempPath());
        var command = new ShellCommand(executable, arguments, Path.GetTempPath(), TimeSpan.FromMilliseconds(100));
        return new CleanupContextFixture(
            cleanup => runner.RunAsync(invocation, command, cleanup, CancellationToken.None),
            () => gate.AvailableSlots,
            result => Assert.Equal(CommandExecutionStatus.TimedOut, result.Status),
            () => false);
    }
}

internal sealed record CleanupContextFixture(
    Func<Func<CancellationToken, Task>, Task<CommandResult>> Run,
    Func<int> AvailableSlots,
    Action<CommandResult> AssertResult,
    Func<bool> HasLease);

internal static class CleanupContextScenarios
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    internal static async Task TerminalAsync(CleanupContextFixture fixture, bool suppressFlow, bool cleanupFails)
    {
        var ambient = new CleanupAmbientProbe(fixture.HasLease);
        var snapshots = new ConcurrentQueue<CleanupAmbientSnapshot>();
        CancellationToken cleanupToken = default;
        var result = await ambient.InCaller(() => fixture.Run(async token =>
        {
            cleanupToken = token;
            snapshots.Enqueue(ambient.Capture());
            await Task.Yield();
            snapshots.Enqueue(ambient.Capture());
            if (cleanupFails) throw new IOException("synthetic cleanup failure");
        }), suppressFlow).WaitAsync(Bound);

        fixture.AssertResult(result);
        await WaitForCapacityAsync(fixture);
        Assert.False(cleanupToken.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => cleanupToken.WaitHandle);
        Assert.Equal(2, snapshots.Count);
        Assert.All(snapshots, AssertDetached);
        AssertDetached(ambient.Capture());
    }

    internal static async Task DeadlineAsync(CleanupContextFixture fixture, bool retainCallback, bool lateFailure)
    {
        var ambient = new CleanupAmbientProbe(fixture.HasLease);
        var snapshots = new ConcurrentQueue<CleanupAmbientSnapshot>();
        var release = NewSignal();
        var entered = NewSignal();
        var callbackEntered = NewSignal();
        CancellationToken cleanupToken = default;
        Task<CommandResult>? execution = null;
        try
        {
            execution = ambient.InCaller(() => fixture.Run(async token =>
            {
                cleanupToken = token;
                snapshots.Enqueue(ambient.Capture());
                _ = token.Register(() =>
                {
                    snapshots.Enqueue(ambient.Capture());
                    callbackEntered.TrySetResult();
                    if (retainCallback)
                    {
                        if (!release.Task.Wait(Bound)) throw new TimeoutException("fixture callback was not released");
                        snapshots.Enqueue(ambient.Capture());
                        if (lateFailure) throw new IOException("synthetic late callback failure");
                    }
                });
                entered.TrySetResult();
                if (retainCallback)
                    await callbackEntered.Task.WaitAsync(Bound);
                else
                {
                    await release.Task.WaitAsync(Bound);
                    snapshots.Enqueue(ambient.Capture());
                    if (lateFailure) throw new IOException("synthetic late cleanup failure");
                }
            }), suppressFlow: false);
            await entered.Task.WaitAsync(Bound);
            var result = await execution.WaitAsync(Bound);
            fixture.AssertResult(result);
            await callbackEntered.Task.WaitAsync(Bound);
            Assert.True(cleanupToken.IsCancellationRequested);
            Assert.True(cleanupToken.WaitHandle.WaitOne(0));
            Assert.Equal(0, fixture.AvailableSlots());
            Assert.False(release.Task.IsCompleted);
            release.TrySetResult();
            await WaitForCapacityAsync(fixture);
            Assert.Throws<ObjectDisposedException>(() => cleanupToken.WaitHandle);
            Assert.Equal(3, snapshots.Count);
            Assert.All(snapshots, AssertDetached);
            fixture.AssertResult(result);
        }
        finally
        {
            release.TrySetResult();
            if (execution is not null) await execution.WaitAsync(Bound);
            await WaitForCapacityAsync(fixture);
        }
        AssertDetached(ambient.Capture());
    }

    internal static async Task LateSettlementAsync(CleanupContextFixture fixture)
    {
        // Deliberately complete this bare task inline on the controlled release thread.
        // Count context restoration only within that release: normal command-completion
        // unwinding on another thread is not background cleanup context propagation.
        var ambient = new CleanupAmbientProbe(fixture.HasLease);
        var release = new TaskCompletionSource();
        var entered = NewSignal();
        Task<CommandResult>? execution = null;
        CancellationToken cleanupToken = default;
        try
        {
            execution = ambient.InCaller(() => fixture.Run(token =>
            {
                cleanupToken = token;
                entered.TrySetResult();
                return release.Task;
            }), suppressFlow: false);
            await entered.Task.WaitAsync(Bound);
            fixture.AssertResult(await execution.WaitAsync(Bound));
            Assert.Equal(0, fixture.AvailableSlots());
            Assert.True(cleanupToken.IsCancellationRequested);
            ambient.CompleteLateCleanup(release);
            await WaitForCapacityAsync(fixture);
            Assert.Equal(0, ambient.LateReentries);
            Assert.Throws<ObjectDisposedException>(() => cleanupToken.WaitHandle);
        }
        finally
        {
            release.TrySetResult();
            if (execution is not null) await execution.WaitAsync(Bound);
            await WaitForCapacityAsync(fixture);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitForCapacityAsync(CleanupContextFixture fixture)
    {
        using var guard = new CancellationTokenSource(Bound);
        while (fixture.AvailableSlots() != 1)
            await Task.Delay(1, guard.Token);
    }

    private static void AssertDetached(CleanupAmbientSnapshot snapshot)
    {
        Assert.Null(snapshot.Request);
        Assert.Null(snapshot.Activity);
        Assert.Empty(snapshot.Scopes);
        Assert.False(snapshot.HasLease);
    }
}

internal sealed record CleanupAmbientSnapshot(string? Request, string? Activity, string[] Scopes, bool HasLease);

internal sealed class CleanupAmbientProbe
{
    private const string Canary = "request-context-CANARY-r586";
    private readonly AsyncLocal<string?> _request;
    private readonly LoggerExternalScopeProvider _scopes = new();
    private readonly Func<bool> _hasLease;
    private int _lateReentries;
    [ThreadStatic] private static CleanupAmbientProbe? _releasingProbe;

    internal CleanupAmbientProbe(Func<bool> hasLease)
    {
        _hasLease = hasLease;
        _request = new AsyncLocal<string?>(change =>
        {
            if (change.ThreadContextChanged && change.CurrentValue == Canary && ReferenceEquals(_releasingProbe, this))
                Interlocked.Increment(ref _lateReentries);
        });
    }

    internal int LateReentries => Volatile.Read(ref _lateReentries);
    internal void CompleteLateCleanup(TaskCompletionSource release)
    {
        var previous = _releasingProbe;
        _releasingProbe = this;
        try { release.TrySetResult(); }
        finally { _releasingProbe = previous; }
    }

    internal CleanupAmbientSnapshot Capture()
    {
        var scopes = new List<string>();
        _scopes.ForEachScope((scope, values) => values.Add(scope?.ToString() ?? "null"), scopes);
        return new CleanupAmbientSnapshot(_request.Value, Activity.Current?.OperationName, scopes.ToArray(), _hasLease());
    }

    internal Task<CommandResult> InCaller(Func<Task<CommandResult>> run, bool suppressFlow)
    {
        var previous = _request.Value;
        using var activity = new Activity(Canary).Start();
        using var scope = _scopes.Push(Canary);
        _request.Value = Canary;
        try
        {
            Task<CommandResult> task;
            if (suppressFlow)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    task = run();
                    Assert.True(ExecutionContext.IsFlowSuppressed());
                }
            }
            else
            {
                task = run();
                Assert.False(ExecutionContext.IsFlowSuppressed());
            }
            Assert.Equal(Canary, _request.Value);
            Assert.Same(activity, Activity.Current);
            Assert.Equal(new[] { Canary }, Capture().Scopes);
            return task;
        }
        finally { _request.Value = previous; }
    }
}
