using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.UnitTests;

[Collection(ProcessRunnerTelemetryCollection.Name)]
public sealed class ProcessRunnerTests
{
    private static readonly TimeSpan TestTerminationTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TestOutputDrainTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TestCleanupTimeout = TimeSpan.FromMilliseconds(250);

    [Fact]
    public async Task RunAsync_BlockingSettlementListenerCannotHoldCleanupAdmission()
    {
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(100));
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = CreateAdmissionRunner(gate);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCalls = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.CommandProcessSettlementMetricName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key != "outcome" || !Equals(tag.Value, "terminated")) continue;
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
        });
        _ = AgentDiagnostics.Meter;
        listener.Start();
        var execution = Task.Run(() => runner.RunAsync(command.Invocation, command.LogicalCommand,
            _ => { Interlocked.Increment(ref cleanupCalls); return Task.CompletedTask; }, CancellationToken.None));
        // Old synchronous Counter invokes the listener from RunAsync; observable collection invokes it here.
        var collection = Task.Run(listener.RecordObservableInstruments);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(execution, await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(3))));
            Assert.Equal(CommandExecutionStatus.TimedOut, (await execution).Status);
            Assert.Equal(1, Volatile.Read(ref cleanupCalls));
            Assert.Equal(1, gate.AvailableSlots);
            Assert.False(release.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(execution, collection).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RunAsync_SharedCleanupAdmissionBoundsRetainedTasksAcrossRunners()
    {
        // Keep this real-process regression independent of the new gate API for old-runtime red.
        const int maximumRetained = 64;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new ConcurrentQueue<CancellationToken>();
        var exits = new ConcurrentQueue<Task>();
        var runners = Enumerable.Range(0, 2).Select(_ => new ProcessRunner(
            new AgentOptions(), TestTerminationTimeout, TestOutputDrainTimeout,
            TimeSpan.FromMilliseconds(25))).ToArray();
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(100));
        var calls = 0;
        async Task Cleanup(CancellationToken token)
        {
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            exits.Enqueue(exited.Task);
            tokens.Enqueue(token);
            Interlocked.Increment(ref calls);
            try { await release.Task; }
            finally { exited.TrySetResult(); }
        }

        try
        {
            for (var i = 0; i < maximumRetained; i++)
            {
                var result = await runners[i % 2].RunAsync(command.Invocation, command.LogicalCommand,
                    Cleanup, CancellationToken.None);
                Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
                var started = Stopwatch.GetTimestamp();
                while (Volatile.Read(ref calls) < i + 1)
                {
                    Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
                    await Task.Delay(1);
                }
            }
            var excess = await runners[1].RunAsync(command.Invocation, command.LogicalCommand,
                Cleanup, CancellationToken.None);

            Assert.Equal(CommandExecutionStatus.Rejected, excess.Status);
            Assert.Contains("process-cleanup-capacity-exhausted", excess.StandardError, StringComparison.Ordinal);
            Assert.Null(excess.ExitCode);
            Assert.Empty(excess.StandardOutput);
            Assert.Equal(maximumRetained, Volatile.Read(ref calls));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(exits).WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var token in tokens) await AssertCleanupTokenEventuallyDisposedAsync(token);
        }
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunAsync_BackendStartFailureDoesNotDisclosePhysicalInputs(bool missingWorkingDirectory, bool longInput)
    {
        var marker = "dispatch-only-" + Guid.NewGuid().ToString("N");
        var physicalInput = Path.Combine(Path.GetTempPath(), marker + (longInput ? new string('x', 4096) : ""));
        var invocation = missingWorkingDirectory
            ? new ProcessInvocation(CompletedCommand().Invocation.FileName, [], physicalInput)
            : new ProcessInvocation(physicalInput, [], Path.GetTempPath());
        var logical = new ShellCommand("dotnet", ["--info"], Path.GetTempPath());
        var cleanupCalls = 0;
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);

        var result = await CreateRunner().RunAsync(invocation, logical, _ =>
        {
            Interlocked.Increment(ref cleanupCalls);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Null(result.ExitCode);
        Assert.Empty(result.StandardOutput);
        Assert.Equal("dotnet", result.FileName);
        Assert.Equal(0, cleanupCalls);
        listener.RecordObservableInstruments();
        Assert.Empty(outcomes);
        Assert.DoesNotContain(marker, result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(physicalInput, result.StandardError, StringComparison.Ordinal);
        Assert.InRange(result.StandardError.Length, 1, 96);
        Assert.DoesNotContain('\r', result.StandardError);
        Assert.DoesNotContain('\n', result.StandardError);
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(193)]
    public void BackendFailureDiagnostic_NativeCodeIsInvariantAndBounded(int nativeCode)
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        var hostile = (System.Globalization.CultureInfo)previous.Clone();
        hostile.NumberFormat.NegativeSign = "sensitive-culture-" + new string('x', 4096);
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = hostile;
            var error = new System.ComponentModel.Win32Exception(nativeCode, "sensitive-message\r\n" + new string('x', 65536));
            var diagnostic = FormatBackendFailureForTest(error);
            Assert.Equal("命令执行后端不可用：process-os-error (native=" + nativeCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ").", diagnostic);
            Assert.InRange(diagnostic.Length, 1, 96);
            Assert.DoesNotContain("sensitive", diagnostic, StringComparison.Ordinal);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("os", false)]
    [InlineData("io", false)]
    [InlineData("state", false)]
    [InlineData("os", true)]
    [InlineData("io", true)]
    [InlineData("state", true)]
    public void BackendFailureDiagnostic_DoesNotReadExceptionPayload(string kind, bool throwingMessage)
    {
        var payload = "dispatch-only-secret\r\n" + new string('x', 65536);
        Exception error = (kind, throwingMessage) switch
        {
            ("os", true) => new HostileNativeDiagnosticException(),
            ("io", true) => new HostileIoDiagnosticException(),
            ("state", true) => new HostileStateDiagnosticException(),
            ("os", false) => new System.ComponentModel.Win32Exception(193, payload),
            ("io", false) => new IOException(payload, new Exception(payload)),
            _ => new InvalidOperationException(payload, new Exception(payload))
        };
        error.Data["secret"] = payload;
        error.Source = payload;

        var diagnostic = FormatBackendFailureForTest(error);

        var expected = kind switch
        {
            "os" => "命令执行后端不可用：process-os-error (native=193).",
            "io" => "命令执行后端不可用：process-io-error。",
            _ => "命令执行后端不可用：process-state-error。"
        };
        Assert.Equal(expected, diagnostic);
        Assert.InRange(diagnostic.Length, 1, 96);
        Assert.DoesNotContain("dispatch-only-secret", diagnostic, StringComparison.Ordinal);
    }

    private static string FormatBackendFailureForTest(Exception error)
    {
        var formatter = typeof(ProcessRunner).GetMethod("BackendFailureDiagnostic",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(formatter);
        return Assert.IsType<string>(formatter.Invoke(null, [error]));
    }

    private sealed class HostileNativeDiagnosticException() : System.ComponentModel.Win32Exception(193)
    {
        public override string Message => throw new InvalidOperationException("Message getter must not run");
    }

    private sealed class HostileIoDiagnosticException : IOException
    {
        public override string Message => throw new InvalidOperationException("Message getter must not run");
    }

    private sealed class HostileStateDiagnosticException : InvalidOperationException
    {
        public override string Message => throw new InvalidOperationException("Message getter must not run");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_SaturatedCleanupAdmissionDoesNotDispatchAndPreservesCancellation(bool cancelled)
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        using var held = gate.TryAcquire();
        var command = CompletedCommand();
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        if (cancelled) cancellation.Cancel();
        var result = await CreateAdmissionRunner(gate).RunAsync(command.Invocation, command.LogicalCommand,
            _ => { calls++; return Task.CompletedTask; }, cancellation.Token);
        Assert.Equal(cancelled ? CommandExecutionStatus.Cancelled : CommandExecutionStatus.Rejected, result.Status);
        Assert.Null(result.ExitCode);
        Assert.Empty(result.StandardOutput);
        Assert.Equal(0, calls);
        Assert.Equal(0, gate.AvailableSlots);
    }

    [Fact]
    public async Task RunAsync_SaturatedCleanupAdmissionAllowsMaintenanceWithoutCleanup()
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        using var held = gate.TryAcquire();
        var command = CompletedCommand();
        var result = await CreateAdmissionRunner(gate).RunAsync(command.Invocation, command.LogicalCommand,
            cleanup: null, CancellationToken.None);
        Assert.Equal(7, result.ExitCode);
        Assert.Contains("stdout", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(0, gate.AvailableSlots);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("missing")]
    [InlineData("cancelled")]
    public async Task RunAsync_UnusedCleanupReservationIsReleased(string scenario)
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        var command = CompletedCommand();
        var invocation = scenario == "missing"
            ? new ProcessInvocation(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), [], Path.GetTempPath())
            : command.Invocation;
        using var cancellation = new CancellationTokenSource();
        if (scenario == "cancelled") cancellation.Cancel();
        var calls = 0;
        var result = await CreateAdmissionRunner(gate).RunAsync(invocation, command.LogicalCommand,
            _ => { calls++; return Task.CompletedTask; }, cancellation.Token);
        Assert.Equal(scenario == "cancelled" ? CommandExecutionStatus.Cancelled : CommandExecutionStatus.Failed, result.Status);
        Assert.Equal(0, calls);
        Assert.Equal(1, gate.AvailableSlots);
    }

    [Fact]
    public async Task RunAsync_ActiveCleanupCapableCommandReservesBeforeCompletion()
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = CreateAdmissionRunner(gate);
        var command = LongRunningCommand(TimeSpan.FromSeconds(30));
        using var cancellation = new CancellationTokenSource();
        var execution = runner.RunAsync(command.Invocation, command.LogicalCommand,
            _ => Task.CompletedTask, cancellation.Token);
        try
        {
            Assert.False(execution.IsCompleted);
            Assert.Equal(0, gate.AvailableSlots);
        }
        finally { cancellation.Cancel(); }
        Assert.Equal(CommandExecutionStatus.Cancelled, (await execution).Status);
        await AssertAdmissionRecoveredAsync(gate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_CleanupReservationSurvivesLogicalTimeoutUntilLateTaskSettles(bool lateFailure)
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = CreateAdmissionRunner(gate);
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(100));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var result = await runner.RunAsync(command.Invocation, command.LogicalCommand, async _ =>
            {
                await release.Task;
                if (lateFailure) throw new IOException("late cleanup fault");
            }, CancellationToken.None);
            Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
            Assert.Equal(0, gate.AvailableSlots);
            var excess = await runner.RunAsync(command.Invocation, command.LogicalCommand,
                _ => Task.CompletedTask, CancellationToken.None);
            Assert.Equal(CommandExecutionStatus.Rejected, excess.Status);
        }
        finally { release.TrySetResult(); }
        await AssertAdmissionRecoveredAsync(gate);
        var recovered = CompletedCommand();
        Assert.Equal(7, (await runner.RunAsync(recovered.Invocation, recovered.LogicalCommand,
            _ => Task.CompletedTask, CancellationToken.None)).ExitCode);
        Assert.Equal(1, gate.AvailableSlots);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_CleanupReservationWaitsForCancellationCallbackAfterCleanupReturns(bool callbackFailure)
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = CreateAdmissionRunner(gate);
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(100));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var result = await runner.RunAsync(command.Invocation, command.LogicalCommand, async token =>
            {
                _ = token.Register(() =>
                {
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                    if (callbackFailure) throw new InvalidOperationException("late callback fault");
                });
                await entered.Task;
                cleanupReturned.TrySetResult();
            }, CancellationToken.None);
            Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
            await cleanupReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(release.Task.IsCompleted);
            Assert.Equal(0, gate.AvailableSlots);
        }
        finally { release.TrySetResult(); }
        await AssertAdmissionRecoveredAsync(gate);
    }

    [Fact]
    public async Task RunAsync_CleanupCanRunNestedMaintenanceWhileReservationIsHeld()
    {
        var gate = new ProcessCleanupAdmissionGate(1);
        var runner = CreateAdmissionRunner(gate);
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(100));
        var maintenance = CompletedCommand();
        var cleanupDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = await runner.RunAsync(command.Invocation, command.LogicalCommand, async _ =>
        {
            Assert.Equal(0, gate.AvailableSlots);
            var inner = await runner.RunAsync(maintenance.Invocation, maintenance.LogicalCommand,
                cleanup: null, CancellationToken.None);
            Assert.Equal(7, inner.ExitCode);
            cleanupDone.TrySetResult();
        }, CancellationToken.None);
        Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
        await cleanupDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await AssertAdmissionRecoveredAsync(gate);
    }

    private static ProcessRunner CreateAdmissionRunner(ProcessCleanupAdmissionGate gate) =>
        new(new AgentOptions(), TestTerminationTimeout, TestOutputDrainTimeout,
            TimeSpan.FromMilliseconds(25), cleanupAdmission: gate);

    private static async Task AssertAdmissionRecoveredAsync(ProcessCleanupAdmissionGate gate)
    {
        var start = Stopwatch.GetTimestamp();
        while (gate.AvailableSlots != 1)
        {
            Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5));
            await Task.Delay(1);
        }
    }

    [Fact]
    public async Task RunAsync_OversizedInvocationArgumentsFailBeforeProcessStart()
    {
        var workingDirectory = Path.GetTempPath();
        var invocation = new ProcessInvocation(
            "definitely-not-a-real-coding-agent-executable",
            Enumerable.Repeat("a", CommandArgumentPolicy.MaximumArgumentCount + 1).ToArray(),
            workingDirectory);
        var logicalCommand = new ShellCommand("dotnet", ["--info"], workingDirectory);
        var runner = CreateRunner();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => runner.RunAsync(
            invocation,
            logicalCommand,
            cleanup: null,
            CancellationToken.None));

        Assert.Contains("invocation.Arguments", error.ParamName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ClearEnvironmentRemovesInheritedSentinelAndKeepsReviewedValue()
    {
        var sentinelName = $"CODING_AGENT_INHERITED_{Guid.NewGuid():N}";
        const string reviewedName = "CODING_AGENT_REVIEWED";
        Environment.SetEnvironmentVariable(sentinelName, "must-not-leak");
        try
        {
            var workingDirectory = Path.GetTempPath();
            string fileName;
            string[] arguments;
            if (OperatingSystem.IsWindows())
            {
                fileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comSpec
                    ? Path.GetFullPath(comSpec)
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                arguments =
                [
                    "/d",
                    "/s",
                    "/c",
                    $"if defined {sentinelName} (echo inherited) else (echo missing) & echo %{reviewedName}%"
                ];
            }
            else
            {
                fileName = "/bin/sh";
                arguments =
                [
                    "-c",
                    "printf '%s\\n%s\\n' \"${" + sentinelName + "-missing}\" \"$" + reviewedName + "\""
                ];
            }

            var invocation = new ProcessInvocation(
                fileName,
                arguments,
                workingDirectory,
                new Dictionary<string, string?> { [reviewedName] = "reviewed" },
                ClearEnvironment: true);
            var logical = new ShellCommand(fileName, arguments, workingDirectory, TimeSpan.FromSeconds(10));

            var result = await CreateRunner().RunAsync(
                invocation,
                logical,
                cleanup: null,
                CancellationToken.None);

            Assert.True(result.IsSuccess, result.StandardError);
            Assert.Equal(
                ["missing", "reviewed"],
                result.StandardOutput
                    .Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            Environment.SetEnvironmentVariable(sentinelName, null);
        }
    }

    [Fact]
    public async Task RunAsync_CompletedProcessPreservesOutputErrorAndExitCode()
    {
        var command = CompletedCommand();
        var cleanupCalled = false;
        var runner = CreateRunner();

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            _ =>
            {
                cleanupCalled = true;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Equal(7, result.ExitCode);
        Assert.Contains("stdout", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("stderr", result.StandardError, StringComparison.Ordinal);
        Assert.False(cleanupCalled);
    }

    [Fact]
    public void CommandProcessSettlementMetric_RejectsUnknownOutcomeWithoutPublishing()
    {
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);

        var recorded = AgentDiagnostics.TryRecordCommandProcessSettlement("container-123");

        Assert.False(recorded);
        listener.RecordObservableInstruments();
        Assert.Empty(outcomes);
    }

    [Fact]
    public async Task RunAsync_HostileSettlementMetricListenerDoesNotReplaceTimeoutOrSkipCleanup()
    {
        var command = LongRunningCommand(TimeSpan.FromSeconds(1));
        var cleanupCalls = 0;
        var observerCalls = 0;
        using var listener = ListenForHostileSettlementMetrics(
            () => Interlocked.Increment(ref observerCalls));
        var runner = CreateRunner(
            terminationOverride: async (process, terminationTimeout) =>
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(terminationTimeout);
                return process.HasExited;
            });

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            _ =>
            {
                Interlocked.Increment(ref cleanupCalls);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
        Assert.Equal("命令执行超时。", result.StandardError);
        Assert.Equal(1, Volatile.Read(ref cleanupCalls));
        Assert.Equal(0, Volatile.Read(ref observerCalls));
        Assert.Throws<AggregateException>(listener.RecordObservableInstruments);
        Assert.Throws<AggregateException>(listener.RecordObservableInstruments);
        Assert.True(Volatile.Read(ref observerCalls) >= 2);
    }

    [Fact]
    public async Task RunAsync_TimeoutConfirmsExitBeforeCleanupAndReturnsWithinBound()
    {
        var command = LongRunningCommand(TimeSpan.FromSeconds(1));
        var cleanupCalled = false;
        var cleanupObservedExitedProcess = false;
        var terminatedProcessId = 0;
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);
        var runner = CreateRunner(
            terminationOverride: async (process, terminationTimeout) =>
            {
                terminatedProcessId = process.Id;
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(terminationTimeout);
                return process.HasExited;
            });
        var started = Stopwatch.GetTimestamp();

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            _ =>
            {
                cleanupCalled = true;
                cleanupObservedExitedProcess =
                    terminatedProcessId > 0 && !IsProcessRunning(terminatedProcessId);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
        Assert.Equal("命令执行超时。", result.StandardError);
        Assert.True(cleanupCalled);
        Assert.True(cleanupObservedExitedProcess);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(6));
        listener.RecordObservableInstruments();
        Assert.Contains("terminated", outcomes);
        listener.RecordObservableInstruments();
        Assert.Contains("cleanup-completed", outcomes);
    }

    [Fact]
    public async Task RunAsync_ExternalCancellationTerminatesAndCleansUpWithinBound()
    {
        var command = LongRunningCommand(TimeSpan.FromSeconds(30));
        var cleanupCalled = false;
        var runner = CreateRunner();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(500));
        var started = Stopwatch.GetTimestamp();

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            _ =>
            {
                cleanupCalled = true;
                return Task.CompletedTask;
            },
            cancellation.Token);

        Assert.Equal(CommandExecutionStatus.Cancelled, result.Status);
        Assert.Equal("命令已取消。", result.StandardError);
        Assert.True(cleanupCalled);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RunAsync_UnconfirmedTerminationThrowsWithoutCleanupOrTerminalReceipt()
    {
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(500));
        var cleanupCalled = false;
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);
        var runner = new ProcessRunner(
            new AgentOptions
            {
                CommandTimeoutSeconds = 30,
                MaxCommandOutputLength = 10_000
            },
            TestTerminationTimeout,
            TestOutputDrainTimeout,
            TestCleanupTimeout,
            async (process, terminationTimeout) =>
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(terminationTimeout);
                return false;
            });

        var exception = await Assert.ThrowsAsync<CommandProcessOutcomeIndeterminateException>(() =>
            runner.RunAsync(
                command.Invocation,
                command.LogicalCommand,
                _ =>
                {
                    cleanupCalled = true;
                    return Task.CompletedTask;
                },
                CancellationToken.None));

        Assert.Contains("no terminal command result", exception.Message, StringComparison.Ordinal);
        Assert.False(cleanupCalled);
        listener.RecordObservableInstruments();
        Assert.Contains("termination-unconfirmed", outcomes);
        listener.RecordObservableInstruments();
        Assert.DoesNotContain("cleanup-completed", outcomes);
    }

    [Fact]
    public async Task RunAsync_CleanupIgnoringCancellationCannotBlockCompletion()
    {
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(500));
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);
        var runner = CreateRunner(cleanupTimeout: TimeSpan.FromMilliseconds(150));
        var started = Stopwatch.GetTimestamp();

        try
        {
            var result = await runner.RunAsync(
                command.Invocation,
                command.LogicalCommand,
                _ => neverCompletes.Task,
                CancellationToken.None);

            Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
            Assert.Contains("后端清理超时", result.StandardError, StringComparison.Ordinal);
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
            listener.RecordObservableInstruments();
            Assert.Contains("cleanup-timeout", outcomes);
        }
        finally
        {
            neverCompletes.TrySetResult();
        }
    }

    [Fact]
    public async Task RunAsync_SynchronouslyBlockingCleanupInvocationCannotBlockCompletion()
    {
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(500));
        using var releaseCleanup = new ManualResetEventSlim();
        var runner = CreateRunner(cleanupTimeout: TimeSpan.FromMilliseconds(150));
        var started = Stopwatch.GetTimestamp();

        try
        {
            var result = await runner.RunAsync(
                command.Invocation,
                command.LogicalCommand,
                _ =>
                {
                    releaseCleanup.Wait();
                    return Task.CompletedTask;
                },
                CancellationToken.None);

            Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
            Assert.Contains("后端清理超时", result.StandardError, StringComparison.Ordinal);
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseCleanup.Set();
        }
    }
    [Fact]
    public async Task RunAsync_CleanupFailureDoesNotOverwriteTimeout()
    {
        var command = LongRunningCommand(TimeSpan.FromMilliseconds(500));
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);
        var runner = CreateRunner();

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            _ => throw new InvalidOperationException("sensitive cleanup detail"),
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
        Assert.StartsWith("命令执行超时。", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("后端清理失败", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive cleanup detail", result.StandardError, StringComparison.Ordinal);
        listener.RecordObservableInstruments();
        Assert.Contains("cleanup-failed", outcomes);
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunAsync_CleanupDeadlineRetainsTokenUntilLateTaskSettles(bool externalCancellation, bool lateFailure)
    {
        var command = LongRunningCommand(externalCancellation ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(500));
        using var cancellation = new CancellationTokenSource();
        if (externalCancellation) cancellation.CancelAfter(TimeSpan.FromMilliseconds(500));
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenProbe = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);
        var runner = CreateRunner(cleanupTimeout: TimeSpan.FromMilliseconds(150));
        var run = runner.RunAsync(command.Invocation, command.LogicalCommand, async token =>
        {
            entered.TrySetResult(token);
            await releaseCleanup.Task;
            tokenProbe.TrySetResult(Record.Exception(() => Assert.True(token.WaitHandle.WaitOne(0))));
            if (lateFailure) throw new InvalidOperationException("sensitive late cleanup detail");
        }, cancellation.Token);

        try
        {
            var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(externalCancellation ? CommandExecutionStatus.Cancelled : CommandExecutionStatus.TimedOut, result.Status);
            Assert.Contains("后端清理超时", result.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain("sensitive", result.StandardError, StringComparison.Ordinal);
            Assert.True(token.IsCancellationRequested);
            listener.RecordObservableInstruments();
            Assert.Contains("terminated", outcomes);
            listener.RecordObservableInstruments();
            Assert.Equal(1, outcomes.Count(value => value == "cleanup-timeout"));
            releaseCleanup.TrySetResult();
            Assert.Null(await tokenProbe.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await AssertCleanupTokenEventuallyDisposedAsync(token);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            await tokenProbe.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunAsync_CleanupDeadlineDoesNotJoinBlockingCancellationCallback(bool externalCancellation, bool cleanupSettlesFirst)
    {
        var command = LongRunningCommand(externalCancellation ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(500));
        using var cancellation = new CancellationTokenSource();
        if (externalCancellation) cancellation.CancelAfter(TimeSpan.FromMilliseconds(500));
        using var releaseCallback = new ManualResetEventSlim();
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackProbe = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        var runner = CreateRunner(cleanupTimeout: TimeSpan.FromMilliseconds(150));
        var run = runner.RunAsync(command.Invocation, command.LogicalCommand, async token =>
        {
            registration = token.Register(() =>
            {
                callbackEntered.TrySetResult();
                releaseCallback.Wait();
                callbackProbe.TrySetResult(Record.Exception(() => Assert.True(token.WaitHandle.WaitOne(0))));
                callbackExited.TrySetResult();
            });
            entered.TrySetResult(token);
            await releaseCleanup.Task;
            cleanupExited.TrySetResult();
        }, cancellation.Token);

        try
        {
            var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(externalCancellation ? CommandExecutionStatus.Cancelled : CommandExecutionStatus.TimedOut, result.Status);
            Assert.Contains("后端清理超时", result.StandardError, StringComparison.Ordinal);
            Assert.False(callbackExited.Task.IsCompleted);
            if (cleanupSettlesFirst)
            {
                releaseCleanup.TrySetResult();
                await cleanupExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                releaseCallback.Set();
                await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            // Neither one-sided settlement authorizes disposing the shared cancellation source.
            Assert.True(token.WaitHandle.WaitOne(0));
            releaseCleanup.TrySetResult();
            releaseCallback.Set();
            Assert.Null(await callbackProbe.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await AssertCleanupTokenEventuallyDisposedAsync(token);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            releaseCallback.Set();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            await cleanupExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            registration.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_CleanupDeadlineContainsThrowingCancellationCallbacks(bool externalCancellation)
    {
        var command = LongRunningCommand(externalCancellation ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(500));
        using var cancellation = new CancellationTokenSource();
        if (externalCancellation) cancellation.CancelAfter(TimeSpan.FromMilliseconds(500));
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        var runner = CreateRunner(cleanupTimeout: TimeSpan.FromMilliseconds(150));
        var run = runner.RunAsync(command.Invocation, command.LogicalCommand, async token =>
        {
            registration = token.Register(() =>
            {
                callbackEntered.TrySetResult();
                throw new InvalidOperationException("sensitive cancellation callback detail");
            });
            entered.TrySetResult(token);
            await releaseCleanup.Task;
            cleanupExited.TrySetResult();
        }, cancellation.Token);

        try
        {
            var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(externalCancellation ? CommandExecutionStatus.Cancelled : CommandExecutionStatus.TimedOut, result.Status);
            Assert.Contains("后端清理超时", result.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain("sensitive", result.StandardError, StringComparison.Ordinal);
            Assert.True(token.WaitHandle.WaitOne(0));
            releaseCleanup.TrySetResult();
            await AssertCleanupTokenEventuallyDisposedAsync(token);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            await cleanupExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            registration.Dispose();
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task RunAsync_CleanupLocalExceptionIsNotDeadlineExpiry(bool externalCancellation, int exceptionKind)
    {
        var command = LongRunningCommand(externalCancellation ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(500));
        using var cancellation = new CancellationTokenSource();
        if (externalCancellation) cancellation.CancelAfter(TimeSpan.FromMilliseconds(500));
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);
        CancellationToken cleanupToken = default;
        var runner = CreateRunner(cleanupTimeout: TimeSpan.FromSeconds(2));
        var result = await runner.RunAsync(command.Invocation, command.LogicalCommand, token =>
        {
            cleanupToken = token;
            return Task.FromException(exceptionKind switch
            {
                0 => new TimeoutException("sensitive callback-owned timeout"),
                1 => new OperationCanceledException("sensitive callback-owned cancellation"),
                _ => new InvalidOperationException("sensitive callback-owned failure")
            });
        }, cancellation.Token);

        Assert.Equal(externalCancellation ? CommandExecutionStatus.Cancelled : CommandExecutionStatus.TimedOut, result.Status);
        Assert.Contains("后端清理失败", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("后端清理超时", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", result.StandardError, StringComparison.Ordinal);
        listener.RecordObservableInstruments();
        Assert.Equal(1, outcomes.Count(value => value == "cleanup-failed"));
        listener.RecordObservableInstruments();
        Assert.DoesNotContain("cleanup-timeout", outcomes);
        Assert.False(cleanupToken.IsCancellationRequested);
        await AssertCleanupTokenEventuallyDisposedAsync(cleanupToken);
    }

    private static async Task AssertCleanupTokenEventuallyDisposedAsync(CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
        {
            try { _ = token.WaitHandle; }
            catch (ObjectDisposedException) { return; }
            await Task.Delay(10);
        }
        Assert.Fail("Cleanup cancellation source was not disposed after both task and callback settlement.");
    }

    [Fact]
    public async Task RunAsync_CancelledBeforeStartDoesNotInvokeCleanup()
    {
        var command = LongRunningCommand(TimeSpan.FromSeconds(30));
        var cleanupCalled = false;
        var runner = CreateRunner();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            _ =>
            {
                cleanupCalled = true;
                return Task.CompletedTask;
            },
            cancellation.Token);

        Assert.Equal(CommandExecutionStatus.Cancelled, result.Status);
        Assert.False(cleanupCalled);
    }

    [Fact]
    public async Task RunAsync_HardOutputReadLimitTerminatesAndFailsClosed()
    {
        const int retainedCharacters = 32;
        var options = new AgentOptions
        {
            CommandTimeoutSeconds = 30,
            MaxCommandOutputLength = retainedCharacters
        };
        var runner = new ProcessRunner(
            options,
            TestTerminationTimeout,
            TestOutputDrainTimeout,
            TestCleanupTimeout);
        var command = OutputCommand(
            retainedCharacters * ProcessRunner.MaximumOutputReadMultiplier + 4_096);
        var cleanupCalled = false;
        var outcomes = new ConcurrentQueue<string>();
        using var listener = ListenForSettlementMetrics(outcomes);

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            _ =>
            {
                cleanupCalled = true;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Failed, result.Status);
        Assert.Contains("输出读取失败", result.StandardError, StringComparison.Ordinal);
        Assert.True(cleanupCalled);
        listener.RecordObservableInstruments();
        Assert.Contains("output-read-limit-exceeded", outcomes);
    }

    [Fact]
    public async Task RunAsync_CommandOutputLimitIsFrozenAtConstruction()
    {
        var options = new AgentOptions
        {
            CommandTimeoutSeconds = 30,
            MaxCommandOutputLength = 32
        };
        var runner = new ProcessRunner(
            options,
            TestTerminationTimeout,
            TestOutputDrainTimeout,
            TestCleanupTimeout);
        options.MaxCommandOutputLength = 1_000;
        var command = OutputCommand(200);

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            cleanup: null,
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.Succeeded, result.Status);
        Assert.Equal(32, result.StandardOutput.Length);
        Assert.Contains("[truncated]", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_DefaultTimeoutIsFrozenAtConstruction()
    {
        var options = new AgentOptions
        {
            CommandTimeoutSeconds = 1,
            MaxCommandOutputLength = 10_000
        };
        var runner = new ProcessRunner(
            options,
            TestTerminationTimeout,
            TestOutputDrainTimeout,
            TestCleanupTimeout);
        options.CommandTimeoutSeconds = 30;
        var command = LongRunningCommand(timeout: null);
        var started = Stopwatch.GetTimestamp();

        var result = await runner.RunAsync(
            command.Invocation,
            command.LogicalCommand,
            cleanup: null,
            CancellationToken.None);

        Assert.Equal(CommandExecutionStatus.TimedOut, result.Status);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
    }

    private static ProcessRunner CreateRunner(
        TimeSpan? terminationTimeout = null,
        TimeSpan? outputDrainTimeout = null,
        TimeSpan? cleanupTimeout = null,
        Func<Process, TimeSpan, Task<bool>>? terminationOverride = null) =>
        new(
            new AgentOptions
            {
                CommandTimeoutSeconds = 30,
                MaxCommandOutputLength = 10_000
            },
            terminationTimeout ?? TestTerminationTimeout,
            outputDrainTimeout ?? TestOutputDrainTimeout,
            cleanupTimeout ?? TestCleanupTimeout,
            terminationOverride);

    private static TestCommand CompletedCommand()
    {
        if (OperatingSystem.IsWindows())
        {
            var fileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            string[] arguments = ["/d", "/s", "/c", "echo stdout & echo stderr 1>&2 & exit /b 7"];
            return CreateCommand(fileName, arguments, TimeSpan.FromSeconds(10));
        }

        return CreateCommand(
            "/bin/sh",
            ["-c", "printf 'stdout\\n'; printf 'stderr\\n' >&2; exit 7"],
            TimeSpan.FromSeconds(10));
    }

    private static TestCommand LongRunningCommand(TimeSpan? timeout, string? pidFile = null)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = pidFile is null
                ? "Start-Sleep -Seconds 30"
                : $"Set-Content -LiteralPath '{pidFile.Replace("'", "''", StringComparison.Ordinal)}' -Value $PID; Start-Sleep -Seconds 30";
            return CreateCommand(
                "powershell.exe",
                ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script],
                timeout);
        }

        var shellScript = pidFile is null
            ? "exec sleep 30"
            : $"echo $$ > '{pidFile.Replace("'", "'\\''", StringComparison.Ordinal)}'; exec sleep 30";
        return CreateCommand("/bin/sh", ["-c", shellScript], timeout);
    }

    private static TestCommand OutputCommand(int characterCount)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateCommand(
                "powershell.exe",
                ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", $"[Console]::Out.Write('x' * {characterCount})"],
                TimeSpan.FromSeconds(10));
        }

        return CreateCommand(
            "/bin/sh",
            ["-c", $"printf '%*s' {characterCount} '' | tr ' ' x"],
            TimeSpan.FromSeconds(10));
    }

    private static TestCommand CreateCommand(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout)
    {
        var workingDirectory = Path.GetTempPath();
        return new TestCommand(
            new ProcessInvocation(fileName, arguments, workingDirectory),
            new ShellCommand(fileName, arguments, workingDirectory, timeout));
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static MeterListener ListenForSettlementMetrics(ConcurrentQueue<string> outcomes)
    {
        var listener = new MeterListener();
        var previous = new Dictionary<string, long>(StringComparer.Ordinal);
        var baseline = true;
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(instrument.Name, AgentDiagnostics.CommandProcessSettlementMetricName, StringComparison.Ordinal))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key != "outcome" || tag.Value is not string outcome) continue;
                previous.TryGetValue(outcome, out var oldValue);
                Assert.True(value >= oldValue);
                if (!baseline)
                    for (var index = oldValue; index < value; index++) outcomes.Enqueue(outcome);
                previous[outcome] = value;
            }
        });
        _ = AgentDiagnostics.Meter;
        listener.Start();
        listener.RecordObservableInstruments();
        Assert.Equal(8, previous.Count);
        baseline = false;
        return listener;
    }

    private static MeterListener ListenForHostileSettlementMetrics(Action onMeasurement)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(instrument.Name, AgentDiagnostics.CommandProcessSettlementMetricName, StringComparison.Ordinal))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            onMeasurement();
            throw new InvalidOperationException("simulated hostile command process settlement metric listener");
        });
        listener.Start();
        return listener;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record TestCommand(ProcessInvocation Invocation, ShellCommand LogicalCommand);
}



