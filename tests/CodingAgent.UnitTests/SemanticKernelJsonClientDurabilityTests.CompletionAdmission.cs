using System.Net;
using System.Text.Json;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Agents;
using Microsoft.SemanticKernel;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    public static IEnumerable<object[]> CompletionAdmission_LimitMutations()
    {
        foreach (var (property, value) in new[]
        {
            (nameof(OpenAIOptions.JsonRetryCount), 2),
            (nameof(OpenAIOptions.MaxResponseCharacters), 256),
            (nameof(OpenAIOptions.MaxInputTokensPerCall), 200),
            (nameof(OpenAIOptions.MaxOutputTokensPerCall), 40)
        })
        {
            foreach (var transportCallback in new[] { false, true })
            {
                yield return [property, value, transportCallback];
                yield return [property, -1, transportCallback];
            }
        }
    }

    [Theory]
    [MemberData(nameof(CompletionAdmission_LimitMutations))]
    public async Task CompletionAdmission_IdentityCallbacksCannotChangeJournalPolicy(
        string property, int value, bool transportCallback)
    {
        var control = CompletionAdmission_Fixture();
        Assert.Equal("ok", (await CompleteAsync(control)).Value);
        var fixture = CompletionAdmission_Fixture();
        var callbacks = 0;
        var provider = new CompletionAdmission_CallbackProvider(fixture.Provider, () =>
        {
            callbacks++;
            CompletionLimits_Mutate(fixture.Options, property, value);
        }, transportCallback);
        fixture = fixture with { Client = RoutingSnapshot_Client(fixture, provider) };

        Assert.Equal(1, callbacks);
        Assert.Equal("ok", (await CompleteAsync(fixture)).Value);
        Assert.Equal(control.Store.Current.OperationId, fixture.Store.Current.OperationId);
        Assert.Equal(control.Store.Current.InputHash, fixture.Store.Current.InputHash);
        Assert.Equal(control.Store.Current.RouteFingerprint, fixture.Store.Current.RouteFingerprint);
        var attempt = Assert.Single(fixture.Store.AuthorizedAttempts);
        Assert.Equal(100, attempt.ReservedInputTokens);
        Assert.Equal(20, attempt.ReservedOutputTokens);
        Assert.Equal(120, attempt.ReservedTotalTokens);
        Assert.Equal([20], fixture.Chat.MaxTokenRequests);
        Assert.Equal(new LlmTokenUsage(5, 3, 8), fixture.Store.LastRecordedUsage);
        Assert.Equal("ok", (await CompleteAsync(fixture)).Value);
        Assert.Equal(1, fixture.Chat.CallCount);
        Assert.Equal(1, fixture.Store.AuthorizeCalls);
        Assert.Equal(1, fixture.Store.RecordRawResponseCalls);
        Assert.Equal(1, fixture.Store.VerifyCalls);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 256)]
    [InlineData(true, 0)]
    [InlineData(true, 256)]
    public async Task CompletionAdmission_CallbackCannotWidenResponseBudget(bool durable, int value)
    {
        var fixture = CreateFixture(new InMemoryLlmOperationStore(),
            ScriptedChatCompletionService.Returning("{\"value\":\"larger-than-admitted\"}"),
            jsonRetryCount: 0, maxResponseCharacters: 16);
        var provider = new CompletionAdmission_CallbackProvider(fixture.Provider,
            () => fixture.Options.MaxResponseCharacters = value);
        fixture = fixture with { Client = RoutingSnapshot_Client(fixture, provider) };

        if (durable)
        {
            await Assert.ThrowsAsync<DurableOperationException>(() => CompleteAsync(fixture));
            Assert.Equal(1, fixture.Store.RecordDefinitiveFailureWithUsageCalls);
            Assert.Equal(0, fixture.Store.RecordRawResponseCalls);
            Assert.Equal(0, fixture.Store.VerifyCalls);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CompletionLimits_InvokeAsync(fixture, durable: false));
            Assert.IsType<JsonException>(error.InnerException);
        }
        Assert.Equal(1, fixture.Chat.CallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionAdmission_CallbackCannotChangeLegacyRetryCount(bool widen)
    {
        var fixture = CreateFixture(new InMemoryLlmOperationStore(),
            new ScriptedChatCompletionService(_ => Task.FromResult("not-json"),
                _ => Task.FromResult("still-not-json")), jsonRetryCount: widen ? 0 : 1);
        var provider = new CompletionAdmission_CallbackProvider(fixture.Provider,
            () => fixture.Options.JsonRetryCount = widen ? 1 : 0);
        fixture = fixture with { Client = RoutingSnapshot_Client(fixture, provider) };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CompletionLimits_InvokeAsync(fixture, durable: false));
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
        Assert.Equal(widen ? 1 : 2, fixture.Chat.CallCount);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task CompletionAdmission_ApiKeyConfiguredStateIsNotHotReloaded(
        bool durable, bool configured, bool callback)
    {
        var fixture = CreateFixture(new InMemoryLlmOperationStore(),
            ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"),
            jsonRetryCount: 0, apiKey: configured ? "admitted-key" : " ");
        void Mutate() => fixture.Options.ApiKey = configured ? "" : "late-key";
        if (callback)
        {
            var provider = new CompletionAdmission_CallbackProvider(fixture.Provider, Mutate);
            fixture = fixture with { Client = RoutingSnapshot_Client(fixture, provider) };
        }
        else
        {
            Mutate();
        }

        if (configured)
        {
            Assert.Equal("ok", (await CompletionLimits_InvokeAsync(fixture, durable)).Value);
            Assert.Equal(1, fixture.Chat.CallCount);
            if (durable)
            {
                Assert.Equal("ok", (await CompleteAsync(fixture)).Value);
                Assert.Equal(1, fixture.Store.AuthorizeCalls);
            }
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CompletionLimits_InvokeAsync(fixture, durable));
            Assert.Equal(0, fixture.Provider.RouteCalls);
            Assert.Equal(0, fixture.Provider.PinnedCalls);
            Assert.Equal(0, fixture.Chat.CallCount);
            Assert.Equal(0, fixture.Store.AuthorizeCalls);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CompletionAdmission_RetryBaseDelayRemainsFrozenAndCancellable(
        bool positiveAtAdmission, bool callback)
    {
        var firstDispatch = NewSignal();
        var secondDispatch = NewSignal();
        var chat = new ScriptedChatCompletionService(token =>
        {
            firstDispatch.TrySetResult();
            return CompletionAdmission_CompatibilityFailure(token);
        }, _ =>
        {
            secondDispatch.TrySetResult();
            return Task.FromResult("{\"value\":\"ok\"}");
        });
        var fixture = CreateFixture(new InMemoryLlmOperationStore(), chat, jsonRetryCount: 1);
        fixture.Options.RetryBaseDelayMilliseconds = positiveAtAdmission ? 60_000 : 0;
        fixture.Options.RetryMaxDelaySeconds = 300;
        void Mutate() => fixture.Options.RetryBaseDelayMilliseconds = positiveAtAdmission ? 0 : 60_000;
        var provider = new CompletionAdmission_CallbackProvider(fixture.Provider, () =>
        {
            if (callback) Mutate();
        });
        fixture = fixture with { Client = RoutingSnapshot_Client(fixture, provider) };
        if (!callback) Mutate();
        using var cancellation = new CancellationTokenSource();
        var operation = fixture.Client.CompleteAsync<TestReply>(SystemPrompt, UserPrompt, cancellation.Token);
        try
        {
            await firstDispatch.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (positiveAtAdmission)
            {
                // A 60-second admitted delay must not become an immediate dispatch. This is
                // a coarse negative observation window, not an exact scheduler/latency assertion.
                var observed = await Task.WhenAny(secondDispatch.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
                Assert.NotSame(secondDispatch.Task, observed);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
                Assert.Equal(1, chat.CallCount);
                Assert.Equal([true], chat.StructuredOutputRequests);
            }
            else
            {
                Assert.Equal("ok", (await operation.WaitAsync(TimeSpan.FromSeconds(3))).Value);
                Assert.Equal(2, chat.CallCount);
                Assert.Equal([true, false], chat.StructuredOutputRequests);
            }
        }
        finally
        {
            cancellation.Cancel();
            try { await operation; }
            catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionAdmission_LaterCompatibilityFailureUsesAdmittedMaximumDelay(bool callback)
    {
        // Four observed invalid JSON responses advance to attempt4 without entering the
        // compatibility backoff. Its uncapped 16 seconds differs from the admitted one-second cap.
        var responses = Enumerable.Range(0, 4)
            .Select(_ => new Func<CancellationToken, Task<string>>(_ => Task.FromResult("not-json")))
            .Concat([CompletionAdmission_CompatibilityFailure, _ => Task.FromResult("{\"value\":\"ok\"}")])
            .ToArray();
        var chat = new ScriptedChatCompletionService(responses);
        var fixture = CreateFixture(new InMemoryLlmOperationStore(), chat, jsonRetryCount: 5);
        fixture.Options.RetryBaseDelayMilliseconds = 1_000;
        fixture.Options.RetryMaxDelaySeconds = 1;
        void Mutate() => fixture.Options.RetryMaxDelaySeconds = 300;
        var provider = new CompletionAdmission_CallbackProvider(fixture.Provider, () =>
        {
            if (callback) Mutate();
        });
        fixture = fixture with { Client = RoutingSnapshot_Client(fixture, provider) };
        if (!callback) Mutate();
        using var cancellation = new CancellationTokenSource();
        var operation = fixture.Client.CompleteAsync<TestReply>(SystemPrompt, UserPrompt, cancellation.Token);
        try
        {
            Assert.Equal("ok", (await operation.WaitAsync(TimeSpan.FromSeconds(5))).Value);
            Assert.Equal(6, chat.CallCount);
            Assert.Equal([true, true, true, true, true, false], chat.StructuredOutputRequests);
        }
        finally
        {
            cancellation.Cancel();
            try { await operation; }
            catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData(-1, 8, nameof(OpenAIOptions.RetryBaseDelayMilliseconds))]
    [InlineData(60_001, 300, nameof(OpenAIOptions.RetryBaseDelayMilliseconds))]
    [InlineData(0, 0, nameof(OpenAIOptions.RetryMaxDelaySeconds))]
    [InlineData(0, 301, nameof(OpenAIOptions.RetryMaxDelaySeconds))]
    [InlineData(1_001, 1, nameof(OpenAIOptions.RetryMaxDelaySeconds))]
    public void CompletionAdmission_InvalidInitialDelayFailsBeforeRepairCallback(
        int baseMilliseconds, int maxSeconds, string property)
    {
        var fixture = CompletionAdmission_Fixture();
        fixture.Options.RetryBaseDelayMilliseconds = baseMilliseconds;
        fixture.Options.RetryMaxDelaySeconds = maxSeconds;
        var callbacks = 0;
        var provider = new CompletionAdmission_CallbackProvider(fixture.Provider, () =>
        {
            callbacks++;
            fixture.Options.RetryBaseDelayMilliseconds = 0;
            fixture.Options.RetryMaxDelaySeconds = 8;
        });

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => RoutingSnapshot_Client(fixture, provider));
        Assert.Equal(property, error.ParamName);
        Assert.Equal(0, callbacks);
        Assert.Equal(0, fixture.Chat.CallCount);
    }

    [Fact]
    public async Task CompletionAdmission_MissingKeyStillAllowsOfflineVerifiedRecoveryAfterCallbackMutation()
    {
        var initial = CompletionAdmission_Fixture();
        Assert.Equal("ok", (await CompleteAsync(initial)).Value);
        var recovery = CreateFixture(initial.Store, ScriptedChatCompletionService.Returning("unused"),
            apiKey: "", jsonRetryCount: 1, maxResponseCharacters: 128,
            maxInputTokensPerCall: 100, maxOutputTokensPerCall: 20);
        var provider = new CompletionAdmission_CallbackProvider(recovery.Provider, () =>
        {
            recovery.Options.JsonRetryCount = -1;
            recovery.Options.MaxResponseCharacters = 0;
            recovery.Options.MaxInputTokensPerCall = 0;
            recovery.Options.MaxOutputTokensPerCall = 0;
        });
        recovery = recovery with { Client = RoutingSnapshot_Client(recovery, provider) };

        Assert.Equal("ok", (await CompleteAsync(recovery)).Value);
        Assert.Equal(0, recovery.Provider.RouteCalls);
        Assert.Equal(0, recovery.Provider.PinnedCalls);
        Assert.Equal(0, recovery.Chat.CallCount);
        Assert.Equal(1, initial.Store.AuthorizeCalls);
    }

    private static Fixture CompletionAdmission_Fixture() => CreateFixture(
        new InMemoryLlmOperationStore(), ScriptedChatCompletionService.Returning("{\"value\":\"ok\"}"),
        jsonRetryCount: 1, maxResponseCharacters: 128, maxInputTokensPerCall: 100, maxOutputTokensPerCall: 20);

    private static Task<string> CompletionAdmission_CompatibilityFailure(CancellationToken _) =>
        Task.FromException<string>(new HttpOperationException(HttpStatusCode.BadRequest, "response_format unsupported", "{}", null));

    private sealed class CompletionAdmission_CallbackProvider(
        IAgentChatCompletionProvider inner, Action onIdentity, bool transportCallback = false)
        : IAgentChatCompletionProvider
    {
        public string EndpointFingerprint
        {
            get
            {
                if (!transportCallback) onIdentity();
                return inner.EndpointFingerprint;
            }
        }
        public string TransportFingerprint
        {
            get
            {
                if (transportCallback) onIdentity();
                return inner.TransportFingerprint;
            }
        }
        public Task<AgentChatCompletionContext> GetAsync(AgentModelRequest request,
            IReadOnlyCollection<string> excludedModelIds, CancellationToken cancellationToken) =>
            inner.GetAsync(request, excludedModelIds, cancellationToken);
        public Task<AgentChatCompletionContext> GetPinnedAsync(string modelId, string selectionReason,
            CancellationToken cancellationToken) => inner.GetPinnedAsync(modelId, selectionReason, cancellationToken);
    }
}
