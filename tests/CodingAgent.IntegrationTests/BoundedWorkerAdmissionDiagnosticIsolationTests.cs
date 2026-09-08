using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using CodingAgent.Api.Jobs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class BoundedWorkerAdmissionDiagnosticIsolationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private const string FailureTemplate = "Worker runtime admission check failed unexpectedly with {ExceptionType} and was denied.";
    private const string TimeoutTemplate = "Worker runtime admission check exceeded the configured {TimeoutMilliseconds} ms deadline and was denied.";
    private const string LateTemplate = "Timed-out Worker runtime admission check later failed with {ExceptionType}; the outcome remained denied.";
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task BlockedFailureLogger_DoesNotDelayUnavailableDecisionOrRecovery(int failureKind)
    {
        var blocker = new LogBlocker();
        var inner = new SequenceGate((_, _) => Task.FromException<WorkerExecutionAdmissionDecision>(Failure(failureKind)));
        var gate = Create(inner, blocker.Logger);
        var check = gate.CheckAsync();
        try
        {
            await blocker.Entered.Task.WaitAsync(Deadline);
            AssertDenied(await check.WaitAsync(Deadline), "runtime-gate-unavailable");
            await WaitForFlightRetirementAsync(gate);
            Assert.True((await gate.CheckAsync().WaitAsync(Deadline)).CanAcceptWork);
            Assert.Equal(2, inner.Calls);
            Assert.False(blocker.Exited.Task.IsCompleted);
            Assert.Single(blocker.Entries);
        }
        finally
        {
            await blocker.ReleaseAsync();
            await check.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
        }
    }

    [Fact]
    public async Task BlockedTimeoutWarning_DoesNotDelayCooperativeCancellation()
    {
        var blocker = new LogBlocker();
        var cancelled = Signal();
        var first = new TaskCompletionSource<WorkerExecutionAdmissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new SequenceGate(async (_, token) =>
        {
            try
            {
                return await first.Task.WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancelled.TrySetResult();
                throw;
            }
        });
        var clock = new ManualDeadline();
        var gate = Create(inner, blocker.Logger, clock);
        var check = gate.CheckAsync();
        var fire = await StartTimeoutAsync(clock, inner);
        try
        {
            AssertDenied(await check.WaitAsync(Deadline), BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode);
            await blocker.Entered.Task.WaitAsync(Deadline);
            await cancelled.Task.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
            Assert.True((await gate.CheckAsync().WaitAsync(Deadline)).CanAcceptWork);
            Assert.False(blocker.Exited.Task.IsCompleted);
        }
        finally
        {
            first.TrySetResult(Accepted());
            await blocker.ReleaseAsync();
            await fire.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedTimeoutWarning_PreservesSinglePhysicalFlightAndLateDenial_ThenAllowsRecovery(bool lateFault)
    {
        var blocker = new LogBlocker();
        var first = new TaskCompletionSource<WorkerExecutionAdmissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new SequenceGate((_, _) => first.Task);
        var clock = new ManualDeadline();
        var gate = Create(inner, blocker.Logger, clock);
        var check = gate.CheckAsync();
        var fire = await StartTimeoutAsync(clock, inner);
        try
        {
            var denied = await check.WaitAsync(Deadline);
            AssertDenied(denied, BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode);
            await blocker.Entered.Task.WaitAsync(Deadline);
            var repeated = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => gate.CheckAsync())).WaitAsync(Deadline);
            Assert.All(repeated, result => Assert.Same(denied, result));
            Assert.Equal(1, inner.Calls);
            if (lateFault) first.TrySetException(Failure(0));
            else first.TrySetResult(Accepted());
            await WaitForFlightRetirementAsync(gate);
            Assert.True((await gate.CheckAsync().WaitAsync(Deadline)).CanAcceptWork);
            Assert.Equal(2, inner.Calls);
            Assert.Same(denied, await check);
            Assert.False(blocker.Exited.Task.IsCompleted);
            Assert.Single(blocker.Entries);
        }
        finally
        {
            first.TrySetResult(Accepted());
            await blocker.ReleaseAsync();
            await fire.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
        }
    }

    [Fact]
    public async Task BlockedLateFaultLogger_DoesNotRetainPhysicallySettledAdmissionFlight()
    {
        var blocker = new LogBlocker(entry => entry.Template == LateTemplate);
        var first = new TaskCompletionSource<WorkerExecutionAdmissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new SequenceGate((_, _) => first.Task);
        var clock = new ManualDeadline();
        var gate = Create(inner, blocker.Logger, clock);
        var check = gate.CheckAsync();
        var fire = await StartTimeoutAsync(clock, inner);
        try
        {
            var denied = await check.WaitAsync(Deadline);
            AssertDenied(denied, BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode);
            await fire.WaitAsync(Deadline);
            await WaitUntilAsync(() => blocker.Entries.Count == 1);
            await WaitForDiagnosticSettlementAsync(gate);
            first.TrySetException(Failure(0));
            await blocker.Entered.Task.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
            Assert.True((await gate.CheckAsync().WaitAsync(Deadline)).CanAcceptWork);
            Assert.Same(denied, await check);
            Assert.False(blocker.Exited.Task.IsCompleted);
            Assert.Equal(2, inner.Calls);
        }
        finally
        {
            first.TrySetResult(Accepted());
            await blocker.ReleaseAsync();
            await fire.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
        }
    }

    [Fact]
    public async Task CallerCancellation_StillReleasesWaiterWhileDiagnosticIsRetained()
    {
        var blocker = new LogBlocker();
        var first = new TaskCompletionSource<WorkerExecutionAdmissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new SequenceGate((_, _) => first.Task);
        var gate = Create(inner, blocker.Logger);
        using var cancellation = new CancellationTokenSource();
        var check = gate.CheckAsync(cancellation.Token);
        await inner.Started.Task.WaitAsync(Deadline);
        var surviving = gate.CheckAsync();
        cancellation.Cancel();
        first.TrySetException(Failure(0));
        try
        {
            await blocker.Entered.Task.WaitAsync(Deadline);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(Deadline));
            Assert.Equal(1, inner.Calls);
        }
        finally
        {
            await blocker.ReleaseAsync();
            AssertDenied(await surviving.WaitAsync(Deadline), "runtime-gate-unavailable");
            await WaitForFlightRetirementAsync(gate);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ThrowingLogger_PreservesDenialAndSubsequentRecovery(int failureKind)
    {
        var entered = Signal();
        var logger = new ProbeLogger(_ => { entered.TrySetResult(); throw Failure(failureKind); });
        var inner = new SequenceGate((_, _) => Task.FromException<WorkerExecutionAdmissionDecision>(Failure(0)));
        var gate = Create(inner, logger);
        AssertDenied(await gate.CheckAsync().WaitAsync(Deadline), "runtime-gate-unavailable");
        await entered.Task.WaitAsync(Deadline);
        await WaitForFlightRetirementAsync(gate);
        await WaitForDiagnosticSettlementAsync(gate);
        Assert.True((await gate.CheckAsync().WaitAsync(Deadline)).CanAcceptWork);
        Assert.Equal(2, inner.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OperationalLogs_PreserveExactTemplatesLevelsAndSanitizedPayloads(int scenario)
    {
        var entries = new ConcurrentQueue<LogEntry>();
        var first = new TaskCompletionSource<WorkerExecutionAdmissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new SequenceGate((_, _) => first.Task);
        var clock = new ManualDeadline();
        var gate = Create(inner, new ProbeLogger(entries.Enqueue), clock);
        var check = gate.CheckAsync();
        Task fire = Task.CompletedTask;
        try
        {
            await inner.Started.Task.WaitAsync(Deadline);
            if (scenario == 0) first.TrySetException(Failure(0));
            else fire = await StartTimeoutAsync(clock, inner);
            var denied = await check.WaitAsync(Deadline);
            AssertDenied(denied, scenario == 0 ? "runtime-gate-unavailable" : BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode);
            await WaitUntilAsync(() => entries.Count == 1);
            await WaitForDiagnosticSettlementAsync(gate);
            if (scenario == 2)
            {
                first.TrySetException(Failure(0));
                await WaitUntilAsync(() => entries.Count == 2);
            }
            else first.TrySetResult(Accepted());
            await WaitForFlightRetirementAsync(gate);
            await WaitForDiagnosticSettlementAsync(gate);
            var rows = entries.ToArray();
            if (scenario == 0) AssertFailurePayload(rows[0], FailureTemplate, LogLevel.Error);
            else
            {
                Assert.Equal(TimeoutTemplate, rows[0].Template);
                Assert.Equal(LogLevel.Warning, rows[0].Level);
                Assert.Null(rows[0].Exception);
                Assert.Equal(0, rows[0].EventId.Id);
                Assert.Equal(60000d, rows[0].Values["TimeoutMilliseconds"]);
                Assert.Equal(new[] { "TimeoutMilliseconds", "{OriginalFormat}" }, rows[0].Values.Keys.OrderBy(key => key, StringComparer.Ordinal));
                if (scenario == 2) AssertFailurePayload(rows[1], LateTemplate, LogLevel.Warning);
            }
            Assert.Equal(scenario == 2 ? 2 : 1, rows.Length);
        }
        finally
        {
            first.TrySetResult(Accepted());
            await fire.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
            await WaitForDiagnosticSettlementAsync(gate);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultDispatch_DoesNotFlowAmbientContext_EvenWhenFlowAlreadySuppressed(bool alreadySuppressed)
    {
        var ambient = new AsyncLocal<string?> { Value = "private-admission-scope" };
        using var activity = new Activity("private-admission-trace").Start();
        var observed = new TaskCompletionSource<(string?, Activity?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = Create(new SequenceGate((_, _) => Task.FromResult(Accepted())), NullLogger<BoundedWorkerExecutionAdmissionGate>.Instance);
        Action log = () => observed.TrySetResult((ambient.Value, Activity.Current));
        if (alreadySuppressed)
        {
            using (ExecutionContext.SuppressFlow()) Dispatch(gate, log);
        }
        else Dispatch(gate, log);
        var captured = await observed.Task.WaitAsync(Deadline);
        await WaitForDiagnosticSettlementAsync(gate);
        Assert.Null(captured.Item1);
        Assert.Null(captured.Item2);
        Assert.Equal("private-admission-scope", ambient.Value);
        Assert.Same(activity, Activity.Current);
        Assert.False(ExecutionContext.IsFlowSuppressed());
    }

    [Fact]
    public async Task Dispatch_ConcurrentAdmissionRetainsOnlyOneQueuedCallback()
    {
        var queued = new ConcurrentQueue<Action>();
        var schedules = 0;
        var calls = 0;
        var gate = CreateWithScheduler(action => { Interlocked.Increment(ref schedules); queued.Enqueue(action); return true; });
        await Task.WhenAll(Enumerable.Range(0, 128).Select(_ => Task.Run(() => Dispatch(gate, () => Interlocked.Increment(ref calls))))).WaitAsync(Deadline);
        Assert.Equal(1, Volatile.Read(ref schedules));
        Assert.Single(queued);
        Assert.Equal(0, Volatile.Read(ref calls));
        RunNext(queued);
        Dispatch(gate, () => Interlocked.Increment(ref calls));
        Assert.Single(queued);
        RunNext(queued);
        Assert.Equal(2, calls);
        Assert.Equal(2, schedules);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatch_RunningCallbackRetainsCapacityUntilPhysicalSettlement(bool faultAfterRelease)
    {
        var queued = new ConcurrentQueue<Action>();
        var gate = CreateWithScheduler(action => { queued.Enqueue(action); return true; });
        var entered = Signal();
        var release = Signal();
        Dispatch(gate, () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            if (faultAfterRelease) throw Failure(0);
        });
        var running = Task.Run(() => RunNext(queued));
        try
        {
            await entered.Task.WaitAsync(Deadline);
            for (var i = 0; i < 64; i++) Dispatch(gate, () => { });
            Assert.Empty(queued);
            Assert.False(running.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await running.WaitAsync(Deadline);
        }
        var delivered = false;
        Dispatch(gate, () => delivered = true);
        RunNext(queued);
        Assert.True(delivered);
    }

    [Fact]
    public void Dispatch_ReentrantLoggerDropsNestedDiagnosticWithoutRecursion()
    {
        var queued = new ConcurrentQueue<Action>();
        var gate = CreateWithScheduler(action => { queued.Enqueue(action); return true; });
        var nested = false;
        Dispatch(gate, () => Dispatch(gate, () => nested = true));
        RunNext(queued);
        Assert.False(nested);
        Assert.Empty(queued);
        Dispatch(gate, () => nested = true);
        RunNext(queued);
        Assert.True(nested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispatch_SchedulerRejectionOrFaultNeverFallsBackInline_AndCapacityRecovers(bool schedulerThrows)
    {
        var queued = new ConcurrentQueue<Action>();
        var attempts = 0;
        var calls = 0;
        var gate = CreateWithScheduler(action =>
        {
            if (++attempts == 1)
            {
                if (schedulerThrows) throw Failure(0);
                return false;
            }
            queued.Enqueue(action);
            return true;
        });
        Dispatch(gate, () => calls++);
        Assert.Equal(0, calls);
        Assert.Empty(queued);
        Dispatch(gate, () => calls++);
        Assert.Equal(0, calls);
        RunNext(queued);
        Assert.Equal(1, calls);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Dispatch_CapacityIsAcquiredBeforeEnteringScheduler()
    {
        var entered = Signal();
        var release = Signal();
        var attempts = 0;
        var calls = 0;
        var gate = CreateWithScheduler(_ =>
        {
            Interlocked.Increment(ref attempts);
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return false;
        });
        var first = Task.Run(() => Dispatch(gate, () => Interlocked.Increment(ref calls)));
        try
        {
            await entered.Task.WaitAsync(Deadline);
            for (var i = 0; i < 64; i++) Dispatch(gate, () => Interlocked.Increment(ref calls));
            Assert.Equal(1, Volatile.Read(ref attempts));
            Assert.Equal(0, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(Deadline);
        }
        Dispatch(gate, () => calls++);
        Assert.Equal(2, attempts);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Dispatch_CallbackFaultReleasesCapacityWithoutRecursiveDiagnostics(int failureKind)
    {
        var queued = new ConcurrentQueue<Action>();
        var gate = CreateWithScheduler(action => { queued.Enqueue(action); return true; });
        Dispatch(gate, () => throw Failure(failureKind));
        RunNext(queued);
        Assert.Empty(queued);
        var delivered = false;
        Dispatch(gate, () => delivered = true);
        RunNext(queued);
        Assert.True(delivered);
    }

    [Fact]
    public void Dispatch_RetainedCapacityIsPerInstance_NotProcessGlobal()
    {
        var queued = new ConcurrentQueue<Action>();
        var first = CreateWithScheduler(action => { queued.Enqueue(action); return true; });
        var second = CreateWithScheduler(action => { queued.Enqueue(action); return true; });
        var calls = 0;
        Dispatch(first, () => calls++);
        Dispatch(first, () => calls++);
        Dispatch(second, () => calls++);
        Dispatch(second, () => calls++);
        Assert.Equal(2, queued.Count);
        RunNext(queued);
        RunNext(queued);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedFailureDiagnostic_RetainsOnlyExceptionType_NotProviderException(bool late)
    {
        var queued = new ConcurrentQueue<Action>();
        var entries = new ConcurrentQueue<LogEntry>();
        var first = new TaskCompletionSource<WorkerExecutionAdmissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new SequenceGate((_, _) => first.Task);
        var clock = new ManualDeadline();
        var gate = CreateWithScheduler(action => { queued.Enqueue(action); return true; }, inner, new ProbeLogger(entries.Enqueue), clock);
        var check = gate.CheckAsync();
        Task fire = Task.CompletedTask;
        try
        {
            await inner.Started.Task.WaitAsync(Deadline);
            if (late)
            {
                fire = await StartTimeoutAsync(clock, inner);
                AssertDenied(await check.WaitAsync(Deadline), BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode);
                await WaitUntilAsync(() => !queued.IsEmpty);
                RunNext(queued);
            }
            first.TrySetException(Failure(0));
            await check.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
            await WaitUntilAsync(() => !queued.IsEmpty);
            Assert.True(queued.TryPeek(out var callback));
            AssertNoExceptionInCallbackClosures(callback!);
            RunNext(queued);
            AssertFailurePayload(entries.Last(), late ? LateTemplate : FailureTemplate, late ? LogLevel.Warning : LogLevel.Error);
        }
        finally
        {
            first.TrySetResult(Accepted());
            await fire.WaitAsync(Deadline);
            await WaitForFlightRetirementAsync(gate);
            while (queued.TryDequeue(out var callback)) callback();
        }
    }

    private static BoundedWorkerExecutionAdmissionGate Create(
        IWorkerExecutionAdmissionGate inner,
        ILogger<BoundedWorkerExecutionAdmissionGate> logger,
        TimeProvider? clock = null) => new(inner, TimeSpan.FromMinutes(1), clock ?? TimeProvider.System, logger);

    private static BoundedWorkerExecutionAdmissionGate CreateWithScheduler(
        Func<Action, bool> enqueue,
        IWorkerExecutionAdmissionGate? inner = null,
        ILogger<BoundedWorkerExecutionAdmissionGate>? logger = null,
        TimeProvider? clock = null)
    {
        var constructor = typeof(BoundedWorkerExecutionAdmissionGate).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(IWorkerExecutionAdmissionGate), typeof(TimeSpan), typeof(TimeProvider), typeof(ILogger<BoundedWorkerExecutionAdmissionGate>), typeof(Func<Action, bool>)], null);
        Assert.NotNull(constructor);
        return (BoundedWorkerExecutionAdmissionGate)constructor.Invoke(
            [inner ?? new SequenceGate((_, _) => Task.FromResult(Accepted())), TimeSpan.FromMinutes(1), clock ?? TimeProvider.System, logger ?? NullLogger<BoundedWorkerExecutionAdmissionGate>.Instance, enqueue]);
    }

    private static void Dispatch(BoundedWorkerExecutionAdmissionGate gate, Action callback)
    {
        var method = typeof(BoundedWorkerExecutionAdmissionGate).GetMethod("TryLog", BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(method.IsStatic ? null : gate, [callback]);
    }

    private static async Task<Task> StartTimeoutAsync(ManualDeadline clock, SequenceGate inner)
    {
        await inner.Started.Task.WaitAsync(Deadline);
        await clock.Ready.Task.WaitAsync(Deadline);
        return Task.Run(clock.Fire);
    }

    private static async Task WaitForFlightRetirementAsync(BoundedWorkerExecutionAdmissionGate gate)
    {
        var type = typeof(BoundedWorkerExecutionAdmissionGate);
        var sync = type.GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gate)!;
        var flight = type.GetField("_inFlightCheck", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await WaitUntilAsync(() => { lock (sync) return flight.GetValue(gate) is null; });
    }

    private static async Task WaitForDiagnosticSettlementAsync(BoundedWorkerExecutionAdmissionGate gate)
    {
        // The original implementation has no queued diagnostic slot; keep operational red tests executable there.
        var retained = typeof(BoundedWorkerExecutionAdmissionGate).GetField("_diagnosticRetained", BindingFlags.Instance | BindingFlags.NonPublic);
        if (retained is not null) await WaitUntilAsync(() => (int)retained.GetValue(gate)! == 0);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var started = Stopwatch.StartNew();
        while (!predicate())
        {
            if (started.Elapsed >= Deadline) throw new TimeoutException("Test synchronization deadline elapsed.");
            await Task.Delay(5);
        }
    }

    private static void RunNext(ConcurrentQueue<Action> queued)
    {
        Assert.True(queued.TryDequeue(out var callback));
        callback();
    }

    private static void AssertDenied(WorkerExecutionAdmissionDecision decision, string reason)
    {
        Assert.False(decision.CanAcceptWork);
        Assert.Equal(reason, decision.ReasonCode);
        Assert.Equal(BoundedWorkerExecutionAdmissionGate.TimeoutRetryAfter, decision.RetryAfter);
    }

    private static void AssertFailurePayload(LogEntry entry, string template, LogLevel level)
    {
        Assert.Equal(template, entry.Template);
        Assert.Equal(level, entry.Level);
        Assert.Equal(0, entry.EventId.Id);
        Assert.Null(entry.Exception);
        Assert.Equal(typeof(InvalidOperationException).FullName, entry.Values["ExceptionType"]);
        Assert.Equal(new[] { "ExceptionType", "{OriginalFormat}" }, entry.Values.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.DoesNotContain("private-provider-detail", entry.Rendered, StringComparison.Ordinal);
    }

    private static void AssertNoExceptionInCallbackClosures(Delegate callback)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        void Visit(object? value)
        {
            if (value is null || !seen.Add(value)) return;
            Assert.False(value is Exception, "A queued logging closure retained a raw provider exception.");
            if (value is Delegate action)
            {
                foreach (var item in action.GetInvocationList()) Visit(item.Target);
            }
            else if (value.GetType().IsDefined(typeof(CompilerGeneratedAttribute), false))
            {
                foreach (var field in value.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) Visit(field.GetValue(value));
            }
        }
        Visit(callback);
    }

    private static WorkerExecutionAdmissionDecision Accepted() => WorkerExecutionAdmissionDecision.Accepted("recovered-gate-verified");
    private static Exception Failure(int kind) => kind switch
    {
        0 => new InvalidOperationException("private-provider-detail"),
        1 => new OperationCanceledException("private-provider-detail"),
        _ => new AggregateException("private-provider-detail", new InvalidOperationException("private-provider-detail"))
    };

    private sealed class SequenceGate(Func<int, CancellationToken, Task<WorkerExecutionAdmissionDecision>> first) : IWorkerExecutionAdmissionGate
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Started { get; } = Signal();
        public Task<WorkerExecutionAdmissionDecision> CheckAsync(CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call != 1) return Task.FromResult(Accepted());
            var result = first(call, cancellationToken);
            Started.TrySetResult();
            return result;
        }
    }

    private sealed class ManualDeadline : TimeProvider
    {
        private TimerCallback? _callback;
        private object? _state;
        public TaskCompletionSource Ready { get; } = Signal();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            Ready.TrySetResult();
            return new DeadlineTimer();
        }
        public void Fire() => _callback!(_state);
        private sealed class DeadlineTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed record LogEntry(LogLevel Level, EventId EventId, Exception? Exception, Dictionary<string, object?> Values, string Rendered)
    {
        public string Template => (string)Values["{OriginalFormat}"]!;
    }

    private sealed class ProbeLogger(Action<LogEntry> observe) : ILogger<BoundedWorkerExecutionAdmissionGate>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => observe(new LogEntry(logLevel, eventId, exception,
                ((IEnumerable<KeyValuePair<string, object?>>)(object)state!).ToDictionary(item => item.Key, item => item.Value), formatter(state, exception)));
    }

    private sealed class LogBlocker
    {
        private readonly TaskCompletionSource _release = Signal();
        public TaskCompletionSource Entered { get; } = Signal();
        public TaskCompletionSource Exited { get; } = Signal();
        public ConcurrentQueue<LogEntry> Entries { get; } = new();
        public ProbeLogger Logger { get; }
        public LogBlocker(Func<LogEntry, bool>? shouldBlock = null)
        {
            Logger = new ProbeLogger(entry =>
            {
                Entries.Enqueue(entry);
                if (shouldBlock is not null && !shouldBlock(entry)) return;
                Entered.TrySetResult();
                try { _release.Task.GetAwaiter().GetResult(); }
                finally { Exited.TrySetResult(); }
            });
        }
        public async Task ReleaseAsync()
        {
            _release.TrySetResult();
            if (Entered.Task.IsCompleted) await Exited.Task.WaitAsync(Deadline);
        }
    }
}
