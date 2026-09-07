using System.Runtime.CompilerServices;
using CodingAgent.Application.Observability;

namespace CodingAgent.Api.Observability;

/// <summary>
/// One process-owned callback, never restarted after timeout, cancellation or failure.
/// Retention ends only when the callback really returns. The worker never captures request context.
/// </summary>
internal sealed class AgentDiagnosticsInitialization(Action initialize)
{
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _worker;
    private int _started;
    private int _retained;

    internal Task<bool> Completion => _completion.Task;
    internal int Attempts => Volatile.Read(ref _started);
    internal int Retained => Volatile.Read(ref _retained);

    internal Task<bool> Start()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
        {
            Volatile.Write(ref _retained, 1);
            try
            {
                _worker = new Thread(Run) { IsBackground = true, Name = "Agent diagnostic initialization" };
                _worker.UnsafeStart();
            }
            catch (Exception)
            {
                Volatile.Write(ref _retained, 0);
                _completion.TrySetResult(false);
            }
        }
        return _completion.Task;
    }

    private void Run()
    {
        var succeeded = false;
        try
        {
            initialize();
            succeeded = true;
        }
        catch (Exception)
        {
            // Do not retain or log exception payloads from arbitrary InstrumentPublished observers.
        }
        finally
        {
            Volatile.Write(ref _retained, 0);
            _completion.TrySetResult(succeeded);
        }
    }

    // For physical teardown evidence. Host startup never waits indefinitely for a blocked callback.
    internal bool TryJoinWorker(TimeSpan timeout) => _worker is null || _worker.Join(timeout);
}

/// <summary>
/// StartingAsync is completed for ALL lifecycle services before ANY hosted StartAsync, including
/// Kestrel. Failure therefore prevents workload start even when ServicesStartConcurrently is enabled.
/// This is not a deadline for service construction, provider disposal or process termination.
/// </summary>
internal sealed class AgentDiagnosticsStartupService : IHostedLifecycleService
{
    internal static readonly AgentDiagnosticsInitialization ProcessInitialization = new(InitializeProcessDiagnostics);
    internal static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(5);
    internal const string FailureMessage = "Agent diagnostics initialization failed; process replacement is required.";
    internal const string TimeoutMessage = "Agent diagnostics initialization deadline exceeded; host startup rejected.";
    private readonly AgentDiagnosticsInitialization _initialization;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private Task? _startup;

    public AgentDiagnosticsStartupService(TimeProvider timeProvider) : this(ProcessInitialization, timeProvider) { }

    internal AgentDiagnosticsStartupService(AgentDiagnosticsInitialization initialization, TimeProvider timeProvider)
    {
        _initialization = initialization;
        _timeProvider = timeProvider;
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            // A repeated call observes the original terminal outcome; late completion cannot resurrect it.
            return _startup ??= InitializeAsync(cancellationToken);
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool initialized;
        try
        {
            initialized = await _initialization.Start()
                .WaitAsync(StartupDeadline, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException(TimeoutMessage);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!initialized)
            throw new InvalidOperationException(FailureMessage);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitializeProcessDiagnostics()
    {
        RuntimeHelpers.RunClassConstructor(typeof(AgentDiagnostics).TypeHandle);
        // Also reject an incomplete initializer if a recursive/cyclic type-init path returned early.
        if (!AgentDiagnostics.InstrumentsInitialized)
            throw new InvalidOperationException(FailureMessage);
    }

    public Task StartAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);
    public Task StartedAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
