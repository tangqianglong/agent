using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.UnitTests.ActionJournal;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    [Theory]
    [InlineData("integer")]
    [InlineData("negative-integer")]
    [InlineData("zero-positive-exponent")]
    [InlineData("zero-negative-exponent")]
    [InlineData("positive-carry")]
    [InlineData("positive-borrow")]
    [InlineData("negative-carry")]
    [InlineData("negative-borrow")]
    public async Task Round453_LongCanonicalNumberPersistsAndRecoversWithoutRedispatch(string kind)
    {
        var rawNumber = CanonicalJsonNumberResourceTests.LongToken(kind, 20_000);
        var canonicalNumber = CanonicalJsonNumberResourceTests.LegacyNormalize(rawNumber);
        var raw = "{\"value\":" + rawNumber + "}";
        var expected = "{\"value\":" + canonicalNumber + "}";
        var store = new InMemoryLlmOperationStore();
        var chat = ScriptedChatCompletionService.Returning(raw);
        var initial = CreateFixture(store, chat);
        Round453NumericReply first;
        using (initial.LeaseAccessor.Push(initial.Lease))
            first = await initial.Client.CompleteAsync<Round453NumericReply>(
                TestOperation, AgentModelPurpose.Planning, SystemPrompt, UserPrompt, CancellationToken.None);
        Assert.Equal(canonicalNumber, first.Value.GetRawText());
        var snapshot = store.Current;
        Assert.Equal(LlmOperationStatus.Verified, snapshot.Status);
        Assert.Equal(expected, snapshot.ParsedResponse);
        Assert.Equal(Hash(expected), snapshot.ParsedResponseHash);
        Assert.Equal(1, chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordRawResponseCalls);
        Assert.Equal(1, store.VerifyCalls);
        Assert.Equal(0, store.RecordRejectedCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);

        var recoveryChat = ScriptedChatCompletionService.Returning("unused");
        var recovery = CreateFixture(store, recoveryChat, apiKey: string.Empty);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Round453NumericReply cached;
            using (recovery.LeaseAccessor.Push(recovery.Lease))
                cached = await recovery.Client.CompleteAsync<Round453NumericReply>(
                    TestOperation, AgentModelPurpose.Planning, SystemPrompt, UserPrompt, CancellationToken.None);
            Assert.Equal(canonicalNumber, cached.Value.GetRawText());
            Assert.Same(snapshot, store.Current);
        }
        Assert.Equal(0, recoveryChat.CallCount);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordRawResponseCalls);
        Assert.Equal(1, store.VerifyCalls);
        Assert.Equal(0, store.RecordRejectedCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
    }

    private sealed record Round453NumericReply(JsonElement Value);
}
