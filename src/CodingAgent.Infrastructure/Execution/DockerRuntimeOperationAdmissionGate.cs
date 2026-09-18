using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Observability;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Infrastructure.Execution;

public enum DockerRuntimeOperationKind
{
    CommandDispatch,
    Reconciliation,
    ReconciliationCleanup,
    ExternalCleanup,
    EphemeralCleanup,
    WorkspaceCleanup
}

public enum DockerRuntimeAdmissionFreshness
{
    Cached,
    Fresh
}

public readonly record struct DockerRuntimeOperationAdmissionDecision(
    bool CanExecute,
    string Reason)
{
    public static DockerRuntimeOperationAdmissionDecision Accepted(string reason) => new(true, reason);
    public static DockerRuntimeOperationAdmissionDecision Denied(string reason) => new(false, reason);
}

/// <summary>
/// Guards every Docker operation entry point, not only Worker queue admission. Fresh checks are used
/// immediately before dispatch and destructive cleanup; read-only reconciliation may reuse a short,
/// monotonic cache to avoid a Docker CLI process storm.
/// </summary>
public interface IDockerRuntimeOperationAdmissionGate
{
    Task<DockerRuntimeOperationAdmissionDecision> CheckAsync(
        DockerRuntimeOperationKind operation,
        DockerRuntimeAdmissionFreshness freshness,
        CancellationToken cancellationToken = default);
}

internal static class DockerRuntimeOperationAdmissionInput
{
    internal static void Validate(
        DockerRuntimeOperationKind operation,
        DockerRuntimeAdmissionFreshness freshness)
    {
        // Treat enum values as untrusted inputs. Reject before reading cache evidence or joining
        // physical work; an unknown freshness must never turn a request into a repeated-probe loop.
        if (operation is not (DockerRuntimeOperationKind.CommandDispatch or
            DockerRuntimeOperationKind.Reconciliation or
            DockerRuntimeOperationKind.ReconciliationCleanup or
            DockerRuntimeOperationKind.ExternalCleanup or
            DockerRuntimeOperationKind.EphemeralCleanup or
            DockerRuntimeOperationKind.WorkspaceCleanup))
        {
            throw new ArgumentOutOfRangeException(
                nameof(operation), operation, "Unknown Docker runtime operation.");
        }

        if (freshness is not (DockerRuntimeAdmissionFreshness.Cached or DockerRuntimeAdmissionFreshness.Fresh))
        {
            throw new ArgumentOutOfRangeException(
                nameof(freshness), freshness, "Unknown Docker runtime admission freshness.");
        }
    }
}

internal sealed class AllowAllDockerRuntimeOperationAdmissionGate : IDockerRuntimeOperationAdmissionGate
{
    public static AllowAllDockerRuntimeOperationAdmissionGate Instance { get; } = new();

    private AllowAllDockerRuntimeOperationAdmissionGate() { }

    public Task<DockerRuntimeOperationAdmissionDecision> CheckAsync(
        DockerRuntimeOperationKind operation,
        DockerRuntimeAdmissionFreshness freshness,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DockerRuntimeOperationAdmissionInput.Validate(operation, freshness);
        return Task.FromResult(
            DockerRuntimeOperationAdmissionDecision.Accepted("docker-runtime-admission-not-required"));
    }
}

public sealed class DockerDaemonRuntimeOperationAdmissionGate(
    IDockerDaemonProbe probe,
    ILogger<DockerDaemonRuntimeOperationAdmissionGate> logger) : IDockerRuntimeOperationAdmissionGate
{
    internal static readonly TimeSpan CachedProbeInterval = TimeSpan.FromSeconds(1);

    private readonly object _probeSync = new();
    private CachedDecision? _cachedDecision;
    private Task<CachedDecision>? _inFlightProbe;
    private int _lastStatus = -1;

    public async Task<DockerRuntimeOperationAdmissionDecision> CheckAsync(
        DockerRuntimeOperationKind operation,
        DockerRuntimeAdmissionFreshness freshness,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DockerRuntimeOperationAdmissionInput.Validate(operation, freshness);
        var requestedAtTimestamp = Stopwatch.GetTimestamp();
        DockerRuntimeOperationAdmissionDecision decision;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cached = Volatile.Read(ref _cachedDecision);
            if (cached is not null && CanUse(cached, freshness, requestedAtTimestamp))
            {
                decision = cached.Decision;
                break;
            }

            var sharedProbe = GetOrStartSharedProbe(freshness, requestedAtTimestamp);
            cached = await sharedProbe.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (CanUse(cached, freshness, requestedAtTimestamp))
            {
                decision = cached.Decision;
                break;
            }
        }

        if (!decision.CanExecute)
            RecordDenied(operation, decision.Reason);
        return decision;
    }

    private Task<CachedDecision> GetOrStartSharedProbe(
        DockerRuntimeAdmissionFreshness freshness,
        long requestedAtTimestamp)
    {
        TaskCompletionSource<CachedDecision>? owner = null;
        Task<CachedDecision> sharedProbe;
        lock (_probeSync)
        {
            var cached = Volatile.Read(ref _cachedDecision);
            if (cached is not null && CanUse(cached, freshness, requestedAtTimestamp))
                return Task.FromResult(cached);

            if (_inFlightProbe is not null)
                return _inFlightProbe;

            owner = new TaskCompletionSource<CachedDecision>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            sharedProbe = owner.Task;
            _inFlightProbe = sharedProbe;
        }

        _ = RunWithoutCallerContext(() => RunSharedProbeAsync(owner, sharedProbe));
        return sharedProbe;
    }

    // The entire shared operation (including transition/failure logs and publication) belongs
    // to the gate, not the initiating request. Suppression does not clear current synchronous
    // ambient state: always queue the callback, even when the physical probe completes inline.
    // Restore flow synchronously before CheckAsync registers its caller-specific wait.
    private static Task RunWithoutCallerContext(Func<Task> operation)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return Task.Run(operation, CancellationToken.None);

        using (ExecutionContext.SuppressFlow())
            return Task.Run(operation, CancellationToken.None);
    }

    private async Task RunSharedProbeAsync(
        TaskCompletionSource<CachedDecision> completion,
        Task<CachedDecision> sharedProbe)
    {
        CachedDecision cached;
        try
        {
            // A caller may stop waiting, but it must not cancel process-wide admission evidence used by
            // other callers. DockerDaemonProbe enforces its own bounded physical-operation timeout.
            var (status, decision) = await ProbeDecisionAsync(CancellationToken.None)
                .ConfigureAwait(false);
            var completedAtTimestamp = Stopwatch.GetTimestamp();
            LogTransition(status);
            cached = new CachedDecision(
                decision,
                completedAtTimestamp,
                AddTimestamp(completedAtTimestamp, CachedProbeInterval));
        }
        catch (Exception exception)
        {
            try
            {
                logger.LogError(
                    "Docker runtime operation admission shared probe failed unexpectedly with {ExceptionType}.",
                    exception.GetType().FullName);
            }
            catch
            {
                // Observability failures must not strand callers behind an incomplete single-flight task.
            }

            var completedAtTimestamp = Stopwatch.GetTimestamp();
            cached = new CachedDecision(
                DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-unavailable"),
                completedAtTimestamp,
                AddTimestamp(completedAtTimestamp, CachedProbeInterval));
        }

        Volatile.Write(ref _cachedDecision, cached);
        lock (_probeSync)
        {
            if (ReferenceEquals(_inFlightProbe, sharedProbe))
                _inFlightProbe = null;
        }

        completion.TrySetResult(cached);
    }

    private async Task<(DockerDaemonProbeStatus Status, DockerRuntimeOperationAdmissionDecision Decision)>
        ProbeDecisionAsync(CancellationToken cancellationToken)
    {
        DockerDaemonProbeStatus status;
        try
        {
            status = (await probe.ProbeAsync(cancellationToken)).Status;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(
                "Docker runtime operation admission probe failed unexpectedly with {ExceptionType}.",
                exception.GetType().FullName);
            status = DockerDaemonProbeStatus.Unavailable;
        }

        var decision = status switch
        {
            DockerDaemonProbeStatus.Verified =>
                DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-verified"),
            DockerDaemonProbeStatus.Unverified =>
                DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-unpinned"),
            DockerDaemonProbeStatus.IdentityMismatch =>
                DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-identity-mismatch"),
            DockerDaemonProbeStatus.TlsPeerVerificationFailed =>
                DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-tls-peer-verification-failed"),
            DockerDaemonProbeStatus.TimedOut =>
                DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-probe-timeout"),
            DockerDaemonProbeStatus.InvalidResponse =>
                DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-invalid-response"),
            DockerDaemonProbeStatus.UnsupportedResourceLimits =>
                DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-resource-limits-unsupported"),
            DockerDaemonProbeStatus.InvalidConfiguration =>
                DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-invalid-configuration"),
            _ => DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-unavailable")
        };
        return (status, decision);
    }

    private static bool CanUse(
        CachedDecision cached,
        DockerRuntimeAdmissionFreshness freshness,
        long requestedAtTimestamp) =>
        // Publication or a caller continuation can be delayed beyond the probe lifetime.
        // Request ordering alone must not authorize evidence that has expired at use.
        Stopwatch.GetTimestamp() < cached.ExpiresAtTimestamp &&
        CanUse(
            freshness,
            requestedAtTimestamp,
            cached.CompletedAtTimestamp,
            cached.ExpiresAtTimestamp);

    internal static bool CanUse(
        DockerRuntimeAdmissionFreshness freshness,
        long requestedAtTimestamp,
        long completedAtTimestamp,
        long expiresAtTimestamp) =>
        freshness switch
        {
            DockerRuntimeAdmissionFreshness.Fresh => completedAtTimestamp >= requestedAtTimestamp,
            DockerRuntimeAdmissionFreshness.Cached => requestedAtTimestamp < expiresAtTimestamp,
            _ => false
        };

    private static long AddTimestamp(long timestamp, TimeSpan duration) =>
        checked(timestamp + (long)(duration.TotalSeconds * Stopwatch.Frequency));

    private static void RecordDenied(DockerRuntimeOperationKind operation, string reason)
    {
        TagList tags = default;
        tags.Add("operation", NormalizeOperation(operation));
        tags.Add("reason", reason);
        AgentDiagnostics.DockerRuntimeOperationAdmissionDenied.Add(1, tags);
    }

    private static string NormalizeOperation(DockerRuntimeOperationKind operation) => operation switch
    {
        DockerRuntimeOperationKind.CommandDispatch => "command-dispatch",
        DockerRuntimeOperationKind.Reconciliation => "reconciliation",
        DockerRuntimeOperationKind.ReconciliationCleanup => "reconciliation-cleanup",
        DockerRuntimeOperationKind.ExternalCleanup => "external-cleanup",
        DockerRuntimeOperationKind.EphemeralCleanup => "ephemeral-cleanup",
        DockerRuntimeOperationKind.WorkspaceCleanup => "workspace-cleanup",
        _ => "unknown"
    };

    private void LogTransition(DockerDaemonProbeStatus status)
    {
        var previous = Volatile.Read(ref _lastStatus);
        if (previous == (int)status)
            return;

        // A failed transition must not suppress the next log attempt, even if the probe
        // returns to an earlier successful status. Only successful logging commits the status.
        Volatile.Write(ref _lastStatus, -1);

        if (status == DockerDaemonProbeStatus.Verified)
        {
            logger.LogInformation("Docker runtime operation admission is enabled because daemon identity is verified.");
        }
        else if (status == DockerDaemonProbeStatus.Unverified)
        {
            logger.LogWarning(
                "Docker runtime operation admission is enabled without a pinned daemon identity; this is not valid for Production.");
        }
        else
        {
            logger.LogWarning(
                "Docker runtime operation admission is disabled because the daemon probe status is {ProbeStatus}.",
                status);
        }

        Volatile.Write(ref _lastStatus, (int)status);
    }

    private sealed record CachedDecision(
        DockerRuntimeOperationAdmissionDecision Decision,
        long CompletedAtTimestamp,
        long ExpiresAtTimestamp);
}
