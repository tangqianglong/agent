using System.Buffers;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class ProcessOutputBufferTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(8193)]
    [InlineData(10000)]
    public async Task ReadBoundedAsync_EofErasesWholeRentalIncludingUnusedTail(int count)
    {
        var pool = new RecordingPool();
        var payload = new string('s', count);
        using var reader = new ScriptedReader(payload, chunkSize: 733);
        Assert.Equal(payload, await CreateRunner(pool).ReadBoundedAsync(reader, "stdout"));
        AssertReleasedClean(pool, 1);
    }

    [Fact]
    public async Task ReadBoundedAsync_RealUtf8ReaderPreservesUnicodeAndClearsUtf16Bytes()
    {
        const string payload = "synthetic-secret-\0\r\n\t\u79d8\u5bc6-\U0001f512-\uffff";
        var pool = new RecordingPool();
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(payload)));
        Assert.Equal(payload, await CreateRunner(pool).ReadBoundedAsync(reader, "stderr"));
        AssertReleasedClean(pool, 1);
    }

    [Theory]
    [InlineData("io", false)]
    [InlineData("io", true)]
    [InlineData("cancelled", false)]
    [InlineData("cancelled", true)]
    [InlineData("disposed", false)]
    [InlineData("disposed", true)]
    [InlineData("invalid", false)]
    [InlineData("invalid", true)]
    public async Task ReadBoundedAsync_FailingReadErasesPartialWritesAndKeepsOriginalException(
        string kind, bool afterSuccessfulRead)
    {
        Exception failure = kind switch
        {
            "io" => new IOException("synthetic read failure"),
            "cancelled" => new OperationCanceledException("synthetic read cancellation"),
            "disposed" => new ObjectDisposedException("synthetic reader"),
            _ => new InvalidOperationException("synthetic reader state")
        };
        var pool = new RecordingPool();
        using var reader = new ScriptedReader(afterSuccessfulRead ? "synthetic-before-failure" : "", failure: failure);
        var actual = await Record.ExceptionAsync(() => CreateRunner(pool).ReadBoundedAsync(reader, "stderr"));
        Assert.Same(failure, actual);
        AssertReleasedClean(pool, 1);
    }

    [Theory]
    [InlineData("stdout", false)]
    [InlineData("stdout", true)]
    [InlineData("stderr", false)]
    [InlineData("stderr", true)]
    public async Task ReadBoundedAsync_TransferLimitUnchangedAndBothOutcomesErase(string stream, bool exceed)
    {
        const int retainedLimit = 1000;
        var pool = new RecordingPool();
        var payload = new string('x', retainedLimit * ProcessRunner.MaximumOutputReadMultiplier + (exceed ? 1 : 0));
        using var reader = new ScriptedReader(payload, chunkSize: 733);
        var task = CreateRunner(pool, retainedLimit).ReadBoundedAsync(reader, stream);
        if (exceed)
        {
            var error = await Assert.ThrowsAsync<IOException>(() => task);
            Assert.Contains($"Command {stream} exceeded the hard process-transfer limit of 8000 characters.", error.Message);
        }
        else
        {
            var result = await task;
            Assert.Equal(retainedLimit, result.Length);
            Assert.Equal(BoundedText.TruncateMiddle(payload, retainedLimit), result);
        }
        AssertReleasedClean(pool, 1);
    }

    [Fact]
    public async Task ReadBoundedAsync_RetainedArrayIsEmptyForNextBorrower()
    {
        var pool = new RecordingPool();
        using var reader = new ScriptedReader("synthetic-command-token");
        await CreateRunner(pool).ReadBoundedAsync(reader, "stdout");
        AssertReleasedClean(pool, 1);
        // This pool deliberately retains a reference without performing any clearing itself.
        Assert.All(pool.LastReturned!, character => Assert.Equal('\0', character));
    }

    [Fact]
    public async Task ReadBoundedAsync_ReturnFailureCannotPreventPreReturnErasure()
    {
        var pool = new RecordingPool { ThrowOnReturn = true };
        using var reader = new ScriptedReader("synthetic-command-token");
        var error = await Assert.ThrowsAsync<IOException>(() => CreateRunner(pool).ReadBoundedAsync(reader, "stdout"));
        Assert.Equal("synthetic pool return failure", error.Message);
        AssertReleasedClean(pool, 1);
    }

    [Fact]
    public async Task ReadBoundedAsync_DoesNotReturnOrEraseWhileReadStillOwnsMemory()
    {
        var pool = new RecordingPool();
        using var reader = new BlockingReader();
        var task = CreateRunner(pool).ReadBoundedAsync(reader, "stdout");
        try
        {
            await reader.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(task.IsCompleted);
            Assert.Equal(1, pool.Outstanding);
            Assert.Equal(0, pool.Returns);
            Assert.True(pool.HasInFlightMarker());
        }
        finally
        {
            reader.Release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal("synthetic-in-flight", await task);
        AssertReleasedClean(pool, 1);
    }

    [Fact]
    public async Task ReadBoundedAsync_ConcurrentOwnersReturnEveryRentalExactlyOnce()
    {
        var pool = new RecordingPool();
        var runner = CreateRunner(pool);
        using var reader1 = new BlockingReader();
        using var reader2 = new BlockingReader();
        var first = runner.ReadBoundedAsync(reader1, "stdout");
        var second = runner.ReadBoundedAsync(reader2, "stderr");
        try
        {
            await Task.WhenAll(reader1.Entered.Task, reader2.Entered.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, pool.Outstanding);
            Assert.Equal(0, pool.Returns);
        }
        finally
        {
            reader1.Release.TrySetResult();
            reader2.Release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        }
        AssertReleasedClean(pool, 2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task RunAsync_CompletedProcessPreservesResultAndErasesBothStreamRentals(int exitCode)
    {
        var pool = new RecordingPool();
        var script = OperatingSystem.IsWindows()
            ? $"echo synthetic-stdout & echo synthetic-stderr 1>&2 & exit /b {exitCode}"
            : $"printf 'synthetic-stdout\\n'; printf 'synthetic-stderr\\n' >&2; exit {exitCode}";
        var (invocation, command) = ShellCommand(script);
        var result = await CreateRunner(pool).RunAsync(invocation, command, null, CancellationToken.None);
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(exitCode == 0 ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed, result.Status);
        Assert.Contains("synthetic-stdout", result.StandardOutput);
        Assert.Contains("synthetic-stderr", result.StandardError);
        AssertReleasedClean(pool, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_CancellationOrDeadlineSettlesAndErasesRentals(bool cancel)
    {
        var pool = new RecordingPool();
        var fileName = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";
        string[] arguments = OperatingSystem.IsWindows()
            ? ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "[Console]::Out.Write('synthetic-output'); [Console]::Error.Write('synthetic-error'); Start-Sleep -Seconds 30"]
            : ["-c", "printf synthetic-output; printf synthetic-error >&2; exec sleep 30"];
        var invocation = new ProcessInvocation(fileName, arguments, Path.GetTempPath());
        var command = new ShellCommand(fileName, arguments, Path.GetTempPath(), TimeSpan.FromSeconds(cancel ? 20 : 2));
        using var cancellation = new CancellationTokenSource();
        var execution = CreateRunner(pool).RunAsync(invocation, command, null, cancellation.Token);
        try
        {
            await pool.TwoRentals.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel) cancellation.Cancel();
            var result = await execution.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(cancel ? CommandExecutionStatus.Cancelled : CommandExecutionStatus.TimedOut, result.Status);
        }
        finally
        {
            await cancellation.CancelAsync();
            await execution.WaitAsync(TimeSpan.FromSeconds(10));
        }
        AssertReleasedClean(pool, 2);
    }

    [Fact]
    public async Task RunAsync_HardOutputLimitStillFailsClosedAndReturnsBothRentals()
    {
        var pool = new RecordingPool();
        var script = OperatingSystem.IsWindows()
            ? "for /L %i in (1,1,1000) do @echo synthetic-output-exceed-limit"
            : "i=0; while [ $i -lt 1000 ]; do printf 'synthetic-output-exceed-limit\\n'; i=$((i+1)); done";
        var (invocation, command) = ShellCommand(script);
        var result = await CreateRunner(pool, 1000).RunAsync(invocation, command, null, CancellationToken.None);
        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Null(result.ExitCode);
        Assert.Empty(result.StandardOutput);
        AssertReleasedClean(pool, 2);
    }

    [Fact]
    public async Task RunAsync_PreCancelledCommandDoesNotRentAnyBuffer()
    {
        var pool = new RecordingPool();
        var (invocation, command) = ShellCommand("exit 0");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var result = await CreateRunner(pool).RunAsync(invocation, command, null, cancellation.Token);
        Assert.Equal(CommandExecutionStatus.Cancelled, result.Status);
        AssertReleasedClean(pool, 0);
    }

    private static ProcessRunner CreateRunner(ArrayPool<char> pool, int maximumOutput = 10000) => new(
        new AgentOptions { MaxCommandOutputLength = maximumOutput, CommandTimeoutSeconds = 15 },
        TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), outputBufferPool: pool);

    private static (ProcessInvocation, ShellCommand) ShellCommand(string script)
    {
        var fileName = OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe" : "/bin/sh";
        string[] arguments = OperatingSystem.IsWindows() ? ["/d", "/s", "/c", script] : ["-c", script];
        return (new ProcessInvocation(fileName, arguments, Path.GetTempPath()),
            new ShellCommand(fileName, arguments, Path.GetTempPath(), TimeSpan.FromSeconds(10)));
    }

    private static void AssertReleasedClean(RecordingPool pool, int expected)
    {
        Assert.Equal(expected, pool.Rents);
        Assert.Equal(expected, pool.Returns);
        Assert.Equal(0, pool.Outstanding);
        Assert.Equal(0, pool.DirtyReturns);
        Assert.Equal(0, pool.InvalidReturns);
    }

    private sealed class RecordingPool : ArrayPool<char>
    {
        private readonly object _sync = new();
        private readonly HashSet<char[]> _outstanding = [];
        private int _rents, _returns, _dirtyReturns, _invalidReturns;
        public bool ThrowOnReturn { get; init; }
        public char[]? LastReturned { get; private set; }
        public TaskCompletionSource TwoRentals { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Rents { get { lock (_sync) return _rents; } }
        public int Returns { get { lock (_sync) return _returns; } }
        public int DirtyReturns { get { lock (_sync) return _dirtyReturns; } }
        public int InvalidReturns { get { lock (_sync) return _invalidReturns; } }
        public int Outstanding { get { lock (_sync) return _outstanding.Count; } }
        public override char[] Rent(int minimumLength)
        {
            // Oversized dirty rentals test full physical capacity, not just the last read's slice.
            var array = new char[checked(minimumLength * 2)];
            array.AsSpan().Fill('\u79d8');
            lock (_sync)
            {
                _outstanding.Add(array);
                if (++_rents == 2) TwoRentals.TrySetResult();
            }
            return array;
        }
        public override void Return(char[] array, bool clearArray = false)
        {
            lock (_sync)
            {
                if (!_outstanding.Remove(array)) _invalidReturns++;
                _returns++;
                if (array.Any(character => character != '\0')) _dirtyReturns++;
                LastReturned = array;
            }
            // Inspect BEFORE any optional pool action. This pool deliberately does not clear.
            if (ThrowOnReturn) throw new IOException("synthetic pool return failure");
        }
        public bool HasInFlightMarker()
        {
            lock (_sync) return _outstanding.Any(array => array.AsSpan().StartsWith("synthetic-in-flight"));
        }
    }

    private sealed class ScriptedReader(string payload, int chunkSize = 4096, Exception? failure = null) : StreamReader(Stream.Null)
    {
        private int _offset;
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset == payload.Length)
            {
                if (failure is null) return ValueTask.FromResult(0);
                "partial-read-failure".AsSpan().CopyTo(buffer.Span);
                return ValueTask.FromException<int>(failure);
            }
            var count = Math.Min(Math.Min(chunkSize, buffer.Length), payload.Length - _offset);
            payload.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            return ValueTask.FromResult(count);
        }
    }

    private sealed class BlockingReader() : StreamReader(Stream.Null)
    {
        private int _reads;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) != 1) return 0;
            const string marker = "synthetic-in-flight";
            marker.AsSpan().CopyTo(buffer.Span);
            Entered.TrySetResult();
            await Release.Task;
            return marker.Length;
        }
    }
}
