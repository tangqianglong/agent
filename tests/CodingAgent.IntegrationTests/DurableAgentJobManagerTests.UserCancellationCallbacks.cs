using System.Collections.Concurrent;
using System.Diagnostics;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Fact]
    public async Task UserCancellation_CallbackExceptionsDoNotFailSubmissionOrTerminateWorker()
    {
        using var orchestrator = new UserCancellationCallbackOrchestrator();
        var store = new InMemoryDurableLeaseStore();
        var logger = new UserCancellationCallbackLogger();
        await using var services = CreateServices(orchestrator);
        using var manager = CreateHeartbeatDiagnosticManager(services, store, logger);
        await manager.StartAsync(CancellationToken.None);
        AgentJobCancellationSubmissionResult? cancellation = null;
        AgentRunJob? firstResult = null;
        AgentRunJob? secondResult = null;
        Exception? stopFailure = null;
        try
        {
            var first = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);
            await orchestrator.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await manager.CreateAsync(CreateRequest(), null, CancellationToken.None);

            cancellation = await manager.CancelAsync(
                first.JobId,
                "user-cancellation-callback-failure",
                CancellationToken.None);

            try
            {
                await logger.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                firstResult = await WaitForAsync(
                    manager,
                    first.JobId,
                    job => job.IsTerminal,
                    TimeSpan.FromSeconds(5));
                await orchestrator.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                secondResult = await WaitForAsync(
                    manager,
                    second.JobId,
                    job => job.IsTerminal,
                    TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException(
                    $"{exception.Message} Cancellation={cancellation.Disposition}; " +
                    $"callbacks={orchestrator.Callbacks}; token={orchestrator.FirstToken.IsCancellationRequested}; " +
                    $"calls={orchestrator.CallCount}; second-started={orchestrator.SecondStarted.Task.IsCompleted}; " +
                    $"first-store=[{store.GetDiagnostics(first.JobId)}]; " +
                    $"second-store=[{store.GetDiagnostics(second.JobId)}]");
            }
        }
        finally
        {
            stopFailure = await Record.ExceptionAsync(async () =>
                await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.NotNull(cancellation);
        Assert.Equal(AgentJobCancellationDisposition.Accepted, cancellation.Disposition);
        Assert.True(cancellation.Job?.CancellationRequested);
        Assert.Equal(3, orchestrator.Callbacks);
        Assert.True(orchestrator.FirstToken.IsCancellationRequested);
        Assert.Equal(AgentJobStatus.Cancelled, firstResult?.Status);
        Assert.Equal(AgentJobStatus.Succeeded, secondResult?.Status);
        Assert.Equal(2, orchestrator.CallCount);
        Assert.Null(stopFailure);

        var failure = Assert.IsType<AggregateException>(Assert.Single(logger.Exceptions));
        Assert.Equal(2, failure.Flatten().InnerExceptions.Count);
        Assert.Contains(orchestrator.FirstFailure, failure.Flatten().InnerExceptions);
        Assert.Contains(orchestrator.SecondFailure, failure.Flatten().InnerExceptions);
    }

    private sealed class UserCancellationCallbackOrchestrator : IAgentOrchestrator, IDisposable
    {
        private readonly ConcurrentQueue<CancellationTokenRegistration> _registrations = new();
        private int _callCount;
        private int _callbacks;

        public int CallCount => Volatile.Read(ref _callCount);
        public int Callbacks => Volatile.Read(ref _callbacks);
        public CancellationToken FirstToken { get; private set; }
        public Exception FirstFailure { get; } = new InvalidOperationException("injected user-cancellation callback failure");
        public Exception SecondFailure { get; } = new IOException("second injected user-cancellation callback failure");
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            RunAsync(request, NullAgentRunProgressReporter.Instance, cancellationToken);

        public async Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _callCount) != 1)
            {
                SecondStarted.TrySetResult();
                return new AgentRunResult { Status = AgentRunStatus.Succeeded };
            }

            FirstToken = cancellationToken;
            _registrations.Enqueue(cancellationToken.Register(() => Interlocked.Increment(ref _callbacks)));
            _registrations.Enqueue(cancellationToken.Register(() =>
            {
                Interlocked.Increment(ref _callbacks);
                throw SecondFailure;
            }));
            _registrations.Enqueue(cancellationToken.Register(() =>
            {
                Interlocked.Increment(ref _callbacks);
                throw FirstFailure;
            }));
            FirstStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }

        public Task<AgentRunResult> RunAsync(
            AgentRunRequest request,
            AgentRunExecutionContext executionContext,
            IAgentRunProgressReporter progressReporter,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(executionContext);
            return RunAsync(request, progressReporter, cancellationToken);
        }

        public void Dispose()
        {
            foreach (var registration in _registrations)
                registration.Dispose();
        }
    }

    private sealed class UserCancellationCallbackLogger : ILogger<AgentJobManager>
    {
        public ConcurrentQueue<Exception?> Exceptions { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error ||
                !formatter(state, exception).StartsWith(
                    "User cancellation callbacks failed for agent job ",
                    StringComparison.Ordinal))
            {
                return;
            }

            Exceptions.Enqueue(exception);
            Entered.TrySetResult();
        }
    }
}
