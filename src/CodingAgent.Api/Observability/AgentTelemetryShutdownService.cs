using System.Threading.Channels;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace CodingAgent.Api.Observability;

internal interface IAgentTelemetryProviderShutdown
{
    bool ShutdownTraces(int timeoutMilliseconds);

    bool ShutdownMetrics(int timeoutMilliseconds);
}

// This adapter is terminal and used only after business hosted services stop. Calling the
// SDK Shutdown API also stops the metric periodic worker; do not replace it with ForceFlush.
internal sealed class AgentTelemetryProviderShutdown(
    TracerProvider tracerProvider,
    MeterProvider meterProvider) : IAgentTelemetryProviderShutdown
{
    public bool ShutdownTraces(int timeoutMilliseconds) =>
        tracerProvider.Shutdown(timeoutMilliseconds);

    public bool ShutdownMetrics(int timeoutMilliseconds) =>
        meterProvider.Shutdown(timeoutMilliseconds);
}

/// <summary>
/// Shuts down traces and metrics after business hosted services stop, before provider disposal.
/// Shutdown waits for SDK batch/periodic worker termination within the shared budget; ForceFlush
/// alone can report an empty queue while an export is still running. Neither result is a delivery
/// receipt. Failure diagnostics are isolated from provider callbacks.
/// Provider callbacks remain synchronous: a timeout argument is not a process-hard deadline.
/// </summary>
internal sealed class AgentTelemetryShutdownService(
    IAgentTelemetryProviderShutdown providerShutdown,
    IOptions<Configuration.AgentObservabilityOptions> options,
    TimeProvider timeProvider,
    ILogger<AgentTelemetryShutdownService> logger) : IHostedService
{
    private const string TraceSignal = "traces";
    private const string MetricSignal = "metrics";

    private readonly int _flushTimeoutMilliseconds = options.Value.ShutdownFlushTimeoutMilliseconds;
    private readonly ShutdownLogDispatcher _diagnostics = new(logger);
    private readonly TaskCompletionSource _stopCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stopStarted;

    internal Task DiagnosticCompletion => _diagnostics.Completion;

    internal int RetainedDiagnosticCount => _diagnostics.Retained;

    internal int ActiveDiagnosticCount => _diagnostics.Active;

    internal int FaultedDiagnosticCount => _diagnostics.Faulted;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // The first invocation owns cancellation and the original deadline. Never redispatch,
        // retry or detach an unfinished provider callback on a repeated StopAsync invocation.
        if (Interlocked.CompareExchange(ref _stopStarted, 1, 0) != 0)
        {
            return _stopCompletion.Task;
        }

        try
        {
            var startedAt = timeProvider.GetTimestamp();
            ShutdownSignal(TraceSignal, providerShutdown.ShutdownTraces, startedAt, cancellationToken);
            ShutdownSignal(MetricSignal, providerShutdown.ShutdownMetrics, startedAt, cancellationToken);
            _stopCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _stopCompletion.TrySetException(exception);
        }
        finally
        {
            // Close admission, not physical logger activity. Never await diagnostic delivery here.
            _diagnostics.Close();
        }

        return _stopCompletion.Task;
    }

    private void ShutdownSignal(
        string signal,
        Func<int, bool> shutdown,
        long startedAt,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            _diagnostics.Enqueue(new(ShutdownDiagnosticKind.Canceled, signal));
            return;
        }

        var elapsed = timeProvider.GetElapsedTime(startedAt, timeProvider.GetTimestamp());
        var remainingMilliseconds =
            _flushTimeoutMilliseconds - (long)Math.Ceiling(Math.Max(0, elapsed.TotalMilliseconds));
        if (remainingMilliseconds <= 0)
        {
            _diagnostics.Enqueue(new(ShutdownDiagnosticKind.Deadline, signal));
            return;
        }

        try
        {
            if (!shutdown((int)Math.Min(remainingMilliseconds, int.MaxValue)))
            {
                _diagnostics.Enqueue(new(ShutdownDiagnosticKind.Incomplete, signal));
            }
        }
        catch (Exception)
        {
            // Do not attach the exception: exporter exceptions can contain endpoints, response payloads,
            // local paths, or credentials. Host shutdown must continue even if final export fails.
            _diagnostics.Enqueue(new(ShutdownDiagnosticKind.Failed, signal));
        }
    }

    private enum ShutdownDiagnosticKind
    {
        Canceled,
        Deadline,
        Incomplete,
        Failed
    }

    private readonly record struct ShutdownDiagnostic(ShutdownDiagnosticKind Kind, string Signal);

    // There is one producer: the first StopAsync invocation. Each of two signals emits at most
    // one typed record, so the lifetime retention bound is TWO, including the active callback.
    // This object holds only a logger and fixed diagnostics, never the flusher, request or exception.
    private sealed class ShutdownLogDispatcher(ILogger<AgentTelemetryShutdownService> logger)
    {
        private readonly Channel<ShutdownDiagnostic> _queue = Channel.CreateBounded<ShutdownDiagnostic>(
            new BoundedChannelOptions(2)
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _started;
        private int _retained;
        private int _active;
        private int _faulted;

        public Task Completion => _completion.Task;

        public int Retained => Volatile.Read(ref _retained);

        public int Active => Volatile.Read(ref _active);

        public int Faulted => Volatile.Read(ref _faulted);

        public void Enqueue(ShutdownDiagnostic diagnostic)
        {
            Interlocked.Increment(ref _retained);
            if (!_queue.Writer.TryWrite(diagnostic))
            {
                Interlocked.Decrement(ref _retained);
                return;
            }

            if (!_started)
            {
                _started = true;
                if (ExecutionContext.IsFlowSuppressed())
                {
                    _ = Task.Run(DrainAsync);
                }
                else
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        _ = Task.Run(DrainAsync);
                    }
                }
            }
        }

        public void Close()
        {
            _queue.Writer.TryComplete();
            if (!_started)
            {
                _completion.TrySetResult();
            }
        }

        private async Task DrainAsync()
        {
            await foreach (var diagnostic in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _active, 1);
                try
                {
                    var message = diagnostic.Kind switch
                    {
                        ShutdownDiagnosticKind.Canceled => "OpenTelemetry provider shutdown skipped because the host deadline was canceled. signal={Signal}",
                        ShutdownDiagnosticKind.Deadline => "OpenTelemetry provider shutdown exhausted its shared deadline. signal={Signal}",
                        ShutdownDiagnosticKind.Incomplete => "OpenTelemetry provider shutdown did not complete successfully. signal={Signal}",
                        _ => "OpenTelemetry provider shutdown failed without exposing exporter payload. signal={Signal}"
                    };
                    logger.LogWarning(message, diagnostic.Signal);
                }
                catch (Exception)
                {
                    // No recursive logging, retries or exception payloads on a failed logger.
                    Interlocked.Increment(ref _faulted);
                }
                finally
                {
                    Interlocked.Exchange(ref _active, 0);
                    Interlocked.Decrement(ref _retained);
                }
            }

            _completion.TrySetResult();
        }
    }
}
