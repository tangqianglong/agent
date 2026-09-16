using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperToolExecutorTests
{
    public static IEnumerable<object[]> RecoveredPatchExportMutations() =>
        from opened in new[] { false, true }
        from mutation in RecoveredPatchOwnershipFixture.Mutations
        select new object[] { opened, mutation };

    [Theory]
    [MemberData(nameof(RecoveredPatchExportMutations))]
    public async Task RecoveredPatchOwnership_DirectExportRejectsDriftWithoutPhysicalOrCheckpointWork(bool opened, string mutation)
    {
        var (sut, dotnet, session, expected, cleanup) = await CreateRecoveredOwnershipSessionAsync(opened);
        var view = session.RecoveredPatch!;
        RecoveredPatchOwnershipFixture.Mutate(view, mutation);
        var error = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            sut.CreatePatchAsync(session, "must not replace durable summary", CancellationToken.None));
        Assert.DoesNotContain(RecoveredPatchOwnershipFixture.Sentinel, error.ToString(), StringComparison.Ordinal);
        RecoveredPatchOwnershipFixture.Restore(view, DeveloperSessionCompletionArtifactProtocol.Deserialize(expected));
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            sut.CreatePatchAsync(session, "restoring the view must not revive trust", CancellationToken.None));
        Assert.Empty(dotnet.Calls);
        await sut.CloseAsync(session, CancellationToken.None);
        Assert.Empty(cleanup.Paths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveredPatchOwnership_DirectExportIsDetachedExactAndDoesNotRecomplete(bool opened)
    {
        var (sut, dotnet, session, expected, cleanup) = await CreateRecoveredOwnershipSessionAsync(opened);
        var first = await sut.CreatePatchAsync(session, "replacement summary is not authoritative", CancellationToken.None);
        RecoveredPatchOwnershipFixture.AssertDetached(expected, session.RecoveredPatch!, first);
        first.Changes[0].NewContent = "caller-only";
        first.SuggestedCommands.Clear();
        var second = await sut.CreatePatchAsync(session, "another replacement", CancellationToken.None);
        RecoveredPatchOwnershipFixture.AssertDetached(expected, session.RecoveredPatch!, second);
        Assert.NotSame(first, second);
        Assert.Empty(session.Changes);
        Assert.Empty(dotnet.Calls);
        Assert.Equal(string.Empty, session.WorkingPath);
        Assert.Null(session.ExpectedWorkspaceSnapshotSha256);
        await sut.CloseAsync(session, CancellationToken.None);
        Assert.Empty(cleanup.Paths);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("list")]
    [InlineData("read")]
    [InlineData("range")]
    [InlineData("symbol")]
    [InlineData("references")]
    [InlineData("inspect")]
    [InlineData("edit")]
    [InlineData("diff")]
    [InlineData("build")]
    [InlineData("test")]
    [InlineData("finish")]
    public async Task RecoveredPatchOwnership_CompletedSessionCannotReenterExecution(string actionName)
    {
        var (sut, dotnet, session, expected, cleanup) = await CreateRecoveredOwnershipSessionAsync(false);
        DeveloperAction action = actionName switch
        {
            "search" => new SearchTextAction { Query = "x" },
            "list" => new ListFilesAction(),
            "read" => new ReadFileAction { FilePath = "src/Update.cs" },
            "range" => new ReadFileRangeAction { FilePath = "src/Update.cs", StartLine = 1, EndLine = 1 },
            "symbol" => new FindSymbolAction { Query = "x" },
            "references" => new FindReferencesAction { SymbolId = "x" },
            "inspect" => new InspectProjectAction(),
            "edit" => new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "x" }] },
            "diff" => new GetDiffAction(),
            "build" => new BuildAction(),
            "test" => new TestAction(),
            "finish" => new FinishAction { Summary = "x" },
            _ => throw new ArgumentOutOfRangeException(nameof(actionName))
        };
        await Assert.ThrowsAsync<DeveloperSessionCheckpointException>(() =>
            sut.ExecuteAsync(session, action, CancellationToken.None));
        Assert.Equal(expected, DeveloperSessionCompletionArtifactProtocol.Create(session.RecoveredPatch!));
        Assert.Empty(session.ReadFiles);
        Assert.Empty(session.Changes);
        Assert.Empty(dotnet.Calls);
        await sut.CloseAsync(session, CancellationToken.None);
        Assert.Empty(cleanup.Paths);
    }

    [Fact]
    public async Task RecoveredPatchOwnership_AbortAndCancellationKeepExistingPriority()
    {
        var (sut, dotnet, session, _, cleanup) = await CreateRecoveredOwnershipSessionAsync(false);
        session.RecoveredPatch!.Summary = "drift";
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var exportError = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.CreatePatchAsync(session, "x", cancellation.Token));
        var executeError = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.ExecuteAsync(session, new FinishAction(), cancellation.Token));
        Assert.Equal(cancellation.Token, exportError.CancellationToken);
        Assert.Equal(cancellation.Token, executeError.CancellationToken);
        var abort = await sut.ExecuteAsync(session, new AbortAction { Message = "stop" }, CancellationToken.None);
        Assert.False(abort.Success);
        Assert.Empty(dotnet.Calls);
        await sut.CloseAsync(session, CancellationToken.None);
        Assert.Empty(cleanup.Paths);
    }

    [Fact]
    public async Task RecoveredPatchOwnership_DurableLeaseAdmissionStillPrecedesRecoveryChecks()
    {
        var (_, _, session, _, _) = await CreateRecoveredOwnershipSessionAsync(false);
        session.RecoveredPatch!.Summary = "drift";
        var (sut, dotnet) = CreateSut(commandOperationStore: new DurableStoreStub());
        await Assert.ThrowsAsync<DurableOperationLeaseRejectedException>(() =>
            sut.ExecuteAsync(session, new BuildAction(), CancellationToken.None));
        Assert.Empty(dotnet.Calls);
    }

    private async Task<(DeveloperToolExecutor Sut, RecordingDotnetTool Dotnet, DeveloperToolSession Session,
        DeveloperSessionCompletionArtifact Expected, RecordingSessionCleanup Cleanup)> CreateRecoveredOwnershipSessionAsync(bool opened)
    {
        var context = CreateContext();
        var patch = RecoveredPatchOwnershipFixture.Create(context.WorkItem.Id);
        var expected = DeveloperSessionCompletionArtifactProtocol.Create(patch);
        var cleanup = new RecordingSessionCleanup();
        if (!opened)
        {
            var (manualSut, manualDotnet) = CreateSut(sessionWorkspaceCleanup: cleanup);
            return (manualSut, manualDotnet, new DeveloperToolSession
            {
                Context = context, RecoveredPatch = patch, OwnsPhysicalWorkspace = false
            }, expected, cleanup);
        }

        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.Parse("703488e0-cedc-4bb0-9364-d0ff32e8c975"),
            Guid.Parse("34cb8a3d-ec68-4588-88c8-62bbb067a774"), "developer/step-1/recovered-owner");
        context = context with { CommandWorkspace = workspace };
        var lease = CreateLease();
        var definition = CreateCheckpointDefinition(lease, workspace, new string('a', 64), 1);
        var store = new LocalDeveloperSessionCheckpointStore();
        await store.GetOrCreateAsync(lease, definition);
        await store.MarkMaterializedAsync(lease, definition.SessionId, definition.SessionGeneration);
        await store.MarkCompletedAsync(lease, definition.SessionId, definition.SessionGeneration, expected);
        var checkpoint = await store.GetExistingAsync(lease, definition.SessionId, definition.SessionGeneration);
        var accessor = new AgentExecutionLeaseAccessor();
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "recovered-no-workspace") };
        // This adapter only permits reading the real locally committed checkpoint; any second
        // completion/materialization call throws. No lease is active during later direct export.
        var (sut, dotnet) = CreateSut(options: options, executionLeaseAccessor: accessor,
            sessionCheckpointStore: new FixedDeveloperSessionCheckpointStore(checkpoint!),
            baselineFingerprintProvider: new SequenceDeveloperBaselineFingerprintProvider(),
            sessionWorkspaceCleanup: cleanup);
        DeveloperToolSession session;
        using (accessor.Push(lease)) session = await sut.OpenAsync(context, CancellationToken.None);
        Assert.False(Directory.Exists(options.WorkspaceRoot));
        Assert.False(session.OwnsPhysicalWorkspace);
        Assert.True(session.DurableCheckpointManaged);
        Assert.False(session.DurableStepJournalManaged);
        return (sut, dotnet, session, expected, cleanup);
    }
}
