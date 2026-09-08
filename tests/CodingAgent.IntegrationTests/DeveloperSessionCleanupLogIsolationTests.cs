using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed class DeveloperSessionCleanupLogIsolationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThrowingLogger_DoesNotTerminateOrDelaySubsequentSweep(bool sweepFails)
    {
        var store = new SweepStore(sweepFails);
        var logged = Signal();
        var logger = new ProbeLogger((_, _, _) => { logged.TrySetResult(); throw new LogFailureException(); });
        using var reaper = Create(store, logger);
        await reaper.StartAsync(CancellationToken.None);
        try
        {
            await logged.Task.WaitAsync(Deadline);
            await store.Reached.Task.WaitAsync(Deadline);
            Assert.False(reaper.ExecuteTask!.IsCompleted);
            Assert.Equal(2, store.Calls);
        }
        finally { await StopAndObserveAsync(reaper); }
    }

    [Fact]
    public async Task InformationLoggerFault_IsNotReportedAsCleanupFailure()
    {
        var levels = new ConcurrentQueue<LogLevel>();
        var store = new SweepStore(false);
        var logged = Signal();
        var logger = new ProbeLogger((level, _, _) =>
        {
            levels.Enqueue(level);
            logged.TrySetResult();
            if (level == LogLevel.Information) throw new LogFailureException();
        });
        using var reaper = Create(store, logger);
        await reaper.StartAsync(CancellationToken.None);
        try
        {
            await logged.Task.WaitAsync(Deadline);
            await store.Reached.Task.WaitAsync(Deadline);
        }
        finally { await StopAndObserveAsync(reaper); }
        Assert.Equal(new[] { LogLevel.Information }, levels.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedLogger_DoesNotBlockSweepsOrShutdown_AndDoesNotAccumulateCallbacks(bool sweepFails)
    {
        using var release = new ManualResetEventSlim();
        var entered = Signal();
        var exited = Signal();
        var calls = 0;
        var store = new SweepStore(sweepFails, stopAt: 16, beforeSecond: entered.Task);
        var logger = new ProbeLogger((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            release.Wait();
            exited.TrySetResult();
        });
        using var reaper = Create(store, logger);
        await reaper.StartAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(Deadline);
            await store.Reached.Task.WaitAsync(Deadline);
            Assert.Equal(16, store.Calls);
            Assert.Equal(1, Volatile.Read(ref calls));
            await reaper.StopAsync(CancellationToken.None).WaitAsync(Deadline);
            await reaper.ExecuteTask!.WaitAsync(Deadline);
            Assert.False(exited.Task.IsCompleted);
        }
        finally
        {
            release.Set();
            await StopAndObserveAsync(reaper);
            if (entered.Task.IsCompleted) await exited.Task.WaitAsync(Deadline);
        }
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatch_DoesNotFlowCleanupExecutionContext(bool sweepFails)
    {
        var ambient = new AsyncLocal<string?>();
        var observed = new TaskCompletionSource<(string?, Activity?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SweepStore(sweepFails);
        var logger = new ProbeLogger((_, _, _) => observed.TrySetResult((ambient.Value, Activity.Current)));
        using var activity = new Activity("cleanup-log-isolation-canary").Start();
        ambient.Value = "private-cleanup-scope-canary";
        using var reaper = Create(store, logger);
        try
        {
            await reaper.StartAsync(CancellationToken.None);
            var result = await observed.Task.WaitAsync(Deadline);
            Assert.Null(result.Item1);
            Assert.Null(result.Item2);
        }
        finally
        {
            ambient.Value = null;
            await StopAndObserveAsync(reaper);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostics_PreserveStructuredCountsOrOriginalSweepException(bool sweepFails)
    {
        var observed = new TaskCompletionSource<(LogLevel, object, Exception?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new SweepStore(sweepFails);
        var logger = new ProbeLogger((level, state, exception) => observed.TrySetResult((level, state, exception)));
        using var reaper = Create(store, logger);
        await reaper.StartAsync(CancellationToken.None);
        try
        {
            var (level, state, exception) = await observed.Task.WaitAsync(Deadline);
            var values = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state).ToDictionary(x => x.Key, x => x.Value);
            if (sweepFails)
            {
                Assert.Equal(LogLevel.Error, level);
                Assert.Same(store.Failure, exception);
                Assert.Equal("Developer-session cleanup sweep failed; the next bounded sweep will retry", values["{OriginalFormat}"]);
            }
            else
            {
                Assert.Equal(LogLevel.Information, level);
                Assert.Null(exception);
                Assert.Equal("Developer-session cleanup sweep completed: reconciled={Reconciled}, deleted={Deleted}, retried={Retried}, exhausted={Exhausted}", values["{OriginalFormat}"]);
                Assert.Equal(1, values["Reconciled"]);
                Assert.Equal(2, values["Deleted"]);
                Assert.Equal(3, values["Retried"]);
                Assert.Equal(4, values["Exhausted"]);
            }
        }
        finally { await StopAndObserveAsync(reaper); }
    }

    [Fact]
    public async Task EmptySweep_DoesNotScheduleDiagnostic()
    {
        var calls = 0;
        var store = new SweepStore(false, empty: true);
        using var reaper = Create(store, new ProbeLogger((_, _, _) => Interlocked.Increment(ref calls)));
        await reaper.StartAsync(CancellationToken.None);
        try { await store.Reached.Task.WaitAsync(Deadline); }
        finally { await StopAndObserveAsync(reaper); }
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task RealHost_ErrorLoggerFailureDoesNotStopApplication()
    {
        var store = new SweepStore(true);
        var logger = new ProbeLogger((_, _, _) => throw new LogFailureException());
        using var host = new HostBuilder().ConfigureServices(services =>
        {
            services.AddHostedService(sp => Create(store, logger, sp.GetRequiredService<IHostApplicationLifetime>()));
        }).Build();
        await host.StartAsync().WaitAsync(Deadline);
        try
        {
            await store.Reached.Task.WaitAsync(Deadline);
            Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
        }
        finally { await host.StopAsync().WaitAsync(Deadline); }
    }

    [Theory]
    [InlineData("StopAsync")]
    [InlineData("Dispose")]
    [InlineData("ApplicationStopping")]
    public async Task ReaperShutdown_ClosesLogAdmissionWhileCallbackIsStillRunning(string operation)
    {
        using var lifetime = new TestLifetime();
        using var release = new ManualResetEventSlim();
        var entered = Signal();
        var exited = Signal();
        var logger = new ProbeLogger((_, _, _) => { entered.TrySetResult(); release.Wait(); exited.TrySetResult(); });
        var store = new SweepStore(false);
        using var reaper = Create(store, logger, lifetime);
        lifetime.Start();
        await reaper.StartAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(Deadline);
            await store.Reached.Task.WaitAsync(Deadline);
            var dispatcher = DispatcherProbe.ForReaper(reaper);
            if (operation == "StopAsync") await reaper.StopAsync(CancellationToken.None).WaitAsync(Deadline);
            else if (operation == "Dispose") reaper.Dispose();
            else lifetime.StopApplication();
            await reaper.ExecuteTask!.WaitAsync(Deadline);
            Assert.Equal(1, dispatcher.Active);
            var before = dispatcher.Dropped;
            dispatcher.TryLog(() => throw new InvalidOperationException("must not run after shutdown"));
            Assert.Equal(before + 1, dispatcher.Dropped);
            Assert.Equal(1, dispatcher.Active);
        }
        finally
        {
            release.Set();
            await StopAndObserveAsync(reaper);
            if (entered.Task.IsCompleted) await exited.Task.WaitAsync(Deadline);
        }
    }

    [Fact]
    public void Dispatcher_OneRetainedSlot_DropsBusyAndReentrantWork_RecoversAfterSettlement()
    {
        var queue = new Queue<Action>();
        var dispatcher = new DispatcherProbe(action => { queue.Enqueue(action); return true; });
        var calls = 0;
        dispatcher.TryLog(() => { calls++; dispatcher.TryLog(() => calls += 100); });
        dispatcher.TryLog(() => calls += 100);
        Assert.Equal(1, dispatcher.Active);
        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal(1, calls);
        Assert.Equal(2, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Active);
        dispatcher.TryLog(() => calls++);
        queue.Dequeue()();
        Assert.Equal(2, calls);
        Assert.Equal(0, dispatcher.Faulted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispatcher_SchedulerRejectionNeverRunsInline_AndReleasesSlot(bool throws)
    {
        var calls = 0;
        var dispatcher = new DispatcherProbe(_ => throws ? throw new InvalidOperationException("scheduler") : false);
        dispatcher.TryLog(() => calls++);
        dispatcher.TryLog(() => calls++);
        Assert.Equal(0, calls);
        Assert.Equal(0, dispatcher.Active);
        Assert.Equal(2, dispatcher.Dropped);
        Assert.Equal(0, dispatcher.Faulted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispatcher_CallbackFailureIncludingCancellationIsContained(bool cancellation)
    {
        var queue = new Queue<Action>();
        var dispatcher = new DispatcherProbe(action => { queue.Enqueue(action); return true; });
        dispatcher.TryLog(() => throw (cancellation ? new OperationCanceledException() : new LogFailureException()));
        queue.Dequeue()();
        Assert.Equal(1, dispatcher.Faulted);
        Assert.Equal(0, dispatcher.Active);
        var recovered = false;
        dispatcher.TryLog(() => recovered = true);
        queue.Dequeue()();
        Assert.True(recovered);
    }

    [Fact]
    public void Dispatcher_CloseRetainsQueuedWorkUntilCallbackSettlement_ThenNeverReopens()
    {
        var queue = new Queue<Action>();
        var calls = 0;
        var dispatcher = new DispatcherProbe(action => { queue.Enqueue(action); return true; });
        dispatcher.TryLog(() => calls++);
        dispatcher.Close();
        dispatcher.Close();
        Assert.Equal(1, dispatcher.Active);
        dispatcher.TryLog(() => calls++);
        queue.Dequeue()();
        Assert.Equal(0, dispatcher.Active);
        dispatcher.TryLog(() => calls++);
        Assert.Empty(queue);
        Assert.Equal(0, calls);
        Assert.Equal(3, dispatcher.Dropped);
    }

    [Fact]
    public async Task Dispatcher_CloseDoesNotReclaimRunningWork()
    {
        using var release = new ManualResetEventSlim();
        var entered = Signal();
        var dispatcher = new DispatcherProbe();
        dispatcher.TryLog(() => { entered.TrySetResult(); release.Wait(); });
        try
        {
            await entered.Task.WaitAsync(Deadline);
            dispatcher.Close();
            Assert.Equal(1, dispatcher.Active);
            dispatcher.TryLog(() => throw new LogFailureException());
            Assert.Equal(1, dispatcher.Dropped);
        }
        finally { release.Set(); }
        await WaitForSettlementAsync(dispatcher);
        Assert.Equal(0, dispatcher.Faulted);
    }

    [Fact]
    public async Task Dispatcher_ConcurrentAdmissionRetainsExactlyOneCallback()
    {
        var queue = new ConcurrentQueue<Action>();
        var dispatcher = new DispatcherProbe(action => { queue.Enqueue(action); return true; });
        var calls = 0;
        await Task.WhenAll(Enumerable.Range(0, 128).Select(_ => Task.Run(() => dispatcher.TryLog(() => Interlocked.Increment(ref calls))))).WaitAsync(Deadline);
        Assert.Single(queue);
        Assert.Equal(1, dispatcher.Active);
        Assert.Equal(127, dispatcher.Dropped);
        Assert.True(queue.TryDequeue(out var callback));
        callback();
        Assert.Equal(1, calls);
        Assert.Equal(0, dispatcher.Active);
    }

    [Theory]
    [InlineData("_dropped")]
    [InlineData("_faulted")]
    public void Dispatcher_DiagnosticCountersSaturate(string field)
    {
        var queue = new Queue<Action>();
        var dispatcher = new DispatcherProbe(action => { queue.Enqueue(action); return true; });
        dispatcher.SetCounter(field, long.MaxValue - 1);
        for (var index = 0; index < 2; index++)
        {
            dispatcher.TryLog(() => throw new LogFailureException());
            dispatcher.TryLog(() => { });
            queue.Dequeue()();
        }
        Assert.Equal(long.MaxValue, field == "_dropped" ? dispatcher.Dropped : dispatcher.Faulted);
    }

    private static DeveloperSessionCleanupReaper Create(SweepStore store, ILogger<DeveloperSessionCleanupReaper> logger, IHostApplicationLifetime? lifetime = null)
        => new(store, new DeveloperSessionCleanupOptions { ReaperPollIntervalSeconds = 0 }, logger, lifetime);

    private static async Task StopAndObserveAsync(DeveloperSessionCleanupReaper reaper)
    {
        // Red implementations can fault the Execute task. Observe only the injected logger failure
        // during teardown; assertions in the test body still require continued successful execution.
        try { await reaper.StopAsync(CancellationToken.None).WaitAsync(Deadline); }
        catch (LogFailureException) { }
        if (reaper.ExecuteTask is { } execution)
        {
            try { await execution.WaitAsync(Deadline); }
            catch (LogFailureException) { }
        }
    }

    private static async Task WaitForSettlementAsync(DispatcherProbe dispatcher)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (dispatcher.Active != 0) await Task.Delay(5, deadline.Token);
    }

    private sealed class SweepStore(bool fails, int stopAt = 2, Task? beforeSecond = null, bool empty = false) : IDeveloperSessionWorkspaceCleanup
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Reached { get; } = Signal();
        public Exception Failure { get; } = new InvalidOperationException("injected-sweep-failure");
        public async Task<DeveloperSessionCleanupSweepResult> ReapAsync(CancellationToken token)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 2 && beforeSecond is not null) await beforeSecond.WaitAsync(token);
            if (call >= stopAt)
            {
                Reached.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            if (fails) throw Failure;
            return empty ? new(0, 0, 0, 0) : new(1, 2, 3, 4);
        }
        public Task CleanupAsync(string workingPath, CancellationToken token) => throw new NotSupportedException();
        public Task<DeveloperSessionCleanupStatus> InspectAsync(CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class ProbeLogger(Action<LogLevel, object, Exception?> log) : ILogger<DeveloperSessionCleanupReaper>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => log(level, state!, exception);
    }

    private sealed class TestLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void Start() => _started.Cancel();
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() { _started.Dispose(); _stopping.Dispose(); }
    }

    private sealed class LogFailureException : Exception;

    // Reflection keeps these tests executable against the original revision before the narrow
    // production dispatcher exists; absence is a retained red result, not a compile-only test.
    private sealed class DispatcherProbe
    {
        private readonly object _instance;
        private readonly Type _type;
        public DispatcherProbe(Func<Action, bool>? enqueue = null)
        {
            _type = Assert.IsAssignableFrom<Type>(typeof(DeveloperSessionCleanupReaper).Assembly.GetType("CodingAgent.Api.Jobs.DeveloperSessionCleanupLogDispatcher"));
            _instance = Assert.IsAssignableFrom<object>(Activator.CreateInstance(_type,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                enqueue is null ? [] : new object[] { enqueue }, null));
        }
        private DispatcherProbe(object instance) { _instance = instance; _type = instance.GetType(); }
        public static DispatcherProbe ForReaper(DeveloperSessionCleanupReaper reaper)
        {
            var field = Assert.Single(typeof(DeveloperSessionCleanupReaper).GetFields(BindingFlags.Instance | BindingFlags.NonPublic),
                field => field.FieldType.Name == "DeveloperSessionCleanupLogDispatcher");
            return new(Assert.IsAssignableFrom<object>(field.GetValue(reaper)));
        }
        public long Active => Read("Active");
        public long Dropped => Read("Dropped");
        public long Faulted => Read("Faulted");
        private long Read(string name) => Assert.IsType<long>(_type.GetProperty(name)!.GetValue(_instance));
        public void TryLog(Action callback) => _type.GetMethod("TryLog")!.Invoke(_instance, new object[] { callback });
        public void Close() => _type.GetMethod("Close")!.Invoke(_instance, null);
        public void SetCounter(string name, long value) => _type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_instance, value);
    }
}
