using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task CompletionLimits_ResponseCapSurvivesCallerMutation(
        bool durable, bool inFlight, bool widen)
    {
        const string payload = "{\"value\":\"bounded-value\"}";
        var entered = NewSignal();
        var release = NewSignal();
        var chat = new ScriptedChatCompletionService(async _ =>
        {
            entered.TrySetResult();
            if (inFlight)
                await release.Task;
            return payload;
        });
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, chat, jsonRetryCount: 0,
            maxResponseCharacters: widen ? 16 : 128);
        if (!inFlight)
            fixture.Options.MaxResponseCharacters = widen ? 128 : 1;
        var operation = CompletionLimits_InvokeAsync(fixture, durable);
        try
        {
            if (inFlight)
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.Options.MaxResponseCharacters = widen ? 128 : 1;
            }
        }
        finally
        {
            release.TrySetResult();
        }

        if (widen)
        {
            if (durable)
            {
                await Assert.ThrowsAsync<DurableOperationException>(() => operation);
                Assert.Equal(1, store.RecordDefinitiveFailureWithUsageCalls);
                Assert.Equal(0, store.RecordRawResponseCalls);
                Assert.Equal(0, store.VerifyCalls);
            }
            else
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
                Assert.IsType<JsonException>(failure.InnerException);
            }
        }
        else
        {
            Assert.Equal("bounded-value", (await operation).Value);
            if (durable)
            {
                Assert.Equal("bounded-value", (await CompleteAsync(fixture)).Value);
                Assert.Equal(1, store.RecordRawResponseCalls);
                Assert.Equal(1, store.VerifyCalls);
            }
        }
        Assert.Equal(1, chat.CallCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CompletionLimits_TokenCapsRemainTheAdmittedValues(bool durable, bool invalidMutation)
    {
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"),
            jsonRetryCount: 0, maxInputTokensPerCall: 100, maxOutputTokensPerCall: 20);
        fixture.Options.MaxInputTokensPerCall = invalidMutation ? 0 : 200;
        fixture.Options.MaxOutputTokensPerCall = invalidMutation ? 0 : 40;

        Assert.Equal("ok", (await CompletionLimits_InvokeAsync(fixture, durable)).Value);
        Assert.Equal([20], fixture.Chat.MaxTokenRequests);
        if (durable)
        {
            var attempt = Assert.Single(store.AuthorizedAttempts);
            Assert.Equal(100, attempt.ReservedInputTokens);
            Assert.Equal(20, attempt.ReservedOutputTokens);
            Assert.Equal(120, attempt.ReservedTotalTokens);
            Assert.Equal(new LlmTokenUsage(5, 3, 8), store.LastRecordedUsage);
            Assert.Equal("ok", (await CompleteAsync(fixture)).Value);
        }
        Assert.Equal(1, fixture.Chat.CallCount);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.MaxResponseCharacters), 1)]
    [InlineData(nameof(OpenAIOptions.MaxResponseCharacters), 200)]
    [InlineData(nameof(OpenAIOptions.MaxInputTokensPerCall), 1)]
    [InlineData(nameof(OpenAIOptions.MaxInputTokensPerCall), 200)]
    [InlineData(nameof(OpenAIOptions.MaxOutputTokensPerCall), 1)]
    [InlineData(nameof(OpenAIOptions.MaxOutputTokensPerCall), 40)]
    [InlineData(nameof(OpenAIOptions.JsonRetryCount), 0)]
    [InlineData(nameof(OpenAIOptions.JsonRetryCount), 5)]
    public async Task CompletionLimits_DurableReplayRetainsAdmittedIdentity(string property, int value)
    {
        var store = new InMemoryLlmOperationStore();
        var fixture = CreateFixture(store, ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"),
            jsonRetryCount: 1, maxResponseCharacters: 128,
            maxInputTokensPerCall: 100, maxOutputTokensPerCall: 20);
        Assert.Equal("ok", (await CompleteAsync(fixture)).Value);
        var admitted = store.Current;
        CompletionLimits_Mutate(fixture.Options, property, value);

        Assert.Equal("ok", (await CompleteAsync(fixture)).Value);
        Assert.Equal(admitted.OperationId, store.Current.OperationId);
        Assert.Equal(admitted.InputHash, store.Current.InputHash);
        Assert.Equal(admitted.RouteFingerprint, store.Current.RouteFingerprint);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
        Assert.Equal(1, store.RecordRawResponseCalls);
        Assert.Equal(1, store.VerifyCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CompletionLimits_LegacyRetryCountIsFixedAtAdmission(bool inFlight, bool widen)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var chat = new ScriptedChatCompletionService(async _ =>
        {
            entered.TrySetResult();
            if (inFlight)
                await release.Task;
            return "not-json";
        }, _ => Task.FromResult("still-not-json"));
        var fixture = CreateFixture(new InMemoryLlmOperationStore(), chat, jsonRetryCount: widen ? 0 : 1);
        if (!inFlight)
            fixture.Options.JsonRetryCount = widen ? 1 : 0;
        var operation = CompletionLimits_InvokeAsync(fixture, durable: false);
        try
        {
            if (inFlight)
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.Options.JsonRetryCount = widen ? 1 : 0;
            }
        }
        finally
        {
            release.TrySetResult();
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
        Assert.IsAssignableFrom<JsonException>(failure.InnerException);
        Assert.Equal(widen ? 1 : 2, chat.CallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionLimits_UnchangedExactResponseBoundaryStillSucceeds(bool durable)
    {
        const string payload = "{\"value\":\"ok\"}";
        var fixture = CreateFixture(new InMemoryLlmOperationStore(), ScriptedChatCompletionService.Returning(payload),
            jsonRetryCount: 0, maxResponseCharacters: payload.Length);
        Assert.Equal("ok", (await CompletionLimits_InvokeAsync(fixture, durable)).Value);
        Assert.Equal(1, fixture.Chat.CallCount);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.JsonRetryCount), -1)]
    [InlineData(nameof(OpenAIOptions.JsonRetryCount), 6)]
    [InlineData(nameof(OpenAIOptions.MaxResponseCharacters), 0)]
    [InlineData(nameof(OpenAIOptions.MaxResponseCharacters), int.MaxValue)]
    [InlineData(nameof(OpenAIOptions.MaxInputTokensPerCall), 0)]
    [InlineData(nameof(OpenAIOptions.MaxInputTokensPerCall), int.MaxValue)]
    [InlineData(nameof(OpenAIOptions.MaxOutputTokensPerCall), 0)]
    [InlineData(nameof(OpenAIOptions.MaxOutputTokensPerCall), int.MaxValue)]
    public void CompletionLimits_InvalidInitialValuesStillFailClosed(string property, int value)
    {
        var chat = ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}");
        var failure = Assert.Throws<ArgumentOutOfRangeException>(() => CreateFixture(
            new InMemoryLlmOperationStore(), chat,
            jsonRetryCount: property == nameof(OpenAIOptions.JsonRetryCount) ? value : 0,
            maxResponseCharacters: property == nameof(OpenAIOptions.MaxResponseCharacters) ? value : 128,
            maxInputTokensPerCall: property == nameof(OpenAIOptions.MaxInputTokensPerCall) ? value : 100,
            maxOutputTokensPerCall: property == nameof(OpenAIOptions.MaxOutputTokensPerCall) ? value : 20));
        Assert.Equal(property, failure.ParamName);
        Assert.Equal(0, chat.CallCount);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.JsonRetryCount))]
    [InlineData(nameof(OpenAIOptions.MaxResponseCharacters))]
    [InlineData(nameof(OpenAIOptions.MaxInputTokensPerCall))]
    [InlineData(nameof(OpenAIOptions.MaxOutputTokensPerCall))]
    public async Task CompletionLimits_NewClientWithChangedPolicyStillRejectsReplayDrift(string property)
    {
        var store = new InMemoryLlmOperationStore();
        var first = CreateFixture(store, ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"),
            jsonRetryCount: 1, maxResponseCharacters: 128,
            maxInputTokensPerCall: 100, maxOutputTokensPerCall: 20);
        Assert.Equal("ok", (await CompleteAsync(first)).Value);
        var second = CreateFixture(store, ScriptedChatCompletionService.Returning("{\"value\":\"unused\"}"),
            jsonRetryCount: property == nameof(OpenAIOptions.JsonRetryCount) ? 2 : 1,
            maxResponseCharacters: property == nameof(OpenAIOptions.MaxResponseCharacters) ? 256 : 128,
            maxInputTokensPerCall: property == nameof(OpenAIOptions.MaxInputTokensPerCall) ? 200 : 100,
            maxOutputTokensPerCall: property == nameof(OpenAIOptions.MaxOutputTokensPerCall) ? 40 : 20);

        await Assert.ThrowsAsync<DurableOperationIntegrityException>(() => CompleteAsync(second));
        Assert.Equal(0, second.Chat.CallCount);
        Assert.Equal(1, store.AuthorizeCalls);
    }

    private static Task<TestReply> CompletionLimits_InvokeAsync(Fixture fixture, bool durable) =>
        durable ? CompleteAsync(fixture) : fixture.Client.CompleteAsync<TestReply>(
            SystemPrompt, UserPrompt, CancellationToken.None);

    private static void CompletionLimits_Mutate(OpenAIOptions options, string property, int value)
    {
        switch (property)
        {
            case nameof(OpenAIOptions.MaxResponseCharacters): options.MaxResponseCharacters = value; break;
            case nameof(OpenAIOptions.MaxInputTokensPerCall): options.MaxInputTokensPerCall = value; break;
            case nameof(OpenAIOptions.MaxOutputTokensPerCall): options.MaxOutputTokensPerCall = value; break;
            case nameof(OpenAIOptions.JsonRetryCount): options.JsonRetryCount = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(property));
        }
    }
}
