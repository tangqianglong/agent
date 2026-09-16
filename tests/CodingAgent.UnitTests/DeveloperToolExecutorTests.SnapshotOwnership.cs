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
    public static IEnumerable<object[]> SnapshotOwnershipEntryCases()
    {
        foreach (var boundary in new[] { "edit", "diff", "build", "test", "patch", "finish", "read" })
        foreach (var mutation in new[] { "forged-disk", "other-hash", "null", "empty", "invalid", "uppercase" })
        foreach (var manual in new[] { false, true })
            yield return [boundary, mutation, manual];
    }

    [Theory]
    [MemberData(nameof(SnapshotOwnershipEntryCases))]
    public async Task SnapshotOwnership_FirstOperationCannotAdoptAReplacedBaseline(string boundary, string mutation, bool manual)
    {
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync(manual: manual);
        var original = session.ExpectedWorkspaceSnapshotSha256;
        string? forged = mutation switch
        {
            "null" => null, "empty" => "", "invalid" => "poisoned-snapshot",
            "uppercase" => original!.ToUpperInvariant(), _ => new string('f', 64)
        };
        if (mutation == "forged-disk")
        {
            await File.WriteAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs"), "outside-pipeline\n");
            forged = await new WorkspaceFingerprintProvider().ComputeAsync(session.WorkingPath, CancellationToken.None);
        }
        Assert.NotEqual(original, forged);
        session.ExpectedWorkspaceSnapshotSha256 = forged;
        await AssertSnapshotOwnershipViolationAsync(() => SnapshotOwnershipBoundaryAsync(sut, session, boundary));
        Assert.Empty(dotnet.Calls);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(_source, "src/Second.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotOwnership_ObservedViolationCannotBeReset(bool manual)
    {
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(manual: manual);
        var original = session.ExpectedWorkspaceSnapshotSha256;
        session.ExpectedWorkspaceSnapshotSha256 = new string('f', 64);
        await AssertSnapshotOwnershipViolationAsync(() => sut.CreatePatchAsync(session, "first", CancellationToken.None));
        session.ExpectedWorkspaceSnapshotSha256 = original;
        await AssertSnapshotOwnershipViolationAsync(() => sut.CreatePatchAsync(session, "restored", CancellationToken.None));
        Assert.False((await sut.ExecuteAsync(session, new AbortAction { Message = "abort" }, CancellationToken.None)).Success);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("diff")]
    [InlineData("build")]
    [InlineData("test")]
    [InlineData("patch")]
    [InlineData("finish")]
    [InlineData("read")]
    public async Task SnapshotOwnership_EntryCancellationKeepsPrecedence(string boundary)
    {
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync();
        session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot";
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var error = await Record.ExceptionAsync(() => SnapshotOwnershipBoundaryAsync(sut, session, boundary, cancellation.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Empty(dotnet.Calls);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("diff")]
    [InlineData("build")]
    [InlineData("test")]
    public async Task SnapshotOwnership_FingerprintCallbackCannotRebaselineExternalDrift(string boundary)
    {
        var fingerprint = new SnapshotOwnershipFingerprint();
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync(fingerprint: fingerprint);
        await File.WriteAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs"), "outside-pipeline\n");
        fingerprint.Callback = digest => { session.ExpectedWorkspaceSnapshotSha256 = digest; return Task.CompletedTask; };
        await AssertSnapshotOwnershipViolationAsync(() => SnapshotOwnershipBoundaryAsync(sut, session, boundary));
        Assert.Equal(1, fingerprint.CallbackCalls);
        Assert.Empty(dotnet.Calls);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
    }

    [Theory]
    [InlineData("restore", "tamper")]
    [InlineData("build", "tamper")]
    [InlineData("test", "tamper")]
    [InlineData("restore", "cancellation")]
    [InlineData("build", "cancellation")]
    [InlineData("test", "cancellation")]
    [InlineData("restore", "durable")]
    [InlineData("build", "durable")]
    [InlineData("test", "durable")]
    public async Task SnapshotOwnership_CommandCallbacksStopFurtherDispatchAndPreservePrimaryFailure(string phase, string mode)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync(manual: true, signer: signer);
        Exception primary = mode == "cancellation" ? new OperationCanceledException("primary") : new DurableOperationException("primary");
        dotnet.OnCommand = (command, _) =>
        {
            if (command != phase) return;
            session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot";
            if (mode != "tamper") throw primary;
        };
        Func<Task> action = () => SnapshotOwnershipBoundaryAsync(sut, session, phase == "test" ? "test" : "build");
        if (mode == "tamper") await AssertSnapshotOwnershipViolationAsync(action);
        else Assert.Same(primary, await Record.ExceptionAsync(action));
        Assert.Equal(phase == "build" ? ["restore", "build"] : new[] { phase }, dotnet.Calls);
        Assert.Equal(0, signer.SignCalls);
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("build")]
    [InlineData("test")]
    public async Task SnapshotOwnership_PostCommandFingerprintTamperCannotReachSigner(string phase)
    {
        var signer = new ChangeOwnershipSigner(); var fingerprint = new SnapshotOwnershipFingerprint();
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync(manual: true, signer: signer, fingerprint: fingerprint);
        fingerprint.Callback = _ =>
        {
            if (dotnet.Calls.LastOrDefault() == phase) session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot";
            return Task.CompletedTask;
        };
        await AssertSnapshotOwnershipViolationAsync(() => SnapshotOwnershipBoundaryAsync(sut, session, phase == "test" ? "test" : "build"));
        Assert.Equal(phase == "build" ? ["restore", "build"] : new[] { phase }, dotnet.Calls);
        Assert.Equal(0, signer.SignCalls);
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("build")]
    [InlineData("test")]
    public async Task SnapshotOwnership_SourceDriftReturnsFailureWithoutReceiptOrRebaselining(string phase)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session, dotnet) = await SnapshotOwnershipOpenAsync(manual: true, signer: signer);
        var original = session.ExpectedWorkspaceSnapshotSha256;
        dotnet.OnCommand = (command, root) =>
        {
            if (command == phase) File.WriteAllText(Path.Combine(root, "src/Second.cs"), "outside-pipeline\n");
        };
        var result = await SnapshotOwnershipCommandAsync(sut, session, phase == "test" ? "test" : "build");
        Assert.False(result.Success); Assert.Null(result.CommandVerification); Assert.Equal(0, signer.SignCalls);
        Assert.Equal(original, session.ExpectedWorkspaceSnapshotSha256);
        Assert.Equal(phase == "build" ? ["restore", "build"] : new[] { phase }, dotnet.Calls);
        dotnet.OnCommand = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(session, new GetDiffAction(), CancellationToken.None));
    }

    [Theory]
    [InlineData("build", "success")]
    [InlineData("test", "success")]
    [InlineData("diff", "success")]
    [InlineData("build", "fallback")]
    [InlineData("test", "fallback")]
    [InlineData("diff", "fallback")]
    [InlineData("build", "await")]
    [InlineData("test", "await")]
    [InlineData("diff", "await")]
    public async Task SnapshotOwnership_SignerCallbacksCannotPublishVerification(string boundary, string mode)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(manual: true, signer: signer);
        await ChangeOwnershipEditAsync(sut, session);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signer.Callback = async () =>
        {
            if (mode == "await") { entered.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            else session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot";
            if (mode == "fallback") throw new InvalidOperationException("optional signer unavailable");
        };
        var running = SnapshotOwnershipBoundaryAsync(sut, session, boundary);
        if (mode == "await")
        {
            try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot"; }
            finally { release.TrySetResult(); }
        }
        await AssertSnapshotOwnershipViolationAsync(() => running);
        Assert.Equal(1, signer.SignCalls);
    }

    [Theory]
    [InlineData("build", "cancellation")]
    [InlineData("test", "cancellation")]
    [InlineData("diff", "cancellation")]
    [InlineData("build", "durable")]
    [InlineData("test", "durable")]
    [InlineData("diff", "durable")]
    public async Task SnapshotOwnership_SignerPrimaryFailureKeepsIdentity(string boundary, string mode)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(manual: true, signer: signer);
        await ChangeOwnershipEditAsync(sut, session);
        Exception primary = mode == "cancellation" ? new OperationCanceledException("primary") : new DurableOperationException("primary");
        signer.Callback = () => { session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot"; throw primary; };
        Assert.Same(primary, await Record.ExceptionAsync(() => SnapshotOwnershipBoundaryAsync(sut, session, boundary)));
        Assert.Equal(1, signer.SignCalls);
    }

    [Theory]
    [InlineData("build", false)]
    [InlineData("test", false)]
    [InlineData("diff", false)]
    [InlineData("build", true)]
    [InlineData("test", true)]
    [InlineData("diff", true)]
    public async Task SnapshotOwnership_SameValueAssignmentAndOptionalFallbackRemainCompatible(string boundary, bool fallback)
    {
        var signer = new ChangeOwnershipSigner();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(manual: true, signer: signer);
        var initial = session.ExpectedWorkspaceSnapshotSha256;
        await ChangeOwnershipEditAsync(sut, session);
        var expected = session.ExpectedWorkspaceSnapshotSha256;
        Assert.NotEqual(initial, expected);
        signer.Callback = () =>
        {
            session.ExpectedWorkspaceSnapshotSha256 = new string(expected!.ToCharArray());
            if (fallback) throw new InvalidOperationException("optional signer unavailable");
            return Task.CompletedTask;
        };
        var operation = SnapshotOwnershipOperation();
        var result = await SnapshotOwnershipCommandAsync(sut, session, boundary);
        Assert.True(result.Success);
        if (boundary == "diff")
        {
            var receipt = Assert.IsType<DeveloperPatchVerificationReceipt>(result.PatchVerification);
            Assert.True(fallback
                ? DeveloperPatchVerificationReceiptProtocol.Matches(receipt, session.DurableIdentitySha256!, operation.ForAction("getdiff"), session.Changes.Values.ToArray(), expected!)
                : DeveloperPatchVerificationReceiptProtocol.MatchesAuthenticated(receipt, session.DurableIdentitySha256!, operation.ForAction("getdiff"), session.Changes.Values.ToArray(), expected!, signer));
        }
        else
        {
            var receipt = Assert.IsType<DeveloperCommandVerificationReceipt>(result.CommandVerification);
            Assert.Equal(expected, receipt.WorkspaceSnapshotSha256);
            var command = Assert.IsType<CommandResult>(result.Command);
            Assert.True(fallback
                ? DeveloperCommandVerificationReceiptProtocol.Matches(receipt, boundary, session.DurableIdentitySha256!, operation.ForAction(boundary), command, expected!)
                : DeveloperCommandVerificationReceiptProtocol.MatchesAuthenticated(receipt, boundary, session.DurableIdentitySha256!, operation.ForAction(boundary), command, expected!, signer));
        }
        Assert.Equal(expected, session.ExpectedWorkspaceSnapshotSha256);
        Assert.Equal(1, signer.SignCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotOwnership_ControlledEditsAdvanceAndRevertTheOwnedBaseline(bool manual)
    {
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(manual: manual);
        var initial = session.ExpectedWorkspaceSnapshotSha256;
        await ChangeOwnershipEditAsync(sut, session); var first = session.ExpectedWorkspaceSnapshotSha256;
        Assert.NotEqual(initial, first);
        await ChangeOwnershipEditAsync(sut, session, "ALPHA", "OMEGA");
        Assert.NotEqual(first, session.ExpectedWorkspaceSnapshotSha256);
        Assert.True((await sut.ExecuteAsync(session, new GetDiffAction(), CancellationToken.None)).Success);
        await ChangeOwnershipEditAsync(sut, session, "OMEGA", "alpha");
        Assert.Equal(initial, session.ExpectedWorkspaceSnapshotSha256);
        Assert.Empty((await sut.CreatePatchAsync(session, "reverted", CancellationToken.None)).Changes);
    }

    [Theory]
    [InlineData("tamper")]
    [InlineData("cancellation")]
    [InlineData("durable")]
    public async Task SnapshotOwnership_EditCallbackStopsSecondFileAndPreservesPrimaryFailure(string mode)
    {
        var mutation = new ChangeOwnershipMutation();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(mutation: mutation);
        Exception primary = mode == "cancellation" ? new OperationCanceledException("primary") : new DurableOperationException("primary");
        mutation.Callback = () => { session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot"; if (mode != "tamper") throw primary; };
        var edits = new ApplyTextEditsAction { Edits = [ChangeOwnershipEdit("src/Update.cs", "alpha", "ALPHA"), ChangeOwnershipEdit("src/Second.cs", "alpha", "SECOND")] };
        Func<Task> action = () => sut.ExecuteAsync(session, edits, CancellationToken.None);
        if (mode == "tamper") await AssertSnapshotOwnershipViolationAsync(action);
        else Assert.Same(primary, await Record.ExceptionAsync(action));
        Assert.Equal(1, mutation.Calls);
        Assert.Equal("alpha\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Second.cs")));
    }

    [Fact]
    public async Task SnapshotOwnership_PostEditFingerprintCannotPublishAReplacementBaseline()
    {
        var fingerprint = new SnapshotOwnershipFingerprint();
        var (sut, session, _) = await SnapshotOwnershipOpenAsync(fingerprint: fingerprint);
        var calls = 0;
        fingerprint.Callback = _ => { if (++calls == 2) session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot"; return Task.CompletedTask; };
        await AssertSnapshotOwnershipViolationAsync(() => ChangeOwnershipEditAsync(sut, session));
        Assert.Equal(2, calls);
        Assert.Equal("ALPHA\n", await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, "src/Update.cs")));
        Assert.Equal("poisoned-snapshot", session.ExpectedWorkspaceSnapshotSha256);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("tamper")]
    [InlineData("cancellation")]
    [InlineData("durable")]
    public async Task SnapshotOwnership_CompletionCallbackPreservesCustodyAndPrimaryFailure(string mode)
    {
        var store = new ChangeOwnershipCheckpoint(); var accessor = new AgentExecutionLeaseAccessor();
        var context = CreateContext() with { CommandWorkspace = DeveloperDurableOperationContextFactory.CreateWorkspace(Guid.NewGuid(), Guid.NewGuid(), "snapshot-ownership/completion") };
        await File.WriteAllTextAsync(Path.Combine(_source, "src/Update.cs"), "alpha\n");
        var (sut, _) = CreateSut(sessionCheckpointStore: store, executionLeaseAccessor: accessor);
        using var scope = accessor.Push(CreateLease());
        var session = await sut.OpenAsync(context, CancellationToken.None);
        await ChangeOwnershipEditAsync(sut, session);
        Exception primary = mode == "cancellation" ? new OperationCanceledException("primary") : new DurableOperationException("primary");
        store.Callback = () =>
        {
            if (mode != "none") session.ExpectedWorkspaceSnapshotSha256 = "poisoned-snapshot";
            if (mode is "cancellation" or "durable") throw primary;
        };
        Func<Task> action = () => sut.CreatePatchAsync(session, "done", CancellationToken.None);
        if (mode == "tamper") await AssertSnapshotOwnershipViolationAsync(action);
        else if (mode != "none") Assert.Same(primary, await Record.ExceptionAsync(action));
        else Assert.Single((await sut.CreatePatchAsync(session, "done", CancellationToken.None)).Changes);
        Assert.Equal(1, store.Completions); Assert.NotNull(store.Artifact);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    public async Task SnapshotOwnership_ManualFirstAssignmentCannotBeReplacedBeforeAdmission(string? initial)
    {
        var (sut, opened, _) = await SnapshotOwnershipOpenAsync();
        var manual = new DeveloperToolSession { Context = opened.Context, WorkingPath = opened.WorkingPath, SourcePath = opened.SourcePath,
            OwnsPhysicalWorkspace = false, ExpectedWorkspaceSnapshotSha256 = initial };
        manual.ExpectedWorkspaceSnapshotSha256 = opened.ExpectedWorkspaceSnapshotSha256;
        await AssertSnapshotOwnershipViolationAsync(() => sut.ExecuteAsync(manual, new GetDiffAction(), CancellationToken.None));
    }

    private async Task<(DeveloperToolExecutor Sut, DeveloperToolSession Session, RecordingDotnetTool Dotnet)> SnapshotOwnershipOpenAsync(
        bool manual = false, ChangeOwnershipSigner? signer = null, SnapshotOwnershipFingerprint? fingerprint = null, ChangeOwnershipMutation? mutation = null)
    {
        await File.WriteAllTextAsync(Path.Combine(_source, "src/Update.cs"), "alpha\n");
        await File.WriteAllTextAsync(Path.Combine(_source, "src/Second.cs"), "alpha\n");
        var dotnet = new RecordingDotnetTool();
        var sut = new DeveloperToolExecutor(new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] }),
            dotnet, new AgentOptions { WorkspaceRoot = Path.Combine(_root, "managed-workspaces") },
            durableFileMutationExecutor: mutation, workspaceFingerprintProvider: fingerprint, receiptAuthenticator: signer);
        var session = await sut.OpenAsync(CreateContext(), CancellationToken.None);
        if (manual) session = WithDurableIdentity(session, CreateCommandWorkspace());
        return (sut, session, dotnet);
    }

    private static DurableOperationContext SnapshotOwnershipOperation() => CreateCommandOperation(CreateCommandWorkspace(), "snapshot-ownership/verify");

    private static Task<DeveloperObservation> SnapshotOwnershipCommandAsync(DeveloperToolExecutor sut, DeveloperToolSession session, string boundary) =>
        sut.ExecuteAsync(session, boundary switch { "build" => new BuildAction(), "test" => new TestAction(), "diff" => new GetDiffAction(), _ => throw new ArgumentOutOfRangeException(nameof(boundary)) },
            SnapshotOwnershipOperation(), CancellationToken.None);

    private static async Task SnapshotOwnershipBoundaryAsync(DeveloperToolExecutor sut, DeveloperToolSession session, string boundary, CancellationToken token = default)
    {
        if (boundary == "patch") { await sut.CreatePatchAsync(session, "done", token); return; }
        DeveloperAction action = boundary switch
        {
            "build" => new BuildAction(), "test" => new TestAction(), "diff" => new GetDiffAction(), "finish" => new FinishAction(),
            "read" => new ReadFileAction { FilePath = "src/Update.cs" },
            "edit" => new ApplyTextEditsAction { Edits = [ChangeOwnershipEdit("src/Update.cs", "alpha", "ALPHA")] },
            _ => throw new ArgumentOutOfRangeException(nameof(boundary))
        };
        await sut.ExecuteAsync(session, action, SnapshotOwnershipOperation(), token);
    }

    private static async Task AssertSnapshotOwnershipViolationAsync(Func<Task> action)
    {
        var exception = await Record.ExceptionAsync(action);
        Assert.NotNull(exception);
        Assert.Equal("CodingAgent.Application.Abstractions.DeveloperToolWorkspaceSnapshotIntegrityException", exception.GetType().FullName);
        Assert.False(exception is InvalidOperationException or IOException or UnauthorizedAccessException);
        Assert.DoesNotContain("poisoned", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SnapshotOwnershipFingerprint : IWorkspaceFingerprintProvider
    {
        private readonly WorkspaceFingerprintProvider inner = new();
        public Func<string, Task>? Callback { get; set; }
        public int CallbackCalls { get; private set; }
        public async Task<string> ComputeAsync(string root, CancellationToken token)
        {
            var digest = await inner.ComputeAsync(root, token);
            if (Callback is not null) { CallbackCalls++; await Callback(digest); }
            return digest;
        }
    }
}
