using System.Diagnostics;
using System.Reflection;
using CodingAgent.Infrastructure.Agents;
using Microsoft.Extensions.Logging;

namespace CodingAgent.UnitTests;

public sealed class OpenAIModelCatalogCancellationBoundaryTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);
    private static readonly AsyncLocal<string?> RequestState = new();
    private static readonly Type ControllerType = typeof(OpenAIModelCatalogService)
        .GetNestedType("RefreshCancellationController", BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancellationFaultObserver_BlockingLoggerDoesNotBlockRegisteringOrCompletingCaller(
        bool antecedentComplete, bool loggerThrows)
    {
        using var releaseLogger = new ManualResetEventSlim();
        var logger = new BlockingLogger(releaseLogger, loggerThrows);
        var failure = new InvalidOperationException("fixture cancellation callback failed");
        var cancellation = new TaskCompletionSource(); // Permit inline continuations to expose the regression.
        void Observe() => ControllerType.GetMethod("ObserveCancellationInBackground",
            BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { cancellation.Task, logger });
        if (antecedentComplete)
            cancellation.SetException(failure);
        else
            Observe();

        var caller = Task.Run(() =>
        {
            if (antecedentComplete)
                Observe();
            else
                cancellation.SetException(failure);
        });
        try
        {
            await logger.Entered.Task.WaitAsync(Bound);
            // The provider is still blocked. Registration/completion must already be free to return.
            await caller.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(logger.Returned.Task.IsCompleted);
        }
        finally
        {
            releaseLogger.Set();
            await caller.WaitAsync(Bound);
            await logger.Returned.Task.WaitAsync(Bound);
            var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => cancellation.Task);
            Assert.Same(failure, observed);
        }
        Assert.Equal(1, logger.Calls);
        Assert.Equal(LogLevel.Warning, logger.Level);
        Assert.Same(failure, Assert.Single(Assert.IsType<AggregateException>(logger.Error).Flatten().InnerExceptions));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SoftDeadline_OrdinaryRegistrationRetainsItsOwnContext_NotTheDeadlineCallers(
        bool deadlineComplete, bool suppressFlow)
    {
        var scopes = new LoggerExternalScopeProvider();
        var controller = Activator.CreateInstance(ControllerType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenAIModelCatalogService>.Instance }, null)!;
        var source = (CancellationTokenSource)ControllerType.GetField("_source",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller)!;
        var callback = new TaskCompletionSource<Snapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        Snapshot? owner = null;
        using var registration = InContext("registration-owner", () =>
        {
            owner = Capture();
            return source.Token.Register(() => callback.TrySetResult(Capture()));
        });
        var deadline = new TaskCompletionSource();
        var request = new TaskCompletionSource();
        if (deadlineComplete)
            deadline.SetResult();
        Task? signal = null;
        try
        {
            signal = InContext("deadline-register", () =>
            {
                Task Schedule() => (Task)typeof(OpenAIModelCatalogService).GetMethod("SignalSoftCancellationAsync",
                    BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new[] { (object)deadline.Task, request.Task, controller })!;
                if (suppressFlow && !ExecutionContext.IsFlowSuppressed())
                {
                    using (ExecutionContext.SuppressFlow())
                        return Schedule();
                }
                return Schedule();
            });
            InContext("deadline-complete", () => deadline.TrySetResult());
            await signal.WaitAsync(Bound);
            var actual = await callback.Task.WaitAsync(Bound);
            Assert.NotNull(owner);
            Assert.Equal("registration-owner", actual.Request);
            Assert.Same(owner.Activity, actual.Activity);
            Assert.Equal("registration-owner", actual.Scopes);
        }
        finally
        {
            deadline.TrySetResult();
            if (signal is not null)
                await signal.WaitAsync(Bound);
            var cancellation = (Task?)ControllerType.GetField("_cancellationTask",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller);
            if (cancellation is not null)
                await cancellation.WaitAsync(Bound);
            ControllerType.GetMethod("ReleaseAfterRequestSettlement")!.Invoke(controller, null);
        }
        Assert.Throws<ObjectDisposedException>(() => source.Token);

        T InContext<T>(string name, Func<T> action)
        {
            var previous = RequestState.Value;
            try
            {
                RequestState.Value = name;
                using var activity = new Activity(name).Start();
                using var scope = scopes.Push(name);
                return action();
            }
            finally
            {
                RequestState.Value = previous;
            }
        }
        Snapshot Capture()
        {
            var values = new List<string>();
            scopes.ForEachScope((scope, state) => state.Add(scope?.ToString() ?? "<null>"), values);
            return new Snapshot(RequestState.Value, Activity.Current, string.Join("|", values));
        }
    }

    private sealed record Snapshot(string? Request, Activity? Activity, string Scopes);

    private sealed class BlockingLogger(ManualResetEventSlim release, bool throws) : ILogger<OpenAIModelCatalogService>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public LogLevel Level;
        public Exception? Error;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Interlocked.Increment(ref Calls);
            Level = logLevel;
            Error = exception;
            Entered.TrySetResult();
            try
            {
                if (!release.Wait(Bound))
                    throw new TimeoutException("fixture logger was not released");
                if (throws)
                    throw new InvalidOperationException("fixture logger failure");
            }
            finally
            {
                Returned.TrySetResult();
            }
        }
    }
}
