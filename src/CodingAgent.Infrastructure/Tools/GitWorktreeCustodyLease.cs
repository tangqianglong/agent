using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Utilities;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.Infrastructure.Tools;

/// <summary>
/// Holds ordinary Git worktree mutations out by keeping Git's own HEAD and index transactions open.
/// The processes are intentionally long-lived: Git owns and cleans its lock files on a graceful
/// abort/EOF, while an unexpected process exit or lease disposal cancels <see cref="CustodyLostToken"/>.
/// </summary>
internal sealed class GitWorktreeCustodyLease : IGitWorktreeCustodyLease
{
    private const int Active = 0;
    private const int Lost = 1;
    private const int Disposing = 2;
    private const int Disposed = 3;
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ProcessStopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProcessKillTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProcessOutputDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly ShellCommand _indexCommand;
    private readonly ShellCommand _headCommand;
    private readonly string _indexLockPath;
    private readonly string _headLockPath;
    private readonly IProjectLockLease _mutationLease;
    private readonly TimeSpan _acquisitionTimeout;
    private readonly object _disposeSync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _custodyLost = new();
    private readonly CancellationToken _custodyLostToken;
    private readonly CancellationTokenSource _monitorStop = new();
    private GuardProcess? _indexProcess;
    private GuardProcess? _headProcess;
    private Task _monitor = Task.CompletedTask;
    private Task? _disposeTask;
    private Exception? _lossFailure;
    private int _state = Active;

    private GitWorktreeCustodyLease(
        ShellCommand indexCommand,
        ShellCommand headCommand,
        string indexLockPath,
        string headLockPath,
        IProjectLockLease mutationLease,
        TimeSpan acquisitionTimeout)
    {
        _indexCommand = indexCommand;
        _headCommand = headCommand;
        _indexLockPath = Path.GetFullPath(indexLockPath);
        _headLockPath = Path.GetFullPath(headLockPath);
        _mutationLease = mutationLease;
        _acquisitionTimeout = acquisitionTimeout;
        _custodyLostToken = _custodyLost.Token;
    }

    public CancellationToken CustodyLostToken => _custodyLostToken;

    public static async Task<IGitWorktreeCustodyLease> AcquireAsync(
        ShellCommand indexCommand,
        ShellCommand headCommand,
        string indexLockPath,
        string headLockPath,
        string expectedReferenceName,
        IProjectLockLease mutationLease,
        TimeSpan acquisitionTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mutationLease);
        if (acquisitionTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(acquisitionTimeout));

        var lease = new GitWorktreeCustodyLease(
            indexCommand,
            headCommand,
            indexLockPath,
            headLockPath,
            mutationLease,
            acquisitionTimeout);
        try
        {
            await lease.AcquireCoreAsync(expectedReferenceName, cancellationToken);
            return lease;
        }
        catch (Exception acquisitionFailure)
        {
            await GitCustodyCleanup.AfterFailedAcquireAsync(acquisitionFailure, () => lease.DisposeAsync().AsTask());
            throw;
        }
    }

    public async ValueTask EnsureActiveAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureActiveWithoutGateAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (GitWorktreeCustodyLostException exception)
        {
            MarkLost(exception);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReleaseHeadReferenceGuardAsync(CancellationToken cancellationToken)
    {
        var headReleased = false;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await EnsureActiveWithoutGateAsync(cancellationToken);
            var head = Interlocked.Exchange(ref _headProcess, null);
            if (head is null)
                throw LostException("Git HEAD custody was already released.");
            headReleased = true;

            await head.StopAsync(abortReferenceTransaction: true, ProcessStopTimeout);
            await EnsureActiveWithoutGateAsync(cancellationToken);
        }
        catch (ProjectLockLeaseLostException)
        {
            if (headReleased)
                MarkLost();
            throw;
        }
        catch (GitWorktreeCustodyLostException exception)
        {
            MarkLost(exception);
            throw;
        }
        catch (OperationCanceledException) when (headReleased)
        {
            MarkLost();
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            MarkLost();
            throw LostException("Git HEAD custody could not be released safely for reference publication.", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReacquireHeadReferenceGuardAsync(
        string expectedReferenceName,
        CancellationToken cancellationToken)
    {
        var gateAcquired = false;
        try
        {
            await _gate.WaitAsync(cancellationToken);
            gateAcquired = true;
            await EnsureActiveWithoutGateAsync(cancellationToken);
            if (_headProcess is not null)
                throw LostException("Git HEAD custody is already active.");

            var head = await GuardProcess.StartHeadTransactionAsync(
                _headCommand,
                _headLockPath,
                expectedReferenceName,
                _acquisitionTimeout,
                cancellationToken);
            Interlocked.Exchange(ref _headProcess, head);
            WatchGuardOutput(head);
            await EnsureActiveWithoutGateAsync(cancellationToken);
        }
        catch (ProjectLockLeaseLostException)
        {
            MarkLost();
            throw;
        }
        catch (GitWorktreeCustodyUnavailableException exception)
        {
            MarkLost();
            throw LostException("Git HEAD custody could not be reacquired after reference publication.", exception);
        }
        catch (GitWorktreeCustodyLostException exception)
        {
            MarkLost(exception);
            throw;
        }
        catch (OperationCanceledException)
        {
            MarkLost();
            throw;
        }
        catch (Exception exception)
        {
            MarkLost();
            throw LostException("Git HEAD custody could not be reacquired after reference publication.", exception);
        }
        finally
        {
            if (gateAcquired)
                _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        Task task;
        TaskCompletionSource? owner = null;
        lock (_disposeSync)
        {
            if (_disposeTask is null)
            {
                owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = owner.Task;
            }

            task = _disposeTask;
        }

        if (owner is not null)
            _ = CompleteDisposeAsync(owner);

        return new ValueTask(task);
    }

    private async Task CompleteDisposeAsync(TaskCompletionSource completion)
    {
        try
        {
            await DisposeCoreAsync();
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Interlocked.Exchange(ref _state, Disposing);
        CancelWithoutThrowing(_custodyLost);
        CancelWithoutThrowing(_monitorStop);
        List<Exception>? failures = null;
        try
        {
            await _monitor;
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }

        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            var head = Interlocked.Exchange(ref _headProcess, null);
            if (head is not null)
            {
                try
                {
                    await head.StopAsync(abortReferenceTransaction: true, ProcessStopTimeout);
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }

            var index = Interlocked.Exchange(ref _indexProcess, null);
            if (index is not null)
            {
                try
                {
                    await index.StopAsync(abortReferenceTransaction: false, ProcessStopTimeout);
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _state, Disposed);
            _gate.Release();
            _monitorStop.Dispose();
            _custodyLost.Dispose();
        }

        if (failures is { Count: 1 })
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is { Count: > 1 })
            throw new AggregateException("Multiple failures occurred while releasing Git worktree custody.", failures);
    }

    private async Task AcquireCoreAsync(string expectedReferenceName, CancellationToken cancellationToken)
    {
        await _mutationLease.EnsureActiveAsync(cancellationToken);
        GitCustodyCleanup.EnsureLockAvailable(_indexLockPath);
        GitCustodyCleanup.EnsureLockAvailable(_headLockPath);

        _indexProcess = await GuardProcess.StartIndexTransactionAsync(
            _indexCommand,
            _indexLockPath,
            _acquisitionTimeout,
            cancellationToken);
        _headProcess = await GuardProcess.StartHeadTransactionAsync(
            _headCommand,
            _headLockPath,
            expectedReferenceName,
            _acquisitionTimeout,
            cancellationToken);

        await _mutationLease.EnsureActiveAsync(cancellationToken);
        var outputFailure = GetGuardOutputFailure();
        if (outputFailure is not null)
            throw new GitWorktreeCustodyUnavailableException("Git custody output supervision failed during acquisition.", outputFailure);
        if (!HasLiveGuard(_indexProcess, _indexLockPath) || !HasLiveGuard(_headProcess, _headLockPath))
            throw new GitWorktreeCustodyUnavailableException("Git worktree custody did not retain both Git transaction locks.");

        WatchGuardOutput(_indexProcess!);
        WatchGuardOutput(_headProcess!);
        if (Volatile.Read(ref _state) != Active)
            throw new GitWorktreeCustodyUnavailableException(
                "Git custody output supervision failed while activating the guards.", Volatile.Read(ref _lossFailure));
        _monitor = MonitorAsync();
    }

    private async ValueTask EnsureActiveWithoutGateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _mutationLease.EnsureActiveAsync(cancellationToken);
        ThrowIfGuardReadersFailed();
        ThrowIfNotActive();
        if (!HasLiveGuard(_indexProcess, _indexLockPath) ||
            (_headProcess is not null && !HasLiveGuard(_headProcess, _headLockPath)))
        {
            throw LostException("Git worktree custody could not prove continued ownership.");
        }
    }

    private async Task MonitorAsync()
    {
        using var timer = new PeriodicTimer(MonitorInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_monitorStop.Token))
            {
                await _gate.WaitAsync(_monitorStop.Token);
                try
                {
                    if (Volatile.Read(ref _state) != Active)
                        return;

                    ThrowIfGuardReadersFailed();
                    var index = Volatile.Read(ref _indexProcess);
                    var head = Volatile.Read(ref _headProcess);
                    if (!HasLiveGuard(index, _indexLockPath) ||
                        (head is not null && !HasLiveGuard(head, _headLockPath)))
                    {
                        MarkLost();
                        return;
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (_monitorStop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            MarkLost(exception);
        }
    }

    private void WatchGuardOutput(GuardProcess guard) =>
        guard.ObserveOutputFailures(failure => OnGuardOutputFailure(guard, failure));

    private void OnGuardOutputFailure(GuardProcess guard, Exception failure)
    {
        // A stopped/released generation is no longer authoritative. The callback
        // never takes _gate: a failing reader must invalidate custody even while
        // another operation is waiting inside a guarded section.
        if (Volatile.Read(ref _state) != Active ||
            (!ReferenceEquals(guard, Volatile.Read(ref _indexProcess)) &&
             !ReferenceEquals(guard, Volatile.Read(ref _headProcess))))
            return;
        MarkLost(LostException("A Git custody output reader failed while custody was active.", failure));
    }

    private Exception? GetGuardOutputFailure()
    {
        var index = Volatile.Read(ref _indexProcess)?.GetOutputFailure();
        var head = Volatile.Read(ref _headProcess)?.GetOutputFailure();
        return index is not null && head is not null
            ? new AggregateException("Both Git custody guards have output reader failures.", index, head)
            : index ?? head;
    }

    private void ThrowIfGuardReadersFailed()
    {
        var failure = GetGuardOutputFailure();
        if (failure is not null)
            throw LostException("Git custody output supervision can no longer prove healthy readers.", failure);
    }

    private void ThrowIfNotActive()
    {
        if (Volatile.Read(ref _state) != Active)
            throw LostException("Git worktree custody is no longer active.", Volatile.Read(ref _lossFailure));
    }

    private void MarkLost(Exception? failure = null)
    {
        if (failure is not null)
            Interlocked.CompareExchange(ref _lossFailure, failure, null);
        if (Interlocked.CompareExchange(ref _state, Lost, Active) != Active)
            return;
        CancelWithoutThrowing(_custodyLost);
        CancelWithoutThrowing(_monitorStop);
    }

    private static bool HasLiveGuard(GuardProcess? process, string lockPath) =>
        process is not null && !process.HasExited && File.Exists(lockPath);

    private static GitWorktreeCustodyLostException LostException(string message, Exception? innerException = null) =>
        new(message, innerException);

    private static void CancelWithoutThrowing(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
        }
    }

    internal static ProcessStartInfo CreateGuardProcessStartInfo(ShellCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName,
            WorkingDirectory = command.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in command.Arguments)
            startInfo.ArgumentList.Add(argument);
        ProcessEnvironmentPolicy.Apply(
            startInfo,
            command.ClearInheritedEnvironment,
            command.EnvironmentVariables);
        return startInfo;
    }

    private sealed class GuardProcess : IDisposable
    {
        private readonly Process _process;
        private readonly GitCustodyProcessInput _input;
        private readonly string _lockPath;
        private readonly Task<string> _errorTask;
        private Task<string>? _outputTask;
        private Task[] _failureObservers = [];
        private readonly object _stopSync = new();
        private Task? _stopTask;

        private GuardProcess(Process process, GitCustodyProcessInput input, string lockPath, Task<string> errorTask, Task<string>? outputTask)
        {
            _process = process;
            _input = input;
            _lockPath = lockPath;
            _errorTask = errorTask;
            _outputTask = outputTask;
        }

        public Exception? GetOutputFailure()
        {
            var error = GitCustodyProcessOutput.GetReaderFailure(_errorTask);
            var output = GitCustodyProcessOutput.GetReaderFailure(Volatile.Read(ref _outputTask));
            return error is not null && output is not null
                ? new AggregateException("Git custody stdout and stderr readers both failed.", output, error)
                : output ?? error;
        }

        public void ObserveOutputFailures(Action<Exception> onFailure)
        {
            if (_failureObservers.Length != 0)
                throw new InvalidOperationException("Git custody output failure observers are already attached.");
            _failureObservers = _outputTask is null
                ? [GitCustodyProcessOutput.ObserveFailureAsync(_errorTask, onFailure)]
                : [GitCustodyProcessOutput.ObserveFailureAsync(_errorTask, onFailure),
                   GitCustodyProcessOutput.ObserveFailureAsync(_outputTask, onFailure)];
        }

        private void EnsureAcquisitionReadersHealthy()
        {
            var failure = GetOutputFailure();
            if (failure is not null)
                throw new GitWorktreeCustodyUnavailableException("Git custody output reader failed before acquisition completed.", failure);
        }

        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        public static async Task<GuardProcess> StartIndexTransactionAsync(
            ShellCommand command,
            string lockPath,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            GitCustodyCleanup.EnsureLockAvailable(lockPath);

            var (process, input) = Start(command);
            var errorTask = ReadBoundedAsync(process.StandardError);
            var outputTask = ReadBoundedAsync(process.StandardOutput);
            var guard = new GuardProcess(process, input, lockPath, errorTask, outputTask);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(timeout);
                while (!File.Exists(lockPath))
                {
                    guard.EnsureAcquisitionReadersHealthy();
                    if (guard.HasExited)
                    {
                        throw new GitWorktreeCustodyUnavailableException(
                            "Git index transaction exited before custody was acquired: " + await GitCustodyProcessOutput.ReadDiagnosticAsync(errorTask, deadline.Token));
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
                }

                guard.EnsureAcquisitionReadersHealthy();
                if (guard.HasExited)
                {
                    throw new GitWorktreeCustodyUnavailableException(
                        "Git index transaction exited while custody was being acquired: " + await GitCustodyProcessOutput.ReadDiagnosticAsync(errorTask, deadline.Token));
                }
                return guard;
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                var acquisitionFailure = new GitWorktreeCustodyUnavailableException(
                    "Timed out acquiring the Git index transaction.", exception);
                await GitCustodyCleanup.AfterFailedAcquireAsync(
                    acquisitionFailure, () => guard.StopAsync(abortReferenceTransaction: false, ProcessStopTimeout));
                throw acquisitionFailure;
            }
            catch (Exception acquisitionFailure)
            {
                await GitCustodyCleanup.AfterFailedAcquireAsync(
                    acquisitionFailure, () => guard.StopAsync(abortReferenceTransaction: false, ProcessStopTimeout));
                throw;
            }
        }

        public static async Task<GuardProcess> StartHeadTransactionAsync(
            ShellCommand command,
            string lockPath,
            string expectedReferenceName,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            GitCustodyCleanup.EnsureLockAvailable(lockPath);

            var (process, input) = Start(command);
            var errorTask = ReadBoundedAsync(process.StandardError);
            var guard = new GuardProcess(process, input, lockPath, errorTask, outputTask: null);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(timeout);
                await process.StandardInput.WriteAsync(
                    $"start\noption no-deref\nsymref-verify HEAD {expectedReferenceName}\nprepare\n".AsMemory(),
                    deadline.Token);
                await process.StandardInput.FlushAsync(deadline.Token);

                while (true)
                {
                    guard.EnsureAcquisitionReadersHealthy();
                    var line = await GitCustodyReadinessLineReader.ReadAsync(process.StandardOutput, deadline.Token);
                    if (line is null)
                    {
                        throw new GitWorktreeCustodyUnavailableException(
                            "Git HEAD transaction exited before custody was acquired: " + await GitCustodyProcessOutput.ReadDiagnosticAsync(errorTask, deadline.Token));
                    }
                    if (string.Equals(line, "prepare: ok", StringComparison.Ordinal))
                        break;
                }

                // Hand stdout to exactly one continuous reader after readiness;
                // never overlap it with the bounded prepare response reader above.
                guard._outputTask = ReadBoundedAsync(process.StandardOutput);
                guard.EnsureAcquisitionReadersHealthy();
                if (guard.HasExited || !File.Exists(lockPath))
                {
                    throw new GitWorktreeCustodyUnavailableException(
                        "Git HEAD transaction did not retain its prepared lock.");
                }
                return guard;
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                var acquisitionFailure = new GitWorktreeCustodyUnavailableException(
                    "Timed out acquiring the Git HEAD transaction.", exception);
                await GitCustodyCleanup.AfterFailedAcquireAsync(
                    acquisitionFailure, () => guard.StopAsync(abortReferenceTransaction: true, ProcessStopTimeout));
                throw acquisitionFailure;
            }
            catch (Exception acquisitionFailure)
            {
                await GitCustodyCleanup.AfterFailedAcquireAsync(
                    acquisitionFailure, () => guard.StopAsync(abortReferenceTransaction: true, ProcessStopTimeout));
                throw;
            }
        }

        public Task StopAsync(bool abortReferenceTransaction, TimeSpan timeout)
        {
            Task task;
            TaskCompletionSource? owner = null;
            lock (_stopSync)
            {
                if (_stopTask is null)
                {
                    owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _stopTask = owner.Task;
                }

                task = _stopTask;
            }

            if (owner is not null)
                _ = CompleteStopAsync(owner, abortReferenceTransaction, timeout);

            return task;
        }

        private async Task CompleteStopAsync(
            TaskCompletionSource completion,
            bool abortReferenceTransaction,
            TimeSpan timeout)
        {
            try
            {
                await GitCustodyCleanup.StopAndVerifyAsync(
                    () => StopCoreAsync(abortReferenceTransaction, timeout),
                    () => GitCustodyCleanup.EnsureLockAbsent(_lockPath));
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }

        private async Task StopCoreAsync(bool abortReferenceTransaction, TimeSpan timeout)
        {
            Exception? gracefulStopFailure = null;
            try
            {
                // One graceful deadline covers the synchronous stdin worker AND exit.
                // Capturing StandardInput at process start transfers its close ownership
                // away from Process.Dispose, which must not flush it on this caller.
                using var deadline = new CancellationTokenSource(timeout);
                var inputClose = _input.CloseAsync(abortReferenceTransaction && !HasExited, deadline.Token);
                try
                {
                    await inputClose.WaitAsync(deadline.Token);
                    await _process.WaitForExitAsync(deadline.Token);
                }
                catch (Exception exception)
                {
                    gracefulStopFailure = exception;
                    var killFailure = TryKill(_process);
                    using var killDeadline = new CancellationTokenSource(ProcessKillTimeout);
                    try
                    {
                        await _process.WaitForExitAsync(killDeadline.Token);
                    }
                    catch (Exception terminationException)
                    {
                        throw new GitWorktreeCustodyLostException(
                            "Git custody transaction could not be confirmed stopped after forced termination.",
                            CombineFailures(exception, killFailure, terminationException));
                    }

                    if (killFailure is not null)
                        gracefulStopFailure = CombineFailures(exception, killFailure);
                }

                await ObserveOutputAsync(ProcessOutputDrainTimeout, gracefulStopFailure, inputClose);
            }
            finally
            {
                Dispose();
            }
        }

        public void Dispose() => _process.Dispose();

        private static (Process Process, GitCustodyProcessInput Input) Start(ShellCommand command)
        {
            var startInfo = CreateGuardProcessStartInfo(command);
            var input = GitCustodyProcessInput.Reserve();
            var process = new Process { StartInfo = startInfo };
            try
            {
                process.Start();
                input.Attach(process.StandardInput);
                return (process, input);
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
            {
                try { process.Dispose(); }
                finally { input.ReleaseUnused(); }
                throw new GitWorktreeCustodyUnavailableException("Git custody process could not be started.", exception);
            }
        }

        private Task ObserveOutputAsync(TimeSpan timeout, Exception? stopFailure, Task inputClose)
        {
            var tasks = new List<Task> { inputClose, _errorTask };
            if (_outputTask is not null)
                tasks.Add(_outputTask);
            tasks.AddRange(_failureObservers);
            var output = Task.WhenAll(tasks);
            return GitCustodyProcessOutput.DrainAsync(output, timeout, stopFailure);
        }

        private static async Task<string> ReadBoundedAsync(StreamReader reader)
        {
            var buffer = new BoundedTextBuffer(8192);
            var chunk = ArrayPool<char>.Shared.Rent(1024);
            try
            {
                while (true)
                {
                    var read = await reader.ReadAsync(chunk.AsMemory());
                    if (read == 0)
                        break;
                    buffer.Append(chunk.AsSpan(0, read));
                }
                return buffer.ToString();
            }
            finally
            {
                ArrayPool<char>.Shared.Return(chunk);
            }
        }

        private static Exception? TryKill(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (Exception exception) when (exception is Win32Exception or NotSupportedException)
            {
                return exception;
            }
        }

        private static Exception CombineFailures(params Exception?[] failures)
        {
            var present = failures.Where(static failure => failure is not null).Cast<Exception>().ToArray();
            return present.Length == 1
                ? present[0]
                : new AggregateException("Multiple failures occurred while stopping a Git custody transaction.", present);
        }
    }
}
