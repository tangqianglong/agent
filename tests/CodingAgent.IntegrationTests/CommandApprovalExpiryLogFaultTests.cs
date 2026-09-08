using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.Configuration;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class CommandApprovalExpiryLogFaultTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly AsyncLocal<Guid> MeasurementOwner = new();

    public static IEnumerable<object[]> RowFaultCases()
    {
        foreach (var integrity in new[] { false, true })
            foreach (var loggerFailure in new[] { "ordinary", "cancellation", "aggregate" })
                foreach (var batchSize in new[] { 1, 3 })
                    yield return [integrity, loggerFailure, batchSize];
    }

    [Theory]
    [MemberData(nameof(RowFaultCases))]
    public async Task RowDiagnosticFailure_PreservesCountsFairCursorAndLaterCandidates(
        bool integrity, string loggerFailure, int batchSize)
    {
        var store = new ProbeStore(3);
        var failure = RowFailure(integrity);
        store.Transition = (candidate, _) => candidate == store.Candidates[0]
            ? Task.FromException<CommandApprovalExpiryResult>(failure)
            : Task.FromResult(Result(candidate));
        var logger = new ProbeLogger(_ => throw LogFailure(loggerFailure));
        using var reaper = Create(store, logger, batchSize);

        for (var cycle = 0; cycle < 2; cycle++)
        {
            var result = await reaper.SweepAsync(CancellationToken.None);
            Assert.Equal(new CommandApprovalExpirySweepResult(
                batchSize, batchSize - 1, 0, 0, integrity ? 0 : 1, integrity ? 1 : 0), result);
            if (batchSize == 1)
            {
                for (var later = 0; later < 2; later++)
                    Assert.Equal(new CommandApprovalExpirySweepResult(1, 1, 0, 0, 0, 0),
                        await reaper.SweepAsync(CancellationToken.None));
            }
        }

        Assert.Equal(store.Candidates.Concat(store.Candidates), store.Attempted);
        Assert.Equal(2, logger.Entries.Count); // One attempt per diagnostic; no recursive logging.
        Assert.All(logger.Entries, entry => AssertRowEntry(entry, integrity, failure));
        Assert.All(store.PageSizes, size => Assert.InRange(size, 1, Math.Min(batchSize, 2)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealLoggerFactory_AggregatedProviderFaultDoesNotAbortRowRecovery(bool integrity)
    {
        var store = new ProbeStore(2);
        var failure = RowFailure(integrity);
        store.Transition = (candidate, _) => candidate == store.Candidates[0]
            ? Task.FromException<CommandApprovalExpiryResult>(failure)
            : Task.FromResult(Result(candidate));
        var provider = new FaultProvider();
        using var factory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Debug).AddProvider(provider));
        var logger = factory.CreateLogger<CommandApprovalExpiryReaper>();
        Assert.Throws<AggregateException>(() => logger.LogDebug("provider aggregation control"));
        using var reaper = Create(store, logger, 2);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new CommandApprovalExpirySweepResult(2, 1, 0, 0, integrity ? 0 : 1, integrity ? 1 : 0), result);
        Assert.Equal(store.Candidates, store.Attempted);
        Assert.Equal(2, provider.Logger.Entries.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealHost_LoggerFaultDoesNotStopRetryOrMisclassifySweep(bool storeFails)
    {
        var owner = Guid.NewGuid();
        MeasurementOwner.Value = owner;
        var outcomes = new ConcurrentQueue<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.CommandApprovalExpiryReaperMetricName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (MeasurementOwner.Value != owner) return;
            Assert.Equal(1, value);
            foreach (var tag in tags)
                if (tag.Key == "outcome") outcomes.Enqueue(Assert.IsType<string>(tag.Value));
        });
        listener.Start();
        var store = new ProbeStore(1) { HoldSecondList = true };
        var expectedFailure = new CommandApprovalExpiryUnavailableException("injected storage outage");
        if (storeFails) store.ListFailure = expectedFailure;
        var logger = new ProbeLogger(_ => throw new LogFailureException());
        using var host = BuildHost(store, logger);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var reaper = host.Services.GetRequiredService<CommandApprovalExpiryReaper>();
        try
        {
            await host.StartAsync().WaitAsync(Deadline);
            await store.SecondListReached.Task.WaitAsync(Deadline);
            Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
            Assert.False(reaper.ExecuteTask!.IsCompleted);
            Assert.Equal([storeFails ? "sweep-error" : "expired-requeued"], outcomes.ToArray());
            var entry = Assert.Single(logger.Entries);
            if (storeFails)
            {
                Assert.Equal(LogLevel.Error, entry.Level);
                Assert.Same(expectedFailure, entry.Exception);
                Assert.Equal("Command-approval expiry sweep failed; the next bounded sweep will retry", entry.Template);
            }
            else
            {
                AssertSummary(entry, new CommandApprovalExpirySweepResult(1, 1, 0, 0, 0, 0));
            }
        }
        finally
        {
            await host.StopAsync().WaitAsync(Deadline);
            await ObserveExecutionAsync(reaper);
            MeasurementOwner.Value = Guid.Empty;
        }
    }

    [Fact]
    public async Task DisabledReaper_LoggerFaultDoesNotFaultExecutionOrTouchStore()
    {
        var store = new ProbeStore(1);
        var logger = new ProbeLogger(_ => throw new LogFailureException());
        using var reaper = new CommandApprovalExpiryReaper(store,
            new AgentCommandApprovalExpiryOptions { Enabled = false }, TimeProvider.System, logger);
        try
        {
            await reaper.StartAsync(CancellationToken.None).WaitAsync(Deadline);
            await reaper.ExecuteTask!.WaitAsync(Deadline);
            Assert.Empty(store.PageSizes);
            Assert.Empty(store.Attempted);
            var entry = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal("Command-approval expiry reaper is disabled", entry.Template);
        }
        finally { await reaper.StopAsync(CancellationToken.None).WaitAsync(Deadline); }
    }

    [Fact]
    public async Task HealthyLogger_PreservesSummaryAndOriginalRowFailureIdentity()
    {
        var store = new ProbeStore(6) { HoldSecondList = true };
        var conflict = RowFailure(false);
        var integrity = RowFailure(true);
        store.Transition = (candidate, _) => Array.IndexOf(store.Candidates, candidate) switch
        {
            1 => Task.FromResult(Result(candidate, replay: true, requeued: false)),
            2 => Task.FromResult(Result(candidate, replay: true)),
            3 => Task.FromException<CommandApprovalExpiryResult>(conflict),
            4 => Task.FromException<CommandApprovalExpiryResult>(integrity),
            _ => Task.FromResult(Result(candidate))
        };
        var logger = new ProbeLogger();
        using var host = BuildHost(store, logger, batchSize: 6, pageSize: 6);
        try
        {
            await host.StartAsync().WaitAsync(Deadline);
            await store.SecondListReached.Task.WaitAsync(Deadline);
            var entries = logger.Entries.ToArray();
            Assert.Equal(3, entries.Length);
            AssertRowEntry(entries[0], false, conflict);
            AssertRowEntry(entries[1], true, integrity);
            AssertSummary(entries[2], new CommandApprovalExpirySweepResult(6, 2, 1, 1, 1, 1));
            Assert.Equal(store.Candidates, store.Attempted);
        }
        finally { await host.StopAsync().WaitAsync(Deadline); }
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("unexpected")]
    [InlineData("cancellation")]
    public async Task UnrecognizedStoreFailure_StillAbortsWithoutSkippingOrRelabelling(string kind)
    {
        var store = new ProbeStore(2);
        var failure = kind switch
        {
            "unavailable" => new CommandApprovalExpiryUnavailableException("store unavailable"),
            "unexpected" => new InvalidOperationException("unexpected store failure"),
            _ => (Exception)new OperationCanceledException("store cancellation")
        };
        store.Transition = (_, _) => Task.FromException<CommandApprovalExpiryResult>(failure);
        var logger = new ProbeLogger(_ => throw new LogFailureException());
        using var reaper = Create(store, logger, 2);

        var actual = await Record.ExceptionAsync(() => reaper.SweepAsync(CancellationToken.None));

        Assert.Same(failure, actual);
        Assert.Equal([store.Candidates[0]], store.Attempted.ToArray());
        Assert.Empty(logger.Entries);
        store.Transition = (candidate, _) => Task.FromResult(Result(candidate));
        Assert.Equal(new CommandApprovalExpirySweepResult(2, 2, 0, 0, 0, 0),
            await reaper.SweepAsync(CancellationToken.None));
        Assert.Equal([store.Candidates[0], store.Candidates[0], store.Candidates[1]], store.Attempted.ToArray());
    }

    [Fact]
    public async Task ActualCancellationDuringRowDiagnostic_StillStopsBeforeNextTransition()
    {
        using var cancellation = new CancellationTokenSource();
        var store = new ProbeStore(2);
        store.Transition = (_, token) =>
        {
            Assert.Equal(cancellation.Token, token);
            return Task.FromException<CommandApprovalExpiryResult>(RowFailure(true));
        };
        var logger = new ProbeLogger(_ => { cancellation.Cancel(); throw new LogFailureException(); });
        using var reaper = Create(store, logger, 2);

        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reaper.SweepAsync(cancellation.Token));

        Assert.Equal(cancellation.Token, actual.CancellationToken);
        Assert.Equal([store.Candidates[0]], store.Attempted.ToArray());
        Assert.Single(logger.Entries);
    }

    private static CommandApprovalExpiryReaper Create(ProbeStore store,
        ILogger<CommandApprovalExpiryReaper> logger, int batchSize) =>
        new(store, Options(batchSize, Math.Min(batchSize, 2)), TimeProvider.System, logger);

    private static AgentCommandApprovalExpiryOptions Options(int batchSize, int pageSize) =>
        new() { BatchSize = batchSize, QueryPageSize = pageSize, PollIntervalSeconds = 1 };

    private static IHost BuildHost(ProbeStore store, ProbeLogger logger, int batchSize = 1, int pageSize = 1) =>
        new HostBuilder().ConfigureLogging(builder => builder.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddSingleton(provider => new CommandApprovalExpiryReaper(store,
                    Options(batchSize, pageSize), TimeProvider.System, logger,
                    provider.GetRequiredService<IHostApplicationLifetime>()));
                services.AddHostedService(provider => provider.GetRequiredService<CommandApprovalExpiryReaper>());
            }).Build();

    private static async Task ObserveExecutionAsync(CommandApprovalExpiryReaper reaper)
    {
        // Observe the unfixed service's injected logger fault at teardown without hiding a body failure.
        if (reaper.ExecuteTask is not { } execution) return;
        try { await execution.WaitAsync(Deadline); }
        catch (LogFailureException) { }
    }

    private static Exception RowFailure(bool integrity) => integrity
        ? new CommandApprovalExpiryIntegrityException(51224, "injected integrity failure")
        : new CommandApprovalExpiryConflictException(51221, "injected benign race");

    private static Exception LogFailure(string kind) => kind switch
    {
        "ordinary" => new LogFailureException(),
        "cancellation" => new OperationCanceledException("logger cancellation, not store cancellation"),
        _ => new AggregateException(new LogFailureException())
    };

    private static CommandApprovalExpiryResult Result(CommandApprovalExpiryCandidate candidate,
        bool replay = false, bool requeued = true) =>
        new(candidate.ApprovalId, candidate.OperationId, DurableCommandApprovalStatus.Expired,
            candidate.ExpiresAt, candidate.ExpiresAt, replay, AgentJobStatus.Queued, candidate.ExpiresAt, requeued);

    private static void AssertRowEntry(LogEntry entry, bool integrity, Exception failure)
    {
        Assert.Equal(integrity ? LogLevel.Error : LogLevel.Debug, entry.Level);
        Assert.Equal(integrity
            ? "Command-approval expiry candidate failed a durable integrity check; sqlError={SqlError}"
            : "Command-approval expiry candidate lost a benign race; sqlError={SqlError}", entry.Template);
        Assert.Equal(integrity ? 51224 : 51221, Assert.IsType<int>(entry.Values["SqlError"]));
        Assert.Equal(2, entry.Values.Count);
        if (integrity) Assert.Same(failure, entry.Exception);
        else Assert.Null(entry.Exception);
    }

    private static void AssertSummary(LogEntry entry, CommandApprovalExpirySweepResult expected)
    {
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Equal("Command-approval expiry sweep completed: examined={Examined}, expiredAndRequeued={ExpiredAndRequeued}, idempotentReplays={IdempotentReplays}, splitStateRepairs={SplitStateRepairs}, conflicts={Conflicts}, integrityErrors={IntegrityErrors}", entry.Template);
        Assert.Equal(7, entry.Values.Count);
        Assert.Equal(expected.Examined, Assert.IsType<int>(entry.Values["Examined"]));
        Assert.Equal(expected.ExpiredAndRequeued, Assert.IsType<int>(entry.Values["ExpiredAndRequeued"]));
        Assert.Equal(expected.IdempotentReplays, Assert.IsType<int>(entry.Values["IdempotentReplays"]));
        Assert.Equal(expected.SplitStateRepairs, Assert.IsType<int>(entry.Values["SplitStateRepairs"]));
        Assert.Equal(expected.Conflicts, Assert.IsType<int>(entry.Values["Conflicts"]));
        Assert.Equal(expected.IntegrityErrors, Assert.IsType<int>(entry.Values["IntegrityErrors"]));
    }

    private sealed record LogEntry(LogLevel Level, Dictionary<string, object?> Values, Exception? Exception)
    {
        public string Template => Assert.IsType<string>(Values["{OriginalFormat}"]);
    }

    private sealed class ProbeLogger(Action<LogEntry>? callback = null) : ILogger<CommandApprovalExpiryReaper>
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state).ToDictionary();
            var entry = new LogEntry(level, values, exception);
            Entries.Enqueue(entry);
            callback?.Invoke(entry);
        }
    }

    private sealed class FaultProvider : ILoggerProvider
    {
        public ProbeLogger Logger { get; } = new(_ => throw new LogFailureException());
        public ILogger CreateLogger(string categoryName) => Logger;
        public void Dispose() { }
    }

    private sealed class ProbeStore(int count) : ICommandApprovalExpiryStore
    {
        private int _lists;
        public CommandApprovalExpiryCandidate[] Candidates { get; } = Enumerable.Range(1, count)
            .Select(index => new CommandApprovalExpiryCandidate(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DurableCommandApprovalStatus.Pending,
                DateTimeOffset.UnixEpoch.AddMinutes(index), DateTimeOffset.UnixEpoch)).ToArray();
        public ConcurrentQueue<CommandApprovalExpiryCandidate> Attempted { get; } = new();
        public ConcurrentQueue<int> PageSizes { get; } = new();
        public TaskCompletionSource SecondListReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldSecondList { get; init; }
        public Exception? ListFailure { get; set; }
        public Func<CommandApprovalExpiryCandidate, CancellationToken, Task<CommandApprovalExpiryResult>> Transition
        { get; set; } = (candidate, _) => Task.FromResult(Result(candidate));
        public async Task<IReadOnlyList<CommandApprovalExpiryCandidate>> ListExpiredAsync(
            CommandApprovalExpiryCursor? after, int pageSize, CancellationToken token)
        {
            PageSizes.Enqueue(pageSize);
            if (Interlocked.Increment(ref _lists) == 2 && HoldSecondList)
            {
                SecondListReached.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            if (ListFailure is { } failure) throw failure;
            return Candidates.Where(candidate => after is null ||
                SqlServerCommandApprovalExpiryStore.CompareCursors(candidate.Cursor, after) > 0).Take(pageSize).ToArray();
        }
        public Task<CommandApprovalExpiryResult> ExpireAndRequeueAsync(
            CommandApprovalExpiryCandidate candidate, CancellationToken token)
        {
            Attempted.Enqueue(candidate);
            return Transition(candidate, token);
        }
    }

    private sealed class LogFailureException : Exception;
}
