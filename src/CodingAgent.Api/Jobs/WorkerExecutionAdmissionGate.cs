using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Execution;

namespace CodingAgent.Api.Jobs;

public sealed record WorkerExecutionAdmissionDecision(
    bool CanAcceptWork,
    string ReasonCode,
    TimeSpan RetryAfter)
{
    internal const string InvalidDecisionReasonCode = "runtime-gate-invalid-decision";
    internal const int MaximumReasonCodeLength = 96;
    internal static readonly TimeSpan InvalidDecisionRetryAfter = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromMinutes(5);

    public static WorkerExecutionAdmissionDecision Accepted(string reasonCode) =>
        new(true, reasonCode, TimeSpan.Zero);

    public static WorkerExecutionAdmissionDecision Denied(string reasonCode, TimeSpan retryAfter) =>
        new(false, reasonCode, retryAfter);

    internal static WorkerExecutionAdmissionDecision FailClosedIfInvalid(
        WorkerExecutionAdmissionDecision? decision)
    {
        if (decision is null ||
            !IsValidReasonCode(decision.ReasonCode) ||
            decision.CanAcceptWork && decision.RetryAfter != TimeSpan.Zero ||
            !decision.CanAcceptWork &&
            (decision.RetryAfter <= TimeSpan.Zero || decision.RetryAfter > MaximumRetryAfter))
        {
            return Denied(InvalidDecisionReasonCode, InvalidDecisionRetryAfter);
        }

        return decision;
    }

    private static bool IsValidReasonCode(string? reasonCode)
    {
        if (string.IsNullOrEmpty(reasonCode) || reasonCode.Length > MaximumReasonCodeLength)
            return false;

        var previousWasSeparator = true;
        foreach (var character in reasonCode)
        {
            if (character == '-')
            {
                if (previousWasSeparator)
                    return false;
                previousWasSeparator = true;
                continue;
            }

            if (character is not (>= 'a' and <= 'z') and not (>= '0' and <= '9'))
                return false;
            previousWasSeparator = false;
        }

        return !previousWasSeparator;
    }
}

public interface IWorkerExecutionAdmissionGate
{
    Task<WorkerExecutionAdmissionDecision> CheckAsync(CancellationToken cancellationToken = default);
}

internal sealed class DisabledWorkerExecutionAdmissionGate : IWorkerExecutionAdmissionGate
{
    internal const string ReasonCode = "worker-execution-disabled";
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    public static DisabledWorkerExecutionAdmissionGate Instance { get; } = new();

    private DisabledWorkerExecutionAdmissionGate() { }

    public Task<WorkerExecutionAdmissionDecision> CheckAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(WorkerExecutionAdmissionDecision.Denied(ReasonCode, RetryAfter));
    }
}

internal enum DeploymentRouteTargetAdmissionStatus
{
    NotRequired,
    Verified,
    Mismatch,
    Unavailable
}

internal sealed class DeploymentRouteWorkerExecutionAdmissionGate(
    AgentDeploymentRouteAdmissionContext admissionContext,
    ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider,
    TimeProvider timeProvider,
    WorkerAdmissionRefreshDelay refreshDelay,
    ILogger<DeploymentRouteWorkerExecutionAdmissionGate> logger) : IWorkerExecutionAdmissionGate
{
    internal static readonly TimeSpan DeniedRetryDelay = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan VerificationRefreshInterval = TimeSpan.FromSeconds(5);

    private readonly object _verificationSync = new();
    private CachedDecision? _cachedDecision;
    private Task<CachedDecision>? _inFlightVerification;
    private int _lastStatus = -1;

    public async Task<WorkerExecutionAdmissionDecision> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cached = Volatile.Read(ref _cachedDecision);
        if (cached is not null && IsFresh(cached))
            return cached.Decision;

        var sharedVerification = GetOrStartSharedVerification();
        cached = await sharedVerification.WaitAsync(cancellationToken).ConfigureAwait(false);
        return cached.Decision;
    }

    private Task<CachedDecision> GetOrStartSharedVerification()
    {
        TaskCompletionSource<CachedDecision> owner;
        Task<CachedDecision> sharedVerification;
        lock (_verificationSync)
        {
            var cached = Volatile.Read(ref _cachedDecision);
            if (cached is not null && IsFresh(cached))
                return Task.FromResult(cached);

            if (_inFlightVerification is not null)
                return _inFlightVerification;

            owner = new TaskCompletionSource<CachedDecision>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            sharedVerification = owner.Task;
            _inFlightVerification = sharedVerification;
        }

        _ = RunSharedVerificationAsync(owner, sharedVerification);
        return sharedVerification;
    }

    private async Task RunSharedVerificationAsync(
        TaskCompletionSource<CachedDecision> completion,
        Task<CachedDecision> sharedVerification)
    {
        var startedAtTimestamp = timeProvider.GetTimestamp();
        CachedDecision cached;
        try
        {
            // Target fingerprinting is process-wide admission evidence. Isolate its synchronous work
            // and let caller cancellation end only that caller's wait, not the shared verification.
            var (status, decision) = await Task.Run(
                    () => Verify(CancellationToken.None),
                    CancellationToken.None)
                .ConfigureAwait(false);
            var checkedAtTimestamp = timeProvider.GetTimestamp();
            var refreshAfter = refreshDelay.Apply(VerificationRefreshInterval);
            cached = new CachedDecision(decision, checkedAtTimestamp, refreshAfter);
            TryRecordMetrics(status, startedAtTimestamp, refreshAfter);
            TryLogTransition(status);
        }
        catch (Exception exception)
        {
            TryLog(() => logger.LogError(
                "Worker deployment-route target shared verification failed with {ExceptionType}.",
                exception.GetType().FullName));
            var checkedAtTimestamp = timeProvider.GetTimestamp();
            cached = new CachedDecision(
                WorkerExecutionAdmissionDecision.Denied(
                    "deployment-route-target-unavailable",
                    DeniedRetryDelay),
                checkedAtTimestamp,
                VerificationRefreshInterval);
            TryRecordMetrics(
                DeploymentRouteTargetAdmissionStatus.Unavailable,
                startedAtTimestamp,
                VerificationRefreshInterval);
            TryLogTransition(DeploymentRouteTargetAdmissionStatus.Unavailable);
        }

        Volatile.Write(ref _cachedDecision, cached);
        lock (_verificationSync)
        {
            if (ReferenceEquals(_inFlightVerification, sharedVerification))
                _inFlightVerification = null;
        }

        completion.TrySetResult(cached);
    }

    private (DeploymentRouteTargetAdmissionStatus Status, WorkerExecutionAdmissionDecision Decision) Verify(
        CancellationToken cancellationToken)
    {
        if (!admissionContext.SignedAttestationAdmitted)
        {
            return (
                DeploymentRouteTargetAdmissionStatus.NotRequired,
                WorkerExecutionAdmissionDecision.Accepted("deployment-route-target-not-required"));
        }

        var expected = admissionContext.TargetEnvironment;
        if (expected is null)
        {
            return (
                DeploymentRouteTargetAdmissionStatus.Unavailable,
                WorkerExecutionAdmissionDecision.Denied(
                    "deployment-route-target-unavailable",
                    DeniedRetryDelay));
        }

        CommandTargetEnvironmentFingerprint? actual;
        try
        {
            actual = environmentFingerprintProvider.ComputeTarget();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (
                DeploymentRouteTargetAdmissionStatus.Unavailable,
                WorkerExecutionAdmissionDecision.Denied(
                    "deployment-route-target-unavailable",
                    DeniedRetryDelay));
        }

        if (actual is null)
        {
            return (
                DeploymentRouteTargetAdmissionStatus.Unavailable,
                WorkerExecutionAdmissionDecision.Denied(
                    "deployment-route-target-unavailable",
                    DeniedRetryDelay));
        }

        if (TargetEquals(expected, actual))
        {
            return (
                DeploymentRouteTargetAdmissionStatus.Verified,
                WorkerExecutionAdmissionDecision.Accepted("deployment-route-target-verified"));
        }

        return (
            DeploymentRouteTargetAdmissionStatus.Mismatch,
            WorkerExecutionAdmissionDecision.Denied(
                "deployment-route-target-mismatch",
                DeniedRetryDelay));
    }

    private static bool TargetEquals(
        CommandTargetEnvironmentFingerprint expected,
        CommandTargetEnvironmentFingerprint actual) =>
        expected.SchemaVersion == actual.SchemaVersion &&
        string.Equals(expected.DescriptorContractId, actual.DescriptorContractId, StringComparison.Ordinal) &&
        FixedTimeDigestEquals(expected.Sha256, actual.Sha256);

    private static bool FixedTimeDigestEquals(string? left, string? right)
    {
        if (left is null || right is null ||
            !CommandCaptureContract.IsLowerSha256(left) ||
            !CommandCaptureContract.IsLowerSha256(right))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));
    }

    private bool IsFresh(CachedDecision cached)
    {
        var elapsed = timeProvider.GetElapsedTime(
            cached.CheckedAtTimestamp,
            timeProvider.GetTimestamp());
        return elapsed >= TimeSpan.Zero && elapsed < cached.RefreshAfter;
    }

    private void TryRecordMetrics(
        DeploymentRouteTargetAdmissionStatus status,
        long startedAtTimestamp,
        TimeSpan refreshAfter)
    {
        try
        {
            RecordMetrics(status, startedAtTimestamp, refreshAfter);
        }
        catch (Exception exception)
        {
            TryLog(() => logger.LogWarning(
                "Worker deployment-route target admission telemetry failed with {ExceptionType}.",
                exception.GetType().FullName));
        }
    }

    private void RecordMetrics(
        DeploymentRouteTargetAdmissionStatus status,
        long startedAtTimestamp,
        TimeSpan refreshAfter)
    {
        var outcome = status switch
        {
            DeploymentRouteTargetAdmissionStatus.NotRequired => "not-required",
            DeploymentRouteTargetAdmissionStatus.Verified => "verified",
            DeploymentRouteTargetAdmissionStatus.Mismatch => "mismatch",
            _ => "unavailable"
        };
        var tags = new TagList { { "outcome", outcome } };
        AgentDiagnostics.WorkerDeploymentRouteAdmissionChecks.Add(1, tags);
        AgentDiagnostics.WorkerDeploymentRouteAdmissionDurationMilliseconds.Record(
            timeProvider.GetElapsedTime(startedAtTimestamp, timeProvider.GetTimestamp()).TotalMilliseconds,
            tags);
        AgentDiagnostics.WorkerRuntimeAdmissionRefreshDelayMilliseconds.Record(
            refreshAfter.TotalMilliseconds,
            new TagList { { "gate", "deployment-route" } });
    }

    private void TryLogTransition(DeploymentRouteTargetAdmissionStatus status) =>
        TryLog(() => LogTransition(status));

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Admission decisions and cache publication must not depend on an observer implementation.
        }
    }

    private void LogTransition(DeploymentRouteTargetAdmissionStatus status)
    {
        var previous = Interlocked.Exchange(ref _lastStatus, (int)status);
        if (previous == (int)status)
            return;

        if (status is DeploymentRouteTargetAdmissionStatus.Verified or
            DeploymentRouteTargetAdmissionStatus.NotRequired)
        {
            logger.LogInformation(
                "Worker deployment-route target admission status changed to {AdmissionStatus}.",
                status);
        }
        else
        {
            logger.LogWarning(
                "Worker deployment-route target admission status changed to {AdmissionStatus}.",
                status);
        }
    }

    private sealed record CachedDecision(
        WorkerExecutionAdmissionDecision Decision,
        long CheckedAtTimestamp,
        TimeSpan RefreshAfter);
}

internal sealed class CompositeWorkerExecutionAdmissionGate : IWorkerExecutionAdmissionGate
{
    private readonly IReadOnlyList<IWorkerExecutionAdmissionGate> _gates;

    public CompositeWorkerExecutionAdmissionGate(params IWorkerExecutionAdmissionGate[] gates)
    {
        ArgumentNullException.ThrowIfNull(gates);
        if (gates.Length == 0 || gates.Any(static gate => gate is null))
            throw new ArgumentException("At least one non-null worker execution admission gate is required.", nameof(gates));

        if (gates.Distinct(ReferenceEqualityComparer.Instance).Count() != gates.Length)
            throw new ArgumentException("Duplicate worker execution admission gate instances are forbidden.", nameof(gates));

        _gates = Array.AsReadOnly(gates.ToArray());
    }

    public async Task<WorkerExecutionAdmissionDecision> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        WorkerExecutionAdmissionDecision? accepted = null;
        foreach (var gate in _gates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid(
                await gate.CheckAsync(cancellationToken).ConfigureAwait(false));
            if (!decision.CanAcceptWork)
                return decision;
            accepted = decision;
        }

        return accepted!;
    }
}


internal sealed class BoundedWorkerExecutionAdmissionGate : IWorkerExecutionAdmissionGate
{
    internal const string TimeoutReasonCode = "runtime-gate-timeout";
    internal static readonly TimeSpan TimeoutRetryAfter = TimeSpan.FromSeconds(5);

    private readonly IWorkerExecutionAdmissionGate _innerGate;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BoundedWorkerExecutionAdmissionGate> _logger;
    private readonly object _sync = new();
    private readonly Func<Action, bool> _enqueueDiagnostic;
    private int _diagnosticRetained;
    private InFlightCheck? _inFlightCheck;

    public BoundedWorkerExecutionAdmissionGate(
        IWorkerExecutionAdmissionGate innerGate,
        TimeSpan timeout,
        TimeProvider timeProvider,
        ILogger<BoundedWorkerExecutionAdmissionGate> logger)
        : this(innerGate, timeout, timeProvider, logger, static callback =>
            ThreadPool.UnsafeQueueUserWorkItem(static action => action(), callback, preferLocal: false))
    {
    }

    internal BoundedWorkerExecutionAdmissionGate(
        IWorkerExecutionAdmissionGate innerGate,
        TimeSpan timeout,
        TimeProvider timeProvider,
        ILogger<BoundedWorkerExecutionAdmissionGate> logger,
        Func<Action, bool> enqueueDiagnostic)
    {
        _innerGate = innerGate ?? throw new ArgumentNullException(nameof(innerGate));
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(timeout), "Worker admission timeout must be between 1 tick and 1 minute.");
        _timeout = timeout;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _enqueueDiagnostic = enqueueDiagnostic ?? throw new ArgumentNullException(nameof(enqueueDiagnostic));
    }

    public async Task<WorkerExecutionAdmissionDecision> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var check = GetOrStartCheck();
        return await check.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private InFlightCheck GetOrStartCheck()
    {
        InFlightCheck check;
        var owner = false;
        lock (_sync)
        {
            check = _inFlightCheck!;
            if (check is null)
            {
                check = new InFlightCheck();
                _inFlightCheck = check;
                owner = true;
            }
        }

        if (owner)
            _ = RunCheckAsync(check);
        return check;
    }

    private async Task RunCheckAsync(InFlightCheck check)
    {
        Task<WorkerExecutionAdmissionDecision> innerTask;
        try
        {
            // A custom gate may block before returning its Task. Isolate that synchronous startup so
            // neither the claim loop nor shutdown cancellation can be held hostage by the provider.
            innerTask = Task.Run(
                async () => await _innerGate.CheckAsync(check.Cancellation.Token).ConfigureAwait(false),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            TryLogUnexpectedFailure(exception);
            check.Completion.TrySetResult(UnavailableDecision());
            CompleteCheck(check);
            return;
        }

        try
        {
            var decision = await innerTask
                .WaitAsync(_timeout, _timeProvider, CancellationToken.None)
                .ConfigureAwait(false);
            check.Completion.TrySetResult(
                WorkerExecutionAdmissionDecision.FailClosedIfInvalid(decision));
        }
        catch (TimeoutException)
        {
            // Publish the denial before signalling cooperative cancellation. The late inner outcome is
            // observed below but can never replace this result or authorize work after the deadline.
            check.Completion.TrySetResult(WorkerExecutionAdmissionDecision.Denied(
                TimeoutReasonCode,
                TimeoutRetryAfter));
            TryLog(() => _logger.LogWarning(
                "Worker runtime admission check exceeded the configured {TimeoutMilliseconds} ms deadline and was denied.",
                _timeout.TotalMilliseconds));
            TryCancel(check.Cancellation);
            await ObserveLateCompletionAsync(innerTask, check.Cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            TryLogUnexpectedFailure(exception);
            check.Completion.TrySetResult(UnavailableDecision());
        }
        finally
        {
            CompleteCheck(check);
        }
    }

    private async Task ObserveLateCompletionAsync(
        Task<WorkerExecutionAdmissionDecision> innerTask,
        CancellationToken timeoutCancellationToken)
    {
        try
        {
            _ = await innerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCancellationToken.IsCancellationRequested)
        {
            // Cooperative timeout cancellation is the expected settlement path.
        }
        catch (Exception exception)
        {
            var exceptionType = exception.GetType().FullName;
            TryLog(() => _logger.LogWarning(
                "Timed-out Worker runtime admission check later failed with {ExceptionType}; the outcome remained denied.",
                exceptionType));
        }
    }

    private void CompleteCheck(InFlightCheck check)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_inFlightCheck, check))
                _inFlightCheck = null;
        }
        check.Cancellation.Dispose();
    }

    private void TryLogUnexpectedFailure(Exception exception)
    {
        var exceptionType = exception.GetType().FullName;
        TryLog(() => _logger.LogError(
            "Worker runtime admission check failed unexpectedly with {ExceptionType} and was denied.",
            exceptionType));
    }

    private static WorkerExecutionAdmissionDecision UnavailableDecision() =>
        WorkerExecutionAdmissionDecision.Denied(
            "runtime-gate-unavailable",
            TimeoutRetryAfter);

    private static void TryCancel(CancellationTokenSource cancellation)
    {
        try
        {
            cancellation.Cancel();
        }
        catch
        {
            // Timeout denial is already authoritative and must not depend on cancellation callbacks.
        }
    }

    private void TryLog(Action log)
    {
        // Best-effort diagnostics: one queued/running callback per instance, never a durable audit.
        // Acquire before queueing; a blocked provider retains only this slot, not the admission flight.
        if (Interlocked.CompareExchange(ref _diagnosticRetained, 1, 0) != 0)
            return;

        try
        {
            if (_enqueueDiagnostic(() => ExecuteDiagnostic(log))) return;
        }
        catch
        {
            // Rejected scheduling must not fall back inline or recursively report a logging failure.
        }
        Volatile.Write(ref _diagnosticRetained, 0);
    }

    private void ExecuteDiagnostic(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Admission decisions and flight cleanup must not depend on an observer implementation.
        }
        finally
        {
            // Only physical settlement releases an accepted callback. No host shutdown/kill guarantee.
            Volatile.Write(ref _diagnosticRetained, 0);
        }
    }

    private sealed class InFlightCheck
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource<WorkerExecutionAdmissionDecision> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

internal sealed class DockerWorkerExecutionAdmissionGate(
    IDockerDaemonProbe probe,
    TimeProvider timeProvider,
    WorkerAdmissionRefreshDelay refreshDelay,
    ILogger<DockerWorkerExecutionAdmissionGate> logger) : IWorkerExecutionAdmissionGate
{
    internal static readonly TimeSpan DeniedRetryDelay = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan ProbeRefreshInterval = TimeSpan.FromSeconds(5);

    private readonly object _probeSync = new();
    private CachedDecision? _cachedDecision;
    private Task<CachedDecision>? _inFlightProbe;
    private int _lastStatus = -1;

    public async Task<WorkerExecutionAdmissionDecision> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var cached = Volatile.Read(ref _cachedDecision);
        if (cached is not null && IsFresh(cached))
            return cached.Decision;

        var sharedProbe = GetOrStartSharedProbe();
        cached = await sharedProbe.WaitAsync(cancellationToken).ConfigureAwait(false);
        return cached.Decision;
    }

    private Task<CachedDecision> GetOrStartSharedProbe()
    {
        TaskCompletionSource<CachedDecision> owner;
        Task<CachedDecision> sharedProbe;
        lock (_probeSync)
        {
            var cached = Volatile.Read(ref _cachedDecision);
            if (cached is not null && IsFresh(cached))
                return Task.FromResult(cached);

            if (_inFlightProbe is not null)
                return _inFlightProbe;

            owner = new TaskCompletionSource<CachedDecision>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            sharedProbe = owner.Task;
            _inFlightProbe = sharedProbe;
        }

        _ = RunSharedProbeAsync(owner, sharedProbe);
        return sharedProbe;
    }

    private async Task RunSharedProbeAsync(
        TaskCompletionSource<CachedDecision> completion,
        Task<CachedDecision> sharedProbe)
    {
        CachedDecision cached;
        try
        {
            // Caller cancellation only ends that wait. The physical probe is process-wide evidence and
            // remains bounded by DockerDaemonProbe's configured operation timeout.
            var (status, decision) = await Task.Run(
                    () => ProbeDecisionAsync(CancellationToken.None),
                    CancellationToken.None)
                .ConfigureAwait(false);
            var checkedAtTimestamp = timeProvider.GetTimestamp();
            var refreshAfter = refreshDelay.Apply(ProbeRefreshInterval);
            cached = new CachedDecision(decision, checkedAtTimestamp, refreshAfter);
            TryRecordRefreshDelay(refreshAfter);
            TryLogTransition(status);
        }
        catch (Exception exception)
        {
            TryLog(() => logger.LogError(
                "Docker runtime admission shared probe failed unexpectedly with {ExceptionType}.",
                exception.GetType().FullName));
            var checkedAtTimestamp = timeProvider.GetTimestamp();
            cached = new CachedDecision(
                WorkerExecutionAdmissionDecision.Denied("docker-daemon-unavailable", DeniedRetryDelay),
                checkedAtTimestamp,
                ProbeRefreshInterval);
        }

        Volatile.Write(ref _cachedDecision, cached);
        lock (_probeSync)
        {
            if (ReferenceEquals(_inFlightProbe, sharedProbe))
                _inFlightProbe = null;
        }

        completion.TrySetResult(cached);
    }

    private async Task<(DockerDaemonProbeStatus Status, WorkerExecutionAdmissionDecision Decision)> ProbeDecisionAsync(
        CancellationToken cancellationToken)
    {
        DockerDaemonProbeStatus status;
        try
        {
            status = (await probe.ProbeAsync(cancellationToken)).Status;
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            TryLog(() => logger.LogError(
                "Docker runtime admission probe failed unexpectedly with {ExceptionType}.",
                exception.GetType().FullName));
            status = DockerDaemonProbeStatus.Unavailable;
        }

        var decision = status switch
        {
            DockerDaemonProbeStatus.Verified =>
                WorkerExecutionAdmissionDecision.Accepted("docker-daemon-verified"),
            DockerDaemonProbeStatus.Unverified =>
                WorkerExecutionAdmissionDecision.Accepted("docker-daemon-unpinned"),
            DockerDaemonProbeStatus.IdentityMismatch =>
                WorkerExecutionAdmissionDecision.Denied("docker-daemon-identity-mismatch", DeniedRetryDelay),
            DockerDaemonProbeStatus.TimedOut =>
                WorkerExecutionAdmissionDecision.Denied("docker-daemon-probe-timeout", DeniedRetryDelay),
            DockerDaemonProbeStatus.InvalidResponse =>
                WorkerExecutionAdmissionDecision.Denied("docker-daemon-invalid-response", DeniedRetryDelay),
            DockerDaemonProbeStatus.UnsupportedResourceLimits =>
                WorkerExecutionAdmissionDecision.Denied("docker-daemon-resource-limits-unsupported", DeniedRetryDelay),
            DockerDaemonProbeStatus.InvalidConfiguration =>
                WorkerExecutionAdmissionDecision.Denied("docker-daemon-invalid-configuration", DeniedRetryDelay),
            _ => WorkerExecutionAdmissionDecision.Denied("docker-daemon-unavailable", DeniedRetryDelay)
        };
        return (status, decision);
    }

    private bool IsFresh(CachedDecision cached)
    {
        var elapsed = timeProvider.GetElapsedTime(
            cached.CheckedAtTimestamp,
            timeProvider.GetTimestamp());
        return elapsed >= TimeSpan.Zero && elapsed < cached.RefreshAfter;
    }

    private sealed record CachedDecision(
        WorkerExecutionAdmissionDecision Decision,
        long CheckedAtTimestamp,
        TimeSpan RefreshAfter);

    private static void TryRecordRefreshDelay(TimeSpan refreshAfter)
    {
        try
        {
            AgentDiagnostics.WorkerRuntimeAdmissionRefreshDelayMilliseconds.Record(
                refreshAfter.TotalMilliseconds,
                new TagList { { "gate", "docker-daemon" } });
        }
        catch
        {
            // Admission decisions and cache publication must not depend on an observer implementation.
        }
    }

    private void TryLogTransition(DockerDaemonProbeStatus status) =>
        TryLog(() => LogTransition(status));

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Admission decisions and cache publication must not depend on an observer implementation.
        }
    }

    private void LogTransition(DockerDaemonProbeStatus status)
    {
        var previous = Interlocked.Exchange(ref _lastStatus, (int)status);
        if (previous == (int)status)
            return;

        if (status == DockerDaemonProbeStatus.Verified)
        {
            logger.LogInformation("Docker runtime admission is enabled because daemon identity is verified.");
        }
        else if (status == DockerDaemonProbeStatus.Unverified)
        {
            logger.LogWarning("Docker runtime admission is enabled without a pinned daemon identity; this is not valid for Production.");
        }
        else
        {
            logger.LogWarning(
                "Docker runtime admission is disabled because the daemon probe status is {ProbeStatus}.",
                status);
        }
    }
}

