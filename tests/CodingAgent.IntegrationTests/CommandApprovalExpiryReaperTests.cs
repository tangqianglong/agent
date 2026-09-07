using System.Diagnostics.Metrics;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class CommandApprovalExpiryReaperTests
{
    private static readonly DateTimeOffset BaseTime =
        new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SweepAsync_WhenDisabled_DoesNotCallStore()
    {
        var store = new FakeCommandApprovalExpiryStore([CreateCandidate(1)]);
        var reaper = CreateReaper(store, enabled: false);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new CommandApprovalExpirySweepResult(0, 0, 0, 0, 0, 0), result);
        Assert.Empty(store.ListInvocations);
        Assert.Empty(store.ExpireInvocations);
    }

    [Fact]
    public async Task SweepAsync_BoundsPageRequestsAndExaminedCandidates()
    {
        var candidates = Enumerable.Range(1, 5).Select(ordinal => CreateCandidate(ordinal)).ToArray();
        var store = new FakeCommandApprovalExpiryStore(candidates);
        var reaper = CreateReaper(store, batchSize: 3, queryPageSize: 2);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(3, result.Examined);
        Assert.Equal(3, result.ExpiredAndRequeued);
        Assert.Equal([2, 1], store.ListInvocations.Select(call => call.PageSize).ToArray());
        Assert.Equal(
            candidates.Take(3).Select(candidate => candidate.ApprovalId).ToArray(),
            store.ExpireInvocations.Select(call => call.Candidate.ApprovalId).ToArray());
    }

    [Fact]
    public async Task SweepAsync_AdvancesStableCursorAcrossPages()
    {
        var sameExpiry = BaseTime.AddMinutes(5);
        var candidates = Enumerable.Range(1, 5)
            .Select(ordinal => CreateCandidate(ordinal, sameExpiry))
            .Reverse()
            .ToArray();
        var expected = candidates.ToList();
        expected.Sort((left, right) =>
            SqlServerCommandApprovalExpiryStore.CompareCursors(left.Cursor, right.Cursor));
        var store = new FakeCommandApprovalExpiryStore(candidates);
        var reaper = CreateReaper(store, batchSize: 5, queryPageSize: 2);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(5, result.Examined);
        Assert.Equal([2, 2, 1], store.ListInvocations.Select(call => call.PageSize).ToArray());
        Assert.Null(store.ListInvocations[0].After);
        Assert.Equal(expected[1].Cursor, store.ListInvocations[1].After);
        Assert.Equal(expected[3].Cursor, store.ListInvocations[2].After);
        Assert.Equal(
            expected.Select(candidate => candidate.ApprovalId).ToArray(),
            store.ExpireInvocations.Select(call => call.Candidate.ApprovalId).ToArray());
    }

    [Fact]
    public async Task SweepAsync_RotatingCursorPreventsPersistentEarlyIntegrityErrorFromStarvingLaterRows()
    {
        var corrupt = CreateCandidate(1);
        var healthy = CreateCandidate(2);
        var store = new FakeCommandApprovalExpiryStore([corrupt, healthy])
        {
            ExpireHandler = (candidate, _) =>
                candidate.ApprovalId == corrupt.ApprovalId
                    ? Task.FromException<CommandApprovalExpiryResult>(
                        new CommandApprovalExpiryIntegrityException(51224, "corrupt receipt"))
                    : Task.FromResult(CreateResult(candidate, idempotentReplay: false, requeued: true))
        };
        var reaper = CreateReaper(store, batchSize: 1, queryPageSize: 1);

        var first = await reaper.SweepAsync(CancellationToken.None);
        var second = await reaper.SweepAsync(CancellationToken.None);
        var third = await reaper.SweepAsync(CancellationToken.None);
        var fourth = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, first.IntegrityErrors);
        Assert.Equal(1, second.ExpiredAndRequeued);
        Assert.Equal(1, third.IntegrityErrors);
        Assert.Equal(1, fourth.ExpiredAndRequeued);
        Assert.Equal(
            [corrupt.ApprovalId, healthy.ApprovalId, corrupt.ApprovalId, healthy.ApprovalId],
            store.ExpireInvocations.Select(call => call.Candidate.ApprovalId).ToArray());
    }

    [Fact]
    public async Task SweepAsync_BenignConflictDoesNotStopRemainingCandidates()
    {
        var candidates = Enumerable.Range(1, 3).Select(ordinal => CreateCandidate(ordinal)).ToArray();
        var store = new FakeCommandApprovalExpiryStore(candidates)
        {
            ExpireHandler = (candidate, _) =>
                candidate.ApprovalId == candidates[0].ApprovalId
                    ? Task.FromException<CommandApprovalExpiryResult>(
                        new CommandApprovalExpiryConflictException(51222, "lost race"))
                    : Task.FromResult(CreateResult(candidate, idempotentReplay: false, requeued: true))
        };
        var reaper = CreateReaper(store, batchSize: 3, queryPageSize: 3);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(3, result.Examined);
        Assert.Equal(1, result.Conflicts);
        Assert.Equal(2, result.ExpiredAndRequeued);
        Assert.Equal(3, store.ExpireInvocations.Count);
    }

    [Fact]
    public async Task SweepAsync_ClassifiesFreshReplayAndSplitStateRepair()
    {
        var fresh = CreateCandidate(1);
        var replay = CreateCandidate(2);
        var repair = CreateCandidate(3);
        var store = new FakeCommandApprovalExpiryStore([fresh, replay, repair])
        {
            ExpireHandler = (candidate, _) => Task.FromResult(
                candidate.ApprovalId == fresh.ApprovalId
                    ? CreateResult(candidate, idempotentReplay: false, requeued: true)
                    : candidate.ApprovalId == replay.ApprovalId
                        ? CreateResult(candidate, idempotentReplay: true, requeued: false)
                        : CreateResult(candidate, idempotentReplay: true, requeued: true))
        };
        var reaper = CreateReaper(store, batchSize: 3, queryPageSize: 3);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(3, result.Examined);
        Assert.Equal(1, result.ExpiredAndRequeued);
        Assert.Equal(1, result.IdempotentReplays);
        Assert.Equal(1, result.SplitStateRepairs);
        Assert.Equal(0, result.Conflicts);
        Assert.Equal(0, result.IntegrityErrors);
    }

    [Fact]
    public async Task SweepAsync_HostileMetricListenerCannotStopRemainingCandidates()
    {
        var candidates = Enumerable.Range(1, 3).Select(ordinal => CreateCandidate(ordinal)).ToArray();
        var store = new FakeCommandApprovalExpiryStore(candidates);
        var reaper = CreateReaper(store, batchSize: 3, queryPageSize: 3);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.CommandApprovalExpiryReaperMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated hostile command-approval reaper listener"));
        listener.Start();

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(3, result.Examined);
        Assert.Equal(3, result.ExpiredAndRequeued);
        Assert.Equal(3, store.ExpireInvocations.Count);
    }

    [Fact]
    public async Task SweepAsync_UnavailableFailureAbortsCurrentSweep()
    {
        var candidates = Enumerable.Range(1, 3).Select(ordinal => CreateCandidate(ordinal)).ToArray();
        var expected = new CommandApprovalExpiryUnavailableException("database unavailable");
        var store = new FakeCommandApprovalExpiryStore(candidates)
        {
            ExpireHandler = (_, _) => Task.FromException<CommandApprovalExpiryResult>(expected)
        };
        var reaper = CreateReaper(store, batchSize: 3, queryPageSize: 3);

        var actual = await Assert.ThrowsAsync<CommandApprovalExpiryUnavailableException>(
            () => reaper.SweepAsync(CancellationToken.None));

        Assert.Same(expected, actual);
        Assert.Single(store.ListInvocations);
        Assert.Single(store.ExpireInvocations);
    }

    [Fact]
    public async Task SweepAsync_PropagatesCancellationTokenThroughListAndTransition()
    {
        var candidate = CreateCandidate(1);
        var transitionStarted = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new FakeCommandApprovalExpiryStore([candidate])
        {
            ExpireHandler = async (item, cancellationToken) =>
            {
                transitionStarted.TrySetResult(cancellationToken);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return CreateResult(item, idempotentReplay: false, requeued: true);
            }
        };
        var reaper = CreateReaper(store, batchSize: 1, queryPageSize: 1);
        using var cancellation = new CancellationTokenSource();

        var sweep = reaper.SweepAsync(cancellation.Token);
        var transitionToken = await transitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
        Assert.Equal(cancellation.Token, Assert.Single(store.ListInvocations).CancellationToken);
        Assert.Equal(cancellation.Token, transitionToken);
        Assert.Equal(cancellation.Token, Assert.Single(store.ExpireInvocations).CancellationToken);
    }

    private static CommandApprovalExpiryReaper CreateReaper(
        ICommandApprovalExpiryStore store,
        bool enabled = true,
        int batchSize = 100,
        int queryPageSize = 50) =>
        new(
            store,
            new AgentCommandApprovalExpiryOptions
            {
                Enabled = enabled,
                BatchSize = batchSize,
                QueryPageSize = queryPageSize
            },
            TimeProvider.System,
            NullLogger<CommandApprovalExpiryReaper>.Instance);

    private static CommandApprovalExpiryCandidate CreateCandidate(
        int ordinal,
        DateTimeOffset? expiresAt = null) =>
        new(
            CreateGuid(ordinal * 10 + 1),
            CreateGuid(ordinal * 10 + 2),
            CreateGuid(ordinal * 10 + 3),
            CreateGuid(ordinal * 10 + 4),
            CreateGuid(ordinal * 10 + 5),
            CreateGuid(ordinal * 10 + 6),
            DurableCommandApprovalStatus.Pending,
            expiresAt ?? BaseTime.AddMinutes(ordinal),
            BaseTime.AddMinutes(-ordinal));

    private static CommandApprovalExpiryResult CreateResult(
        CommandApprovalExpiryCandidate candidate,
        bool idempotentReplay,
        bool requeued) =>
        new(
            candidate.ApprovalId,
            candidate.OperationId,
            DurableCommandApprovalStatus.Expired,
            candidate.ExpiresAt.AddSeconds(1),
            candidate.ExpiresAt.AddSeconds(1),
            idempotentReplay,
            requeued ? AgentJobStatus.Queued : AgentJobStatus.Running,
            candidate.ExpiresAt.AddSeconds(2),
            requeued);

    private static Guid CreateGuid(int value) =>
        Guid.Parse($"00000000-0000-0000-0000-{value:000000000000}");

    private sealed record ListInvocation(
        CommandApprovalExpiryCursor? After,
        int PageSize,
        CancellationToken CancellationToken);

    private sealed record ExpireInvocation(
        CommandApprovalExpiryCandidate Candidate,
        CancellationToken CancellationToken);

    private sealed class FakeCommandApprovalExpiryStore : ICommandApprovalExpiryStore
    {
        private readonly IReadOnlyList<CommandApprovalExpiryCandidate> _orderedCandidates;

        public FakeCommandApprovalExpiryStore(
            IEnumerable<CommandApprovalExpiryCandidate> candidates)
        {
            var ordered = candidates.ToList();
            ordered.Sort((left, right) =>
                SqlServerCommandApprovalExpiryStore.CompareCursors(left.Cursor, right.Cursor));
            _orderedCandidates = ordered;
        }

        public List<ListInvocation> ListInvocations { get; } = [];
        public List<ExpireInvocation> ExpireInvocations { get; } = [];

        public Func<
            CommandApprovalExpiryCursor?,
            int,
            CancellationToken,
            Task<IReadOnlyList<CommandApprovalExpiryCandidate>>>? ListHandler
        { get; init; }

        public Func<
            CommandApprovalExpiryCandidate,
            CancellationToken,
            Task<CommandApprovalExpiryResult>>? ExpireHandler
        { get; init; }

        public Task<IReadOnlyList<CommandApprovalExpiryCandidate>> ListExpiredAsync(
            CommandApprovalExpiryCursor? after,
            int pageSize,
            CancellationToken cancellationToken)
        {
            ListInvocations.Add(new ListInvocation(after, pageSize, cancellationToken));
            if (ListHandler is not null)
                return ListHandler(after, pageSize, cancellationToken);

            IEnumerable<CommandApprovalExpiryCandidate> query = _orderedCandidates;
            if (after is not null)
            {
                query = query.Where(candidate =>
                    SqlServerCommandApprovalExpiryStore.CompareCursors(candidate.Cursor, after) > 0);
            }

            return Task.FromResult<IReadOnlyList<CommandApprovalExpiryCandidate>>(
                query.Take(pageSize).ToArray());
        }

        public Task<CommandApprovalExpiryResult> ExpireAndRequeueAsync(
            CommandApprovalExpiryCandidate candidate,
            CancellationToken cancellationToken)
        {
            ExpireInvocations.Add(new ExpireInvocation(candidate, cancellationToken));
            return ExpireHandler is not null
                ? ExpireHandler(candidate, cancellationToken)
                : Task.FromResult(CreateResult(candidate, idempotentReplay: false, requeued: true));
        }
    }
}
