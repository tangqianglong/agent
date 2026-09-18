using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class DeveloperSessionRunnerTests
{
    [Theory]
    [InlineData("build", false)]
    [InlineData("test", false)]
    [InlineData("build", true)]
    [InlineData("test", true)]
    public async Task RunSession_V6RepairTakeoverRequiresFreshSuccessfulReceipts(
        string failedAction,
        bool injectReceiptOnFailedCommand)
    {
        // Tool commands, workspace snapshots and provider interruption are simulated;
        // the Developer state machine, durable payloads and ECDSA verifier are real.
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("repair-takeover");
        using var authenticator = fixture.CreateAuthenticator(
            key,
            bundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var initialSnapshot = new string('b', 64);
        var repairedSnapshot = new string('c', 64);
        const string brokenCode = "return a - b;";
        const string repairedCode = "return a + b;";
        var tools = new RecordingTools
        {
            DurableStepsEnabled = true,
            BuildFailuresRemaining = failedAction == "build" ? 1 : 0,
            TestFailuresRemaining = failedAction == "test" ? 1 : 0,
            WorkspaceSnapshotFactory = (_, action) => action is ApplyTextEditsAction edits
                ? edits.Edits.Single().Replacement == brokenCode ? initialSnapshot : repairedSnapshot
                : null
        };
        ConfigureAuthenticatedReceipts(tools, authenticator);
        var context = CreateDurableContext();
        var runId = Guid.NewGuid();
        var options = AuthenticatedFinishOptions();
        options.MaxDeveloperToolRounds = 20;
        options.MaxDeveloperLlmCalls = 20;
        var firstClient = new ScriptedJsonClient([
            new SearchTextAction { Query = "Calculator" },
            new ReadFileAction { FilePath = "src/Calculator.cs" },
            Edit("return 0;", brokenCode, "HASH"),
            new BuildAction(),
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "must reject failed verification" },
            Edit(brokenCode, repairedCode, "HASH2"),
            new FinishAction { Summary = "must reject pre-repair verification" },
            new BuildAction(),
            new IOException("simulated provider interruption")
        ]);
        var first = new DeveloperAgent(
            firstClient, options, tools, conversationMemory: null, promptMemoryGate: null, authenticator);

        var interrupted = await Assert.ThrowsAsync<IOException>(() => first.RunSessionAsync(
            context, runId, NullAgentRunProgressReporter.Instance, CancellationToken.None));

        Assert.Equal("simulated provider interruption", interrupted.Message);
        Assert.True(tools.Closed);
        Assert.Equal(11, firstClient.Prompts.Count);
        Assert.Equal(DeveloperSessionStepState.Prepared, tools.GetStepForTest(11).State);
        Assert.False(ReadObservation(7).Success);
        Assert.False(ReadObservation(9).Success);
        var failedRound = failedAction == "build" ? 4 : 5;
        var failedObservation = ReadObservation(failedRound);
        Assert.False(failedObservation.Success);
        Assert.Equal(CommandExecutionStatus.Failed, failedObservation.Command?.Status);
        Assert.Equal(1, failedObservation.Command?.ExitCode);
        // Failed commands retain diagnostic results, not success-verification receipts.
        Assert.Null(failedObservation.CommandVerification);
        var commandCountBeforeRecovery = tools.Actions.Count(action => action is BuildAction or TestAction);
        var mutationsBeforeRecovery = tools.Actions.OfType<ApplyTextEditsAction>().Count();
        var replayClient = new ScriptedJsonClient([
            new FinishAction { Summary = "must reject missing repaired test and diff" },
            new TestAction(),
            new GetDiffAction(),
            new FinishAction { Summary = "repaired, verified and recovered" }
        ]);
        var replay = new DeveloperAgent(
            replayClient, options, tools, conversationMemory: null, promptMemoryGate: null, authenticator);

        if (injectReceiptOnFailedCommand)
        {
            var workspace = context.CommandWorkspace!;
            var identity = DeveloperToolSessionContractProtocol.CreateIdentitySha256(
                workspace.WorkspaceId, workspace.WorkspaceGeneration, DeveloperToolSessionContractProtocol.Current);
            var operation = tools.CommandOperations.First(item => failedAction == "build"
                ? item.Action is BuildAction : item.Action is TestAction).Operation!;
            // Even a correctly signed receipt for a failed command is invalid journal evidence.
            failedObservation.CommandVerification = DeveloperCommandVerificationReceiptProtocol.CreateAuthenticated(
                failedAction, identity, operation.ForAction(failedAction), failedObservation.Command!,
                initialSnapshot, authenticator);
            tools.RewriteCompletionForTest(failedRound, completion =>
            {
                var payload = JsonSerializer.Serialize(failedObservation);
                return completion with
                {
                    ObservationPayload = payload,
                    ObservationHash = DeveloperSessionStepPayloadLimits.ComputeSha256(payload)
                };
            });

            await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() => replay.RunSessionAsync(
                context, runId, NullAgentRunProgressReporter.Instance, CancellationToken.None));

            Assert.Empty(replayClient.Prompts);
            Assert.Equal(mutationsBeforeRecovery, tools.Actions.OfType<ApplyTextEditsAction>().Count());
            Assert.Equal(commandCountBeforeRecovery, tools.Actions.Count(action => action is BuildAction or TestAction));
            Assert.True(tools.Closed);
            return;
        }

        var patch = await replay.RunSessionAsync(
            context, runId, NullAgentRunProgressReporter.Instance, CancellationToken.None);

        Assert.Equal("repaired, verified and recovered", patch.Summary);
        var change = Assert.Single(patch.Changes);
        Assert.Equal("src/Calculator.cs", change.FilePath);
        Assert.Equal(repairedCode, change.NewContent);
        Assert.Equal(4, replayClient.Prompts.Count);
        Assert.False(ReadObservation(11).Success);
        Assert.Equal(commandCountBeforeRecovery + 1, tools.Actions.Count(action => action is BuildAction or TestAction));
        Assert.Equal(2, tools.Actions.OfType<BuildAction>().Count());
        Assert.Equal(2, tools.Actions.OfType<TestAction>().Count());
        Assert.Equal(2, tools.Actions.OfType<GetDiffAction>().Count());
        Assert.Equal(mutationsBeforeRecovery + 2, tools.Actions.OfType<ApplyTextEditsAction>().Count());
        Assert.True(tools.Closed);
        foreach (var round in new[] { 10, 12 })
        {
            var observation = ReadObservation(round);
            Assert.True(observation.Success);
            Assert.Equal(CommandExecutionStatus.Succeeded, observation.Command?.Status);
            Assert.Equal(0, observation.Command?.ExitCode);
            Assert.Equal(DeveloperCommandVerificationReceiptProtocol.AuthenticatedSchemaVersion,
                observation.CommandVerification?.SchemaVersion);
            Assert.Equal(repairedSnapshot, observation.CommandVerification?.WorkspaceSnapshotSha256);
        }
        var diff = ReadObservation(13);
        Assert.Equal(DeveloperPatchVerificationReceiptProtocol.AuthenticatedSchemaVersion,
            diff.PatchVerification?.SchemaVersion);
        Assert.Equal(repairedSnapshot, diff.PatchVerification?.WorkspaceSnapshotSha256);
        Assert.True(ReadObservation(14).Success);

        DeveloperObservation ReadObservation(int round) => JsonSerializer.Deserialize<DeveloperObservation>(
            tools.GetCompletionForTest(round).ObservationPayload)!;

        static ApplyTextEditsAction Edit(string oldText, string replacement, string hash) => new()
        {
            Edits = [new TextEdit
            {
                FilePath = "src/Calculator.cs", Operation = PatchOperation.Update,
                ExpectedFileHash = hash, OldText = oldText, Replacement = replacement
            }]
        };
    }
}
