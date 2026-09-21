using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed partial class RetainedGitReferenceReaperProductionTests
{
    private static readonly DateTimeOffset Now =
        DateTimeOffset.Parse("2026-08-28T04:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task DisabledSweep_DoesNotReadOrMutateDurableState()
    {
        using var fixture = CreateFixture(GitMode.Missing, enabled: false);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(0, 0, 0, 0, 0, 0, 0), result);
        Assert.Equal(0, fixture.Store.ListCalls);
        Assert.Equal(0, fixture.Store.ClaimCalls);
        Assert.Equal(0, fixture.Git.InspectCalls);
    }

    [Fact]
    public async Task AttemptsAtLimit_AreQuarantinedBeforeAnotherGitDispatch()
    {
        using var fixture = CreateFixture(
            GitMode.Found,
            initialAttemptCount: 3,
            maxAttempts: 3);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.ManualRecovery);
        Assert.Equal(0, fixture.Store.ClaimCalls);
        Assert.Equal(1, fixture.Store.ManualRecoveryCalls);
        Assert.Equal("attempts-exhausted", fixture.Store.Current.LastFailureCode);
        Assert.Equal(0, fixture.Git.InspectCalls);
        Assert.Equal(0, fixture.Git.DeleteCalls);
    }

    [Fact]
    public async Task RetryDelay_UsesExponentialBackoffCappedAtConfiguredMaximum()
    {
        using var fixture = CreateFixture(
            GitMode.FailedInspection,
            initialAttemptCount: 5,
            maxAttempts: 20,
            retryBaseDelaySeconds: 5,
            retryMaxDelaySeconds: 20);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Retried);
        Assert.Equal(1, fixture.Store.ScheduleRetryCalls);
        Assert.Equal(Now.AddSeconds(20), fixture.Store.Current.NextAttemptAt);
        Assert.Equal("reference-inspection-failed", fixture.Store.Current.LastFailureCode);
    }

    [Fact]
    public async Task ClaimCompareAndSwapConflict_SkipsGitAndReportsConflict()
    {
        using var fixture = CreateFixture(GitMode.Found, claimConflict: true);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Conflicts);
        Assert.Equal(1, fixture.Store.ClaimCalls);
        Assert.Equal(0, fixture.Git.InspectCalls);
        Assert.Equal(RetainedGitReferenceStatus.Pending, fixture.Store.Current.Status);
    }

    [Fact]
    public async Task CompletionCompareAndSwapConflict_IsNotReportedAsSuccessfulDeletion()
    {
        using var fixture = CreateFixture(GitMode.Missing, terminalTransitionConflict: true);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Conflicts);
        Assert.Equal(0, result.Missing);
        Assert.Equal(1, fixture.Store.CompleteCalls);
        Assert.Equal(RetainedGitReferenceStatus.DeletionDispatched, fixture.Store.Current.Status);
    }

    [Fact]
    public async Task CallerCancellation_StopsBeforeClaimOrGitDispatch()
    {
        using var fixture = CreateFixture(GitMode.Found);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Reaper.SweepAsync(cancellation.Token));

        Assert.Equal(0, fixture.Store.ClaimCalls);
        Assert.Equal(0, fixture.Git.InspectCalls);
    }

    [Fact]
    public async Task CommandTimeout_UsesIndependentBoundedTokenToPersistRetry()
    {
        using var fixture = CreateFixture(
            GitMode.HangingInspection,
            commandTimeoutSeconds: 1,
            retryBaseDelaySeconds: 5,
            retryMaxDelaySeconds: 5);

        var result = await fixture.Reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(1, result.Retried);
        Assert.Equal(1, fixture.Store.ScheduleRetryCalls);
        Assert.False(fixture.Store.LastTransitionTokenWasCancelled);
        Assert.Equal("command-timeout", fixture.Store.Current.LastFailureCode);
        Assert.Equal(Now.AddSeconds(5), fixture.Store.Current.NextAttemptAt);
    }

    [Fact]
    public async Task CursorContinuation_WrapsOnceSoEarlierNewWorkIsNotStarved()
    {
        var definitions = new[]
        {
            CreateDefinition("agent/a", Now.AddMinutes(-4), Guid.Parse("00000000-0000-0000-0000-000000000001")),
            CreateDefinition("agent/b", Now.AddMinutes(-3), Guid.Parse("00000000-0000-0000-0000-000000000002")),
            CreateDefinition("agent/c", Now.AddMinutes(-2), Guid.Parse("00000000-0000-0000-0000-000000000003"))
        };
        var store = new FairStore(definitions.Select(CreateSnapshot));
        var jobs = new MultiJobStore(definitions.Select(CreateJobSnapshot));
        var git = new MissingGitTool();
        using var services = CreateServices(git);
        var reaper = CreateReaper(
            store,
            jobs,
            services,
            new AgentCommitRetentionOptions
            {
                Enabled = true,
                BatchSize = 2,
                QueryPageSize = 1,
                MaxAttempts = 20,
                RetryBaseDelaySeconds = 5,
                RetryMaxDelaySeconds = 20,
                DispatchRecoveryDelaySeconds = 120,
                CommandTimeoutSeconds = 5
            });

        var first = await reaper.SweepAsync(CancellationToken.None);
        var earlier = CreateDefinition(
            "agent/earlier",
            Now.AddMinutes(-5),
            Guid.Parse("00000000-0000-0000-0000-000000000004"));
        store.Add(CreateSnapshot(earlier));
        jobs.Add(CreateJobSnapshot(earlier));
        var second = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(2, first.Examined);
        Assert.Equal(2, second.Examined);
        Assert.Equal(
            new[] { definitions[0].RetentionId, definitions[1].RetentionId, definitions[2].RetentionId, earlier.RetentionId },
            store.ClaimOrder);
        Assert.Equal(4, second.Missing + first.Missing);
    }

    private static Fixture CreateFixture(
        GitMode mode,
        bool enabled = true,
        int initialAttemptCount = 0,
        int maxAttempts = 3,
        int retryBaseDelaySeconds = 5,
        int retryMaxDelaySeconds = 300,
        int commandTimeoutSeconds = 5,
        bool claimConflict = false,
        bool terminalTransitionConflict = false,
        IProjectLockProvider? lockProvider = null)
    {
        var definition = CreateDefinition("agent/test", Now.AddMinutes(-1), Guid.NewGuid());
        var snapshot = CreateSnapshot(definition) with { AttemptCount = initialAttemptCount };
        var store = new ScenarioStore(snapshot)
        {
            ClaimConflict = claimConflict,
            TerminalTransitionConflict = terminalTransitionConflict
        };
        var jobs = new MultiJobStore([CreateJobSnapshot(definition)]);
        var git = new ScenarioGitTool(mode, definition.ExpectedObjectId);
        var services = CreateServices(git, lockProvider);
        var options = new AgentCommitRetentionOptions
        {
            Enabled = enabled,
            RetentionHours = 1,
            BatchSize = 32,
            QueryPageSize = 32,
            RetryBaseDelaySeconds = retryBaseDelaySeconds,
            RetryMaxDelaySeconds = retryMaxDelaySeconds,
            MaxAttempts = maxAttempts,
            DispatchRecoveryDelaySeconds = 120,
            CommandTimeoutSeconds = commandTimeoutSeconds
        };
        return new Fixture(CreateReaper(store, jobs, services, options), store, git, services);
    }

    private static RetainedGitReferenceReaper CreateReaper(
        IRetainedGitReferenceStore store,
        IAgentJobStore jobs,
        ServiceProvider services,
        AgentCommitRetentionOptions options) =>
        new(
            store,
            jobs,
            services.GetRequiredService<IServiceScopeFactory>(),
            options,
            new FixedTimeProvider(Now),
            NullLogger<RetainedGitReferenceReaper>.Instance);

    private static ServiceProvider CreateServices(
        IGitTool git,
        IProjectLockProvider? lockProvider = null) =>
        new ServiceCollection()
            .AddSingleton(lockProvider ?? new StableProjectLockProvider())
            .AddSingleton(git)
            .BuildServiceProvider();

    private static RetainedGitReferenceDefinition CreateDefinition(
        string branch,
        DateTimeOffset readyAt,
        Guid retentionId) =>
        new(
            retentionId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            new string('a', 64),
            "tenant/repository",
            $"refs/heads/{branch}",
            new string('b', 40),
            readyAt,
            readyAt.AddHours(-1));

    private static RetainedGitReferenceSnapshot CreateSnapshot(RetainedGitReferenceDefinition definition) =>
        new(
            definition,
            RetainedGitReferenceStatus.Pending,
            0,
            0,
            definition.ExpiresAt,
            null,
            definition.CreatedAt,
            null,
            null,
            null);

    private static AgentJobSnapshot CreateJobSnapshot(RetainedGitReferenceDefinition definition)
    {
        var branch = definition.ReferenceName["refs/heads/".Length..];
        var approval = new ApprovalCheckpoint
        {
            RepositoryRoot = @"F:\repository",
            SourceLockIdentity = definition.SourceLockIdentity,
            TemporaryBranch = branch,
            CommitSha = definition.ExpectedObjectId,
            WorkspaceRunId = definition.RunId,
            WorkspaceRunAttemptId = definition.RunAttemptId,
            WorkspaceId = definition.WorkspaceId,
            WorkspaceGeneration = definition.WorkspaceGeneration,
            WorkspaceRepositoryIdentity = definition.RepositoryIdentity,
            RetainedBranchContractVersion = 1,
            RetainedBranchRetentionId = definition.RetentionId,
            RetainedBranchExpiresAt = definition.ExpiresAt,
            DecisionStartedAt = definition.CreatedAt,
            Decision = "approved"
        };
        var job = new AgentRunJob
        {
            JobId = definition.JobId,
            Status = AgentJobStatus.Succeeded,
            Result = new AgentRunResult
            {
                RunId = definition.RunId,
                Status = AgentRunStatus.Succeeded,
                Approval = approval
            }
        };
        return new AgentJobSnapshot(job, []);
    }

    private sealed record Fixture(
        RetainedGitReferenceReaper Reaper,
        ScenarioStore Store,
        ScenarioGitTool Git,
        ServiceProvider Services) : IDisposable
    {
        public void Dispose() => Services.Dispose();
    }

    private sealed class ScenarioStore(RetainedGitReferenceSnapshot current) : IRetainedGitReferenceStore
    {
        public RetainedGitReferenceSnapshot Current { get; private set; } = current;
        public bool ClaimConflict { get; init; }
        public bool TerminalTransitionConflict { get; init; }
        public int ListCalls { get; private set; }
        public int ClaimCalls { get; private set; }
        public int ScheduleRetryCalls { get; private set; }
        public int CompleteCalls { get; private set; }
        public int ManualRecoveryCalls { get; private set; }
        public bool LastTransitionTokenWasCancelled { get; private set; }

        public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
            RetainedGitReferenceCursor? after,
            DateTimeOffset now,
            int pageSize,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ListCalls++;
            var ready = Current.Status is RetainedGitReferenceStatus.Pending or RetainedGitReferenceStatus.DeletionDispatched &&
                        Current.NextAttemptAt <= now &&
                        (after is null || RetainedGitReferenceReaper.CompareCursors(Current.Cursor, after) > 0);
            return Task.FromResult<IReadOnlyList<RetainedGitReferenceSnapshot>>(ready ? [Current] : []);
        }

        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset dispatchRecoveryAt,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClaimCalls++;
            if (ClaimConflict || !Matches(retentionId, expectedRevision))
                return Task.FromResult<RetainedGitReferenceSnapshot?>(null);
            Current = Current with
            {
                Status = RetainedGitReferenceStatus.DeletionDispatched,
                Revision = Current.Revision + 1,
                AttemptCount = Current.AttemptCount + 1,
                NextAttemptAt = dispatchRecoveryAt,
                UpdatedAt = now,
                DispatchedAt = now,
                LastFailureCode = null
            };
            return Task.FromResult<RetainedGitReferenceSnapshot?>(Current);
        }

        public Task<bool> TryScheduleRetryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset nextAttemptAt,
            string failureCode,
            CancellationToken cancellationToken)
        {
            ScheduleRetryCalls++;
            LastTransitionTokenWasCancelled = cancellationToken.IsCancellationRequested;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Transition(retentionId, expectedRevision, snapshot => snapshot with
            {
                Revision = snapshot.Revision + 1,
                UpdatedAt = now,
                NextAttemptAt = nextAttemptAt,
                LastFailureCode = failureCode
            }));
        }

        public Task<bool> TryCompleteAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string completionCode,
            CancellationToken cancellationToken)
        {
            CompleteCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            if (TerminalTransitionConflict)
                return Task.FromResult(false);
            return Task.FromResult(Transition(retentionId, expectedRevision, snapshot => snapshot with
            {
                Status = RetainedGitReferenceStatus.Completed,
                Revision = snapshot.Revision + 1,
                UpdatedAt = now,
                CompletedAt = now,
                LastFailureCode = completionCode
            }));
        }

        public Task<bool> TryMarkManualRecoveryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string failureCode,
            CancellationToken cancellationToken)
        {
            ManualRecoveryCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            if (TerminalTransitionConflict)
                return Task.FromResult(false);
            return Task.FromResult(Transition(retentionId, expectedRevision, snapshot => snapshot with
            {
                Status = RetainedGitReferenceStatus.ManualRecovery,
                Revision = snapshot.Revision + 1,
                UpdatedAt = now,
                ManualRecoveryAt = now,
                LastFailureCode = failureCode
            }));
        }

        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(
            RetainedGitReferenceDefinition definition,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(
            DateTimeOffset now,
            int readyCountLimit,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        private bool Matches(Guid id, long revision) =>
            Current.Definition.RetentionId == id && Current.Revision == revision;

        private bool Transition(
            Guid id,
            long revision,
            Func<RetainedGitReferenceSnapshot, RetainedGitReferenceSnapshot> transition)
        {
            if (!Matches(id, revision))
                return false;
            Current = transition(Current);
            return true;
        }
    }

    private sealed class FairStore(IEnumerable<RetainedGitReferenceSnapshot> snapshots) : IRetainedGitReferenceStore
    {
        private readonly Dictionary<Guid, RetainedGitReferenceSnapshot> _snapshots =
            snapshots.ToDictionary(snapshot => snapshot.Definition.RetentionId);
        public List<Guid> ClaimOrder { get; } = [];

        public void Add(RetainedGitReferenceSnapshot snapshot) =>
            _snapshots.Add(snapshot.Definition.RetentionId, snapshot);

        public Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(
            RetainedGitReferenceCursor? after,
            DateTimeOffset now,
            int pageSize,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = _snapshots.Values
                .Where(snapshot =>
                    snapshot.Status is RetainedGitReferenceStatus.Pending or RetainedGitReferenceStatus.DeletionDispatched &&
                    snapshot.NextAttemptAt <= now &&
                    (after is null || RetainedGitReferenceReaper.CompareCursors(snapshot.Cursor, after) > 0))
                .OrderBy(snapshot => snapshot.Cursor.ReadyAt)
                .ThenBy(snapshot => snapshot.Cursor.RetentionId)
                .Take(pageSize)
                .ToArray();
            return Task.FromResult<IReadOnlyList<RetainedGitReferenceSnapshot>>(page);
        }

        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset dispatchRecoveryAt,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_snapshots.TryGetValue(retentionId, out var current) || current.Revision != expectedRevision)
                return Task.FromResult<RetainedGitReferenceSnapshot?>(null);
            ClaimOrder.Add(retentionId);
            current = current with
            {
                Status = RetainedGitReferenceStatus.DeletionDispatched,
                Revision = current.Revision + 1,
                AttemptCount = current.AttemptCount + 1,
                NextAttemptAt = dispatchRecoveryAt,
                UpdatedAt = now,
                DispatchedAt = now
            };
            _snapshots[retentionId] = current;
            return Task.FromResult<RetainedGitReferenceSnapshot?>(current);
        }

        public Task<bool> TryCompleteAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string completionCode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_snapshots.TryGetValue(retentionId, out var current) || current.Revision != expectedRevision)
                return Task.FromResult(false);
            _snapshots[retentionId] = current with
            {
                Status = RetainedGitReferenceStatus.Completed,
                Revision = current.Revision + 1,
                UpdatedAt = now,
                CompletedAt = now,
                LastFailureCode = completionCode
            };
            return Task.FromResult(true);
        }

        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(
            RetainedGitReferenceDefinition definition,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryScheduleRetryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            DateTimeOffset nextAttemptAt,
            string failureCode,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryMarkManualRecoveryAsync(
            Guid retentionId,
            long expectedRevision,
            DateTimeOffset now,
            string failureCode,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(
            DateTimeOffset now,
            int readyCountLimit,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class MultiJobStore(IEnumerable<AgentJobSnapshot> snapshots) : IAgentJobStore
    {
        private readonly List<AgentJobSnapshot> _snapshots = [.. snapshots];

        public void Add(AgentJobSnapshot snapshot) => _snapshots.Add(snapshot);
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>(_snapshots);
        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class StableProjectLockProvider : IProjectLockProvider
    {
        public ValueTask<IProjectLockLease> AcquireAsync(
            ProjectLockRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<IProjectLockLease>(new Lease());
        }

        private sealed class Lease : IProjectLockLease
        {
            public CancellationToken LeaseLostToken => CancellationToken.None;
            public ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private enum GitMode
    {
        Found,
        Missing,
        FailedInspection,
        HangingInspection,
        DeleteConflict,
        RecreatedAfterDelete
    }

    private sealed class ScenarioGitTool(GitMode mode, string expectedObjectId) : IGitTool
    {
        private GitMode _mode = mode;
        private readonly TaskCompletionSource _inspectStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int InspectCalls { get; private set; }
        public int DeleteCalls { get; private set; }

        public Task WaitForInspectStartedAsync(CancellationToken cancellationToken) =>
            _inspectStarted.Task.WaitAsync(cancellationToken);

        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(true);
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(expectedObjectId);
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });
        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected });

        public async Task<GitReferenceInspectionResult> InspectReferenceAsync(
            string repositoryRoot,
            string referenceName,
            CancellationToken cancellationToken)
        {
            InspectCalls++;
            _inspectStarted.TrySetResult();
            if (_mode == GitMode.HangingInspection)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            var recreated = _mode == GitMode.RecreatedAfterDelete && InspectCalls > 1;
            return new GitReferenceInspectionResult
            {
                Status = _mode switch
                {
                    GitMode.Missing => GitInspectionStatus.Missing,
                    GitMode.FailedInspection => GitInspectionStatus.Failed,
                    _ => GitInspectionStatus.Found
                },
                ReferenceName = referenceName,
                ObjectId = _mode switch
                {
                    GitMode.Found or GitMode.DeleteConflict => expectedObjectId,
                    GitMode.RecreatedAfterDelete when recreated => new string('c', 40),
                    GitMode.RecreatedAfterDelete => expectedObjectId,
                    _ => null
                }
            };
        }

        public Task<GitReferenceUpdateResult> DeleteReferenceIfMatchesAsync(
            string repositoryRoot,
            string referenceName,
            string expected,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteCalls++;
            if (_mode == GitMode.DeleteConflict)
            {
                return Task.FromResult(new GitReferenceUpdateResult
                {
                    Status = GitReferenceUpdateStatus.Conflict,
                    ReferenceName = referenceName,
                    ObservedObjectId = new string('c', 40)
                });
            }
            if (_mode == GitMode.RecreatedAfterDelete)
            {
                return Task.FromResult(new GitReferenceUpdateResult
                {
                    Status = GitReferenceUpdateStatus.Updated,
                    ReferenceName = referenceName,
                    ObservedObjectId = expected
                });
            }
            _mode = GitMode.Missing;
            return Task.FromResult(new GitReferenceUpdateResult
            {
                Status = GitReferenceUpdateStatus.Updated,
                ReferenceName = referenceName,
                ObservedObjectId = expected
            });
        }
    }

    private sealed class MissingGitTool : IGitTool
    {
        public Task<bool> IsRepositoryAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(true);
        public Task<string?> GetHeadShaAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);
        public Task<CommandResult> DiffAsync(string projectPath, CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Succeeded });
        public Task<CommandResult> CommitAsync(
            string projectPath,
            string message,
            IReadOnlyCollection<string> relativePaths,
            CancellationToken cancellationToken) =>
            Task.FromResult(new CommandResult { Status = CommandExecutionStatus.Rejected });
        public Task<GitReferenceInspectionResult> InspectReferenceAsync(
            string repositoryRoot,
            string referenceName,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GitReferenceInspectionResult
            {
                Status = GitInspectionStatus.Missing,
                ReferenceName = referenceName
            });
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
