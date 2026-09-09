using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using Microsoft.AspNetCore.Connections;

namespace CodingAgent.Api.Security;

internal enum AgentOperatorTlsMaterialFailureReason
{
    None,
    Uninitialized,
    ReloadFailed,
    Stale,
    Expired,
    Disposed
}

internal enum AgentOperatorTlsReloadOutcome
{
    Disabled,
    Initialized,
    Rotated,
    Unchanged,
    RetainedLastKnownGood,
    FailedClosed
}

internal sealed record AgentOperatorTlsMaterialStatus(
    bool Enabled,
    bool AcceptingNewConnections,
    bool HasActiveMaterial,
    bool LastReloadSucceeded,
    long MaterialGeneration,
    DateTimeOffset? LastReloadAttemptUtc,
    DateTimeOffset? LastSuccessfulValidationUtc,
    DateTimeOffset? EarliestNotAfterUtc,
    int ConsecutiveReloadFailures,
    int ActiveMaterialLeases,
    AgentOperatorTlsMaterialFailureReason FailureReason);

internal sealed class AgentOperatorTlsMaterialProvider : IDisposable
{
    private readonly AgentOperatorListenerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly AgentOperatorTlsRotationMetrics _metrics;
    private readonly ILogger<AgentOperatorTlsMaterialProvider> _logger;
    private readonly object _reloadSync = new();
    private readonly object _stateSync = new();
    private readonly List<MaterialGeneration> _retiredGenerations = [];
    private MaterialGeneration? _currentGeneration;
    private DateTimeOffset? _lastReloadAttemptUtc;
    private DateTimeOffset? _lastSuccessfulValidationUtc;
    private long? _lastSuccessfulValidationTimestamp;
    private DateTimeOffset? _lastKnownEarliestNotAfterUtc;
    private AgentOperatorTlsMaterialFailureReason _failureReason =
        AgentOperatorTlsMaterialFailureReason.Uninitialized;
    private int _consecutiveReloadFailures;
    private int _activeMaterialLeases;
    private long _nextGeneration;
    private bool _lastReloadSucceeded;
    private bool _disposed;

    public AgentOperatorTlsMaterialProvider(
        AgentOperatorListenerOptions options,
        TimeProvider timeProvider,
        AgentOperatorTlsRotationMetrics metrics,
        ILogger<AgentOperatorTlsMaterialProvider> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        if (!_options.Enabled)
            _failureReason = AgentOperatorTlsMaterialFailureReason.None;
        UpdateMetricsLocked(_timeProvider.GetUtcNow());
    }

    public void InitializeRequired()
    {
        if (!_options.Enabled)
            return;

        var outcome = Reload();
        if (outcome is AgentOperatorTlsReloadOutcome.FailedClosed)
        {
            throw new InvalidOperationException(
                "The operator listener TLS material could not be initialized.");
        }
    }

    public AgentOperatorTlsReloadOutcome Reload()
    {
        if (!_options.Enabled)
            return AgentOperatorTlsReloadOutcome.Disabled;

        lock (_reloadSync)
        {
            ThrowIfDisposed();
            // Start the stale budget before loading; slow validation must not extend it.
            var validationTimestamp = _timeProvider.GetTimestamp();
            var now = _timeProvider.GetUtcNow();
            lock (_stateSync)
                _lastReloadAttemptUtc = now;

            AgentOperatorTlsMaterial loaded;
            try
            {
                loaded = AgentOperatorTlsMaterial.Load(_options, now);
            }
            catch (InvalidOperationException exception)
            {
                return HandleReloadFailure(now, exception);
            }

            MaterialGeneration? retired = null;
            AgentOperatorTlsMaterial? duplicate = null;
            IReadOnlyList<ConnectionContext> connectionsToAbort = [];
            AgentOperatorTlsReloadOutcome outcome;
            lock (_stateSync)
            {
                if (_disposed)
                {
                    loaded.Dispose();
                    throw new ObjectDisposedException(nameof(AgentOperatorTlsMaterialProvider));
                }

                _lastReloadSucceeded = true;
                _lastSuccessfulValidationUtc = now;
                _lastSuccessfulValidationTimestamp = validationTimestamp;
                _lastKnownEarliestNotAfterUtc = loaded.EarliestNotAfterUtc;
                _consecutiveReloadFailures = 0;
                _failureReason = AgentOperatorTlsMaterialFailureReason.None;

                if (_currentGeneration is not null &&
                    string.Equals(
                        _currentGeneration.Material.IdentitySha256,
                        loaded.IdentitySha256,
                        StringComparison.Ordinal))
                {
                    duplicate = loaded;
                    outcome = AgentOperatorTlsReloadOutcome.Unchanged;
                }
                else
                {
                    var replacement = new MaterialGeneration(++_nextGeneration, loaded);
                    retired = _currentGeneration;
                    _currentGeneration = replacement;
                    if (retired is null)
                    {
                        outcome = AgentOperatorTlsReloadOutcome.Initialized;
                    }
                    else
                    {
                        connectionsToAbort = RetireGenerationLocked(retired);
                        outcome = AgentOperatorTlsReloadOutcome.Rotated;
                    }
                }

                UpdateMetricsLocked(now);
            }

            duplicate?.Dispose();
            AbortConnections(connectionsToAbort);
            DisposeRetiredGenerationWhenUnused(retired);
            RecordReloadDiagnostics(outcome);

            return outcome;
        }
    }

    public AgentOperatorTlsMaterialLease AcquireRequiredMaterial(ConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = _timeProvider.GetUtcNow();
        IReadOnlyList<ConnectionContext> connectionsToAbort;
        AgentOperatorTlsMaterialLease? lease = null;
        lock (_stateSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            connectionsToAbort = EnforceAcceptanceDeadlineLocked(now);
            if (_currentGeneration is not null)
            {
                if (!_currentGeneration.Connections.Add(connection))
                {
                    throw new AuthenticationException(
                        "The operator TLS connection already holds a material lease.");
                }

                _currentGeneration.ActiveLeases++;
                _activeMaterialLeases++;
                lease = new AgentOperatorTlsMaterialLease(this, _currentGeneration, connection);
            }

            UpdateMetricsLocked(now);
        }

        AbortConnections(connectionsToAbort);
        DisposeUnusedRetiredGenerations();
        if (lease is null)
        {
            throw new AuthenticationException(
                "The operator TLS listener is not accepting new connections.");
        }

        return lease;
    }

    public AgentOperatorTlsMaterialStatus GetStatus()
    {
        var now = _timeProvider.GetUtcNow();
        IReadOnlyList<ConnectionContext> connectionsToAbort;
        AgentOperatorTlsMaterialStatus status;
        lock (_stateSync)
        {
            connectionsToAbort = EnforceAcceptanceDeadlineLocked(now);
            status = CreateStatusLocked();
            UpdateMetricsLocked(now);
        }

        AbortConnections(connectionsToAbort);
        DisposeUnusedRetiredGenerations();
        return status;
    }

    public void Dispose()
    {
        _metrics.CloseLogs();
        IReadOnlyList<ConnectionContext> connectionsToAbort;
        List<AgentOperatorTlsMaterial> materialsToDispose = [];
        lock (_stateSync)
        {
            if (_disposed)
                return;

            _disposed = true;
            _failureReason = AgentOperatorTlsMaterialFailureReason.Disposed;
            _lastReloadSucceeded = false;
            var connections = new List<ConnectionContext>();
            if (_currentGeneration is not null)
            {
                connections.AddRange(RetireGenerationLocked(_currentGeneration));
                _currentGeneration = null;
            }

            foreach (var generation in _retiredGenerations.ToArray())
            {
                connections.AddRange(generation.Connections);
                if (!generation.HasCustody)
                {
                    _retiredGenerations.Remove(generation);
                    materialsToDispose.Add(generation.Material);
                }
            }

            connectionsToAbort = connections;
            UpdateMetricsLocked(_timeProvider.GetUtcNow());
        }

        AbortConnections(connectionsToAbort);
        foreach (var material in materialsToDispose)
            material.Dispose();
    }

    private AgentOperatorTlsReloadOutcome HandleReloadFailure(
        DateTimeOffset now,
        InvalidOperationException exception)
    {
        MaterialGeneration? retired = null;
        IReadOnlyList<ConnectionContext> connectionsToAbort;
        AgentOperatorTlsReloadOutcome outcome;
        lock (_stateSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lastReloadSucceeded = false;
            _consecutiveReloadFailures++;
            _failureReason = AgentOperatorTlsMaterialFailureReason.ReloadFailed;
            connectionsToAbort = EnforceAcceptanceDeadlineLocked(now);
            if (_currentGeneration is null)
            {
                outcome = AgentOperatorTlsReloadOutcome.FailedClosed;
                retired = FindUnusedRetiredGenerationLocked();
            }
            else
            {
                outcome = AgentOperatorTlsReloadOutcome.RetainedLastKnownGood;
            }

            UpdateMetricsLocked(now);
        }

        AbortConnections(connectionsToAbort);
        DisposeRetiredGenerationWhenUnused(retired);
        RecordReloadDiagnostics(outcome, exception);

        return outcome;
    }

    private void RecordReloadDiagnostics(
        AgentOperatorTlsReloadOutcome outcome,
        InvalidOperationException? exception = null)
    {
        // State, connection retirement and material cleanup have already completed.
        // Diagnostic callback failures cannot change their result or kill the reload service.
        try
        {
            _metrics.RecordReload(ToMetricOutcome(outcome));
        }
        catch (Exception)
        {
            // Best effort: no retry, recursive failure logging or change to TLS state.
        }

        // Capture immutable event values, not a certificate/lease or the provider itself.
        // Only admitted log callbacks run on the context-free bounded dispatcher.
        if (outcome is not (AgentOperatorTlsReloadOutcome.Rotated or
            AgentOperatorTlsReloadOutcome.RetainedLastKnownGood or AgentOperatorTlsReloadOutcome.FailedClosed))
            return;
        var logger = _logger;
        var generation = _nextGeneration;
        try
        {
            _metrics.TryLog(() =>
            {
                if (outcome is AgentOperatorTlsReloadOutcome.Rotated)
                {
                    logger.LogInformation(
                        "Activated operator TLS material generation {Generation} and retired superseded connections.",
                        generation);
                }
                else if (outcome is AgentOperatorTlsReloadOutcome.RetainedLastKnownGood)
                {
                    logger.LogWarning(
                        exception,
                        "Operator TLS material reload failed; retaining the last-known-good generation inside the bounded stale window.");
                }
                else if (outcome is AgentOperatorTlsReloadOutcome.FailedClosed)
                {
                    logger.LogError(
                        exception,
                        "Operator TLS material reload failed closed; new operator TLS connections are rejected.");
                }
            });
        }
        catch (Exception)
        {
            // Never report a logging failure through the same logger or metric callback.
        }
    }

    private IReadOnlyList<ConnectionContext> EnforceAcceptanceDeadlineLocked(DateTimeOffset now)
    {
        if (_currentGeneration is null)
            return [];

        if (IsWithinAcceptanceWindowLocked(_currentGeneration, now))
            return [];

        _failureReason = now >= _currentGeneration.Material.EarliestNotAfterUtc
            ? AgentOperatorTlsMaterialFailureReason.Expired
            : AgentOperatorTlsMaterialFailureReason.Stale;
        _lastReloadSucceeded = false;
        var expired = _currentGeneration;
        _currentGeneration = null;
        return RetireGenerationLocked(expired);
    }

    private bool IsWithinAcceptanceWindowLocked(MaterialGeneration generation, DateTimeOffset now)
    {
        var expiry = generation.Material.EarliestNotAfterUtc;
        var staleDeadline = _lastSuccessfulValidationUtc is null
            ? DateTimeOffset.MinValue
            : _lastSuccessfulValidationUtc.Value.AddSeconds(_options.MaximumStaleDurationSeconds);
        var elapsedSinceValidation = _lastSuccessfulValidationTimestamp is null
            ? TimeSpan.MaxValue
            : _timeProvider.GetElapsedTime(_lastSuccessfulValidationTimestamp.Value);
        // UTC deadlines remain authoritative; elapsed time also bounds rollback/freeze.
        return now < expiry && now < staleDeadline &&
            elapsedSinceValidation >= TimeSpan.Zero &&
            elapsedSinceValidation < TimeSpan.FromSeconds(_options.MaximumStaleDurationSeconds);
    }

    private bool IsValidationAuthorizedLocked(
        AgentOperatorTlsMaterialLease lease,
        MaterialGeneration generation,
        ConnectionContext connection,
        DateTimeOffset now) =>
        !_disposed && lease.IsOwnedBy(this) &&
        ReferenceEquals(_currentGeneration, generation) && !generation.Retired &&
        generation.Connections.Contains(connection) && IsWithinAcceptanceWindowLocked(generation, now);

    private bool ValidateClientCertificate(
        AgentOperatorTlsMaterialLease lease,
        MaterialGeneration generation,
        ConnectionContext connection,
        X509Certificate2? certificate,
        X509Chain? peerChain,
        SslPolicyErrors policyErrors)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_stateSync)
        {
            if (!IsValidationAuthorizedLocked(lease, generation, connection, now))
                return false;
            // Custody only: a concurrent retirement/release revokes authentication authority
            // immediately, but must not dispose certificates while native validation uses them.
            generation.ActiveValidations++;
        }

        try
        {
            // Never hold the provider state lock across native chain construction/validation.
            if (!generation.Material.ValidateClientCertificate(certificate, peerChain, policyErrors, now))
                return false;

            var completedNow = _timeProvider.GetUtcNow();
            lock (_stateSync)
                return IsValidationAuthorizedLocked(lease, generation, connection, completedNow);
        }
        finally
        {
            ReleaseValidation(generation);
        }
    }

    private void ReleaseValidation(MaterialGeneration generation)
    {
        AgentOperatorTlsMaterial? material = null;
        lock (_stateSync)
        {
            generation.ActiveValidations--;
            if (generation.ActiveValidations < 0)
                throw new InvalidOperationException("Operator TLS validation custody accounting underflowed.");
            if (generation.Retired && !generation.HasCustody && _retiredGenerations.Remove(generation))
                material = generation.Material;
        }

        material?.Dispose();
    }

    private IReadOnlyList<ConnectionContext> RetireGenerationLocked(MaterialGeneration generation)
    {
        if (!generation.Retired)
        {
            generation.Retired = true;
            _retiredGenerations.Add(generation);
        }

        return generation.Connections.ToArray();
    }

    private MaterialGeneration? FindUnusedRetiredGenerationLocked() =>
        _retiredGenerations.FirstOrDefault(static generation => !generation.HasCustody);

    private void DisposeUnusedRetiredGenerations()
    {
        List<AgentOperatorTlsMaterial> materials = [];
        lock (_stateSync)
        {
            foreach (var generation in _retiredGenerations.ToArray())
            {
                if (!generation.HasCustody && _retiredGenerations.Remove(generation))
                    materials.Add(generation.Material);
            }
        }

        foreach (var material in materials)
            material.Dispose();
    }

    private void DisposeRetiredGenerationWhenUnused(MaterialGeneration? generation)
    {
        if (generation is null)
            return;

        AgentOperatorTlsMaterial? material = null;
        lock (_stateSync)
        {
            if (generation.Retired && !generation.HasCustody &&
                _retiredGenerations.Remove(generation))
            {
                material = generation.Material;
            }
        }

        material?.Dispose();
    }

    private void Release(MaterialGeneration generation, ConnectionContext connection)
    {
        AgentOperatorTlsMaterial? material = null;
        lock (_stateSync)
        {
            if (!generation.Connections.Remove(connection))
                return;

            generation.ActiveLeases--;
            _activeMaterialLeases--;
            if (generation.ActiveLeases < 0 || _activeMaterialLeases < 0)
                throw new InvalidOperationException("Operator TLS material lease accounting underflowed.");

            if (generation.Retired && !generation.HasCustody &&
                _retiredGenerations.Remove(generation))
            {
                material = generation.Material;
            }

            UpdateMetricsLocked(_timeProvider.GetUtcNow());
        }

        material?.Dispose();
    }

    private AgentOperatorTlsMaterialStatus CreateStatusLocked() => new(
        Enabled: _options.Enabled,
        AcceptingNewConnections: !_disposed && _currentGeneration is not null,
        HasActiveMaterial: _currentGeneration is not null,
        LastReloadSucceeded: _lastReloadSucceeded,
        MaterialGeneration: _currentGeneration?.Generation ?? _nextGeneration,
        LastReloadAttemptUtc: _lastReloadAttemptUtc,
        LastSuccessfulValidationUtc: _lastSuccessfulValidationUtc,
        EarliestNotAfterUtc: _currentGeneration?.Material.EarliestNotAfterUtc ??
                              _lastKnownEarliestNotAfterUtc,
        ConsecutiveReloadFailures: _consecutiveReloadFailures,
        ActiveMaterialLeases: _activeMaterialLeases,
        FailureReason: _failureReason);

    private void UpdateMetricsLocked(DateTimeOffset now)
    {
        var expiry = _currentGeneration?.Material.EarliestNotAfterUtc ??
                     _lastKnownEarliestNotAfterUtc;
        var secondsUntilExpiry = expiry is null
            ? 0
            : (long)Math.Floor(Math.Max(0, (expiry.Value - now).TotalSeconds));
        _metrics.Update(
            acceptingNewConnections: !_disposed && _currentGeneration is not null,
            secondsUntilExpiry,
            _consecutiveReloadFailures,
            _activeMaterialLeases);
    }

    private static string ToMetricOutcome(AgentOperatorTlsReloadOutcome outcome) => outcome switch
    {
        AgentOperatorTlsReloadOutcome.Initialized => "initialized",
        AgentOperatorTlsReloadOutcome.Rotated => "rotated",
        AgentOperatorTlsReloadOutcome.Unchanged => "unchanged",
        AgentOperatorTlsReloadOutcome.RetainedLastKnownGood => "retained_last_known_good",
        AgentOperatorTlsReloadOutcome.FailedClosed => "failed_closed",
        _ => "disabled"
    };

    private static void AbortConnections(IEnumerable<ConnectionContext> connections)
    {
        foreach (var connection in new HashSet<ConnectionContext>(
                     connections,
                     ReferenceEqualityComparer.Instance))
        {
            try
            {
                connection.Abort(new ConnectionAbortedException(
                    "The operator TLS material generation was retired."));
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                // A concurrently closing connection has already reached the same fail-closed result.
            }
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_stateSync)
            ObjectDisposedException.ThrowIf(_disposed, this);
    }

    internal sealed class MaterialGeneration(long generation, AgentOperatorTlsMaterial material)
    {
        public long Generation { get; } = generation;
        public AgentOperatorTlsMaterial Material { get; } = material;
        public HashSet<ConnectionContext> Connections { get; } =
            new(ReferenceEqualityComparer.Instance);
        public int ActiveLeases { get; set; }
        public int ActiveValidations { get; set; }
        public bool HasCustody => ActiveLeases != 0 || ActiveValidations != 0;
        public bool Retired { get; set; }
    }

    internal sealed class AgentOperatorTlsMaterialLease : IDisposable
    {
        private AgentOperatorTlsMaterialProvider? _owner;
        private readonly MaterialGeneration _generation;
        private readonly ConnectionContext _connection;

        internal AgentOperatorTlsMaterialLease(
            AgentOperatorTlsMaterialProvider owner,
            MaterialGeneration generation,
            ConnectionContext connection)
        {
            _owner = owner;
            _generation = generation;
            _connection = connection;
        }

        public AgentOperatorTlsMaterial Material => _generation.Material;

        public bool ValidateClientCertificate(
            X509Certificate2? certificate,
            X509Chain? peerChain,
            SslPolicyErrors policyErrors)
        {
            var owner = Volatile.Read(ref _owner);
            return owner is not null && owner.ValidateClientCertificate(
                this, _generation, _connection, certificate, peerChain, policyErrors);
        }

        internal bool IsOwnedBy(AgentOperatorTlsMaterialProvider owner) =>
            ReferenceEquals(Volatile.Read(ref _owner), owner);

        public void Dispose() =>
            Interlocked.Exchange(ref _owner, null)?.Release(_generation, _connection);
    }
}

internal sealed class AgentOperatorTlsMaterialReloadService(
    AgentOperatorListenerOptions options,
    AgentOperatorTlsMaterialProvider materialProvider,
    TimeProvider timeProvider) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(options.ReloadIntervalSeconds),
            timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            _ = materialProvider.Reload();
    }
}
