using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIAdmissionRejectionLockIsolationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false, "snapshot", false)]
    [InlineData(false, "snapshot", true)]
    [InlineData(false, "release", false)]
    [InlineData(false, "release", true)]
    [InlineData(false, "cancel", false)]
    [InlineData(false, "cancel", true)]
    [InlineData(true, "snapshot", false)]
    [InlineData(true, "snapshot", true)]
    [InlineData(true, "release", false)]
    [InlineData(true, "release", true)]
    [InlineData(true, "cancel", false)]
    [InlineData(true, "cancel", true)]
    public async Task QueueFullListener_DoesNotOwnBudgetMonitor_OrBlockIndependentWork(
        bool response, string operation, bool observerThrows)
    {
        await using var f = new BudgetFixture(response);
        await f.FillAsync(growth: false);
        using var probe = new RejectionProbe(f, "queue-full", observerThrows);
        Task<Exception?>? rejection = null;
        Task<Snapshot>? independent = null;
        try
        {
            rejection = Task.Run(() => Record.ExceptionAsync(async () =>
            {
                using var unexpected = await f.AcquireAsync(1, CancellationToken.None);
            }));
            await probe.Entered.Task.WaitAsync(Limit);
            independent = RunIndependent(() =>
            {
                if (operation == "release") f.Holder!.Dispose();
                else if (operation == "cancel") f.Cancellation.Cancel();
                return f.Snapshot();
            });

            // This is the actual monitor on the live rejection callback stack, not a production seam.
            Assert.False(probe.OwnsBudgetMonitor, "rejection listener owns the budget monitor");
            var snapshot = await independent.WaitAsync(Limit);
            Assert.Equal(operation switch
            {
                "release" => new Snapshot(5, 0),
                "cancel" => new Snapshot(10, 0),
                _ => new Snapshot(10, 1)
            }, snapshot);
            Assert.False(rejection.IsCompleted);
            await f.AssertHeadAsync(operation == "release", operation == "cancel");

            probe.Release();
            var error = await rejection.WaitAsync(Limit);
            if (response)
            {
                var failure = Assert.IsType<OpenAIResponseBufferAdmissionRejectedException>(error);
                Assert.Equal(OpenAIResponseBufferAdmissionFailure.QueueFull, failure.Failure);
                Assert.Equal(1, failure.RequestedBytes);
                Assert.Equal(10, failure.CapacityBytes);
                Assert.Equal("OpenAI response buffer admission queue is full while reserving 1 bytes " +
                    "from the frozen 10 byte process budget after provider response headers.", failure.Message);
            }
            else
            {
                var failure = Assert.IsType<OpenAIRequestBufferAdmissionRejectedException>(error);
                Assert.Equal(OpenAIRequestBufferAdmissionFailure.QueueFull, failure.Failure);
                Assert.Equal(1, failure.RequestedBytes);
                Assert.Equal(10, failure.CapacityBytes);
                Assert.Equal("OpenAI request buffer admission queue is full while reserving 1 bytes " +
                    "from the frozen 10 byte process budget before network dispatch.", failure.Message);
            }
            probe.AssertSingleTarget();
        }
        finally
        {
            probe.Release();
            if (rejection is not null) _ = await rejection.WaitAsync(Limit);
            if (independent is not null) _ = await independent.WaitAsync(Limit);
        }
    }

    [Theory]
    [InlineData("snapshot", false)]
    [InlineData("snapshot", true)]
    [InlineData("release-other", false)]
    [InlineData("release-other", true)]
    [InlineData("release-owner", false)]
    [InlineData("release-owner", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    [InlineData("grow-other", false)]
    [InlineData("grow-other", true)]
    public async Task GrowthRejectionListener_DoesNotBlockPeers_OrRetryAfterStateChanges(
        string operation, bool observerThrows)
    {
        await using var f = new BudgetFixture(response: false);
        await f.FillAsync(growth: true);
        using var probe = new RejectionProbe(f, "capacity-growth", observerThrows);
        Task<bool>? rejection = null;
        Task<Snapshot>? independent = null;
        try
        {
            rejection = Task.Run(() => f.Request!.TryReserveAdditional(
                (OpenAIRequestBufferLease)f.Holder!, 3));
            await probe.Entered.Task.WaitAsync(Limit);
            independent = RunIndependent(() =>
            {
                switch (operation)
                {
                    case "release-other": f.Other!.Dispose(); break;
                    case "release-owner": f.Holder!.Dispose(); break;
                    case "cancel": f.Cancellation.Cancel(); break;
                    case "grow-other":
                        Assert.True(f.Request!.TryReserveAdditional((OpenAIRequestBufferLease)f.Other!, 1));
                        break;
                }
                return f.Snapshot();
            });

            Assert.False(probe.OwnsBudgetMonitor, "rejection listener owns the budget monitor");
            var snapshot = await independent.WaitAsync(Limit);
            Assert.Equal(operation switch
            {
                "release-other" => new Snapshot(10, 0),
                "release-owner" => new Snapshot(6, 0),
                "cancel" => new Snapshot(8, 0),
                "grow-other" => new Snapshot(9, 1),
                _ => new Snapshot(8, 1)
            }, snapshot);
            Assert.False(rejection.IsCompleted);
            await f.AssertHeadAsync(operation.StartsWith("release-", StringComparison.Ordinal), operation == "cancel");

            probe.Release();
            Assert.False(await rejection.WaitAsync(Limit));
            Assert.Equal(snapshot, f.Snapshot());
            probe.AssertSingleTarget();
        }
        finally
        {
            probe.Release();
            if (rejection is not null) _ = await rejection.WaitAsync(Limit);
            if (independent is not null) _ = await independent.WaitAsync(Limit);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 4)]
    [InlineData(true, 0)]
    [InlineData(true, 4)]
    public async Task FastPathReservations_DoNotNotifyRejectionListeners(bool response, int bytes)
    {
        await using var f = new BudgetFixture(response);
        using var probe = new RejectionProbe(f, "queue-full", observerThrows: true);
        using (await f.AcquireAsync(bytes, CancellationToken.None).WaitAsync(Limit))
            Assert.Equal(new Snapshot(bytes, 0), f.Snapshot());
        Assert.Equal(new Snapshot(0, 0), f.Snapshot());
        Assert.Empty(probe.Measurements);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("disposed")]
    [InlineData("zero")]
    public async Task InvalidGrowthPreservesValidation_WithoutRejectionCallbacks(string invalid)
    {
        await using var f = new BudgetFixture(response: false);
        await using var foreign = new BudgetFixture(response: false);
        using var localLease = (OpenAIRequestBufferLease)await f.AcquireAsync(1, CancellationToken.None);
        using var foreignLease = (OpenAIRequestBufferLease)await foreign.AcquireAsync(1, CancellationToken.None);
        using var probe = new RejectionProbe(f, "capacity-growth", observerThrows: true);
        if (invalid == "foreign")
            Assert.Throws<InvalidOperationException>(() => f.Request!.TryReserveAdditional(foreignLease, 1));
        else if (invalid == "disposed")
        {
            localLease.Dispose();
            Assert.Throws<ObjectDisposedException>(() => f.Request!.TryReserveAdditional(localLease, 1));
        }
        else
            Assert.Throws<ArgumentOutOfRangeException>(() => f.Request!.TryReserveAdditional(localLease, 0));
        Assert.Empty(probe.Measurements);
    }

    private static Task<Snapshot> RunIndependent(Func<Snapshot> action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private readonly record struct Snapshot(long Reserved, int Waiting);

    private sealed class BudgetFixture : IAsyncDisposable
    {
        public OpenAIRequestBufferBudget? Request { get; }
        private OpenAIResponseBufferBudget? Response { get; }
        public object Sync { get; }
        public string InstrumentName { get; }
        public IDisposable? Holder { get; private set; }
        public IDisposable? Other { get; private set; }
        public CancellationTokenSource Cancellation { get; } = new();
        private Task<IDisposable>? Head { get; set; }

        public BudgetFixture(bool response)
        {
            object budget;
            if (response)
            {
                Response = new(10, 1, TimeSpan.FromSeconds(60));
                budget = Response;
                InstrumentName = AgentDiagnostics.OpenAIResponseBufferAdmissionRejections.Name;
            }
            else
            {
                Request = new(10, 1, TimeSpan.FromSeconds(60));
                budget = Request;
                InstrumentName = AgentDiagnostics.OpenAIRequestBufferAdmissionRejections.Name;
            }
            Sync = budget.GetType().GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(budget)!;
        }

        public async Task<IDisposable> AcquireAsync(int bytes, CancellationToken token)
        {
            if (Request is not null) return await Request.AcquireAsync(bytes, token);
            return await Response!.AcquireAsync(bytes, token);
        }

        public async Task FillAsync(bool growth)
        {
            Holder = await AcquireAsync(growth ? 6 : 10, CancellationToken.None).WaitAsync(Limit);
            if (growth) Other = await AcquireAsync(2, CancellationToken.None).WaitAsync(Limit);
            Head = AcquireAsync(growth ? 4 : 5, Cancellation.Token);
            Assert.False(Head.IsCompleted);
            Assert.Equal(new Snapshot(growth ? 8 : 10, 1), Snapshot());
        }

        public Snapshot Snapshot() => Request is not null
            ? new(Request.ReservedBytes, Request.WaitingCount)
            : new(Response!.ReservedBytes, Response.WaitingCount);

        public async Task AssertHeadAsync(bool granted, bool cancelled)
        {
            Assert.NotNull(Head);
            if (granted)
            {
                _ = await Head.WaitAsync(Limit);
                Assert.True(Head.IsCompletedSuccessfully);
            }
            else if (cancelled)
            {
                var error = await Record.ExceptionAsync(() => Head.WaitAsync(Limit));
                Assert.Equal(Cancellation.Token,
                    Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
            }
            else Assert.False(Head.IsCompleted);
        }

        public async ValueTask DisposeAsync()
        {
            Cancellation.Cancel();
            Holder?.Dispose(); Other?.Dispose();
            if (Head is not null)
            {
                try { (await Head.WaitAsync(Limit)).Dispose(); }
                catch (OperationCanceledException) when (Cancellation.IsCancellationRequested) { }
                Assert.True(Head.IsCompleted);
            }
            Cancellation.Dispose();
            Assert.Equal(new Snapshot(0, 0), Snapshot());
        }
    }

    private sealed class RejectionProbe : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ManualResetEventSlim _release = new(false);
        private readonly string _reason;
        private bool _gateTimedOut;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool OwnsBudgetMonitor { get; private set; }
        public ConcurrentQueue<(long Value, KeyValuePair<string, object?>[] Tags)> Measurements { get; } = new();

        public RejectionProbe(BudgetFixture f, string reason, bool observerThrows)
        {
            _reason = reason;
            _listener.InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == f.InstrumentName)
                    owner.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var copy = tags.ToArray();
                Measurements.Enqueue((value, copy));
                if (!copy.Any(tag => tag.Key == "reason" && Equals(tag.Value, reason))) return;
                OwnsBudgetMonitor = Monitor.IsEntered(f.Sync);
                Entered.TrySetResult();
                _gateTimedOut = !_release.Wait(Limit);
                if (observerThrows) throw new InvalidOperationException("controlled rejection observer failure");
            });
            _listener.Start();
        }

        public void AssertSingleTarget()
        {
            var target = Assert.Single(Measurements, m =>
                m.Tags.Any(tag => tag.Key == "reason" && Equals(tag.Value, _reason)));
            Assert.Equal(1, target.Value);
            var tag = Assert.Single(target.Tags);
            Assert.Equal("reason", tag.Key);
            Assert.Equal(_reason, tag.Value);
            Assert.False(_gateTimedOut);
        }

        public void Release() => _release.Set();
        public void Dispose() { Release(); _listener.Dispose(); _release.Dispose(); }
    }
}
