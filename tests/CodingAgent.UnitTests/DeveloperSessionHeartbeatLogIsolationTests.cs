using System.Collections.Concurrent;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Workspaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(DeveloperSessionCleanupTelemetryCollection.Name)]
public sealed class DeveloperSessionHeartbeatLogIsolationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(4);
    private const string HeartbeatMessage =
        "Developer-session cleanup processing claim heartbeat failed; ownership is lost";

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task RefreshFailure_ThrowingLoggerCannotPreventClaimLoss(
        bool later, bool unauthorized, bool cancellationFault)
    {
        using var fixture = new Fixture();
        await fixture.PrepareAsync();
        var failure = Failure(unauthorized);
        var logged = Signal();
        var logger = new ProbeLogger((_, exception) =>
        {
            Assert.Same(failure, exception);
            logged.TrySetResult();
            throw cancellationFault ? new OperationCanceledException("diagnostic-only") : new LogFailure();
        });
        var tokenObserved = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var sut = fixture.Create(logger, async (_, token) =>
        {
            tokenObserved.TrySetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, (path, timestamp) =>
        {
            if (!later || Interlocked.Increment(ref writes) > 1) throw failure;
            File.SetLastWriteTimeUtc(path, timestamp);
        });
        using var stop = new CancellationTokenSource();
        var sweep = Task.Run(() => sut.ReapAsync(stop.Token));
        try
        {
            var result = await sweep.WaitAsync(Deadline);
            Assert.Equal(0, result.DeletedWorkspaces);
            Assert.Equal(0, result.RetriedRecords);
            Assert.True((await tokenObserved.Task.WaitAsync(Deadline)).IsCancellationRequested);
            await logged.Task.WaitAsync(Deadline);
            Assert.Equal(1, logger.Calls);
            fixture.AssertCustodyRetained(1);
        }
        finally
        {
            stop.Cancel();
            await ObserveAsync(sweep);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RefreshFailure_BlockedLoggerCannotDelayCancellationOrSweepSettlement(bool later, bool unauthorized)
    {
        using var fixture = new Fixture();
        await fixture.PrepareAsync();
        using var release = new ManualResetEventSlim();
        var entered = Signal();
        var exited = Signal();
        var failure = Failure(unauthorized);
        var logger = new ProbeLogger((_, exception) =>
        {
            Assert.Same(failure, exception);
            entered.TrySetResult();
            try { release.Wait(); }
            finally { exited.TrySetResult(); }
        });
        var canceled = Signal();
        var writes = 0;
        var sut = fixture.Create(logger, async (_, token) =>
        {
            using var registration = token.Register(() => canceled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, (path, timestamp) =>
        {
            if (!later || Interlocked.Increment(ref writes) > 1) throw failure;
            File.SetLastWriteTimeUtc(path, timestamp);
        });
        using var stop = new CancellationTokenSource();
        var sweep = Task.Run(() => sut.ReapAsync(stop.Token));
        try
        {
            await entered.Task.WaitAsync(Deadline);
            await canceled.Task.WaitAsync(Deadline);
            var result = await sweep.WaitAsync(Deadline);
            Assert.Equal(0, result.DeletedWorkspaces);
            Assert.False(exited.Task.IsCompleted);
            fixture.AssertCustodyRetained(1);
        }
        finally
        {
            release.Set();
            stop.Cancel();
            await ObserveAsync(sweep);
            if (entered.Task.IsCompleted) await exited.Task.WaitAsync(Deadline);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MissingClaim_RemainsFailClosedWithoutErrorLog(bool later, bool missingDirectory)
    {
        using var fixture = new Fixture();
        await fixture.PrepareAsync();
        var logger = new ProbeLogger((_, _) => throw new LogFailure());
        var writes = 0;
        var canceled = false;
        var sut = fixture.Create(logger, async (_, token) =>
        {
            using var registration = token.Register(() => canceled = true);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, (path, timestamp) =>
        {
            if (!later || Interlocked.Increment(ref writes) > 1)
                throw missingDirectory ? new DirectoryNotFoundException() : new FileNotFoundException();
            File.SetLastWriteTimeUtc(path, timestamp);
        });
        using var stop = new CancellationTokenSource();
        var sweep = sut.ReapAsync(stop.Token);
        try
        {
            Assert.Equal(0, (await sweep.WaitAsync(Deadline)).DeletedWorkspaces);
            Assert.True(canceled);
            Assert.Equal(0, logger.Calls);
            fixture.AssertCustodyRetained(1);
        }
        finally { stop.Cancel(); await ObserveAsync(sweep); }
    }

    [Fact]
    public async Task OneCleanupOwner_RetainsAtMostOnePhysicalHeartbeatLogAcrossSweeps()
    {
        using var fixture = new Fixture();
        await fixture.PrepareAsync(3);
        using var release = new ManualResetEventSlim();
        var entered = Signal();
        var exited = Signal();
        var logger = new ProbeLogger((_, _) =>
        {
            entered.TrySetResult();
            try { release.Wait(); }
            finally { exited.TrySetResult(); }
        });
        var sut = fixture.Create(logger, (_, token) => Task.FromCanceled(token), (_, _) => throw new IOException());
        using var stop = new CancellationTokenSource();
        Task<DeveloperSessionCleanupSweepResult>? sweep = null;
        try
        {
            for (var i = 0; i < 3; i++)
            {
                sweep = Task.Run(() => sut.ReapAsync(stop.Token));
                Assert.Equal(0, (await sweep.WaitAsync(Deadline)).DeletedWorkspaces);
                await entered.Task.WaitAsync(Deadline);
                Assert.Equal(1, logger.Calls);
                Assert.False(exited.Task.IsCompleted);
            }
            fixture.AssertCustodyRetained(3);
        }
        finally
        {
            release.Set();
            stop.Cancel();
            if (sweep is not null) await ObserveAsync(sweep);
            if (entered.Task.IsCompleted) await exited.Task.WaitAsync(Deadline);
        }
    }

    [Fact]
    public async Task HeartbeatDiagnostic_DoesNotFlowCallerExecutionContext()
    {
        using var fixture = new Fixture();
        await fixture.PrepareAsync();
        var ambient = new AsyncLocal<object?>();
        var caller = new object();
        var observed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new ProbeLogger((_, _) => observed.TrySetResult(ambient.Value));
        var sut = fixture.Create(logger, (_, token) => Task.FromCanceled(token), (_, _) => throw new IOException());
        ambient.Value = caller;
        try
        {
            Assert.Equal(0, (await sut.ReapAsync(CancellationToken.None).WaitAsync(Deadline)).DeletedWorkspaces);
            Assert.Null(await observed.Task.WaitAsync(Deadline));
            Assert.Same(caller, ambient.Value);
        }
        finally { ambient.Value = null; }
    }

    [Fact]
    public async Task HealthyHeartbeat_StoppingDoesNotCancelSuccessfulDeletionOrEmitError()
    {
        using var fixture = new Fixture();
        await fixture.PrepareAsync();
        var refreshed = Signal();
        var logger = new ProbeLogger((_, _) => throw new LogFailure());
        var writes = 0;
        CancellationToken deletionToken = default;
        var sut = fixture.Create(logger, async (_, token) =>
        {
            deletionToken = token;
            await refreshed.Task.WaitAsync(token);
        }, (path, timestamp) =>
        {
            File.SetLastWriteTimeUtc(path, timestamp);
            if (Interlocked.Increment(ref writes) >= 3) refreshed.TrySetResult();
        });
        using var stop = new CancellationTokenSource();
        var sweep = sut.ReapAsync(stop.Token);
        try
        {
            Assert.Equal(1, (await sweep.WaitAsync(Deadline)).DeletedWorkspaces);
            Assert.False(deletionToken.IsCancellationRequested);
            Assert.Equal(0, logger.Calls);
            Assert.Empty(Directory.EnumerateFiles(fixture.ProcessingRoot));
        }
        finally { stop.Cancel(); await ObserveAsync(sweep); }
    }

    private static Exception Failure(bool unauthorized) => unauthorized
        ? new UnauthorizedAccessException("injected refresh failure")
        : new IOException("injected refresh failure");
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task ObserveAsync(Task task)
    {
        try { await task.WaitAsync(Deadline); }
        catch (Exception exception) when (exception is not TimeoutException) { }
    }
    private sealed class LogFailure : Exception;
    private sealed class ProbeLogger(Action<object, Exception?> onLog) : ILogger<DeveloperSessionWorkspaceCleanup>
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error || state?.ToString() != HeartbeatMessage) return;
            Interlocked.Increment(ref _calls);
            onLog(state, exception);
        }
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string _scratch = Path.GetFullPath(Path.GetTempPath());
        private readonly string _root;
        private readonly Clock _clock = new();
        public Fixture()
        {
            _root = Path.Combine(_scratch, "coding-agent-heartbeat-log-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }
        public string ProcessingRoot => Path.Combine(_root, "developer-session-cleanup", "processing");
        public async Task PrepareAsync(int count = 1)
        {
            var setup = Create(NullLogger<DeveloperSessionWorkspaceCleanup>.Instance,
                (_, _) => throw new IOException("simulate locked private fixture"), File.SetLastWriteTimeUtc);
            for (var i = 0; i < count; i++)
            {
                var session = Path.Combine(_root, "developer-sessions", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(session);
                await setup.CleanupAsync(session, CancellationToken.None);
            }
            _clock.Advance();
        }
        public DeveloperSessionWorkspaceCleanup Create(ILogger<DeveloperSessionWorkspaceCleanup> logger,
            Func<string, CancellationToken, Task> delete, Action<string, DateTime> refresh) => new(
                new AgentOptions { WorkspaceRoot = _root },
                new DeveloperSessionCleanupOptions
                {
                    Enabled = true, ImmediateDeleteAttempts = 1, ImmediateRetryDelayMilliseconds = 0,
                    ReaperPollIntervalSeconds = 30, ReaperBatchSize = 1, MaxReaperAttempts = 3,
                    MaxOrphanAgeHours = 24, RetryBaseDelaySeconds = 1, RetryMaxDelaySeconds = 2,
                    ProcessingClaimTimeoutSeconds = 10, HealthMaxPendingRecords = 100
                }, logger, delete, Directory.Move, _clock, TimeSpan.FromMilliseconds(10),
                setLastWriteTimeUtc: refresh);
        public void AssertCustodyRetained(int count)
        {
            Assert.Equal(count, Directory.EnumerateFiles(ProcessingRoot, "*.json").Count());
            Assert.Equal(count, Directory.EnumerateDirectories(Path.Combine(_root, "developer-session-quarantine")).Count());
        }
        public void Dispose()
        {
            // Only this fixture's GUID directory in the configured scratch area may be removed.
            var target = Path.GetFullPath(_root);
            Assert.Equal(_scratch.TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(target));
            Assert.StartsWith("coding-agent-heartbeat-log-", Path.GetFileName(target), StringComparison.Ordinal);
            if (Directory.Exists(target))
            {
                Assert.False((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0);
                Assert.All(Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories),
                    path => Assert.False((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0));
                Directory.Delete(target, recursive: true);
            }
        }
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 9, 11, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now += TimeSpan.FromSeconds(3);
    }
}
