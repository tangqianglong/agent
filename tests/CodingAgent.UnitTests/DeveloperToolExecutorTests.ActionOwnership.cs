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
    public static IEnumerable<object[]> ActionOwnershipEditCases()
    {
        foreach (var boundary in new[] { "pre-fingerprint", "mutation", "post-fingerprint" })
        foreach (var field in new[] { "reason", "edits-null", "edits-clear", "edits-count", "edits-order", "edit-null",
            "path", "operation", "hash", "old-text", "start-line", "start-column", "end-line", "end-column", "replacement", "edit-reason" })
            yield return [boundary, field];
    }

    [Theory]
    [MemberData(nameof(ActionOwnershipEditCases))]
    public async Task ActionOwnership_ChangedEditGraphStopsAtItsFirstObservedBoundary(string boundary, string field)
    {
        var mutation = new ChangeOwnershipMutation();
        var fingerprint = new SnapshotOwnershipFingerprint();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(mutation: mutation, fingerprint: fingerprint);
        var action = ActionOwnershipEdits();
        var originalSnapshot = session.ExpectedWorkspaceSnapshotSha256;
        var calls = 0;
        if (boundary == "mutation") mutation.Callback = () => ActionOwnershipMutate(action, field);
        else fingerprint.Callback = _ =>
        {
            if (++calls == (boundary == "pre-fingerprint" ? 1 : 2)) ActionOwnershipMutate(action, field);
            return Task.CompletedTask;
        };

        await AssertActionOwnershipViolationAsync(() => sut.ExecuteAsync(session, action, CancellationToken.None));
        Assert.Equal(boundary == "pre-fingerprint" ? 0 : 1, mutation.Calls);
        Assert.Equal(boundary == "pre-fingerprint" ? "alpha\n" : "ALPHA\n",
            await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs")));
        Assert.Equal(originalSnapshot, session.ExpectedWorkspaceSnapshotSha256);
        if (boundary != "post-fingerprint") Assert.Empty(session.Changes);
        else Assert.Equal("first", Assert.Single(session.Changes).Value.Reason);
    }

    [Theory]
    [InlineData("pre-fingerprint")]
    [InlineData("mutation")]
    [InlineData("post-fingerprint")]
    public async Task ActionOwnership_EqualContentReplacementIsAllowedAndCallerObjectsRemainUnmodified(string boundary)
    {
        var mutation = new ChangeOwnershipMutation();
        var fingerprint = new SnapshotOwnershipFingerprint();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(mutation: mutation, fingerprint: fingerprint);
        var action = ActionOwnershipEdits();
        action.Reason = "Unicode \ud800 \udfff \ud83d\ude80\r\n";
        action.Edits[0].Reason = "first \ud800\r\n";
        var retainedList = action.Edits;
        var retainedEdit = action.Edits[0];
        Action replace = () => action.Edits = action.Edits.Select(ActionOwnershipCopyEdit).ToList();
        if (boundary == "mutation") mutation.Callback = replace;
        else fingerprint.Callback = _ => { replace(); return Task.CompletedTask; };
        var result = await sut.ExecuteAsync(session, action, CancellationToken.None);
        Assert.True(result.Success); Assert.Equal(2, mutation.Calls); Assert.Equal(2, result.Edits.Count);
        Assert.NotSame(retainedList, action.Edits); Assert.NotSame(retainedEdit, action.Edits[0]);
        Assert.Equal("ALPHA", retainedEdit.Replacement); Assert.Equal("first \ud800\r\n", retainedEdit.Reason);
        Assert.Equal("first \ud800\r\n", session.Changes["src/Update.cs"].Reason);
        Assert.Equal("ALPHA\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
        Assert.Equal("SECOND\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs")));
    }

    [Fact]
    public async Task ActionOwnership_ExactUtf16ReasonComparisonDoesNotCollapseMalformedSurrogates()
    {
        var fingerprint = new SnapshotOwnershipFingerprint();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(fingerprint: fingerprint);
        var action = ActionOwnershipEdits(); action.Edits[0].Reason = "\ud800";
        fingerprint.Callback = _ => { action.Edits[0].Reason = "\ud801"; return Task.CompletedTask; };
        await AssertActionOwnershipViolationAsync(() => sut.ExecuteAsync(session, action, CancellationToken.None));
        Assert.Empty(session.Changes);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
    }

    public static IEnumerable<object[]> ActionOwnershipCommandCases()
    {
        foreach (var boundary in new[] { "pre-fingerprint", "restore", "post-restore", "build", "post-build", "sign" })
            yield return ["build", boundary];
        foreach (var boundary in new[] { "pre-fingerprint", "test", "post-test", "sign" })
            yield return ["test", boundary];
        foreach (var boundary in new[] { "pre-fingerprint", "sign" }) yield return ["diff", boundary];
    }

    [Theory]
    [MemberData(nameof(ActionOwnershipCommandCases))]
    public async Task ActionOwnership_CommandAndReceiptCallbacksCannotReturnAcceptedDrift(string kind, string boundary)
    {
        var fingerprint = new SnapshotOwnershipFingerprint(); var signer = new ChangeOwnershipSigner();
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync(manual: true, fingerprint: fingerprint, signer: signer);
        DeveloperAction action = kind switch
        {
            "build" => new BuildAction { Reason = "canonical" },
            "test" => new TestAction { ProjectPath = "src/Update.cs" },
            _ => new GetDiffAction { Reason = "canonical" }
        };
        void Mutate() { if (action is TestAction test) test.ProjectPath = "../poisoned"; else action.Reason = "poisoned"; }
        var fingerprintCalls = 0;
        fingerprint.Callback = _ =>
        {
            fingerprintCalls++;
            if ((boundary == "pre-fingerprint" && fingerprintCalls == 1) ||
                (boundary is "post-restore" or "post-test" && fingerprintCalls == 2) ||
                (boundary == "post-build" && fingerprintCalls == 3)) Mutate();
            return Task.CompletedTask;
        };
        dotnet.OnCommand = (name, _) => { if (name == boundary) Mutate(); };
        signer.Callback = () => { if (boundary == "sign") Mutate(); return Task.CompletedTask; };
        await AssertActionOwnershipViolationAsync(() => sut.ExecuteAsync(session, action, SnapshotOwnershipOperation(), CancellationToken.None));
        var expectedCommands = kind == "diff" || boundary == "pre-fingerprint" ? 0
            : kind == "test" || boundary is "restore" or "post-restore" ? 1 : 2;
        Assert.Equal(expectedCommands, dotnet.Calls.Count);
        Assert.Equal(boundary == "sign" ? 1 : 0, signer.SignCalls);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("test")]
    [InlineData("diff")]
    public async Task ActionOwnership_OptionalSigningFallbackCannotDowngradeObservedDrift(string kind)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(manual: true, signer: signer);
        DeveloperAction action = kind switch { "build" => new BuildAction(), "test" => new TestAction(), _ => new GetDiffAction() };
        signer.Callback = () => { action.Reason = "poisoned"; throw new InvalidOperationException("optional-signing-failure"); };
        await AssertActionOwnershipViolationAsync(() => sut.ExecuteAsync(session, action, SnapshotOwnershipOperation(), CancellationToken.None));
        Assert.Equal(1, signer.SignCalls);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("test")]
    [InlineData("diff")]
    public async Task ActionOwnership_SignerIOExceptionIsNotAnOptionalFallbackAndRetainsPrimaryIdentity(string kind)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(manual: true, signer: signer);
        DeveloperAction action = kind switch { "build" => new BuildAction(), "test" => new TestAction(), _ => new GetDiffAction() };
        var primary = new IOException("primary-signing-io");
        signer.Callback = () => { action.Reason = "poisoned"; throw primary; };
        Assert.Same(primary, await Record.ExceptionAsync(() => sut.ExecuteAsync(session, action, SnapshotOwnershipOperation(), CancellationToken.None)));
        Assert.Equal(1, signer.SignCalls);
    }

    public static IEnumerable<object[]> ActionOwnershipPrimaryCases()
    {
        foreach (var boundary in new[] { "fingerprint", "mutation", "command" })
        foreach (var failure in new[] { "io", "cancellation", "durable" }) yield return [boundary, failure];
    }

    [Theory]
    [MemberData(nameof(ActionOwnershipPrimaryCases))]
    public async Task ActionOwnership_ThrowingCallbackPreservesPrimaryExceptionIdentity(string boundary, string failure)
    {
        var mutation = new ChangeOwnershipMutation(); var fingerprint = new SnapshotOwnershipFingerprint();
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync(mutation: mutation, fingerprint: fingerprint);
        DeveloperAction action = boundary == "command" ? new BuildAction() : ActionOwnershipEdits();
        Exception primary = failure switch { "io" => new IOException("primary"), "cancellation" => new OperationCanceledException("primary"), _ => new DurableOperationException("primary") };
        void Callback() { action.Reason = "poisoned"; throw primary; }
        if (boundary == "fingerprint") fingerprint.Callback = _ => { Callback(); return Task.CompletedTask; };
        if (boundary == "mutation") mutation.Callback = Callback;
        if (boundary == "command") dotnet.OnCommand = (_, _) => Callback();
        Assert.Same(primary, await Record.ExceptionAsync(() => sut.ExecuteAsync(session, action, CancellationToken.None)));
        Assert.Equal(boundary == "mutation" ? 1 : 0, mutation.Calls);
        Assert.Equal(boundary == "command" ? 1 : 0, dotnet.Calls.Count);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs")));
    }

    [Theory]
    [InlineData("fingerprint")]
    [InlineData("mutation")]
    [InlineData("command")]
    [InlineData("sign")]
    public async Task ActionOwnership_SilentCancellationRetainsPriorityOverDrift(string boundary)
    {
        using var cancellation = new CancellationTokenSource();
        var mutation = new ChangeOwnershipMutation(); var fingerprint = new SnapshotOwnershipFingerprint(); var signer = new ChangeOwnershipSigner();
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync(manual: boundary == "sign", mutation: mutation, fingerprint: fingerprint, signer: signer);
        DeveloperAction action = boundary is "command" or "sign" ? new BuildAction() : ActionOwnershipEdits();
        void Callback() { action.Reason = "poisoned"; cancellation.Cancel(); }
        if (boundary == "fingerprint") fingerprint.Callback = _ => { Callback(); return Task.CompletedTask; };
        if (boundary == "mutation") mutation.Callback = Callback;
        if (boundary == "command") dotnet.OnCommand = (_, _) => Callback();
        if (boundary == "sign") signer.Callback = () => { Callback(); return Task.CompletedTask; };
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ExecuteAsync(session, action, SnapshotOwnershipOperation(), cancellation.Token));
        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActionOwnership_RealAwaitedFingerprintRendezvousRejectsLateEditsBeforeDispatch(bool equalReplacement)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fingerprint = new SnapshotOwnershipFingerprint(); var mutation = new ChangeOwnershipMutation();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(fingerprint: fingerprint, mutation: mutation);
        var action = ActionOwnershipEdits();
        fingerprint.Callback = async _ => { entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var execution = sut.ExecuteAsync(session, action, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(execution.IsCompleted);
            if (equalReplacement) action.Edits = action.Edits.Select(ActionOwnershipCopyEdit).ToList();
            else action.Edits[1].Replacement = "poisoned";
        }
        finally { release.TrySetResult(); }
        if (equalReplacement) { Assert.True((await execution.WaitAsync(TimeSpan.FromSeconds(10))).Success); Assert.Equal(2, mutation.Calls); }
        else { await AssertActionOwnershipViolationAsync(() => execution.WaitAsync(TimeSpan.FromSeconds(10))); Assert.Equal(0, mutation.Calls); }
    }

    [Theory]
    [InlineData("oversized-null-list")]
    [InlineData("metadata-budget")]
    [InlineData("invalid-option")]
    [InlineData("empty")]
    public async Task ActionOwnership_InheritedCountAndPreparationAdmissionRunBeforeCopyAndCallbacks(string kind)
    {
        var fingerprint = new SnapshotOwnershipFingerprint();
        var options = new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces"), MaxDeveloperEditPreparationBytes = kind == "invalid-option" ? 0 : 128 };
        var (sut, _) = CreateSut(options: options, workspaceFingerprintProvider: fingerprint);
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        var action = new ApplyTextEditsAction();
        if (kind == "oversized-null-list") action.Edits = Enumerable.Repeat<TextEdit>(null!, 51).ToList();
        if (kind is "metadata-budget" or "invalid-option") action.Edits = [new TextEdit { FilePath = "../poisoned", Reason = new string('x', 129) }];
        fingerprint.Callback = _ => throw new InvalidOperationException("callback-must-not-run");
        var exception = await Record.ExceptionAsync(() => sut.ExecuteAsync(session, action, CancellationToken.None));
        if (kind == "empty") Assert.IsType<InvalidOperationException>(exception);
        else Assert.Equal("Developer edit batch exceeds the configured preparation payload limit.", Assert.IsType<InvalidDataException>(exception).Message);
        Assert.Equal(0, fingerprint.CallbackCalls);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("durable")]
    [InlineData("session")]
    public async Task ActionOwnership_InheritedEntryDenialsPrecedeMalformedEditCapture(string denial)
    {
        using var cancellation = new CancellationTokenSource();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync();
        if (denial == "cancel") cancellation.Cancel();
        if (denial == "session") session.Changes.Add("src/Update.cs", new FilePatch { FilePath = "src/Update.cs" });
        if (denial == "durable")
        {
            (sut, _) = CreateSut(commandOperationStore: new DurableStoreStub());
        }
        var action = new ApplyTextEditsAction { Edits = null! };
        var exception = await Record.ExceptionAsync(() => sut.ExecuteAsync(session, action, cancellation.Token));
        Assert.NotNull(exception);
        if (denial == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(exception);
        else if (denial == "durable") Assert.IsAssignableFrom<DurableOperationException>(exception);
        else Assert.Equal("CodingAgent.Application.Abstractions.DeveloperToolChangeIntegrityException", exception.GetType().FullName);
    }

    [Fact]
    public async Task ActionOwnership_OrdinarySecondFileConflictStillRetainsFirstEditAndAdvancesSnapshot()
    {
        var mutation = new ChangeOwnershipMutation();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(mutation: mutation);
        var action = ActionOwnershipEdits(); action.Edits[1].ExpectedFileHash = new string('0', 64);
        var before = session.ExpectedWorkspaceSnapshotSha256;
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(session, action, CancellationToken.None));
        Assert.Equal(1, mutation.Calls); Assert.NotEqual(before, session.ExpectedWorkspaceSnapshotSha256);
        Assert.Equal("ALPHA\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs")));
        Assert.True((await sut.ExecuteAsync(session, new GetDiffAction(), CancellationToken.None)).Success);
    }

    private static ApplyTextEditsAction ActionOwnershipEdits() => new()
    {
        Reason = "canonical",
        Edits = [ChangeOwnershipEdit("src/Update.cs", "alpha", "ALPHA"), ChangeOwnershipEdit("src/Second.cs", "alpha", "SECOND")]
    };

    private static TextEdit ActionOwnershipCopyEdit(TextEdit edit) => new()
    {
        FilePath = edit.FilePath, Operation = edit.Operation, ExpectedFileHash = edit.ExpectedFileHash,
        OldText = edit.OldText, StartLine = edit.StartLine, StartColumn = edit.StartColumn,
        EndLine = edit.EndLine, EndColumn = edit.EndColumn, Replacement = edit.Replacement, Reason = edit.Reason
    };

    private static void ActionOwnershipMutate(ApplyTextEditsAction action, string field)
    {
        switch (field)
        {
            case "reason": action.Reason = "poisoned"; break;
            case "edits-null": action.Edits = null!; break;
            case "edits-clear": action.Edits.Clear(); break;
            case "edits-count": action.Edits.AddRange(Enumerable.Repeat(ActionOwnershipCopyEdit(action.Edits[0]), 50)); break;
            case "edits-order": action.Edits.Reverse(); break;
            case "edit-null": action.Edits[0] = null!; break;
            case "path": action.Edits[0].FilePath = "src/Second.cs"; break;
            case "operation": action.Edits[0].Operation = PatchOperation.Delete; break;
            case "hash": action.Edits[0].ExpectedFileHash = new string('0', 64); break;
            case "old-text": action.Edits[0].OldText = "poisoned"; break;
            case "start-line": action.Edits[0].StartLine = 1; break;
            case "start-column": action.Edits[0].StartColumn = 1; break;
            case "end-line": action.Edits[0].EndLine = 1; break;
            case "end-column": action.Edits[0].EndColumn = 2; break;
            case "replacement": action.Edits[0].Replacement = "poisoned"; break;
            case "edit-reason": action.Edits[0].Reason = "poisoned"; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    private static async Task AssertActionOwnershipViolationAsync(Func<Task> action)
    {
        var exception = await Record.ExceptionAsync(action);
        Assert.IsType<DeveloperSessionStepIntegrityException>(exception);
        Assert.Equal("Developer tool action changed after admission.", exception.Message);
        Assert.False(exception is InvalidOperationException or IOException or UnauthorizedAccessException);
        Assert.DoesNotContain("poisoned", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
