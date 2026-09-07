using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace CodingAgent.Api.Observability;

/// <summary>
/// Exposes stable, payload-free process metrics without relying on prerelease instrumentation packages.
/// One <see cref="Process"/> and one <see cref="Meter"/> are owned for the application lifetime.
/// </summary>
public sealed class AgentProcessMetrics : IHostedLifecycleService, IDisposable
{
    public const string MeterName = "CodingAgent.Process";
    public const string WorkingSetMetricName = "coding_agent.process.memory.working_set";
    public const string CpuTimeMetricName = "coding_agent.process.cpu.time";
    public const string ThreadCountMetricName = "coding_agent.process.thread.count";
    public const string HandleCountMetricName = "coding_agent.process.handle.count";

    private const string MeterVersion = "1.0.0";

    private readonly object _processGate = new();
    private readonly object _lifecycleGate = new();
    private readonly AgentDiagnosticsInitialization _initialization;
    private readonly AgentDiagnosticsStartupService _startupBarrier;
    private Process? _process;
    private Meter? _meter;
    private Task? _starting;
    private int _disposed;
    private int _ready;

    // DI construction must not allocate native resources or invoke arbitrary instrument listeners.
    public AgentProcessMetrics()
    {
        _initialization = new AgentDiagnosticsInitialization(Initialize);
        _startupBarrier = new AgentDiagnosticsStartupService(_initialization, TimeProvider.System);
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycleGate)
        {
            return _starting ??= Volatile.Read(ref _disposed) != 0
                ? Task.FromException(new ObjectDisposedException(nameof(AgentProcessMetrics)))
                : _startupBarrier.StartingAsync(cancellationToken);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);
    public Task StartedAsync(CancellationToken cancellationToken) => StartingAsync(cancellationToken);
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void Initialize()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var process = Process.GetCurrentProcess();
        Meter? meter = null;
        var transferred = false;
        try
        {
            lock (_processGate)
            {
                _process = process;
            }
            meter = new Meter(MeterName, MeterVersion);
            meter.CreateObservableGauge(
                WorkingSetMetricName,
                ObserveWorkingSet,
                unit: "By",
                description: "Physical memory currently assigned to the Coding Agent process.");
            meter.CreateObservableCounter(
                CpuTimeMetricName,
                ObserveCpuTime,
                unit: "s",
                description: "Cumulative CPU time consumed by the Coding Agent process.");
            meter.CreateObservableGauge(
                ThreadCountMetricName,
                ObserveThreadCount,
                unit: "{thread}",
                description: "Number of operating-system threads in the Coding Agent process.");

            if (OperatingSystem.IsWindows())
            {
                meter.CreateObservableGauge(
                    HandleCountMetricName,
                    ObserveHandleCount,
                    unit: "{handle}",
                    description: "Number of operating-system handles opened by the Coding Agent process.");
            }
            lock (_lifecycleGate)
            {
                // Timeout/cancellation stops admission, not the physical worker. Disposal may have
                // returned while a listener was blocked: such resources must never be committed.
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                _meter = meter;
                Volatile.Write(ref _ready, 1);
                transferred = true;
            }
        }
        finally
        {
            if (!transferred)
                ReleaseResources(meter, process);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Meter? meter;
        lock (_lifecycleGate)
        {
            Volatile.Write(ref _ready, 0);
            meter = _meter;
            _meter = null;
        }
        // An uncommitted Meter/Process remains exclusively owned by the initialization worker.
        // Never close its Process underneath a still-running publication or cleanup callback.
        if (meter is not null)
            ReleaseResources(meter, _process);
    }

    private void ReleaseResources(Meter? meter, Process? process)
    {
        try
        {
            // Synchronous observer cleanup can block or throw; no hard disposal deadline is claimed.
            meter?.Dispose();
        }
        finally
        {
            lock (_processGate)
            {
                try { process?.Dispose(); }
                finally
                {
                    if (ReferenceEquals(_process, process))
                        _process = null;
                }
            }
        }
    }

    private IEnumerable<Measurement<long>> ObserveWorkingSet()
    {
        if (TryReadProcess(static process => process.WorkingSet64, out var workingSet))
            yield return new Measurement<long>(workingSet);
    }

    private IEnumerable<Measurement<double>> ObserveCpuTime()
    {
        if (TryReadProcess(static process => process.TotalProcessorTime.TotalSeconds, out var cpuSeconds))
            yield return new Measurement<double>(cpuSeconds);
    }

    private IEnumerable<Measurement<long>> ObserveThreadCount()
    {
        if (TryReadProcess(static process => (long)process.Threads.Count, out var threadCount))
            yield return new Measurement<long>(threadCount);
    }

    private IEnumerable<Measurement<long>> ObserveHandleCount()
    {
        if (TryReadProcess(static process => (long)process.HandleCount, out var handleCount))
            yield return new Measurement<long>(handleCount);
    }

    private bool TryReadProcess<T>(Func<Process, T> read, out T value)
    {
        value = default!;
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _ready) == 0)
            return false;

        lock (_processGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _ready) == 0 || _process is null)
                return false;

            try
            {
                _process.Refresh();
                value = read(_process);
                return true;
            }
            catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or Win32Exception)
            {
                // Observable callbacks must not destabilize collection or application shutdown.
                // In particular, unsupported process properties are omitted rather than reported as zero.
                return false;
            }
        }
    }
}
