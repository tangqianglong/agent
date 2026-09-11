using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Infrastructure.Security;

/// <summary>
/// Enforces a bounded process-local execution boundary around receipt signing. A call that outlives
/// the hard deadline or its logical caller retains its concurrency slot until the physical provider
/// task settles, preventing a non-cooperative KMS/HSM client from creating unbounded background work.
/// Full retained-slot saturation drains readiness and pre-claim admission until capacity remains
/// physically available for a monotonic recovery-stability window.
/// </summary>
internal sealed class BoundedDeveloperReceiptAuthenticator : IDeveloperReceiptAuthenticator, IDisposable
{
    private readonly IDeveloperReceiptAuthenticator _inner;
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _signTimeout;
    private readonly TimeSpan _cancellationGrace;
    private readonly TimeSpan _capacityRecoveryStability;
    private readonly int _maximumConcurrency;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ILogger<BoundedDeveloperReceiptAuthenticator> _logger;
    private readonly object _lifecycleSync = new();
    private int _activeOperations;
    private int _activeInnerCalls;
    private int _retainedOperations;
    private SigningCapacityState _signingCapacityState;
    private long _capacityRecoveryStartedTimestamp;
    private int _capacityReleaseFaulted;
    private bool _innerDisposed;
    private int _disposed;

    public BoundedDeveloperReceiptAuthenticator(
        IDeveloperReceiptAuthenticator inner,
        DeveloperReceiptAuthenticationOptions options,
        TimeProvider timeProvider,
        ILogger<BoundedDeveloperReceiptAuthenticator> logger)
        : this(
            inner,
            GetSignTimeout(options),
            GetCancellationGrace(options),
            GetMaximumConcurrency(options),
            GetCapacityRecoveryStability(options),
            logger,
            (delay, cancellationToken) => Task.Delay(delay, timeProvider, cancellationToken),
            timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
    }

    internal BoundedDeveloperReceiptAuthenticator(
        IDeveloperReceiptAuthenticator inner,
        TimeSpan signTimeout,
        TimeSpan cancellationGrace,
        int maximumConcurrency,
        TimeSpan capacityRecoveryStability,
        ILogger<BoundedDeveloperReceiptAuthenticator> logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(logger);
        if (signTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(signTimeout));
        if (cancellationGrace <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(cancellationGrace));
        if (maximumConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrency));
        if (capacityRecoveryStability <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(capacityRecoveryStability));

        _inner = inner;
        _signTimeout = signTimeout;
        _cancellationGrace = cancellationGrace;
        _capacityRecoveryStability = capacityRecoveryStability;
        _maximumConcurrency = maximumConcurrency;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _slots = new SemaphoreSlim(maximumConcurrency, maximumConcurrency);
        _logger = logger;
        _delay = delay ?? ((duration, cancellationToken) =>
            Task.Delay(duration, _timeProvider, cancellationToken));
    }

    public bool CanSign
    {
        get
        {
            using var lease = AcquireInnerCallLease();
            if (GetSigningCapacityState() is SigningCapacityState.Saturated)
                return false;
            return _inner.CanSign;
        }
    }

    internal bool RequiresProviderRecoveryProbe
    {
        get
        {
            using var lease = AcquireInnerCallLease();
            return _inner is AzureKeyVaultDeveloperReceiptAuthenticator azure &&
                azure.RequiresRecoveryProbe;
        }
    }
    public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus()
    {
        using var lease = AcquireInnerCallLease();
        var status = _inner.GetRuntimeStatus();
        if (status.Condition is not DeveloperReceiptAuthenticationRuntimeCondition.Ready)
            return status;

        return GetSigningCapacityState() switch
        {
            SigningCapacityState.Saturated => status with
            {
                Condition = DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated
            },
            SigningCapacityState.Recovering => status with
            {
                Condition = DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering
            },
            _ => status
        };
    }

    public DeveloperReceiptAuthentication Sign(
        string receiptDomain,
        ReadOnlySpan<byte> receiptSubject)
    {
        using var lease = AcquireSigningLease(CancellationToken.None);
        EcdsaDeveloperReceiptAuthenticator.ValidateReceiptInput(receiptDomain, receiptSubject);
        return SignOwnedSubjectAsync(receiptDomain, receiptSubject.ToArray(), CancellationToken.None, lease)
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    public async ValueTask<DeveloperReceiptAuthentication> SignAsync(
        string receiptDomain,
        ReadOnlyMemory<byte> receiptSubject,
        CancellationToken cancellationToken)
    {
        using var lease = AcquireSigningLease(cancellationToken);
        EcdsaDeveloperReceiptAuthenticator.ValidateReceiptInput(receiptDomain, receiptSubject.Span);
        // The provider may outlive this caller's memory lease after cancellation or a hard
        // deadline. Snapshot bounded input before any deadline callback or provider dispatch.
        var ownedSubject = receiptSubject.ToArray();
        return await SignOwnedSubjectAsync(receiptDomain, ownedSubject, cancellationToken, lease)
            .ConfigureAwait(false);
    }

    private SigningOperationLease AcquireSigningLease(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _capacityReleaseFaulted) != 0)
        {
            RecordProviderAdmissionRejection("capacity-invariant-failure");
            throw new DeveloperReceiptAuthenticationProviderUnavailableException();
        }
        if (!_slots.Wait(0, cancellationToken))
        {
            RecordProviderAdmissionRejection("concurrency-saturated");
            throw new DeveloperReceiptAuthenticationProviderUnavailableException();
        }

        return AcquireOperationLease();
    }

    private async ValueTask<DeveloperReceiptAuthentication> SignOwnedSubjectAsync(
        string receiptDomain,
        byte[] receiptSubject,
        CancellationToken cancellationToken,
        SigningOperationLease lease)
    {
        var providerCancellation = new ProviderCancellationController(_logger);
        Task<DeveloperReceiptAuthentication>? operation = null;
        CancellationTokenSource? deadlineCancellation = null;
        var resourcesTransferred = false;

        try
        {
            deadlineCancellation = new CancellationTokenSource();
            var softDeadline = _delay(_signTimeout, deadlineCancellation.Token) ??
                throw new InvalidOperationException("The Developer receipt signing deadline source returned no task.");
            var hardDeadline = _delay(_signTimeout + _cancellationGrace, deadlineCancellation.Token) ??
                throw new InvalidOperationException("The Developer receipt signing deadline source returned no task.");
            cancellationToken.ThrowIfCancellationRequested();

            // Isolate the synchronous portion before an adapter returns its ValueTask. This is a
            // bounded quarantine, not permission for adapters to wrap synchronous network I/O.
            operation = Task.Run(
                async () => await _inner.SignAsync(
                    receiptDomain,
                    receiptSubject,
                    providerCancellation.Token).ConfigureAwait(false),
                CancellationToken.None);
            var softCancellationMonitor = MonitorSoftCancellationAsync(
                softDeadline,
                operation,
                providerCancellation);
            ObserveInBackground(softCancellationMonitor);

            var completed = await Task.WhenAny(operation, hardDeadline, softCancellationMonitor)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (ReferenceEquals(completed, operation) || operation.IsCompleted)
            {
                try
                {
                    return await operation.ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (
                    !cancellationToken.IsCancellationRequested &&
                    providerCancellation.Token.IsCancellationRequested &&
                    exception.CancellationToken == providerCancellation.Token)
                {
                    RecordProviderDeadline("settled-after-cancellation");
                    throw new DeveloperReceiptAuthenticationProviderUnavailableException();
                }
            }

            if (ReferenceEquals(completed, softCancellationMonitor))
                await softCancellationMonitor.ConfigureAwait(false);
            else
                await hardDeadline.ConfigureAwait(false);

            lease.TransferUntilSettlement(
                AwaitProviderSettlementAsync(operation, providerCancellation),
                SigningAbandonmentReason.HardDeadline);
            resourcesTransferred = true;
            RecordProviderDeadline("abandoned-retained");
            RecordProviderAbandonment(SigningAbandonmentReason.HardDeadline);
            providerCancellation.Signal();
            throw new DeveloperReceiptAuthenticationProviderUnavailableException();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (operation is not null && !operation.IsCompleted)
            {
                lease.TransferUntilSettlement(
                    AwaitProviderSettlementAsync(operation, providerCancellation),
                    SigningAbandonmentReason.CallerCancelled);
                resourcesTransferred = true;
                RecordProviderAbandonment(SigningAbandonmentReason.CallerCancelled);
                providerCancellation.Signal();
            }
            else if (operation is not null)
            {
                ObserveInBackground(operation);
            }

            throw;
        }
        catch
        {
            if (operation is not null && !operation.IsCompleted && !resourcesTransferred)
            {
                lease.TransferUntilSettlement(
                    AwaitProviderSettlementAsync(operation, providerCancellation),
                    SigningAbandonmentReason.BoundaryFailure);
                resourcesTransferred = true;
                RecordProviderAbandonment(SigningAbandonmentReason.BoundaryFailure);
                providerCancellation.Signal();
            }
            else if (operation is not null)
            {
                ObserveInBackground(operation);
            }

            throw;
        }
        finally
        {
            if (deadlineCancellation is not null)
            {
                try
                {
                    await deadlineCancellation.CancelAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    TryLog(() => _logger.LogWarning(
                        "Developer receipt signing deadline cancellation failed with {ExceptionType}.",
                        exception.GetType().FullName));
                }
                deadlineCancellation.Dispose();
            }

            if (!resourcesTransferred)
            {
                var cancellationSettlement = providerCancellation.ReleaseAfterOperationSettlementAsync();
                if (!cancellationSettlement.IsCompleted)
                {
                    lease.TransferUntilSettlement(
                        cancellationSettlement,
                        SigningAbandonmentReason.CancellationDrain);
                    resourcesTransferred = true;
                    RecordProviderAbandonment(SigningAbandonmentReason.CancellationDrain);
                }
                else
                {
                    ObserveInBackground(cancellationSettlement);
                }
            }
        }
    }

    public bool Verify(
        string receiptDomain,
        DeveloperReceiptAuthentication authentication,
        ReadOnlySpan<byte> receiptSubject)
    {
        using var lease = AcquireInnerCallLease();
        return _inner.Verify(receiptDomain, authentication, receiptSubject);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        DisposeInnerWhenQuiescent();
        // The semaphore intentionally remains alive until process exit. Late provider settlement
        // continuations may still own slots after host shutdown or caller abandonment.
    }

    private static async Task MonitorSoftCancellationAsync(
        Task softDeadline,
        Task operation,
        ProviderCancellationController providerCancellation)
    {
        try
        {
            await softDeadline.ConfigureAwait(false);
            if (!operation.IsCompleted)
                providerCancellation.Signal();
            await operation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (OperationCanceledException)
        {
            // The provider settled or the logical caller left before the soft deadline.
        }
    }

    private static async Task AwaitProviderSettlementAsync(
        Task operation,
        ProviderCancellationController providerCancellation)
    {
        await operation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await providerCancellation.ReleaseAfterOperationSettlementAsync().ConfigureAwait(false);
    }

    private void RecordProviderDeadline(string outcome) =>
        TryRecordMetric(
            () => AgentDiagnostics.DeveloperReceiptSigningProviderDeadlines.Add(
                1,
                new KeyValuePair<string, object?>("outcome", outcome)),
            AgentDiagnostics.DeveloperReceiptSigningProviderDeadlines.Name);

    private void RecordProviderAbandonment(SigningAbandonmentReason reason) =>
        TryRecordMetric(
            () => AgentDiagnostics.DeveloperReceiptSigningProviderAbandonments.Add(
                1,
                new KeyValuePair<string, object?>("reason", GetAbandonmentReasonTag(reason))),
            AgentDiagnostics.DeveloperReceiptSigningProviderAbandonments.Name);

    private void RecordProviderAdmissionRejection(string reason) =>
        TryRecordMetric(
            () => AgentDiagnostics.DeveloperReceiptSigningProviderAdmissionRejections.Add(
                1,
                new KeyValuePair<string, object?>("reason", reason)),
            AgentDiagnostics.DeveloperReceiptSigningProviderAdmissionRejections.Name);

    private SigningOperationLease AcquireOperationLease()
    {
        try
        {
            return new SigningOperationLease(this);
        }
        catch
        {
            _slots.Release();
            throw;
        }
    }

    private InnerCallLease AcquireInnerCallLease()
    {
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            checked
            {
                _activeInnerCalls++;
            }
        }

        return new InnerCallLease(this);
    }

    private void MarkInnerCallSettled() =>
        DisposeInnerWhenQuiescent(innerCallSettled: true);

    private void MarkSlotStarted()
    {
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            checked
            {
                _activeOperations++;
            }
        }

        if (!AgentDiagnostics.TryChangeDeveloperReceiptSigningProviderSlotsInUse(1))
            TryLogInvalidMetricState(AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name);
    }

    private void MarkRetainedSlot(SigningAbandonmentReason reason, long delta)
    {
        ChangeRetainedCapacity(delta);
        if (!AgentDiagnostics.TryChangeDeveloperReceiptSigningProviderSlotsAbandonedRetained(
                GetAbandonmentReasonTag(reason),
                delta))
        {
            TryLogInvalidMetricState(
                AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name);
        }
    }

    private void ChangeRetainedCapacity(long delta)
    {
        SigningCapacityTransition? transition = null;
        var invalidTransition = false;
        lock (_lifecycleSync)
        {
            if (delta is not (1 or -1))
            {
                invalidTransition = true;
            }
            else
            {
                var updated = _retainedOperations + (int)delta;
                if (updated is < 0 || updated > _maximumConcurrency)
                {
                    invalidTransition = true;
                }
                else
                {
                    _retainedOperations = updated;
                    if (Volatile.Read(ref _capacityReleaseFaulted) != 0)
                    {
                        _signingCapacityState = SigningCapacityState.Saturated;
                        _capacityRecoveryStartedTimestamp = 0;
                    }
                    else if (updated == _maximumConcurrency &&
                        _signingCapacityState is not SigningCapacityState.Saturated)
                    {
                        _signingCapacityState = SigningCapacityState.Saturated;
                        _capacityRecoveryStartedTimestamp = 0;
                        transition = new SigningCapacityTransition(
                            SigningCapacityState.Saturated,
                            updated);
                    }
                    else if (updated < _maximumConcurrency &&
                        _signingCapacityState is SigningCapacityState.Saturated)
                    {
                        _signingCapacityState = SigningCapacityState.Recovering;
                        _capacityRecoveryStartedTimestamp = _timeProvider.GetTimestamp();
                        transition = new SigningCapacityTransition(
                            SigningCapacityState.Recovering,
                            updated);
                    }
                }
            }
        }

        if (invalidTransition)
        {
            TryLog(() => _logger.LogCritical(
                "Developer receipt signing retained-capacity state rejected delta {Delta}.",
                delta));
        }
        if (transition is { } observed)
            RecordSigningCapacityTransition(observed);
    }

    private SigningCapacityState GetSigningCapacityState()
    {
        SigningCapacityTransition? transition = null;
        SigningCapacityState state;
        lock (_lifecycleSync)
        {
            if (Volatile.Read(ref _capacityReleaseFaulted) == 0 &&
                _signingCapacityState is SigningCapacityState.Recovering &&
                _timeProvider.GetElapsedTime(
                    _capacityRecoveryStartedTimestamp,
                    _timeProvider.GetTimestamp()) >= _capacityRecoveryStability)
            {
                _signingCapacityState = SigningCapacityState.Ready;
                _capacityRecoveryStartedTimestamp = 0;
                transition = new SigningCapacityTransition(
                    SigningCapacityState.Ready,
                    _retainedOperations);
            }

            state = _signingCapacityState;
        }

        if (transition is { } observed)
            RecordSigningCapacityTransition(observed);
        return state;
    }

    private void RecordSigningCapacityTransition(SigningCapacityTransition transition)
    {
        var state = GetSigningCapacityStateTag(transition.State);
        TryRecordMetric(
            () => AgentDiagnostics.DeveloperReceiptSigningProviderCapacityTransitions.Add(
                1,
                new KeyValuePair<string, object?>("state", state)),
            AgentDiagnostics.DeveloperReceiptSigningProviderCapacityTransitions.Name);

        switch (transition.State)
        {
            case SigningCapacityState.Saturated:
                TryLog(() => _logger.LogWarning(
                    "Developer receipt signing retained capacity is saturated at {RetainedSlots}/{MaximumConcurrency}; Worker readiness and pre-claim admission are drained.",
                    transition.RetainedOperations,
                    _maximumConcurrency));
                break;
            case SigningCapacityState.Recovering:
                TryLog(() => _logger.LogInformation(
                    "Developer receipt signing retained capacity fell to {RetainedSlots}/{MaximumConcurrency}; new-work admission remains drained for a {RecoveryStabilitySeconds}-second monotonic stability window.",
                    transition.RetainedOperations,
                    _maximumConcurrency,
                    _capacityRecoveryStability.TotalSeconds));
                break;
            case SigningCapacityState.Ready:
                TryLog(() => _logger.LogInformation(
                    "Developer receipt signing retained capacity recovered at {RetainedSlots}/{MaximumConcurrency}; Worker readiness and pre-claim admission may resume.",
                    transition.RetainedOperations,
                    _maximumConcurrency));
                break;
            default:
                TryLog(() => _logger.LogCritical(
                    "Developer receipt signing capacity emitted an unknown transition state {State}.",
                    transition.State));
                break;
        }
    }

    private void MarkSlotSettled(SigningAbandonmentReason? retainedReason = null)
    {
        var slotReleased = false;
        try
        {
            _slots.Release();
            slotReleased = true;
        }
        catch (Exception exception)
        {
            LatchCapacityReleaseFault();
            TryLog(() => _logger.LogCritical(
                exception,
                "Developer receipt signing concurrency slot could not be released; signing capacity is latched unavailable until process replacement."));
        }

        if (slotReleased)
        {
            if (!AgentDiagnostics.TryChangeDeveloperReceiptSigningProviderSlotsInUse(-1))
                TryLogInvalidMetricState(AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name);
            if (retainedReason is { } reason)
                MarkRetainedSlot(reason, -1);
        }

        DisposeInnerWhenQuiescent(operationSettled: true);
    }

    private void LatchCapacityReleaseFault()
    {
        SigningCapacityTransition? transition = null;
        lock (_lifecycleSync)
        {
            Volatile.Write(ref _capacityReleaseFaulted, 1);
            if (_signingCapacityState is not SigningCapacityState.Saturated)
            {
                _signingCapacityState = SigningCapacityState.Saturated;
                _capacityRecoveryStartedTimestamp = 0;
                transition = new SigningCapacityTransition(
                    SigningCapacityState.Saturated,
                    _retainedOperations);
            }
        }

        TryRecordMetric(
            () => AgentDiagnostics.DeveloperReceiptSigningProviderCapacityInvariantFailures.Add(
                1,
                new KeyValuePair<string, object?>("reason", "slot-release-failed")),
            AgentDiagnostics.DeveloperReceiptSigningProviderCapacityInvariantFailures.Name);
        if (transition is { } observed)
            RecordSigningCapacityTransition(observed);
    }

    private void DisposeInnerWhenQuiescent(
        bool operationSettled = false,
        bool innerCallSettled = false)
    {
        IDisposable? disposable = null;
        var invalidActiveOperationCount = false;
        var invalidActiveInnerCallCount = false;
        lock (_lifecycleSync)
        {
            if (operationSettled)
            {
                if (_activeOperations <= 0)
                    invalidActiveOperationCount = true;
                else
                    _activeOperations--;
            }

            if (innerCallSettled)
            {
                if (_activeInnerCalls <= 0)
                    invalidActiveInnerCallCount = true;
                else
                    _activeInnerCalls--;
            }

            if (Volatile.Read(ref _disposed) != 0 &&
                _activeOperations == 0 &&
                _activeInnerCalls == 0 &&
                !_innerDisposed)
            {
                _innerDisposed = true;
                disposable = _inner as IDisposable;
            }
        }

        if (invalidActiveOperationCount)
        {
            TryLog(() => _logger.LogCritical(
                "Developer receipt signing lifecycle observed an invalid active-operation count."));
        }

        if (invalidActiveInnerCallCount)
        {
            TryLog(() => _logger.LogCritical(
                "Developer receipt signing lifecycle observed an invalid active inner-call count."));
        }

        if (disposable is null)
            return;

        try
        {
            disposable.Dispose();
        }
        catch (Exception exception)
        {
            TryLog(() => _logger.LogCritical(
                exception,
                "Developer receipt signing provider disposal failed after all physical operations settled."));
        }
    }

    private void TryLogInvalidMetricState(string metricName) =>
        TryLog(() => _logger.LogCritical(
            "Developer receipt signing concurrency state rejected an invalid transition for metric {MetricName}.",
            metricName));

    private void TryRecordMetric(Action record, string metricName)
    {
        try
        {
            record();
        }
        catch (Exception exception)
        {
            TryLog(() => _logger.LogWarning(
                exception,
                "Developer receipt signing telemetry instrument {MetricName} rejected a measurement.",
                metricName));
        }
    }

    private static string GetAbandonmentReasonTag(SigningAbandonmentReason reason) => reason switch
    {
        SigningAbandonmentReason.HardDeadline => "hard-deadline",
        SigningAbandonmentReason.CallerCancelled => "caller-cancelled",
        SigningAbandonmentReason.BoundaryFailure => "boundary-failure",
        SigningAbandonmentReason.CancellationDrain => "cancellation-drain",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown signing abandonment reason.")
    };

    private static void ObserveInBackground(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Logging and telemetry must not alter signing result or concurrency ownership.
        }
    }

    private static TimeSpan GetSignTimeout(DeveloperReceiptAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!DeveloperReceiptAuthenticationOptions.IsValidSignTimeoutSeconds(options.SignTimeoutSeconds))
            throw new ArgumentOutOfRangeException(nameof(options.SignTimeoutSeconds));
        return TimeSpan.FromSeconds(options.SignTimeoutSeconds);
    }

    private static TimeSpan GetCancellationGrace(DeveloperReceiptAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!DeveloperReceiptAuthenticationOptions.IsValidSignCancellationGraceSeconds(
                options.SignCancellationGraceSeconds))
        {
            throw new ArgumentOutOfRangeException(nameof(options.SignCancellationGraceSeconds));
        }
        return TimeSpan.FromSeconds(options.SignCancellationGraceSeconds);
    }

    private static int GetMaximumConcurrency(DeveloperReceiptAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!DeveloperReceiptAuthenticationOptions.IsValidMaxConcurrentSignOperations(
                options.MaxConcurrentSignOperations))
        {
            throw new ArgumentOutOfRangeException(nameof(options.MaxConcurrentSignOperations));
        }
        return options.MaxConcurrentSignOperations;
    }

    private static TimeSpan GetCapacityRecoveryStability(
        DeveloperReceiptAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!DeveloperReceiptAuthenticationOptions.IsValidSignCapacityRecoveryStabilitySeconds(
                options.SignCapacityRecoveryStabilitySeconds))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.SignCapacityRecoveryStabilitySeconds));
        }
        return TimeSpan.FromSeconds(options.SignCapacityRecoveryStabilitySeconds);
    }

    private static string GetSigningCapacityStateTag(SigningCapacityState state) => state switch
    {
        SigningCapacityState.Ready => "ready",
        SigningCapacityState.Saturated => "saturated",
        SigningCapacityState.Recovering => "recovering",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown signing capacity state.")
    };

    private sealed class InnerCallLease : IDisposable
    {
        private BoundedDeveloperReceiptAuthenticator? _owner;

        public InnerCallLease(BoundedDeveloperReceiptAuthenticator owner)
        {
            _owner = owner;
        }

        public void Dispose() =>
            Interlocked.Exchange(ref _owner, null)?.MarkInnerCallSettled();
    }

    private readonly record struct SigningCapacityTransition(
        SigningCapacityState State,
        int RetainedOperations);

    private enum SigningCapacityState
    {
        Ready,
        Saturated,
        Recovering
    }

    private enum SigningAbandonmentReason
    {
        HardDeadline,
        CallerCancelled,
        BoundaryFailure,
        CancellationDrain
    }

    private sealed class SigningOperationLease : IDisposable
    {
        private const int CallerOwned = 1;
        private const int SettlementOwned = 2;

        private readonly BoundedDeveloperReceiptAuthenticator _owner;
        private int _state = CallerOwned;
        private SigningAbandonmentReason? _abandonmentReason;

        public SigningOperationLease(BoundedDeveloperReceiptAuthenticator owner)
        {
            _owner = owner;
            _owner.MarkSlotStarted();
        }

        public void TransferUntilSettlement(
            Task settlement,
            SigningAbandonmentReason reason)
        {
            if (Interlocked.CompareExchange(ref _state, SettlementOwned, CallerOwned) != CallerOwned)
                throw new InvalidOperationException("Developer receipt signing lease ownership was already transferred or released.");

            _abandonmentReason = reason;
            _owner.MarkRetainedSlot(reason, 1);
            try
            {
                _ = settlement.ContinueWith(
                    static (completed, state) => ((SigningOperationLease)state!).Settle(completed),
                    this,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch
            {
                _owner.MarkRetainedSlot(reason, -1);
                _abandonmentReason = null;
                Interlocked.CompareExchange(ref _state, CallerOwned, SettlementOwned);
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _state, 0, CallerOwned) != CallerOwned)
                return;

            _owner.MarkSlotSettled();
        }

        private void Settle(Task settlement)
        {
            if (settlement.IsFaulted)
                _ = settlement.Exception;

            if (Interlocked.CompareExchange(ref _state, 0, SettlementOwned) != SettlementOwned)
            {
                TryLog(() => _owner._logger.LogCritical(
                    "Developer receipt signing settlement observed an invalid concurrency lease state."));
            }
            else
            {
                if (_abandonmentReason is { } reason)
                {
                    _owner.MarkSlotSettled(reason);
                }
                else
                {
                    TryLog(() => _owner._logger.LogCritical(
                        "Developer receipt signing settlement lost its abandonment reason."));
                    _owner.MarkSlotSettled();
                }
            }
        }
    }

    private sealed class ProviderCancellationController
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _source = new();
        private readonly ILogger<BoundedDeveloperReceiptAuthenticator> _logger;
        private Task? _cancellationTask;
        private Task? _releaseTask;
        private bool _released;

        public ProviderCancellationController(ILogger<BoundedDeveloperReceiptAuthenticator> logger)
        {
            _logger = logger;
        }

        public CancellationToken Token => _source.Token;

        public void Signal()
        {
            Task cancellationTask;
            lock (_sync)
            {
                if (_released || _cancellationTask is not null)
                    return;

                try
                {
                    cancellationTask = _source.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception exception)
                {
                    TryLog(() => _logger.LogWarning(
                        "Developer receipt signing provider cancellation could not be signalled because {ExceptionType} was thrown.",
                        exception.GetType().FullName));
                    return;
                }

                _cancellationTask = cancellationTask;
            }

            _ = cancellationTask.ContinueWith(
                static (completed, state) =>
                {
                    if (completed.Exception is { } exception)
                    {
                        TryLog(() => ((ILogger<BoundedDeveloperReceiptAuthenticator>)state!).LogWarning(
                            "Developer receipt signing provider cancellation callback failed with {ExceptionType}.",
                            exception.GetBaseException().GetType().FullName));
                    }
                },
                _logger,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public Task ReleaseAfterOperationSettlementAsync()
        {
            lock (_sync)
            {
                if (_releaseTask is not null)
                    return _releaseTask;

                _released = true;
                if (_cancellationTask is not { IsCompleted: false } cancellationTask)
                {
                    _source.Dispose();
                    _releaseTask = Task.CompletedTask;
                }
                else
                {
                    _releaseTask = CompleteReleaseAsync(cancellationTask);
                }

                return _releaseTask;
            }
        }

        private async Task CompleteReleaseAsync(Task cancellationTask)
        {
            try
            {
                await cancellationTask.ConfigureAwait(false);
            }
            catch
            {
                _ = cancellationTask.Exception;
            }
            finally
            {
                _source.Dispose();
            }
        }
    }
}
