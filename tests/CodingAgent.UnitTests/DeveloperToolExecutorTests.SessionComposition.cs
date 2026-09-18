using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperToolExecutorTests
{
    [Theory]
    [InlineData("build")]
    [InlineData("test")]
    public async Task RunSession_RealFilesRepairAndTakeoverPreserveAuthenticatedPatch(string failedAction)
    {
        // Real filesystem edits, hashes, checkpoint journal and ECDSA receipts; scripted model
        // and dotnet outcomes. The local stores are NOT SQL or isolated command acceptance.
        const string baseline = "public static class Calculator { public static int Add(int a, int b) { return 0; } }\n";
        var broken = baseline.Replace("return 0;", "return a - b;", StringComparison.Ordinal);
        var repaired = baseline.Replace("return 0;", "return a + b;", StringComparison.Ordinal);
        var sourceFile = Path.Combine(_source, "src", "Update.cs");
        await File.WriteAllTextAsync(sourceFile, baseline);
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("real-tools-composition");
        using var authenticator = fixture.CreateAuthenticator(
            key, 1, new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var options = new AgentOptions
        {
            WorkspaceRoot = Path.Combine(_root, "managed-workspaces"),
            RequireAuthenticatedDeveloperVerificationBeforeFinish = true
        };
        var store = new LocalDeveloperSessionCheckpointStore();
        var accessor = new AgentExecutionLeaseAccessor();
        var workspace = DeveloperDurableOperationContextFactory.CreateWorkspace(
            Guid.NewGuid(), Guid.NewGuid(), "developer/step-1/candidate-1");
        var context = CreateContext() with { CommandWorkspace = workspace };
        var dotnet = new RecordingDotnetTool();
        var failed = new CommandResult
        {
            Status = CommandExecutionStatus.Failed,
            FileName = "dotnet",
            Arguments = failedAction,
            ExitCode = 1,
            StandardError = "scripted command failure, not an SDK invocation"
        };
        if (failedAction == "build") dotnet.BuildResult = failed;
        else dotnet.TestResult = failed;
        var commandPaths = new List<string>();
        dotnet.OnCommand = (command, projectPath) =>
        {
            commandPaths.Add(projectPath);
            Assert.StartsWith(
                Path.GetFullPath(Path.Combine(options.WorkspaceRoot, "developer-sessions")) + Path.DirectorySeparatorChar,
                Path.GetFullPath(projectPath), StringComparison.Ordinal);
            Assert.Equal(dotnet.Calls.Count <= 3 ? broken : repaired,
                File.ReadAllText(Path.Combine(projectPath, "src", "Update.cs")));
            Assert.Equal(baseline, File.ReadAllText(sourceFile));
            // Record receives this call's result before invoking the callback; only the next
            // invocation is made successful. No tool process is dispatched by this test double.
            var succeeded = new CommandResult
            {
                Status = CommandExecutionStatus.Succeeded,
                FileName = "dotnet",
                Arguments = command,
                ExitCode = 0
            };
            if (command == "build") dotnet.BuildResult = succeeded;
            if (command == "test") dotnet.TestResult = succeeded;
        };
        var (tools, _) = CreateSut(dotnet, options,
            executionLeaseAccessor: accessor, sessionCheckpointStore: store,
            receiptAuthenticator: authenticator);
        var firstClient = new CompositionJsonClient([
            new SearchTextAction { Query = "Calculator" },
            new ReadFileAction { FilePath = "src/Update.cs" },
            Edit(baseline, "return 0;", "return a - b;"),
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "must reject failed command" },
            Edit(baseline, "return a - b;", "return a + b;"), // stale real file hash
            new ReadFileAction { FilePath = "src/Update.cs" },
            Edit(broken, "return a - b;", "return a + b;"),
            new FinishAction { Summary = "must reject pre-repair receipts" },
            new BuildAction(),
            new IOException("scripted provider interruption")
        ]);
        var runId = Guid.NewGuid();
        var first = new DeveloperAgent(firstClient, options, tools,
            conversationMemory: null, promptMemoryGate: null, receiptAuthenticator: authenticator);
        IReadOnlyList<DeveloperSessionStepSnapshot> initialSteps;
        using (accessor.Push(CreateLease("worker-a", 1)))
        {
            var error = await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
                context, runId, NullAgentRunProgressReporter.Instance, CancellationToken.None));
            Assert.Equal("scripted provider interruption", error.Message);
            initialSteps = await store.GetStepsAsync(CreateLease("worker-a", 1),
                workspace.WorkspaceId, workspace.WorkspaceGeneration);
        }
        Assert.Equal(13, firstClient.Calls);
        Assert.Equal(13, initialSteps.Count);
        Assert.Equal(DeveloperSessionStepState.Prepared, initialSteps[^1].State);
        Assert.Contains("Calculator", Observation(initialSteps, 1).Content);
        Assert.Equal(baseline, Observation(initialSteps, 2).Content);
        Assert.Equal(Hash(broken), Assert.Single(Observation(initialSteps, 3).Edits).NewHash);
        var failure = Observation(initialSteps, failedAction == "build" ? 4 : 5);
        Assert.False(failure.Success);
        Assert.Equal(CommandExecutionStatus.Failed, failure.Command?.Status);
        Assert.Null(failure.CommandVerification);
        Assert.False(Observation(initialSteps, 7).Success);
        Assert.False(Observation(initialSteps, 8).Success);
        Assert.Empty(Observation(initialSteps, 8).Edits);
        Assert.Equal(broken, Observation(initialSteps, 9).Content);
        Assert.Equal(Hash(repaired), Assert.Single(Observation(initialSteps, 10).Edits).NewHash);
        Assert.False(Observation(initialSteps, 11).Success);
        var buildReceipt = Assert.IsType<DeveloperCommandVerificationReceipt>(
            Observation(initialSteps, 12).CommandVerification);
        Assert.Equal(key.KeyId, buildReceipt.AuthenticationKeyId);
        var firstPath = Assert.Single(commandPaths.Distinct());
        Assert.False(Directory.Exists(firstPath));
        Assert.Equal(["restore", "build", "test", "restore", "build"], dotnet.Calls);

        IReadOnlyList<DeveloperSessionStepSnapshot>? recoveredSteps = null;
        var secondClient = new CompositionJsonClient([
            new FinishAction { Summary = "must reject missing repaired test and diff" },
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "authenticated repaired patch" }
        ], async call =>
        {
            if (call == 4)
                recoveredSteps = await store.GetStepsAsync(CreateLease("worker-b", 2),
                    workspace.WorkspaceId, workspace.WorkspaceGeneration);
        });
        var second = new DeveloperAgent(secondClient, options, tools,
            conversationMemory: null, promptMemoryGate: null, receiptAuthenticator: authenticator);
        CodePatch patch;
        using (accessor.Push(CreateLease("worker-b", 2)))
            patch = await second.RunSessionAsync(context, runId,
                NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal(4, secondClient.Calls);
        Assert.NotNull(recoveredSteps);
        Assert.Equal(16, recoveredSteps.Count);
        Assert.Equal(DeveloperSessionStepState.Prepared, recoveredSteps[^1].State);
        Assert.False(Observation(recoveredSteps, 13).Success);
        var testReceipt = Assert.IsType<DeveloperCommandVerificationReceipt>(
            Observation(recoveredSteps, 14).CommandVerification);
        var patchReceipt = Assert.IsType<DeveloperPatchVerificationReceipt>(
            Observation(recoveredSteps, 15).PatchVerification);
        Assert.Equal(key.KeyId, testReceipt.AuthenticationKeyId);
        Assert.Equal(key.KeyId, patchReceipt.AuthenticationKeyId);
        Assert.Equal(buildReceipt.WorkspaceSnapshotSha256, testReceipt.WorkspaceSnapshotSha256);
        Assert.Equal(buildReceipt.WorkspaceSnapshotSha256, patchReceipt.WorkspaceSnapshotSha256);
        Assert.NotEqual(Observation(initialSteps, 6).PatchVerification!.WorkspaceSnapshotSha256,
            patchReceipt.WorkspaceSnapshotSha256);
        Assert.Equal(["restore", "build", "test", "restore", "build", "test"], dotnet.Calls);
        Assert.All(dotnet.Operations, call => Assert.NotNull(call.Operation));
        var secondPath = commandPaths[^1];
        Assert.NotEqual(firstPath, secondPath);
        Assert.False(Directory.Exists(secondPath));
        Assert.Equal(baseline, await File.ReadAllTextAsync(sourceFile));
        var change = Assert.Single(patch.Changes);
        Assert.Equal("src/Update.cs", change.FilePath);
        Assert.Equal(PatchOperation.Update, change.Operation);
        Assert.Equal(baseline, change.OriginalContent);
        Assert.Equal(Hash(baseline), change.OriginalContentHash);
        Assert.Equal(repaired, change.NewContent);
        Assert.Equal("step-1", patch.WorkItemId);
        Assert.Equal("authenticated repaired patch", patch.Summary);
        var completed = await store.GetExistingAsync(CreateLease("worker-b", 2),
            workspace.WorkspaceId, workspace.WorkspaceGeneration);
        Assert.NotNull(completed);
        Assert.Equal(DeveloperSessionCheckpointState.Completed, completed.State);
        Assert.Equal(DeveloperSessionCompletionArtifactProtocol.Create(patch), completed.CompletionArtifact);

        // Completed redelivery returns the immutable artifact without files, model or commands.
        var completedClient = new CompositionJsonClient([]);
        var completedAgent = new DeveloperAgent(completedClient, options, tools,
            conversationMemory: null, promptMemoryGate: null, receiptAuthenticator: authenticator);
        using (accessor.Push(CreateLease("worker-c", 3)))
        {
            var redelivered = await completedAgent.RunSessionAsync(context, runId,
                NullAgentRunProgressReporter.Instance, CancellationToken.None);
            Assert.NotSame(patch, redelivered);
            Assert.Equal(completed.CompletionArtifact, DeveloperSessionCompletionArtifactProtocol.Create(redelivered));
        }
        Assert.Equal(0, completedClient.Calls);
        Assert.Equal(6, dotnet.Calls.Count);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(options.WorkspaceRoot, "developer-sessions")));
        Assert.Equal(baseline, await File.ReadAllTextAsync(sourceFile));

        static ApplyTextEditsAction Edit(string content, string oldText, string replacement) => new()
        {
            Edits = [new TextEdit
            {
                FilePath = "src/Update.cs", Operation = PatchOperation.Update,
                ExpectedFileHash = Hash(content), OldText = oldText, Replacement = replacement
            }]
        };

        static DeveloperObservation Observation(IReadOnlyList<DeveloperSessionStepSnapshot> steps, int round) =>
            JsonSerializer.Deserialize<DeveloperObservation>(Assert.IsType<DeveloperSessionStepCompletion>(
                steps[round - 1].Completion).ObservationPayload,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private sealed class CompositionJsonClient(IEnumerable<object> replies, Func<int, Task>? beforeReply = null)
        : IAgentJsonClient
    {
        private readonly Queue<object> replies = new(replies);
        public int Calls { get; private set; }

        public async Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(typeof(DeveloperAction), typeof(T));
            Calls++;
            if (beforeReply is not null) await beforeReply(Calls);
            var reply = replies.Dequeue();
            if (reply is Exception error) throw error;
            return (T)reply;
        }
    }
}
