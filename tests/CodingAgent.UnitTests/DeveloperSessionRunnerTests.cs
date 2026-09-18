using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Memory;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    [Fact]
    public async Task RunSession_CompletedPatchReturnsWithoutLlmOrStepJournalReplay()
    {
        var expected = new CodePatch
        {
            WorkItemId = "step",
            AuthorRole = "Developer",
            Summary = "persisted completion"
        };
        var client = new QueueJsonClient([]);
        var tools = new RecordingTools
        {
            DurableStepsEnabled = true,
            RecoveredPatch = expected
        };
        var reporter = new RecordingProgressReporter();
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateContext(),
            Guid.NewGuid(),
            reporter,
            CancellationToken.None);

        Assert.NotSame(expected, patch);
        Assert.Equal(
            DeveloperSessionCompletionArtifactProtocol.Create(expected),
            DeveloperSessionCompletionArtifactProtocol.Create(patch));
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, tools.LoadStepsCalls);
        Assert.Empty(tools.Actions);
        Assert.True(tools.Closed);
        Assert.Contains(reporter.Events, item => item.EventType == "developer.patch.resume");
    }

    [Fact]
    public async Task RunSession_SearchesReadsEditsBuildsFixesInspectsDiffAndFinishes()
    {
        var actions = new DeveloperAction[]
        {
            new SearchTextAction { Query = "Calculator" },
            new ReadFileAction { FilePath = "src/Calculator.cs" },
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", Operation = PatchOperation.Update, ExpectedFileHash = "HASH", OldText = "return 0;", Replacement = "return 1;" }] },
            new BuildAction(),
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", Operation = PatchOperation.Update, ExpectedFileHash = "HASH2", OldText = "return 1;", Replacement = "return 2;" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "Implemented and verified" }
        };
        var client = new QueueJsonClient(actions);
        var tools = new RecordingTools { BuildFailuresRemaining = 1 };
        var reporter = new RecordingProgressReporter();
        var sut = new DeveloperAgent(client, new AgentOptions { MaxDeveloperToolRounds = 12, MaxDeveloperLlmCalls = 12 }, tools);

        var patch = await sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None);

        Assert.Equal("Implemented and verified", patch.Summary);
        Assert.Equal(actions.Length - 1, tools.Actions.Count);
        Assert.Equal(2, tools.Actions.OfType<ApplyTextEditsAction>().Count());
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());
        Assert.Single(tools.Actions.OfType<TestAction>());
        Assert.True(tools.Closed);
        Assert.Equal(actions.Length, client.Calls);
        Assert.Contains(reporter.Events, x => x.EventType == "developer.tool.searchtext");
        Assert.Contains(reporter.Events, x => x.EventType == "developer.tool.applytextedits");
        Assert.Contains(reporter.Events, x => x.EventType == "developer.finish");
    }

    [Fact]
    public async Task RunSession_TerminatesAtRoundAndLlmHardLimits()
    {
        var roundClient = new QueueJsonClient(Enumerable.Range(0, 10).Select(i => (DeveloperAction)new SearchTextAction { Query = "q" + i }));
        var roundTools = new RecordingTools();
        var roundSut = new DeveloperAgent(roundClient, new AgentOptions
        {
            MaxDeveloperToolRounds = 3,
            MaxDeveloperLlmCalls = 10,
            MaxRepeatedDeveloperActions = 5
        }, roundTools);

        var roundError = await Assert.ThrowsAsync<InvalidOperationException>(() => roundSut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Contains("3 轮", roundError.Message, StringComparison.Ordinal);
        Assert.Equal(3, roundClient.Calls);
        Assert.Equal(["round-limit"], roundTools.AbortReasons);
        Assert.True(roundTools.Closed);

        var llmClient = new QueueJsonClient(Enumerable.Range(0, 10).Select(i => (DeveloperAction)new SearchTextAction { Query = "q" + i }));
        var llmTools = new RecordingTools();
        var llmSut = new DeveloperAgent(llmClient, new AgentOptions
        {
            MaxDeveloperToolRounds = 10,
            MaxDeveloperLlmCalls = 2,
            MaxRepeatedDeveloperActions = 5
        }, llmTools);

        var llmError = await Assert.ThrowsAsync<InvalidOperationException>(() => llmSut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Contains("LLM 调用", llmError.Message, StringComparison.Ordinal);
        Assert.Equal(2, llmClient.Calls);
        Assert.Equal(["llm-call-limit"], llmTools.AbortReasons);
    }

    [Fact]
    public async Task RunSession_TerminatesOnRepeatedAction()
    {
        var repeated = new SearchTextAction { Query = "same" };
        var client = new QueueJsonClient([repeated, new SearchTextAction { Query = "same" }, new SearchTextAction { Query = "same" }]);
        var tools = new RecordingTools();
        var sut = new DeveloperAgent(client, new AgentOptions
        {
            MaxDeveloperToolRounds = 10,
            MaxDeveloperLlmCalls = 10,
            MaxRepeatedDeveloperActions = 2
        }, tools);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.Contains("重复", error.Message, StringComparison.Ordinal);
        Assert.Equal(3, client.Calls);
        Assert.Equal(2, tools.Actions.Count);
        Assert.Equal(["repeated-action-limit"], tools.AbortReasons);
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RunSession_ChangingOnlyTopLevelReasonStillHitsRepeatedActionLimit()
    {
        var client = new QueueJsonClient([
            new SearchTextAction { Query = "same", Reason = "reason-one" },
            new SearchTextAction { Query = "same", Reason = "reason-two" },
            new SearchTextAction { Query = "same", Reason = "reason-three" }
        ]);
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var sut = new DeveloperAgent(client, new AgentOptions
        {
            MaxDeveloperToolRounds = 10,
            MaxDeveloperLlmCalls = 10,
            MaxRepeatedDeveloperActions = 2
        }, tools);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("重复", error.Message, StringComparison.Ordinal);
        Assert.Equal(3, client.Calls);
        Assert.Equal(2, tools.Actions.Count);
        Assert.Equal(["repeated-action-limit"], tools.AbortReasons);
        var first = tools.GetCompletionForTest(1);
        var second = tools.GetCompletionForTest(2);
        Assert.NotEqual(first.ActionHash, second.ActionHash);
        Assert.Equal(0, first.RepeatedActionCount);
        Assert.Equal(0, second.RepeatedActionCount);
    }

    [Fact]
    public async Task RunSession_TerminatesOnExecutionEquivalentAlternatingActionObservationCycle()
    {
        var actions = Enumerable.Range(0, 4)
            .SelectMany(iteration => new DeveloperAction[]
            {
                new SearchTextAction { Query = "cycle-a-secret", Reason = $"a-{iteration}" },
                new SearchTextAction { Query = "cycle-b-secret", Reason = $"b-{iteration}" }
            })
            .ToArray();
        var client = new QueueJsonClient(actions);
        var tools = new RecordingTools();
        var reporter = new RecordingProgressReporter();
        var sut = new DeveloperAgent(client, new AgentOptions
        {
            MaxDeveloperToolRounds = 12,
            MaxDeveloperLlmCalls = 12,
            MaxRepeatedDeveloperActions = 10,
            MaxDeveloperActionCyclePeriod = 2,
            DeveloperActionCycleRequiredRepeats = 4
        }, tools);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), reporter, CancellationToken.None));

        Assert.Contains("action-observation", error.Message, StringComparison.Ordinal);
        Assert.Equal(8, client.Calls);
        Assert.Equal(8, tools.Actions.Count);
        Assert.Equal(["repeated-action-observation-cycle"], tools.AbortReasons);
        var cycleEvent = Assert.Single(reporter.Events, item => item.EventType == "developer.action-cycle-detected");
        Assert.DoesNotContain("secret", cycleEvent.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RunSession_TakeoverRebuildsReasonInsensitiveCycleBeforeAnotherLlmCall()
    {
        var actions = Enumerable.Range(0, 4)
            .SelectMany(iteration => new DeveloperAction[]
            {
                new SearchTextAction { Query = "cycle-a", Reason = $"a-{iteration}" },
                new SearchTextAction { Query = "cycle-b", Reason = $"b-{iteration}" }
            })
            .ToArray();
        var options = new AgentOptions
        {
            MaxDeveloperToolRounds = 12,
            MaxDeveloperLlmCalls = 12,
            MaxRepeatedDeveloperActions = 10,
            MaxDeveloperActionCyclePeriod = 2,
            DeveloperActionCycleRequiredRepeats = 4
        };
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(new QueueJsonClient(actions), options, tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            Guid.NewGuid(),
            new ThrowOnCycleProgressReporter(),
            CancellationToken.None));
        Assert.Empty(tools.AbortReasons);
        Assert.Equal(8, tools.Actions.Count);

        var replayClient = new QueueJsonClient([]);
        var reporter = new RecordingProgressReporter();
        var replay = new DeveloperAgent(replayClient, options, tools);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => replay.RunSessionAsync(
            context,
            Guid.NewGuid(),
            reporter,
            CancellationToken.None));

        Assert.Contains("durable journal", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, replayClient.Calls);
        Assert.Equal(8, tools.Actions.Count);
        Assert.Equal(["repeated-action-observation-cycle"], tools.AbortReasons);
        Assert.Contains(reporter.Events, item => item.EventType == "developer.action-cycle-detected");
    }

    [Fact]
    public async Task RunSession_TakeoverRejectsReasonDriftBeyondRepeatedLimitBeforeMutationReplay()
    {
        var actions = new DeveloperAction[]
        {
            new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/Calculator.cs",
                        Operation = PatchOperation.Update,
                        ExpectedFileHash = "H",
                        OldText = "old",
                        Replacement = "new",
                        Reason = "change"
                    }
                ]
            },
            new SearchTextAction { Query = "same", Reason = "reason-one" },
            new SearchTextAction { Query = "same", Reason = "reason-two" },
            new SearchTextAction { Query = "same", Reason = "reason-three" }
        };
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(new QueueJsonClient(actions), new AgentOptions
        {
            MaxDeveloperToolRounds = 4,
            MaxDeveloperLlmCalls = 5,
            MaxRepeatedDeveloperActions = 10
        }, tools);

        await Assert.ThrowsAsync<InvalidOperationException>(() => first.RunSessionAsync(
            context,
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));
        Assert.Equal(4, tools.Actions.Count);

        var replayClient = new QueueJsonClient([]);
        var replay = new DeveloperAgent(replayClient, new AgentOptions
        {
            MaxDeveloperToolRounds = 8,
            MaxDeveloperLlmCalls = 8,
            MaxRepeatedDeveloperActions = 2
        }, tools);
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            replay.RunSessionAsync(
                context,
                Guid.NewGuid(),
                NullAgentRunProgressReporter.Instance,
                CancellationToken.None));

        Assert.Contains("execution-equivalent", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, replayClient.Calls);
        Assert.Equal(4, tools.Actions.Count);
    }

    [Fact]
    public async Task RunSession_AllowsBoundedDistinctNoInformationExplorationBeforeProgress()
    {
        var client = new QueueJsonClient([
            new SearchTextAction { Query = "missing-one" },
            new FindSymbolAction { Query = "MissingTwo" },
            new ListFilesAction { PathGlob = "src/empty/**" },
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H", OldText = "a", Replacement = "b" }] },
            new GetDiffAction(),
            new FinishAction { Summary = "done" }
        ]);
        var tools = new RecordingTools { NoInformationActionsRemaining = 3 };
        var sut = new DeveloperAgent(client, new AgentOptions
        {
            RequireFreshDeveloperVerificationBeforeFinish = false,
            MaxDeveloperToolRounds = 8,
            MaxDeveloperLlmCalls = 8,
            MaxRepeatedDeveloperActions = 2,
            MaxDeveloperConsecutiveNoProgressActions = 4
        }, tools);

        var patch = await sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("done", patch.Summary);
        Assert.Equal(5, tools.Actions.Count);
    }

    [Fact]
    public async Task RunSession_RejectsPrematureFinishAndRecoversAfterInspectingLatestDiff()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H", OldText = "a", Replacement = "b" }] },
            new GetDiffAction(),
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H2", OldText = "b", Replacement = "c" }] },
            new FinishAction { Summary = "too early" },
            new GetDiffAction(),
            new FinishAction { Summary = "done" }
        ]);
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), new RecordingTools());

        var patch = await sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("done", patch.Summary);
        Assert.Contains("getDiff", client.Prompts[4], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunSession_ReturnsAbsolutePathRejectionAndAcceptsCorrectedRelativePath()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = @"F:\agent-workspaces\run\src\New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new GetDiffAction(),
            new FinishAction { Summary = "created" }
        ]);
        var tools = new RecordingTools();
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), tools);

        var patch = await sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("created", patch.Summary);
        Assert.Equal(2, tools.Actions.Count);
        Assert.Equal("src/New.cs", Assert.Single(tools.Actions.OfType<ApplyTextEditsAction>()).Edits.Single().FilePath);
        Assert.Contains("RELATIVE_PATH_REQUIRED", client.Prompts[1], StringComparison.Ordinal);
    }

    public static IEnumerable<object[]> PortableRootRejectionSessions()
    {
        string[] paths = [@"C:\outside.cs", @"C:outside.cs", @"\outside.cs", @"\\server\share\outside.cs", @"\\?\C:\outside.cs", "/outside.cs"];
        foreach (var durable in new[] { false, true })
            for (var kind = 0; kind < 5; kind++)
                foreach (var path in paths) yield return [durable, kind, path];
    }

    [Theory, MemberData(nameof(PortableRootRejectionSessions))]
    public async Task RunSession_PortableRootRejectedBeforeDispatchAndRelativeCorrectionRecovers(bool durable, int kind, string path)
    {
        var rejected = DeveloperActionPathAdmissionTests.CreateAction(kind, path);
        var corrected = DeveloperActionPathAdmissionTests.CreateAction(kind, "src/Owned476.cs");
        List<DeveloperAction> actions = [rejected, corrected];
        // Finish requires an actual change even for a corrected read/inspect/test action.
        if (kind != 4) actions.Add(DeveloperActionPathAdmissionTests.CreateAction(4, "src/Finish476.cs"));
        actions.Add(new GetDiffAction());
        actions.Add(new FinishAction { Summary = "corrected" });
        var client = new QueueJsonClient(actions);
        var tools = new RecordingTools { DurableStepsEnabled = durable };
        var context = durable ? CreateDurableContext() : CreateContext();
        // A broad glob must not disguise root rejection as an AllowedPaths mismatch.
        context.WorkItem.AllowedPaths = ["**"];
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), tools);

        var patch = await sut.RunSessionAsync(context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("corrected", patch.Summary);
        Assert.Equal(kind == 4 ? 4 : 5, client.Calls);
        Assert.Equal(kind == 4 ? 2 : 3, tools.Actions.Count);
        Assert.NotSame(corrected, tools.Actions[0]);
        Assert.Equal(
            DeveloperActionPayloadSerializer.Serialize(corrected),
            DeveloperActionPayloadSerializer.Serialize(tools.Actions[0]));
        if (kind != 4) Assert.Equal("src/Finish476.cs", Assert.IsType<ApplyTextEditsAction>(tools.Actions[1]).Edits.Single().FilePath);
        Assert.IsType<GetDiffAction>(tools.Actions[^1]);
        Assert.DoesNotContain(rejected, tools.Actions);
        var rejectedPayload = DeveloperActionPayloadSerializer.Serialize(rejected);
        Assert.DoesNotContain(tools.Actions, dispatched =>
            DeveloperActionPayloadSerializer.Serialize(dispatched) == rejectedPayload);
        Assert.Contains("RELATIVE_PATH_REQUIRED", client.Prompts[1], StringComparison.Ordinal);
        Assert.DoesNotContain("PATH_OUTSIDE_ALLOWED_PATHS", client.Prompts[1], StringComparison.Ordinal);
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RunSession_ReturnsMissingFileObservationAndRecoversWithCreate()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Update, ExpectedFileHash = "missing", OldText = "old", Replacement = "new" }] },
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new GetDiffAction(),
            new FinishAction { Summary = "created" }
        ]);
        var tools = new RecordingTools { MissingUpdateFailuresRemaining = 1 };
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), tools);

        var patch = await sut.RunSessionAsync(CreateContext(), Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("created", patch.Summary);
        Assert.Equal(3, tools.Actions.Count);
        Assert.Contains("CREATE_REQUIRED_FOR_MISSING_FILE", client.Prompts[1], StringComparison.Ordinal);
        Assert.Equal(PatchOperation.Create, tools.Actions.OfType<ApplyTextEditsAction>().Last().Edits.Single().Operation);
    }

    [Fact]
    public async Task RunSession_SendsMessageAndReceivesItInFollowingRound()
    {
        var conversationId = Guid.NewGuid();
        var memory = new InMemoryConversationMemory();
        var client = new QueueJsonClient([
            new SendTeamMessageAction { Content = "Public interface will remain backward compatible.", RecipientRole = "TestEngineer" },
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new GetDiffAction(),
            new FinishAction { Summary = "coordinated" }
        ]);
        var tools = new RecordingTools();
        var context = CreateContext() with { ConversationId = conversationId };
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), tools, memory);

        var patch = await sut.RunSessionAsync(context, Guid.NewGuid(), NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("coordinated", patch.Summary);
        var messages = await memory.GetAsync(conversationId, CancellationToken.None);
        var message = Assert.Single(messages);
        Assert.Equal(ConversationEntryType.AgentMessage, message.Type);
        Assert.Equal("TestEngineer", message.RecipientRole);
        Assert.Contains("backward compatible", client.Prompts[1], StringComparison.Ordinal);
        Assert.DoesNotContain(tools.Actions, action => action is SendTeamMessageAction);
    }

    [Fact]
    public async Task RunSession_AssignsStableRoundScopedSideEffectOperationsAcrossReplay()
    {
        var workspace = new DeveloperCommandWorkspaceContext(
            "developer-session/fixed",
            Guid.Parse("93aeb8c8-6d70-43c4-93fd-a73f67ed4d34"),
            Guid.Parse("dd54b231-c994-4eef-ad2b-338be9285236"));
        var context = CreateContext() with
        {
            CandidateId = "candidate-1",
            CommandWorkspace = workspace
        };
        DeveloperAction[] CreateActions() =>
        [
            new BuildAction(),
            new TestAction(),
            new BuildAction(),
            new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/Calculator.cs",
                        Operation = PatchOperation.Update,
                        ExpectedFileHash = "H",
                        OldText = "a",
                        Replacement = "b"
                    }
                ]
            },
            new GetDiffAction(),
            new FinishAction { Summary = "done" }
        ];

        var firstTools = new RecordingTools();
        var first = new DeveloperAgent(
            new QueueJsonClient(CreateActions()),
            LegacyFinishOptions(),
            firstTools);
        await first.RunSessionAsync(
            context,
            Guid.Parse("b89b3323-6c12-4408-99af-71ea23b940ba"),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        var replayTools = new RecordingTools();
        var replay = new DeveloperAgent(
            new QueueJsonClient(CreateActions()),
            LegacyFinishOptions(),
            replayTools);
        await replay.RunSessionAsync(
            context,
            Guid.Parse("05f14b4f-e888-46ac-b6c8-bfbe7e22ba5f"),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        var firstCommands = firstTools.CommandOperations
            .Where(entry => entry.Action is BuildAction or TestAction)
            .Select(entry => Assert.IsType<DurableOperationContext>(entry.Operation))
            .ToArray();
        var replayCommands = replayTools.CommandOperations
            .Where(entry => entry.Action is BuildAction or TestAction)
            .Select(entry => Assert.IsType<DurableOperationContext>(entry.Operation))
            .ToArray();

        Assert.Equal(3, firstCommands.Length);
        Assert.Equal(firstCommands, replayCommands);
        Assert.Equal(
            Enumerable.Range(1, 3).Select(round =>
                LlmOperationContextFactory.DeveloperSessionAction(
                    context.WorkItem.Id,
                    context.CandidateId,
                    hasPreviousReview: false,
                    hasValidationFeedback: false,
                    sessionRound: round).NodeKey + $"/session/command/{round:D4}"),
            firstCommands.Select(operation => operation.NodeKey));
        Assert.All(firstCommands, operation =>
        {
            Assert.Equal("execute", operation.ActionKey);
            Assert.Equal(workspace.WorkingDirectoryIdentity, operation.WorkingDirectoryIdentity);
            Assert.Equal(workspace.WorkspaceId, operation.WorkspaceId);
            Assert.Equal(workspace.WorkspaceGeneration, operation.WorkspaceGeneration);
        });

        var firstFile = Assert.IsType<DurableOperationContext>(firstTools.CommandOperations
            .Single(entry => entry.Action is ApplyTextEditsAction).Operation);
        var replayFile = Assert.IsType<DurableOperationContext>(replayTools.CommandOperations
            .Single(entry => entry.Action is ApplyTextEditsAction).Operation);
        Assert.Equal(firstFile, replayFile);
        Assert.Equal(
            LlmOperationContextFactory.DeveloperSessionAction(
                context.WorkItem.Id,
                context.CandidateId,
                hasPreviousReview: false,
                hasValidationFeedback: false,
                sessionRound: 4).NodeKey + "/session/file/0004",
            firstFile.NodeKey);
        Assert.Equal("mutate", firstFile.ActionKey);
        Assert.Equal(workspace.WorkingDirectoryIdentity, firstFile.WorkingDirectoryIdentity);
        Assert.Equal(workspace.WorkspaceId, firstFile.WorkspaceId);
        Assert.Equal(workspace.WorkspaceGeneration, firstFile.WorkspaceGeneration);
    }

    [Fact]
    public async Task RunSession_LeavesSideEffectOperationNullForLegacyWorkspace()
    {
        var tools = new RecordingTools();
        var sut = new DeveloperAgent(
            new QueueJsonClient(
            [
                new BuildAction(),
                new TestAction(),
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = "src/Calculator.cs",
                            Operation = PatchOperation.Update,
                            ExpectedFileHash = "H",
                            OldText = "a",
                            Replacement = "b"
                        }
                    ]
                },
                new GetDiffAction(),
                new FinishAction { Summary = "done" }
            ]),
            LegacyFinishOptions(),
            tools);

        await sut.RunSessionAsync(
            CreateContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        var sideEffects = tools.CommandOperations
            .Where(entry => entry.Action is BuildAction or TestAction or ApplyTextEditsAction)
            .ToArray();
        Assert.Equal(3, sideEffects.Length);
        Assert.All(sideEffects, entry => Assert.Null(entry.Operation));
    }

    [Fact]
    public async Task RunSession_DurableCommandFailureEscapesWithoutModelRecoveryAndStillClosesSession()
    {
        var failure = new DurableOperationIntegrityException("developer command identity drift");
        var client = new QueueJsonClient([new BuildAction()]);
        var tools = new RecordingTools { ExecuteException = failure };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var error = await Assert.ThrowsAsync<DurableOperationIntegrityException>(() =>
            sut.RunSessionAsync(
                CreateContext() with
                {
                    CommandWorkspace = new DeveloperCommandWorkspaceContext(
                        "developer-session/fixed",
                        Guid.Parse("50beac21-ac74-4d90-8639-d5a1a1fb0683"),
                        Guid.Parse("a2096d5a-b88e-405a-807f-8f73163886d7"))
                },
                Guid.NewGuid(),
                NullAgentRunProgressReporter.Instance,
                CancellationToken.None));

        Assert.Same(failure, error);
        Assert.Equal(1, client.Calls);
        Assert.Single(tools.Actions);
        Assert.Empty(tools.Observations);
        Assert.Empty(tools.AbortReasons);
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RunSession_ExplicitAbortCommitsLowSensitivityTerminalReasonAndCloses()
    {
        var tools = new RecordingTools();
        var sut = new DeveloperAgent(
            new QueueJsonClient([new AbortAction { Message = "secret detail that must not be persisted" }]),
            new AgentOptions(),
            tools);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.RunSessionAsync(
                CreateContext(),
                Guid.NewGuid(),
                NullAgentRunProgressReporter.Instance,
                CancellationToken.None));

        Assert.Contains("secret detail", error.Message, StringComparison.Ordinal);
        Assert.Equal(["agent-abort"], tools.AbortReasons);
        Assert.DoesNotContain("secret", tools.AbortReasons.Single(), StringComparison.OrdinalIgnoreCase);
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RunSession_AbortCheckpointAndCleanupFailuresPreserveAllCauses()
    {
        var checkpointFailure = new DeveloperSessionCheckpointException("checkpoint unavailable");
        var cleanupFailure = new DeveloperSessionCleanupException("cleanup custody unavailable");
        var tools = new RecordingTools
        {
            AbortException = checkpointFailure,
            CloseException = cleanupFailure
        };
        var sut = new DeveloperAgent(
            new QueueJsonClient([new AbortAction { Message = "stop" }]),
            new AgentOptions(),
            tools);

        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            sut.RunSessionAsync(
                CreateContext(),
                Guid.NewGuid(),
                NullAgentRunProgressReporter.Instance,
                CancellationToken.None));

        Assert.Equal(3, error.InnerExceptions.Count);
        Assert.IsType<InvalidOperationException>(error.InnerExceptions[0]);
        Assert.Same(checkpointFailure, error.InnerExceptions[1]);
        Assert.Same(cleanupFailure, error.InnerExceptions[2]);
        Assert.Equal(["agent-abort"], tools.AbortReasons);
        Assert.True(tools.Closed);
    }

    [Fact]
    public async Task RunSession_ResumeUsesFrozenPreparedPromptAcrossConversationDrift()
    {
        var runId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var memory = new InMemoryConversationMemory();
        await memory.AddAsync(new ConversationEntry
        {
            ConversationId = conversationId,
            RunId = runId,
            Type = ConversationEntryType.AgentMessage,
            Role = "Reviewer",
            Content = "before-takeover"
        }, CancellationToken.None);
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext(conversationId);
        var firstClient = new ScriptedJsonClient([new IOException("provider unavailable")]);
        var first = new DeveloperAgent(firstClient, LegacyFinishOptions(), tools, memory);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));
        await memory.AddAsync(new ConversationEntry
        {
            ConversationId = conversationId,
            RunId = runId,
            Type = ConversationEntryType.AgentMessage,
            Role = "Reviewer",
            Content = "after-takeover"
        }, CancellationToken.None);

        var replayClient = new ScriptedJsonClient([
            new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/New.cs",
                        Operation = PatchOperation.Create,
                        Replacement = "public class New {}"
                    }
                ]
            },
            new GetDiffAction(),
            new FinishAction { Summary = "resumed" }
        ]);
        var replay = new DeveloperAgent(replayClient, LegacyFinishOptions(), tools, memory);
        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("resumed", patch.Summary);
        Assert.Contains("before-takeover", replayClient.Prompts[0], StringComparison.Ordinal);
        Assert.DoesNotContain("after-takeover", replayClient.Prompts[0], StringComparison.Ordinal);
        Assert.Contains("after-takeover", replayClient.Prompts[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunSession_DurableGetDiffIsRecordedWithoutBudgetCounterDelta()
    {
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var sut = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = "src/New.cs",
                            Operation = PatchOperation.Create,
                            Replacement = "public class New {}"
                        }
                    ]
                },
                new GetDiffAction(),
                new FinishAction { Summary = "done" }
            ]),
            LegacyFinishOptions(),
            tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("done", patch.Summary);
        Assert.True(tools.GetCompletionForTest(1).ActionCounted);
        Assert.False(tools.GetCompletionForTest(2).ActionCounted);
        Assert.False(tools.GetCompletionForTest(3).ActionCounted);
        Assert.Equal(1, tools.GetCompletionForTest(3).Writes);
    }

    [Fact]
    public async Task RunSession_TakeoverDoesNotResumeRejectedFinishAsCompletedPatch()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new FinishAction { Summary = "rejected" },
                new IOException("provider unavailable")
            ]),
            LegacyFinishOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        var replayClient = new ScriptedJsonClient([
            new ApplyTextEditsAction
            {
                Edits =
                [
                    new TextEdit
                    {
                        FilePath = "src/New.cs",
                        Operation = PatchOperation.Create,
                        Replacement = "public class New {}"
                    }
                ]
            },
            new GetDiffAction(),
            new FinishAction { Summary = "accepted" }
        ]);
        var replay = new DeveloperAgent(
            replayClient,
            LegacyFinishOptions(),
            tools);

        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("accepted", patch.Summary);
        Assert.Equal(3, replayClient.Prompts.Count);
        Assert.Contains(tools.Actions, action => action is ApplyTextEditsAction);
        Assert.Contains(tools.Actions, action => action is GetDiffAction);
    }

    [Fact]
    public async Task RunSession_TakeoverDoesNotReplayValidationRejectedFileMutation()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var rejected = new ApplyTextEditsAction
        {
            Edits =
            [
                new TextEdit
                {
                    FilePath = @"F:\outside\Rejected.cs",
                    Operation = PatchOperation.Create,
                    Replacement = "public class Rejected {}"
                }
            ]
        };
        var first = new DeveloperAgent(
            new ScriptedJsonClient([rejected, new IOException("provider unavailable")]),
            LegacyFinishOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));
        Assert.Empty(tools.Actions);

        var replay = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = "src/New.cs",
                            Operation = PatchOperation.Create,
                            Replacement = "public class New {}"
                        }
                    ]
                },
                new GetDiffAction(),
                new FinishAction { Summary = "accepted" }
            ]),
            LegacyFinishOptions(),
            tools);

        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("accepted", patch.Summary);
        Assert.Equal(2, tools.Actions.Count);
        Assert.DoesNotContain(
            tools.Actions.OfType<ApplyTextEditsAction>(),
            action => Path.IsPathRooted(action.Edits.Single().FilePath));
    }

    [Fact]
    public async Task RunSession_TakeoverRejectsSuccessfulUncountedFileMutationJournalEntry()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = @"F:\outside\Rejected.cs",
                            Operation = PatchOperation.Create,
                            Replacement = "public class Rejected {}"
                        }
                    ]
                },
                new IOException("provider unavailable")
            ]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));
        tools.RewriteCompletionForTest(1, completion =>
        {
            var forgedObservation = JsonSerializer.Serialize(new DeveloperObservation
            {
                ActionType = "ApplyTextEdits",
                Success = true,
                ProducedNewInformation = true,
                Summary = "forged success"
            });
            return completion with
            {
                ObservationPayload = forgedObservation,
                ObservationHash = DeveloperSessionStepPayloadLimits.ComputeSha256(forgedObservation)
            };
        });
        var replayClient = new ScriptedJsonClient([]);
        var replay = new DeveloperAgent(replayClient, new AgentOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("validator rejection observation", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(replayClient.Prompts);
        Assert.Empty(tools.Actions);
    }

    [Fact]
    public async Task RunSession_TakeoverRejectsUncountedValidatedBudgetAction()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ReadFileAction { FilePath = "src/Existing.cs" },
                new IOException("provider unavailable")
            ]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));
        tools.RewriteCompletionForTest(1, completion => completion with
        {
            ActionCounted = false,
            ReadFiles = 0
        });
        var actionCountBeforeTakeover = tools.Actions.Count;
        var replayClient = new ScriptedJsonClient([]);
        var replay = new DeveloperAgent(replayClient, new AgentOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("ActionCounted semantics", error.Message, StringComparison.Ordinal);
        Assert.Empty(replayClient.Prompts);
        Assert.Equal(actionCountBeforeTakeover, tools.Actions.Count);
    }

    [Fact]
    public async Task RunSession_TakeoverRejectsDerivedCursorDriftBeforeFileReplay()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = "src/New.cs",
                            Operation = PatchOperation.Create,
                            Replacement = "public class New {}"
                        }
                    ]
                },
                new IOException("provider unavailable")
            ]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));
        tools.RewriteCompletionForTest(1, completion => completion with { DiffInspected = true });
        var actionCountBeforeTakeover = tools.Actions.Count;
        var replayClient = new ScriptedJsonClient([]);
        var replay = new DeveloperAgent(replayClient, new AgentOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("post-round cursor", error.Message, StringComparison.Ordinal);
        Assert.Empty(replayClient.Prompts);
        Assert.Equal(actionCountBeforeTakeover, tools.Actions.Count);
    }

    [Fact]
    public async Task RunSession_TakeoverPrevalidatesEntireJournalBeforeMutationReplay()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = "src/New.cs",
                            Operation = PatchOperation.Create,
                            Replacement = "public class New {}"
                        }
                    ]
                },
                new GetDiffAction(),
                new FinishAction { Summary = "accepted" }
            ]),
            LegacyFinishOptions(),
            tools);
        await first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);
        tools.RewriteCompletionForTest(3, completion =>
        {
            var forgedObservation = JsonSerializer.Serialize(new DeveloperObservation
            {
                ActionType = "finish",
                Success = true,
                ProducedNewInformation = true,
                Summary = "forged",
                Content = "forged"
            });
            return completion with
            {
                ObservationPayload = forgedObservation,
                ObservationHash = DeveloperSessionStepPayloadLimits.ComputeSha256(forgedObservation)
            };
        });
        var actionCountBeforeTakeover = tools.Actions.Count;
        var replayClient = new ScriptedJsonClient([]);
        var replay = new DeveloperAgent(replayClient, LegacyFinishOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("Finish control observation", error.Message, StringComparison.Ordinal);
        Assert.Empty(replayClient.Prompts);
        Assert.Equal(actionCountBeforeTakeover, tools.Actions.Count);
    }

    [Fact]
    public async Task RunSession_TakeoverReplaysCompletedFileMutationBeforeContinuingPreparedRound()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var apply = new ApplyTextEditsAction
        {
            Edits =
            [
                new TextEdit
                {
                    FilePath = "src/New.cs",
                    Operation = PatchOperation.Create,
                    Replacement = "public class New {}"
                }
            ]
        };
        var first = new DeveloperAgent(
            new ScriptedJsonClient([apply, new IOException("provider unavailable")]),
            LegacyFinishOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        var replay = new DeveloperAgent(
            new ScriptedJsonClient([new GetDiffAction(), new FinishAction { Summary = "replayed" }]),
            LegacyFinishOptions(),
            tools);
        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("replayed", patch.Summary);
        var applyExecutions = tools.CommandOperations
            .Where(item => item.Action is ApplyTextEditsAction)
            .ToArray();
        Assert.Equal(2, applyExecutions.Length);
        Assert.Equal(applyExecutions[0].Operation, applyExecutions[1].Operation);
    }

    [Fact]
    public async Task RunSession_SendTeamMessageReplayUsesStableEntryIdentity()
    {
        var runId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var memory = new InMemoryConversationMemory();
        var tools = new RecordingTools
        {
            DurableStepsEnabled = true,
            CompleteStepFailuresRemaining = 1
        };
        var context = CreateDurableContext(conversationId);
        var send = new SendTeamMessageAction
        {
            RecipientRole = "Reviewer",
            Content = "stable replay message"
        };
        var first = new DeveloperAgent(
            new ScriptedJsonClient([send]),
            LegacyFinishOptions(),
            tools,
            memory);

        await Assert.ThrowsAsync<DeveloperSessionStepException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        var replay = new DeveloperAgent(
            new ScriptedJsonClient([
                send,
                new ApplyTextEditsAction
                {
                    Edits =
                    [
                        new TextEdit
                        {
                            FilePath = "src/New.cs",
                            Operation = PatchOperation.Create,
                            Replacement = "public class New {}"
                        }
                    ]
                },
                new GetDiffAction(),
                new FinishAction { Summary = "done" }
            ]),
            LegacyFinishOptions(),
            tools,
            memory);
        await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        var messages = await memory.GetAsync(conversationId, CancellationToken.None);
        var message = Assert.Single(messages, entry => entry.Content == "stable replay message");
        Assert.NotEqual(Guid.Empty, message.Id);
    }

    [Fact]
    public void DeveloperAction_DeserializesByTypeDiscriminator()
    {
        var action = JsonSerializer.Deserialize<DeveloperAction>("""{"type":"readFileRange","reason":"inspect","filePath":"src/A.cs","startLine":10,"endLine":20}""", new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true });

        var read = Assert.IsType<ReadFileRangeAction>(action);
        Assert.Equal("src/A.cs", read.FilePath);
        Assert.Equal(10, read.StartLine);
        Assert.Equal(20, read.EndLine);
    }

    [Fact]
    public async Task RunSession_DefaultFinishPolicyRequiresFreshBuildAndTest()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H", OldText = "a", Replacement = "b" }] },
            new GetDiffAction(),
            new FinishAction { Summary = "missing verification" },
            new BuildAction(),
            new FinishAction { Summary = "missing test" },
            new TestAction(),
            new FinishAction { Summary = "verified" }
        ]);
        var tools = new RecordingTools();
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("verified", patch.Summary);
        Assert.StartsWith(
            "DeveloperFinishVerificationPolicy=command-receipts-after-latest-mutation/v2",
            client.Prompts[0],
            StringComparison.Ordinal);
        Assert.Single(tools.Actions.OfType<BuildAction>());
        Assert.Single(tools.Actions.OfType<TestAction>());
    }

    [Fact]
    public async Task RunSession_DefaultFinishPolicyRejectsSuccessfulTestWithoutBuild()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H", OldText = "a", Replacement = "b" }] },
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "missing build" },
            new BuildAction(),
            new FinishAction { Summary = "verified" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), new RecordingTools());

        var patch = await sut.RunSessionAsync(
            CreateContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("verified", patch.Summary);
        Assert.Equal(6, client.Calls);
    }

    [Fact]
    public async Task RunSession_FailedBuildAndTestDoNotSatisfyFreshVerification()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H", OldText = "a", Replacement = "b" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "failed verification" },
            new BuildAction(),
            new FinishAction { Summary = "failed test" },
            new TestAction(),
            new FinishAction { Summary = "verified" }
        ]);
        var tools = new RecordingTools
        {
            BuildFailuresRemaining = 1,
            TestFailuresRemaining = 1
        };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("verified", patch.Summary);
        Assert.Equal(9, client.Calls);
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());
        Assert.Equal(2, tools.Actions.OfType<TestAction>().Count());
    }

    [Fact]
    public async Task RunSession_V2RequiresCommandBackedBuildAndTestReceipts()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H", OldText = "a", Replacement = "b" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "missing command receipts" },
            new BuildAction(),
            new TestAction(),
            new FinishAction { Summary = "verified" }
        ]);
        var tools = new RecordingTools { CommandReceiptsOmittedRemaining = 2 };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("verified", patch.Summary);
        Assert.Equal(8, client.Calls);
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());
        Assert.Equal(2, tools.Actions.OfType<TestAction>().Count());
        Assert.Null(tools.Observations[1].Command);
        Assert.Null(tools.Observations[2].Command);
        Assert.Equal(0, tools.Observations[4].Command?.ExitCode);
        Assert.Equal(0, tools.Observations[5].Command?.ExitCode);
    }

    [Fact]
    public async Task RunSession_V2RejectsSucceededCommandReceiptWithNonzeroExitCode()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H", OldText = "a", Replacement = "b" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "contradictory receipts" },
            new BuildAction(),
            new TestAction(),
            new FinishAction { Summary = "verified" }
        ]);
        var tools = new RecordingTools { InvalidSuccessfulCommandReceiptsRemaining = 2 };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("verified", patch.Summary);
        Assert.Equal(1, tools.Observations[1].Command?.ExitCode);
        Assert.Equal(1, tools.Observations[2].Command?.ExitCode);
        Assert.Equal(0, tools.Observations[4].Command?.ExitCode);
        Assert.Equal(0, tools.Observations[5].Command?.ExitCode);
    }

    [Fact]
    public async Task RunSession_V2RejectsCommandReceiptWithoutExecutableIdentity()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H", OldText = "a", Replacement = "b" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "anonymous receipts" },
            new BuildAction(),
            new TestAction(),
            new FinishAction { Summary = "verified" }
        ]);
        var tools = new RecordingTools { BlankExecutableCommandReceiptsRemaining = 2 };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("verified", patch.Summary);
        Assert.Equal(string.Empty, tools.Observations[1].Command?.FileName);
        Assert.Equal(string.Empty, tools.Observations[2].Command?.FileName);
        Assert.Equal("dotnet", tools.Observations[4].Command?.FileName);
        Assert.Equal("dotnet", tools.Observations[5].Command?.FileName);
    }

    [Fact]
    public async Task RunSession_DurableDefaultFinishPolicyRequiresSnapshotCoherentReceipts()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "bound verification" }
        ]);
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("bound verification", patch.Summary);
        Assert.StartsWith(
            "DeveloperFinishVerificationPolicy=workspace-snapshot-coherent-command-and-patch-receipts/v5",
            client.Prompts[0],
            StringComparison.Ordinal);
        Assert.NotNull(tools.Observations[1].CommandVerification);
        Assert.NotNull(tools.Observations[2].CommandVerification);
        Assert.NotNull(tools.Observations[3].PatchVerification);
    }

    [Fact]
    public async Task RunSession_V4RejectsMissingPatchReceiptUntilGetDiffIsRepeated()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "missing patch receipt" },
            new GetDiffAction(),
            new FinishAction { Summary = "exact final patch" }
        ]);
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            PatchVerificationReceiptsOmittedRemaining = 1
        };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact final patch", patch.Summary);
        var diffObservations = tools.Observations.Where(observation => observation.ActionType == "GetDiff").ToArray();
        Assert.Equal(2, diffObservations.Length);
        Assert.Null(diffObservations[0].PatchVerification);
        Assert.NotNull(diffObservations[1].PatchVerification);
    }

    [Fact]
    public async Task RunSession_V4RejectsPatchReceiptFromDifferentRound()
    {
        var misboundReceiptsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            PatchVerificationReceiptFactory = (session, operation, changes) =>
            {
                var receiptOperation = misboundReceiptsRemaining-- > 0
                    ? new DurableOperationContext(
                        operation.NodeKey + "-different-round",
                        operation.ActionKey,
                        operation.WorkingDirectoryIdentity,
                        operation.WorkspaceId,
                        operation.WorkspaceGeneration)
                    : operation;
                return DeveloperPatchVerificationReceiptProtocol.Create(
                    session.DurableIdentitySha256!,
                    receiptOperation,
                    changes);
            }
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "wrong round" },
            new GetDiffAction(),
            new FinishAction { Summary = "exact round" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact round", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<GetDiffAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4RejectsPatchReceiptFromDifferentToolSession()
    {
        var misboundReceiptsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            PatchVerificationReceiptFactory = (session, operation, changes) =>
                DeveloperPatchVerificationReceiptProtocol.Create(
                    misboundReceiptsRemaining-- > 0 ? new string('b', 64) : session.DurableIdentitySha256!,
                    operation,
                    changes)
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "wrong session" },
            new GetDiffAction(),
            new FinishAction { Summary = "exact session" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact session", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<GetDiffAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4RejectsPatchReceiptFromDifferentWorkspaceGeneration()
    {
        var misboundReceiptsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            PatchVerificationReceiptFactory = (session, operation, changes) =>
            {
                var receiptOperation = misboundReceiptsRemaining-- > 0
                    ? new DurableOperationContext(
                        operation.NodeKey,
                        operation.ActionKey,
                        operation.WorkingDirectoryIdentity,
                        operation.WorkspaceId,
                        Guid.NewGuid())
                    : operation;
                return DeveloperPatchVerificationReceiptProtocol.Create(
                    session.DurableIdentitySha256!,
                    receiptOperation,
                    changes);
            }
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "wrong workspace" },
            new GetDiffAction(),
            new FinishAction { Summary = "exact workspace" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact workspace", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<GetDiffAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4RejectsPatchChangedAfterReceiptIssuance()
    {
        var driftedReceiptsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            PatchVerificationReceiptFactory = (session, operation, changes) =>
            {
                var receipt = DeveloperPatchVerificationReceiptProtocol.Create(
                    session.DurableIdentitySha256!,
                    operation,
                    changes);
                if (driftedReceiptsRemaining-- > 0)
                    changes.First().NewContent += " // drift after receipt";
                return receipt;
            }
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "drifted patch" },
            new GetDiffAction(),
            new FinishAction { Summary = "exact patch" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact patch", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<GetDiffAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4RejectsZeroChangePatchReceipt()
    {
        var emptyReceiptsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            PatchVerificationReceiptFactory = (session, operation, changes) =>
                DeveloperPatchVerificationReceiptProtocol.Create(
                    session.DurableIdentitySha256!,
                    operation,
                    emptyReceiptsRemaining-- > 0 ? Array.Empty<FilePatch>() : changes)
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "empty receipt" },
            new GetDiffAction(),
            new FinishAction { Summary = "non-empty receipt" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("non-empty receipt", patch.Summary);
        Assert.Equal(0, tools.Observations[3].PatchVerification?.ChangeCount);
        Assert.True(tools.Observations[4].PatchVerification?.ChangeCount > 0);
    }

    [Fact]
    public async Task RunSession_V4RejectsV2CommandFieldsWithoutBoundReceipts()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "unbound receipts" },
            new BuildAction(),
            new TestAction(),
            new FinishAction { Summary = "bound receipts" }
        ]);
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            CommandVerificationReceiptsOmittedRemaining = 2
        };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("bound receipts", patch.Summary);
        Assert.NotNull(tools.Observations[1].Command);
        Assert.NotNull(tools.Observations[2].Command);
        Assert.Null(tools.Observations[1].CommandVerification);
        Assert.Null(tools.Observations[2].CommandVerification);
        Assert.NotNull(tools.Observations[4].CommandVerification);
        Assert.NotNull(tools.Observations[5].CommandVerification);
    }

    [Fact]
    public async Task RunSession_V4RejectsBuildReceiptReusedForTest()
    {
        var misboundTestsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            CommandVerificationReceiptFactory = (session, actionType, operation, command) =>
            {
                if (actionType == "test" && misboundTestsRemaining-- > 0)
                {
                    return DeveloperCommandVerificationReceiptProtocol.Create(
                        "build",
                        session.DurableIdentitySha256!,
                        operation.ForAction("build"),
                        command);
                }
                return DeveloperCommandVerificationReceiptProtocol.Create(
                    actionType,
                    session.DurableIdentitySha256!,
                    operation,
                    command);
            }
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "misbound test" },
            new TestAction(),
            new FinishAction { Summary = "exact test" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact test", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<TestAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4RejectsCommandReceiptFromDifferentOperation()
    {
        var driftedBuildsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            CommandVerificationReceiptFactory = (session, actionType, operation, command) =>
            {
                var receiptOperation = actionType == "build" && driftedBuildsRemaining-- > 0
                    ? new DurableOperationContext(
                        operation.NodeKey + ".previous",
                        operation.ActionKey,
                        operation.WorkingDirectoryIdentity,
                        operation.WorkspaceId,
                        operation.WorkspaceGeneration)
                    : operation;
                return DeveloperCommandVerificationReceiptProtocol.Create(
                    actionType,
                    session.DurableIdentitySha256!,
                    receiptOperation,
                    command);
            }
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "wrong operation" },
            new BuildAction(),
            new FinishAction { Summary = "exact operation" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact operation", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4RejectsCommandReceiptFromDifferentToolSessionIdentity()
    {
        var driftedBuildsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            CommandVerificationReceiptFactory = (session, actionType, operation, command) =>
                DeveloperCommandVerificationReceiptProtocol.Create(
                    actionType,
                    actionType == "build" && driftedBuildsRemaining-- > 0
                        ? new string('a', 64)
                        : session.DurableIdentitySha256!,
                    operation,
                    command)
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "wrong session" },
            new BuildAction(),
            new FinishAction { Summary = "exact session" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact session", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4RejectsCommandReceiptFromDifferentWorkspaceGeneration()
    {
        var driftedTestsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            CommandVerificationReceiptFactory = (session, actionType, operation, command) =>
            {
                var receiptOperation = actionType == "test" && driftedTestsRemaining-- > 0
                    ? new DurableOperationContext(
                        operation.NodeKey,
                        operation.ActionKey,
                        operation.WorkingDirectoryIdentity,
                        operation.WorkspaceId,
                        Guid.Parse("92709940-22b5-4bcd-b177-7da9fdf73639"))
                    : operation;
                return DeveloperCommandVerificationReceiptProtocol.Create(
                    actionType,
                    session.DurableIdentitySha256!,
                    receiptOperation,
                    command);
            }
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "wrong workspace" },
            new TestAction(),
            new FinishAction { Summary = "exact workspace" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact workspace", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<TestAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4RejectsCommandFieldsChangedAfterReceiptIssuance()
    {
        var driftedTestsRemaining = 1;
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true,
            CommandVerificationReceiptFactory = (session, actionType, operation, command) =>
            {
                var receipt = DeveloperCommandVerificationReceiptProtocol.Create(
                    actionType,
                    session.DurableIdentitySha256!,
                    operation,
                    command);
                if (actionType == "test" && driftedTestsRemaining-- > 0)
                    command.Arguments += " --after-receipt-drift";
                return receipt;
            }
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }] },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "drifted command" },
            new TestAction(),
            new FinishAction { Summary = "exact command" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("exact command", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<TestAction>().Count());
    }

    [Fact]
    public async Task RunSession_V4LaterMutationInvalidatesPriorBoundReceipts()
    {
        var client = new QueueJsonClient([
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H1", OldText = "a", Replacement = "b" }] },
            new BuildAction(),
            new TestAction(),
            new ApplyTextEditsAction { Edits = [new TextEdit { FilePath = "src/Calculator.cs", ExpectedFileHash = "H2", OldText = "b", Replacement = "c" }] },
            new GetDiffAction(),
            new FinishAction { Summary = "stale verification" },
            new BuildAction(),
            new TestAction(),
            new FinishAction { Summary = "verified" }
        ]);
        var tools = new RecordingTools
        {
            UseFrozenV4FinishPolicy = true,
            DurableStepsEnabled = true
        };
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("verified", patch.Summary);
        Assert.Equal(9, client.Calls);
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());
        Assert.Equal(2, tools.Actions.OfType<TestAction>().Count());
    }

    [Fact]
    public async Task RunSession_DurableTakeoverReconstructsFreshVerificationGeneration()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var apply = new ApplyTextEditsAction
        {
            Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
        };
        var first = new DeveloperAgent(
            new ScriptedJsonClient([apply, new BuildAction(), new TestAction(), new IOException("provider unavailable")]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        var replay = new DeveloperAgent(
            new ScriptedJsonClient([new GetDiffAction(), new FinishAction { Summary = "recovered verification" }]),
            new AgentOptions(),
            tools);
        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("recovered verification", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<ApplyTextEditsAction>().Count());
        Assert.Single(tools.Actions.OfType<BuildAction>());
        Assert.Single(tools.Actions.OfType<TestAction>());
        Assert.NotNull(tools.Observations.Last().PatchVerification);
    }

    [Theory]
    [InlineData("command-snapshot")]
    [InlineData("patch-snapshot")]
    [InlineData("patch-set")]
    public async Task RunSession_V5TakeoverRejectsTamperedSnapshotAttestation(string tamperKind)
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                },
                new BuildAction(),
                new TestAction(),
                new GetDiffAction(),
                new IOException("provider unavailable")
            ]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        var roundNo = tamperKind == "command-snapshot" ? 2 : 4;
        tools.RewriteCompletionForTest(roundNo, completion =>
        {
            var observation = JsonSerializer.Deserialize<DeveloperObservation>(completion.ObservationPayload)
                ?? throw new InvalidOperationException("Test observation is invalid.");
            switch (tamperKind)
            {
                case "command-snapshot":
                    observation.CommandVerification!.WorkspaceSnapshotSha256 = new string('b', 64);
                    break;
                case "patch-snapshot":
                    observation.PatchVerification!.WorkspaceSnapshotSha256 = new string('b', 64);
                    break;
                case "patch-set":
                    observation.PatchVerification!.PatchSetSha256 = new string('b', 64);
                    break;
                default:
                    throw new InvalidOperationException("Unknown tamper kind.");
            }

            var payload = JsonSerializer.Serialize(observation);
            return completion with
            {
                ObservationPayload = payload,
                ObservationHash = DeveloperSessionStepPayloadLimits.ComputeSha256(payload)
            };
        });

        var replayClient = new ScriptedJsonClient([]);
        var replay = new DeveloperAgent(replayClient, new AgentOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("receipt", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(replayClient.Prompts);
    }

    [Fact]
    public async Task RunSession_V5TakeoverRejectsReconstructedWorkspaceSnapshotDrift()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                },
                new BuildAction(),
                new TestAction(),
                new GetDiffAction(),
                new IOException("provider unavailable")
            ]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        tools.WorkspaceSnapshotOnOpen = new string('b', 64);
        var replayClient = new ScriptedJsonClient([]);
        var replay = new DeveloperAgent(replayClient, new AgentOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("snapshot", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(replayClient.Prompts);
    }

    [Fact]
    public async Task RunSession_V5RequiresBuildTestAndPatchReceiptsFromOneWorkspaceSnapshot()
    {
        var firstBuild = true;
        var tools = new RecordingTools
        {
            DurableStepsEnabled = true,
            WorkspaceSnapshotFactory = (_, action) => action switch
            {
                BuildAction when firstBuild => ConsumeFirstBuild(),
                BuildAction or TestAction or GetDiffAction => new string('b', 64),
                _ => null
            }
        };
        var client = new QueueJsonClient([
            new ApplyTextEditsAction
            {
                Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
            },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "mixed snapshots" },
            new BuildAction(),
            new FinishAction { Summary = "coherent snapshots" }
        ]);
        var sut = new DeveloperAgent(client, new AgentOptions(), tools);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("coherent snapshots", patch.Summary);
        Assert.Equal(7, client.Calls);
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());

        string ConsumeFirstBuild()
        {
            firstBuild = false;
            return new string('a', 64);
        }
    }

    [Fact]
    public async Task RunSession_V6RequiresAuthenticatedBuildTestAndPatchReceipts()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("session-v6");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var client = new QueueJsonClient([
            new ApplyTextEditsAction
            {
                Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
            },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "authenticated verification" }
        ]);
        var tools = new RecordingTools { DurableStepsEnabled = true };
        ConfigureAuthenticatedReceipts(tools, authenticator);
        var sut = new DeveloperAgent(
            client,
            AuthenticatedFinishOptions(),
            tools,
            conversationMemory: null,
            promptMemoryGate: null,
            authenticator);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("authenticated verification", patch.Summary);
        Assert.StartsWith(
            "DeveloperFinishVerificationPolicy=authenticated-workspace-snapshot-coherent-command-and-patch-receipts/v6",
            client.Prompts[0],
            StringComparison.Ordinal);
        Assert.Equal(
            DeveloperCommandVerificationReceiptProtocol.AuthenticatedSchemaVersion,
            tools.Observations[1].CommandVerification?.SchemaVersion);
        Assert.Equal(
            DeveloperCommandVerificationReceiptProtocol.AuthenticatedSchemaVersion,
            tools.Observations[2].CommandVerification?.SchemaVersion);
        Assert.Equal(
            DeveloperPatchVerificationReceiptProtocol.AuthenticatedSchemaVersion,
            tools.Observations[3].PatchVerification?.SchemaVersion);
    }

    [Fact]
    public async Task RunSession_V6RejectsMixedWorkspaceSnapshotsUntilReceiptsAreCoherent()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("session-v6-snapshot");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var firstBuild = true;
        var tools = new RecordingTools
        {
            DurableStepsEnabled = true,
            WorkspaceSnapshotFactory = (_, action) => action switch
            {
                BuildAction when firstBuild => ConsumeFirstBuild(),
                BuildAction or TestAction or GetDiffAction => new string('b', 64),
                _ => null
            }
        };
        ConfigureAuthenticatedReceipts(tools, authenticator);
        var client = new QueueJsonClient([
            new ApplyTextEditsAction
            {
                Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
            },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "mixed authenticated snapshots" },
            new BuildAction(),
            new FinishAction { Summary = "coherent authenticated snapshots" }
        ]);
        var sut = new DeveloperAgent(
            client,
            AuthenticatedFinishOptions(),
            tools,
            conversationMemory: null,
            promptMemoryGate: null,
            authenticator);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("coherent authenticated snapshots", patch.Summary);
        Assert.Equal(7, client.Calls);
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());

        string ConsumeFirstBuild()
        {
            firstBuild = false;
            return new string('a', 64);
        }
    }

    [Fact]
    public async Task RunSession_V6MutationInvalidatesAuthenticatedVerificationGeneration()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("session-v6-mutation");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var tools = new RecordingTools { DurableStepsEnabled = true };
        ConfigureAuthenticatedReceipts(tools, authenticator);
        var client = new QueueJsonClient([
            new ApplyTextEditsAction
            {
                Edits = [new TextEdit { FilePath = "src/First.cs", Operation = PatchOperation.Create, Replacement = "public class First {}" }]
            },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new ApplyTextEditsAction
            {
                Edits = [new TextEdit { FilePath = "src/Second.cs", Operation = PatchOperation.Create, Replacement = "public class Second {}" }]
            },
            new FinishAction { Summary = "stale authenticated receipts" },
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "fresh authenticated receipts" }
        ]);
        var sut = new DeveloperAgent(
            client,
            AuthenticatedFinishOptions(),
            tools,
            conversationMemory: null,
            promptMemoryGate: null,
            authenticator);

        var patch = await sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("fresh authenticated receipts", patch.Summary);
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());
        Assert.Equal(2, tools.Actions.OfType<TestAction>().Count());
        Assert.Equal(2, tools.Actions.OfType<GetDiffAction>().Count());
    }

    [Fact]
    public async Task RunSession_V6TakeoverReconstructsAuthenticatedVerificationState()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("session-v6-takeover");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var runId = Guid.NewGuid();
        var context = CreateDurableContext();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        ConfigureAuthenticatedReceipts(tools, authenticator);
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                },
                new BuildAction(),
                new TestAction(),
                new GetDiffAction(),
                new IOException("provider unavailable")
            ]),
            AuthenticatedFinishOptions(),
            tools,
            conversationMemory: null,
            promptMemoryGate: null,
            authenticator);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        var replayClient = new ScriptedJsonClient([
            new FinishAction { Summary = "authenticated state recovered" }
        ]);
        var replay = new DeveloperAgent(
            replayClient,
            AuthenticatedFinishOptions(),
            tools,
            conversationMemory: null,
            promptMemoryGate: null,
            authenticator);
        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("authenticated state recovered", patch.Summary);
        Assert.Single(replayClient.Prompts);
    }

    [Fact]
    public async Task RunSession_V6TakeoverRejectsReceiptFromNewlyRevokedHistoricalKey()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var oldKey = fixture.CreateKey("session-v6-revoked-old");
        var newKey = fixture.CreateKey("session-v6-active-new");
        var runId = Guid.NewGuid();
        var context = CreateDurableContext();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        using (var oldAuthenticator = fixture.CreateAuthenticator(
            oldKey,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(oldKey)))
        {
            ConfigureAuthenticatedReceipts(tools, oldAuthenticator);
            var first = new DeveloperAgent(
                new ScriptedJsonClient([
                    new ApplyTextEditsAction
                    {
                        Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                    },
                    new BuildAction(),
                    new TestAction(),
                    new GetDiffAction(),
                    new IOException("provider unavailable")
                ]),
                AuthenticatedFinishOptions(),
                tools,
                conversationMemory: null,
                promptMemoryGate: null,
                oldAuthenticator);

            await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
                context,
                runId,
                NullAgentRunProgressReporter.Instance,
                CancellationToken.None));
        }

        using var rotatedAuthenticator = fixture.CreateAuthenticator(
            newKey,
            bundleSequence: 2,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(
                oldKey,
                DeveloperReceiptAuthenticationTestFixture.NowUtc),
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(newKey));
        var replayClient = new ScriptedJsonClient([]);
        var replay = new DeveloperAgent(
            replayClient,
            AuthenticatedFinishOptions(),
            tools,
            conversationMemory: null,
            promptMemoryGate: null,
            rotatedAuthenticator);

        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Contains("receipt", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(replayClient.Prompts);
    }

    [Fact]
    public async Task RunSession_V6FailsClosedWhenAuthenticatorIsUnavailable()
    {
        var client = new ScriptedJsonClient([]);
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var sut = new DeveloperAgent(client, AuthenticatedFinishOptions(), tools);

        var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() => sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.Empty(client.Prompts);
    }

    [Fact]
    public async Task RunSession_ProviderAvailabilityFailureBeforePrompt_UsesLowSensitivityRecoverySignal()
    {
        var client = new ScriptedJsonClient([]);
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var sut = new DeveloperAgent(
            client,
            AuthenticatedFinishOptions(),
            tools,
            conversationMemory: null,
            promptMemoryGate: null,
            new ProviderUnavailableReceiptAuthenticator());

        var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() => sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
        Assert.Null(error.InnerException);
        Assert.Empty(client.Prompts);
    }

    [Fact]
    public async Task RunSession_SigningFailureAfterPreparedStep_DoesNotPersistRejectedCompletion()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("session-v6-prepared-signing-failure");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var tools = new RecordingTools
        {
            DurableStepsEnabled = true,
            ExecuteException = new DeveloperReceiptSigningUnavailableException()
        };
        var client = new QueueJsonClient([new BuildAction()]);
        var sut = new DeveloperAgent(
            client,
            AuthenticatedFinishOptions(),
            tools,
            conversationMemory: null,
            promptMemoryGate: null,
            authenticator);

        var error = await Assert.ThrowsAsync<DeveloperReceiptSigningUnavailableException>(() => sut.RunSessionAsync(
            CreateDurableContext(),
            Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        var step = tools.GetStepForTest(1);
        Assert.Equal(DeveloperReceiptSigningUnavailableException.PublicMessage, error.Message);
        Assert.Equal(DeveloperSessionStepState.Prepared, step.State);
        Assert.Null(step.Completion);
        Assert.Single(tools.Actions);
        Assert.Empty(tools.Observations);
        Assert.Single(client.Prompts);
    }

    [Fact]
    public async Task RunSession_V1PreparedPromptKeepsSuccessfulObservationPolicyAfterV5Upgrade()
    {
        const string v1 = "DeveloperFinishVerificationPolicy=build-test-after-latest-mutation/v1";
        const string v5 = "DeveloperFinishVerificationPolicy=workspace-snapshot-coherent-command-and-patch-receipts/v5";
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                },
                new BuildAction(),
                new TestAction(),
                new GetDiffAction(),
                new IOException("provider unavailable")
            ]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        for (var roundNo = 1; roundNo <= 5; roundNo++)
        {
            tools.RewriteDefinitionForTest(roundNo, definition =>
            {
                var prompt = definition.PromptPayload.Replace(v5, v1, StringComparison.Ordinal);
                return definition with
                {
                    PromptPayload = prompt,
                    PromptHash = DeveloperSessionStepPayloadLimits.ComputeSha256(prompt)
                };
            });
        }
        foreach (var roundNo in new[] { 2, 3 })
        {
            tools.RewriteCompletionForTest(roundNo, completion =>
            {
                var observation = JsonSerializer.Deserialize<DeveloperObservation>(completion.ObservationPayload)
                    ?? throw new InvalidOperationException("Test observation is invalid.");
                observation.Command = null;
                observation.CommandVerification = null;
                var payload = JsonSerializer.Serialize(observation);
                return completion with
                {
                    ObservationPayload = payload,
                    ObservationHash = DeveloperSessionStepPayloadLimits.ComputeSha256(payload)
                };
            });
        }

        var replay = new DeveloperAgent(
            new ScriptedJsonClient([new FinishAction { Summary = "v1 recovered" }]),
            new AgentOptions(),
            tools);
        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("v1 recovered", patch.Summary);
    }

    [Fact]
    public async Task RunSession_V2PreparedPromptKeepsCommandReceiptPolicyAfterV5Upgrade()
    {
        const string v2 = "DeveloperFinishVerificationPolicy=command-receipts-after-latest-mutation/v2";
        const string v5 = "DeveloperFinishVerificationPolicy=workspace-snapshot-coherent-command-and-patch-receipts/v5";
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                },
                new BuildAction(),
                new TestAction(),
                new GetDiffAction(),
                new IOException("provider unavailable")
            ]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        for (var roundNo = 1; roundNo <= 5; roundNo++)
        {
            tools.RewriteDefinitionForTest(roundNo, definition =>
            {
                var prompt = definition.PromptPayload.Replace(v5, v2, StringComparison.Ordinal);
                return definition with
                {
                    PromptPayload = prompt,
                    PromptHash = DeveloperSessionStepPayloadLimits.ComputeSha256(prompt)
                };
            });
        }
        foreach (var roundNo in new[] { 2, 3 })
        {
            tools.RewriteCompletionForTest(roundNo, completion =>
            {
                var observation = JsonSerializer.Deserialize<DeveloperObservation>(completion.ObservationPayload)
                    ?? throw new InvalidOperationException("Test observation is invalid.");
                observation.CommandVerification = null;
                var payload = JsonSerializer.Serialize(observation);
                return completion with
                {
                    ObservationPayload = payload,
                    ObservationHash = DeveloperSessionStepPayloadLimits.ComputeSha256(payload)
                };
            });
        }

        var replay = new DeveloperAgent(
            new ScriptedJsonClient([new FinishAction { Summary = "v2 recovered" }]),
            new AgentOptions(),
            tools);
        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("v2 recovered", patch.Summary);
    }

    [Fact]
    public async Task RunSession_V3PreparedPromptDoesNotRetroactivelyRequirePatchReceiptAfterV5Upgrade()
    {
        const string v3 = "DeveloperFinishVerificationPolicy=bound-command-receipts-after-latest-mutation/v3";
        const string v5 = "DeveloperFinishVerificationPolicy=workspace-snapshot-coherent-command-and-patch-receipts/v5";
        var runId = Guid.NewGuid();
        var tools = new RecordingTools
        {
            DurableStepsEnabled = true,
            PatchVerificationReceiptsOmittedRemaining = 1
        };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                },
                new BuildAction(),
                new TestAction(),
                new GetDiffAction(),
                new IOException("provider unavailable")
            ]),
            new AgentOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        for (var roundNo = 1; roundNo <= 5; roundNo++)
        {
            tools.RewriteDefinitionForTest(roundNo, definition =>
            {
                var prompt = definition.PromptPayload.Replace(v5, v3, StringComparison.Ordinal);
                return definition with
                {
                    PromptPayload = prompt,
                    PromptHash = DeveloperSessionStepPayloadLimits.ComputeSha256(prompt)
                };
            });
        }

        var replay = new DeveloperAgent(
            new ScriptedJsonClient([new FinishAction { Summary = "v3 recovered without patch receipt" }]),
            new AgentOptions(),
            tools);
        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("v3 recovered without patch receipt", patch.Summary);
        Assert.Null(tools.Observations.Single(observation => observation.ActionType == "GetDiff").PatchVerification);
    }

    [Fact]
    public async Task RunSession_LegacyPreparedPromptKeepsLegacyFinishPolicyAfterUpgrade()
    {
        var runId = Guid.NewGuid();
        var tools = new RecordingTools { DurableStepsEnabled = true };
        var context = CreateDurableContext();
        var first = new DeveloperAgent(
            new ScriptedJsonClient([
                new ApplyTextEditsAction
                {
                    Edits = [new TextEdit { FilePath = "src/New.cs", Operation = PatchOperation.Create, Replacement = "public class New {}" }]
                },
                new GetDiffAction(),
                new IOException("provider unavailable")
            ]),
            LegacyFinishOptions(),
            tools);

        await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None));

        var replayClient = new ScriptedJsonClient([new FinishAction { Summary = "legacy recovered" }]);
        var replay = new DeveloperAgent(replayClient, new AgentOptions(), tools);
        var patch = await replay.RunSessionAsync(
            context,
            runId,
            NullAgentRunProgressReporter.Instance,
            CancellationToken.None);

        Assert.Equal("legacy recovered", patch.Summary);
        Assert.Single(replayClient.Prompts);
        Assert.DoesNotContain(
            "DeveloperFinishVerificationPolicy=",
            replayClient.Prompts[0],
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Round450_OversizedActionFailsBeforeDispatchAndClosesSession(bool durable)
    {
        var action = new FinishAction { Summary = new string('界', 500_001) };
        var client = new QueueJsonClient([action]);
        var tools = new RecordingTools { DurableStepsEnabled = durable };
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), tools);
        // All fake operations complete synchronously; measure the actual runner on this thread,
        // excluding construction of the already-materialized provider response above.
        var thread = Environment.CurrentManagedThreadId;
        var start = GC.GetAllocatedBytesForCurrentThread();
        var error = await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => sut.RunSessionAsync(
            durable ? CreateDurableContext() : CreateContext(), Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        Assert.Equal("Developer execution fingerprint action payload is invalid.", error.Message);
        Assert.Empty(tools.Actions);
        Assert.Empty(tools.Observations);
        if (durable) Assert.Null(tools.GetStepForTest(1).Completion);
        Assert.True(tools.Closed);
        Assert.Equal(1, client.Calls);
        Assert.InRange(allocated, 0, 4_000_000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Round450_FiftyOneEditsStillGetCorrectiveObservation(bool durable)
    {
        var edits = new ApplyTextEditsAction { Edits = Enumerable.Range(0, 51).Select(_ => new TextEdit()).ToList() };
        var client = new QueueJsonClient([edits, new AbortAction { Message = "after correction" }]);
        var tools = new RecordingTools { DurableStepsEnabled = durable };
        var sut = new DeveloperAgent(client, LegacyFinishOptions(), tools);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RunSessionAsync(
            durable ? CreateDurableContext() : CreateContext(), Guid.NewGuid(),
            NullAgentRunProgressReporter.Instance, CancellationToken.None));
        Assert.Contains("after correction", error.Message);
        Assert.Empty(tools.Actions);
        Assert.Equal(2, client.Calls);
        Assert.True(tools.Closed);
        Assert.Empty(tools.Observations); // This fake records dispatched tools, not runner-generated observations.
        Assert.Contains("1..50", client.Prompts[1]);
        if (durable)
        {
            var completion = tools.GetCompletionForTest(1);
            Assert.Equal(JsonSerializer.Serialize<DeveloperAction>(edits), completion.ActionPayload);
            Assert.False(completion.ActionCounted);
            var observation = JsonSerializer.Deserialize<DeveloperObservation>(completion.ObservationPayload)!;
            Assert.False(observation.Success);
            Assert.Contains("1..50", observation.Summary);
        }
    }

    private static AgentOptions LegacyFinishOptions() => new()
    {
        RequireFreshDeveloperVerificationBeforeFinish = false
    };

    private static AgentOptions AuthenticatedFinishOptions() => new()
    {
        RequireAuthenticatedDeveloperVerificationBeforeFinish = true
    };

    private static void ConfigureAuthenticatedReceipts(
        RecordingTools tools,
        IDeveloperReceiptAuthenticator authenticator)
    {
        tools.CommandVerificationReceiptFactory = (session, actionType, operation, command) =>
            DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
                actionType,
                session.DurableIdentitySha256!,
                operation,
                command,
                session.ExpectedWorkspaceSnapshotSha256!,
                authenticator);
        tools.PatchVerificationReceiptFactory = (session, operation, changes) =>
            DeveloperPatchVerificationReceiptProtocol.CreateAuthenticated(
                session.DurableIdentitySha256!,
                operation,
                changes,
                session.ExpectedWorkspaceSnapshotSha256!,
                authenticator);
    }


    private static DeveloperContext CreateContext()
    {
        var step = new TaskStep
        {
            Id = "step",
            Title = "fix calculator",
            Description = "make the change",
            RequiredRole = "Developer",
            AllowedPaths = ["src/**"],
            TargetFiles = ["src/Calculator.cs"],
            AcceptanceCriteria = ["tests pass"]
        };
        var plan = new TaskPlan { Goal = "fix", Steps = [step] };
        return new DeveloperContext(step, plan, new ProjectIndex { ProjectPath = Path.GetTempPath() }, null, null);
    }

    private static DeveloperContext CreateDurableContext(Guid? conversationId = null)
    {
        var context = CreateContext();
        return context with
        {
            ConversationId = conversationId,
            CommandWorkspace = new DeveloperCommandWorkspaceContext(
                "developer-session/fixed",
                Guid.Parse("7d03bced-f771-4af7-a31d-a34e76b11775"),
                Guid.Parse("bcd12e3c-b9a7-432f-adc4-a7074e3f517d"))
        };
    }

    private sealed class ProviderUnavailableReceiptAuthenticator : IDeveloperReceiptAuthenticator
    {
        public bool CanSign => throw new DeveloperReceiptAuthenticationProviderUnavailableException();

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            new(DeveloperReceiptAuthenticationRuntimeCondition.Unavailable);

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject) =>
            throw new NotSupportedException();

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => false;
    }

    private sealed class QueueJsonClient(IEnumerable<DeveloperAction> actions) : IAgentJsonClient
    {
        private readonly Queue<DeveloperAction> _actions = new(actions);
        public int Calls { get; private set; }
        public List<string> Prompts { get; } = [];

        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Calls++;
            Prompts.Add(userPrompt);
            Assert.Equal(typeof(DeveloperAction), typeof(T));
            return Task.FromResult((T)(object)_actions.Dequeue());
        }
    }

    private sealed class ScriptedJsonClient(IEnumerable<object> results) : IAgentJsonClient
    {
        private readonly Queue<object> _results = new(results);
        public List<string> Prompts { get; } = [];

        public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Prompts.Add(userPrompt);
            var result = _results.Dequeue();
            if (result is Exception exception) throw exception;
            Assert.Equal(typeof(DeveloperAction), typeof(T));
            return Task.FromResult((T)result);
        }
    }

    private sealed class RecordingTools : IDeveloperToolExecutor
    {
        private const string DefaultWorkspaceSnapshot =
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string V5FinishPolicyMarker =
            "DeveloperFinishVerificationPolicy=workspace-snapshot-coherent-command-and-patch-receipts/v5";
        private const string V4FinishPolicyMarker =
            "DeveloperFinishVerificationPolicy=bound-command-and-patch-receipts-after-latest-mutation/v4";
        public List<DeveloperAction> Actions { get; } = [];
        public List<DeveloperObservation> Observations { get; } = [];
        public List<(DeveloperAction Action, DurableOperationContext? Operation)> CommandOperations { get; } = [];
        public List<string> AbortReasons { get; } = [];
        public bool Closed { get; private set; }
        public int BuildFailuresRemaining { get; set; }
        public int TestFailuresRemaining { get; set; }
        public int CommandReceiptsOmittedRemaining { get; set; }
        public int CommandVerificationReceiptsOmittedRemaining { get; set; }
        public int PatchVerificationReceiptsOmittedRemaining { get; set; }
        public int InvalidSuccessfulCommandReceiptsRemaining { get; set; }
        public int BlankExecutableCommandReceiptsRemaining { get; set; }
        public Func<DeveloperToolSession, string, DurableOperationContext, CommandResult, DeveloperCommandVerificationReceipt>?
            CommandVerificationReceiptFactory
        { get; set; }
        public Func<DeveloperToolSession, DurableOperationContext, IReadOnlyCollection<FilePatch>, DeveloperPatchVerificationReceipt>?
            PatchVerificationReceiptFactory
        { get; set; }
        public int MissingUpdateFailuresRemaining { get; set; }
        public int NoInformationActionsRemaining { get; set; }
        public Exception? ExecuteException { get; set; }
        public Exception? AbortException { get; set; }
        public Exception? CloseException { get; set; }
        public bool DurableStepsEnabled { get; set; }
        public bool UseFrozenV4FinishPolicy { get; set; }
        public string WorkspaceSnapshotOnOpen { get; set; } = DefaultWorkspaceSnapshot;
        public Func<DeveloperToolSession, DeveloperAction, string?>? WorkspaceSnapshotFactory { get; set; }
        public int CompleteStepFailuresRemaining { get; set; }
        public CodePatch? RecoveredPatch { get; set; }
        public int LoadStepsCalls { get; private set; }
        private readonly SortedDictionary<int, DeveloperSessionStepSnapshot> _steps = [];

        public Task<DeveloperToolSession> OpenAsync(DeveloperContext context, CancellationToken cancellationToken)
        {
            var workspace = DurableStepsEnabled ? context.CommandWorkspace : null;
            var identity = workspace is null
                ? null
                : DeveloperToolSessionContractProtocol.CreateIdentitySha256(
                    workspace.WorkspaceId,
                    workspace.WorkspaceGeneration,
                    DeveloperToolSessionContractProtocol.Current);
            return Task.FromResult(new DeveloperToolSession
            {
                Context = context,
                SourcePath = context.ProjectIndex.ProjectPath,
                WorkingPath = context.ProjectIndex.ProjectPath,
                DurableStepJournalManaged = DurableStepsEnabled,
                DurableSessionId = workspace?.WorkspaceId,
                DurableSessionGeneration = workspace?.WorkspaceGeneration,
                DurableIdentitySha256 = identity,
                ExpectedWorkspaceSnapshotSha256 = identity is null ? null : WorkspaceSnapshotOnOpen,
                OwnsPhysicalWorkspace = RecoveredPatch is null,
                RecoveredPatch = RecoveredPatch
            });
        }

        public Task<IReadOnlyList<DeveloperSessionStepSnapshot>> LoadStepsAsync(
            DeveloperToolSession session,
            CancellationToken cancellationToken)
        {
            LoadStepsCalls++;
            return Task.FromResult<IReadOnlyList<DeveloperSessionStepSnapshot>>(_steps.Values.ToArray());
        }

        public Task<DeveloperSessionStepSnapshot> PrepareStepAsync(
            DeveloperToolSession session,
            DeveloperSessionStepDefinition definition,
            CancellationToken cancellationToken)
        {
            if (UseFrozenV4FinishPolicy)
            {
                var prompt = definition.PromptPayload.Replace(
                    V5FinishPolicyMarker,
                    V4FinishPolicyMarker,
                    StringComparison.Ordinal);
                definition = definition with
                {
                    PromptPayload = prompt,
                    PromptHash = DeveloperSessionStepPayloadLimits.ComputeSha256(prompt)
                };
            }

            if (_steps.TryGetValue(definition.RoundNo, out var existing))
            {
                Assert.Equal(definition, existing.Definition);
                return Task.FromResult(existing);
            }
            var now = DateTimeOffset.UtcNow;
            var prepared = new DeveloperSessionStepSnapshot
            {
                Definition = definition,
                State = DeveloperSessionStepState.Prepared,
                LastLeaseOwner = "test",
                LastFencingToken = 1,
                CreatedAt = now,
                UpdatedAt = now
            };
            _steps.Add(definition.RoundNo, prepared);
            return Task.FromResult(prepared);
        }

        public Task<DeveloperSessionStepSnapshot> CompleteStepAsync(
            DeveloperToolSession session,
            DeveloperSessionStepCompletion completion,
            CancellationToken cancellationToken)
        {
            if (CompleteStepFailuresRemaining-- > 0)
                throw new DeveloperSessionStepException("step store unavailable");
            var existing = _steps[completion.RoundNo];
            if (existing.State == DeveloperSessionStepState.Completed)
            {
                Assert.Equal(completion, existing.Completion);
                return Task.FromResult(existing);
            }
            var now = DateTimeOffset.UtcNow;
            var completed = existing with
            {
                State = DeveloperSessionStepState.Completed,
                Completion = completion,
                UpdatedAt = now,
                CompletedAt = now
            };
            _steps[completion.RoundNo] = completed;
            return Task.FromResult(completed);
        }

        public DeveloperSessionStepCompletion GetCompletionForTest(int roundNo) =>
            _steps[roundNo].Completion ?? throw new InvalidOperationException("Test step is not completed.");

        public DeveloperSessionStepSnapshot GetStepForTest(int roundNo) => _steps[roundNo];

        public void RewriteDefinitionForTest(
            int roundNo,
            Func<DeveloperSessionStepDefinition, DeveloperSessionStepDefinition> rewrite)
        {
            var snapshot = _steps[roundNo];
            _steps[roundNo] = snapshot with { Definition = rewrite(snapshot.Definition) };
        }

        public void RewriteCompletionForTest(
            int roundNo,
            Func<DeveloperSessionStepCompletion, DeveloperSessionStepCompletion> rewrite)
        {
            var snapshot = _steps[roundNo];
            var completion = snapshot.Completion ?? throw new InvalidOperationException("Test step is not completed.");
            _steps[roundNo] = snapshot with { Completion = rewrite(completion) };
        }

        public Task<DeveloperObservation> ExecuteAsync(DeveloperToolSession session, DeveloperAction action, CancellationToken cancellationToken) =>
            ExecuteCoreAsync(session, action, null);

        public Task<DeveloperObservation> ExecuteAsync(
            DeveloperToolSession session,
            DeveloperAction action,
            DurableOperationContext? commandOperation,
            CancellationToken cancellationToken) =>
            ExecuteCoreAsync(session, action, commandOperation);

        private Task<DeveloperObservation> ExecuteCoreAsync(
            DeveloperToolSession session,
            DeveloperAction action,
            DurableOperationContext? commandOperation)
        {
            Actions.Add(action);
            CommandOperations.Add((action, commandOperation));
            if (ExecuteException is not null) throw ExecuteException;
            if (action is ApplyTextEditsAction missing &&
                missing.Edits.Any(edit => edit.Operation == PatchOperation.Update) &&
                MissingUpdateFailuresRemaining-- > 0)
                throw new FileNotFoundException("编辑文件不存在。", missing.Edits[0].FilePath);
            if (action is ApplyTextEditsAction applied)
            {
                foreach (var editAction in applied.Edits)
                {
                    var filePath = editAction.FilePath.Replace('\\', '/');
                    session.Changes[filePath] = new FilePatch
                    {
                        FilePath = filePath,
                        Operation = editAction.Operation,
                        OriginalContentHash = editAction.ExpectedFileHash,
                        OriginalContent = editAction.Operation == PatchOperation.Create ? null : "baseline",
                        NewContent = editAction.Operation == PatchOperation.Delete
                            ? null
                            : editAction.Replacement ?? "changed",
                        UnifiedDiff = $"diff --git a/{filePath} b/{filePath}\n",
                        Reason = editAction.Reason
                    };
                }
            }
            var edits = action is ApplyTextEditsAction edit
                ? edit.Edits.Select(x => new TextEditResult { FilePath = x.FilePath, Operation = x.Operation }).ToList()
                : [];
            var actionSnapshot = WorkspaceSnapshotFactory?.Invoke(session, action);
            if (!string.IsNullOrWhiteSpace(actionSnapshot))
                session.ExpectedWorkspaceSnapshotSha256 = actionSnapshot;
            var success = action is not GetDiffAction || session.Changes.Count > 0;
            if (action is BuildAction && BuildFailuresRemaining-- > 0) success = false;
            if (action is TestAction && TestFailuresRemaining-- > 0) success = false;
            CommandResult? command = null;
            if (action is BuildAction or TestAction)
            {
                if (CommandReceiptsOmittedRemaining > 0)
                    CommandReceiptsOmittedRemaining--;
                else
                {
                    var invalidSuccessfulReceipt = InvalidSuccessfulCommandReceiptsRemaining > 0;
                    if (invalidSuccessfulReceipt)
                        InvalidSuccessfulCommandReceiptsRemaining--;
                    var blankExecutable = BlankExecutableCommandReceiptsRemaining > 0;
                    if (blankExecutable)
                        BlankExecutableCommandReceiptsRemaining--;
                    command = new CommandResult
                    {
                        Status = success ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed,
                        FileName = blankExecutable ? string.Empty : "dotnet",
                        Arguments = action is BuildAction ? "build" : "test",
                        ExitCode = invalidSuccessfulReceipt ? 1 : success ? 0 : 1
                    };
                }
            }
            DeveloperCommandVerificationReceipt? commandVerification = null;
            if (success && action is (BuildAction or TestAction) &&
                command is not null &&
                commandOperation is not null &&
                !string.IsNullOrWhiteSpace(session.DurableIdentitySha256))
            {
                if (CommandVerificationReceiptsOmittedRemaining > 0)
                {
                    CommandVerificationReceiptsOmittedRemaining--;
                }
                else
                {
                    var actionType = action is BuildAction ? "build" : "test";
                    var operation = commandOperation.ForAction(actionType);
                    commandVerification = CommandVerificationReceiptFactory is null
                        ? DeveloperCommandVerificationReceiptProtocol.Create(
                            actionType,
                            session.DurableIdentitySha256,
                            operation,
                            command,
                            session.ExpectedWorkspaceSnapshotSha256!)
                        : CommandVerificationReceiptFactory(
                            session,
                            actionType,
                            operation,
                            command);
                }
            }
            DeveloperPatchVerificationReceipt? patchVerification = null;
            if (action is GetDiffAction &&
                commandOperation is not null &&
                !string.IsNullOrWhiteSpace(session.DurableIdentitySha256))
            {
                if (PatchVerificationReceiptsOmittedRemaining > 0)
                {
                    PatchVerificationReceiptsOmittedRemaining--;
                }
                else
                {
                    var operation = commandOperation.ForAction("getdiff");
                    var changes = session.Changes.Values.ToArray();
                    patchVerification = PatchVerificationReceiptFactory is null
                        ? DeveloperPatchVerificationReceiptProtocol.Create(
                            session.DurableIdentitySha256,
                            operation,
                            changes,
                            session.ExpectedWorkspaceSnapshotSha256!)
                        : PatchVerificationReceiptFactory(session, operation, changes);
                }
            }
            var observation = new DeveloperObservation
            {
                ActionType = action.GetType().Name.Replace("Action", string.Empty),
                Success = success,
                ProducedNewInformation = NoInformationActionsRemaining-- <= 0,
                Summary = success ? "ok" : "build failed",
                Files = action is GetDiffAction
                    ? session.Changes.Keys.OrderBy(path => path, StringComparer.Ordinal).ToList()
                    : [],
                Edits = edits,
                Command = command,
                CommandVerification = commandVerification,
                PatchVerification = patchVerification
            };
            Observations.Add(observation);
            return Task.FromResult(observation);
        }

        public Task<CodePatch> CreatePatchAsync(DeveloperToolSession session, string summary, CancellationToken cancellationToken) =>
            Task.FromResult(new CodePatch
            {
                WorkItemId = session.Context.WorkItem.Id,
                Summary = summary,
                Changes = session.Changes.Values.OrderBy(change => change.FilePath, StringComparer.Ordinal).ToList()
            });

        public Task MarkAbortedAsync(
            DeveloperToolSession session,
            string reasonCode,
            CancellationToken cancellationToken)
        {
            AbortReasons.Add(reasonCode);
            if (AbortException is not null) throw AbortException;
            return Task.CompletedTask;
        }

        public Task CloseAsync(DeveloperToolSession session, CancellationToken cancellationToken)
        {
            Closed = true;
            if (CloseException is not null) throw CloseException;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowOnCycleProgressReporter : IAgentRunProgressReporter
    {
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken)
        {
            if (progress.EventType == "developer.action-cycle-detected")
                throw new IOException("simulated crash after durable step completion");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingProgressReporter : IAgentRunProgressReporter
    {
        public List<AgentRunProgress> Events { get; } = [];
        public ValueTask ReportAsync(AgentRunProgress progress, CancellationToken cancellationToken) { Events.Add(progress); return ValueTask.CompletedTask; }
    }
}
