using CodingAgent.Api.Configuration;
using Microsoft.Extensions.Options;

namespace CodingAgent.Api.Observability;

/// <summary>
/// Defers EventListener construction (including synchronous SDK command callbacks) until
/// the hosted lifecycle startup barrier. Owns one construction attempt and one listener.
/// </summary>
internal sealed class AgentSelfDiagnosticsStartupService : IHostedLifecycleService, IDisposable
{
    private readonly object _gate = new();
    private readonly Func<AgentOpenTelemetrySelfDiagnostics> _create;
    private readonly AgentDiagnosticsInitialization _initialization;
    private readonly AgentDiagnosticsStartupService _barrier;
    private AgentOpenTelemetrySelfDiagnostics? _listener;
    private Task? _startup;
    private bool _closed;

    // Do not resolve the listener via DI: IHostedService resolution precedes every StartingAsync.
    public AgentSelfDiagnosticsStartupService(
        ILogger<AgentOpenTelemetrySelfDiagnostics> logger,
        IOptions<AgentObservabilityOptions> options,
        TimeProvider timeProvider)
        : this(() => new AgentOpenTelemetrySelfDiagnostics(logger, options, timeProvider), TimeProvider.System) { }

    internal AgentSelfDiagnosticsStartupService(Func<AgentOpenTelemetrySelfDiagnostics> create, TimeProvider startupTimeProvider)
    {
        _create = create;
        _initialization = new AgentDiagnosticsInitialization(Initialize);
        _barrier = new AgentDiagnosticsStartupService(_initialization, startupTimeProvider);
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return _startup ??= _closed
                ? Task.FromException(new ObjectDisposedException(nameof(AgentSelfDiagnosticsStartupService)))
                : InitializeStartupAsync(cancellationToken);
        }
    }

    private async Task InitializeStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _barrier.StartingAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate) ObjectDisposedException.ThrowIf(_closed, this);
        }
        catch
        {
            // Never synchronously dispose or join a possibly blocked EventListener on rejection.
            // A not-yet-published listener remains the worker's responsibility until it returns.
            lock (_gate) _closed = true;
            throw;
        }
    }

    private void Initialize()
    {
        lock (_gate) ObjectDisposedException.ThrowIf(_closed, this);
        var listener = _create();
        var transferred = false;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                _listener = listener;
                transferred = true;
            }
        }
        finally
        {
            // Late completion after timeout/cancellation/disposal may not publish a new listener.
            // Cleanup stays on the retained physical worker, outside the lifecycle gate.
            if (!transferred) listener.Dispose();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);
    public Task StartedAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        AgentOpenTelemetrySelfDiagnostics? listener;
        lock (_gate) listener = _listener;
        // Keep the listener alive through provider shutdown; only emit existing suppression summaries.
        return listener?.StopAsync(cancellationToken) ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        AgentOpenTelemetrySelfDiagnostics? listener;
        lock (_gate)
        {
            _closed = true;
            listener = _listener;
            _listener = null;
        }
        // Exactly one owner takes a published listener. No hard disposal deadline is promised.
        listener?.Dispose();
    }

    internal int Attempts => _initialization.Attempts;
    internal int Retained => _initialization.Retained;
    internal Task<bool> Completion => _initialization.Completion;
    internal bool ListenerOwned { get { lock (_gate) return _listener is not null; } }
    internal bool TryJoinWorker(TimeSpan timeout) => _initialization.TryJoinWorker(timeout);
}
