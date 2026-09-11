using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed partial class RetainedGitReferenceReaperProductionTests
{
    public static IEnumerable<object[]> PolicySnapshot_InvalidOptions()
    {
        foreach (var enabled in new[] { false, true })
        foreach (var name in new[]
        {
            "poll-low", "poll-high", "batch-low", "batch-high", "page-low", "page-high", "page-over-batch",
            "base-low", "base-high", "max-low", "max-high", "max-below-base", "attempt-low", "attempt-high",
            "recovery-low", "recovery-high", "command-low", "command-high", "recovery-equal", "recovery-below"
        })
            yield return [enabled, name];
    }

    [Theory]
    [MemberData(nameof(PolicySnapshot_InvalidOptions))]
    public void PolicySnapshot_InvalidCapturedPolicyIsRejectedBeforeIo(bool enabled, string name)
    {
        var options = SnapshotOptions();
        options.Enabled = enabled;
        switch (name)
        {
            case "poll-low": options.PollIntervalSeconds = 0; break;
            case "poll-high": options.PollIntervalSeconds = 3_601; break;
            case "batch-low": options.BatchSize = 0; break;
            case "batch-high": options.BatchSize = 5_001; break;
            case "page-low": options.QueryPageSize = 0; break;
            case "page-high": options.BatchSize = 5_000; options.QueryPageSize = 501; break;
            case "page-over-batch": options.QueryPageSize = options.BatchSize + 1; break;
            case "base-low": options.RetryBaseDelaySeconds = 0; break;
            case "base-high": options.RetryBaseDelaySeconds = 3_601; options.RetryMaxDelaySeconds = 4_000; break;
            case "max-low": options.RetryMaxDelaySeconds = 0; break;
            case "max-high": options.RetryMaxDelaySeconds = 86_401; break;
            case "max-below-base": options.RetryMaxDelaySeconds = options.RetryBaseDelaySeconds - 1; break;
            case "attempt-low": options.MaxAttempts = 0; break;
            case "attempt-high": options.MaxAttempts = 1_001; break;
            case "recovery-low": options.DispatchRecoveryDelaySeconds = 0; break;
            case "recovery-high": options.DispatchRecoveryDelaySeconds = 86_401; break;
            case "command-low": options.CommandTimeoutSeconds = 0; break;
            case "command-high": options.CommandTimeoutSeconds = 301; options.DispatchRecoveryDelaySeconds = 600; break;
            case "recovery-equal": options.DispatchRecoveryDelaySeconds = options.CommandTimeoutSeconds; break;
            case "recovery-below": options.CommandTimeoutSeconds = 3; options.DispatchRecoveryDelaySeconds = 2; break;
            default: throw new ArgumentOutOfRangeException(nameof(name));
        }
        using var services = CreateServices(new MissingGitTool());
        var store = new SnapshotStore(new FairStore([]));
        Assert.ThrowsAny<ArgumentException>(() =>
        {
            using var reaper = CreateReaper(store, new MultiJobStore([]), services, options);
        });
        Assert.Empty(store.PageSizes);
        Assert.Equal(0, store.ClaimCalls);
    }

    [Fact]
    public void PolicySnapshot_NullOptionsAreRejectedAtConstruction()
    {
        using var services = CreateServices(new MissingGitTool());
        Assert.Throws<ArgumentNullException>(() =>
        {
            using var reaper = CreateReaper(new FairStore([]), new MultiJobStore([]), services, null!);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PolicySnapshot_ValidInclusiveBoundsAreAccepted(bool enabled, bool upper)
    {
        var options = new AgentCommitRetentionOptions
        {
            Enabled = enabled, PollIntervalSeconds = upper ? 3_600 : 1,
            BatchSize = upper ? 5_000 : 1, QueryPageSize = upper ? 500 : 1,
            RetryBaseDelaySeconds = upper ? 3_600 : 1, RetryMaxDelaySeconds = upper ? 86_400 : 1,
            MaxAttempts = upper ? 1_000 : 1, DispatchRecoveryDelaySeconds = upper ? 86_400 : 2,
            CommandTimeoutSeconds = upper ? 300 : 1
        };
        using var services = CreateServices(new MissingGitTool());
        var store = new SnapshotStore(new FairStore([]));
        using var reaper = CreateReaper(store, new MultiJobStore([]), services, options);
        Assert.Empty(store.PageSizes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PolicySnapshot_EnabledCannotBeToggledAfterConstruction(bool enabled)
    {
        var definition = CreateDefinition("agent/policy", Now.AddMinutes(-1), Guid.NewGuid());
        var store = new ScenarioStore(CreateSnapshot(definition));
        var options = SnapshotOptions();
        options.Enabled = enabled;
        using var services = CreateServices(new MissingGitTool());
        using var reaper = CreateReaper(store, new MultiJobStore([CreateJobSnapshot(definition)]), services, options);
        options.Enabled = !enabled;
        var result = await reaper.SweepAsync(CancellationToken.None);
        Assert.Equal(enabled ? 1 : 0, result.Missing);
        Assert.Equal(enabled ? 1 : 0, store.ClaimCalls);
        if (!enabled) Assert.Equal(0, store.ListCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PolicySnapshot_PageAndBatchBoundsSurviveBeforeAndDuringSweepMutation(bool during)
    {
        var definitions = Enumerable.Range(1, 4)
            .Select(i => CreateDefinition($"agent/policy-{i}", Now.AddMinutes(-i), Guid.NewGuid())).ToArray();
        var inner = new FairStore(definitions.Select(CreateSnapshot));
        var store = new SnapshotStore(inner);
        var options = SnapshotOptions();
        using var services = CreateServices(new MissingGitTool());
        using var reaper = CreateReaper(store, new MultiJobStore(definitions.Select(CreateJobSnapshot)), services, options);
        void Mutate() { options.BatchSize = 5_000; options.QueryPageSize = 500; }
        if (during) store.OnList = Mutate; else Mutate();
        var first = await reaper.SweepAsync(CancellationToken.None);
        Assert.Equal(2, first.Examined);
        Assert.Equal(2, first.Missing);
        Assert.Equal(new[] { 1, 1 }, store.PageSizes);
        var second = await reaper.SweepAsync(CancellationToken.None);
        Assert.Equal(2, second.Missing);
        Assert.Equal(4, inner.ClaimOrder.Distinct().Count());
        Assert.All(store.PageSizes, size => Assert.Equal(1, size));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PolicySnapshot_AttemptLimitCannotBeRaisedOrLowered(bool raise)
    {
        var definition = CreateDefinition("agent/policy", Now.AddMinutes(-1), Guid.NewGuid());
        var store = new ScenarioStore(CreateSnapshot(definition) with { AttemptCount = raise ? 3 : 0 });
        var git = new ScenarioGitTool(GitMode.FailedInspection, definition.ExpectedObjectId);
        var options = SnapshotOptions();
        using var services = CreateServices(git);
        using var reaper = CreateReaper(store, new MultiJobStore([CreateJobSnapshot(definition)]), services, options);
        options.MaxAttempts = raise ? 1_000 : 1;
        var result = await reaper.SweepAsync(CancellationToken.None);
        Assert.Equal(raise ? 1 : 0, result.ManualRecovery);
        Assert.Equal(raise ? 0 : 1, result.Retried);
        Assert.Equal(raise ? 0 : 1, git.InspectCalls);
        Assert.Equal(raise ? 0 : 1, store.ClaimCalls);
    }

    [Theory]
    [InlineData("base")]
    [InlineData("maximum")]
    [InlineData("recovery")]
    public async Task PolicySnapshot_ClaimCallbackCannotChangeRetryOrRecoveryBudget(string field)
    {
        var definition = CreateDefinition("agent/policy", Now.AddMinutes(-1), Guid.NewGuid());
        var inner = new ScenarioStore(CreateSnapshot(definition) with { AttemptCount = 1 });
        var store = new SnapshotStore(inner);
        var options = SnapshotOptions();
        using var services = CreateServices(new ScenarioGitTool(GitMode.FailedInspection, definition.ExpectedObjectId));
        using var reaper = CreateReaper(store, new MultiJobStore([CreateJobSnapshot(definition)]), services, options);
        store.OnClaim = () =>
        {
            if (field == "base") options.RetryBaseDelaySeconds = 1;
            if (field == "maximum") options.RetryMaxDelaySeconds = 1;
            if (field == "recovery") options.DispatchRecoveryDelaySeconds = 1;
        };
        // Recovery is selected before provider dispatch; mutate before the call for that case.
        if (field == "recovery") store.OnClaim();
        var result = await reaper.SweepAsync(CancellationToken.None);
        Assert.Equal(1, result.Retried);
        Assert.Equal(Now.AddSeconds(10), inner.Current.NextAttemptAt);
        Assert.Equal(Now.AddSeconds(120), store.DispatchRecoveryAt);
        Assert.Equal(0, result.IntegrityErrors);
    }

    [Fact]
    public async Task PolicySnapshot_HostedPollUsesCapturedInterval()
    {
        var options = SnapshotOptions();
        var clock = new SnapshotPollClock();
        var store = new FairStore([]);
        using var services = CreateServices(new MissingGitTool());
        using var reaper = new RetainedGitReferenceReaper(store, new MultiJobStore([]),
            services.GetRequiredService<IServiceScopeFactory>(), options, clock,
            NullLogger<RetainedGitReferenceReaper>.Instance);
        options.PollIntervalSeconds = 3_600;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await reaper.StartAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromSeconds(7), await clock.DelayCreated.Task.WaitAsync(timeout.Token));
        }
        finally { await reaper.StopAsync(timeout.Token); }
    }

    [Fact]
    public async Task PolicySnapshot_CommandDeadlineCannotBeExtendedAfterConstruction()
    {
        var definition = CreateDefinition("agent/policy", Now.AddMinutes(-1), Guid.NewGuid());
        var store = new ScenarioStore(CreateSnapshot(definition));
        var git = new ScenarioGitTool(GitMode.HangingInspection, definition.ExpectedObjectId);
        var options = SnapshotOptions();
        using var services = CreateServices(git);
        using var reaper = CreateReaper(store, new MultiJobStore([CreateJobSnapshot(definition)]), services, options);
        options.CommandTimeoutSeconds = 30;
        using var caller = new CancellationTokenSource();
        var sweep = reaper.SweepAsync(caller.Token);
        try
        {
            var result = await sweep.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, result.Retried);
            Assert.Equal("command-timeout", store.Current.LastFailureCode);
            Assert.False(store.LastTransitionTokenWasCancelled);
        }
        finally
        {
            caller.Cancel();
            try { await sweep; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task PolicySnapshot_IndependentReconciliationDeadlineUsesCapturedTimeout()
    {
        var definition = CreateDefinition("agent/policy", Now.AddMinutes(-1), Guid.NewGuid());
        var inner = new ScenarioStore(CreateSnapshot(definition));
        var store = new SnapshotStore(inner);
        var git = new ScenarioGitTool(GitMode.HangingInspection, definition.ExpectedObjectId);
        var options = SnapshotOptions();
        using var release = new CancellationTokenSource();
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var services = CreateServices(git);
        using var reaper = CreateReaper(store, new MultiJobStore([CreateJobSnapshot(definition)]), services, options);
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeRetry = async token =>
        {
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(token, release.Token);
            retryStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, combined.Token);
        };
        var sweep = reaper.SweepAsync(caller.Token);
        try
        {
            await git.WaitForInspectStartedAsync(caller.Token);
            options.CommandTimeoutSeconds = 30;
            await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.False(caller.IsCancellationRequested);
            Assert.False(release.IsCancellationRequested);
            Assert.Equal(RetainedGitReferenceStatus.DeletionDispatched, inner.Current.Status);
        }
        finally
        {
            release.Cancel();
            caller.Cancel();
            try { await sweep; } catch (OperationCanceledException) { }
        }
    }

    private static AgentCommitRetentionOptions SnapshotOptions() => new()
    {
        Enabled = true, PollIntervalSeconds = 7, BatchSize = 2, QueryPageSize = 1,
        RetryBaseDelaySeconds = 5, RetryMaxDelaySeconds = 10, MaxAttempts = 3,
        DispatchRecoveryDelaySeconds = 120, CommandTimeoutSeconds = 1
    };

    private sealed class SnapshotPollClock : TimeProvider
    {
        public TaskCompletionSource<TimeSpan> DelayCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            DelayCreated.TrySetResult(dueTime);
            return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class SnapshotStore(IRetainedGitReferenceStore inner) : IRetainedGitReferenceStore
    {
        public Action? OnList { get; set; }
        public Action? OnClaim { get; set; }
        public Func<CancellationToken, Task>? BeforeRetry { get; set; }
        public List<int> PageSizes { get; } = [];
        public int ClaimCalls { get; private set; }
        public DateTimeOffset? DispatchRecoveryAt { get; private set; }
        public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(RetainedGitReferenceCursor? after,
            DateTimeOffset now, int pageSize, CancellationToken cancellationToken)
        {
            PageSizes.Add(pageSize);
            OnList?.Invoke();
            return inner.ListReadyAsync(after, now, pageSize, cancellationToken);
        }
        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(Guid id, long revision, DateTimeOffset now,
            DateTimeOffset dispatchRecoveryAt, CancellationToken cancellationToken)
        {
            ClaimCalls++;
            DispatchRecoveryAt = dispatchRecoveryAt;
            OnClaim?.Invoke();
            return inner.TryClaimDeletionAsync(id, revision, now, dispatchRecoveryAt, cancellationToken);
        }
        public async Task<bool> TryScheduleRetryAsync(Guid id, long revision, DateTimeOffset now, DateTimeOffset next,
            string code, CancellationToken cancellationToken)
        {
            if (BeforeRetry is not null) await BeforeRetry(cancellationToken);
            return await inner.TryScheduleRetryAsync(id, revision, now, next, code, cancellationToken);
        }
        public Task<bool> TryCompleteAsync(Guid id, long revision, DateTimeOffset now, string code, CancellationToken ct) =>
            inner.TryCompleteAsync(id, revision, now, code, ct);
        public Task<bool> TryMarkManualRecoveryAsync(Guid id, long revision, DateTimeOffset now, string code, CancellationToken ct) =>
            inner.TryMarkManualRecoveryAsync(id, revision, now, code, ct);
        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(RetainedGitReferenceDefinition definition, CancellationToken ct) =>
            inner.RegisterAsync(definition, ct);
        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(DateTimeOffset now, int readyCountLimit, CancellationToken ct) =>
            inner.GetHealthAsync(now, readyCountLimit, ct);
    }
}
