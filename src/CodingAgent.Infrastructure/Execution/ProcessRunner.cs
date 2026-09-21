using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Application.Utilities;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Execution;

internal sealed record ProcessInvocation(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string?>? EnvironmentVariables = null,
    bool ClearEnvironment = false,
    bool RequireCompleteOutput = false,
    bool RequireUtf8Output = false);

internal interface IProcessRunner
{
    Task<CommandResult> RunAsync(
        ProcessInvocation invocation,
        ShellCommand logicalCommand,
        Func<CancellationToken, Task>? cleanup,
        CancellationToken cancellationToken);
}

internal sealed class ProcessRunner : IProcessRunner
{
    private static readonly TimeSpan DefaultProcessTerminationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultProcessOutputDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultCleanupTimeout = TimeSpan.FromSeconds(20);
    internal const int MaximumOutputReadMultiplier = 8;
    private static readonly Encoding StrictUtf8Output = new UTF8Encoding(false, true);

    private readonly TimeSpan _defaultCommandTimeout;
    private readonly int _maxCommandOutputLength;
    private readonly long _maxCommandOutputReadLength;
    private readonly TimeSpan _processTerminationTimeout;
    private readonly TimeSpan _processOutputDrainTimeout;
    private readonly TimeSpan _cleanupTimeout;
    private readonly Func<Process, TimeSpan, Task<bool>>? _terminationOverride;
    private readonly ProcessCleanupAdmissionGate _cleanupAdmission;
    private readonly ArrayPool<char> _outputBufferPool;

    public ProcessRunner(AgentOptions options)
        : this(
            options,
            DefaultProcessTerminationTimeout,
            DefaultProcessOutputDrainTimeout,
            DefaultCleanupTimeout)
    { }

    internal ProcessRunner(
        AgentOptions options,
        TimeSpan processTerminationTimeout,
        TimeSpan processOutputDrainTimeout,
        TimeSpan cleanupTimeout,
        Func<Process, TimeSpan, Task<bool>>? terminationOverride = null,
        ProcessCleanupAdmissionGate? cleanupAdmission = null,
        ArrayPool<char>? outputBufferPool = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ValidateCommandExecutionPolicy();
        EnsurePositive(processTerminationTimeout, nameof(processTerminationTimeout));
        EnsurePositive(processOutputDrainTimeout, nameof(processOutputDrainTimeout));
        EnsurePositive(cleanupTimeout, nameof(cleanupTimeout));
        _defaultCommandTimeout = TimeSpan.FromSeconds(options.CommandTimeoutSeconds);
        _maxCommandOutputLength = options.MaxCommandOutputLength;
        _maxCommandOutputReadLength = checked((long)_maxCommandOutputLength * MaximumOutputReadMultiplier);
        _processTerminationTimeout = processTerminationTimeout;
        _processOutputDrainTimeout = processOutputDrainTimeout;
        _cleanupTimeout = cleanupTimeout;
        _terminationOverride = terminationOverride;
        _cleanupAdmission = cleanupAdmission ?? ProcessCleanupAdmissionGate.Shared;
        _outputBufferPool = outputBufferPool ?? ArrayPool<char>.Shared;
    }

    public async Task<CommandResult> RunAsync(
        ProcessInvocation invocation,
        ShellCommand logicalCommand,
        Func<CancellationToken, Task>? cleanup,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(logicalCommand);
        var logicalArguments = CommandArgumentPolicy.CaptureProcessTransportValid(
            logicalCommand.Arguments, "logicalCommand.Arguments");
        var nativeArguments = ReferenceEquals(logicalCommand.Arguments, invocation.Arguments)
            ? logicalArguments
            : CommandArgumentPolicy.CaptureProcessTransportValid(invocation.Arguments, "invocation.Arguments");

        ProcessPathPolicy.EnsureProcessTransportValid(invocation.FileName, "invocation.FileName");
        ProcessPathPolicy.EnsureProcessTransportValid(invocation.WorkingDirectory, "invocation.WorkingDirectory");

        var executable = Path.GetFileNameWithoutExtension(logicalCommand.FileName);
        var argumentsText = CommandDisplay.FormatProcessArguments(logicalArguments);
        var start = Stopwatch.GetTimestamp();
        var commandTimeout = logicalCommand.Timeout ?? _defaultCommandTimeout;
        // Reject invalid or unbounded timeouts before any child can perform a side effect.
        // The upper limit matches the existing Docker command execution boundary.
        if (commandTimeout <= TimeSpan.Zero || commandTimeout > TimeSpan.FromDays(1))
            return Result(CommandExecutionStatus.Rejected, "Command timeout must be within (0, 24h].");

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = invocation.FileName,
                WorkingDirectory = invocation.WorkingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var argument in nativeArguments) process.StartInfo.ArgumentList.Add(argument);
        ProcessEnvironmentPolicy.Apply(
            process.StartInfo,
            invocation.ClearEnvironment,
            invocation.EnvironmentVariables);

        var processStarted = false;
        Task<string>? outputTask = null;
        Task<string>? errorTask = null;
        using var cleanupReservation = cleanup is null ? null : _cleanupAdmission.TryAcquire();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cleanup is not null && cleanupReservation is null)
                return Result(CommandExecutionStatus.Rejected, "命令未启动：process-cleanup-capacity-exhausted。");
            if (!process.Start()) throw new InvalidOperationException("命令进程未能启动。");
            processStarted = true;
            outputTask = ReadProcessOutputAsync(process.StandardOutput, "stdout", invocation);
            errorTask = ReadProcessOutputAsync(process.StandardError, "stderr", invocation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(commandTimeout);
            var exitTask = process.WaitForExitAsync(timeout.Token);
            var outputReadTask = ThrowWhenOutputReadFailsAsync(outputTask, errorTask);
            var firstCompletion = await Task.WhenAny(exitTask, outputReadTask);
            if (ReferenceEquals(firstCompletion, outputReadTask)) await outputReadTask;
            await exitTask;

            var output = await DrainOutputAsync(outputTask, errorTask);
            if (!output.IsComplete)
            {
                TryCloseOutputStreams(process);
                var cleanupOutcome = await CleanupAsync(cleanup, cleanupReservation);
                return Result(
                    CommandExecutionStatus.Failed,
                    AppendCleanupDiagnostic(OutputSettlementError(output.Status), cleanupOutcome));
            }

            return new CommandResult
            {
                Status = process.ExitCode == 0 ? CommandExecutionStatus.Succeeded : CommandExecutionStatus.Failed,
                FileName = executable,
                Arguments = argumentsText,
                ExitCode = process.ExitCode,
                StandardOutput = output.StandardOutput,
                StandardError = output.StandardError,
                Duration = Stopwatch.GetElapsedTime(start)
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await SettleAbnormalCompletionAsync(
                process,
                processStarted,
                outputTask,
                errorTask,
                cleanup,
                CommandExecutionStatus.TimedOut,
                "命令执行超时。");
        }
        catch (OperationCanceledException)
        {
            return await SettleAbnormalCompletionAsync(
                process,
                processStarted,
                outputTask,
                errorTask,
                cleanup,
                CommandExecutionStatus.Cancelled,
                "命令已取消。");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return await SettleAbnormalCompletionAsync(
                process,
                processStarted,
                outputTask,
                errorTask,
                cleanup,
                CommandExecutionStatus.Failed,
                BackendFailureDiagnostic(exception));
        }

        CommandResult Result(CommandExecutionStatus status, string error) => new()
        {
            Status = status,
            FileName = executable,
            Arguments = argumentsText,
            StandardError = error,
            Duration = Stopwatch.GetElapsedTime(start)
        };

        async Task<CommandResult> SettleAbnormalCompletionAsync(
            Process runningProcess,
            bool started,
            Task<string>? standardOutputTask,
            Task<string>? standardErrorTask,
            Func<CancellationToken, Task>? cleanupAction,
            CommandExecutionStatus expectedStatus,
            string expectedError)
        {
            if (!started) return Result(expectedStatus, expectedError);

            if (!await TerminateAndConfirmExitAsync(runningProcess))
            {
                TryCloseOutputStreams(runningProcess);
                ObserveInBackground(standardOutputTask, standardErrorTask);
                throw new CommandProcessOutcomeIndeterminateException(
                    "Host process termination could not be confirmed; no terminal command result is available.");
            }

            var output = await DrainOutputAsync(standardOutputTask, standardErrorTask);
            if (!output.IsComplete) TryCloseOutputStreams(runningProcess);
            var cleanupOutcome = await CleanupAsync(cleanupAction, cleanupReservation);
            return output.IsComplete
                ? Result(expectedStatus, AppendCleanupDiagnostic(expectedError, cleanupOutcome))
                : Result(
                    CommandExecutionStatus.Failed,
                    AppendCleanupDiagnostic(OutputSettlementError(output.Status), cleanupOutcome));
        }
    }

    private async Task<string> ReadProcessOutputAsync(StreamReader reader, string streamName, ProcessInvocation invocation)
    {
        if (!invocation.RequireUtf8Output)
            return await ReadBoundedAsync(reader, streamName, invocation.RequireCompleteOutput);

        // The original redirected reader is still unread. Process owns its base stream;
        // this task owns only the strict wrapper, including during late drain/observation.
        // Disabling BOM detection prevents switching to a permissive UTF-16/32 decoder.
        // No preamble is stripped: a valid UTF-8 BOM remains literal U+FEFF evidence.
        using var strictReader = new StreamReader(reader.BaseStream, StrictUtf8Output,
            detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        return await ReadBoundedAsync(strictReader, streamName, invocation.RequireCompleteOutput);
    }

    internal async Task<string> ReadBoundedAsync(StreamReader reader, string streamName, bool requireCompleteOutput = false)
    {
        var buffer = new BoundedTextBuffer(_maxCommandOutputLength);
        var chunk = _outputBufferPool.Rent(4096);
        long totalCharacters = 0;
        try
        {
            int read;
            while ((read = await reader.ReadAsync(chunk.AsMemory(0, chunk.Length), CancellationToken.None)) > 0)
            {
                totalCharacters = checked(totalCharacters + read);
                if (totalCharacters > _maxCommandOutputReadLength)
                {
                    AgentDiagnostics.TryRecordCommandProcessSettlement("output-read-limit-exceeded");
                    throw new IOException(
                        $"Command {streamName} exceeded the hard process-transfer limit of " +
                        $"{_maxCommandOutputReadLength} characters.");
                }
                buffer.Append(chunk.AsSpan(0, read));
                // Evidence-bearing commands must not turn a bounded excerpt into successful output.
                // Consume the actual retention state before it is lost in string conversion.
                if (requireCompleteOutput && buffer.IsTruncated)
                {
                    throw new IOException(
                        $"Command {streamName} exceeded the complete-output retention limit of " +
                        $"{_maxCommandOutputLength} characters.");
                }
            }
            return buffer.ToString();
        }
        catch (DecoderFallbackException)
        {
            // Decoder exceptions can contain raw payload bytes. Preserve neither the
            // exception nor its message; settle through the existing IO failure path.
            throw new IOException($"Command {streamName} contained invalid UTF-8 output.");
        }
        finally
        {
            // Output may contain credentials. Erase the full rental (including unused capacity)
            // while we still own it, even when a pool drops the array instead of retaining it.
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chunk.AsSpan()));
            _outputBufferPool.Return(chunk);
        }
    }

    private static async Task ThrowWhenOutputReadFailsAsync(Task<string> outputTask, Task<string> errorTask)
    {
        var first = await Task.WhenAny(outputTask, errorTask);
        await first;
        await (ReferenceEquals(first, outputTask) ? errorTask : outputTask);
    }

    private async Task<bool> TerminateAndConfirmExitAsync(Process process)
    {
        if (_terminationOverride is not null)
        {
            var overrideResult = await _terminationOverride(process, _processTerminationTimeout);
            AgentDiagnostics.TryRecordCommandProcessSettlement(overrideResult ? "terminated" : "termination-unconfirmed");
            return overrideResult;
        }

        if (HasExited(process))
        {
            AgentDiagnostics.TryRecordCommandProcessSettlement("terminated");
            return true;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // The process may have exited concurrently. The bounded wait below is authoritative.
        }

        try
        {
            await process.WaitForExitAsync().WaitAsync(_processTerminationTimeout);
        }
        catch (Exception exception) when (exception is TimeoutException or Win32Exception or InvalidOperationException)
        {
            // Confirm with HasExited below; a completion can race the timeout or backend exception.
        }

        var exited = HasExited(process);
        AgentDiagnostics.TryRecordCommandProcessSettlement(exited ? "terminated" : "termination-unconfirmed");
        return exited;
    }

    private async Task<OutputDrainResult> DrainOutputAsync(
        Task<string>? outputTask,
        Task<string>? errorTask)
    {
        var output = outputTask ?? Task.FromResult(string.Empty);
        var error = errorTask ?? Task.FromResult(string.Empty);
        var combined = Task.WhenAll(output, error);
        try
        {
            var values = await combined.WaitAsync(_processOutputDrainTimeout);
            return new OutputDrainResult(OutputDrainStatus.Completed, values[0], values[1]);
        }
        catch (TimeoutException)
        {
            AgentDiagnostics.TryRecordCommandProcessSettlement("output-drain-timeout");
            ObserveInBackground(combined);
            return new OutputDrainResult(OutputDrainStatus.TimedOut, string.Empty, string.Empty);
        }
        catch (Exception)
        {
            AgentDiagnostics.TryRecordCommandProcessSettlement("output-drain-failed");
            ObserveInBackground(combined);
            return new OutputDrainResult(OutputDrainStatus.Failed, string.Empty, string.Empty);
        }
    }

    private Task<CleanupOutcome> CleanupAsync(
        Func<CancellationToken, Task>? cleanup,
        ProcessCleanupAdmissionGate.Lease? reservation)
    {
        // Detach the whole async lifecycle, including late cancellation/settlement, not only dispatch.
        // Restore flow synchronously; AsyncFlowControl must never cross an await.
        if (ExecutionContext.IsFlowSuppressed()) return CleanupCoreAsync(cleanup, reservation);
        using (ExecutionContext.SuppressFlow())
            return CleanupCoreAsync(cleanup, reservation);
    }

    private async Task<CleanupOutcome> CleanupCoreAsync(
        Func<CancellationToken, Task>? cleanup,
        ProcessCleanupAdmissionGate.Lease? reservation)
    {
        if (cleanup is null) return CleanupOutcome.NotRequired;

        // The backend owns token callbacks: never invoke them from a CTS timer or join them on return.
        var timeout = new CancellationTokenSource();
        var cleanupLease = reservation!.TransferToSettlement();
        Task cleanupTask;
        try
        {
            cleanupTask = Task.Run(() => cleanup(timeout.Token), CancellationToken.None);
        }
        catch (Exception)
        {
            timeout.Dispose();
            cleanupLease.Dispose();
            AgentDiagnostics.TryRecordCommandProcessSettlement("cleanup-failed");
            return CleanupOutcome.Failed;
        }

        using var deadline = new CancellationTokenSource();
        var cancellationTask = Task.CompletedTask;
        try
        {
            var deadlineTask = Task.Delay(_cleanupTimeout, deadline.Token);
            var completed = await Task.WhenAny(cleanupTask, deadlineTask);
            if (completed != cleanupTask)
            {
                cancellationTask = timeout.CancelAsync();
                AgentDiagnostics.TryRecordCommandProcessSettlement("cleanup-timeout");
                return CleanupOutcome.TimedOut;
            }

            // A backend-thrown TimeoutException is failure, not evidence that our deadline expired.
            await cleanupTask;
            AgentDiagnostics.TryRecordCommandProcessSettlement("cleanup-completed");
            return CleanupOutcome.Completed;
        }
        catch (Exception)
        {
            AgentDiagnostics.TryRecordCommandProcessSettlement("cleanup-failed");
            return CleanupOutcome.Failed;
        }
        finally
        {
            // Only the runner-owned delay uses this source; no backend callbacks can run here.
            deadline.Cancel();
            _ = ObserveCleanupSettlementAndDisposeAsync(timeout, cleanupTask, cancellationTask, cleanupLease);
        }
    }

    private static async Task ObserveCleanupSettlementAndDisposeAsync(
        CancellationTokenSource timeout,
        Task cleanupTask,
        Task cancellationTask,
        ProcessCleanupAdmissionGate.Lease cleanupLease)
    {
        try
        {
            // Both owners may still use the token/WaitHandle after the logical timeout result.
            await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Observe late backend/callback failures without replacing the returned command status.
        }
        finally
        {
            timeout.Dispose();
            cleanupLease.Dispose();
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static void TryCloseOutputStreams(Process process)
    {
        try { process.StandardOutput.Close(); }
        catch (Exception) { }
        try { process.StandardError.Close(); }
        catch (Exception) { }
    }

    private static void ObserveInBackground(params Task?[] tasks)
    {
        foreach (var task in tasks)
        {
            if (task is null) continue;
            _ = task.ContinueWith(
                static completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    // Exception payloads may contain dispatch-only paths or unbounded, attacker-controlled text.
    // Preserve a bounded reason/native code without reading Message, Data or nested exceptions.
    private static string BackendFailureDiagnostic(Exception exception) => exception switch
    {
        Win32Exception native => $"命令执行后端不可用：process-os-error (native={native.NativeErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}).",
        IOException => "命令执行后端不可用：process-io-error。",
        _ => "命令执行后端不可用：process-state-error。"
    };

    private static string OutputSettlementError(OutputDrainStatus status) => status switch
    {
        OutputDrainStatus.TimedOut => "命令进程已退出，但输出管道未在期限内关闭。",
        _ => "命令进程已退出，但输出读取失败。"
    };

    private static string AppendCleanupDiagnostic(string error, CleanupOutcome outcome) => outcome switch
    {
        CleanupOutcome.Failed => $"{error} 后端清理失败，残留资源须由外部回收策略处理。",
        CleanupOutcome.TimedOut => $"{error} 后端清理超时，残留资源须由外部回收策略处理。",
        _ => error
    };

    private static void EnsurePositive(TimeSpan value, string parameterName)
    {
        if (value <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(parameterName);
    }

    private enum OutputDrainStatus
    {
        Completed,
        TimedOut,
        Failed
    }

    private enum CleanupOutcome
    {
        NotRequired,
        Completed,
        Failed,
        TimedOut
    }

    private sealed record OutputDrainResult(
        OutputDrainStatus Status,
        string StandardOutput,
        string StandardError)
    {
        public bool IsComplete => Status == OutputDrainStatus.Completed;
    }
}

internal static class CommandDisplay
{
    public static string FormatArguments(IReadOnlyList<string> arguments)
    {
        var captured = CommandArgumentPolicy.CaptureValid(arguments, nameof(arguments));
        var formatted = FormatArgumentText(captured);
        CommandArgumentPolicy.EnsureFormattedValid(formatted, nameof(arguments));
        return formatted;
    }

    // Best-effort diagnostics only after denial. Authoritative result/receipt formatting
    // must keep using FormatArguments so invalid canonical arguments cannot be hidden.
    public static string FormatRejectedArguments(IReadOnlyList<string>? arguments)
    {
        try
        {
            return FormatArguments(arguments!);
        }
        catch (Exception exception) when (exception is
                   ArgumentException or
                   InvalidOperationException or
                   IndexOutOfRangeException or
                   NotSupportedException)
        {
            return string.Empty;
        }
    }

    public static string FormatProcessArguments(IReadOnlyList<string> arguments)
    {
        var captured = CommandArgumentPolicy.CaptureProcessTransportValid(arguments, nameof(arguments));
        var formatted = FormatArgumentText(captured);
        CommandArgumentPolicy.EnsureFormattedProcessTransportValid(formatted, nameof(arguments));
        return formatted;
    }

    private static string FormatArgumentText(IReadOnlyList<string> arguments) =>
        string.Join(' ', arguments.Select(FormatArgument));

    // Encode each logical argument using the CommandLineToArgvW quoting rules. The result is
    // display-friendly but, unlike naive whitespace quoting, remains one-to-one with the captured
    // argument vector (including empty values, embedded quotes, and trailing backslashes).
    private static string FormatArgument(string value)
    {
        if (value.Length > 0 && !value.Any(character => char.IsWhiteSpace(character) || character == '"'))
            return value;

        var formatted = new StringBuilder(value.Length + 2).Append('"');
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                formatted.Append('\\', checked(backslashes * 2 + 1)).Append('"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                formatted.Append('\\', backslashes);
                backslashes = 0;
            }
            formatted.Append(character);
        }

        if (backslashes > 0)
            formatted.Append('\\', checked(backslashes * 2));
        return formatted.Append('"').ToString();
    }
}
