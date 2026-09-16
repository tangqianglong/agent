using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    public static IEnumerable<object[]> RecoveredPatchMutations() =>
        from boundary in new[] { "open", "resume", "close" }
        from mutation in RecoveredPatchOwnershipFixture.Mutations
        select new object[] { boundary, mutation };

    [Theory]
    [MemberData(nameof(RecoveredPatchMutations))]
    public async Task RecoveredPatchOwnership_RejectsEveryFieldAtCallbackBoundary(string boundary, string mutation)
    {
        var view = RecoveredPatchOwnershipFixture.Create("step");
        var tools = new RecoveredOwnershipTools(view, CreateContext());
        var reporter = new RecoveredOwnershipReporter();
        Func<Task> mutate = () => { RecoveredPatchOwnershipFixture.Mutate(view, mutation); return Task.CompletedTask; };
        if (boundary == "open") tools.OnOpen = mutate;
        if (boundary == "resume") reporter.Callback = mutate;
        if (boundary == "close") tools.OnClose = mutate;
        var client = new QueueJsonClient([]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None));

        Assert.DoesNotContain(RecoveredPatchOwnershipFixture.Sentinel, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(boundary == "open" ? 0 : 1, reporter.Calls);
        AssertRecoveredOwnershipNoReplay(client, tools);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveredPatchOwnership_ReturnsExactDetachedPayloadAndAcceptsEquivalentViews(bool replaceEquivalent)
    {
        var view = RecoveredPatchOwnershipFixture.Create("step");
        var expected = DeveloperSessionCompletionArtifactProtocol.Create(view);
        var context = CreateContext();
        var tools = new RecoveredOwnershipTools(view, context);
        var reporter = new RecoveredOwnershipReporter
        {
            Callback = () =>
            {
                // Neither mutable context nor equal-value replacement owns recovery authority.
                context.WorkItem.Id = "changed-public-context";
                context.WorkItem.RequiredRole = "changed-public-role";
                if (replaceEquivalent)
                    RecoveredPatchOwnershipFixture.Restore(view, DeveloperSessionCompletionArtifactProtocol.Deserialize(expected));
                return Task.CompletedTask;
            }
        };
        var client = new QueueJsonClient([]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        var result = await sut.RunSessionAsync(context, Guid.NewGuid(), reporter, CancellationToken.None);
        RecoveredPatchOwnershipFixture.AssertDetached(expected, view, result);
        result.Changes[0].NewContent = "output-only";
        result.SuggestedCommands.Clear();
        var second = await sut.RunSessionAsync(context, Guid.NewGuid(), reporter, CancellationToken.None);
        RecoveredPatchOwnershipFixture.AssertDetached(expected, view, second);
        Assert.NotSame(result, second);
        Assert.Equal(2, tools.CloseCalls);
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, tools.UnexpectedCalls);
    }

    [Fact]
    public async Task RecoveredPatchOwnership_ObservedDriftCannotBeRestoredForAnotherInvocation()
    {
        var view = RecoveredPatchOwnershipFixture.Create("step");
        var expected = DeveloperSessionCompletionArtifactProtocol.Create(view);
        var tools = new RecoveredOwnershipTools(view, CreateContext());
        var reporter = new RecoveredOwnershipReporter
        {
            Callback = () => { view.Summary = RecoveredPatchOwnershipFixture.Sentinel; return Task.CompletedTask; }
        };
        var client = new QueueJsonClient([]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        RecoveredPatchOwnershipFixture.Restore(view, DeveloperSessionCompletionArtifactProtocol.Deserialize(expected));
        reporter.Callback = null;
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        Assert.Equal(1, reporter.Calls);
        Assert.Equal(2, tools.CloseCalls);
        Assert.Equal(0, tools.UnexpectedCalls);
        Assert.Equal(0, client.Calls);
    }

    [Theory]
    [InlineData("work-item")]
    [InlineData("author")]
    [InlineData("null-summary")]
    [InlineData("null-changes")]
    [InlineData("null-file")]
    [InlineData("null-commands")]
    [InlineData("null-command")]
    [InlineData("invalid-path")]
    [InlineData("invalid-hash")]
    [InlineData("invalid-operation")]
    [InlineData("oversized")]
    public async Task RecoveredPatchOwnership_RejectsMalformedInitialManualArtifacts(string mutation)
    {
        var view = RecoveredPatchOwnershipFixture.Create("step");
        if (mutation == "invalid-path") view.Changes[0].FilePath = "../outside.cs";
        else if (mutation == "invalid-hash") view.Changes[0].OriginalContentHash = new string('a', 64);
        else if (mutation == "invalid-operation") view.Changes[0].Operation = (PatchOperation)999;
        else if (mutation == "oversized") view.Summary = new string('x', DeveloperSessionCompletionArtifactProtocol.MaximumPatchPayloadCharacters);
        else RecoveredPatchOwnershipFixture.Mutate(view, mutation);
        var tools = new RecoveredOwnershipTools(view, CreateContext());
        var client = new QueueJsonClient([]);
        var reporter = new RecoveredOwnershipReporter();
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        Assert.Equal(0, reporter.Calls);
        AssertRecoveredOwnershipNoReplay(client, tools);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("resume")]
    [InlineData("close")]
    public async Task RecoveredPatchOwnership_SilentCallbackCancellationWinsOverDrift(string boundary)
    {
        using var cancellation = new CancellationTokenSource();
        var view = RecoveredPatchOwnershipFixture.Create("step");
        var tools = new RecoveredOwnershipTools(view, CreateContext());
        var reporter = new RecoveredOwnershipReporter();
        Func<Task> callback = () => { view.Summary = "changed"; cancellation.Cancel(); return Task.CompletedTask; };
        if (boundary == "open") tools.OnOpen = callback;
        if (boundary == "resume") reporter.Callback = callback;
        if (boundary == "close") tools.OnClose = callback;
        var client = new QueueJsonClient([]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(boundary == "open" ? 0 : 1, reporter.Calls);
        AssertRecoveredOwnershipNoReplay(client, tools);
    }

    [Theory]
    [InlineData("resume", "io")]
    [InlineData("resume", "durable")]
    [InlineData("resume", "cancel")]
    [InlineData("close", "io")]
    [InlineData("close", "durable")]
    [InlineData("close", "cancel")]
    public async Task RecoveredPatchOwnership_ThrowingCallbackPreservesPrimaryIdentity(string boundary, string kind)
    {
        var primary = RecoveredOwnershipFailure(kind);
        var view = RecoveredPatchOwnershipFixture.Create("step");
        var tools = new RecoveredOwnershipTools(view, CreateContext());
        var reporter = new RecoveredOwnershipReporter();
        Func<Task> callback = () => { view.Summary = "changed"; return Task.FromException(primary); };
        if (boundary == "resume") reporter.Callback = callback;
        else tools.OnClose = callback;
        var client = new QueueJsonClient([]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        var error = await Record.ExceptionAsync(() => sut.RunSessionAsync(
            CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        Assert.Same(primary, error);
        AssertRecoveredOwnershipNoReplay(client, tools);
    }

    [Theory]
    [InlineData("io", false)]
    [InlineData("durable", false)]
    [InlineData("cancel", false)]
    [InlineData("io", true)]
    [InlineData("durable", true)]
    [InlineData("cancel", true)]
    public async Task RecoveredPatchOwnership_CleanupDriftDoesNotMaskPrimaryOrCleanupAggregation(string kind, bool cleanupThrows)
    {
        var primary = RecoveredOwnershipFailure(kind);
        var cleanup = new IOException("cleanup failed");
        var view = RecoveredPatchOwnershipFixture.Create("step");
        var tools = new RecoveredOwnershipTools(view, CreateContext())
        {
            OnClose = () =>
            {
                view.Changes.Clear();
                return cleanupThrows ? Task.FromException(cleanup) : Task.CompletedTask;
            }
        };
        var reporter = new RecoveredOwnershipReporter { Callback = () => Task.FromException(primary) };
        var client = new QueueJsonClient([]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        var error = await Record.ExceptionAsync(() => sut.RunSessionAsync(
            CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None));
        if (cleanupThrows)
        {
            var aggregate = Assert.IsType<AggregateException>(error);
            Assert.Collection(aggregate.InnerExceptions, e => Assert.Same(primary, e), e => Assert.Same(cleanup, e));
        }
        else Assert.Same(primary, error);
        AssertRecoveredOwnershipNoReplay(client, tools);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("close")]
    public async Task RecoveredPatchOwnership_AwaitedCallbackCannotChangeReturnedArtifact(string boundary)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = RecoveredPatchOwnershipFixture.Create("step");
        var tools = new RecoveredOwnershipTools(view, CreateContext());
        var reporter = new RecoveredOwnershipReporter();
        async Task Pause() { entered.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        if (boundary == "resume") reporter.Callback = Pause;
        else tools.OnClose = Pause;
        var client = new QueueJsonClient([]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);
        var running = sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            view.Changes[0].NewContent = RecoveredPatchOwnershipFixture.Sentinel;
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<DeveloperSessionCompletionArtifactIntegrityException>(async () =>
            await running.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertRecoveredOwnershipNoReplay(client, tools);
    }

    private static Exception RecoveredOwnershipFailure(string kind) => kind switch
    {
        "io" => new IOException("primary IO"),
        "durable" => new DeveloperSessionCheckpointException("primary durable"),
        "cancel" => new OperationCanceledException("primary canceled"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static void AssertRecoveredOwnershipNoReplay(QueueJsonClient client, RecoveredOwnershipTools tools)
    {
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, tools.UnexpectedCalls);
        Assert.Equal(1, tools.CloseCalls);
    }

    private sealed class RecoveredOwnershipReporter : IAgentRunProgressReporter
    {
        public int Calls { get; private set; }
        public Func<Task>? Callback { get; set; }
        public async ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken)
        {
            Assert.Equal("developer.patch.resume", progress.EventType);
            Calls++;
            if (Callback is not null) await Callback();
        }
    }

    private sealed class RecoveredOwnershipTools : IDeveloperToolExecutor
    {
        private readonly DeveloperToolSession session;
        public RecoveredOwnershipTools(CodePatch patch, DeveloperContext context) => session = new()
        {
            // Deliberately initialize the patch before Context: init order must not define authority.
            RecoveredPatch = patch,
            Context = context,
            OwnsPhysicalWorkspace = false,
            DurableCheckpointManaged = true,
            DurableStepJournalManaged = true
        };
        public Func<Task>? OnOpen { get; set; }
        public Func<Task>? OnClose { get; set; }
        public int UnexpectedCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public async Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            if (OnOpen is not null) await OnOpen();
            return session;
        }
        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession s, DeveloperAction a, CancellationToken c) => throw Unexpected();
        public Task<CodePatch> CreatePatchAsync(DeveloperToolSession s, string summary, CancellationToken c) => throw Unexpected();
        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(DeveloperToolSession s, CancellationToken c) => throw Unexpected();
        public Task MarkAbortedAsync(DeveloperToolSession s, string reason, CancellationToken c) => throw Unexpected();
        private Exception Unexpected() { UnexpectedCalls++; return new InvalidOperationException("Completed recovery must not replay or recommit."); }
        public async Task CloseAsync(DeveloperToolSession s, CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.CanBeCanceled);
            Assert.Same(session, s);
            CloseCalls++;
            if (OnClose is not null) await OnClose();
        }
    }
}

internal static class RecoveredPatchOwnershipFixture
{
    internal const string Sentinel = "untrusted-recovery-secret-711";
    internal static readonly string[] Mutations =
    [
        "work-item", "author", "summary", "null-summary", "base", "command", "command-order",
        "null-command", "clear-commands", "null-commands", "path", "operation", "hash", "original",
        "new", "diff", "reason", "change-order", "clear-changes", "null-file", "null-changes", "replace-file"
    ];

    internal static CodePatch Create(string workItemId) => new()
    {
        WorkItemId = workItemId,
        AuthorRole = "Developer",
        Summary = "recovered\r\n完成 e\u0301",
        BaseCommitSha = new string('c', 40),
        SuggestedCommands = ["dotnet build", "dotnet test"],
        Changes =
        [
            new FilePatch
            {
                FilePath = "src/Update.cs", Operation = PatchOperation.Update,
                OriginalContent = "old\r\n",
                OriginalContentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("old\r\n"))),
                NewContent = "new\r\n新 e\u0301", UnifiedDiff = "exact\r\n-diff\n+diff", Reason = "理由\r\n"
            },
            new FilePatch { FilePath = "src/New.cs", Operation = PatchOperation.Create, NewContent = "created\n", UnifiedDiff = "+created", Reason = "add" }
        ]
    };

    internal static void Mutate(CodePatch patch, string mutation)
    {
        switch (mutation)
        {
            case "work-item": patch.WorkItemId = Sentinel; break;
            case "author": patch.AuthorRole = Sentinel; break;
            case "summary": patch.Summary = Sentinel; break;
            case "null-summary": patch.Summary = null!; break;
            case "base": patch.BaseCommitSha = Sentinel; break;
            case "command": patch.SuggestedCommands[0] = Sentinel; break;
            case "command-order": patch.SuggestedCommands.Reverse(); break;
            case "null-command": patch.SuggestedCommands[0] = null!; break;
            case "clear-commands": patch.SuggestedCommands.Clear(); break;
            case "null-commands": patch.SuggestedCommands = null!; break;
            case "path": patch.Changes[0].FilePath = "src/Other.cs"; break;
            case "operation": patch.Changes[0].Operation = PatchOperation.Delete; break;
            case "hash": patch.Changes[0].OriginalContentHash = Sentinel; break;
            case "original": patch.Changes[0].OriginalContent = Sentinel; break;
            case "new": patch.Changes[0].NewContent = Sentinel; break;
            case "diff": patch.Changes[0].UnifiedDiff = Sentinel; break;
            case "reason": patch.Changes[0].Reason = Sentinel; break;
            case "change-order": patch.Changes.Reverse(); break;
            case "clear-changes": patch.Changes.Clear(); break;
            case "null-file": patch.Changes[0] = null!; break;
            case "null-changes": patch.Changes = null!; break;
            case "replace-file": patch.Changes[0] = new FilePatch { FilePath = "src/Other.cs", Operation = PatchOperation.Create, NewContent = Sentinel }; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }

    internal static void Restore(CodePatch target, CodePatch source)
    {
        target.WorkItemId = source.WorkItemId;
        target.AuthorRole = source.AuthorRole;
        target.Summary = source.Summary;
        target.BaseCommitSha = source.BaseCommitSha;
        target.Changes = source.Changes;
        target.SuggestedCommands = source.SuggestedCommands;
    }

    internal static void AssertDetached(DeveloperSessionCompletionArtifact expected, CodePatch view, CodePatch actual)
    {
        Assert.Equal(expected, DeveloperSessionCompletionArtifactProtocol.Create(actual));
        Assert.NotSame(view, actual);
        Assert.NotSame(view.Changes, actual.Changes);
        Assert.NotSame(view.Changes[0], actual.Changes[0]);
        Assert.NotSame(view.SuggestedCommands, actual.SuggestedCommands);
    }
}
