using System.Reflection;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    [Theory]
    [InlineData("ascii", -1)]
    [InlineData("ascii", 0)]
    [InlineData("cjk", -1)]
    [InlineData("cjk", 0)]
    [InlineData("html", -1)]
    [InlineData("html", 0)]
    [InlineData("html", 1)]
    [InlineData("supplementary", 1)]
    public async Task Round454_CanonicalBoundaryPreservesCheckpointAndRecovery(string kind, int offset)
    {
        var (value, expected) = Round451_CanonicalPayload(kind, DurableLlmPayloadLimits.MaximumParsedResponseCharacters + offset);
        // These fixture tokens contain no JSON delimiters or control characters. Keep actual
        // supplementary UTF16 in the raw reply; even the relaxed encoder escapes it.
        var raw = "{\"value\":\"" + value + "\"}";
        Assert.True(raw.Length <= DurableLlmPayloadLimits.MaximumRawResponseCharacters);
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning(raw), jsonRetryCount: 0, maxResponseCharacters: DurableLlmPayloadLimits.MaximumRawResponseCharacters);
        if (offset > 0)
        {
            await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));
            Assert.Equal(1, store.RecordRejectedCalls);
            Assert.Equal(0, store.VerifyCalls);
            var rejected = Assert.Single(store.Current.Dispatches);
            Assert.Equal(LlmDispatchStatus.Rejected, rejected.Status);
            Assert.Equal("local_response_limit", rejected.FailureClass);
            Assert.Equal("canonical_response_too_large", rejected.ErrorCode);
        }
        else
        {
            Assert.Equal(value, (await CompleteAsync(fixture)).Value);
            var snapshot = store.Current;
            Assert.Equal(expected, snapshot.ParsedResponse);
            Assert.Equal(Hash(expected), snapshot.ParsedResponseHash);
            var recovery = CreateFixture(store, ScriptedChatCompletionService.Returning("unused"), apiKey: string.Empty, jsonRetryCount: 0, maxResponseCharacters: DurableLlmPayloadLimits.MaximumRawResponseCharacters);
            for (var index = 0; index < 2; index++)
            {
                Assert.Equal(value, (await CompleteAsync(recovery)).Value);
                Assert.Same(snapshot, store.Current);
            }
            Assert.Equal(0, recovery.Provider.RouteCalls);
            Assert.Equal(0, recovery.Chat.CallCount);
            Assert.Equal(1, store.VerifyCalls);
            Assert.Equal(0, store.RecordRejectedCalls);
        }
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordRawResponseCalls);
        Assert.Equal(0, store.MarkManualRecoveryCalls);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal(raw, dispatch.RawResponse);
        Assert.Equal(Hash(raw), dispatch.RawResponseHash);
    }

    [Fact]
    public async Task Round454_ReplayExpansionRetainsJsonVerificationRejection()
    {
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("{\"value\":\"\"}"), jsonRetryCount: 0);
        using (fixture.LeaseAccessor.Push(fixture.Lease))
            await Assert.ThrowsAsync<DurableOperationException>(() => fixture.Client.CompleteAsync<Round454AmplifyingReply>(TestOperation, AgentModelPurpose.Planning, SystemPrompt, UserPrompt, CancellationToken.None));
        Assert.Equal(1, store.RecordRawResponseCalls);
        Assert.Equal(1, store.RecordRejectedCalls);
        Assert.Equal(0, store.VerifyCalls);
        var dispatch = Assert.Single(store.Current.Dispatches);
        Assert.Equal("local_json_verification", dispatch.FailureClass);
        Assert.Equal("json_validation_rejected", dispatch.ErrorCode);
        Assert.Equal(1, fixture.Chat.CallCount);
    }

    [Fact]
    public async Task Round454_VerifiedCacheExpansionFailsIntegrityWithoutWrites()
    {
        var (fixture, snapshot, _) = await Round451_CreateReaderAsync();
        var (_, canonical) = Round451_CanonicalPayload("html", 1_200_012);
        var input = snapshot with { ParsedResponse = canonical, ParsedResponseHash = Hash(canonical) };
        var read = typeof(SemanticKernelJsonClient).GetMethod("ReadVerifiedResponse", BindingFlags.NonPublic | BindingFlags.Instance)!
            .MakeGenericMethod(typeof(Round454AmplifyingReply)).CreateDelegate<Func<LlmOperationSnapshot, string, Round454AmplifyingReply>>(fixture.Client);
        for (var index = 0; index < 2; index++)
        {
            var error = Assert.Throws<DurableOperationIntegrityException>(() => read(input, TestOperation.ParserVersion));
            Assert.Contains("is not canonical under canonical-json/v1", error.Message, StringComparison.Ordinal);
            Assert.Same(snapshot, fixture.Store.Current);
            Round451_AssertNoDurableWrites(fixture);
        }
    }

    private sealed class Round454AmplifyingReply
    {
        private string _value = string.Empty;
        public string Value { get => _value; set => _value = value + new string('<', 200_000); }
    }
}
