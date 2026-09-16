using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Tools;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperToolExecutorTests
{
    public static TheoryData<string> ContextOwnershipModes => new()
    {
        "caller", "view", "manual", "open-callback"
    };

    public static IEnumerable<object[]> ContextOwnershipDenyCases =>
        from mode in new[] { "caller", "view", "manual", "open-callback" }
        from mutation in new[] { "flag", "remove", "rename", "replace-list", "replace-entry" }
        select new object[] { mode, mutation };

    public static IEnumerable<object[]> ContextOwnershipWriteCases =>
        from mode in new[] { "caller", "view", "manual", "open-callback" }
        from mutation in new[] { "add", "replace" }
        from operation in new[] { PatchOperation.Create, PatchOperation.Update, PatchOperation.Delete }
        select new object[] { mode, mutation, operation };

    public static IEnumerable<object[]> ContextOwnershipAdmissionCases =>
        from mode in new[] { "caller", "view", "manual", "open-callback" }
        from mutation in new[] { "add", "replace", "rename" }
        select new object[] { mode, mutation };

    public static IEnumerable<object[]> ContextOwnershipShrinkCases =>
        from mode in new[] { "caller", "view", "manual", "open-callback" }
        from mutation in new[] { "clear", "replace" }
        select new object[] { mode, mutation };

    [Theory]
    [MemberData(nameof(ContextOwnershipDenyCases))]
    public async Task ContextOwnership_IndexedDenySurvivesEveryPublicMutation(string mode, string mutation)
    {
        const string path = "src/PolicyOnly.cs";
        const string body = "public class PolicyOnly {}\n";
        File.WriteAllText(Path.Combine(_source, path), body);
        var context = CreateContext(new ProjectIndex
        {
            Files = [new ProjectFileEntry { RelativePath = path, IsSensitive = true }],
            Symbols = [new ProjectSymbolEntry { Id = "T:PolicyOnly", Name = "PolicyOnly", QualifiedName = "PolicyOnly", RelativePath = path }],
            SymbolReferences = [new ProjectSymbolReference { TargetSymbolId = "T:PolicyOnly", RelativePath = path }]
        });
        var (sut, session) = await OpenContextOwnershipCaseAsync(context, mode, value =>
        {
            switch (mutation)
            {
                case "flag": value.ProjectIndex.Files[0].IsSensitive = false; break;
                case "remove": value.ProjectIndex.Files.Clear(); break;
                case "rename": value.ProjectIndex.Files[0].RelativePath = "src/Other.cs"; break;
                case "replace-list": value.ProjectIndex.Files = []; break;
                case "replace-entry": value.ProjectIndex.Files[0] = new ProjectFileEntry { RelativePath = path }; break;
                default: throw new InvalidOperationException(mutation);
            }
        });
        try
        {
            // The benign body is deliberately not rejected by the independent secret classifier.
            await AssertContextOwnershipDeniedAsync(sut, session, path, "PolicyOnly");
            Assert.Empty((await sut.ExecuteAsync(session, new FindSymbolAction { Query = "PolicyOnly" }, CancellationToken.None)).Files);
            Assert.Empty((await sut.ExecuteAsync(session, new FindReferencesAction { SymbolId = "T:PolicyOnly" }, CancellationToken.None)).Files);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session,
                new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = path, Operation = PatchOperation.Update,
                    ExpectedFileHash = Hash(body), OldText = "PolicyOnly", Replacement = "Changed" }] }, CancellationToken.None));
            Assert.Equal(body, await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, path)));
            Assert.Empty(session.Changes);
            session.Changes[path] = new FilePatch { FilePath = path, Operation = PatchOperation.Update,
                OriginalContent = body, NewContent = "public class Changed {}\n", UnifiedDiff = "safe diff" };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.CreatePatchAsync(session, "summary", CancellationToken.None));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new GetDiffAction(), CancellationToken.None));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new FinishAction(), CancellationToken.None));
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(ContextOwnershipWriteCases))]
    public async Task ContextOwnership_WriteScopeCannotBeWidened(string mode, string mutation, PatchOperation operation)
    {
        const string path = "other/Outside.cs";
        const string body = "public class Outside {}\n";
        Directory.CreateDirectory(Path.Combine(_source, "other"));
        if (operation != PatchOperation.Create) File.WriteAllText(Path.Combine(_source, path), body);
        var context = CreateContext();
        var (sut, session) = await OpenContextOwnershipCaseAsync(context, mode, value =>
        {
            if (mutation == "add") value.Plan.Steps[0].AllowedPaths.Add("other/**");
            else value.WorkItem.AllowedPaths = ["**"];
        });
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session,
                new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = path, Operation = operation,
                    ExpectedFileHash = Hash(body), OldText = operation == PatchOperation.Update ? "Outside" : null,
                    Replacement = operation == PatchOperation.Create ? body : operation == PatchOperation.Update ? "Changed" : null }] }, CancellationToken.None));
            Assert.Empty(session.Changes);
            if (operation == PatchOperation.Create) Assert.False(File.Exists(Path.Combine(session.WorkingPath, path)));
            else Assert.Equal(body, await File.ReadAllTextAsync(Path.Combine(session.WorkingPath, path)));
            await AssertContextOwnershipDeniedAsync(sut, session, path, "Outside");
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(ContextOwnershipAdmissionCases))]
    public async Task ContextOwnership_IndexCannotAdmitPreviouslyUnindexedFiles(string mode, string mutation)
    {
        const string path = "other/Outside.cs";
        Directory.CreateDirectory(Path.Combine(_source, "other"));
        File.WriteAllText(Path.Combine(_source, path), "public class Outside {}\n");
        var context = CreateContext(new ProjectIndex { Files = [new ProjectFileEntry { RelativePath = "src/Original.cs" }] });
        var (sut, session) = await OpenContextOwnershipCaseAsync(context, mode, value =>
        {
            if (mutation == "add") value.ProjectIndex.Files.Add(new ProjectFileEntry { RelativePath = path });
            else if (mutation == "replace") value.ProjectIndex.Files = [new ProjectFileEntry { RelativePath = path }];
            else value.ProjectIndex.Files[0].RelativePath = path;
        });
        try { await AssertContextOwnershipDeniedAsync(sut, session, path, "Outside"); }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(ContextOwnershipShrinkCases))]
    public async Task ContextOwnership_OriginalAdmissionAndWriteScopeRemainUsable(string mode, string mutation)
    {
        const string path = "src/Original.cs";
        const string body = "public class Original {}\n";
        File.WriteAllText(Path.Combine(_source, path), body);
        var context = CreateContext();
        var (sut, session) = await OpenContextOwnershipCaseAsync(context, mode, value =>
        {
            if (mutation == "clear") value.WorkItem.AllowedPaths.Clear();
            else value.WorkItem.AllowedPaths = ["other/**"];
            value.ProjectIndex.Files = [new ProjectFileEntry { RelativePath = path, IsSensitive = true }];
        });
        try
        {
            Assert.Equal(body, (await sut.ExecuteAsync(session, new ReadFileAction { FilePath = path }, CancellationToken.None)).Content);
            await sut.ExecuteAsync(session, new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = path,
                ExpectedFileHash = Hash(body), OldText = "Original", Replacement = "Changed" }] }, CancellationToken.None);
            var patch = await sut.CreatePatchAsync(session, "summary", CancellationToken.None);
            Assert.Equal("public class Changed {}\n", Assert.Single(patch.Changes).NewContent);
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(ContextOwnershipModes))]
    public async Task ContextOwnership_PatchUsesOriginalWorkItemIdentity(string mode)
    {
        var context = CreateContext();
        var (sut, session) = await OpenContextOwnershipCaseAsync(context, mode, value =>
        {
            value.WorkItem.Id = "forged-work-item";
            value.Plan.Steps[0].RequiredRole = "forged-role";
            value.ProjectIndex.ProjectPath = Path.Combine(_root, "forged-source");
        });
        try
        {
            var patch = await sut.CreatePatchAsync(session, "summary", CancellationToken.None);
            Assert.Equal("step-1", patch.WorkItemId);
            Assert.Equal("Developer", patch.AuthorRole);
            Assert.Equal(_source, session.SourcePath);
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(ContextOwnershipModes))]
    public async Task ContextOwnership_SemanticQueriesUseOriginalNestedMetadata(string mode)
    {
        var context = CreateContext(new ProjectIndex
        {
            Files = [new ProjectFileEntry { RelativePath = "src/A.cs" }],
            Symbols = [new ProjectSymbolEntry { Id = "T:A", Name = "A", QualifiedName = "Demo.A", Kind = "Class", RelativePath = "src/A.cs", Line = 7 }],
            SymbolReferences = [new ProjectSymbolReference { TargetSymbolId = "T:A", TargetQualifiedName = "Demo.A", SourceSymbolId = "T:B", ReferenceKind = "TypeUsage", RelativePath = "src/A.cs", Line = 9 }],
            Projects = [new ProjectDescriptor { RelativePath = "src/A.csproj", TargetFrameworks = ["net10.0"], ProjectReferences = ["../B.csproj"],
                PackageReferences = [new PackageReferenceEntry { Name = "Example", Version = "1.0" }] }]
        });
        var (sut, session) = await OpenContextOwnershipCaseAsync(context, mode, value =>
        {
            value.ProjectIndex.Symbols[0].QualifiedName = "injected-A";
            value.ProjectIndex.Symbols[0].Line = 999;
            value.ProjectIndex.SymbolReferences[0].TargetQualifiedName = "injected-ref";
            value.ProjectIndex.SymbolReferences[0].SourceSymbolId = "injected-source";
            value.ProjectIndex.Projects[0].TargetFrameworks[0] = "injected-tfm";
            value.ProjectIndex.Projects[0].ProjectReferences.Add("injected-project");
            value.ProjectIndex.Projects[0].PackageReferences[0].Name = "injected-package";
            value.ProjectIndex.Projects[0].PackageReferences[0].Version = "9.9";
            value.ProjectIndex.Projects.Add(new ProjectDescriptor { RelativePath = "injected.csproj" });
        });
        try
        {
            Assert.Equal("T:A | Class Demo.A | src/A.cs:7", (await sut.ExecuteAsync(session, new FindSymbolAction { Query = "A" }, CancellationToken.None)).Content);
            Assert.Equal("TypeUsage | src/A.cs:9 | T:B -> Demo.A", (await sut.ExecuteAsync(session, new FindReferencesAction { SymbolId = "T:A" }, CancellationToken.None)).Content);
            Assert.Equal("src/A.csproj\n  TFM: net10.0\n  Project refs: ../B.csproj\n  Packages: Example@1.0",
                (await sut.ExecuteAsync(session, new InspectProjectAction(), CancellationToken.None)).Content);
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(ContextOwnershipModes))]
    public async Task ContextOwnership_IndependentContentAndPathDefensesRemainActive(string mode)
    {
        const string secretPath = "src/Actual.cs";
        File.WriteAllText(Path.Combine(_source, secretPath), "public class Safe {}\nconst string ApiKey = \"sk-test-actual-secret-1234567890\";\n");
        File.WriteAllText(Path.Combine(_source, "src", "Good.cs"), "public class Good {}\n");
        var (sut, session) = await OpenContextOwnershipCaseAsync(CreateContext(), mode, _ => { });
        try
        {
            Assert.Contains("Good", (await sut.ExecuteAsync(session, new ReadFileAction { FilePath = "src/Good.cs" }, CancellationToken.None)).Content);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new ReadFileAction { FilePath = secretPath }, CancellationToken.None));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new ReadFileRangeAction { FilePath = secretPath, StartLine = 1, EndLine = 1 }, CancellationToken.None));
            Assert.Empty((await sut.ExecuteAsync(session, new SearchTextAction { Query = "Safe", PathGlob = secretPath }, CancellationToken.None)).Files);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new ReadFileAction { FilePath = "../escape.cs" }, CancellationToken.None));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new ReadFileAction { FilePath = "src/.env" }, CancellationToken.None));
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Fact]
    public async Task ContextOwnership_CancellationStillPrecedesPatchExport()
    {
        var (sut, session) = await OpenContextOwnershipCaseAsync(CreateContext(), "view", value => value.ProjectIndex.Files = null!);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.CreatePatchAsync(session, "summary", cancellation.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        finally { await sut.CloseAsync(session, CancellationToken.None); }
    }

    [Fact]
    public async Task ContextOwnership_CapturesBeforeBoundedAwaitRendezvous()
    {
        var context = CreateContext();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ContextOwnershipFingerprint(async () =>
        {
            arrived.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        var (sut, _) = CreateSut(workspaceFingerprintProvider: provider);
        var pending = sut.OpenAsync(context, CancellationToken.None);
        DeveloperToolSession? session = null;
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            context.WorkItem.Id = "changed-during-await";
            context.WorkItem.RequiredRole = "changed-role";
            release.TrySetResult();
            session = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            var patch = await sut.CreatePatchAsync(session, "summary", CancellationToken.None);
            Assert.Equal("step-1", patch.WorkItemId);
            Assert.Equal("Developer", patch.AuthorRole);
        }
        finally
        {
            release.TrySetResult();
            session ??= await pending.WaitAsync(TimeSpan.FromSeconds(10));
            await sut.CloseAsync(session, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("existing", false)]
    [InlineData("existing", true)]
    [InlineData("created", false)]
    [InlineData("created", true)]
    public async Task ContextOwnership_RecoveryAuthenticatesAgainstPreCallbackIdentity(string branch, bool forgedArtifact)
    {
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(Guid.NewGuid(), Guid.NewGuid(), "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var lease = CreateLease();
        var definition = CreateCheckpointDefinition(lease, workspace, new string('a', 64), 1);
        var now = DateTimeOffset.UtcNow;
        var snapshot = new DeveloperSessionCheckpointSnapshot
        {
            Definition = definition, State = DeveloperSessionCheckpointState.Completed,
            LastLeaseOwner = "owner", LastFencingToken = 1, CreatedAt = now, UpdatedAt = now,
            CompletionArtifact = DeveloperSessionCompletionArtifactProtocol.Create(new CodePatch
            {
                WorkItemId = forgedArtifact ? "forged-work-item" : "step-1",
                AuthorRole = forgedArtifact ? "forged-role" : "Developer", Summary = "recovered"
            })
        };
        var store = new ContextOwnershipCheckpointStore(branch, snapshot, () =>
        {
            context.WorkItem.Id = "forged-work-item";
            context.WorkItem.RequiredRole = "forged-role";
        });
        var accessor = new AgentExecutionLeaseAccessor();
        var (sut, _) = CreateSut(executionLeaseAccessor: accessor, sessionCheckpointStore: store,
            baselineFingerprintProvider: new SequenceDeveloperBaselineFingerprintProvider(new string('a', 64)));
        using (accessor.Push(lease))
        {
            if (forgedArtifact)
                await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() => sut.OpenAsync(context, CancellationToken.None));
            else
            {
                var session = await sut.OpenAsync(context, CancellationToken.None);
                Assert.Equal("step-1", session.RecoveredPatch!.WorkItemId);
                Assert.Equal("Developer", session.RecoveredPatch.AuthorRole);
                Assert.False(session.OwnsPhysicalWorkspace);
                Assert.Equal(workspace.WorkspaceId, session.DurableSessionId);
                Assert.Equal(workspace.WorkspaceGeneration, session.DurableSessionGeneration);
                Assert.Equal(DeveloperToolSessionContractProtocol.Current, session.ToolSessionContract);
                await sut.CloseAsync(session, CancellationToken.None);
            }
        }
        Assert.Equal(1, store.Mutations);
        Assert.False(Directory.Exists(Path.Combine(_root, "managed-workspaces", "developer-sessions")));
    }

    private async Task<(DeveloperToolExecutor Sut, DeveloperToolSession Session)> OpenContextOwnershipCaseAsync(
        DeveloperContext context, string mode, Action<DeveloperContext> mutate)
    {
        var calls = 0;
        void Apply(DeveloperContext value) { mutate(value); calls++; }
        var provider = mode == "open-callback" ? new ContextOwnershipFingerprint(() =>
        {
            Apply(context);
            return Task.CompletedTask;
        }) : null;
        var (sut, _) = CreateSut(workspaceFingerprintProvider: provider);
        var session = await sut.OpenAsync(context, CancellationToken.None);
        if (mode == "manual")
            session = new DeveloperToolSession { Context = context, SourcePath = session.SourcePath,
                WorkingPath = session.WorkingPath, ExpectedWorkspaceSnapshotSha256 = session.ExpectedWorkspaceSnapshotSha256 };
        if (mode != "open-callback") Apply(mode == "view" ? session.Context : context);
        Assert.Equal(1, calls);
        return (sut, session);
    }

    private static async Task AssertContextOwnershipDeniedAsync(DeveloperToolExecutor sut, DeveloperToolSession session, string path, string query)
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new ReadFileAction { FilePath = path }, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sut.ExecuteAsync(session, new ReadFileRangeAction { FilePath = path, StartLine = 1, EndLine = 1 }, CancellationToken.None));
        Assert.Empty((await sut.ExecuteAsync(session, new ListFilesAction { PathGlob = path }, CancellationToken.None)).Files);
        Assert.Empty((await sut.ExecuteAsync(session, new SearchTextAction { Query = query, PathGlob = path }, CancellationToken.None)).Files);
        Assert.DoesNotContain(path, session.ReadFiles);
    }

    private sealed class ContextOwnershipFingerprint(Func<Task> callback) : IWorkspaceFingerprintProvider
    {
        private readonly WorkspaceFingerprintProvider inner = new();
        private bool invoked;
        public async Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken)
        {
            if (!invoked) { invoked = true; await callback(); }
            return await inner.ComputeAsync(workspaceRoot, cancellationToken);
        }
    }

    private sealed class ContextOwnershipCheckpointStore(string branch, DeveloperSessionCheckpointSnapshot snapshot, Action mutate)
        : IDeveloperSessionCheckpointStore, IDeveloperSessionStepStore
    {
        public bool IsDurabilityEnabled => true;
        public int Mutations { get; private set; }
        public async Task<DeveloperSessionCheckpointSnapshot?> GetExistingAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (branch != "existing") return null;
            mutate(); Mutations++; return snapshot;
        }
        public async Task<DeveloperSessionCheckpointSnapshot> GetOrCreateAsync(AgentJournalExecutionLease lease, DeveloperSessionCheckpointDefinition definition, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            mutate(); Mutations++; return snapshot;
        }
        public Task<DeveloperSessionCheckpointSnapshot> MarkMaterializedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeveloperSessionCheckpointSnapshot> MarkCompletedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, DeveloperSessionCompletionArtifact artifact, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeveloperSessionCheckpointSnapshot> MarkAbortedAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, string reasonCode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeveloperSessionCheckpointSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, string reasonCode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> GetStepsAsync(AgentJournalExecutionLease lease, Guid sessionId, Guid sessionGeneration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(AgentJournalExecutionLease lease, DeveloperSessionStepDefinition definition, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(AgentJournalExecutionLease lease, DeveloperSessionStepCompletion completion, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
