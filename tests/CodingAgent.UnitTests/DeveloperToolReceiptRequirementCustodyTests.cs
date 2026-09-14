using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Tools;

namespace CodingAgent.UnitTests;

[Collection(WorkspaceMaterializationTelemetryCollection.Name)]
public sealed class DeveloperToolReceiptRequirementCustodyTests : IDisposable
{
    private const string Baseline = "alpha\n";
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
    private readonly string _root;
    private readonly string _source;

    public DeveloperToolReceiptRequirementCustodyTests()
    {
        AssertPlainAncestors(_scratch);
        _root = Path.Combine(_scratch, "receipt-requirement-custody-" + _owner);
        Assert.False(Directory.Exists(_root) || File.Exists(_root));
        _source = Path.Combine(_root, "source");
        Directory.CreateDirectory(Path.Combine(_source, "src"));
        File.WriteAllText(Path.Combine(_root, ".fixture-owner"), _owner);
        File.WriteAllText(Path.Combine(_source, "src", "Update.cs"), Baseline);
    }

    public static IEnumerable<object[]> Mutations()
    {
        foreach (var kind in new[] { "build", "test", "patch" })
            foreach (var required in new[] { false, true })
                foreach (var phase in new[] { "after-constructor", "after-open", "command-await" })
                    foreach (var failure in Failures())
                        if (phase != "command-await" || kind != "patch")
                            yield return [kind, required, phase, failure];
    }

    public static IEnumerable<object[]> UnchangedPolicies()
    {
        foreach (var kind in new[] { "build", "test", "patch" })
            foreach (var required in new[] { false, true })
                foreach (var failure in Failures())
                    yield return [kind, required, failure];
    }

    public static IEnumerable<object[]> LateMutations()
    {
        foreach (var kind in new[] { "build", "test", "patch" })
            foreach (var required in new[] { false, true })
                foreach (var phase in new[] { "capability-callback", "sign-callback" })
                    yield return [kind, required, phase];
    }

    public static IEnumerable<object[]> Policies()
    {
        foreach (var kind in new[] { "build", "test", "patch" })
            foreach (var required in new[] { false, true })
                yield return [kind, required];
    }

    private static string[] Failures() => ["unavailable", "capability-invalid", "sign-crypto", "async-provider"];

    [Theory]
    [MemberData(nameof(Mutations))]
    public Task IssuerRetainsConstructionRequirement(string kind, bool required, string phase, string failure) =>
        ExerciseFailure(kind, required, phase, failure);

    [Theory]
    [MemberData(nameof(UnchangedPolicies))]
    public Task UnchangedRequirementPreservesFailurePolicy(string kind, bool required, string failure) =>
        ExerciseFailure(kind, required, "unchanged", failure);

    [Theory]
    [MemberData(nameof(LateMutations))]
    public Task ExistingPerReceiptSnapshotSurvivesSignerCallback(string kind, bool required, string phase) =>
        ExerciseFailure(kind, required, phase, phase == "capability-callback" ? "capability-invalid" : "sign-crypto");

    private async Task ExerciseFailure(string kind, bool required, string phase, string failure)
    {
        var options = Options(required);
        var dotnet = new DotnetStub { PauseCommand = phase == "command-await" ? kind : null };
        var signer = new Signer(failure);
        var sut = Create(options, dotnet, signer);
        void Mutate() => options.RequireAuthenticatedDeveloperVerificationBeforeFinish = !required;
        if (phase == "after-constructor") Mutate();
        var session = await Open(sut);
        try
        {
            await Prepare(sut, session, kind);
            if (phase == "after-open") Mutate();
            if (phase == "capability-callback") signer.OnCapability = Mutate;
            if (phase == "sign-callback") signer.OnSign = Mutate;
            DeveloperObservation? observation = null;
            var error = await Record.ExceptionAsync(async () =>
            {
                var execution = Execute(sut, session, kind);
                if (phase == "command-await")
                {
                    try
                    {
                        await dotnet.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                        Assert.False(execution.IsCompleted);
                        Mutate();
                    }
                    finally { dotnet.Release.TrySetResult(); }
                }
                observation = await execution;
            });
            if (required) AssertSanitized(error);
            else
            {
                Assert.Null(error);
                AssertReceipt(Assert.IsType<DeveloperObservation>(observation), session, kind, signed: false);
            }
            Assert.Equal(required ^ (phase != "unchanged"), options.RequireAuthenticatedDeveloperVerificationBeforeFinish);
            Assert.Equal(kind == "build" ? new[] { "restore", "build" } : kind == "test" ? ["test"] : [], dotnet.Calls);
            Assert.Equal(failure is "unavailable" or "capability-invalid" ? 0 : 1, signer.AsyncCalls);
            Assert.Equal(failure == "sign-crypto" ? 1 : 0, signer.SyncCalls);
            Assert.Equal(Baseline, File.ReadAllText(Path.Combine(_source, "src", "Update.cs")));
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(Policies))]
    public async Task AvailableSignerStillProducesBoundAuthenticatedReceipt(string kind, bool required)
    {
        var options = Options(required);
        var signer = new Signer("success");
        var sut = Create(options, new DotnetStub(), signer);
        options.RequireAuthenticatedDeveloperVerificationBeforeFinish = !required;
        var session = await Open(sut);
        try
        {
            await Prepare(sut, session, kind);
            var observation = await Execute(sut, session, kind);
            AssertReceipt(observation, session, kind, signed: true);
            Assert.Equal(1, signer.AsyncCalls);
            Assert.Equal(1, signer.SyncCalls);
            Assert.Equal(kind == "patch" ? DeveloperPatchVerificationReceiptProtocol.AuthenticationDomain :
                DeveloperCommandVerificationReceiptProtocol.AuthenticationDomain, signer.Domain);
            Assert.True(signer.SubjectLength > 0);
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(Policies))]
    public async Task CancellationDuringAsyncSigningPropagatesWithoutFallback(string kind, bool required)
    {
        var options = Options(required);
        var signer = new Signer("pause");
        var sut = Create(options, new DotnetStub(), signer);
        var session = await Open(sut);
        using var cancellation = new CancellationTokenSource();
        try
        {
            await Prepare(sut, session, kind);
            var execution = Execute(sut, session, kind, cancellation.Token);
            try
            {
                await signer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(execution.IsCompleted);
                options.RequireAuthenticatedDeveloperVerificationBeforeFinish = !required;
            }
            finally { cancellation.Cancel(); }
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.Equal(1, signer.AsyncCalls);
            Assert.Equal(0, signer.SyncCalls);
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(Policies))]
    public async Task UnclassifiedSignerErrorIsNotConvertedToFallback(string kind, bool required)
    {
        var options = Options(required);
        var signer = new Signer("unexpected");
        var sut = Create(options, new DotnetStub(), signer);
        options.RequireAuthenticatedDeveloperVerificationBeforeFinish = !required;
        var session = await Open(sut);
        try
        {
            await Prepare(sut, session, kind);
            var error = await Assert.ThrowsAsync<FormatException>(() => Execute(sut, session, kind));
            Assert.Same(signer.Unexpected, error);
            Assert.Equal(1, signer.AsyncCalls);
            Assert.Equal(1, signer.SyncCalls);
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [InlineData("build")]
    [InlineData("test")]
    [InlineData("patch")]
    public async Task InstancesCaptureSeparateRequirementsFromOneOptionsObject(string kind)
    {
        var options = Options(true);
        var strict = Create(options, new DotnetStub(), new Signer("unavailable"));
        options.RequireAuthenticatedDeveloperVerificationBeforeFinish = false;
        var optional = Create(options, new DotnetStub(), new Signer("unavailable"));
        options.RequireAuthenticatedDeveloperVerificationBeforeFinish = true;
        foreach (var sut in new[] { strict, optional })
        {
            var session = await Open(sut);
            try
            {
                await Prepare(sut, session, kind);
                if (ReferenceEquals(sut, strict))
                    AssertSanitized(await Record.ExceptionAsync(() => Execute(sut, session, kind)));
                else AssertReceipt(await Execute(sut, session, kind), session, kind, signed: false);
            }
            finally { await sut.CloseAsync(session, CancellationToken.None); }
        }
    }

    private AgentOptions Options(bool required) => new()
    {
        WorkspaceRoot = Path.Combine(_root, "workspaces"),
        RequireAuthenticatedDeveloperVerificationBeforeFinish = required
    };

    private DeveloperToolExecutor Create(AgentOptions options, IDotnetTool dotnet, IDeveloperReceiptAuthenticator signer) =>
        new(new ProjectPathValidator(new AgentSecurityOptions { AllowedWorkspaceRoots = [_root] }),
            dotnet, options, receiptAuthenticator: signer);

    private async Task<DeveloperToolSession> Open(DeveloperToolExecutor sut)
    {
        var id = Guid.NewGuid();
        var workspace = new DeveloperCommandWorkspaceContext("developer-session/" + id.ToString("N"), id, Guid.NewGuid());
        var step = new TaskStep
        {
            Id = "step-1", Title = "edit", Description = "synthetic edit", RequiredRole = "Developer",
            AllowedPaths = ["src/**"], TargetFiles = ["src/Update.cs"], AcceptanceCriteria = ["builds"]
        };
        var context = new DeveloperContext(step, new TaskPlan { Goal = "synthetic verification", Steps = [step] },
            new ProjectIndex { ProjectPath = _source }, null, null) with { CommandWorkspace = workspace };
        var opened = await sut.OpenAsync(context, CancellationToken.None);
        Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(opened.WorkingPath), StringComparison.Ordinal);
        // Local issuer fixture only: this attaches a valid identity, not a SQL lifecycle attestation.
        return new DeveloperToolSession
        {
            Id = opened.Id, SourcePath = opened.SourcePath, WorkingPath = opened.WorkingPath, Context = opened.Context,
            ToolSessionContract = DeveloperToolSessionContractProtocol.Current,
            DurableSessionId = workspace.WorkspaceId, DurableSessionGeneration = workspace.WorkspaceGeneration,
            DurableIdentitySha256 = DeveloperToolSessionContractProtocol.CreateIdentitySha256(workspace.WorkspaceId,
                workspace.WorkspaceGeneration, DeveloperToolSessionContractProtocol.Current),
            ExpectedWorkspaceSnapshotSha256 = opened.ExpectedWorkspaceSnapshotSha256, OwnsPhysicalWorkspace = true
        };
    }

    private static async Task Prepare(DeveloperToolExecutor sut, DeveloperToolSession session, string kind)
    {
        if (kind != "patch") return;
        var observation = await sut.ExecuteAsync(session, new ApplyTextEditsAction
        {
            Edits = [new TextEdit
            {
                FilePath = "src/Update.cs", Operation = PatchOperation.Update,
                ExpectedFileHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Baseline))).ToLowerInvariant(),
                OldText = "alpha", Replacement = "ALPHA"
            }]
        }, CancellationToken.None);
        Assert.True(observation.Success);
        Assert.Equal("ALPHA\n", File.ReadAllText(Path.Combine(session.WorkingPath, "src", "Update.cs")));
    }

    private static DurableOperationContext Operation(DeveloperToolSession session, string kind)
    {
        var workspace = Assert.IsType<DeveloperCommandWorkspaceContext>(session.Context.CommandWorkspace);
        return kind == "patch"
            ? DeveloperDurableOperationContextFactory.CreateInspectionAction("developer/step-1/candidate-1", 2, workspace)
            : new DurableOperationContext("developer/command/receipt-custody", "execute", workspace.WorkingDirectoryIdentity,
                workspace.WorkspaceId, workspace.WorkspaceGeneration);
    }

    private static Task<DeveloperObservation> Execute(DeveloperToolExecutor sut, DeveloperToolSession session,
        string kind, CancellationToken cancellationToken = default) =>
        sut.ExecuteAsync(session, kind switch
        {
            "build" => new BuildAction(), "test" => new TestAction(), "patch" => new GetDiffAction(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        }, Operation(session, kind), cancellationToken);

    private static void AssertSanitized(Exception? error)
    {
        var unavailable = Assert.IsType<DeveloperReceiptSigningUnavailableException>(error);
        Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, unavailable.Message);
        Assert.Null(unavailable.InnerException);
        Assert.DoesNotContain("synthetic-secret", unavailable.ToString(), StringComparison.Ordinal);
    }

    private static void AssertReceipt(DeveloperObservation observation, DeveloperToolSession session, string kind, bool signed)
    {
        Assert.True(observation.Success);
        var operation = Operation(session, kind).ForAction(kind == "patch" ? "getdiff" : kind);
        if (kind == "patch")
        {
            Assert.Null(observation.CommandVerification);
            var receipt = Assert.IsType<DeveloperPatchVerificationReceipt>(observation.PatchVerification);
            Assert.Equal(signed ? DeveloperPatchVerificationReceiptProtocol.AuthenticatedSchemaVersion :
                DeveloperPatchVerificationReceiptProtocol.CurrentSchemaVersion, receipt.SchemaVersion);
            var expected = DeveloperPatchVerificationReceiptProtocol.Create(session.DurableIdentitySha256!, operation,
                session.Changes.Values.ToArray(), receipt.WorkspaceSnapshotSha256!);
            Assert.Equal(expected.BindingSha256, receipt.BindingSha256);
            Assert.Equal(expected.PatchSetSha256, receipt.PatchSetSha256);
            Assert.Equal(1, receipt.ChangeCount);
            Assert.Equal(signed ? Signer.Signature : null, receipt.AuthenticationSignatureBase64);
        }
        else
        {
            Assert.Null(observation.PatchVerification);
            var receipt = Assert.IsType<DeveloperCommandVerificationReceipt>(observation.CommandVerification);
            Assert.Equal(signed ? DeveloperCommandVerificationReceiptProtocol.AuthenticatedSchemaVersion :
                DeveloperCommandVerificationReceiptProtocol.CurrentSchemaVersion, receipt.SchemaVersion);
            var expected = DeveloperCommandVerificationReceiptProtocol.Create(kind, session.DurableIdentitySha256!, operation,
                Assert.IsType<CommandResult>(observation.Command), receipt.WorkspaceSnapshotSha256!);
            Assert.Equal(expected.BindingSha256, receipt.BindingSha256);
            Assert.Equal(signed ? Signer.Signature : null, receipt.AuthenticationSignatureBase64);
        }
    }

    private sealed class DotnetStub : IDotnetTool
    {
        public string? PauseCommand { get; init; }
        public List<string> Calls { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CommandResult> RestoreAsync(string projectPath, CancellationToken cancellationToken) => Run("restore", cancellationToken);
        public Task<CommandResult> BuildAsync(string projectPath, CancellationToken cancellationToken) => Run("build", cancellationToken);
        public Task<CommandResult> TestAsync(string projectPath, CancellationToken cancellationToken) => Run("test", cancellationToken);
        private async Task<CommandResult> Run(string command, CancellationToken cancellationToken)
        {
            Calls.Add(command);
            if (PauseCommand == command)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return new CommandResult { Status = CommandExecutionStatus.Succeeded, FileName = "dotnet", Arguments = command, ExitCode = 0 };
        }
    }

    private sealed class Signer(string mode) : IDeveloperReceiptAuthenticator
    {
        public static string Signature => Convert.ToBase64String(new byte[64]);
        public Action? OnCapability { get; set; }
        public Action? OnSign { get; set; }
        public int AsyncCalls { get; private set; }
        public int SyncCalls { get; private set; }
        public string? Domain { get; private set; }
        public int SubjectLength { get; private set; }
        public FormatException Unexpected { get; } = new("synthetic-secret-unclassified");
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CanSign
        {
            get
            {
                OnCapability?.Invoke();
                if (mode == "capability-invalid") throw new InvalidOperationException("synthetic-secret-capability");
                return mode != "unavailable";
            }
        }
        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() => new(DeveloperReceiptAuthenticationRuntimeCondition.Ready);
        public DeveloperReceiptAuthentication Sign(string receiptDomain, ReadOnlySpan<byte> receiptSubject)
        {
            SyncCalls++;
            OnSign?.Invoke();
            if (mode == "sign-crypto") throw new CryptographicException("synthetic-secret-signing");
            if (mode == "unexpected") throw Unexpected;
            return new("test-developer-receipt-authentication/v1", "test-signature", "test-key", 1, Signature);
        }
        public async ValueTask<DeveloperReceiptAuthentication> SignAsync(string receiptDomain, ReadOnlyMemory<byte> receiptSubject,
            CancellationToken cancellationToken)
        {
            AsyncCalls++;
            Domain = receiptDomain;
            SubjectLength = receiptSubject.Length;
            cancellationToken.ThrowIfCancellationRequested();
            if (mode == "async-provider")
            {
                await Task.Yield();
                throw new DeveloperReceiptAuthenticationProviderUnavailableException();
            }
            if (mode == "pause")
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return Sign(receiptDomain, receiptSubject.Span);
        }
        public bool Verify(string receiptDomain, DeveloperReceiptAuthentication authentication, ReadOnlySpan<byte> receiptSubject) =>
            throw new NotSupportedException("These tests exercise the issuer, not cryptographic verification.");
    }

    private static void AssertPlainAncestors(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            Assert.False((current.Attributes & FileAttributes.ReparsePoint) != 0);
    }

    public void Dispose()
    {
        Assert.Equal(Path.Combine(_scratch, "receipt-requirement-custody-" + _owner), Path.GetFullPath(_root));
        Assert.Equal("receipt-requirement-custody-" + _owner, Path.GetRelativePath(_scratch, _root));
        AssertPlainAncestors(_root);
        Assert.Equal(_owner, File.ReadAllText(Path.Combine(_root, ".fixture-owner")));
        Assert.Equal(Baseline, File.ReadAllText(Path.Combine(_source, "src", "Update.cs")));
        var pending = new Stack<string>();
        pending.Push(_root);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                Assert.StartsWith(_root + Path.DirectorySeparatorChar, Path.GetFullPath(entry), StringComparison.Ordinal);
                var attributes = File.GetAttributes(entry);
                Assert.False((attributes & FileAttributes.ReparsePoint) != 0);
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
        Directory.Delete(_root, recursive: true);
    }
}
