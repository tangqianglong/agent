using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperToolExecutorTests
{
    public static IEnumerable<object[]> ChangeOwnershipTamperCases()
    {
        foreach (var mutation in new[] { "path", "operation", "hash", "original", "new", "diff", "reason", "clear", "null", "key-case" })
        foreach (var boundary in new[] { "patch", "diff", "finish", "edit" })
        foreach (var manual in new[] { false, true })
            yield return [mutation, boundary, manual];
    }

    [Theory]
    [MemberData(nameof(ChangeOwnershipTamperCases))]
    public async Task ChangeOwnership_PublicViewTamperFailsClosed(string mutation, string boundary, bool manual)
    {
        var (sut, session) = await ChangeOwnershipOpenAsync(manual: manual);
        await ChangeOwnershipEditAsync(sut, session);
        ChangeOwnershipMutate(session, mutation);
        await AssertChangeOwnershipViolationAsync(() => ChangeOwnershipBoundaryAsync(sut, session, boundary));
        Assert.Equal("ALPHA\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(_source, "src/Update.cs")));
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("diff")]
    [InlineData("finish")]
    public async Task ChangeOwnership_ReadableOutsideWriteScopeCannotBeInjected(string boundary)
    {
        Directory.CreateDirectory(Path.Combine(_source, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_source, "docs/Guide.md"), "readable\n");
        var context = CreateContext(new ProjectIndex { Files = [new ProjectFileEntry { RelativePath = "docs/Guide.md" }] });
        var (sut, _) = CreateSut();
        var session = await sut.OpenAsync(context, CancellationToken.None);
        Assert.True((await sut.ExecuteAsync(session, new ReadFileAction { FilePath = "docs/Guide.md" }, CancellationToken.None)).Success);
        session.Changes["docs/Guide.md"] = new FilePatch { FilePath = "docs/Guide.md", Operation = PatchOperation.Update,
            OriginalContent = "readable\n", NewContent = "forged\n", UnifiedDiff = "forged-diff" };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ChangeOwnershipBoundaryAsync(sut, session, boundary));
        session.Changes.Clear();
        await AssertChangeOwnershipViolationAsync(() => sut.CreatePatchAsync(session, "restored view", CancellationToken.None));
    }

    [Theory]
    [InlineData("path")]
    [InlineData("operation")]
    [InlineData("hash")]
    [InlineData("original")]
    [InlineData("new")]
    [InlineData("diff")]
    [InlineData("reason")]
    public async Task ChangeOwnership_ReturnedPatchesOwnEveryFileField(string mutation)
    {
        var (sut, session) = await ChangeOwnershipOpenAsync();
        await ChangeOwnershipEditAsync(sut, session);
        var first = await sut.CreatePatchAsync(session, "first", CancellationToken.None);
        var expected = ChangeOwnershipCopy(Assert.Single(first.Changes));
        Assert.NotSame(session.Changes["src/Update.cs"], first.Changes[0]);
        ChangeOwnershipMutateFile(first.Changes[0], mutation);
        var second = await sut.CreatePatchAsync(session, "second", CancellationToken.None);
        ChangeOwnershipAssertFile(expected, Assert.Single(second.Changes));
        ChangeOwnershipAssertFile(expected, session.Changes["src/Update.cs"]);
        session.Changes["src/Update.cs"].Reason = "later-public-view";
        ChangeOwnershipAssertFile(expected, Assert.Single(second.Changes));
        await AssertChangeOwnershipViolationAsync(() => sut.CreatePatchAsync(session, "third", CancellationToken.None));
    }

    [Fact]
    public async Task ChangeOwnership_EquivalentReplacementRemainsCompatibleAndIncrementalEditsCoalesce()
    {
        var (sut, session) = await ChangeOwnershipOpenAsync();
        await ChangeOwnershipEditAsync(sut, session);
        var retained = session.Changes["src/Update.cs"];
        session.Changes["src/Update.cs"] = ChangeOwnershipCopy(retained);
        var publicDictionary = session.Changes;
        await ChangeOwnershipEditAsync(sut, session, "ALPHA", "OMEGA");
        Assert.Same(publicDictionary, session.Changes);
        retained.OriginalContent = "retained-forgery";
        var patch = await sut.CreatePatchAsync(session, "coalesced", CancellationToken.None);
        var change = Assert.Single(patch.Changes);
        Assert.Equal("alpha\n", change.OriginalContent);
        Assert.Equal(Hash("alpha\n"), change.OriginalContentHash);
        Assert.Equal("OMEGA\n", change.NewContent);
        Assert.Equal("first; first", change.Reason);
        await ChangeOwnershipEditAsync(sut, session, "OMEGA", "alpha");
        Assert.Empty(session.Changes);
        Assert.Empty((await sut.CreatePatchAsync(session, "reverted", CancellationToken.None)).Changes);
    }

    [Fact]
    public async Task ChangeOwnership_DetectedTamperCannotBeResetByRestoringTheView()
    {
        var (sut, session) = await ChangeOwnershipOpenAsync();
        await ChangeOwnershipEditAsync(sut, session);
        var expected = ChangeOwnershipCopy(session.Changes["src/Update.cs"]);
        session.Changes.Clear();
        await AssertChangeOwnershipViolationAsync(() => sut.CreatePatchAsync(session, "first", CancellationToken.None));
        session.Changes["src/Update.cs"] = expected;
        await AssertChangeOwnershipViolationAsync(() => sut.CreatePatchAsync(session, "second", CancellationToken.None));
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("diff")]
    [InlineData("edit")]
    public async Task ChangeOwnership_CancellationPrecedesPublicViewTamper(string boundary)
    {
        var (sut, session) = await ChangeOwnershipOpenAsync();
        await ChangeOwnershipEditAsync(sut, session);
        session.Changes.Clear();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ChangeOwnershipBoundaryAsync(sut, session, boundary, cancellation.Token));
    }

    public static IEnumerable<object[]> ChangeOwnershipSignerCases()
    {
        foreach (var mutation in new[] { "clear", "new", "reason" })
        foreach (var mode in new[] { "success", "optional-fallback", "awaited" })
            yield return [mutation, mode];
    }

    [Theory]
    [MemberData(nameof(ChangeOwnershipSignerCases))]
    public async Task ChangeOwnership_SignerCallbackCannotPublishTamperedObservation(string mutation, string mode)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session) = await ChangeOwnershipOpenAsync(signer: signer, manual: true);
        await ChangeOwnershipEditAsync(sut, session);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signer.Callback = async () =>
        {
            entered.TrySetResult();
            if (mode == "awaited") await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            ChangeOwnershipMutate(session, mutation);
            if (mode == "optional-fallback") throw new InvalidOperationException("signer-unavailable");
        };
        var operation = CreateCommandOperation(CreateCommandWorkspace(), "change-ownership/getdiff");
        var task = sut.ExecuteAsync(session, new GetDiffAction(), operation, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (mode == "awaited") Assert.False(task.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await AssertChangeOwnershipViolationAsync(() => task);
        Assert.Equal(1, signer.SignCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeOwnership_LastDiffViewCannotReplaceSignedObservation(bool optionalFallback)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session) = await ChangeOwnershipOpenAsync(signer: signer, manual: true);
        await ChangeOwnershipEditAsync(sut, session);
        var expected = session.LastDiff;
        signer.Callback = () =>
        {
            session.LastDiff = "forged-last-diff";
            if (optionalFallback) throw new InvalidOperationException("ordinary-unavailable");
            return Task.CompletedTask;
        };
        var operation = CreateCommandOperation(CreateCommandWorkspace(), "change-ownership/lastdiff");
        var observation = await sut.ExecuteAsync(session, new GetDiffAction(), operation, CancellationToken.None);
        Assert.Equal(expected, observation.Content);
        Assert.Equal(["src/Update.cs"], observation.Files);
        var receipt = Assert.IsType<DeveloperPatchVerificationReceipt>(observation.PatchVerification);
        if (optionalFallback)
            Assert.True(DeveloperPatchVerificationReceiptProtocol.Matches(receipt, session.DurableIdentitySha256!,
                operation.ForAction("getdiff"), session.Changes.Values.ToArray(), session.ExpectedWorkspaceSnapshotSha256!));
        else
            Assert.True(DeveloperPatchVerificationReceiptProtocol.MatchesAuthenticated(receipt, session.DurableIdentitySha256!,
                operation.ForAction("getdiff"), session.Changes.Values.ToArray(), session.ExpectedWorkspaceSnapshotSha256!, signer));
    }

    [Theory]
    [InlineData("cancellation")]
    [InlineData("durable")]
    public async Task ChangeOwnership_SignerPrimaryFailureKeepsPrecedence(string failure)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session) = await ChangeOwnershipOpenAsync(signer: signer, manual: true);
        await ChangeOwnershipEditAsync(sut, session);
        Exception primary = failure == "cancellation" ? new OperationCanceledException("primary") : new DurableOperationException("primary");
        signer.Callback = () => { session.Changes.Clear(); throw primary; };
        var operation = CreateCommandOperation(CreateCommandWorkspace(), "change-ownership/failure");
        Assert.Same(primary, await Record.ExceptionAsync(() => sut.ExecuteAsync(session, new GetDiffAction(), operation, CancellationToken.None)));
    }

    [Theory]
    [InlineData("diff", 1)]
    [InlineData("edit", 1)]
    [InlineData("edit", 2)]
    public async Task ChangeOwnership_FingerprintCallbackCannotHideTamper(string boundary, int call)
    {
        var fingerprint = new ChangeOwnershipFingerprint();
        var (sut, session) = await ChangeOwnershipOpenAsync(fingerprint: fingerprint);
        await ChangeOwnershipEditAsync(sut, session);
        fingerprint.Remaining = call;
        fingerprint.Callback = () => session.Changes["src/Update.cs"].OriginalContent = "poisoned-baseline";
        await AssertChangeOwnershipViolationAsync(() => ChangeOwnershipBoundaryAsync(sut, session, boundary));
        Assert.Equal(1, fingerprint.CallbackCalls);
        var expectedText = boundary == "edit" && call == 2 ? "OMEGA\n" : "ALPHA\n";
        Assert.Equal(expectedText, await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeOwnership_MutationCallbackStopsFurtherDispatch(bool primaryFailure)
    {
        var mutation = new ChangeOwnershipMutation();
        var (sut, session) = await ChangeOwnershipOpenAsync(mutation: mutation);
        await ChangeOwnershipEditAsync(sut, session);
        var primary = new DurableOperationException("mutation-primary");
        mutation.Callback = () => { session.Changes["src/Update.cs"].OriginalContent = "poisoned-baseline"; if (primaryFailure) throw primary; };
        var action = new ApplyTextEditsAction { Edits = [
            ChangeOwnershipEdit("src/Update.cs", "ALPHA", "OMEGA"),
            ChangeOwnershipEdit("src/Second.cs", "alpha", "SECOND") ] };
        if (primaryFailure)
            Assert.Same(primary, await Record.ExceptionAsync(() => sut.ExecuteAsync(session, action, CancellationToken.None)));
        else
            await AssertChangeOwnershipViolationAsync(() => sut.ExecuteAsync(session, action, CancellationToken.None));
        Assert.Equal(2, mutation.Calls);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs")));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("tamper")]
    [InlineData("durable")]
    [InlineData("cancellation")]
    public async Task ChangeOwnership_CompletionCallbackCannotReturnAliasedPatch(string mode)
    {
        var store = new ChangeOwnershipCheckpoint();
        var accessor = new AgentExecutionLeaseAccessor();
        var context = CreateContext() with { CommandWorkspace = DeveloperDurableOperationContextFactory.CreateWorkspace(Guid.NewGuid(), Guid.NewGuid(), "change-ownership/completion") };
        await File.WriteAllTextAsync(Path.Combine(_source, "src/Update.cs"), "alpha\n");
        var (sut, _) = CreateSut(sessionCheckpointStore: store, executionLeaseAccessor: accessor);
        using var scope = accessor.Push(CreateLease());
        var session = await sut.OpenAsync(context, CancellationToken.None);
        await ChangeOwnershipEditAsync(sut, session);
        Exception primary = mode == "cancellation" ? new OperationCanceledException("completion-primary") : new DurableOperationException("completion-primary");
        store.Callback = () =>
        {
            if (mode != "none") session.Changes["src/Update.cs"].NewContent = "checkpoint-forgery";
            if (mode is "durable" or "cancellation") throw primary;
        };
        if (mode == "tamper")
            await AssertChangeOwnershipViolationAsync(() => sut.CreatePatchAsync(session, "done", CancellationToken.None));
        else if (mode != "none")
            Assert.Same(primary, await Record.ExceptionAsync(() => sut.CreatePatchAsync(session, "done", CancellationToken.None)));
        else
        {
            var patch = await sut.CreatePatchAsync(session, "done", CancellationToken.None);
            Assert.NotSame(session.Changes["src/Update.cs"], Assert.Single(patch.Changes));
            session.Changes["src/Update.cs"].NewContent = "later-view";
            Assert.Equal("ALPHA\n", patch.Changes[0].NewContent);
        }
        Assert.Equal(1, store.Completions);
        Assert.NotNull(store.Artifact);
    }

    private async Task<(DeveloperToolExecutor Sut, DeveloperToolSession Session)> ChangeOwnershipOpenAsync(
        bool manual = false, ChangeOwnershipSigner? signer = null, ChangeOwnershipFingerprint? fingerprint = null,
        ChangeOwnershipMutation? mutation = null)
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src/Update.cs"), "alpha\n");
        await File.WriteAllTextAsync(Path.Combine(_source, "src/Second.cs"), "alpha\n");
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") };
        var sut = new DeveloperToolExecutor(new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] }),
            new RecordingDotnetTool(), options, durableFileMutationExecutor: mutation,
            workspaceFingerprintProvider: fingerprint, receiptAuthenticator: signer);
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        if (manual) session = WithDurableIdentity(session, CreateCommandWorkspace());
        return (sut, session);
    }

    private static TextEdit ChangeOwnershipEdit(string path, string before, string after) => new()
    {
        FilePath = path, Operation = PatchOperation.Update, ExpectedFileHash = Hash(before + "\n"),
        OldText = before, Replacement = after, Reason = "first"
    };

    private static Task<DeveloperObservation> ChangeOwnershipEditAsync(DeveloperToolExecutor sut, DeveloperToolSession session,
        string before = "alpha", string after = "ALPHA", CancellationToken token = default) =>
        sut.ExecuteAsync(session, new ApplyTextEditsAction { Edits = [ChangeOwnershipEdit("src/Update.cs", before, after)] }, token);

    private static async Task ChangeOwnershipBoundaryAsync(DeveloperToolExecutor sut, DeveloperToolSession session,
        string boundary, CancellationToken token = default)
    {
        switch (boundary)
        {
            case "patch": await sut.CreatePatchAsync(session, "done", token); break;
            case "diff": await sut.ExecuteAsync(session, new GetDiffAction(), token); break;
            case "finish": await sut.ExecuteAsync(session, new FinishAction(), token); break;
            case "edit": await ChangeOwnershipEditAsync(sut, session, "ALPHA", "OMEGA", token); break;
            default: throw new ArgumentOutOfRangeException(nameof(boundary));
        }
    }

    private static async Task AssertChangeOwnershipViolationAsync(Func<Task> action)
    {
        var exception = await Record.ExceptionAsync(action);
        Assert.NotNull(exception);
        Assert.Equal("CodingAgent.Application.Abstractions.DeveloperToolChangeIntegrityException", exception.GetType().FullName);
        Assert.False(exception is InvalidOperationException or IOException or UnauthorizedAccessException);
        Assert.DoesNotContain("poisoned", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("forgery", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static void ChangeOwnershipMutate(DeveloperToolSession session, string mutation)
    {
        if (mutation == "clear") session.Changes.Clear();
        else if (mutation == "null") session.Changes["src/Update.cs"] = null!;
        else if (mutation == "key-case")
        {
            var file = session.Changes["src/Update.cs"];
            session.Changes.Clear(); session.Changes["SRC/UPDATE.CS"] = file;
        }
        else ChangeOwnershipMutateFile(session.Changes["src/Update.cs"], mutation);
    }

    private static void ChangeOwnershipMutateFile(FilePatch file, string mutation)
    {
        switch (mutation)
        {
            case "path": file.FilePath = "src/Second.cs"; break;
            case "operation": file.Operation = PatchOperation.Delete; break;
            case "hash": file.OriginalContentHash = new string('b', 64); break;
            case "original": file.OriginalContent = "poisoned-baseline"; break;
            case "new": file.NewContent = "public-forgery"; break;
            case "diff": file.UnifiedDiff = "forged-diff"; break;
            case "reason": file.Reason = "forged-reason"; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }

    private static FilePatch ChangeOwnershipCopy(FilePatch file) => new()
    {
        FilePath = file.FilePath, Operation = file.Operation, OriginalContentHash = file.OriginalContentHash,
        OriginalContent = file.OriginalContent, NewContent = file.NewContent, UnifiedDiff = file.UnifiedDiff, Reason = file.Reason
    };

    private static void ChangeOwnershipAssertFile(FilePatch expected, FilePatch actual)
    {
        Assert.Equal(expected.FilePath, actual.FilePath); Assert.Equal(expected.Operation, actual.Operation);
        Assert.Equal(expected.OriginalContentHash, actual.OriginalContentHash); Assert.Equal(expected.OriginalContent, actual.OriginalContent);
        Assert.Equal(expected.NewContent, actual.NewContent); Assert.Equal(expected.UnifiedDiff, actual.UnifiedDiff); Assert.Equal(expected.Reason, actual.Reason);
    }

    private sealed class ChangeOwnershipSigner : IDeveloperReceiptAuthenticator
    {
        public Func<Task>? Callback { get; set; }
        public int SignCalls { get; private set; }
        public bool CanSign => true;
        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            new(DeveloperReceiptAuthenticationRuntimeCondition.Ready, 1, DateTimeOffset.UtcNow.AddDays(30));
        public DeveloperReceiptAuthentication Sign(string domain, ReadOnlySpan<byte> subject) => throw new NotSupportedException();
        public async ValueTask<DeveloperReceiptAuthentication> SignAsync(string domain, ReadOnlyMemory<byte> subject, CancellationToken token)
        {
            SignCalls++;
            if (Callback is not null) await Callback();
            return new DeveloperReceiptAuthentication("test-developer-receipt-authentication/v1", "test-signature", "test-key", 1, Convert.ToBase64String(new byte[64]));
        }
        public bool Verify(string domain, DeveloperReceiptAuthentication authentication, ReadOnlySpan<byte> subject) => true;
    }

    private sealed class ChangeOwnershipFingerprint : IWorkspaceFingerprintProvider
    {
        private readonly WorkspaceFingerprintProvider inner = new();
        public int Remaining { get; set; }
        public int CallbackCalls { get; private set; }
        public Action? Callback { get; set; }
        public async Task<string> ComputeAsync(string root, CancellationToken token)
        {
            var result = await inner.ComputeAsync(root, token);
            if (Remaining > 0 && --Remaining == 0) { CallbackCalls++; Callback?.Invoke(); }
            return result;
        }
    }

    private sealed class ChangeOwnershipMutation : IDurableFileMutationExecutor
    {
        private readonly DurableFileMutationExecutor inner = new(DisabledDurableOperationStore.Instance, new AgentExecutionLeaseAccessor());
        public Action? Callback { get; set; }
        public int Calls { get; private set; }
        public async Task<DurableFileMutationResult> ExecuteAsync(DurableFileMutationRequest request, CancellationToken token)
        {
            Calls++;
            var result = await inner.ExecuteAsync(request, token);
            Callback?.Invoke();
            return result;
        }
    }

    private sealed class ChangeOwnershipCheckpoint : IDeveloperSessionCheckpointStore, IDeveloperSessionStepStore
    {
        private readonly LocalDeveloperSessionCheckpointStore inner = new();
        public bool IsDurabilityEnabled => true;
        public Action? Callback { get; set; }
        public int Completions { get; private set; }
        public DeveloperSessionCompletionArtifact? Artifact { get; private set; }
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> GetStepsAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, CancellationToken cancellationToken = default) => inner.GetStepsAsync(lease, sessionId, sessionGeneration, cancellationToken);
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(AgentJournalExecutionLease lease, DeveloperSessionStepDefinition definition, CancellationToken cancellationToken = default) => inner.PrepareStepAsync(lease, definition, cancellationToken);
        public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(AgentJournalExecutionLease lease, DeveloperSessionStepCompletion completion, CancellationToken cancellationToken = default) => inner.CompleteStepAsync(lease, completion, cancellationToken);
        public Task<DeveloperSessionCheckpointSnapshot?> GetExistingAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, CancellationToken cancellationToken = default) => inner.GetExistingAsync(lease, sessionId, sessionGeneration, cancellationToken);
        public Task<DeveloperSessionCheckpointSnapshot> GetOrCreateAsync(AgentJournalExecutionLease lease, DeveloperSessionCheckpointDefinition definition, CancellationToken cancellationToken = default) => inner.GetOrCreateAsync(lease, definition, cancellationToken);
        public Task<DeveloperSessionCheckpointSnapshot> MarkMaterializedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, CancellationToken cancellationToken = default) => inner.MarkMaterializedAsync(lease, sessionId, sessionGeneration, cancellationToken);
        public async Task<DeveloperSessionCheckpointSnapshot> MarkCompletedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, DeveloperSessionCompletionArtifact artifact, CancellationToken cancellationToken = default)
        {
            Completions++; Artifact = artifact;
            var result = await inner.MarkCompletedAsync(lease, sessionId, sessionGeneration, artifact, cancellationToken);
            Callback?.Invoke();
            return result;
        }
        public Task<DeveloperSessionCheckpointSnapshot> MarkAbortedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, string reasonCode, CancellationToken cancellationToken = default) => inner.MarkAbortedAsync(lease, sessionId, sessionGeneration, reasonCode, cancellationToken);
        public Task<DeveloperSessionCheckpointSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, string reasonCode, CancellationToken cancellationToken = default) => inner.MarkManualRecoveryAsync(lease, sessionId, sessionGeneration, reasonCode, cancellationToken);
    }
}
