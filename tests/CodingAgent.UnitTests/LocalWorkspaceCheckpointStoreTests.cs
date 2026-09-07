using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Workspaces;

namespace CodingAgent.UnitTests;

public sealed class LocalWorkspaceCheckpointStoreTests
{
    [Fact]
    public async Task BeginCleanup_RequiresActiveCheckpoint()
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.RestrictedCopy);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation,
                new WorkspaceCleanupIntent { Mode = WorkspaceCleanupMode.Delete }));

        var snapshot = await store.AcquireAsync(fixture.Lease, fixture.Definition.RunAttemptId);
        Assert.Equal(WorkspaceCheckpointState.Creating, snapshot.State);
        Assert.Null(snapshot.CleanupIntent);
    }

    [Fact]
    public async Task BeginCleanup_FreezesExactIntentAcrossPendingAndCleanedStates()
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.GitWorktree);
        var store = new LocalWorkspaceCheckpointStore();
        var markerHash = new string('c', 64);
        var intent = new WorkspaceCleanupIntent
        {
            Mode = WorkspaceCleanupMode.Delete,
            GitBranchHeadObjectId = new string('d', 40)
        };
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        await store.ActivateAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            markerHash);

        var pending = await store.BeginCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            intent);
        var duplicate = await store.BeginCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            intent);

        Assert.Equal(WorkspaceCheckpointState.CleanupPending, pending.State);
        Assert.Equal(intent, pending.CleanupIntent);
        Assert.Equal(pending, duplicate);
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation,
                intent with { Mode = WorkspaceCleanupMode.PreserveGitBranch }));

        await store.DispatchGitWorktreeRemovalAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        await store.ConfirmGitWorktreeRemovedAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        await store.DispatchGitBranchDeletionAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        var cleaned = await store.CompleteCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        Assert.Equal(intent, cleaned.CleanupIntent);
        Assert.Equal(cleaned, await store.BeginCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            intent));
    }

    [Fact]
    public async Task GitDispatchStateMachine_RequiresOrderedDurableTransitions()
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.GitWorktree);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);

        var dispatched = await store.DispatchGitWorktreeCreationAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        Assert.Equal(WorkspaceCheckpointState.GitWorktreeCreateDispatched, dispatched.State);
        Assert.Equal(dispatched, await store.DispatchGitWorktreeCreationAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation));

        await store.ActivateAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new string('c', 64));
        var intent = new WorkspaceCleanupIntent
        {
            Mode = WorkspaceCleanupMode.Delete,
            GitBranchHeadObjectId = new string('d', 40)
        };
        await store.BeginCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            intent);

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.DispatchGitBranchDeletionAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.CompleteCleanupAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation));

        await store.DispatchGitWorktreeRemovalAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        await store.ConfirmGitWorktreeRemovedAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        await store.DispatchGitBranchDeletionAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        var cleaned = await store.CompleteCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);

        Assert.Equal(WorkspaceCheckpointState.Cleaned, cleaned.State);
    }

    [Fact]
    public async Task GitDispatchTransitions_RejectStaleFencingTokensWithoutAdvancingState()
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.GitWorktree);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);

        var createOwner = fixture.Lease with
        {
            LeaseOwner = "worker-create",
            FencingToken = fixture.Lease.FencingToken + 1
        };
        await store.AcquireAsync(createOwner, fixture.Definition.RunAttemptId);
        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            store.DispatchGitWorktreeCreationAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation));
        Assert.Equal(
            WorkspaceCheckpointState.Creating,
            (await store.AcquireAsync(createOwner, fixture.Definition.RunAttemptId)).State);

        await store.DispatchGitWorktreeCreationAsync(
            createOwner,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        await store.ActivateAsync(
            createOwner,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new string('c', 64));
        await store.BeginCleanupAsync(
            createOwner,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new WorkspaceCleanupIntent
            {
                Mode = WorkspaceCleanupMode.Delete,
                GitBranchHeadObjectId = new string('d', 40)
            });

        var removalOwner = createOwner with
        {
            LeaseOwner = "worker-removal",
            FencingToken = createOwner.FencingToken + 1
        };
        await store.AcquireAsync(removalOwner, fixture.Definition.RunAttemptId);
        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            store.DispatchGitWorktreeRemovalAsync(
                createOwner,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation));
        Assert.Equal(
            WorkspaceCheckpointState.CleanupPending,
            (await store.AcquireAsync(removalOwner, fixture.Definition.RunAttemptId)).State);
        await store.DispatchGitWorktreeRemovalAsync(
            removalOwner,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);

        var confirmOwner = removalOwner with
        {
            LeaseOwner = "worker-confirm",
            FencingToken = removalOwner.FencingToken + 1
        };
        await store.AcquireAsync(confirmOwner, fixture.Definition.RunAttemptId);
        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            store.ConfirmGitWorktreeRemovedAsync(
                removalOwner,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation));
        Assert.Equal(
            WorkspaceCheckpointState.GitWorktreeRemovalDispatched,
            (await store.AcquireAsync(confirmOwner, fixture.Definition.RunAttemptId)).State);
        await store.ConfirmGitWorktreeRemovedAsync(
            confirmOwner,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);

        var branchOwner = confirmOwner with
        {
            LeaseOwner = "worker-branch",
            FencingToken = confirmOwner.FencingToken + 1
        };
        await store.AcquireAsync(branchOwner, fixture.Definition.RunAttemptId);
        await Assert.ThrowsAsync<WorkspaceCheckpointConcurrencyException>(() =>
            store.DispatchGitBranchDeletionAsync(
                confirmOwner,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation));
        Assert.Equal(
            WorkspaceCheckpointState.GitWorktreeRemoved,
            (await store.AcquireAsync(branchOwner, fixture.Definition.RunAttemptId)).State);
        Assert.Equal(
            WorkspaceCheckpointState.GitBranchDeletionDispatched,
            (await store.DispatchGitBranchDeletionAsync(
                branchOwner,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation)).State);
    }

    [Fact]
    public async Task GitDispatchStates_RejectRestrictedCopyCheckpoint()
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.RestrictedCopy);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.DispatchGitWorktreeCreationAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation));
    }

    [Fact]
    public async Task PreserveBranchCleanup_CompletesOnlyAfterWorktreeRemovalEvidence()
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.GitWorktree);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        await store.ActivateAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new string('c', 64));
        await store.BeginCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new WorkspaceCleanupIntent
            {
                Mode = WorkspaceCleanupMode.PreserveGitBranch,
                GitBranchHeadObjectId = new string('d', 40)
            });

        await store.DispatchGitWorktreeRemovalAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        await store.ConfirmGitWorktreeRemovedAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);
        var cleaned = await store.CompleteCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);

        Assert.Equal(WorkspaceCheckpointState.Cleaned, cleaned.State);
    }

    [Theory]
    [InlineData(WorkspaceCleanupMode.PreserveGitBranch, null)]
    [InlineData(WorkspaceCleanupMode.Delete, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task RestrictedCopyCleanup_RejectsGitModesOrObjectIds(
        WorkspaceCleanupMode mode,
        string? objectId)
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.RestrictedCopy);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        await store.ActivateAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new string('c', 64));

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation,
                new WorkspaceCleanupIntent
                {
                    Mode = mode,
                    GitBranchHeadObjectId = objectId
                }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggg")]
    public async Task GitCleanup_RejectsMissingPartialUppercaseOrNonHexObjectIds(string? objectId)
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.GitWorktree);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        await store.ActivateAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new string('c', 64));

        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.BeginCleanupAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation,
                new WorkspaceCleanupIntent
                {
                    Mode = WorkspaceCleanupMode.Delete,
                    GitBranchHeadObjectId = objectId
                }));
    }

    [Fact]
    public async Task ManualRecovery_AllowsCleanedTransitionAndFreezesReason()
    {
        var fixture = CreateFixture(WorkspaceIsolationKind.RestrictedCopy);
        var store = new LocalWorkspaceCheckpointStore();
        await store.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        await store.ActivateAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new string('c', 64));
        await store.BeginCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            new WorkspaceCleanupIntent { Mode = WorkspaceCleanupMode.Delete });
        await store.CompleteCleanupAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation);

        var manual = await store.MarkManualRecoveryAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            "cleaned-physical-state-invalid");

        Assert.Equal(WorkspaceCheckpointState.ManualRecovery, manual.State);
        Assert.Equal("cleaned-physical-state-invalid", manual.ManualRecoveryReason);
        Assert.Equal(manual, await store.MarkManualRecoveryAsync(
            fixture.Lease,
            fixture.Definition.WorkspaceId,
            fixture.Definition.Generation,
            "cleaned-physical-state-invalid"));
        await Assert.ThrowsAsync<WorkspaceCheckpointException>(() =>
            store.MarkManualRecoveryAsync(
                fixture.Lease,
                fixture.Definition.WorkspaceId,
                fixture.Definition.Generation,
                "different-reason"));
    }

    private static Fixture CreateFixture(WorkspaceIsolationKind kind)
    {
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "checkpoint", runId.ToString("N")));
        var lease = new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            1,
            "worker-1",
            7,
            "unit-worker/v1",
            "unit-orchestrator/v1",
            8);
        var definition = new WorkspaceCheckpointDefinition
        {
            JobId = jobId,
            RunId = runId,
            RunAttemptId = runAttemptId,
            AttemptNo = 1,
            WorkspaceId = Guid.NewGuid(),
            Generation = Guid.NewGuid(),
            CanonicalRoot = root,
            CanonicalSourcePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "source", runId.ToString("N"))),
            SourceIdentity = new string('a', 64),
            Kind = kind,
            ProjectRelativePath = kind == WorkspaceIsolationKind.GitWorktree ? "Project" : ".",
            RepositoryRoot = kind == WorkspaceIsolationKind.GitWorktree ? Path.GetFullPath(Path.Combine(root, "repo")) : null,
            RepositoryIdentity = kind == WorkspaceIsolationKind.GitWorktree ? new string('b', 64) : null,
            WorktreeRoot = kind == WorkspaceIsolationKind.GitWorktree ? root : null,
            TemporaryBranch = kind == WorkspaceIsolationKind.GitWorktree ? $"coding-agent/{runId:N}" : null,
            BaseHeadSha = kind == WorkspaceIsolationKind.GitWorktree ? new string('c', 40) : null,
            SourceBranch = kind == WorkspaceIsolationKind.GitWorktree ? "main" : null,
            SourceStatus = string.Empty
        };
        return new Fixture(lease, definition);
    }

    private sealed record Fixture(
        AgentJournalExecutionLease Lease,
        WorkspaceCheckpointDefinition Definition);
}

