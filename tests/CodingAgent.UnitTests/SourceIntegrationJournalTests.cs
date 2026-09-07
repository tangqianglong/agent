using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Integration;

namespace CodingAgent.UnitTests;

public sealed class SourceIntegrationJournalTests
{
    [Fact]
    public async Task FullPath_ReachesCommittedThroughEveryRequiredPhase()
    {
        var fixture = CreateFixture(commitRequested: true);
        var sut = new LocalSourceIntegrationJournal();
        var snapshot = await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);

        Assert.Equal(SourceIntegrationState.Prepared, snapshot.State);
        Assert.Equal(fixture.Lease, snapshot.LastLease);
        Assert.Equal(1, snapshot.Revision);

        var states = new[]
        {
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied,
            SourceIntegrationState.Validating,
            SourceIntegrationState.Validated,
            SourceIntegrationState.Committing,
            SourceIntegrationState.Committed
        };

        foreach (var target in states)
        {
            var transition = Transition(fixture, snapshot.State, target);
            snapshot = await sut.TransitionAsync(fixture.Lease, transition);
            Assert.Equal(target, snapshot.State);
            Assert.Equal(transition, snapshot.LastTransition);
            Assert.Equal(fixture.Definition, snapshot.Definition);
            Assert.Equal(fixture.Lease.FencingToken, snapshot.LastFencingToken);
        }

        Assert.Equal(7, snapshot.Revision);
        Assert.Equal(fixture.Definition.PostTreeHash, snapshot.PatchAppliedTreeHash);
        Assert.Equal(Hash("validation"), snapshot.ValidationHash);
        Assert.Equal(new string('c', 40), snapshot.CommitSha);
        Assert.Null(snapshot.ManualRecoveryReason);
    }

    [Fact]
    public async Task AtomicCommitPath_PersistsCandidateBeforeCommittedPublication()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdate: true);
        var sut = new LocalSourceIntegrationJournal();
        var snapshot = await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        foreach (var target in new[]
                 {
                     SourceIntegrationState.PatchApplying,
                     SourceIntegrationState.PatchApplied,
                     SourceIntegrationState.Validating,
                     SourceIntegrationState.Validated,
                     SourceIntegrationState.CommitObjectCreating,
                     SourceIntegrationState.RefUpdatePending
                 })
        {
            snapshot = await sut.TransitionAsync(
                fixture.Lease,
                Transition(fixture, snapshot.State, target));
        }

        Assert.Equal(SourceIntegrationState.RefUpdatePending, snapshot.State);
        Assert.Equal(new string('c', 40), snapshot.CommitSha);
        Assert.Null(snapshot.LastTransition!.ObservedTreeHash);
        Assert.Equal(new string('c', 40), snapshot.LastTransition.CommitSha);

        snapshot = await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, SourceIntegrationState.RefUpdatePending, SourceIntegrationState.Committed));

        Assert.Equal(SourceIntegrationState.Committed, snapshot.State);
        Assert.Equal(new string('c', 40), snapshot.CommitSha);
        Assert.Equal(8, snapshot.Revision);
    }

    [Fact]
    public async Task LegacyDefinition_AcceptsNewTargetReferenceProposalWithoutChangingProtocol()
    {
        var fixture = CreateFixture(commitRequested: true);
        var sut = new LocalSourceIntegrationJournal();
        var legacy = await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        var upgradedProposal = fixture.Definition with { TargetReferenceName = "refs/heads/main" };

        var replayed = await sut.GetOrCreateAsync(fixture.Lease, upgradedProposal);

        Assert.Same(legacy, replayed);
        Assert.Null(replayed.Definition.TargetReferenceName);
    }

    [Fact]
    public async Task AtomicDefinition_TargetReferenceDriftOrNonCommitUse_IsRejected()
    {
        var fixture = CreateFixture(commitRequested: true, atomicReferenceUpdate: true);
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);

        await Assert.ThrowsAsync<SourceIntegrationDeterminismException>(() =>
            sut.GetOrCreateAsync(
                fixture.Lease,
                fixture.Definition with { TargetReferenceName = "refs/heads/other" }));

        var nonCommit = CreateFixture();
        var invalidNonCommitDefinition = nonCommit.Definition with { TargetReferenceName = "refs/heads/main" };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new LocalSourceIntegrationJournal().GetOrCreateAsync(nonCommit.Lease, invalidNonCommitDefinition));
    }

    [Fact]
    public async Task Validated_CanFinishWithoutGitCommit()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        var snapshot = await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        foreach (var target in new[]
                 {
                     SourceIntegrationState.PatchApplying,
                     SourceIntegrationState.PatchApplied,
                     SourceIntegrationState.Validating,
                     SourceIntegrationState.Validated
                 })
        {
            snapshot = await sut.TransitionAsync(
                fixture.Lease,
                Transition(fixture, snapshot.State, target));
        }

        var completion = Transition(fixture, SourceIntegrationState.Validated, SourceIntegrationState.Completed);
        snapshot = await sut.TransitionAsync(fixture.Lease, completion);

        Assert.Equal(SourceIntegrationState.Completed, snapshot.State);
        Assert.Equal(fixture.Definition.PostTreeHash, snapshot.CompletionTreeHash);
        Assert.Null(snapshot.CommitSha);
        await Assert.ThrowsAsync<SourceIntegrationTransitionException>(() =>
            sut.TransitionAsync(
                fixture.Lease,
                Transition(fixture, SourceIntegrationState.Completed, SourceIntegrationState.RollingBack)));
    }
    [Fact]
    public async Task ExactTransitionRetry_IsIdempotent_ButChangedPayloadFailsClosed()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        var transition = Transition(
            fixture,
            SourceIntegrationState.Prepared,
            SourceIntegrationState.PatchApplying);

        var first = await sut.TransitionAsync(fixture.Lease, transition);
        var repeated = await sut.TransitionAsync(fixture.Lease, transition);

        Assert.Same(first, repeated);
        Assert.Equal(first.Revision, repeated.Revision);
        Assert.Equal(first.UpdatedAt, repeated.UpdatedAt);

        var changedRetry = transition with { ExpectedState = SourceIntegrationState.PatchApplied };
        await Assert.ThrowsAsync<SourceIntegrationDeterminismException>(() =>
            sut.TransitionAsync(fixture.Lease, changedRetry));
    }

    [Fact]
    public async Task IllegalStateJump_IsRejectedWithoutChangingCheckpoint()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        var prepared = await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);

        await Assert.ThrowsAsync<SourceIntegrationTransitionException>(() =>
            sut.TransitionAsync(
                fixture.Lease,
                Transition(fixture, SourceIntegrationState.Prepared, SourceIntegrationState.PatchApplied)));

        var unchanged = await sut.AcquireAsync(fixture.Lease, fixture.Definition);
        Assert.Same(prepared, unchanged);
        Assert.Equal(SourceIntegrationState.Prepared, unchanged.State);
        Assert.Null(unchanged.LastTransition);
    }

    [Fact]
    public async Task StaleFence_CannotAcquireOrMutateAfterTakeover()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        var takeover = fixture.Lease with
        {
            LeaseOwner = "worker-2",
            FencingToken = fixture.Lease.FencingToken + 1
        };
        await sut.AcquireAsync(takeover, fixture.Definition);

        await Assert.ThrowsAsync<SourceIntegrationConcurrencyException>(() =>
            sut.AcquireAsync(fixture.Lease, fixture.Definition));
        await Assert.ThrowsAsync<SourceIntegrationConcurrencyException>(() =>
            sut.TransitionAsync(
                fixture.Lease,
                Transition(fixture, SourceIntegrationState.Prepared, SourceIntegrationState.PatchApplying)));
    }

    [Fact]
    public async Task HigherFenceTakeover_CanContinueFromDurableState()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, SourceIntegrationState.Prepared, SourceIntegrationState.PatchApplying));
        var takeover = fixture.Lease with
        {
            LeaseOwner = "worker-2",
            FencingToken = fixture.Lease.FencingToken + 1,
            WorkerVersion = "worker-v2"
        };

        var acquired = await sut.AcquireAsync(takeover, fixture.Definition);
        var continued = await sut.TransitionAsync(
            takeover,
            Transition(
                fixture with { Lease = takeover },
                SourceIntegrationState.PatchApplying,
                SourceIntegrationState.PatchApplied));

        Assert.Equal(takeover, acquired.LastLease);
        Assert.Equal(SourceIntegrationState.PatchApplied, continued.State);
        Assert.Equal(takeover, continued.LastTransition!.Lease);
        Assert.True(continued.Revision > acquired.Revision);
    }

    [Fact]
    public async Task DefinitionGenerationOrHashDrift_IsRejectedOnCreateAcquireAndTransition()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);

        var generationDrift = fixture.Definition with { SourceGeneration = Guid.NewGuid() };
        await Assert.ThrowsAsync<SourceIntegrationDeterminismException>(() =>
            sut.GetOrCreateAsync(fixture.Lease, generationDrift));

        var hashDrift = fixture.Definition with { PostTreeHash = Hash("different-post-tree") };
        await Assert.ThrowsAsync<SourceIntegrationDeterminismException>(() =>
            sut.AcquireAsync(fixture.Lease, hashDrift));

        var transitionDrift = Transition(
            fixture with { Definition = fixture.Definition with { PatchSetHash = Hash("different-patch") } },
            SourceIntegrationState.Prepared,
            SourceIntegrationState.PatchApplying);
        await Assert.ThrowsAsync<SourceIntegrationDeterminismException>(() =>
            sut.TransitionAsync(fixture.Lease, transitionDrift));
    }

    [Fact]
    public async Task LeasePayloadDrift_IsRejectedEvenAtTheCurrentFence()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        var ownerDrift = fixture.Lease with { LeaseOwner = "other-worker" };
        var versionDrift = fixture.Lease with { WorkerVersion = "worker-v2" };

        await Assert.ThrowsAsync<SourceIntegrationConcurrencyException>(() =>
            sut.AcquireAsync(ownerDrift, fixture.Definition));
        await Assert.ThrowsAsync<SourceIntegrationConcurrencyException>(() =>
            sut.TransitionAsync(
                fixture.Lease,
                Transition(
                    fixture with { Lease = versionDrift },
                    SourceIntegrationState.Prepared,
                    SourceIntegrationState.PatchApplying)));
    }

    [Fact]
    public async Task RollbackPath_ReachesRolledBackAndCannotResumeForwardProgress()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        var snapshot = await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, SourceIntegrationState.Prepared, SourceIntegrationState.PatchApplying));
        snapshot = await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, snapshot.State, SourceIntegrationState.PatchApplied));
        snapshot = await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, snapshot.State, SourceIntegrationState.RollingBack));
        snapshot = await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, snapshot.State, SourceIntegrationState.RolledBack));

        Assert.Equal(SourceIntegrationState.RolledBack, snapshot.State);
        await Assert.ThrowsAsync<SourceIntegrationTransitionException>(() =>
            sut.TransitionAsync(
                fixture.Lease,
                Transition(fixture, SourceIntegrationState.RolledBack, SourceIntegrationState.PatchApplying)));
    }

    [Theory]
    [InlineData(SourceIntegrationState.Committed)]
    [InlineData(SourceIntegrationState.Completed)]
    [InlineData(SourceIntegrationState.RolledBack)]
    public async Task TerminalEvidenceInvalidation_EscalatesToManualRecoveryAndPreservesReceipts(
        SourceIntegrationState terminalState)
    {
        var commitRequested = terminalState == SourceIntegrationState.Committed;
        var fixture = CreateFixture(commitRequested, atomicReferenceUpdate: commitRequested);
        var sut = new LocalSourceIntegrationJournal();
        var snapshot = await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        var path = terminalState switch
        {
            SourceIntegrationState.Committed => new[]
            {
                SourceIntegrationState.PatchApplying,
                SourceIntegrationState.PatchApplied,
                SourceIntegrationState.Validating,
                SourceIntegrationState.Validated,
                SourceIntegrationState.CommitObjectCreating,
                SourceIntegrationState.RefUpdatePending,
                SourceIntegrationState.Committed
            },
            SourceIntegrationState.Completed =>
            [
                SourceIntegrationState.PatchApplying,
                SourceIntegrationState.PatchApplied,
                SourceIntegrationState.Validating,
                SourceIntegrationState.Validated,
                SourceIntegrationState.Completed
            ],
            SourceIntegrationState.RolledBack =>
            [
                SourceIntegrationState.PatchApplying,
                SourceIntegrationState.PatchApplied,
                SourceIntegrationState.RollingBack,
                SourceIntegrationState.RolledBack
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(terminalState))
        };
        foreach (var target in path)
        {
            snapshot = await sut.TransitionAsync(
                fixture.Lease,
                Transition(fixture, snapshot.State, target));
        }

        var terminalReceipt = snapshot;
        var manual = Transition(
            fixture,
            terminalState,
            SourceIntegrationState.ManualRecovery,
            "terminal-evidence-drift") with
        {
            ObservedTreeHash = Hash("drift:" + terminalState)
        };
        var quarantined = await sut.MarkManualRecoveryAsync(fixture.Lease, manual);
        var exactRetry = await sut.MarkManualRecoveryAsync(fixture.Lease, manual);

        Assert.Same(quarantined, exactRetry);
        Assert.Equal(SourceIntegrationState.ManualRecovery, quarantined.State);
        Assert.Equal("terminal-evidence-drift", quarantined.ManualRecoveryReason);
        Assert.Equal(manual.ObservedTreeHash, quarantined.ManualRecoveryObservedTreeHash);
        Assert.Equal(terminalReceipt.PatchAppliedTreeHash, quarantined.PatchAppliedTreeHash);
        Assert.Equal(terminalReceipt.ValidationHash, quarantined.ValidationHash);
        Assert.Equal(terminalReceipt.CommitSha, quarantined.CommitSha);
        Assert.Equal(terminalReceipt.RollbackTreeHash, quarantined.RollbackTreeHash);
        Assert.Equal(terminalReceipt.CompletionTreeHash, quarantined.CompletionTreeHash);
        Assert.Equal(terminalReceipt.Revision + 1, quarantined.Revision);
        await Assert.ThrowsAsync<SourceIntegrationTransitionException>(() =>
            sut.TransitionAsync(
                fixture.Lease,
                Transition(
                    fixture,
                    SourceIntegrationState.ManualRecovery,
                    SourceIntegrationState.RollingBack)));
    }

    [Fact]
    public async Task TerminalEvidenceInvalidation_WithStaleFenceIsRejected()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        var snapshot = await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        foreach (var target in new[]
                 {
                     SourceIntegrationState.PatchApplying,
                     SourceIntegrationState.PatchApplied,
                     SourceIntegrationState.Validating,
                     SourceIntegrationState.Validated,
                     SourceIntegrationState.Completed
                 })
        {
            snapshot = await sut.TransitionAsync(
                fixture.Lease,
                Transition(fixture, snapshot.State, target));
        }

        var takeover = fixture.Lease with
        {
            LeaseOwner = "worker-takeover",
            FencingToken = fixture.Lease.FencingToken + 1
        };
        await sut.AcquireAsync(takeover, fixture.Definition);
        var staleManual = Transition(
            fixture,
            SourceIntegrationState.Completed,
            SourceIntegrationState.ManualRecovery,
            "terminal-tree-evidence-drift") with
        {
            ObservedTreeHash = Hash("drift")
        };

        await Assert.ThrowsAsync<SourceIntegrationConcurrencyException>(() =>
            sut.MarkManualRecoveryAsync(fixture.Lease, staleManual));
        var current = await sut.GetOrCreateAsync(takeover, fixture.Definition);
        Assert.Equal(SourceIntegrationState.Completed, current.State);
        Assert.Null(current.ManualRecoveryReason);
    }

    [Fact]
    public async Task ManualRecovery_IsTerminalAndOnlyExactRetryIsIdempotent()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, SourceIntegrationState.Prepared, SourceIntegrationState.PatchApplying));
        var manual = Transition(
            fixture,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.ManualRecovery,
            "patch-outcome-unknown");

        var first = await sut.MarkManualRecoveryAsync(fixture.Lease, manual);
        var repeated = await sut.MarkManualRecoveryAsync(fixture.Lease, manual);

        Assert.Same(first, repeated);
        Assert.Equal(SourceIntegrationState.ManualRecovery, repeated.State);
        Assert.Equal("patch-outcome-unknown", repeated.ManualRecoveryReason);

        await Assert.ThrowsAsync<SourceIntegrationDeterminismException>(() =>
            sut.MarkManualRecoveryAsync(
                fixture.Lease,
                manual with { ReasonCode = "different-recovery-reason" }));
        await Assert.ThrowsAsync<SourceIntegrationTransitionException>(() =>
            sut.TransitionAsync(
                fixture.Lease,
                Transition(
                    fixture,
                    SourceIntegrationState.ManualRecovery,
                    SourceIntegrationState.RollingBack)));
    }

    [Fact]
    public async Task CompletionEvidence_MustMatchTheImmutableDefinitionAndTargetPhase()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, SourceIntegrationState.Prepared, SourceIntegrationState.PatchApplying));

        var wrongTree = Transition(
            fixture,
            SourceIntegrationState.PatchApplying,
            SourceIntegrationState.PatchApplied) with
        {
            ObservedTreeHash = fixture.Definition.PreTreeHash
        };
        await Assert.ThrowsAsync<SourceIntegrationDeterminismException>(() =>
            sut.TransitionAsync(fixture.Lease, wrongTree));

        var missingEvidence = new SourceIntegrationTransition
        {
            Definition = fixture.Definition,
            Lease = fixture.Lease,
            ExpectedState = SourceIntegrationState.PatchApplying,
            TargetState = SourceIntegrationState.PatchApplied
        };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.TransitionAsync(fixture.Lease, missingEvidence));

        var patchApplied = await sut.TransitionAsync(
            fixture.Lease,
            Transition(fixture, SourceIntegrationState.PatchApplying, SourceIntegrationState.PatchApplied));
        Assert.Equal(fixture.Definition.PostTreeHash, patchApplied.PatchAppliedTreeHash);
    }

    [Fact]
    public async Task ConcurrentGetOrCreate_WithSamePayloadCreatesOneStableCheckpoint()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        var calls = Enumerable.Range(0, 32)
            .Select(_ => sut.GetOrCreateAsync(fixture.Lease, fixture.Definition))
            .ToArray();

        var snapshots = await Task.WhenAll(calls);

        Assert.All(snapshots, snapshot => Assert.Same(snapshots[0], snapshot));
        Assert.Equal(1, snapshots[0].Revision);
        Assert.Equal(SourceIntegrationState.Prepared, snapshots[0].State);
    }

    [Fact]
    public async Task SameRunAttempt_WithDifferentSourceIds_CreatesIndependentCheckpoints()
    {
        var fixture = CreateFixture();
        var sut = new LocalSourceIntegrationJournal();
        var secondDefinition = fixture.Definition with
        {
            SourceId = Guid.NewGuid(),
            SourceGeneration = Guid.NewGuid(),
            PreTreeHash = Hash("second-pre-tree"),
            PostTreeHash = Hash("second-post-tree"),
            PatchSetHash = Hash("second-patch-set")
        };

        var first = await sut.GetOrCreateAsync(fixture.Lease, fixture.Definition);
        var second = await sut.GetOrCreateAsync(fixture.Lease, secondDefinition);

        Assert.Equal(fixture.Definition, first.Definition);
        Assert.Equal(secondDefinition, second.Definition);
        Assert.Equal(1, first.Revision);
        Assert.Equal(1, second.Revision);
        Assert.NotSame(first, second);
    }

    private static SourceIntegrationTransition Transition(
        Fixture fixture,
        SourceIntegrationState expected,
        SourceIntegrationState target,
        string? reasonCode = null) =>
        new()
        {
            Definition = fixture.Definition,
            Lease = fixture.Lease,
            ExpectedState = expected,
            TargetState = target,
            ObservedTreeHash = target switch
            {
                SourceIntegrationState.PatchApplied or
                SourceIntegrationState.Validated or
                SourceIntegrationState.Committed or
                SourceIntegrationState.Completed => fixture.Definition.PostTreeHash,
                SourceIntegrationState.RolledBack => fixture.Definition.PreTreeHash,
                _ => null
            },
            ValidationHash = target == SourceIntegrationState.Validated ? Hash("validation") : null,
            CommitSha = target is SourceIntegrationState.RefUpdatePending or SourceIntegrationState.Committed
                ? new string('c', 40)
                : null,
            ReasonCode = reasonCode
        };

    private static Fixture CreateFixture(bool commitRequested = false, bool atomicReferenceUpdate = false)
    {
        var definition = new SourceIntegrationDefinition
        {
            JobId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            RunAttemptId = Guid.NewGuid(),
            AttemptNo = 1,
            SourceId = Guid.NewGuid(),
            SourceGeneration = Guid.NewGuid(),
            PreTreeHash = Hash("pre-tree"),
            PostTreeHash = Hash("post-tree"),
            PatchSetHash = Hash("patch-set"),
            CommitRequested = commitRequested,
            BaseCommitSha = commitRequested ? new string('b', 40) : null,
            TargetReferenceName = commitRequested && atomicReferenceUpdate ? "refs/heads/main" : null
        };
        var lease = new AgentJournalExecutionLease(
            definition.JobId,
            definition.RunId,
            definition.RunAttemptId,
            definition.AttemptNo,
            "worker-1",
            17,
            "worker-v1",
            "orchestrator-v1",
            12);
        return new Fixture(definition, lease);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record Fixture(
        SourceIntegrationDefinition Definition,
        AgentJournalExecutionLease Lease);
}




