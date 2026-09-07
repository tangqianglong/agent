using System.Collections.Concurrent;
using CodingAgent.Api.Failpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed class AgentFailpointHarnessTests
{
    [Fact]
    public void JournalFailpointNames_AreStable()
    {
        Assert.Equal(
            "after_llm_response_before_checkpoint",
            AgentFailpointNames.AfterLlmResponseBeforeCheckpoint);
        Assert.Equal(
            "after_tool_dispatch_before_observation",
            AgentFailpointNames.AfterToolDispatchBeforeObservation);
        Assert.Equal(
            "after_node_checkpoint_before_event_publish",
            AgentFailpointNames.AfterNodeCheckpointBeforeEventPublish);
    }

    [Fact]
    public async Task DefaultRegistration_IsCompletelyDisabled()
    {
        var services = new ServiceCollection();
        services.AddAgentFailpoints(new StubHostEnvironment("Testing"));
        using var provider = services.BuildServiceProvider();

        var failpoint = provider.GetRequiredService<IAgentFailpoint>();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await failpoint.HitAsync(
            AgentFailpointNames.AfterLlmResponseBeforeCheckpoint,
            cancelled.Token);

        Assert.Same(DisabledAgentFailpoint.Instance, failpoint);
        Assert.Null(provider.GetService<IAgentFailpointController>());
    }

    [Fact]
    public void EnabledRegistration_IsRejectedOutsideTesting()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddAgentFailpoints(
                new StubHostEnvironment(Environments.Production),
                options =>
                {
                    options.Enabled = true;
                    options.Failpoints.Add(ThrowOnce(
                        AgentFailpointNames.AfterLlmResponseBeforeCheckpoint));
                }));

        Assert.Contains("only in the Testing environment", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestingRegistration_TriggersOnConfiguredHit_OnlyOnce()
    {
        var services = new ServiceCollection();
        services.AddAgentFailpoints(
            new StubHostEnvironment("Testing"),
            options =>
            {
                options.Enabled = true;
                options.Failpoints.Add(new AgentFailpointDefinition
                {
                    Name = AgentFailpointNames.AfterLlmResponseBeforeCheckpoint,
                    Behavior = AgentFailpointBehavior.ThrowControlledException,
                    TriggerOnHit = 3,
                    MaxTriggerCount = 1
                });
            });
        using var provider = services.BuildServiceProvider();
        var failpoint = provider.GetRequiredService<IAgentFailpoint>();
        var controller = provider.GetRequiredService<IAgentFailpointController>();

        await failpoint.HitAsync(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint);
        await failpoint.HitAsync(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint);

        var exception = await Assert.ThrowsAsync<AgentFailpointException>(() =>
            failpoint.HitAsync(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint).AsTask());

        await failpoint.HitAsync(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint);

        Assert.Equal(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint, exception.FailpointName);
        Assert.Equal(3, exception.HitNumber);
        Assert.Equal(1, exception.TriggerNumber);
        Assert.Equal(
            new AgentFailpointSnapshot(
                AgentFailpointNames.AfterLlmResponseBeforeCheckpoint,
                HitCount: 4,
                TriggerCount: 1,
                WaitingCount: 0,
                AgentFailpointBehavior.ThrowControlledException),
            controller.GetSnapshot(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint));
    }

    [Fact]
    public async Task ExplicitTestInjection_CanTriggerForANonTestingHostComposition()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new StubHostEnvironment(Environments.Production));
        services.AddAgentFailpointHarnessForTesting(options =>
            options.Failpoints.Add(ThrowOnce(
                AgentFailpointNames.AfterNodeCheckpointBeforeEventPublish)));
        using var provider = services.BuildServiceProvider();

        var environment = provider.GetRequiredService<IHostEnvironment>();
        var failpoint = provider.GetRequiredService<IAgentFailpoint>();

        Assert.Equal(Environments.Production, environment.EnvironmentName);
        await Assert.ThrowsAsync<AgentFailpointException>(() =>
            failpoint.HitAsync(AgentFailpointNames.AfterNodeCheckpointBeforeEventPublish).AsTask());
    }

    [Fact]
    public async Task WaitBehavior_IsAsynchronous_Releasable_AndCancellationSafe()
    {
        var services = new ServiceCollection();
        services.AddAgentFailpointHarnessForTesting(options =>
            options.Failpoints.Add(new AgentFailpointDefinition
            {
                Name = AgentFailpointNames.AfterToolDispatchBeforeObservation,
                Behavior = AgentFailpointBehavior.WaitUntilReleased,
                TriggerOnHit = 1,
                MaxTriggerCount = 2
            }));
        using var provider = services.BuildServiceProvider();
        var failpoint = provider.GetRequiredService<IAgentFailpoint>();
        var controller = provider.GetRequiredService<IAgentFailpointController>();

        using var cancellation = new CancellationTokenSource();
        var cancelledWait = failpoint.HitAsync(
            AgentFailpointNames.AfterToolDispatchBeforeObservation,
            cancellation.Token).AsTask();
        await WaitUntilAsync(() =>
            controller.GetSnapshot(AgentFailpointNames.AfterToolDispatchBeforeObservation).WaitingCount == 1);

        cancellation.Cancel();
        var cancellationException = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
        Assert.Equal(cancellation.Token, cancellationException.CancellationToken);
        await WaitUntilAsync(() =>
            controller.GetSnapshot(AgentFailpointNames.AfterToolDispatchBeforeObservation).WaitingCount == 0);

        var releasedWait = failpoint.HitAsync(
            AgentFailpointNames.AfterToolDispatchBeforeObservation).AsTask();
        await WaitUntilAsync(() =>
            controller.GetSnapshot(AgentFailpointNames.AfterToolDispatchBeforeObservation).WaitingCount == 1);
        Assert.False(releasedWait.IsCompleted);

        controller.Release(AgentFailpointNames.AfterToolDispatchBeforeObservation);
        await releasedWait.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            new AgentFailpointSnapshot(
                AgentFailpointNames.AfterToolDispatchBeforeObservation,
                HitCount: 2,
                TriggerCount: 2,
                WaitingCount: 0,
                AgentFailpointBehavior.WaitUntilReleased),
            controller.GetSnapshot(AgentFailpointNames.AfterToolDispatchBeforeObservation));
    }

    [Fact]
    public async Task OneShotRule_IsConcurrentSafe()
    {
        const int callerCount = 128;
        var services = new ServiceCollection();
        services.AddAgentFailpointHarnessForTesting(options =>
            options.Failpoints.Add(ThrowOnce(
                AgentFailpointNames.AfterNodeCheckpointBeforeEventPublish)));
        using var provider = services.BuildServiceProvider();
        var failpoint = provider.GetRequiredService<IAgentFailpoint>();
        var controller = provider.GetRequiredService<IAgentFailpointController>();

        var results = await Task.WhenAll(Enumerable.Range(0, callerCount).Select(async _ =>
        {
            try
            {
                await failpoint.HitAsync(AgentFailpointNames.AfterNodeCheckpointBeforeEventPublish);
                return false;
            }
            catch (AgentFailpointException)
            {
                return true;
            }
        }));

        Assert.Single(results, triggered => triggered);
        var snapshot = controller.GetSnapshot(AgentFailpointNames.AfterNodeCheckpointBeforeEventPublish);
        Assert.Equal(callerCount, snapshot.HitCount);
        Assert.Equal(1, snapshot.TriggerCount);
        Assert.Equal(0, snapshot.WaitingCount);
    }

    [Fact]
    public async Task Logging_UsesOnlyValidatedFailpointMetadata()
    {
        const string secretPayload = "prompt-secret-123";
        var logProvider = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(logProvider));
        services.AddAgentFailpointHarnessForTesting(options =>
            options.Failpoints.Add(ThrowOnce(
                AgentFailpointNames.AfterLlmResponseBeforeCheckpoint)));
        using var provider = services.BuildServiceProvider();
        var failpoint = provider.GetRequiredService<IAgentFailpoint>();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            failpoint.HitAsync($"invalid\n{secretPayload}").AsTask());
        await Assert.ThrowsAsync<AgentFailpointException>(() =>
            failpoint.HitAsync(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint).AsTask());

        var messages = logProvider.Messages.ToArray();
        Assert.Single(messages);
        Assert.Contains(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint, messages[0], StringComparison.Ordinal);
        Assert.DoesNotContain(secretPayload, messages[0], StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidOrDuplicateDefinitions_AreRejectedWhenHarnessIsResolved()
    {
        var services = new ServiceCollection();
        services.AddAgentFailpointHarnessForTesting(options =>
        {
            options.Failpoints.Add(ThrowOnce(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint));
            options.Failpoints.Add(ThrowOnce(AgentFailpointNames.AfterLlmResponseBeforeCheckpoint));
        });
        using var provider = services.BuildServiceProvider();

        var exception = Assert.Throws<ArgumentException>(() =>
            provider.GetRequiredService<IAgentFailpoint>());

        Assert.Contains("configured more than once", exception.Message, StringComparison.Ordinal);
    }

    private static AgentFailpointDefinition ThrowOnce(string name) => new()
    {
        Name = name,
        Behavior = AgentFailpointBehavior.ThrowControlledException,
        TriggerOnHit = 1,
        MaxTriggerCount = 1
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for the failpoint state transition.");

            await Task.Delay(10);
        }
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "CodingAgent.IntegrationTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
            }
        }
    }
}

