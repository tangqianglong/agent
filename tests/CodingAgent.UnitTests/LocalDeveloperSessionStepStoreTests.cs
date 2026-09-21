using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

public sealed class LocalDeveloperSessionStepStoreTests
{
    [Fact]
    public async Task PrepareCompleteAndLoad_AreContiguousAndIdempotent()
    {
        var test = await CreateMaterializedAsync();
        var definition = CreateStep(test.Identity, 1, "prompt-1");
        var prepared = await test.Store.PrepareStepAsync(test.Identity.Lease, definition);
        var duplicatePrepared = await test.Store.PrepareStepAsync(test.Identity.Lease, definition);
        var completion = CreateCompletion(test.Identity, 1, nameof(ReadFileAction), true, readFiles: 1);
        var completed = await test.Store.CompleteStepAsync(test.Identity.Lease, completion);
        var duplicateCompleted = await test.Store.CompleteStepAsync(test.Identity.Lease, completion);
        var loaded = await test.Store.GetStepsAsync(
            test.Identity.Lease,
            test.Identity.Definition.SessionId,
            test.Identity.Definition.SessionGeneration);

        Assert.Equal(DeveloperSessionStepState.Prepared, prepared.State);
        Assert.Equal(prepared.Definition, duplicatePrepared.Definition);
        Assert.Equal(DeveloperSessionStepState.Completed, completed.State);
        Assert.Equal(completion, duplicateCompleted.Completion);
        var step = Assert.Single(loaded);
        Assert.Equal(completion, step.Completion);
    }

    [Fact]
    public async Task Prepare_RejectsGapsAndConflictingReplay()
    {
        var test = await CreateMaterializedAsync();
        var first = CreateStep(test.Identity, 1, "prompt-1");
        await test.Store.PrepareStepAsync(test.Identity.Lease, first);

        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            test.Store.PrepareStepAsync(test.Identity.Lease, first with { PromptPayload = "changed" }));
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            test.Store.PrepareStepAsync(test.Identity.Lease, CreateStep(test.Identity, 2, "prompt-2")));
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            test.Store.PrepareStepAsync(test.Identity.Lease, CreateStep(test.Identity, 3, "prompt-3")));
    }

    [Fact]
    public async Task Complete_AcceptsUncountedGetDiffWithoutBudgetDelta()
    {
        var test = await CreateMaterializedAsync();
        await test.Store.PrepareStepAsync(test.Identity.Lease, CreateStep(test.Identity, 1, "prompt-1"));
        var completion = CreateCompletion(test.Identity, 1, nameof(GetDiffAction), actionCounted: false);

        var completed = await test.Store.CompleteStepAsync(test.Identity.Lease, completion);

        Assert.Equal(completion, completed.Completion);
        Assert.False(completed.Completion!.ActionCounted);
    }

    [Fact]
    public async Task Complete_RejectsCounterDriftAndConflictingReplay()
    {
        var test = await CreateMaterializedAsync();
        await test.Store.PrepareStepAsync(test.Identity.Lease, CreateStep(test.Identity, 1, "prompt-1"));
        var completion = CreateCompletion(test.Identity, 1, nameof(ReadFileAction), true, readFiles: 1);
        await test.Store.CompleteStepAsync(test.Identity.Lease, completion);

        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            test.Store.CompleteStepAsync(test.Identity.Lease, completion with { ReadFiles = 0 }));

        await test.Store.PrepareStepAsync(test.Identity.Lease, CreateStep(test.Identity, 2, "prompt-2"));
        var drifted = CreateCompletion(test.Identity, 2, nameof(BuildAction), true, readFiles: 1, builds: 0);
        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            test.Store.CompleteStepAsync(test.Identity.Lease, drifted));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task DurableText_RejectsMalformedUtf16BeforeJournalMutation(int field)
    {
        var test = await CreateMaterializedAsync();
        var malformed = new string((char)0xd800, 1);
        var replacementHash = DeveloperSessionStepPayloadLimits.ComputeSha256("\uFFFD");

        if (field == 0)
        {
            var malformedStep = CreateStep(test.Identity, 1, malformed) with
            {
                PromptHash = replacementHash
            };
            await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
                test.Store.PrepareStepAsync(test.Identity.Lease, malformedStep));
            Assert.Empty(await test.Store.GetStepsAsync(
                test.Identity.Lease,
                test.Identity.Definition.SessionId,
                test.Identity.Definition.SessionGeneration));
            return;
        }

        await test.Store.PrepareStepAsync(test.Identity.Lease, CreateStep(test.Identity, 1, "prompt"));
        var completion = CreateCompletion(
            test.Identity,
            1,
            nameof(GetDiffAction),
            actionCounted: false);
        completion = field switch
        {
            1 => completion with { ActionType = malformed },
            2 => completion with { ActionPayload = malformed, ActionHash = replacementHash },
            3 => completion with { ObservationPayload = malformed, ObservationHash = replacementHash },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        await Assert.ThrowsAsync<DeveloperSessionStepIntegrityException>(() =>
            test.Store.CompleteStepAsync(test.Identity.Lease, completion));
        var prepared = Assert.Single(await test.Store.GetStepsAsync(
            test.Identity.Lease,
            test.Identity.Definition.SessionId,
            test.Identity.Definition.SessionGeneration));
        Assert.Equal(DeveloperSessionStepState.Prepared, prepared.State);
        Assert.Null(prepared.Completion);
    }

    [Fact]
    public async Task DurableText_AcceptsReplacementCharacterAndValidSurrogatePairs()
    {
        var test = await CreateMaterializedAsync();
        var validText = "replacement-\uFFFD-astral-\U0001F600";
        await test.Store.PrepareStepAsync(
            test.Identity.Lease,
            CreateStep(test.Identity, 1, validText));
        var completion = CreateCompletion(
            test.Identity,
            1,
            "action-\U0001F600",
            actionCounted: false) with
        {
            ActionPayload = validText,
            ActionHash = DeveloperSessionStepPayloadLimits.ComputeSha256(validText),
            ObservationPayload = validText,
            ObservationHash = DeveloperSessionStepPayloadLimits.ComputeSha256(validText)
        };

        var accepted = await test.Store.CompleteStepAsync(test.Identity.Lease, completion);

        Assert.Equal(completion, accepted.Completion);
    }

    [Theory]
    [InlineData(0xd800)]
    [InlineData(0xdc00)]
    public void DurableTextValidator_RejectsLoneSurrogates(int codeUnit)
    {
        var malformed = new string((char)codeUnit, 1);

        Assert.Throws<DeveloperSessionStepIntegrityException>(() =>
            DeveloperSessionStepPayloadLimits.ValidateWellFormedUtf16(malformed, "payload"));
    }

    [Fact]
    public async Task Takeover_AllowsHigherFenceAndRejectsStaleOwner()
    {
        var test = await CreateMaterializedAsync();
        await test.Store.PrepareStepAsync(test.Identity.Lease, CreateStep(test.Identity, 1, "prompt-1"));
        var takeover = test.Identity.Lease with { LeaseOwner = "worker-b", FencingToken = 12 };
        await test.Store.GetOrCreateAsync(takeover, test.Identity.Definition);
        await test.Store.MarkMaterializedAsync(
            takeover,
            test.Identity.Definition.SessionId,
            test.Identity.Definition.SessionGeneration);

        var loaded = await test.Store.GetStepsAsync(
            takeover,
            test.Identity.Definition.SessionId,
            test.Identity.Definition.SessionGeneration);
        Assert.Single(loaded);

        await Assert.ThrowsAsync<DeveloperSessionCheckpointConcurrencyException>(() =>
            test.Store.GetStepsAsync(
                test.Identity.Lease,
                test.Identity.Definition.SessionId,
                test.Identity.Definition.SessionGeneration));
    }

    [Fact]
    public async Task TerminalCheckpoint_RejectsFurtherStepAccess()
    {
        var test = await CreateMaterializedAsync();
        await test.Store.MarkAbortedAsync(
            test.Identity.Lease,
            test.Identity.Definition.SessionId,
            test.Identity.Definition.SessionGeneration,
            "agent-abort");

        await Assert.ThrowsAsync<DeveloperSessionStepException>(() =>
            test.Store.GetStepsAsync(
                test.Identity.Lease,
                test.Identity.Definition.SessionId,
                test.Identity.Definition.SessionGeneration));
        await Assert.ThrowsAsync<DeveloperSessionStepException>(() =>
            test.Store.PrepareStepAsync(test.Identity.Lease, CreateStep(test.Identity, 1, "prompt")));
    }

    private static async Task<TestStore> CreateMaterializedAsync()
    {
        var identity = CreateIdentity();
        var store = new LocalDeveloperSessionCheckpointStore();
        await store.GetOrCreateAsync(identity.Lease, identity.Definition);
        await store.MarkMaterializedAsync(
            identity.Lease,
            identity.Definition.SessionId,
            identity.Definition.SessionGeneration);
        return new TestStore(store, identity);
    }

    private static DeveloperSessionStepDefinition CreateStep(TestIdentity identity, int round, string prompt) => new()
    {
        SessionId = identity.Definition.SessionId,
        SessionGeneration = identity.Definition.SessionGeneration,
        RoundNo = round,
        SchemaVersion = DeveloperSessionStepPayloadLimits.CurrentSchemaVersion,
        PromptPayload = prompt,
        PromptHash = DeveloperSessionStepPayloadLimits.ComputeSha256(prompt)
    };

    private static DeveloperSessionStepCompletion CreateCompletion(
        TestIdentity identity,
        int round,
        string actionType,
        bool actionCounted,
        int readFiles = 0,
        int searches = 0,
        int writes = 0,
        int builds = 0,
        int tests = 0,
        int teamMessages = 0,
        int repeated = 0,
        int noProgress = 0)
    {
        var action = $"{{\"round\":{round},\"action\":\"{actionType}\"}}";
        var observation = $"{{\"round\":{round},\"success\":true}}";
        return new DeveloperSessionStepCompletion
        {
            SessionId = identity.Definition.SessionId,
            SessionGeneration = identity.Definition.SessionGeneration,
            RoundNo = round,
            SchemaVersion = DeveloperSessionStepPayloadLimits.CurrentSchemaVersion,
            ActionType = actionType,
            ActionPayload = action,
            ActionHash = DeveloperSessionStepPayloadLimits.ComputeSha256(action),
            ObservationPayload = observation,
            ObservationHash = DeveloperSessionStepPayloadLimits.ComputeSha256(observation),
            ActionCounted = actionCounted,
            LlmCalls = round,
            ReadFiles = readFiles,
            Searches = searches,
            Writes = writes,
            Builds = builds,
            Tests = tests,
            TeamMessages = teamMessages,
            RepeatedActionCount = repeated,
            NoProgressCount = noProgress,
            DiffInspected = false,
            HasChanges = writes > 0
        };
    }

    private static TestIdentity CreateIdentity()
    {
        var jobId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var runAttemptId = Guid.NewGuid();
        return new TestIdentity(
            new AgentJournalExecutionLease(
                jobId,
                runId,
                runAttemptId,
                1,
                "worker-a",
                11,
                "worker/v1",
                "orchestrator/v1",
                8),
            new DeveloperSessionCheckpointDefinition
            {
                JobId = jobId,
                RunId = runId,
                RunAttemptId = runAttemptId,
                AttemptNo = 1,
                SessionId = Guid.NewGuid(),
                SessionGeneration = Guid.NewGuid(),
                ParentWorkspaceId = Guid.NewGuid(),
                ParentWorkspaceGeneration = Guid.NewGuid(),
                NodeKeyHash = new string('a', 64),
                ParentBaselineFingerprint = new string('b', 64),
                FingerprintSchemaVersion = 1,
                ToolSessionContract = DeveloperToolSessionContractProtocol.Current
            });
    }

    private sealed record TestStore(LocalDeveloperSessionCheckpointStore Store, TestIdentity Identity);
    private sealed record TestIdentity(
        AgentJournalExecutionLease Lease,
        DeveloperSessionCheckpointDefinition Definition);
}
