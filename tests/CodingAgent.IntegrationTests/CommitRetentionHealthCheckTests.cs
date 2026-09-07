using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class CommitRetentionHealthCheckTests
{
    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-08-28T04:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Disabled_IsHealthyWithoutReadingStore()
    {
        var store = new FakeStore
        {
            Failure = new InvalidOperationException("must not be called")
        };
        var check = CreateCheck(store, new AgentCommitRetentionOptions { Enabled = false });

        var result = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("disabled", result.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, store.Calls);
    }

    [Fact]
    public async Task ManualRecovery_IsUnhealthyAndTakesPriorityOverBacklog()
    {
        var oldest = Now.AddHours(-2);
        var store = new FakeStore
        {
            Snapshot = new RetainedGitReferenceHealthSnapshot(101, 2, oldest, Now)
        };
        var check = CreateCheck(store, new AgentCommitRetentionOptions
        {
            Enabled = true,
            HealthMaxReadyRecords = 100
        });

        var result = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal(101, result.Data["readyRecords"]);
        Assert.Equal(2, result.Data["manualRecoveryRecords"]);
        Assert.Equal(oldest.ToString("O"), result.Data["oldestReadyAt"]);
        Assert.Equal(101, store.ReadyCountLimit);
        Assert.Equal(Now, store.ObservedNow);
    }

    [Fact]
    public async Task BacklogAboveThreshold_IsDegraded()
    {
        var store = new FakeStore
        {
            Snapshot = new RetainedGitReferenceHealthSnapshot(6, 0, Now.AddMinutes(-5), Now)
        };
        var check = CreateCheck(store, new AgentCommitRetentionOptions
        {
            Enabled = true,
            HealthMaxReadyRecords = 5
        });

        var result = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(6, store.ReadyCountLimit);
    }

    [Fact]
    public async Task BacklogAtThreshold_IsHealthy()
    {
        var store = new FakeStore
        {
            Snapshot = new RetainedGitReferenceHealthSnapshot(5, 0, null, Now)
        };
        var check = CreateCheck(store, new AgentCommitRetentionOptions
        {
            Enabled = true,
            HealthMaxReadyRecords = 5
        });

        var result = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(string.Empty, result.Data["oldestReadyAt"]);
    }

    [Fact]
    public async Task StoreFailure_IsUnhealthyWithoutLeakingInternalMessageIntoDescription()
    {
        var store = new FakeStore
        {
            Failure = new InvalidOperationException("Server=secret;Password=do-not-print")
        };
        var check = CreateCheck(store, new AgentCommitRetentionOptions { Enabled = true });

        var result = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("CommitOnly Git reference retention could not be inspected.", result.Description);
        Assert.IsType<InvalidOperationException>(result.Exception);
        Assert.DoesNotContain("do-not-print", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellation_IsPropagated()
    {
        var store = new FakeStore { Cancel = true };
        var check = CreateCheck(store, new AgentCommitRetentionOptions { Enabled = true });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            check.CheckHealthAsync(new HealthCheckContext(), cancellation.Token));
    }

    private static CommitRetentionHealthCheck CreateCheck(
        FakeStore store,
        AgentCommitRetentionOptions options) =>
        new(store, options, new FixedTimeProvider(Now));

    private sealed class FakeStore : IRetainedGitReferenceStore
    {
        public RetainedGitReferenceHealthSnapshot Snapshot { get; set; } =
            new(0, 0, null, Now);
        public Exception? Failure { get; set; }
        public bool Cancel { get; set; }
        public int Calls { get; private set; }
        public int ReadyCountLimit { get; private set; }
        public DateTimeOffset ObservedNow { get; private set; }

        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(
            DateTimeOffset now,
            int readyCountLimit,
            CancellationToken cancellationToken)
        {
            Calls++;
            ReadyCountLimit = readyCountLimit;
            ObservedNow = now;
            if (Cancel)
                throw new OperationCanceledException(cancellationToken);
            if (Failure is not null)
                throw Failure;
            return Task.FromResult(Snapshot);
        }

        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(
            RetainedGitReferenceDefinition definition,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
            RetainedGitReferenceCursor? after,
            DateTimeOffset now,
            int pageSize,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset dispatchRecoveryAt,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryScheduleRetryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset nextAttemptAt,
            string failureCode,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryCompleteAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string completionCode,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryMarkManualRecoveryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string failureCode,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
