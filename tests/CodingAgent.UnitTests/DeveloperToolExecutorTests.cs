using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperToolExecutorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coding-agent-developer-tool-tests", Guid.NewGuid().ToString("N"));
    private readonly string _source;

    public DeveloperToolExecutorTests()
    {
        _source = Path.Combine(_root, "source");
        Directory.CreateDirectory(Path.Combine(_source, "src"));
    }

    [Fact]
    public Task OpenAsync_WithRelativeWorkspaceRoot_PlacesSessionUnderDockerManagedRoot()
    {
        var workspaceRoot = $"coding-agent-developer-sessions-{Guid.NewGuid():N}";
        return AssertSessionUsesManagedRootAsync(workspaceRoot, deleteManagedRoot: true);
    }

    [Fact]
    public Task OpenAsync_WithAbsoluteWorkspaceRoot_PlacesSessionUnderDockerManagedRoot()
    {
        var workspaceRoot = Path.Combine(_root, "managed-workspaces");
        return AssertSessionUsesManagedRootAsync(workspaceRoot, deleteManagedRoot: false);
    }

    [Fact]
    public async Task DurableSession_CompletedCheckpointReopensWithoutSourceBaselineOrPhysicalWorkspace()
    {
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var cleanup = new RecordingSessionCleanup();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("84abf243-d24d-4f3f-a88d-3a56cd896cee"),
            Guid.Parse("dbf7491c-d348-4c97-b42d-7be3369d6329"),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var lease = CreateLease();
        var definition = CreateCheckpointDefinition(lease, workspace, new string('a', 64), 1);
        var expectedPatch = new CodePatch
        {
            WorkItemId = context.WorkItem.Id,
            AuthorRole = context.WorkItem.RequiredRole,
            Summary = "persisted completion",
            SuggestedCommands = ["dotnet test"]
        };
        await store.GetOrCreateAsync(lease, definition);
        await store.MarkMaterializedAsync(lease, definition.SessionId, definition.SessionGeneration);
        await store.MarkCompletedAsync(
            lease,
            definition.SessionId,
            definition.SessionGeneration,
            DeveloperSessionCompletionArtifactProtocol.Create(expectedPatch));
        Directory.Delete(_source, recursive: true);
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: store,
            baselineFingerprintProvider: new SequenceDeveloperBaselineFingerprintProvider(),
            sessionWorkspaceCleanup: cleanup);

        DeveloperToolSession session;
        using (accessor.Push(lease))
            session = await sut.OpenAsync(context, CancellationToken.None);

        Assert.False(session.OwnsPhysicalWorkspace);
        Assert.True(session.DurableCheckpointManaged);
        Assert.False(session.DurableStepJournalManaged);
        Assert.Equal(DeveloperToolSessionContractProtocol.Current, session.ToolSessionContract);
        Assert.Equal(definition.SessionId, session.DurableSessionId);
        Assert.Equal(definition.SessionGeneration, session.DurableSessionGeneration);
        Assert.Equal(
            DeveloperToolSessionContractProtocol.CreateIdentitySha256(
                definition.SessionId,
                definition.SessionGeneration,
                DeveloperToolSessionContractProtocol.Current),
            session.DurableIdentitySha256);
        Assert.Equal(string.Empty, session.SourcePath);
        Assert.Equal(string.Empty, session.WorkingPath);
        Assert.Equal(expectedPatch.Summary, session.RecoveredPatch!.Summary);
        Assert.False(Directory.Exists(Path.Combine(options.WorkspaceRoot, "developer-sessions")));
        await sut.CloseAsync(session, CancellationToken.None);
        Assert.Empty(cleanup.Paths);
    }

    [Fact]
    public async Task DurableSession_CompletedCheckpointRejectsRecoveredPatchIdentityMismatch()
    {
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("94abf243-d24d-4f3f-a88d-3a56cd896cee"),
            Guid.Parse("ebf7491c-d348-4c97-b42d-7be3369d6329"),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var lease = CreateLease();
        var definition = CreateCheckpointDefinition(lease, workspace, new string('a', 64), 1);
        await store.GetOrCreateAsync(lease, definition);
        await store.MarkMaterializedAsync(lease, definition.SessionId, definition.SessionGeneration);
        await store.MarkCompletedAsync(
            lease,
            definition.SessionId,
            definition.SessionGeneration,
            DeveloperSessionCompletionArtifactProtocol.Create(new CodePatch
            {
                WorkItemId = "different-work-item",
                AuthorRole = context.WorkItem.RequiredRole,
                Summary = "invalid identity"
            }));
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: store,
            baselineFingerprintProvider: new SequenceDeveloperBaselineFingerprintProvider());

        using var scope = accessor.Push(lease);
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            sut.OpenAsync(context, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(options.WorkspaceRoot, "developer-sessions")));
    }

    [Fact]
    public async Task DurableSession_CompletedCheckpointRejectsSemanticallyInvalidPersistedArtifactBeforeMaterialization()
    {
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var accessor = new AgentExecutionLeaseAccessor();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var lease = CreateLease();
        var definition = CreateCheckpointDefinition(lease, workspace, new string('a', 64), 1);
        var invalidPatch = new CodePatch
        {
            WorkItemId = context.WorkItem.Id,
            AuthorRole = context.WorkItem.RequiredRole,
            Summary = "invalid recovered path",
            Changes =
            [
                new FilePatch
                {
                    FilePath = "src/../secret.cs",
                    Operation = PatchOperation.Create,
                    NewContent = "content"
                }
            ]
        };
        var payload = CanonicalJsonV1.Serialize(invalidPatch);
        var artifact = new DeveloperSessionCompletionArtifact
        {
            SchemaVersion = DeveloperSessionCompletionArtifactProtocol.LegacyNormalizedSchemaVersion,
            PatchPayload = payload,
            PatchHash = DeveloperSessionCompletionArtifactProtocol.ComputeSha256(payload)
        };
        var now = DateTimeOffset.UtcNow;
        var checkpoint = new DeveloperSessionCheckpointSnapshot
        {
            Definition = definition,
            State = DeveloperSessionCheckpointState.Completed,
            LastLeaseOwner = lease.LeaseOwner,
            LastFencingToken = lease.FencingToken,
            CompletionArtifact = artifact,
            CreatedAt = now,
            UpdatedAt = now
        };
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: new FixedDeveloperSessionCheckpointStore(checkpoint),
            baselineFingerprintProvider: new SequenceDeveloperBaselineFingerprintProvider());

        using var scope = accessor.Push(lease);
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            sut.OpenAsync(context, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(options.WorkspaceRoot, "developer-sessions")));
    }

    [Fact]
    public async Task DurableSession_ActiveLegacyCheckpointWithoutToolContractFailsClosedBeforeMaterialization()
    {
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var accessor = new AgentExecutionLeaseAccessor();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var lease = CreateLease();
        var definition = CreateCheckpointDefinition(lease, workspace, new string('a', 64), 1) with
        {
            ToolSessionContract = null
        };
        var now = DateTimeOffset.UtcNow;
        var checkpoint = new DeveloperSessionCheckpointSnapshot
        {
            Definition = definition,
            State = DeveloperSessionCheckpointState.Prepared,
            LastLeaseOwner = lease.LeaseOwner,
            LastFencingToken = lease.FencingToken,
            CreatedAt = now,
            UpdatedAt = now
        };
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: new FixedDeveloperSessionCheckpointStore(checkpoint),
            baselineFingerprintProvider: new SequenceDeveloperBaselineFingerprintProvider());

        using var scope = accessor.Push(lease);
        await Assert.ThrowsAsync<DeveloperToolSessionContractCompatibilityException>(() =>
            sut.OpenAsync(context, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(options.WorkspaceRoot, "developer-sessions")));
    }

    [Fact]
    public async Task DurableSession_TakeoverWithUnchangedParentBaseline_UsesFreshPhysicalCopy()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Stable.cs"), "stable\n");
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var fingerprint = new DeveloperSessionBaselineFingerprintProvider(options);
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("44abf243-d24d-4f3f-a88d-3a56cd896cee"),
            Guid.Parse("ebf7491c-d348-4c97-b42d-7be3369d6329"),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: store,
            baselineFingerprintProvider: fingerprint);

        string firstPath;
        using (accessor.Push(CreateLease("worker-a", 1)))
        {
            var first = await sut.OpenAsync(context, CancellationToken.None);
            firstPath = first.WorkingPath;
            Assert.Equal("stable\n", await File.ReadAllTextAsync(Path.Combine(first.WorkingPath, "src", "Stable.cs")));
            await sut.CloseAsync(first, CancellationToken.None);
        }

        using (accessor.Push(CreateLease("worker-b", 2)))
        {
            var second = await sut.OpenAsync(context, CancellationToken.None);
            try
            {
                Assert.NotEqual(firstPath, second.WorkingPath);
                Assert.Equal("stable\n", await File.ReadAllTextAsync(Path.Combine(second.WorkingPath, "src", "Stable.cs")));
            }
            finally
            {
                await sut.CloseAsync(second, CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task DurableSession_AbortedCheckpointIsTerminalAcrossTakeover()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Stable.cs"), "stable\n");
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("74abf243-d24d-4f3f-a88d-3a56cd896cee"),
            Guid.Parse("cbf7491c-d348-4c97-b42d-7be3369d6329"),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: store);

        using (accessor.Push(CreateLease("worker-a", 1)))
        {
            var session = await sut.OpenAsync(context, CancellationToken.None);
            await sut.MarkAbortedAsync(session, "agent-abort", CancellationToken.None);
            await sut.CloseAsync(session, CancellationToken.None);
        }

        using (accessor.Push(CreateLease("worker-b", 2)))
        {
            var exception = await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(
                () => sut.OpenAsync(context, CancellationToken.None));
            Assert.Contains("terminally aborted", exception.Message, StringComparison.Ordinal);
            Assert.Contains("agent-abort", exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DurableSession_CompletedCheckpointReplaysImmutablePatchAcrossTakeover()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Stable.cs"), "stable\n");
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("84abf243-d24d-4f3f-a88d-3a56cd896cee"),
            Guid.Parse("dbf7491c-d348-4c97-b42d-7be3369d6329"),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: store);

        using (accessor.Push(CreateLease("worker-a", 1)))
        {
            var session = await sut.OpenAsync(context, CancellationToken.None);
            var completed = await sut.CreatePatchAsync(session, "done", CancellationToken.None);
            Assert.Equal("done", completed.Summary);
            await sut.CloseAsync(session, CancellationToken.None);
        }

        using (accessor.Push(CreateLease("worker-b", 2)))
        {
            var recovered = await sut.OpenAsync(context, CancellationToken.None);

            Assert.False(recovered.OwnsPhysicalWorkspace);
            Assert.False(recovered.DurableStepJournalManaged);
            Assert.Equal(string.Empty, recovered.WorkingPath);
            Assert.Equal("done", recovered.RecoveredPatch!.Summary);
            await sut.CloseAsync(recovered, CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableSession_TakeoverAfterParentBaselineDrift_FailsClosedBeforeMaterialization()
    {
        var sourceFile = Path.Combine(_source, "src", "Stable.cs");
        await File.WriteAllTextAsync(sourceFile, "baseline\n");
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var fingerprint = new DeveloperSessionBaselineFingerprintProvider(options);
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("55abf243-d24d-4f3f-a88d-3a56cd896cee"),
            Guid.Parse("fbf7491c-d348-4c97-b42d-7be3369d6329"),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: store,
            baselineFingerprintProvider: fingerprint);
        var originalFingerprint = await fingerprint.ComputeAsync(_source, CancellationToken.None);

        using (accessor.Push(CreateLease("worker-a", 1)))
        {
            var first = await sut.OpenAsync(context, CancellationToken.None);
            await sut.CloseAsync(first, CancellationToken.None);
        }

        await File.WriteAllTextAsync(sourceFile, "drifted\n");
        using (accessor.Push(CreateLease("worker-b", 2)))
        {
            var exception = await Assert.ThrowsAsync<DeveloperSessionBaselineDriftException>(
                () => sut.OpenAsync(context, CancellationToken.None));
            Assert.Equal(originalFingerprint, exception.ExpectedFingerprint);
            Assert.NotEqual(exception.ExpectedFingerprint, exception.ActualFingerprint);
        }

        var sessionsRoot = Path.Combine(options.WorkspaceRoot, "developer-sessions");
        Assert.Empty(Directory.Exists(sessionsRoot)
            ? Directory.EnumerateDirectories(sessionsRoot)
            : []);

        await File.WriteAllTextAsync(sourceFile, "baseline\n");
        var lease = CreateLease("worker-c", 3);
        var snapshot = await store.GetOrCreateAsync(
            lease,
            CreateCheckpointDefinition(lease, workspace, originalFingerprint, fingerprint.SchemaVersion),
            CancellationToken.None);
        Assert.Equal(DeveloperSessionCheckpointState.ManualRecovery, snapshot.State);
        Assert.Equal("parent-baseline-drift", snapshot.ManualRecoveryReason);
    }

    [Fact]
    public async Task DurableSession_SourceChangesDuringCopy_QuarantinesLogicalSession()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Stable.cs"), "baseline\n");
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var baseline = new string('a', 64);
        var fingerprint = new SequenceDeveloperBaselineFingerprintProvider(
            baseline,
            baseline,
            new string('b', 64));
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("65abf243-d24d-4f3f-a88d-3a56cd896cee"),
            Guid.Parse("abf7491c-d348-4c97-b42d-7be3369d6329"),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var (sut, _) = CreateSut(
            options: options,
            executionLeaseAccessor: accessor,
            sessionCheckpointStore: store,
            baselineFingerprintProvider: fingerprint);
        var lease = CreateLease("worker-a", 1);

        using (accessor.Push(lease))
        {
            await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(
                () => sut.OpenAsync(context, CancellationToken.None));
        }

        var snapshot = await store.GetOrCreateAsync(
            lease,
            CreateCheckpointDefinition(lease, workspace, baseline, fingerprint.SchemaVersion),
            CancellationToken.None);
        Assert.Equal(DeveloperSessionCheckpointState.ManualRecovery, snapshot.State);
        Assert.Equal("materialized-baseline-mismatch", snapshot.ManualRecoveryReason);
        var sessionsRoot = Path.Combine(options.WorkspaceRoot, "developer-sessions");
        Assert.Empty(Directory.Exists(sessionsRoot)
            ? Directory.EnumerateDirectories(sessionsRoot)
            : []);
    }

    [Fact]
    public async Task ApplyTextEdits_CreatesUpdatesDeletes_AndProducesCompatiblePatch()
    {
        File.WriteAllText(Path.Combine(_source, "src", "Update.cs"), "one\ntwo\nthree\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_source, "src", "Delete.cs"), "remove me\n", new UTF8Encoding(false));
        var updateHash = Hash("one\ntwo\nthree\n");
        var deleteHash = Hash("remove me\n");
        var (sut, _) = CreateSut();
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            var observation = await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "new file\n", Reason = "create" },
                    new TextEdit { FilePath = "src/Update.cs", Operation = PatchOperation.Update, ExpectedFileHash = updateHash, OldText = "two", Replacement = "TWO", Reason = "update" },
                    new TextEdit { FilePath = "src/Delete.cs", Operation = PatchOperation.Delete, ExpectedFileHash = deleteHash, Reason = "delete" }
                ]
            }, CancellationToken.None);

            Assert.True(observation.Success);
            Assert.Equal(3, observation.Edits.Count);
            Assert.Equal("one\nTWO\nthree\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src", "Update.cs")));
            Assert.Equal("new file\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src", "New.cs")));
            Assert.False(File.Exists(Path.Combine(session.WorkingPath, "src", "Delete.cs")));

            var patch = await sut.CreatePatchAsync(session, "safe edits", CancellationToken.None);
            Assert.Equal(3, patch.Changes.Count);
            Assert.Contains(patch.Changes, x => x.FilePath == "src/New.cs" && x.Operation == PatchOperation.Create && x.UnifiedDiff.Contains("+++ b/src/New.cs", StringComparison.Ordinal));
            Assert.Contains(patch.Changes, x => x.FilePath == "src/Update.cs" && x.Operation == PatchOperation.Update && x.OriginalContentHash == updateHash);
            Assert.Contains(patch.Changes, x => x.FilePath == "src/Delete.cs" && x.Operation == PatchOperation.Delete && x.NewContent is null);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ApplyTextEdits_CoalescesRepeatedEditsAgainstSessionBaseline()
    {
        const string originalExisting = "alpha\n";
        const string firstExisting = "ALPHA\n";
        const string finalExisting = "ALPHA beta\n";
        const string created = "class NewType {}\n";
        const string finalCreated = "class NewType { public int Value { get; init; } }\n";
        File.WriteAllText(Path.Combine(_source, "src", "Existing.cs"), originalExisting, new UTF8Encoding(false));
        var (sut, _) = CreateSut();
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = created, Reason = "create" },
                    new TextEdit { FilePath = "src/Existing.cs", Operation = PatchOperation.Update, ExpectedFileHash = Hash(originalExisting), OldText = "alpha", Replacement = "ALPHA", Reason = "first update" }
                ]
            }, CancellationToken.None);

            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Update, ExpectedFileHash = Hash(created), OldText = "{}", Replacement = "{ public int Value { get; init; } }", Reason = "refine create" },
                    new TextEdit { FilePath = "src/Existing.cs", Operation = PatchOperation.Update, ExpectedFileHash = Hash(firstExisting), OldText = "ALPHA", Replacement = "ALPHA beta", Reason = "second update" }
                ]
            }, CancellationToken.None);

            var patch = await sut.CreatePatchAsync(session, "coalesced edits", CancellationToken.None);
            var createdChange = Assert.Single(patch.Changes, x => x.FilePath == "src/New.cs");
            Assert.Equal(PatchOperation.Create, createdChange.Operation);
            Assert.Null(createdChange.OriginalContent);
            Assert.Null(createdChange.OriginalContentHash);
            Assert.Equal(finalCreated, createdChange.NewContent);

            var updatedChange = Assert.Single(patch.Changes, x => x.FilePath == "src/Existing.cs");
            Assert.Equal(PatchOperation.Update, updatedChange.Operation);
            Assert.Equal(originalExisting, updatedChange.OriginalContent);
            Assert.Equal(Hash(originalExisting), updatedChange.OriginalContentHash);
            Assert.Equal(finalExisting, updatedChange.NewContent);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetDiff_DurableSessionIssuesReceiptForExactNonEmptyPatchAndDetectsPatchDrift()
    {
        const string baseline = "alpha\n";
        await File.WriteAllTextAsync(
            Path.Combine(_source, "src", "Update.cs"),
            baseline,
            new UTF8Encoding(false));
        var workspace = CreateCommandWorkspace();
        var inspection = DeveloperDurableOperationContextFactory.CreateInspectionAction(
            "developer/step-1/candidate-1",
            2,
            workspace);
        var (sut, _) = CreateSut();
        var opened = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/Update.cs",
                        Operation = PatchOperation.Update,
                        ExpectedFileHash = Hash(baseline),
                        OldText = "alpha",
                        Replacement = "ALPHA"
                    }
                ]
            }, CancellationToken.None);

            var observation = await sut.ExecuteAsync(
                session,
                new GetDiffAction(),
                inspection,
                CancellationToken.None);

            Assert.True(observation.Success);
            Assert.True(observation.ProducedNewInformation);
            Assert.Equal(["src/Update.cs"], observation.Files);
            var receipt = Assert.IsType<DeveloperPatchVerificationReceipt>(observation.PatchVerification);
            Assert.Equal(DeveloperPatchVerificationReceiptProtocol.CurrentSchemaVersion, receipt.SchemaVersion);
            Assert.Equal(1, receipt.ChangeCount);
            Assert.Equal(session.ExpectedWorkspaceSnapshotSha256, receipt.WorkspaceSnapshotSha256);
            Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
                receipt,
                session.DurableIdentitySha256!,
                inspection.ForAction("getdiff"),
                session.Changes.Values.ToArray(),
                session.ExpectedWorkspaceSnapshotSha256!));

            session.Changes["src/Update.cs"].NewContent = "drifted after receipt\n";
            Assert.False(DeveloperPatchVerificationReceiptProtocol.Matches(
                receipt,
                session.DurableIdentitySha256!,
                inspection.ForAction("getdiff"),
                session.Changes.Values.ToArray()));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetDiff_AfterCompleteRevertReturnsEmptyReceiptAndCannotRepresentAProductionPatch()
    {
        const string baseline = "alpha\n";
        const string changed = "ALPHA\n";
        await File.WriteAllTextAsync(
            Path.Combine(_source, "src", "Update.cs"),
            baseline,
            new UTF8Encoding(false));
        var workspace = CreateCommandWorkspace();
        var inspection = DeveloperDurableOperationContextFactory.CreateInspectionAction(
            "developer/step-1/candidate-1",
            3,
            workspace);
        var (sut, _) = CreateSut();
        var opened = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/Update.cs",
                        Operation = PatchOperation.Update,
                        ExpectedFileHash = Hash(baseline),
                        OldText = "alpha",
                        Replacement = "ALPHA"
                    }
                ]
            }, CancellationToken.None);
            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/Update.cs",
                        Operation = PatchOperation.Update,
                        ExpectedFileHash = Hash(changed),
                        OldText = "ALPHA",
                        Replacement = "alpha"
                    }
                ]
            }, CancellationToken.None);

            var observation = await sut.ExecuteAsync(
                session,
                new GetDiffAction(),
                inspection,
                CancellationToken.None);

            Assert.False(observation.Success);
            Assert.False(observation.ProducedNewInformation);
            Assert.Empty(observation.Files);
            Assert.Empty(session.Changes);
            Assert.Equal(baseline, await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src", "Update.cs")));
            var receipt = Assert.IsType<DeveloperPatchVerificationReceipt>(observation.PatchVerification);
            Assert.Equal(0, receipt.ChangeCount);
            Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
                receipt,
                session.DurableIdentitySha256!,
                inspection.ForAction("getdiff"),
                Array.Empty<FilePatch>()));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ApplyTextEdits_RejectsHashConflictAndAmbiguousOldText()
    {
        const string content = "same\nsame\n";
        File.WriteAllText(Path.Combine(_source, "src", "A.cs"), content, new UTF8Encoding(false));
        var (sut, _) = CreateSut();
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits = [new TextEdit { FilePath = "src/A.cs", Operation = PatchOperation.Update, ExpectedFileHash = "BAD", OldText = "same", Replacement = "changed" }]
            }, CancellationToken.None));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits = [new TextEdit { FilePath = "src/A.cs", Operation = PatchOperation.Update, ExpectedFileHash = Hash(content), OldText = "same", Replacement = "changed" }]
            }, CancellationToken.None));
            Assert.Contains("多个匹配", error.Message, StringComparison.Ordinal);
            Assert.Equal(content, await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src", "A.cs")));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ReadTools_CanInspectIndexedNonSensitiveDependencies_ButCannotWriteOrReadSensitiveFiles()
    {
        Directory.CreateDirectory(Path.Combine(_source, "shared"));
        File.WriteAllText(Path.Combine(_source, "shared", "Contracts.cs"), "public interface IContract {}\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_source, "shared", "Secrets.cs"), "const string ApiKey = \"redacted\";\n", new UTF8Encoding(false));
        var index = new ProjectIndex
        {
            ProjectPath = _source,
            Files =
            [
                new ProjectFileEntry { RelativePath = "shared/Contracts.cs", Content = "public interface IContract {}\n", ContentHash = Hash("public interface IContract {}\n") },
                new ProjectFileEntry { RelativePath = "shared/Secrets.cs", Content = "[SENSITIVE CONTENT REDACTED FROM LLM CONTEXT]", ContentHash = "SECRET", IsSensitive = true }
            ]
        };
        var (sut, _) = CreateSut();
        var session = await sut.OpenAsync(CreateContext(index), CancellationToken.None);

        try
        {
            var read = await sut.ExecuteAsync(session, new ReadFileAction { FilePath = "shared/Contracts.cs" }, CancellationToken.None);
            Assert.True(read.Success);
            Assert.Contains("IContract", read.Content, StringComparison.Ordinal);

            var listed = await sut.ExecuteAsync(session, new ListFilesAction { PathGlob = "shared/**" }, CancellationToken.None);
            Assert.Contains("shared/Contracts.cs", listed.Files);
            Assert.DoesNotContain("shared/Secrets.cs", listed.Files);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                sut.ExecuteAsync(session, new ReadFileAction { FilePath = "shared/Secrets.cs" }, CancellationToken.None));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                sut.ExecuteAsync(session, new ApplyTextEditsAction
                {
                    Edits = [new TextEdit { FilePath = "shared/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                }, CancellationToken.None));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }


    [Fact]
    public async Task SearchAndList_RejectProjectTreeEntryBudgetPlusOneWithoutLeakingWorkspace()
    {
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "bounded-tree-workspaces"),
            MaxProjectTreeEntries = 1,
            MaxWorkspaceFiles = 1
        };
        var (sut, _) = CreateSut(options: options);
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(session.WorkingPath, "src", "A.cs"), "class A { }");

            var listError = await Assert.ThrowsAsync<IOException>(() =>
                sut.ExecuteAsync(session, new ListFilesAction(), CancellationToken.None));
            var searchError = await Assert.ThrowsAsync<IOException>(() =>
                sut.ExecuteAsync(session, new SearchTextAction { Query = "not-present" }, CancellationToken.None));

            Assert.Equal(SafeFileTree.EntryLimitExceededMessage, listError.Message);
            Assert.Equal(listError.Message, searchError.Message);
            Assert.DoesNotContain(session.WorkingPath, listError.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(session.WorkingPath, searchError.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task SearchAndList_DoNotTraverseDirectoryLinks()
    {
        var outside = Path.Combine(_root, "outside-readable-tree");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "Secret.cs"), "outside-tree-needle");
        var (sut, _) = CreateSut();
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        var link = Path.Combine(session.WorkingPath, "src", "linked-directory");
        if (!FileSecurityTestHelpers.TryCreateDirectoryJunctionOrSymbolicLink(link, outside))
        {
            await sut.CloseAsync(session, CancellationToken.None);
            return;
        }

        try
        {
            var listed = await sut.ExecuteAsync(
                session,
                new ListFilesAction { PathGlob = "src/**" },
                CancellationToken.None);
            var searched = await sut.ExecuteAsync(
                session,
                new SearchTextAction { Query = "outside-tree-needle", PathGlob = "src/**" },
                CancellationToken.None);

            Assert.DoesNotContain(listed.Files, file =>
                file.Contains("linked-directory", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("outside-tree-needle", searched.Content, StringComparison.Ordinal);
            Assert.Empty(searched.Files);
        }
        finally
        {
            FileSecurityTestHelpers.DeleteDirectoryLinkIfPresent(link);
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ModelFileReads_RejectOversizedExactReads_AndSearchSkipsOversizedCandidates()
    {
        const string smallContent = "public class Small { // bounded-needle }\n";
        var largeContent = "// oversized-only-needle\n" + new string('x', 128);
        File.WriteAllText(Path.Combine(_source, "src", "Small.cs"), smallContent, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_source, "src", "Large.cs"), largeContent, new UTF8Encoding(false));
        var index = new ProjectIndex
        {
            ProjectPath = _source,
            Files =
            [
                new ProjectFileEntry { RelativePath = "src/Small.cs", Content = smallContent, ContentHash = Hash(smallContent) },
                new ProjectFileEntry { RelativePath = "src/Large.cs", Content = largeContent, ContentHash = Hash(largeContent) }
            ]
        };
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "bounded-model-read-workspaces"),
            MaxIndexFileBytes = 64
        };
        var (sut, _) = CreateSut(options: options);
        var session = await sut.OpenAsync(CreateContext(index), CancellationToken.None);

        try
        {
            var readError = await Assert.ThrowsAsync<IOException>(() =>
                sut.ExecuteAsync(session, new ReadFileAction { FilePath = "src/Large.cs" }, CancellationToken.None));
            var rangeError = await Assert.ThrowsAsync<IOException>(() =>
                sut.ExecuteAsync(session, new ReadFileRangeAction
                {
                    FilePath = "src/Large.cs",
                    StartLine = 1,
                    EndLine = 1
                }, CancellationToken.None));
            Assert.Equal("文件超过允许的模型读取大小限制，已拒绝读取。", readError.Message);
            Assert.Equal(readError.Message, rangeError.Message);
            Assert.DoesNotContain(session.WorkingPath, readError.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(session.ReadFiles);

            var search = await sut.ExecuteAsync(session, new SearchTextAction
            {
                Query = "needle",
                PathGlob = "src/**",
                Limit = 10
            }, CancellationToken.None);
            Assert.True(search.Success);
            Assert.Contains("bounded-needle", search.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("oversized-only-needle", search.Content, StringComparison.Ordinal);
            Assert.Contains("src/Small.cs", search.Files);
            Assert.DoesNotContain("src/Large.cs", search.Files);
            Assert.Empty(session.ReadFiles);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ApplyTextEdits_RejectsOverlappingRangesAndAllowedPathEscape()
    {
        const string content = "abcdef\n";
        File.WriteAllText(Path.Combine(_source, "src", "A.cs"), content, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_source, "outside.txt"), "secret", new UTF8Encoding(false));
        var (sut, _) = CreateSut();
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            var overlap = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit { FilePath = "src/A.cs", ExpectedFileHash = Hash(content), StartLine = 1, StartColumn = 1, EndLine = 1, EndColumn = 4, Replacement = "X" },
                    new TextEdit { FilePath = "src/A.cs", ExpectedFileHash = Hash(content), StartLine = 1, StartColumn = 3, EndLine = 1, EndColumn = 6, Replacement = "Y" }
                ]
            }, CancellationToken.None));
            Assert.Contains("重叠", overlap.Message, StringComparison.Ordinal);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new ReadFileAction { FilePath = "outside.txt" }, CancellationToken.None));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new ReadFileAction { FilePath = "../secret.txt" }, CancellationToken.None));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ApplyTextEdits_PreservesUtf16BomAndCrLf()
    {
        var target = Path.Combine(_source, "src", "Unicode.cs");
        await File.WriteAllTextAsync(target, "alpha\r\nbeta\r\n", new UnicodeEncoding(false, true));
        var (sut, _) = CreateSut();
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits = [new TextEdit { FilePath = "src/Unicode.cs", ExpectedFileHash = Hash("alpha\r\nbeta\r\n"), OldText = "beta", Replacement = "BETA" }]
            }, CancellationToken.None);

            var bytes = await File.ReadAllBytesAsync(Path.Combine(session.WorkingPath, "src", "Unicode.cs"));
            Assert.True(bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xFE);
            Assert.Equal("alpha\r\nBETA\r\n", Encoding.Unicode.GetString(bytes.AsSpan(2)));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }


    [Fact]
    public async Task Build_SuccessfulCommandThatMutatesSourceFailsClosedWithoutReceipt()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Update.cs"), "baseline\n");
        var workspace = CreateCommandWorkspace();
        var context = CreateContext() with { CommandWorkspace = workspace };
        var command = CreateCommandOperation(workspace, "developer/command/source-drift-build");
        var dotnet = new RecordingDotnetTool
        {
            OnCommand = (name, workingPath) =>
            {
                if (name == "build")
                    File.WriteAllText(Path.Combine(workingPath, "src", "Update.cs"), "mutated by build\n");
            }
        };
        var (sut, _) = CreateSut(dotnet);
        var opened = await sut.OpenAsync(context, CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var observation = await sut.ExecuteAsync(
                session,
                new BuildAction(),
                command,
                CancellationToken.None);

            Assert.False(observation.Success);
            Assert.Null(observation.CommandVerification);
            Assert.Contains("快照发生漂移", observation.Summary, StringComparison.Ordinal);
            Assert.Equal(["restore", "build"], dotnet.Calls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Test_SuccessfulCommandThatMutatesSourceFailsClosedWithoutReceipt()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Update.cs"), "baseline\n");
        var workspace = CreateCommandWorkspace();
        var context = CreateContext() with { CommandWorkspace = workspace };
        var command = CreateCommandOperation(workspace, "developer/command/source-drift-test");
        var dotnet = new RecordingDotnetTool
        {
            OnCommand = (name, workingPath) =>
            {
                if (name == "test")
                    File.WriteAllText(Path.Combine(workingPath, "src", "Update.cs"), "mutated by test\n");
            }
        };
        var (sut, _) = CreateSut(dotnet);
        var opened = await sut.OpenAsync(context, CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var observation = await sut.ExecuteAsync(
                session,
                new TestAction(),
                command,
                CancellationToken.None);

            Assert.False(observation.Success);
            Assert.Null(observation.CommandVerification);
            Assert.Contains("快照发生漂移", observation.Summary, StringComparison.Ordinal);
            Assert.Equal(["test"], dotnet.Calls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Test_GeneratedOutputDirectoriesDoNotInvalidateSnapshotBoundReceipt()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Update.cs"), "baseline\n");
        var workspace = CreateCommandWorkspace();
        var context = CreateContext() with { CommandWorkspace = workspace };
        var command = CreateCommandOperation(workspace, "developer/command/generated-output-test");
        var dotnet = new RecordingDotnetTool
        {
            OnCommand = (name, workingPath) =>
            {
                if (name != "test") return;
                foreach (var relative in new[]
                {
                    "bin/Release/net10.0/output.dll",
                    "obj/Release/net10.0/generated.g.cs",
                    "TestResults/results.trx"
                })
                {
                    var path = Path.Combine(workingPath, relative.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, relative);
                }
            }
        };
        var (sut, _) = CreateSut(dotnet);
        var opened = await sut.OpenAsync(context, CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);
        var expectedSnapshot = session.ExpectedWorkspaceSnapshotSha256;

        try
        {
            var observation = await sut.ExecuteAsync(
                session,
                new TestAction(),
                command,
                CancellationToken.None);

            Assert.True(observation.Success);
            var receipt = Assert.IsType<DeveloperCommandVerificationReceipt>(observation.CommandVerification);
            Assert.Equal(expectedSnapshot, receipt.WorkspaceSnapshotSha256);
            Assert.True(DeveloperCommandVerificationReceiptProtocol.Matches(
                receipt,
                "test",
                session.DurableIdentitySha256!,
                command.ForAction("test"),
                observation.Command!,
                expectedSnapshot!));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetDiff_AfterVerifiedTestRejectsOutOfBandSourceMutation()
    {
        const string baseline = "alpha\n";
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Update.cs"), baseline);
        var workspace = CreateCommandWorkspace();
        var context = CreateContext() with { CommandWorkspace = workspace };
        var testOperation = CreateCommandOperation(workspace, "developer/command/test-before-drift");
        var inspection = DeveloperDurableOperationContextFactory.CreateInspectionAction(
            "developer/step-1/candidate-1",
            4,
            workspace);
        var (sut, _) = CreateSut();
        var opened = await sut.OpenAsync(context, CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/Update.cs",
                        Operation = PatchOperation.Update,
                        ExpectedFileHash = Hash(baseline),
                        OldText = "alpha",
                        Replacement = "ALPHA"
                    }
                ]
            }, CancellationToken.None);
            var test = await sut.ExecuteAsync(
                session,
                new TestAction(),
                testOperation,
                CancellationToken.None);
            Assert.True(test.Success);
            Assert.NotNull(test.CommandVerification);

            await File.WriteAllTextAsync(
                Path.Combine(session.WorkingPath, "src", "OutOfBand.cs"),
                "public class OutOfBand {}\n");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(
                session,
                new GetDiffAction(),
                inspection,
                CancellationToken.None));
            Assert.Contains("outside the controlled edit pipeline", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task PartialMultiFileEditRefreshesExpectedSnapshotAndCannotReusePriorCommandReceipts()
    {
        const string baseline = "stable\n";
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Z.cs"), baseline);
        var workspace = CreateCommandWorkspace();
        var context = CreateContext() with { CommandWorkspace = workspace };
        var buildOperation = CreateCommandOperation(workspace, "developer/command/pre-mutation-build");
        var testOperation = CreateCommandOperation(workspace, "developer/command/pre-mutation-test");
        var inspection = DeveloperDurableOperationContextFactory.CreateInspectionAction(
            "developer/step-1/candidate-1",
            5,
            workspace);
        var (sut, _) = CreateSut();
        var opened = await sut.OpenAsync(context, CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var build = await sut.ExecuteAsync(
                session,
                new BuildAction(),
                buildOperation,
                CancellationToken.None);
            var test = await sut.ExecuteAsync(
                session,
                new TestAction(),
                testOperation,
                CancellationToken.None);
            var buildReceipt = Assert.IsType<DeveloperCommandVerificationReceipt>(build.CommandVerification);
            var testReceipt = Assert.IsType<DeveloperCommandVerificationReceipt>(test.CommandVerification);
            Assert.Equal(buildReceipt.WorkspaceSnapshotSha256, testReceipt.WorkspaceSnapshotSha256);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(
                session,
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = "src/A.cs",
                            Operation = PatchOperation.Create,
                            Replacement = "public class A {}\n"
                        },
                        new TextEdit
                        {
                            FilePath = "src/Z.cs",
                            Operation = PatchOperation.Update,
                            ExpectedFileHash = new string('f', 64),
                            OldText = "stable",
                            Replacement = "changed"
                        }
                    ]
                },
                CancellationToken.None));
            Assert.Contains("文件哈希冲突", error.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(session.WorkingPath, "src", "A.cs")));
            Assert.Contains("src/A.cs", session.Changes.Keys);
            Assert.NotEqual(buildReceipt.WorkspaceSnapshotSha256, session.ExpectedWorkspaceSnapshotSha256);

            var diff = await sut.ExecuteAsync(
                session,
                new GetDiffAction(),
                inspection,
                CancellationToken.None);
            var patchReceipt = Assert.IsType<DeveloperPatchVerificationReceipt>(diff.PatchVerification);
            Assert.Equal(session.ExpectedWorkspaceSnapshotSha256, patchReceipt.WorkspaceSnapshotSha256);
            Assert.NotEqual(buildReceipt.WorkspaceSnapshotSha256, patchReceipt.WorkspaceSnapshotSha256);
            Assert.NotEqual(testReceipt.WorkspaceSnapshotSha256, patchReceipt.WorkspaceSnapshotSha256);
            Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(
                patchReceipt,
                session.DurableIdentitySha256!,
                inspection.ForAction("getdiff"),
                session.Changes.Values.ToArray(),
                session.ExpectedWorkspaceSnapshotSha256!));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AuthenticatedBuild_WhenSignerIsUnavailableAfterCommand_FailsClosedWithoutUnsignedReceipt()
    {
        var workspace = CreateCommandWorkspace();
        var command = CreateCommandOperation(workspace, "developer/command/authenticated-build");
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var authenticator = new StubReceiptAuthenticator { CanSignValue = false };
        var (sut, dotnet) = CreateSut(options: options, receiptAuthenticator: authenticator);
        var opened = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() =>
                sut.ExecuteAsync(session, new BuildAction(), command, CancellationToken.None));

            Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
            Assert.Null(error.InnerException);
            Assert.Equal(["restore", "build"], dotnet.Calls);
            Assert.Equal(0, authenticator.SignCalls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AuthenticatedGetDiff_WhenSignerIsUnavailable_FailsClosedWithoutUnsignedReceipt()
    {
        const string baseline = "alpha\n";
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Update.cs"), baseline);
        var workspace = CreateCommandWorkspace();
        var inspection = DeveloperDurableOperationContextFactory.CreateInspectionAction(
            "developer/step-1/candidate-1",
            2,
            workspace);
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var authenticator = new StubReceiptAuthenticator { CanSignValue = false };
        var (sut, _) = CreateSut(options: options, receiptAuthenticator: authenticator);
        var opened = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/Update.cs",
                        Operation = PatchOperation.Update,
                        ExpectedFileHash = Hash(baseline),
                        OldText = "alpha",
                        Replacement = "ALPHA"
                    }
                ]
            }, CancellationToken.None);

            var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() =>
                sut.ExecuteAsync(session, new GetDiffAction(), inspection, CancellationToken.None));

            Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
            Assert.Null(error.InnerException);
            Assert.Equal(0, authenticator.SignCalls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task LegacyBuild_WhenSignerIsUnavailable_PreservesUnsignedReceiptCompatibility()
    {
        var workspace = CreateCommandWorkspace();
        var command = CreateCommandOperation(workspace, "developer/command/legacy-build");
        var authenticator = new StubReceiptAuthenticator { CanSignValue = false };
        var (sut, _) = CreateSut(receiptAuthenticator: authenticator);
        var opened = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var observation = await sut.ExecuteAsync(
                session,
                new BuildAction(),
                command,
                CancellationToken.None);

            var receipt = Assert.IsType<DeveloperCommandVerificationReceipt>(observation.CommandVerification);
            Assert.Equal(DeveloperCommandVerificationReceiptProtocol.CurrentSchemaVersion, receipt.SchemaVersion);
            Assert.Null(receipt.AuthenticationSignatureBase64);
            Assert.Equal(0, authenticator.SignCalls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AuthenticatedBuild_WhenSignFailsAfterCanSign_DoesNotExposeSignerSecret()
    {
        const string secret = "private-key-path=C:/secret/signing.pem";
        var workspace = CreateCommandWorkspace();
        var command = CreateCommandOperation(workspace, "developer/command/toctou-build");
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var authenticator = new StubReceiptAuthenticator
        {
            CanSignValue = true,
            SignException = new InvalidOperationException(secret)
        };
        var (sut, _) = CreateSut(options: options, receiptAuthenticator: authenticator);
        var opened = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() =>
                sut.ExecuteAsync(session, new BuildAction(), command, CancellationToken.None));

            Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
            Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
            Assert.Null(error.InnerException);
            Assert.Equal(1, authenticator.SignCalls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AuthenticatedBuild_WhenAsyncProviderClassifiesTimeout_FailsClosedWithoutProviderDetails()
    {
        const string providerSecret = "kms-endpoint=https://private.example;request-id=secret";
        var workspace = CreateCommandWorkspace();
        var command = CreateCommandOperation(workspace, "developer/command/async-provider-timeout");
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var authenticator = new AsyncProviderReceiptAuthenticator
        {
            SignAsyncHandler = _ =>
            {
                try
                {
                    throw new TimeoutException(providerSecret);
                }
                catch (TimeoutException)
                {
                    throw new DeveloperReceiptAuthenticationProviderUnavailableException();
                }
            }
        };
        var (sut, dotnet) = CreateSut(options: options, receiptAuthenticator: authenticator);
        var opened = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() =>
                sut.ExecuteAsync(session, new BuildAction(), command, CancellationToken.None));

            Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
            Assert.DoesNotContain(providerSecret, error.ToString(), StringComparison.Ordinal);
            Assert.Null(error.InnerException);
            Assert.Equal(["restore", "build"], dotnet.Calls);
            Assert.Equal(1, authenticator.SignAsyncCalls);
            Assert.Equal(0, authenticator.SignCalls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AuthenticatedBuild_WhenAsyncSigningIsCancelled_PropagatesCallerCancellation()
    {
        var signingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspace = CreateCommandWorkspace();
        var command = CreateCommandOperation(workspace, "developer/command/async-provider-cancel");
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var authenticator = new AsyncProviderReceiptAuthenticator
        {
            SignAsyncHandler = async cancellationToken =>
            {
                signingEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
        };
        var (sut, dotnet) = CreateSut(options: options, receiptAuthenticator: authenticator);
        var opened = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);
        using var cancellation = new CancellationTokenSource();

        try
        {
            var execution = sut.ExecuteAsync(
                session,
                new BuildAction(),
                command,
                cancellation.Token);
            await signingEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
            Assert.Equal(["restore", "build"], dotnet.Calls);
            Assert.Equal(1, authenticator.SignAsyncCalls);
            Assert.Equal(0, authenticator.SignCalls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AuthenticatedBuild_WhenAsyncSignerRejectsInput_DoesNotMisclassifyProgrammingFailure()
    {
        var workspace = CreateCommandWorkspace();
        var command = CreateCommandOperation(workspace, "developer/command/async-provider-invalid-input");
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var expected = new ArgumentException("invalid signing subject");
        var authenticator = new AsyncProviderReceiptAuthenticator
        {
            SignAsyncHandler = _ => ValueTask.FromException<DeveloperReceiptAuthentication>(expected)
        };
        var (sut, _) = CreateSut(options: options, receiptAuthenticator: authenticator);
        var opened = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var actual = await Assert.ThrowsAsync<ArgumentException>(() =>
                sut.ExecuteAsync(session, new BuildAction(), command, CancellationToken.None));

            Assert.Same(expected, actual);
            Assert.Equal(1, authenticator.SignAsyncCalls);
            Assert.Equal(0, authenticator.SignCalls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AuthenticatedActiveExecution_WithExpiringReadySigner_StillIssuesReceipts()
    {
        const string baseline = "alpha\n";
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "Update.cs"), baseline);
        var workspace = CreateCommandWorkspace();
        var command = CreateCommandOperation(workspace, "developer/command/expiring-build");
        var inspection = DeveloperDurableOperationContextFactory.CreateInspectionAction(
            "developer/step-1/candidate-1",
            3,
            workspace);
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var authenticator = new StubReceiptAuthenticator
        {
            CanSignValue = true,
            RuntimeStatus = new DeveloperReceiptAuthenticationRuntimeStatus(
                DeveloperReceiptAuthenticationRuntimeCondition.Ready,
                TrustBundleSequence: 7,
                TrustBundleValidUntilUtc: DateTimeOffset.UtcNow.AddDays(6))
        };
        var (sut, _) = CreateSut(options: options, receiptAuthenticator: authenticator);
        var opened = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var session = WithDurableIdentity(opened, workspace);

        try
        {
            var build = await sut.ExecuteAsync(
                session,
                new BuildAction(),
                command,
                CancellationToken.None);
            await sut.ExecuteAsync(session, new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/Update.cs",
                        Operation = PatchOperation.Update,
                        ExpectedFileHash = Hash(baseline),
                        OldText = "alpha",
                        Replacement = "ALPHA"
                    }
                ]
            }, CancellationToken.None);
            var diff = await sut.ExecuteAsync(
                session,
                new GetDiffAction(),
                inspection,
                CancellationToken.None);

            Assert.Equal(
                DeveloperCommandVerificationReceiptProtocol.AuthenticatedSchemaVersion,
                build.CommandVerification?.SchemaVersion);
            Assert.Equal(
                DeveloperPatchVerificationReceiptProtocol.AuthenticatedSchemaVersion,
                diff.PatchVerification?.SchemaVersion);
            Assert.Equal(2, authenticator.SignCalls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Test_CommandOutputLimitIsFrozenAtConstruction()
    {
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            MaxCommandOutputLength = 32
        };
        var dotnet = new RecordingDotnetTool
        {
            TestResult = new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = "dotnet",
                Arguments = "test",
                ExitCode = 0,
                StandardOutput = new string('o', 256),
                StandardError = new string('e', 256)
            }
        };
        var (sut, _) = CreateSut(dotnet, options);
        options.MaxCommandOutputLength = 1_000;
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            var result = await sut.ExecuteAsync(session, new TestAction(), CancellationToken.None);

            Assert.Equal(32, result.Command!.StandardOutput.Length);
            Assert.Equal(32, result.Command.StandardError.Length);
            Assert.Contains("[truncated]", result.Command.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("[truncated]", result.Command.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Build_RestoresBeforeNoRestoreBuild_AndStopsWhenRestoreFails()
    {
        var (sut, dotnet) = CreateSut();
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        try
        {
            var success = await sut.ExecuteAsync(session, new BuildAction(), CancellationToken.None);
            Assert.True(success.Success);
            Assert.Equal(["restore", "build"], dotnet.Calls);
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }

        var failingDotnet = new RecordingDotnetTool { RestoreResult = Failure("restore") };
        var failingSut = CreateSut(failingDotnet).Sut;
        var failingSession = await failingSut.OpenAsync(CreateContext(), CancellationToken.None);
        try
        {
            var failure = await failingSut.ExecuteAsync(failingSession, new BuildAction(), CancellationToken.None);
            Assert.False(failure.Success);
            Assert.Equal(["restore"], failingDotnet.Calls);
            Assert.Contains("未执行 Build", failure.Summary, StringComparison.Ordinal);
        }
        finally { await failingSut.CloseAsync(failingSession, CancellationToken.None); }
    }

    [Fact]
    public async Task Build_PropagatesStableRestoreAndBuildCommandOperations()
    {
        var workspace = CreateCommandWorkspace();
        var context = CreateContext() with { CommandWorkspace = workspace };
        var command = CreateCommandOperation(workspace, "developer/command/round/0001");
        var (sut, dotnet) = CreateSut();
        var session = await sut.OpenAsync(context, CancellationToken.None);

        try
        {
            var result = await sut.ExecuteAsync(
                session,
                new BuildAction(),
                command,
                CancellationToken.None);

            Assert.True(result.Success);
            Assert.Collection(
                dotnet.Operations,
                call => AssertCommandOperation(call, "restore", command),
                call => AssertCommandOperation(call, "build", command));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Test_PropagatesStableTestCommandOperation()
    {
        var workspace = CreateCommandWorkspace();
        var context = CreateContext() with { CommandWorkspace = workspace };
        var command = CreateCommandOperation(workspace, "developer/command/round/0002");
        var (sut, dotnet) = CreateSut();
        var session = await sut.OpenAsync(context, CancellationToken.None);

        try
        {
            var result = await sut.ExecuteAsync(
                session,
                new TestAction(),
                command,
                CancellationToken.None);

            Assert.True(result.Success);
            var call = Assert.Single(dotnet.Operations);
            AssertCommandOperation(call, "test", command);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableBuild_WithActiveLeaseButMissingOperation_FailsClosedBeforeDotnet()
    {
        var workspace = CreateCommandWorkspace();
        var accessor = new AgentExecutionLeaseAccessor();
        var (sut, dotnet) = CreateSut(
            commandOperationStore: new DurableStoreStub(),
            executionLeaseAccessor: accessor);
        var session = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);

        try
        {
            using var lease = accessor.Push(CreateLease());
            await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                sut.ExecuteAsync(session, new BuildAction(), null, CancellationToken.None));
            Assert.Empty(dotnet.Calls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableBuild_WithOperationButNoLease_FailsClosedBeforeDotnet()
    {
        var workspace = CreateCommandWorkspace();
        var accessor = new AgentExecutionLeaseAccessor();
        var (sut, dotnet) = CreateSut(
            commandOperationStore: new DurableStoreStub(),
            executionLeaseAccessor: accessor);
        var session = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);

        try
        {
            await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
                sut.ExecuteAsync(
                    session,
                    new BuildAction(),
                    CreateCommandOperation(workspace, "developer/command/round/0001"),
                    CancellationToken.None));
            Assert.Empty(dotnet.Calls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task DurableTest_WithWorkspaceIdentityDrift_FailsClosedBeforeDotnet()
    {
        var workspace = CreateCommandWorkspace();
        var accessor = new AgentExecutionLeaseAccessor();
        var (sut, dotnet) = CreateSut(
            commandOperationStore: new DurableStoreStub(),
            executionLeaseAccessor: accessor);
        var session = await sut.OpenAsync(
            CreateContext() with { CommandWorkspace = workspace },
            CancellationToken.None);
        var drifted = new DurableOperationContext(
            "developer/command/round/0002",
            "execute",
            workspace.WorkingDirectoryIdentity,
            workspace.WorkspaceId,
            Guid.Parse("8d8d6bbb-83f6-4dd8-9da2-a9efbe934741"));

        try
        {
            using var lease = accessor.Push(CreateLease());
            await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
                sut.ExecuteAsync(session, new TestAction(), drifted, CancellationToken.None));
            Assert.Empty(dotnet.Calls);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task DisabledCommandStore_PreservesLegacyBuildWithoutLeaseOrOperation()
    {
        var (sut, dotnet) = CreateSut(commandOperationStore: DisabledDurableOperationStore.Instance);
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            var result = await sut.ExecuteAsync(session, new BuildAction(), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal(["restore", "build"], dotnet.Calls);
            Assert.All(dotnet.Operations, call => Assert.Null(call.Operation));
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Fact]
    public async Task CloseAsync_DelegatesPhysicalWorkspaceCustodyToCleanupService()
    {
        var cleanup = new RecordingSessionCleanup();
        var (sut, _) = CreateSut(sessionWorkspaceCleanup: cleanup);
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        await sut.CloseAsync(session, CancellationToken.None);

        Assert.Equal([session.WorkingPath], cleanup.Paths);
        Assert.True(Directory.Exists(session.WorkingPath));
        Directory.Delete(session.WorkingPath, recursive: true);
    }

    [Fact]
    public async Task OpenAsync_MaterializationAndCleanupBothFail_PreservesBothFailures()
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src", "TooMany.cs"), "public class TooMany {}\n");
        var cleanupFailure = new IOException("cleanup custody unavailable");
        var cleanup = new RecordingSessionCleanup(cleanupFailure);
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            MaxWorkspaceFiles = 0
        };
        var (sut, _) = CreateSut(options: options, sessionWorkspaceCleanup: cleanup);

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            sut.OpenAsync(CreateContext(), CancellationToken.None));

        Assert.Equal(2, exception.InnerExceptions.Count);
        Assert.Contains(exception.InnerExceptions, error =>
            error is IOException && error.Message.Contains("资源上限", StringComparison.Ordinal));
        Assert.Contains(cleanupFailure, exception.InnerExceptions);
        Assert.Single(cleanup.Paths);
    }

    private async Task AssertSessionUsesManagedRootAsync(string workspaceRoot, bool deleteManagedRoot)
    {
        var options = new AgentOptions { WorkspaceRoot = workspaceRoot };
        var expectedManagedRoot = Path.GetFullPath(Path.IsPathRooted(workspaceRoot)
            ? workspaceRoot
            : Path.Combine(Path.GetTempPath(), "CodingAgent", workspaceRoot));
        var (sut, _) = CreateSut(options: options);
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);

        try
        {
            var expectedSessionRoot = Path.Combine(expectedManagedRoot, "developer-sessions");
            Assert.True(
                string.Equals(expectedSessionRoot, Directory.GetParent(session.WorkingPath)?.FullName, StringComparison.OrdinalIgnoreCase),
                $"Expected session parent '{expectedSessionRoot}', actual working path '{session.WorkingPath}'.");

            var relative = Path.GetRelativePath(expectedManagedRoot, session.WorkingPath);
            Assert.False(Path.IsPathRooted(relative));
            Assert.NotEqual("..", relative);
            Assert.False(relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));

            var runner = new RecordingProcessRunner();
            var execution = DockerOptions();
            var docker = new DockerCommandExecutionBackend(
                execution,
                options,
                new AgentSecurityOptions(),
                runner,
                dockerExecutableIdentityProvider: new FixedDockerExecutableIdentityProvider(
                    DockerExecutableIdentityTestFixture.Create(execution.DockerExecutable)),
                dockerClientTlsMaterialIdentityProvider: new FixedDockerClientTlsMaterialIdentityProvider(execution));
            var result = await docker.ExecuteAsync(
                new ShellCommand("dotnet", ["build", "--no-restore"], session.WorkingPath),
                CancellationToken.None);

            Assert.True(result.IsSuccess);
            Assert.NotNull(runner.Invocation);
        }
        finally
        {
            await sut.CloseAsync(session, CancellationToken.None);
            if (deleteManagedRoot && Directory.Exists(expectedManagedRoot))
                Directory.Delete(expectedManagedRoot, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BaselineTraversal_DurableOpenRejectsBeforeCheckpointOrWorkspaceCreation(bool ignoredDirectories)
    {
        // The constructor's existing empty src directory is also an observed tree entry.
        foreach (var name in ignoredDirectories
            ? new[] { ".git", "bin", "node_modules" }
            : new[] { "empty-a", "empty-b", "empty-c" })
            Directory.CreateDirectory(Path.Combine(_source, name));
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            MaxWorkspaceFiles = 1,
            MaxWorkspaceTreeEntries = 2
        };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("84abf243-d24d-4f3f-a88d-3a56cd896cee"),
            Guid.Parse("dbf7491c-d348-4c97-b42d-7be3369d6329"),
            "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var lease = CreateLease();
        // Do not inject a fingerprint fake: exercise the executor's production default.
        var (sut, _) = CreateSut(options: options, executionLeaseAccessor: accessor, sessionCheckpointStore: store);
        DeveloperToolSession? opened = null;
        using (accessor.Push(lease))
        {
            try
            {
                var error = await Record.ExceptionAsync(async () => opened = await sut.OpenAsync(context, CancellationToken.None));
                var checkpoint = await store.GetExistingAsync(lease, workspace.WorkspaceId, workspace.WorkspaceGeneration);
                var directoryCreated = Directory.Exists(Path.Combine(options.WorkspaceRoot, "developer-sessions"));
                Assert.True(error is IOException,
                    $"Oversized baseline must reject before durable/physical admission; sessionOpened={opened is not null}; checkpointCreated={checkpoint is not null}; sessionDirectoryCreated={directoryCreated}.");
                Assert.Equal("Developer parent workspace exceeds the tree-entry safety limit.", Assert.IsType<IOException>(error).Message);
                Assert.Null(checkpoint);
                Assert.False(directoryCreated);
                Assert.Equal(4, Directory.GetDirectories(_source).Length);
            }
            finally
            {
                if (opened is not null) await sut.CloseAsync(opened, CancellationToken.None);
            }
        }
    }

    private (DeveloperToolExecutor Sut, RecordingDotnetTool Dotnet) CreateSut(
        RecordingDotnetTool? dotnet = null,
        AgentOptions? options = null,
        IDurableOperationStore? commandOperationStore = null,
        IAgentExecutionLeaseAccessor? executionLeaseAccessor = null,
        IDeveloperSessionCheckpointStore? sessionCheckpointStore = null,
        IDeveloperSessionBaselineFingerprintProvider? baselineFingerprintProvider = null,
        IDeveloperSessionWorkspaceCleanup? sessionWorkspaceCleanup = null,
        IDeveloperReceiptAuthenticator? receiptAuthenticator = null,
        IWorkspaceFingerprintProvider? workspaceFingerprintProvider = null)
    {
        dotnet ??= new RecordingDotnetTool();
        options ??= new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var validator = new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] });
        return (
            new DeveloperToolExecutor(
                validator,
                dotnet,
                options,
                commandOperationStore,
                executionLeaseAccessor,
                sessionCheckpointStore: sessionCheckpointStore,
                baselineFingerprintProvider: baselineFingerprintProvider,
                sessionWorkspaceCleanup: sessionWorkspaceCleanup,
                workspaceFingerprintProvider: workspaceFingerprintProvider,
                receiptAuthenticator: receiptAuthenticator),
            dotnet);
    }

    private DeveloperContext CreateContext(ProjectIndex? index = null)
    {
        var step = new TaskStep
        {
            Id = "step-1",
            Title = "edit",
            Description = "edit safely",
            RequiredRole = "Developer",
            AllowedPaths = ["src/**"],
            TargetFiles = ["src/Update.cs"],
            AcceptanceCriteria = ["builds"]
        };
        var plan = new TaskPlan { Goal = "safe edit", Steps = [step] };
        index ??= new ProjectIndex { ProjectPath = _source };
        index.ProjectPath = _source;
        return new DeveloperContext(step, plan, index, null, null);
    }

    private static DeveloperToolSession WithDurableIdentity(
        DeveloperToolSession session,
        DeveloperCommandWorkspaceContext workspace) =>
        new()
        {
            Id = session.Id,
            SourcePath = session.SourcePath,
            WorkingPath = session.WorkingPath,
            Context = session.Context,
            ToolSessionContract = DeveloperToolSessionContractProtocol.Current,
            DurableSessionId = workspace.WorkspaceId,
            DurableSessionGeneration = workspace.WorkspaceGeneration,
            DurableIdentitySha256 = DeveloperToolSessionContractProtocol.CreateIdentitySha256(
                workspace.WorkspaceId,
                workspace.WorkspaceGeneration,
                DeveloperToolSessionContractProtocol.Current),
            ExpectedWorkspaceSnapshotSha256 = session.ExpectedWorkspaceSnapshotSha256,
            OwnsPhysicalWorkspace = true
        };

    private static DeveloperCommandWorkspaceContext CreateCommandWorkspace() =>
        new(
            "developer-session/9be90316dff449359c98e46ab8e347d6",
            Guid.Parse("9be90316-dff4-4935-9c98-e46ab8e347d6"),
            Guid.Parse("45ca4f7f-5418-42f2-bfb8-41e1ebd83515"));

    private static DurableOperationContext CreateCommandOperation(
        DeveloperCommandWorkspaceContext workspace,
        string nodeKey) =>
        new(
            nodeKey,
            "execute",
            workspace.WorkingDirectoryIdentity,
            workspace.WorkspaceId,
            workspace.WorkspaceGeneration);

    private static void AssertCommandOperation(
        (string Command, DurableOperationContext? Operation) call,
        string expectedActionKey,
        DurableOperationContext parent)
    {
        Assert.Equal(expectedActionKey, call.Command);
        var operation = Assert.IsType<DurableOperationContext>(call.Operation);
        Assert.Equal(parent.NodeKey, operation.NodeKey);
        Assert.Equal(expectedActionKey, operation.ActionKey);
        Assert.Equal(parent.WorkingDirectoryIdentity, operation.WorkingDirectoryIdentity);
        Assert.Equal(parent.WorkspaceId, operation.WorkspaceId);
        Assert.Equal(parent.WorkspaceGeneration, operation.WorkspaceGeneration);
    }

    private static AgentJournalExecutionLease CreateLease() => CreateLease("worker-a", 1);

    private static AgentJournalExecutionLease CreateLease(string owner, long fencingToken)
    {
        var jobId = Guid.Parse("13c24bb5-582d-4c37-996d-5fb2a6206895");
        return new AgentJournalExecutionLease(
            jobId,
            OperationIdentity.CreateRunId(jobId, 1),
            OperationIdentity.CreateRunAttemptId(jobId, 1),
            1,
            owner,
            fencingToken,
            "worker/v1",
            "orchestrator/v1",
            10);
    }

    private static DeveloperSessionCheckpointDefinition CreateCheckpointDefinition(
        AgentJournalExecutionLease lease,
        DeveloperCommandWorkspaceContext workspace,
        string baseline,
        short fingerprintSchemaVersion) =>
        new()
        {
            JobId = lease.JobId,
            RunId = lease.RunId,
            RunAttemptId = lease.RunAttemptId,
            AttemptNo = lease.AttemptNo,
            SessionId = workspace.WorkspaceId,
            SessionGeneration = workspace.WorkspaceGeneration,
            ParentWorkspaceId = workspace.ParentWorkspaceId!.Value,
            ParentWorkspaceGeneration = workspace.ParentWorkspaceGeneration!.Value,
            NodeKeyHash = workspace.NodeKeyHash!,
            ParentBaselineFingerprint = baseline,
            FingerprintSchemaVersion = fingerprintSchemaVersion,
            ToolSessionContract = DeveloperToolSessionContractProtocol.Current
        };

    private sealed class SequenceDeveloperBaselineFingerprintProvider(params string[] values)
        : IDeveloperSessionBaselineFingerprintProvider
    {
        private readonly Queue<string> values = new(values);
        public short SchemaVersion => 1;

        public Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!values.TryDequeue(out var value))
                throw new InvalidOperationException("No fingerprint result was configured.");
            return Task.FromResult(value);
        }
    }

    private static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    private static CommandResult Failure(string command) => new() { Status = CommandExecutionStatus.Failed, FileName = "dotnet", Arguments = command, ExitCode = 1, StandardError = "failed" };
    private static AgentExecutionOptions DockerOptions() => new()
    {
        Backend = "Docker",
        DockerExecutable = DockerExecutableIdentityTestFixture.CanonicalPath,
        DockerInstanceId = "developer-tool-tests",
        DockerImage = "mcr.microsoft.com/dotnet/sdk:10.0@sha256:" + new string('a', 64),
        ContainerUser = "1654:1654",
        NetworkMode = "none",
        RestoreNetworkMode = "none",
        PullPolicy = "never",
        ReadOnlyRootFileSystem = true
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class FixedDeveloperSessionCheckpointStore(
        DeveloperSessionCheckpointSnapshot checkpoint) : IDeveloperSessionCheckpointStore
    {
        public bool IsDurabilityEnabled => true;

        public Task<DeveloperSessionCheckpointSnapshot?> GetExistingAsync(
            AgentJournalExecutionLease lease,
            Guid sessionId,
            Guid sessionGeneration,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DeveloperSessionCheckpointSnapshot?>(checkpoint);

        public Task<DeveloperSessionCheckpointSnapshot> GetOrCreateAsync(
            AgentJournalExecutionLease lease,
            DeveloperSessionCheckpointDefinition definition,
            CancellationToken cancellationToken = default) =>
            throw Unsupported();

        public Task<DeveloperSessionCheckpointSnapshot> MarkMaterializedAsync(
            AgentJournalExecutionLease lease,
            Guid sessionId,
            Guid sessionGeneration,
            CancellationToken cancellationToken = default) =>
            throw Unsupported();

        public Task<DeveloperSessionCheckpointSnapshot> MarkCompletedAsync(
            AgentJournalExecutionLease lease,
            Guid sessionId,
            Guid sessionGeneration,
            DeveloperSessionCompletionArtifact artifact,
            CancellationToken cancellationToken = default) =>
            throw Unsupported();

        public Task<DeveloperSessionCheckpointSnapshot> MarkAbortedAsync(
            AgentJournalExecutionLease lease,
            Guid sessionId,
            Guid sessionGeneration,
            string reasonCode,
            CancellationToken cancellationToken = default) =>
            throw Unsupported();

        public Task<DeveloperSessionCheckpointSnapshot> MarkManualRecoveryAsync(
            AgentJournalExecutionLease lease,
            Guid sessionId,
            Guid sessionGeneration,
            string reasonCode,
            CancellationToken cancellationToken = default) =>
            throw Unsupported();

        private static NotSupportedException Unsupported() => new();
    }

    private sealed class RecordingSessionCleanup(Exception? failure = null) : IDeveloperSessionWorkspaceCleanup
    {
        public List<string> Paths { get; } = [];

        public Task CleanupAsync(string workingPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Paths.Add(workingPath);
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }

        public Task<DeveloperSessionCleanupSweepResult> ReapAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DeveloperSessionCleanupStatus> InspectAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingDotnetTool : IDotnetTool
    {
        public List<string> Calls { get; } = [];
        public List<(string Command, DurableOperationContext? Operation)> Operations { get; } = [];
        public CommandResult RestoreResult { get; set; } = Success("restore");
        public CommandResult BuildResult { get; set; } = Success("build");
        public CommandResult TestResult { get; set; } = Success("test");
        public Action<string, string>? OnCommand { get; set; }

        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken) =>
            Record("restore", projectPath, null, RestoreResult);

        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken) =>
            Record("build", projectPath, null, BuildResult);

        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) =>
            Record("test", projectPath, null, TestResult);

        public Task<CommandResult> RestoreAsync(
            string projectPath,
            DurableOperationContext operation,
            CancellationToken cancellationToken) =>
            Record("restore", projectPath, operation, RestoreResult);

        public Task<CommandResult> BuildAsync(
            string projectPath,
            DurableOperationContext operation,
            CancellationToken cancellationToken) =>
            Record("build", projectPath, operation, BuildResult);

        public Task<CommandResult> TestAsync(
            string projectPath,
            DurableOperationContext operation,
            CancellationToken cancellationToken) =>
            Record("test", projectPath, operation, TestResult);

        private Task<CommandResult> Record(
            string command,
            string projectPath,
            DurableOperationContext? operation,
            CommandResult result)
        {
            Calls.Add(command);
            Operations.Add((command, operation));
            OnCommand?.Invoke(command, projectPath);
            return Task.FromResult(result);
        }

        private static CommandResult Success(string command) => new() { Status = CommandExecutionStatus.Succeeded, FileName = "dotnet", Arguments = command, ExitCode = 0 };
    }

    private sealed class DurableStoreStub : IDurableOperationStore
    {
        public bool IsDurable => true;

        public Task<DurableOperationSnapshot> GetOrPrepareAsync(AgentJournalExecutionLease lease, DurableOperationDefinition definition, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(AgentJournalExecutionLease lease, Guid operationId, string externalIdentity, CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default) => throw new NotSupportedException();
        public Task<DurableOperationSnapshot> ObserveAsync(AgentJournalExecutionLease lease, Guid operationId, string observationType, string receiptJson, string receiptHash, short receiptSchemaVersion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DurableOperationSnapshot> VerifyAsync(AgentJournalExecutionLease lease, Guid operationId, string verificationHash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid operationId, string failureClass, string errorCode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubReceiptAuthenticator : IDeveloperReceiptAuthenticator
    {
        public bool CanSignValue { get; set; }
        public Exception? CanSignException { get; set; }
        public Exception? SignException { get; set; }
        public int SignCalls { get; private set; }
        public DeveloperReceiptAuthenticationRuntimeStatus RuntimeStatus { get; set; } =
            new(DeveloperReceiptAuthenticationRuntimeCondition.Unavailable);

        public bool CanSign
        {
            get
            {
                if (CanSignException is not null) throw CanSignException;
                return CanSignValue;
            }
        }

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() => RuntimeStatus;

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject)
        {
            SignCalls++;
            if (SignException is not null) throw SignException;
            return new DeveloperReceiptAuthentication(
                "test-developer-receipt-authentication/v1",
                "test-signature",
                "test-key",
                RuntimeStatus.TrustBundleSequence ?? 1,
                Convert.ToBase64String(new byte[64]));
        }

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => true;
    }

    private sealed class AsyncProviderReceiptAuthenticator : IDeveloperReceiptAuthenticator
    {
        public Func<CancellationToken, ValueTask<DeveloperReceiptAuthentication>> SignAsyncHandler { get; init; } =
            _ => ValueTask.FromResult(Authentication());
        public int SignCalls { get; private set; }
        public int SignAsyncCalls { get; private set; }

        public bool CanSign => true;

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            new(DeveloperReceiptAuthenticationRuntimeCondition.Ready, 1, DateTimeOffset.UtcNow.AddDays(30));

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject)
        {
            SignCalls++;
            throw new NotSupportedException("The async provider must not use synchronous signing.");
        }

        public ValueTask<DeveloperReceiptAuthentication> SignAsync(
            string receiptDomain,
            ReadOnlyMemory<byte> receiptSubject,
            CancellationToken cancellationToken)
        {
            SignAsyncCalls++;
            return SignAsyncHandler(cancellationToken);
        }

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => true;

        private static DeveloperReceiptAuthentication Authentication() => new(
            "test-developer-receipt-authentication/v1",
            "test-signature",
            "test-key",
            1,
            Convert.ToBase64String(new byte[64]));
    }

    private sealed class RecordingProcessRunner : IProcessRunner
    {
        public ProcessInvocation? Invocation { get; private set; }

        public Task<CommandResult> RunAsync(
            ProcessInvocation invocation,
            ShellCommand logicalCommand,
            Func<CancellationToken, Task>? cleanup,
            CancellationToken cancellationToken)
        {
            Invocation = invocation;
            return Task.FromResult(new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = logicalCommand.FileName,
                Arguments = string.Join(' ', logicalCommand.Arguments),
                ExitCode = 0
            });
        }
    }
}
