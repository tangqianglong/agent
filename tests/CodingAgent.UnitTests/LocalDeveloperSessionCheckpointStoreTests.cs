using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Domain.Models;

namespace CodingAgent.UnitTests;

public sealed class LocalDeveloperSessionCheckpointStoreTests
{
    [Fact]
    public async Task Lifecycle_RequiresMaterializationBeforeCompletion()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        var prepared = await store.GetOrCreateAsync(identity.Lease, identity.Definition);

        Assert.Equal(DeveloperSessionCheckpointState.Prepared, prepared.State);
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkCompletedAsync(
                identity.Lease,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                CreateCompletionArtifact()));

        var materialized = await store.MarkMaterializedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);
        var completed = await store.MarkCompletedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration,
            CreateCompletionArtifact());
        var duplicate = await store.MarkCompletedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration,
            CreateCompletionArtifact());

        Assert.Equal(DeveloperSessionCheckpointState.Materialized, materialized.State);
        Assert.Equal(DeveloperSessionCheckpointState.Completed, completed.State);
        Assert.Equal(DeveloperSessionCheckpointState.Completed, duplicate.State);
        Assert.Equal(completed.Definition, duplicate.Definition);
        Assert.Equal(CreateCompletionArtifact(), completed.CompletionArtifact);
        Assert.Equal(completed.CompletionArtifact, duplicate.CompletionArtifact);
    }

    [Fact]
    public async Task GetExisting_MissingSession_ReturnsNull()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();

        var snapshot = await store.GetExistingAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);

        Assert.Null(snapshot);
    }

    [Fact]
    public async Task CompletionArtifact_IsFirstWriteWinsAndSurvivesHigherFenceTakeover()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        var firstArtifact = CreateCompletionArtifact("first committed result");
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        await store.MarkMaterializedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);
        var completed = await store.MarkCompletedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration,
            firstArtifact);
        var takeover = identity.Lease with { LeaseOwner = "developer-worker-b", FencingToken = 12 };

        var acquired = await store.GetExistingAsync(
            takeover,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);
        var reopened = await store.GetOrCreateAsync(takeover, identity.Definition);

        Assert.Equal(firstArtifact, completed.CompletionArtifact);
        Assert.Equal(firstArtifact, acquired!.CompletionArtifact);
        Assert.Equal(firstArtifact, reopened.CompletionArtifact);
        Assert.Equal(12, reopened.LastFencingToken);
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.MarkCompletedAsync(
                takeover,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                CreateCompletionArtifact("conflicting result")));
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkManualRecoveryAsync(
                takeover,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                "operator-override"));
    }

    [Fact]
    public async Task CompletionArtifact_RejectsInvalidSchemaAndHashWithoutChangingCommittedResult()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        var committed = CreateCompletionArtifact("committed");
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        await store.MarkMaterializedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);
        await store.MarkCompletedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration,
            committed);

        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.MarkCompletedAsync(
                identity.Lease,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                committed with
                {
                    SchemaVersion = checked((short)(
                        DeveloperSessionCompletionArtifactProtocol.CurrentSchemaVersion + 1))
                }));
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.MarkCompletedAsync(
                identity.Lease,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                committed with { PatchHash = new string('0', 64) }));
        var persisted = await store.GetExistingAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);

        Assert.Equal(committed, persisted!.CompletionArtifact);
    }

    [Fact]
    public async Task CompletionArtifact_RejectsSemanticCorruptionBeforeStateMutation()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        await store.MarkMaterializedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);
        var forged = CreateSemanticallyInvalidLegacyCompletionArtifact();

        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            store.MarkCompletedAsync(
                identity.Lease,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                forged));

        var unchanged = await store.GetExistingAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);
        Assert.Equal(DeveloperSessionCheckpointState.Materialized, unchanged!.State);
        Assert.Null(unchanged.CompletionArtifact);

        var valid = CreateCompletionArtifact("valid-after-rejection");
        var completed = await store.MarkCompletedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration,
            valid);
        Assert.Equal(DeveloperSessionCheckpointState.Completed, completed.State);
        Assert.Equal(valid, completed.CompletionArtifact);
    }

    [Fact]
    public async Task Takeover_WithUnchangedBaseline_AdvancesFenceButKeepsDefinition()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        var takeover = identity.Lease with { LeaseOwner = "developer-worker-b", FencingToken = 12 };

        var acquired = await store.GetOrCreateAsync(takeover, identity.Definition);

        Assert.Equal(identity.Definition, acquired.Definition);
        Assert.Equal("developer-worker-b", acquired.LastLeaseOwner);
        Assert.Equal(12, acquired.LastFencingToken);
    }

    [Fact]
    public async Task Takeover_WithChangedBaseline_FailsClosed()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        var changed = identity.Definition with
        {
            ParentBaselineFingerprint = new string('b', 64)
        };
        var takeover = identity.Lease with { LeaseOwner = "developer-worker-b", FencingToken = 12 };

        var exception = await Assert.ThrowsAsync<DeveloperSessionBaselineDriftException>(() =>
            store.GetOrCreateAsync(takeover, changed));

        Assert.Equal(identity.Definition.ParentBaselineFingerprint, exception.ExpectedFingerprint);
        Assert.Equal(changed.ParentBaselineFingerprint, exception.ActualFingerprint);
    }

    [Fact]
    public async Task ManualRecovery_IsStickyAcrossTakeover()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        var recovery = await store.MarkManualRecoveryAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration,
            "parent-baseline-drift");
        var takeover = identity.Lease with { LeaseOwner = "developer-worker-b", FencingToken = 12 };
        var acquired = await store.GetOrCreateAsync(takeover, identity.Definition);

        Assert.Equal(DeveloperSessionCheckpointState.ManualRecovery, recovery.State);
        Assert.Equal("parent-baseline-drift", acquired.ManualRecoveryReason);
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkMaterializedAsync(
                takeover,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration));
    }

    [Fact]
    public async Task Aborted_IsFencedTerminalAndStickyAcrossTakeover()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkAbortedAsync(
                identity.Lease,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                "agent-abort"));
        await store.MarkMaterializedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);

        var aborted = await store.MarkAbortedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration,
            "agent-abort");
        var duplicate = await store.MarkAbortedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration,
            "different-retry-reason");
        var takeover = identity.Lease with { LeaseOwner = "developer-worker-b", FencingToken = 12 };
        var changedBaseline = identity.Definition with
        {
            ParentBaselineFingerprint = new string('d', 64)
        };
        var acquired = await store.GetOrCreateAsync(takeover, changedBaseline);

        Assert.Equal(DeveloperSessionCheckpointState.Aborted, aborted.State);
        Assert.Equal("agent-abort", duplicate.TerminationReason);
        Assert.Equal("agent-abort", acquired.TerminationReason);
        Assert.Equal(12, acquired.LastFencingToken);
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkCompletedAsync(
                takeover,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                CreateCompletionArtifact()));
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            store.MarkManualRecoveryAsync(
                takeover,
                identity.Definition.SessionId,
                identity.Definition.SessionGeneration,
                "operator-override"));
    }

    [Fact]
    public async Task GetOrCreate_PersistsExactToolSessionContract()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();

        var snapshot = await store.GetOrCreateAsync(identity.Lease, identity.Definition);

        Assert.Equal(
            DeveloperToolSessionContractProtocol.Current,
            snapshot.Definition.ToolSessionContract);
    }

    [Fact]
    public async Task GetOrCreate_RejectsLegacyUnknownToolSessionContract()
    {
        var identity = CreateIdentity();
        var legacy = identity.Definition with { ToolSessionContract = null };
        var store = new LocalDeveloperSessionCheckpointStore();

        await Assert.ThrowsAsync<DeveloperToolSessionContractCompatibilityException>(() =>
            store.GetOrCreateAsync(identity.Lease, legacy));
    }

    [Fact]
    public async Task GetOrCreate_RejectsToolCatalogDriftWithoutBackfill()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        var drifted = identity.Definition with
        {
            ToolSessionContract = DeveloperToolSessionContractProtocol.Current with
            {
                ToolCatalogSha256 = new string('0', 64)
            }
        };

        await Assert.ThrowsAsync<DeveloperToolSessionContractCompatibilityException>(() =>
            store.GetOrCreateAsync(identity.Lease, drifted));
    }

    private static TestIdentity CreateIdentity()
    {
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        var lease = new AgentJournalExecutionLease(
            jobId,
            runId,
            runAttemptId,
            1,
            "developer-worker-a",
            11,
            "worker/v1",
            "orchestrator/v1",
            8);
        var definition = new DeveloperSessionCheckpointDefinition
        {
            JobId = jobId,
            RunId = runId,
            RunAttemptId = runAttemptId,
            AttemptNo = 1,
            SessionId = Guid.NewGuid(),
            SessionGeneration = Guid.NewGuid(),
            ParentWorkspaceId = Guid.NewGuid(),
            ParentWorkspaceGeneration = Guid.NewGuid(),
            NodeKeyHash = new string('a', 64),
            ParentBaselineFingerprint = new string('c', 64),
            FingerprintSchemaVersion = 1,
            ToolSessionContract = DeveloperToolSessionContractProtocol.Current
        };
        return new TestIdentity(lease, definition);
    }

    private sealed record TestIdentity(
        AgentJournalExecutionLease Lease,
        DeveloperSessionCheckpointDefinition Definition);
    private static DeveloperSessionCompletionArtifact CreateCompletionArtifact(string summary = "completed") =>
        DeveloperSessionCompletionArtifactProtocol.Create(new CodePatch
        {
            WorkItemId = "work-item",
            AuthorRole = "developer",
            Summary = summary
        });

    private static DeveloperSessionCompletionArtifact CreateSemanticallyInvalidLegacyCompletionArtifact()
    {
        var payload = CanonicalJsonV1.Serialize(new CodePatch
        {
            WorkItemId = "work-item",
            AuthorRole = "developer",
            Summary = "canonical envelope with unsafe path",
            Changes =
            [
                new FilePatch
                {
                    FilePath = "src/../secret.cs",
                    Operation = PatchOperation.Create,
                    NewContent = "content"
                }
            ]
        });
        return new DeveloperSessionCompletionArtifact
        {
            SchemaVersion = DeveloperSessionCompletionArtifactProtocol.LegacyNormalizedSchemaVersion,
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };
    }

}

