using System.Diagnostics;
using System.Security.Principal;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Conversations;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class SqlServerConversationQueueContextTests
{
    private static readonly AsyncLocal<string?> RequestValue = new();
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(5);

    public static IEnumerable<object[]> LifecycleCases()
    {
        foreach (var outcome in new[] { "timeout", "grant", "cancel", "early-rearm", "rearm-throw", "rearm-false", "stale", "fifo" })
        foreach (var suppressed in new[] { false, true })
            yield return [outcome, suppressed];
    }

    public static IEnumerable<object[]> InitializationCases()
    {
        foreach (var failure in new[] { "create-throw", "arm-throw", "arm-false" })
        foreach (var suppressed in new[] { false, true })
            yield return [failure, suppressed];
    }

    public static IEnumerable<object[]> StoreCases()
    {
        foreach (var operation in new[] { "get", "add", "idempotent" })
        foreach (var tenant in new[] { false, true })
        foreach (var suppressed in new[] { false, true })
            yield return [operation, tenant, suppressed];
    }

    public static IEnumerable<object[]> NoTimerCases()
    {
        foreach (var operation in new[] { "fast-path", "full", "precancelled", "invalid-weight" })
        foreach (var suppressed in new[] { false, true })
            yield return [operation, suppressed];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualSystemTimer_CallbackDoesNotInheritRequestAuthority(bool suppressed)
    {
        var clock = new ProbeClock(real: true);
        var gate = new ConversationPayloadAdmissionGate(10, 1, 20, clock);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = InRequest("real", suppressed, () => gate.AcquireAsync(10, cleanup.Token).AsTask());
        try
        {
            await Assert.ThrowsAsync<ConversationPayloadAdmissionTimeoutException>(() => pending.WaitAsync(TestDeadline));
            var timer = Assert.Single(clock.Timers);
            await timer.FirstCallback.Task.WaitAsync(TestDeadline);
            Assert.NotEmpty(timer.Callbacks);
            // This observes a real System timer callback, not just a provider's suppression flag.
            Assert.All(timer.Callbacks, AssertNoRequestAuthority);
            AssertCreationIsolated(clock);
            Assert.Equal(1, timer.DisposeCalls);
            Assert.Equal(0, gate.QueuedOperations);
            Assert.False(cleanup.IsCancellationRequested);
        }
        finally { cleanup.Cancel(); await DrainAsync(pending); }
    }

    [Theory]
    [MemberData(nameof(LifecycleCases))]
    public async Task QueuedLifecycle_IsolatesTimerContextWithoutChangingOwnership(string outcome, bool suppressed)
    {
        var clock = new ProbeClock();
        var gate = new ConversationPayloadAdmissionGate(10, 2, 100, clock);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = InRequest("first", suppressed, () => gate.AcquireAsync(10, cleanup.Token).AsTask());
        Task<IDisposable>? second = null;
        IDisposable? granted = null;
        var timer = Assert.Single(clock.Timers);
        try
        {
            Assert.Equal(1, gate.QueuedOperations);
            switch (outcome)
            {
                case "timeout":
                    clock.Advance(100);
                    await timer.FireAsync();
                    await Assert.ThrowsAsync<ConversationPayloadAdmissionTimeoutException>(() => pending.WaitAsync(TestDeadline));
                    break;
                case "grant":
                    held.Dispose();
                    granted = await pending.WaitAsync(TestDeadline);
                    break;
                case "cancel":
                    cleanup.Cancel();
                    var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestDeadline));
                    Assert.Equal(cleanup.Token, cancelled.CancellationToken);
                    break;
                case "early-rearm":
                    clock.Advance(99);
                    await timer.FireAsync();
                    Assert.False(pending.IsCompleted);
                    Assert.Equal(TimeSpan.FromMilliseconds(1), timer.LastDueTime);
                    clock.Advance(1);
                    await timer.FireAsync();
                    await Assert.ThrowsAsync<ConversationPayloadAdmissionTimeoutException>(() => pending.WaitAsync(TestDeadline));
                    break;
                case "rearm-throw":
                case "rearm-false":
                    clock.Advance(50);
                    clock.ThrowChange = outcome == "rearm-throw";
                    clock.FalseChange = outcome == "rearm-false";
                    await timer.FireAsync();
                    var rearm = await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TestDeadline));
                    if (outcome == "rearm-throw") Assert.Same(clock.Failure, rearm);
                    else Assert.Equal("The conversation admission timer could not be armed.", rearm.Message);
                    break;
                case "stale":
                    held.Dispose();
                    granted = await pending.WaitAsync(TestDeadline);
                    clock.Advance(101);
                    await timer.FireAsync();
                    Assert.Same(granted, await pending.WaitAsync(TestDeadline));
                    Assert.False(cleanup.IsCancellationRequested);
                    break;
                case "fifo":
                    second = InRequest("second", suppressed, () => gate.AcquireAsync(1, cleanup.Token).AsTask());
                    Assert.Equal(2, gate.QueuedOperations);
                    held.Dispose();
                    granted = await pending.WaitAsync(TestDeadline);
                    Assert.False(second.IsCompleted);
                    Assert.Equal(1, gate.QueuedOperations);
                    granted.Dispose();
                    granted = await second.WaitAsync(TestDeadline);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(outcome));
            }
            Assert.Equal(0, gate.QueuedOperations);
            AssertCreationIsolated(clock);
            Assert.All(clock.Timers, item =>
            {
                Assert.Equal(1, item.DisposeCalls);
                Assert.All(item.Callbacks, AssertNoRequestAuthority);
            });
        }
        finally
        {
            clock.ThrowChange = false;
            clock.FalseChange = false;
            cleanup.Cancel();
            held.Dispose();
            granted?.Dispose();
            await DrainAsync(pending);
            if (second is not null) await DrainAsync(second);
        }
        using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
        Assert.Equal(outcome == "fifo" ? 2 : 1, clock.Timers.Count);
    }

    [Theory]
    [MemberData(nameof(InitializationCases))]
    public async Task TimerInitializationFailure_RestoresOnlyOwnedFlowAndPreservesPrimaryError(string failure, bool suppressed)
    {
        var clock = new ProbeClock
        {
            ThrowCreate = failure == "create-throw",
            ThrowChange = failure == "arm-throw",
            FalseChange = failure == "arm-false"
        };
        var gate = new ConversationPayloadAdmissionGate(10, 1, 100, clock);
        using var held = await gate.AcquireAsync(10, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = InRequest("initialization", suppressed, () => gate.AcquireAsync(10, cleanup.Token).AsTask());
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TestDeadline));
            if (failure != "arm-false") Assert.Same(clock.Failure, error);
            else Assert.Equal("The conversation admission timer could not be armed.", error.Message);
            Assert.Equal(0, gate.QueuedOperations);
            AssertCreationIsolated(clock);
            Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCalls));
            Assert.Equal(failure == "create-throw" ? 0 : 1, clock.Timers.Count);
        }
        finally { cleanup.Cancel(); held.Dispose(); await DrainAsync(pending); }
        using var recovered = await gate.AcquireAsync(10, CancellationToken.None);
        Assert.Single(clock.Creations);
    }

    [Theory]
    [MemberData(nameof(StoreCases))]
    public async Task SqlStore_QueuedReadWriteTimeoutHasNoRequestContextOrSqlOpen(string operation, bool tenant, bool suppressed)
    {
        var clock = new ProbeClock();
        var options = new AgentConversationOptions
        {
            Provider = "SqlServer", MaxContentUtf8Bytes = 1024, MaxPayloadUtf8Bytes = 4096,
            MaxReadBatchPayloadUtf8Bytes = 4096, MaxInFlightPayloadMemoryBytes = 24576,
            MaxQueuedPayloadOperations = 2, MaxPayloadQueueWaitMilliseconds = 100
        };
        var gate = new ConversationPayloadAdmissionGate(24576, 2, 100, clock);
        var opens = 0;
        var store = new SqlServerConversationMemory(
            "Server=synthetic-no-network;Database=synthetic;Integrated Security=true", options, gate,
            NullLogger<SqlServerConversationMemory>.Instance, _ =>
            {
                Interlocked.Increment(ref opens);
                throw new InvalidOperationException("Unexpected SQL open.");
            });
        var owner = tenant ? new AgentResourceOwner(new string('a', 64), new string('b', 64)) : AgentResourceOwner.LocalDevelopment;
        var entry = new ConversationEntry
        {
            Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), RunId = Guid.NewGuid(), Role = "user",
            Type = ConversationEntryType.AgentMessage, Content = "synthetic request", Sequence = 42,
            Timestamp = DateTimeOffset.UnixEpoch
        };
        var id = entry.Id;
        using var held = await gate.AcquireAsync(24576, CancellationToken.None);
        using var cleanup = new CancellationTokenSource();
        var pending = InRequest("store-" + operation, suppressed, () => ExecuteAsync());
        async Task ExecuteAsync()
        {
            switch (operation)
            {
                case "get": await store.GetAsync(owner, entry.ConversationId, cleanup.Token); break;
                case "add": await store.AddAsync(owner, entry, cleanup.Token); break;
                case "idempotent":
                    await store.AddIdempotentAsync(owner, entry,
                        new ConversationMessageIdempotency(new string('c', 64), new string('d', 64)), cleanup.Token);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }
        try
        {
            Assert.Equal(1, gate.QueuedOperations);
            clock.Advance(100);
            await Assert.Single(clock.Timers).FireAsync();
            await Assert.ThrowsAsync<ConversationPayloadAdmissionTimeoutException>(() => pending.WaitAsync(TestDeadline));
            Assert.Equal(0, opens);
            Assert.Equal(id, entry.Id);
            Assert.Equal(42, entry.Sequence);
            Assert.Equal(DateTimeOffset.UnixEpoch, entry.Timestamp);
            AssertCreationIsolated(clock);
            Assert.All(Assert.Single(clock.Timers).Callbacks, AssertNoRequestAuthority);
            Assert.Equal(1, Assert.Single(clock.Timers).DisposeCalls);
        }
        finally
        {
            cleanup.Cancel();
            try { await pending.WaitAsync(TestDeadline); } catch (Exception) { }
        }
    }

    [Theory]
    [MemberData(nameof(NoTimerCases))]
    public async Task NoTimerAdmission_DoesNotModifyCallerFlowOrCreateBackgroundWork(string operation, bool suppressed)
    {
        var clock = new ProbeClock();
        var gate = new ConversationPayloadAdmissionGate(10, 0, 100, clock);
        using var cleanup = new CancellationTokenSource();
        IDisposable? held = null;
        try
        {
            if (operation == "full") held = await gate.AcquireAsync(10, CancellationToken.None);
            if (operation == "precancelled") cleanup.Cancel();
            Task<IDisposable> pending = InRequest("no-timer", suppressed, () =>
            {
                try { return gate.AcquireAsync(operation == "invalid-weight" ? 0 : 10, cleanup.Token).AsTask(); }
                catch (Exception error) { return Task.FromException<IDisposable>(error); }
            });
            switch (operation)
            {
                case "fast-path": using (await pending.WaitAsync(TestDeadline)) { } break;
                case "full": await Assert.ThrowsAsync<ConversationPayloadAdmissionRejectedException>(() => pending.WaitAsync(TestDeadline)); break;
                case "precancelled":
                    var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestDeadline));
                    Assert.Equal(cleanup.Token, error.CancellationToken);
                    break;
                case "invalid-weight": await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => pending.WaitAsync(TestDeadline)); break;
                default: throw new ArgumentOutOfRangeException(nameof(operation));
            }
            Assert.Empty(clock.Creations);
            Assert.Empty(clock.Timers);
            Assert.Equal(0, gate.QueuedOperations);
        }
        finally { held?.Dispose(); cleanup.Cancel(); }
    }

    private static T InRequest<T>(string label, bool suppressed, Func<T> operation)
    {
        using var scope = new RequestScope(label);
        Assert.False(ExecutionContext.IsFlowSuppressed());
        T result;
        if (suppressed)
        {
            using (ExecutionContext.SuppressFlow())
            {
                result = operation();
                scope.AssertCurrent(expectedSuppressed: true);
            }
        }
        else
        {
            result = operation();
            scope.AssertCurrent(expectedSuppressed: false);
        }
        scope.AssertCurrent(expectedSuppressed: false);
        return result;
    }

    private static async Task DrainAsync(Task<IDisposable> pending)
    {
        try { (await pending.WaitAsync(TestDeadline)).Dispose(); } catch (Exception) { }
    }

    private static void AssertCreationIsolated(ProbeClock clock)
    {
        Assert.NotEmpty(clock.Creations);
        Assert.All(clock.Creations, creation =>
        {
            Assert.True(creation.FlowSuppressed, "Timer scheduling captured the request execution context.");
            // Suppression prevents propagation; it does not erase synchronous provider access.
            Assert.StartsWith("queue-request-", creation.Local, StringComparison.Ordinal);
            Assert.Equal(creation.Local, creation.Activity);
            Assert.Equal(creation.Local, creation.Principal);
        });
        Assert.All(clock.Timers, timer => Assert.False(timer.ContextCaptured));
    }

    private static void AssertNoRequestAuthority(AmbientSnapshot snapshot)
    {
        Assert.Null(snapshot.Local);
        Assert.Null(snapshot.Activity);
        Assert.DoesNotContain("queue-request-", snapshot.Principal ?? string.Empty, StringComparison.Ordinal);
    }

    private sealed record AmbientSnapshot(string? Local, string? Activity, string? Principal, bool FlowSuppressed)
    {
        internal static AmbientSnapshot Capture() => new(RequestValue.Value, System.Diagnostics.Activity.Current?.OperationName,
            Thread.CurrentPrincipal?.Identity?.Name, ExecutionContext.IsFlowSuppressed());
    }

    private sealed class RequestScope : IDisposable
    {
        private readonly string? _priorValue = RequestValue.Value;
        private readonly IPrincipal? _priorPrincipal = Thread.CurrentPrincipal;
        private readonly Activity _activity;
        private readonly string _label;
        internal RequestScope(string label)
        {
            _label = "queue-request-" + label;
            RequestValue.Value = _label;
            Thread.CurrentPrincipal = new GenericPrincipal(new GenericIdentity(_label), ["synthetic-only"]);
            _activity = new Activity(_label).Start();
        }
        internal void AssertCurrent(bool expectedSuppressed)
        {
            Assert.Equal(_label, RequestValue.Value);
            Assert.Same(_activity, Activity.Current);
            Assert.Equal(_label, Thread.CurrentPrincipal?.Identity?.Name);
            Assert.Equal(expectedSuppressed, ExecutionContext.IsFlowSuppressed());
        }
        public void Dispose()
        {
            _activity.Dispose();
            Thread.CurrentPrincipal = _priorPrincipal;
            RequestValue.Value = _priorValue;
        }
    }

    private sealed class ProbeClock(bool real = false) : TimeProvider
    {
        private long _timestamp;
        private readonly List<AmbientSnapshot> _creations = [];
        private readonly List<ProbeTimer> _timers = [];
        private readonly object _sync = new();
        internal bool ThrowCreate { get; init; }
        internal bool ThrowChange { get; set; }
        internal bool FalseChange { get; set; }
        internal Exception Failure { get; } = new InvalidOperationException("Synthetic timer provider failure.");
        internal IReadOnlyList<AmbientSnapshot> Creations { get { lock (_sync) return _creations.ToArray(); } }
        internal IReadOnlyList<ProbeTimer> Timers { get { lock (_sync) return _timers.ToArray(); } }
        public override long TimestampFrequency => real ? TimeProvider.System.TimestampFrequency : TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => real ? TimeProvider.System.GetTimestamp() : Interlocked.Read(ref _timestamp);
        internal void Advance(int milliseconds) => Interlocked.Add(ref _timestamp, TimeSpan.FromMilliseconds(milliseconds).Ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_sync) _creations.Add(AmbientSnapshot.Capture());
            Assert.Equal(Timeout.InfiniteTimeSpan, dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            if (ThrowCreate) throw Failure;
            var timer = new ProbeTimer(this, callback, state, real);
            lock (_sync) _timers.Add(timer);
            return timer;
        }

        internal sealed class ProbeTimer : ITimer
        {
            private readonly ProbeClock _clock;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private readonly ExecutionContext? _context = ExecutionContext.Capture();
            private readonly ITimer? _real;
            private readonly object _sync = new();
            private readonly List<AmbientSnapshot> _callbacks = [];
            private int _disposeCalls;
            internal bool ContextCaptured => _context is not null;
            internal int DisposeCalls => Volatile.Read(ref _disposeCalls);
            internal TimeSpan LastDueTime { get; private set; }
            internal TaskCompletionSource FirstCallback { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal IReadOnlyList<AmbientSnapshot> Callbacks { get { lock (_sync) return _callbacks.ToArray(); } }
            internal ProbeTimer(ProbeClock clock, TimerCallback callback, object? state, bool real)
            {
                _clock = clock;
                _callback = callback;
                _state = state;
                if (real) _real = TimeProvider.System.CreateTimer(static state => ((ProbeTimer)state!).InvokeCallback(),
                    this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            private void InvokeCallback()
            {
                lock (_sync) _callbacks.Add(AmbientSnapshot.Capture());
                try { _callback(_state); }
                finally { FirstCallback.TrySetResult(); }
            }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                if (_clock.ThrowChange) throw _clock.Failure;
                if (_clock.FalseChange) return false;
                LastDueTime = dueTime;
                return _real?.Change(dueTime, period) ?? true;
            }
            internal async Task FireAsync()
            {
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ThreadPool.UnsafeQueueUserWorkItem(static work =>
                {
                    try
                    {
                        if (work.Timer._context is { } context)
                            ExecutionContext.Run(context, static state => ((ProbeTimer)state!).InvokeCallback(), work.Timer);
                        else work.Timer.InvokeCallback();
                        work.Completed.TrySetResult();
                    }
                    catch (Exception error) { work.Completed.TrySetException(error); }
                }, (Timer: this, Completed: completed), preferLocal: false);
                await completed.Task.WaitAsync(TestDeadline);
            }
            public void Dispose()
            {
                Interlocked.Increment(ref _disposeCalls);
                _real?.Dispose();
            }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
