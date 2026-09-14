using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed partial class SemanticKernelJsonClientDurabilityTests
{
    // mode: 0 legacy only, 1 durable incumbent, 2 durable contender/replacement.
    // mutationPhase: 0 identity callback, 1 after construction, 2 unchanged control.
    // Nonpositive initial values explicitly preserve the direct-constructor clamp;
    // they are not valid host production configuration.
    [Theory]
    [InlineData(1, 8, false, 0, 0)]
    [InlineData(2, 1, false, 0, 0)]
    [InlineData(1, 8, true, 0, 0)]
    [InlineData(2, 1, true, 0, 0)]
    [InlineData(1, 8, false, 1, 0)]
    [InlineData(2, 1, false, 1, 0)]
    [InlineData(1, 8, true, 1, 0)]
    [InlineData(2, 1, true, 1, 0)]
    [InlineData(1, 8, false, 2, 0)]
    [InlineData(2, 1, false, 2, 0)]
    [InlineData(1, 8, true, 2, 0)]
    [InlineData(2, 1, true, 2, 0)]
    [InlineData(2, -1, false, 0, 0)]
    [InlineData(1, int.MaxValue, false, 1, 0)]
    [InlineData(2, -1, true, 0, 0)]
    [InlineData(1, int.MaxValue, true, 1, 0)]
    [InlineData(0, 8, false, 0, 0)]
    [InlineData(int.MinValue, 8, true, 0, 0)]
    [InlineData(1, 8, false, 0, 1)]
    [InlineData(2, 1, true, 0, 1)]
    [InlineData(1, 8, false, 1, 1)]
    [InlineData(2, 1, true, 2, 1)]
    [InlineData(1, 1, false, 0, 2)]
    [InlineData(2, 2, false, 0, 2)]
    [InlineData(1, 1, false, 1, 2)]
    [InlineData(2, 2, false, 1, 2)]
    [InlineData(1, 1, false, 2, 2)]
    [InlineData(2, 2, false, 2, 2)]
    public async Task ConcurrencyAdmission_SharedCapacitySurvivesMutationAndQueuedCancellation(
        int initial, int mutated, bool transportCallback, int mode, int mutationPhase)
    {
        var capacity = Math.Max(1, initial);
        var options = new AgentOptions { MaxConcurrentLlmCalls = initial };
        var firstRelease = NewSignal();
        var secondRelease = NewSignal();
        var entered = Enumerable.Range(0, 2 * capacity + 4).Select(_ => NewSignal()).ToArray();
        var sync = new object();
        var active = 0;
        var peak = 0;
        var invocationCount = 0;
        var identityCallbacks = 0;
        using var shutdown = new CancellationTokenSource();
        using var contenderCancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var started = new List<Task<TestReply>>();
        async Task<string> Respond(CancellationToken token)
        {
            var index = Interlocked.Increment(ref invocationCount) - 1;
            lock (sync)
            {
                active++;
                peak = Math.Max(peak, active);
            }
            try
            {
                entered[index].TrySetResult();
                await (index < capacity ? firstRelease : secondRelease).Task.WaitAsync(token);
                return "{\"value\":\"ok\"}";
            }
            finally { lock (sync) active--; }
        }

        var responses = Enumerable.Repeat<Func<CancellationToken, Task<string>>>(Respond, entered.Length).ToArray();
        var fixture = CreateFixture(new InMemoryLlmOperationStore(), new ScriptedChatCompletionService(responses));
        var provider = new CompletionAdmission_CallbackProvider(fixture.Provider, () =>
        {
            Interlocked.Increment(ref identityCallbacks);
            if (mutationPhase == 0) options.MaxConcurrentLlmCalls = mutated;
        }, transportCallback);
        fixture = fixture with { Client = ConcurrencyAdmission_Client(fixture, provider, options) };
        Assert.Equal(1, identityCallbacks);
        if (mutationPhase == 1) options.MaxConcurrentLlmCalls = mutated;

        Task<TestReply> Start(bool durable, CancellationToken token)
        {
            var task = durable
                ? CompleteAsync(fixture, token)
                : fixture.Client.CompleteAsync<TestReply>(SystemPrompt, UserPrompt, token);
            started.Add(task);
            return task;
        }

        try
        {
            var incumbents = Enumerable.Range(0, capacity)
                .Select(i => Start(mode == 1 && i == 0, shutdown.Token)).ToArray();
            await Task.WhenAll(entered.Take(capacity).Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(capacity, fixture.Chat.CallCount);

            // Only one durable operation can exist in this single-operation store.
            // Mixed paths therefore cannot pass by accidentally sharing its operation gate.
            var contender = Start(mode == 2, contenderCancellation.Token);
            await WaitUntilAsync(() => fixture.Provider.RouteCalls == capacity + 1, TimeSpan.FromSeconds(5));
            await Task.Delay(200);
            Assert.Equal(capacity, fixture.Chat.CallCount);
            Assert.False(contender.IsCompleted);
            contenderCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => contender.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(capacity, fixture.Chat.CallCount);
            Assert.Equal(mode == 1 ? 1 : 0, fixture.Store.AuthorizeCalls);
            Assert.Equal(0, fixture.Store.RecordIndeterminateCalls);
            if (mode == 2) Assert.Equal(LlmOperationStatus.Prepared, fixture.Store.Current.Status);

            var replacement = Start(mode == 2, shutdown.Token);
            firstRelease.TrySetResult();
            Assert.All(await Task.WhenAll(incumbents).WaitAsync(TimeSpan.FromSeconds(5)),
                reply => Assert.Equal("ok", reply.Value));
            await entered[capacity].Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Refill the full original capacity after cancellation, then check a second
            // queued caller cannot acquire an extra permit. This detects leaks or over-release.
            var refill = Enumerable.Range(1, capacity - 1)
                .Select(_ => Start(false, shutdown.Token)).Prepend(replacement).ToArray();
            await Task.WhenAll(entered.Take(2 * capacity).Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            var probe = Start(false, probeCancellation.Token);
            await Task.Delay(200);
            Assert.Equal(2 * capacity, fixture.Chat.CallCount);
            Assert.False(probe.IsCompleted);
            probeCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => probe.WaitAsync(TimeSpan.FromSeconds(5)));
            secondRelease.TrySetResult();
            Assert.All(await Task.WhenAll(refill).WaitAsync(TimeSpan.FromSeconds(5)),
                reply => Assert.Equal("ok", reply.Value));
            Assert.Equal(2 * capacity, fixture.Chat.CallCount);
            lock (sync)
            {
                Assert.Equal(capacity, peak);
                Assert.Equal(0, active);
            }

            if (mode != 0)
            {
                var snapshot = fixture.Store.Current;
                Assert.Equal(LlmOperationStatus.Verified, snapshot.Status);
                Assert.Equal(1, fixture.Store.AuthorizeCalls);
                Assert.Equal(1, fixture.Store.RecordRawResponseCalls);
                Assert.Equal(1, fixture.Store.VerifyCalls);
                Assert.Equal(0, fixture.Store.RecordIndeterminateCalls);
                Assert.Equal("ok", (await Start(true, shutdown.Token).WaitAsync(TimeSpan.FromSeconds(5))).Value);
                Assert.Equal(snapshot.OperationId, fixture.Store.Current.OperationId);
                Assert.Equal(snapshot.InputHash, fixture.Store.Current.InputHash);
                Assert.Equal(2 * capacity, fixture.Chat.CallCount);
                Assert.Equal(1, fixture.Store.AuthorizeCalls);
            }
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
            shutdown.Cancel();
            try { await Task.WhenAll(started).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            // A RED assertion may leave an authorized durable dispatch in flight.
            // Its fail-closed cancellation during cleanup must not mask that assertion.
            catch (DurableOperationUnknownDispatchException error) when (
                shutdown.IsCancellationRequested && error.InnerException is OperationCanceledException) { }
        }
    }

    private static SemanticKernelJsonClient ConcurrencyAdmission_Client(
        Fixture fixture, IAgentChatCompletionProvider provider, AgentOptions options) => new(
        provider, fixture.Options, fixture.Endpoint, fixture.Transport, options,
        new RecordingExecutionBudget(), fixture.Store, fixture.LeaseAccessor,
        NoopLlmDurabilityCheckpoint.Instance, NullLogger<SemanticKernelJsonClient>.Instance);
}
