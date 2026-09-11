using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Projects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.Infrastructure.Workspaces;

/// <summary>
/// Deletes physical Developer copies with bounded retries. Failures are renamed into a same-volume
/// quarantine and tracked by atomic local custody records so a restart-safe reaper can continue.
/// </summary>
public sealed class DeveloperSessionWorkspaceCleanup : IDeveloperSessionWorkspaceCleanup
{
    private const int LegacyRecordSchemaVersion = 1;
    private const int RecordSchemaVersion = 2;
    private const int Sha256HexLength = 64;
    private const int PendingScanWindowMultiplier = 4;
    private const int AdministrativeScanWindowMultiplier = 4;
    private const int MaxPendingScanCursorBytes = 128;
    private const int MaxAdministrativeScanCursorBytes = 256;
    private const int MaxHealthInspectionRecords = 10_000;
    private const int MaxPersistedImmediateAttemptCount = 10;
    private const int MaxPersistedReaperAttemptCount = 1_000;
    private const int MaxPersistedClaimOwnerLength = 256;
    private const int MaxPersistedFailureCodeLength = 128;
    private const int MaxPersistedRecordBytes = 16 * 1024;
    private const string PendingScanCursorFileName = "pending-scan.cursor";
    private const string ProcessingScanCursorFileName = "processing-scan.cursor";
    private const string SettlingScanCursorFileName = "settling-scan.cursor";
    private const string PreparedScanCursorFileName = "prepared-scan.cursor";
    private const string QuarantineScanCursorFileName = "quarantine-scan.cursor";
    private const string ReaperLeaseFileName = "reaper.lease";
    private const string SessionsDirectoryName = "developer-sessions";
    private const string QuarantineDirectoryName = "developer-session-quarantine";
    private const string CleanupDirectoryName = "developer-session-cleanup";
    private const string InvalidQuarantineLeafMarkerContent =
        "{\"schemaVersion\":1,\"markerType\":\"invalid-quarantine-leaf\"}";
    private readonly DeveloperSessionCleanupOptions _options;
    private readonly ILogger<DeveloperSessionWorkspaceCleanup> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, CancellationToken, Task> _deleteTree;
    private readonly Action<string, string> _moveDirectory;
    private readonly Action<string, string> _moveCorruptRecord;
    private readonly Action<string, string> _movePendingRecord;
    private readonly Action<string, string> _moveClaimToSettlement;
    private readonly Action<string, string> _moveStaleClaim;
    private readonly Action<string> _deleteStaleArtifact;
    private readonly Action<string> _beforeReadRecord;
    private readonly Action<string> _beforeRegisterRecord;
    private readonly Action<string> _beforeWritePreparedRecord;
    private readonly Action<string, string> _publishPreparedRecord;
    private readonly Func<string, DateTime> _getLastWriteTimeUtc;
    private readonly Action<string, DateTime> _setLastWriteTimeUtc;
    private readonly Func<string, string, SearchOption, IEnumerable<string>> _enumerateScanFiles;
    private readonly Func<string, string, SearchOption, IEnumerable<string>> _enumerateScanDirectories;
    private readonly SemaphoreSlim _recordGate = new(1, 1);
    private readonly string _managedRoot;
    private readonly string _sessionsRoot;
    private readonly string _quarantineRoot;
    private readonly string _cleanupRoot;
    private readonly string _pendingRoot;
    private readonly string _pendingScanCursorPath;
    private readonly string _processingScanCursorPath;
    private readonly string _settlingScanCursorPath;
    private readonly string _preparedScanCursorPath;
    private readonly string _quarantineScanCursorPath;
    private readonly string _reaperLeasePath;
    private readonly string _processingRoot;
    private readonly string _settlingRoot;
    private readonly string _exhaustedRoot;
    private readonly string _claimOwner = $"{Environment.MachineName}-{Environment.ProcessId}-{Guid.NewGuid():N}";
    private readonly TimeSpan _processingClaimHeartbeatInterval;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Strict)
    {
        MaxDepth = 4,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };
    private string? _pendingScanCursor;
    private bool _pendingScanCursorLoaded;
    private int _heartbeatDiagnosticActive;

    public DeveloperSessionWorkspaceCleanup(
        AgentOptions agentOptions,
        DeveloperSessionCleanupOptions options,
        ILogger<DeveloperSessionWorkspaceCleanup>? logger = null)
        : this(
            agentOptions,
            options,
            logger ?? NullLogger<DeveloperSessionWorkspaceCleanup>.Instance,
            WorkspaceTreeDeletion.DeleteAsync,
            Directory.Move,
            TimeProvider.System,
            processingClaimHeartbeatInterval: null)
    {
    }

    internal DeveloperSessionWorkspaceCleanup(
        AgentOptions agentOptions,
        DeveloperSessionCleanupOptions options,
        ILogger<DeveloperSessionWorkspaceCleanup> logger,
        Func<string, CancellationToken, Task> deleteTree,
        Action<string, string> moveDirectory,
        TimeProvider timeProvider,
        TimeSpan? processingClaimHeartbeatInterval = null,
        Action<string, string>? moveCorruptRecord = null,
        Action<string, string>? movePendingRecord = null,
        Action<string, string>? moveClaimToSettlement = null,
        Action<string, string>? moveStaleClaim = null,
        Action<string>? deleteStaleArtifact = null,
        Action<string>? beforeReadRecord = null,
        Action<string>? beforeRegisterRecord = null,
        Action<string>? beforeWritePreparedRecord = null,
        Action<string, string>? publishPreparedRecord = null,
        Func<string, DateTime>? getLastWriteTimeUtc = null,
        Action<string, DateTime>? setLastWriteTimeUtc = null,
        Func<string, string, SearchOption, IEnumerable<string>>? enumerateScanFiles = null,
        Func<string, string, SearchOption, IEnumerable<string>>? enumerateScanDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(agentOptions);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _deleteTree = deleteTree ?? throw new ArgumentNullException(nameof(deleteTree));
        _moveDirectory = moveDirectory ?? throw new ArgumentNullException(nameof(moveDirectory));
        _moveCorruptRecord = moveCorruptRecord ?? ((source, destination) => File.Move(source, destination, overwrite: false));
        _movePendingRecord = movePendingRecord ?? ((source, destination) => File.Move(source, destination, overwrite: false));
        _moveClaimToSettlement = moveClaimToSettlement ?? ((source, destination) => File.Move(source, destination, overwrite: false));
        _moveStaleClaim = moveStaleClaim ?? ((source, destination) => File.Move(source, destination, overwrite: false));
        _deleteStaleArtifact = deleteStaleArtifact ?? File.Delete;
        _beforeReadRecord = beforeReadRecord ?? (_ => { });
        _beforeRegisterRecord = beforeRegisterRecord ?? (_ => { });
        _beforeWritePreparedRecord = beforeWritePreparedRecord ?? (_ => { });
        _publishPreparedRecord = publishPreparedRecord ??
                                 ((source, destination) => File.Move(source, destination, overwrite: false));
        _getLastWriteTimeUtc = getLastWriteTimeUtc ?? File.GetLastWriteTimeUtc;
        _setLastWriteTimeUtc = setLastWriteTimeUtc ?? File.SetLastWriteTimeUtc;
        _enumerateScanFiles = enumerateScanFiles ??
                              ((root, pattern, searchOption) =>
                                  Directory.EnumerateFiles(root, pattern, searchOption));
        _enumerateScanDirectories = enumerateScanDirectories ??
                                    ((root, pattern, searchOption) =>
                                        Directory.EnumerateDirectories(root, pattern, searchOption));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ValidateOptions(options);
        _processingClaimHeartbeatInterval = processingClaimHeartbeatInterval ?? TimeSpan.FromSeconds(
            Math.Max(1, Math.Min(30, options.ProcessingClaimTimeoutSeconds / 3)));
        if (_processingClaimHeartbeatInterval <= TimeSpan.Zero ||
            _processingClaimHeartbeatInterval >= TimeSpan.FromSeconds(options.ProcessingClaimTimeoutSeconds))
            throw new ArgumentOutOfRangeException(
                nameof(processingClaimHeartbeatInterval),
                "Processing claim heartbeat interval must be positive and shorter than the claim timeout.");

        _managedRoot = Path.IsPathRooted(agentOptions.WorkspaceRoot)
            ? Path.GetFullPath(agentOptions.WorkspaceRoot)
            : Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CodingAgent", agentOptions.WorkspaceRoot));
        _sessionsRoot = Path.Combine(_managedRoot, SessionsDirectoryName);
        _quarantineRoot = Path.Combine(_managedRoot, QuarantineDirectoryName);
        _cleanupRoot = Path.Combine(_managedRoot, CleanupDirectoryName);
        _pendingRoot = Path.Combine(_cleanupRoot, "pending");
        _pendingScanCursorPath = Path.Combine(_cleanupRoot, PendingScanCursorFileName);
        _processingScanCursorPath = Path.Combine(_cleanupRoot, ProcessingScanCursorFileName);
        _settlingScanCursorPath = Path.Combine(_cleanupRoot, SettlingScanCursorFileName);
        _preparedScanCursorPath = Path.Combine(_cleanupRoot, PreparedScanCursorFileName);
        _quarantineScanCursorPath = Path.Combine(_cleanupRoot, QuarantineScanCursorFileName);
        _reaperLeasePath = Path.Combine(_cleanupRoot, ReaperLeaseFileName);
        _processingRoot = Path.Combine(_cleanupRoot, "processing");
        _settlingRoot = Path.Combine(_cleanupRoot, "settling");
        _exhaustedRoot = Path.Combine(_cleanupRoot, "exhausted");
    }

    public async Task CleanupAsync(string workingPath, CancellationToken cancellationToken)
    {
        EnsureAdministrativeRoots();
        var source = ValidateDirectChild(workingPath, _sessionsRoot, "Developer session");
        cancellationToken.ThrowIfCancellationRequested();
        var sourceAttributes = GetAttributesOrNull(source);
        if (sourceAttributes is null) return;
        if ((sourceAttributes.Value & FileAttributes.Directory) == 0)
            throw new DeveloperSessionCleanupException("Developer session cleanup target is a file, not a directory.");
        if ((sourceAttributes.Value & FileAttributes.ReparsePoint) != 0)
            throw new DeveloperSessionCleanupException("Developer session cleanup target cannot be a reparse point.");

        if (!_options.Enabled)
        {
            await _deleteTree(source, cancellationToken);
            return;
        }

        Exception? lastFailure = null;
        for (var attempt = 1; attempt <= _options.ImmediateDeleteAttempts; attempt++)
        {
            try
            {
                await _deleteTree(source, cancellationToken);
                AgentDiagnostics.TryRecordDeveloperSessionCleanupAttempt("deleted");
                return;
            }
            catch (Exception exception) when (IsRetryableFileSystemFailure(exception))
            {
                lastFailure = exception;
                AgentDiagnostics.TryRecordDeveloperSessionCleanupAttempt("retry");
                if (attempt < _options.ImmediateDeleteAttempts && _options.ImmediateRetryDelayMilliseconds > 0)
                {
                    await Task.Delay(
                        TimeSpan.FromMilliseconds(_options.ImmediateRetryDelayMilliseconds),
                        _timeProvider,
                        cancellationToken);
                }
            }
        }

        var orphanId = CreateStableOrphanId(Path.GetFileName(source));
        var quarantine = Path.Combine(_quarantineRoot, orphanId.ToString("N"));
        var trackedPath = source;
        var quarantined = false;
        try
        {
            if (GetAttributesOrNull(quarantine) is not null)
                throw new IOException("The deterministic Developer-session quarantine target already exists.");
            _moveDirectory(source, quarantine);
            trackedPath = quarantine;
            quarantined = true;
        }
        catch (Exception exception) when (IsRetryableFileSystemFailure(exception))
        {
            lastFailure = exception;
            var sourceExists = GetAttributesOrNull(source) is not null;
            var quarantineExists = GetAttributesOrNull(quarantine) is not null;
            if (!sourceExists && quarantineExists)
            {
                trackedPath = quarantine;
                quarantined = true;
            }
            else if (!sourceExists && !quarantineExists)
            {
                return;
            }
        }

        var now = _timeProvider.GetUtcNow();
        var record = new CleanupRecord
        {
            SchemaVersion = RecordSchemaVersion,
            OrphanId = orphanId,
            RelativePath = ToManagedRelativePath(trackedPath),
            CreatedAt = now,
            UpdatedAt = now,
            NextAttemptAt = now,
            ImmediateAttemptCount = _options.ImmediateDeleteAttempts,
            ReaperAttemptCount = 0,
            LastFailureCode = FailureCode(lastFailure)
        };

        try
        {
            await _recordGate.WaitAsync(cancellationToken);
            try
            {
                EnsureAdministrativeRoots();
                await RegisterRecordCoreAsync(record, cancellationToken);
            }
            finally
            {
                _recordGate.Release();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new DeveloperSessionCleanupException(
                "Developer session could not be deleted and its orphan custody record could not be persisted.",
                exception);
        }

        AgentDiagnostics.TryRecordDeveloperSessionCleanupQuarantined(quarantined);
        _logger.LogWarning(
            lastFailure,
            "Developer session {OrphanId} could not be deleted immediately; renamed: {Renamed}; durable local cleanup custody was recorded",
            orphanId,
            quarantined);
    }

    public async Task<DeveloperSessionCleanupSweepResult> ReapAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled) return new(0, 0, 0, 0);
        await _recordGate.WaitAsync(cancellationToken);
        try
        {
            EnsureAdministrativeRoots();
            await using var reaperLease = TryAcquireReaperLease();
            if (reaperLease is null) return new(0, 0, 0, 0);

            var recoveredCorruptClaims = await RecoverStaleClaimsAsync(cancellationToken);
            var (reconciled, invalidQuarantines) = await ReconcileUntrackedQuarantinesAsync(cancellationToken);
            var deleted = 0;
            var retried = 0;
            var exhausted = checked(invalidQuarantines + recoveredCorruptClaims);

            var scanCursorChanged = false;
            try
            {
                var claimedRecords = 0;
                foreach (var pendingPath in await GetPendingScanWindowAsync(cancellationToken))
                {
                    if (claimedRecords >= _options.ReaperBatchSize) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    _pendingScanCursor = Path.GetFileName(pendingPath);
                    scanCursorChanged = true;
                    CleanupRecord record;
                    try
                    {
                        if (!TryGetRecordOrphanId(pendingPath, allowClaimIncarnation: false, out var expectedOrphanId))
                            throw new JsonException("Cleanup custody record filename is not canonical.");
                        record = await ReadRecordAsync(pendingPath, expectedOrphanId, cancellationToken);
                    }
                    catch (Exception exception) when (IsMissingFileFailure(exception, pendingPath))
                    {
                        ReportRecordReadRace("pending-record-read-race");
                        continue;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        ReportRecordReadFailure(
                            exception,
                            "pending-record-read-failed",
                            "Developer-session cleanup pending record");
                        continue;
                    }
                    catch (JsonException exception)
                    {
                        if (TryExhaustCorruptRecord(
                                pendingPath,
                                exception,
                                "corrupt",
                                "Developer-session cleanup custody record"))
                            exhausted++;
                        continue;
                    }

                    var observedAt = _timeProvider.GetUtcNow();
                    var attemptStartedAt = observedAt < record.UpdatedAt ? record.UpdatedAt : observedAt;
                    if (record.NextAttemptAt > attemptStartedAt) continue;
                    var claimId = Guid.NewGuid();
                    var processingPath = ProcessingClaimPath(record.OrphanId, claimId);
                    if (TryMovePendingRecordToProcessing(pendingPath, processingPath, record.OrphanId) !=
                        PendingClaimMoveResult.Claimed)
                        continue;

                    claimedRecords++;
                    record = record with
                    {
                        ClaimOwner = _claimOwner,
                        ClaimedAt = attemptStartedAt,
                        UpdatedAt = attemptStartedAt
                    };

                    await using var claimHeartbeat = new ProcessingClaimHeartbeat(
                        processingPath,
                        _processingClaimHeartbeatInterval,
                        _timeProvider,
                        QueueHeartbeatFailure,
                        _setLastWriteTimeUtc);
                    using var deletionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        claimHeartbeat.ClaimLostToken);

                    Exception? deletionFailure = null;
                    try
                    {
                        var target = ResolveTrackedPath(record.RelativePath);
                        await _deleteTree(target, deletionCancellation.Token);
                    }
                    catch (Exception exception)
                    {
                        deletionFailure = exception;
                    }

                    await claimHeartbeat.StopAsync();
                    var settledAt = _timeProvider.GetUtcNow();
                    if (settledAt < attemptStartedAt) settledAt = attemptStartedAt;
                    var claimLost = claimHeartbeat.ClaimLostToken.IsCancellationRequested;
                    if (claimLost)
                    {
                        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("claim-lost");
                        _logger.LogWarning(
                            "Developer-session cleanup claim {OrphanId} was lost before settlement; another reaper must reconcile custody",
                            record.OrphanId);
                    }

                    if (deletionFailure is null)
                    {
                        if (!claimLost && TryCompleteOwnedClaim(processingPath, record.OrphanId))
                        {
                            deleted++;
                            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("deleted");
                        }
                        continue;
                    }

                    if (deletionFailure is OperationCanceledException cancellationException)
                    {
                        if (!claimLost)
                        {
                            await TrySettleOwnedClaimAsync(
                                processingPath,
                                RecordPath(_pendingRoot, record.OrphanId),
                                record with
                                {
                                    UpdatedAt = settledAt,
                                    ClaimOwner = null,
                                    ClaimedAt = null
                                },
                                CancellationToken.None);
                        }

                        if (cancellationToken.IsCancellationRequested)
                            throw new OperationCanceledException(cancellationException.Message, cancellationException, cancellationToken);
                        if (claimLost)
                            continue;
                        throw cancellationException;
                    }

                    if (IsRetryableFileSystemFailure(deletionFailure))
                    {
                        var attempt = record.ReaperAttemptCount < MaxPersistedReaperAttemptCount
                            ? record.ReaperAttemptCount + 1
                            : MaxPersistedReaperAttemptCount;
                        var age = settledAt - record.CreatedAt;
                        var isExhausted = attempt >= _options.MaxReaperAttempts ||
                                          age >= TimeSpan.FromHours(_options.MaxOrphanAgeHours);
                        var updated = record with
                        {
                            ReaperAttemptCount = attempt,
                            LastAttemptAt = settledAt,
                            LastFailureCode = FailureCode(deletionFailure),
                            UpdatedAt = settledAt,
                            ClaimOwner = null,
                            ClaimedAt = null,
                            NextAttemptAt = settledAt + RetryDelay(attempt)
                        };
                        if (claimLost)
                            continue;

                        var destination = RecordPath(
                            isExhausted ? _exhaustedRoot : _pendingRoot,
                            record.OrphanId);
                        var settlementResult = await TrySettleOwnedClaimAsync(
                            processingPath,
                            destination,
                            updated,
                            CancellationToken.None);
                        if (settlementResult != ClaimSettlementResult.Settled)
                        {
                            if (settlementResult == ClaimSettlementResult.ClaimLost)
                            {
                                AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("claim-lost");
                            }
                            continue;
                        }

                        if (isExhausted)
                        {
                            exhausted++;
                            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("exhausted");
                            _logger.LogError(
                                deletionFailure,
                                "Developer session cleanup {OrphanId} exhausted retry or age limits after {AttemptCount} reaper attempts",
                                record.OrphanId,
                                attempt);
                        }
                        else
                        {
                            retried++;
                            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("retry");
                        }
                        continue;
                    }

                    if (deletionFailure is DeveloperSessionCleanupException or JsonException or ArgumentException)
                    {
                        if (claimLost)
                            continue;
                        var failed = record with
                        {
                            LastAttemptAt = settledAt,
                            LastFailureCode = "invalid-custody",
                            UpdatedAt = settledAt,
                            ClaimOwner = null,
                            ClaimedAt = null
                        };
                        if (await TrySettleOwnedClaimAsync(
                                processingPath,
                                RecordPath(_exhaustedRoot, record.OrphanId),
                                failed,
                                CancellationToken.None) == ClaimSettlementResult.Settled)
                        {
                            exhausted++;
                            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("invalid");
                            _logger.LogError(
                                deletionFailure,
                                "Developer session cleanup {OrphanId} had invalid custody metadata",
                                record.OrphanId);
                        }
                        continue;
                    }

                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(deletionFailure).Throw();
                }
            }
            finally
            {
                if (scanCursorChanged && _pendingScanCursor is not null)
                    await TryPersistPendingScanCursorAsync(_pendingScanCursor);
            }

            return new(reconciled, deleted, retried, exhausted);
        }
        finally
        {
            _recordGate.Release();
        }
    }

    public async Task<DeveloperSessionCleanupStatus> InspectAsync(CancellationToken cancellationToken)
    {
        await _recordGate.WaitAsync(cancellationToken);
        try
        {
            EnsureAdministrativeRoots();
            var activeInspectionLimit = Math.Min(
                MaxHealthInspectionRecords,
                checked(_options.HealthMaxPendingRecords + 1));
            var pendingRecords = 0;
            var processingRecords = 0;
            var exhaustedRecords = 0;
            var corruptRecords = 0;
            var legacyActiveRecords = 0;
            var integrityProtectedActiveRecords = 0;
            var inspectedActiveRecords = 0;
            var inspectionTruncated = false;
            DateTimeOffset? oldest = null;

            async Task InspectActiveRecordAsync(string file, bool allowClaimIncarnation)
            {
                try
                {
                    if (!TryGetRecordOrphanId(file, allowClaimIncarnation, out var expectedOrphanId))
                        throw new JsonException("Cleanup custody record filename is not canonical.");
                    var record = await ReadRecordAsync(file, expectedOrphanId, cancellationToken);
                    if (record.SchemaVersion == LegacyRecordSchemaVersion)
                        legacyActiveRecords++;
                    else
                        integrityProtectedActiveRecords++;
                    if (oldest is null || record.CreatedAt < oldest.Value) oldest = record.CreatedAt;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    corruptRecords++;
                }
            }

            foreach (var file in Directory.EnumerateFiles(_pendingRoot, "*.json", SearchOption.TopDirectoryOnly))
            {
                pendingRecords++;
                if (inspectedActiveRecords >= activeInspectionLimit)
                {
                    inspectionTruncated = true;
                    break;
                }

                inspectedActiveRecords++;
                await InspectActiveRecordAsync(file, allowClaimIncarnation: false);
            }

            if (!inspectionTruncated)
            {
                foreach (var root in new[] { _processingRoot, _settlingRoot })
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
                    {
                        processingRecords++;
                        if (inspectedActiveRecords >= activeInspectionLimit)
                        {
                            inspectionTruncated = true;
                            break;
                        }

                        inspectedActiveRecords++;
                        await InspectActiveRecordAsync(file, allowClaimIncarnation: true);
                    }

                    if (inspectionTruncated) break;
                }
            }

            var inspectedExhaustedRecords = 0;
            foreach (var file in Directory.EnumerateFiles(_exhaustedRoot, "*.json", SearchOption.TopDirectoryOnly))
            {
                if (Path.GetFileName(file).Contains(".corrupt-", StringComparison.Ordinal))
                    corruptRecords++;
                else
                    exhaustedRecords++;

                inspectedExhaustedRecords++;
                if (inspectedExhaustedRecords <= MaxHealthInspectionRecords) continue;
                inspectionTruncated = true;
                break;
            }

            return new(
                pendingRecords,
                processingRecords,
                exhaustedRecords,
                corruptRecords,
                oldest,
                inspectionTruncated,
                legacyActiveRecords,
                integrityProtectedActiveRecords);
        }
        finally
        {
            _recordGate.Release();
        }
    }

    private async Task<(int Reconciled, int InvalidQuarantines)> ReconcileUntrackedQuarantinesAsync(
        CancellationToken cancellationToken)
    {
        var reconciled = 0;
        var invalidQuarantines = 0;
        var scanWindow = await GetAdministrativeScanWindowAsync(
            () => _enumerateScanDirectories(_quarantineRoot, "*", SearchOption.TopDirectoryOnly),
            _quarantineScanCursorPath,
            "quarantine directories",
            cancellationToken);
        string? scanCursor = null;
        try
        {
            foreach (var directory in scanWindow)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanCursor = Path.GetFileName(directory);
                var leaf = Path.GetFileName(directory);
                try
                {
                    if (!IsSafeLeaf(leaf))
                    {
                        if (await EnsureInvalidQuarantineLeafMarkerAsync(leaf, cancellationToken))
                        {
                            invalidQuarantines++;
                            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("invalid-quarantine");
                            _logger.LogError(
                                "An invalid Developer-session quarantine directory name was detected; no deletion was attempted and a corrupt custody marker was recorded");
                        }
                        continue;
                    }

                    var orphanId = CreateStableOrphanId(leaf);
                    if (RecordExists(orphanId)) continue;
                    if (GetAttributesOrNull(directory) is null)
                    {
                        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("quarantine-disappeared");
                        continue;
                    }

                    var now = _timeProvider.GetUtcNow();
                    await RegisterRecordCoreAsync(new CleanupRecord
                    {
                        SchemaVersion = RecordSchemaVersion,
                        OrphanId = orphanId,
                        RelativePath = ToManagedRelativePath(directory),
                        CreatedAt = now,
                        UpdatedAt = now,
                        NextAttemptAt = now,
                        ImmediateAttemptCount = 0,
                        ReaperAttemptCount = 0,
                        LastFailureCode = "reconciled-untracked-quarantine"
                    }, cancellationToken);
                    reconciled++;
                    AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("reconciled");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("quarantine-reconcile-failed");
                    _logger.LogWarning(
                        exception,
                        "A Developer-session quarantine directory could not be reconciled; the directory was preserved and the sweep will continue");
                }
            }
        }
        finally
        {
            if (scanCursor is not null)
                await TryPersistAdministrativeScanCursorAsync(_quarantineScanCursorPath, scanCursor);
        }

        return (reconciled, invalidQuarantines);
    }

    private async Task<bool> EnsureInvalidQuarantineLeafMarkerAsync(
        string leaf,
        CancellationToken cancellationToken)
    {
        var canonical = OperatingSystem.IsWindows() ? leaf.ToUpperInvariant() : leaf;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var destination = Path.Combine(_exhaustedRoot, $"invalid-quarantine-leaf.corrupt-{hash}.json");
        if (File.Exists(destination)) return false;

        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(InvalidQuarantineLeafMarkerContent), cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporary, destination, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(destination))
            {
                return false;
            }
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private bool TryGetRecoveryLastWriteTimeUtc(
        string path,
        string recordKind,
        out DateTime lastWriteTimeUtc)
    {
        try
        {
            lastWriteTimeUtc = _getLastWriteTimeUtc(path);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            lastWriteTimeUtc = default;
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("stale-recovery-metadata-failed");
            _logger.LogWarning(
                exception,
                "The last-write timestamp for a stale Developer-session cleanup {RecordKind} could not be read; active custody was preserved",
                recordKind);
            lastWriteTimeUtc = default;
            return false;
        }
    }

    private async Task<int> RecoverStaleClaimsAsync(CancellationToken cancellationToken)
    {
        var cutoff = _timeProvider.GetUtcNow() - TimeSpan.FromSeconds(_options.ProcessingClaimTimeoutSeconds);
        var corruptClaims = checked(
            await RecoverStaleClaimsFromRootAsync(
                _processingRoot,
                _processingScanCursorPath,
                "processing claims",
                cutoff,
                cancellationToken) +
            await RecoverStaleClaimsFromRootAsync(
                _settlingRoot,
                _settlingScanCursorPath,
                "settling claims",
                cutoff,
                cancellationToken));

        var preparedScanWindow = await GetAdministrativeScanWindowAsync(
            () => _enumerateScanFiles(_settlingRoot, "*.prepared", SearchOption.TopDirectoryOnly),
            _preparedScanCursorPath,
            "prepared settlement records",
            cancellationToken);
        string? preparedScanCursor = null;
        try
        {
            foreach (var prepared in preparedScanWindow)
            {
                cancellationToken.ThrowIfCancellationRequested();
                preparedScanCursor = Path.GetFileName(prepared);
                if (!TryGetRecoveryLastWriteTimeUtc(
                        prepared,
                        "prepared settlement record",
                        out var lastWriteTimeUtc) ||
                    lastWriteTimeUtc > cutoff.UtcDateTime)
                    continue;

                try
                {
                    _deleteStaleArtifact(prepared);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Another reaper removed the stale prepared record.
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("stale-prepared-delete-failed");
                    _logger.LogWarning(
                        exception,
                        "A stale Developer-session cleanup prepared record could not be deleted; recovery will retry on a later sweep");
                }
            }
        }
        finally
        {
            if (preparedScanCursor is not null)
                await TryPersistAdministrativeScanCursorAsync(_preparedScanCursorPath, preparedScanCursor);
        }

        return corruptClaims;
    }

    private async Task<int> RecoverStaleClaimsFromRootAsync(
        string claimRoot,
        string scanCursorPath,
        string scanKind,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        var corruptClaims = 0;
        var scanWindow = await GetAdministrativeScanWindowAsync(
            () => _enumerateScanFiles(claimRoot, "*.json", SearchOption.TopDirectoryOnly),
            scanCursorPath,
            scanKind,
            cancellationToken);
        string? scanCursor = null;
        try
        {
            foreach (var claimPath in scanWindow)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanCursor = Path.GetFileName(claimPath);
                if (!TryGetRecoveryLastWriteTimeUtc(claimPath, "cleanup claim", out var lastWriteTimeUtc) ||
                    lastWriteTimeUtc > cutoff.UtcDateTime)
                    continue;
                if (!TryGetRecordOrphanId(claimPath, allowClaimIncarnation: true, out var orphanId))
                {
                    if (TryExhaustCorruptRecord(
                            claimPath,
                            validationFailure: null,
                            "corrupt-claim",
                            "stale Developer-session cleanup claim"))
                        corruptClaims++;
                    continue;
                }

                CleanupRecord claimRecord;
                try
                {
                    claimRecord = await ReadRecordAsync(claimPath, orphanId, cancellationToken);
                }
                catch (Exception exception) when (IsMissingFileFailure(exception, claimPath))
                {
                    ReportRecordReadRace("stale-claim-read-race");
                    continue;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    ReportRecordReadFailure(
                        exception,
                        "stale-claim-read-failed",
                        "stale Developer-session cleanup claim");
                    continue;
                }
                catch (JsonException exception)
                {
                    if (TryExhaustCorruptRecord(
                            claimPath,
                            exception,
                            "corrupt-claim",
                            "stale Developer-session cleanup claim"))
                        corruptClaims++;
                    continue;
                }

                var pending = RecordPath(_pendingRoot, orphanId);
                var exhausted = RecordPath(_exhaustedRoot, orphanId);
                try
                {
                    if (!TryGetRecoveryLastWriteTimeUtc(claimPath, "cleanup claim", out lastWriteTimeUtc) ||
                        lastWriteTimeUtc > cutoff.UtcDateTime)
                        continue;
                    var publishedPath = File.Exists(exhausted)
                        ? exhausted
                        : File.Exists(pending)
                            ? pending
                            : null;
                    if (publishedPath is null)
                    {
                        _moveStaleClaim(claimPath, pending);
                        continue;
                    }

                    CleanupRecord publishedRecord;
                    try
                    {
                        if (!TryGetRecordOrphanId(
                                publishedPath,
                                allowClaimIncarnation: false,
                                out var publishedOrphanId) ||
                            publishedOrphanId != orphanId)
                            throw new JsonException("Published cleanup custody filename is not canonical.");
                        publishedRecord = await ReadRecordAsync(publishedPath, orphanId, cancellationToken);
                    }
                    catch (Exception exception) when (IsMissingFileFailure(exception, publishedPath))
                    {
                        ReportRecordReadRace("stale-destination-read-race");
                        continue;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        ReportRecordReadFailure(
                            exception,
                            "stale-destination-read-failed",
                            "stale Developer-session cleanup canonical destination");
                        continue;
                    }
                    catch (JsonException exception)
                    {
                        ReportSettlementConflict(
                            exception,
                            orphanId,
                            "A stale cleanup claim was preserved because the canonical destination was invalid");
                        continue;
                    }

                    if (!IsEquivalentOrNewerCustody(publishedRecord, claimRecord))
                    {
                        ReportSettlementConflict(
                            exception: null,
                            orphanId,
                            "A stale cleanup claim was preserved because the canonical destination belonged to a different custody lineage");
                        continue;
                    }

                    _deleteStaleArtifact(claimPath);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("stale-claim-race");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (IsMissingFile(claimPath))
                    {
                        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("stale-claim-race");
                        continue;
                    }

                    AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("stale-claim-transition-failed");
                    _logger.LogWarning(
                        exception,
                        "A stale Developer-session cleanup claim could not be recovered; active custody was preserved for a later sweep");
                }
            }
        }
        finally
        {
            if (scanCursor is not null)
                await TryPersistAdministrativeScanCursorAsync(scanCursorPath, scanCursor);
        }

        return corruptClaims;
    }

    private PendingClaimMoveResult TryMovePendingRecordToProcessing(
        string pendingPath,
        string processingPath,
        Guid orphanId)
    {
        try
        {
            _movePendingRecord(pendingPath, processingPath);
            return PendingClaimMoveResult.Claimed;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("claim-race");
            return PendingClaimMoveResult.SourceMissing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (IsMissingFile(pendingPath))
            {
                AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("claim-race");
                return PendingClaimMoveResult.SourceMissing;
            }

            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("claim-move-failed");
            _logger.LogError(
                exception,
                "Developer-session cleanup pending record {OrphanId} could not be claimed; active custody was preserved for a later sweep",
                orphanId);
            return PendingClaimMoveResult.Failed;
        }
    }

    private bool TryCompleteOwnedClaim(string processingPath, Guid orphanId)
    {
        var moveResult = TryMoveOwnedClaimToSettlement(processingPath, orphanId, out var settlementPath);
        if (moveResult is not (OwnedClaimMoveResult.Moved or OwnedClaimMoveResult.MovedWithoutTimestampRefresh))
            return false;

        try
        {
            File.Delete(settlementPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                exception,
                "Deleted Developer-session workspace {OrphanId}, but its fenced settlement record remains for stale recovery",
                orphanId);
        }
        return true;
    }

    private async Task<ClaimSettlementResult> TrySettleOwnedClaimAsync(
        string processingPath,
        string destination,
        CleanupRecord record,
        CancellationToken cancellationToken)
    {
        string? preparedPath = null;
        try
        {
            try
            {
                preparedPath = await WritePreparedRecordAsync(record, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ReportSettlementTransitionFailure(
                    exception,
                    record.OrphanId,
                    "settlement-prepare-failed",
                    "could not persist its prepared replacement record; active processing custody was preserved");
                return ClaimSettlementResult.TransitionFailed;
            }

            var moveResult = TryMoveOwnedClaimToSettlement(
                processingPath,
                record.OrphanId,
                out var settlementPath);
            if (moveResult == OwnedClaimMoveResult.ClaimLost)
                return ClaimSettlementResult.ClaimLost;
            if (moveResult == OwnedClaimMoveResult.Failed)
                return ClaimSettlementResult.TransitionFailed;

            try
            {
                _publishPreparedRecord(preparedPath, destination);
                preparedPath = null;
            }
            catch (IOException publishException)
            {
                CleanupRecord publishedRecord;
                try
                {
                    if (!TryGetRecordOrphanId(
                            destination,
                            allowClaimIncarnation: false,
                            out var destinationOrphanId) ||
                        destinationOrphanId != record.OrphanId)
                        throw new JsonException("Published cleanup custody filename is not canonical.");
                    publishedRecord = await ReadRecordAsync(
                        destination,
                        record.OrphanId,
                        cancellationToken);
                }
                catch (Exception exception) when (IsMissingFileFailure(exception, destination))
                {
                    ReportSettlementTransitionFailure(
                        publishException,
                        record.OrphanId,
                        "settlement-publish-failed",
                        "could not publish its replacement record; fenced settlement custody was preserved");
                    return ClaimSettlementResult.TransitionFailed;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    ReportRecordReadFailure(
                        exception,
                        "settlement-destination-read-failed",
                        "Developer-session cleanup settlement destination");
                    return ClaimSettlementResult.TransitionFailed;
                }
                catch (JsonException exception)
                {
                    ReportSettlementConflict(
                        exception,
                        record.OrphanId,
                        "Developer-session cleanup settlement preserved its owned claim because the destination was invalid");
                    return ClaimSettlementResult.DestinationConflict;
                }

                if (!IsEquivalentOrNewerCustody(publishedRecord, record))
                {
                    ReportSettlementConflict(
                        exception: null,
                        record.OrphanId,
                        "Developer-session cleanup settlement preserved its owned claim because the destination belonged to a different custody lineage");
                    return ClaimSettlementResult.DestinationConflict;
                }
            }
            catch (UnauthorizedAccessException exception)
            {
                ReportSettlementTransitionFailure(
                    exception,
                    record.OrphanId,
                    "settlement-publish-failed",
                    "could not publish its replacement record; fenced settlement custody was preserved");
                return ClaimSettlementResult.TransitionFailed;
            }

            try
            {
                File.Delete(settlementPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    exception,
                    "Developer-session cleanup claim {OrphanId} settled, but its duplicate settlement record remains for recovery",
                    record.OrphanId);
            }
            return ClaimSettlementResult.Settled;
        }
        finally
        {
            if (!string.IsNullOrEmpty(preparedPath))
            {
                try { File.Delete(preparedPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsEquivalentOrNewerCustody(CleanupRecord published, CleanupRecord owned) =>
        published.OrphanId == owned.OrphanId &&
        string.Equals(published.RelativePath, owned.RelativePath, StringComparison.Ordinal) &&
        published.CreatedAt == owned.CreatedAt &&
        published.ImmediateAttemptCount == owned.ImmediateAttemptCount &&
        published.ReaperAttemptCount >= owned.ReaperAttemptCount &&
        published.ClaimOwner is null &&
        published.ClaimedAt is null;

    private void ReportSettlementConflict(Exception? exception, Guid orphanId, string message)
    {
        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("settlement-conflict");
        _logger.LogError(exception, "{Message}; orphan {OrphanId} remains under fail-closed custody", message, orphanId);
    }

    private void ReportSettlementTransitionFailure(
        Exception exception,
        Guid orphanId,
        string outcome,
        string failureDescription)
    {
        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome(outcome);
        _logger.LogError(
            exception,
            "Developer-session cleanup claim {OrphanId} {FailureDescription}",
            orphanId,
            failureDescription);
    }

    private void ReportRecordReadFailure(Exception exception, string outcome, string recordKind)
    {
        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome(outcome);
        _logger.LogWarning(
            exception,
            "A {RecordKind} could not be read; active custody was preserved for a later sweep",
            recordKind);
    }

    private static void ReportRecordReadRace(string outcome) =>
        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome(outcome);

    private OwnedClaimMoveResult TryMoveOwnedClaimToSettlement(
        string processingPath,
        Guid orphanId,
        out string settlementPath)
    {
        settlementPath = Path.Combine(_settlingRoot, Path.GetFileName(processingPath));
        try
        {
            _moveClaimToSettlement(processingPath, settlementPath);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            ReportClaimLostBeforeSettlement(orphanId);
            return OwnedClaimMoveResult.ClaimLost;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (IsMissingFile(processingPath))
            {
                ReportClaimLostBeforeSettlement(orphanId);
                return OwnedClaimMoveResult.ClaimLost;
            }

            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("settlement-move-failed");
            _logger.LogError(
                exception,
                "Developer-session cleanup claim {OrphanId} could not enter fenced settlement; active processing custody was preserved for stale recovery",
                orphanId);
            return OwnedClaimMoveResult.Failed;
        }

        try
        {
            _setLastWriteTimeUtc(settlementPath, _timeProvider.GetUtcNow().UtcDateTime);
            return OwnedClaimMoveResult.Moved;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            ReportClaimLostBeforeSettlement(orphanId);
            return OwnedClaimMoveResult.ClaimLost;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("settlement-timestamp-refresh-failed");
            _logger.LogWarning(
                exception,
                "Developer-session cleanup claim {OrphanId} entered fenced settlement, but its recovery timestamp could not be refreshed; owned settlement will continue",
                orphanId);
            return OwnedClaimMoveResult.MovedWithoutTimestampRefresh;
        }
    }

    private void ReportClaimLostBeforeSettlement(Guid orphanId)
    {
        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("settlement-claim-lost");
        _logger.LogWarning(
            "Developer-session cleanup claim {OrphanId} was taken over before fenced settlement",
            orphanId);
    }

    private async Task<string> WritePreparedRecordAsync(
        CleanupRecord record,
        CancellationToken cancellationToken)
    {
        var preparedPath = Path.Combine(
            _settlingRoot,
            $"{record.OrphanId:N}.{Guid.NewGuid():N}.prepared");
        var completed = false;
        try
        {
            _beforeWritePreparedRecord(preparedPath);
            await using var stream = new FileStream(
                preparedPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            var payload = SerializeRecord(record);
            await stream.WriteAsync(payload, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            stream.Flush(flushToDisk: true);
            completed = true;
            return preparedPath;
        }
        finally
        {
            if (!completed)
            {
                try { File.Delete(preparedPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private async Task RegisterRecordCoreAsync(CleanupRecord record, CancellationToken cancellationToken)
    {
        if (RecordExists(record.OrphanId)) return;
        var path = RecordPath(_pendingRoot, record.OrphanId);
        _beforeRegisterRecord(record.RelativePath);
        try
        {
            await WriteRecordAtomicAsync(path, record, overwrite: false, cancellationToken);
        }
        catch (IOException) when (RecordExists(record.OrphanId))
        {
            // Idempotent registration won by another process.
        }
    }

    private bool RecordExists(Guid orphanId) =>
        File.Exists(RecordPath(_pendingRoot, orphanId)) ||
        File.Exists(RecordPath(_exhaustedRoot, orphanId)) ||
        HasCorruptRecord(_exhaustedRoot, orphanId) ||
        HasClaimRecord(_processingRoot, orphanId) ||
        HasClaimRecord(_settlingRoot, orphanId);

    private static bool HasClaimRecord(string root, Guid orphanId) =>
        Directory.EnumerateFiles(root, $"{orphanId:N}*.json", SearchOption.TopDirectoryOnly)
            .Any(path => TryGetClaimOrphanId(path, out var candidate) && candidate == orphanId);

    private static bool HasCorruptRecord(string root, Guid orphanId) =>
        Directory.EnumerateFiles(root, $"{orphanId:N}*.corrupt-*.json", SearchOption.TopDirectoryOnly)
            .Any(path => TryGetCorruptRecordOrphanId(path, out var candidate) && candidate == orphanId);

    private async Task<CleanupRecord> ReadRecordAsync(
        string path,
        Guid expectedOrphanId,
        CancellationToken cancellationToken)
    {
        _beforeReadRecord(path);
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var payload = await ReadBoundedRecordAsync(stream, cancellationToken);
        var record = JsonSerializer.Deserialize<CleanupRecord>(payload.Span, _jsonOptions)
                     ?? throw new JsonException("Cleanup record was empty.");
        ValidateRecordForRead(record);
        if (record.OrphanId != expectedOrphanId)
            throw new JsonException("Cleanup custody filename and payload orphan identity do not match.");
        return record;
    }

    private static async Task<ReadOnlyMemory<byte>> ReadBoundedRecordAsync(
        FileStream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxPersistedRecordBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0) break;
            length += read;
        }

        if (length is <= 0 or > MaxPersistedRecordBytes)
            throw new JsonException("Cleanup custody record size is outside supported bounds.");
        return buffer.AsMemory(0, length);
    }

    private byte[] SerializeRecord(CleanupRecord record)
    {
        var persistedRecord = PrepareRecordForWrite(record);
        var payload = JsonSerializer.SerializeToUtf8Bytes(persistedRecord, _jsonOptions);
        if (payload.Length is <= 0 or > MaxPersistedRecordBytes)
            throw new JsonException("Cleanup custody record size is outside supported bounds.");
        return payload;
    }

    private async Task WriteRecordAtomicAsync(
        string destination,
        CleanupRecord record,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var payload = SerializeRecord(record);
                await stream.WriteAsync(payload, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<IReadOnlyList<string>> GetPendingScanWindowAsync(CancellationToken cancellationToken)
    {
        await EnsurePendingScanCursorLoadedAsync(cancellationToken);
        return GetBoundedScanWindowWithFaultContainment(
            () => _enumerateScanFiles(_pendingRoot, "*.json", SearchOption.TopDirectoryOnly),
            _pendingScanCursor,
            checked(_options.ReaperBatchSize * PendingScanWindowMultiplier),
            "pending-scan-enumeration-failed",
            "pending custody records",
            cancellationToken);
    }

    private async Task<IReadOnlyList<string>> GetAdministrativeScanWindowAsync(
        Func<IEnumerable<string>> entriesFactory,
        string cursorPath,
        string scanKind,
        CancellationToken cancellationToken)
    {
        var cursor = await TryReadAdministrativeScanCursorAsync(cursorPath, cancellationToken);
        return GetBoundedScanWindowWithFaultContainment(
            entriesFactory,
            cursor,
            checked(_options.ReaperBatchSize * AdministrativeScanWindowMultiplier),
            "administrative-scan-enumeration-failed",
            scanKind,
            cancellationToken);
    }

    private IReadOnlyList<string> GetBoundedScanWindowWithFaultContainment(
        Func<IEnumerable<string>> entriesFactory,
        string? cursor,
        int scanLimit,
        string failureOutcome,
        string scanKind,
        CancellationToken cancellationToken)
    {
        try
        {
            return GetBoundedScanWindow(entriesFactory(), cursor, scanLimit, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome(failureOutcome);
            _logger.LogWarning(
                exception,
                "Developer-session cleanup could not enumerate {ScanKind}; that custody root was skipped and independent roots will continue",
                scanKind);
            return [];
        }
    }

    private static IReadOnlyList<string> GetBoundedScanWindow(
        IEnumerable<string> entries,
        string? cursor,
        int scanLimit,
        CancellationToken cancellationToken)
    {
        var afterCursor = new SortedSet<string>(StringComparer.Ordinal);
        var wrapped = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(entry);
            var candidates = cursor is null ||
                             StringComparer.Ordinal.Compare(fileName, cursor) > 0
                ? afterCursor
                : wrapped;
            AddBoundedScanCandidate(candidates, entry, scanLimit);
        }

        if (afterCursor.Count == 0 && wrapped.Count == 0) return [];
        var scanWindow = new List<string>(scanLimit);
        scanWindow.AddRange(afterCursor);
        if (scanWindow.Count < scanLimit)
            scanWindow.AddRange(wrapped.Take(scanLimit - scanWindow.Count));
        return scanWindow;
    }

    private static void AddBoundedScanCandidate(
        SortedSet<string> candidates,
        string path,
        int scanLimit)
    {
        candidates.Add(path);
        if (candidates.Count > scanLimit)
            candidates.Remove(candidates.Max!);
    }

    private async Task<string?> TryReadAdministrativeScanCursorAsync(
        string cursorPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var cursor = await ReadScanCursorAsync(
                cursorPath,
                MaxAdministrativeScanCursorBytes,
                cancellationToken);
            if (!IsSafeAdministrativeScanCursor(cursor))
                throw new InvalidDataException("The Developer-session cleanup administrative scan cursor is invalid.");
            return cursor;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("administrative-scan-cursor-read-failed");
            _logger.LogWarning(
                exception,
                "A Developer-session cleanup administrative scan cursor could not be read; this sweep will restart that bounded scan from the beginning");
            return null;
        }
    }

    private async Task TryPersistAdministrativeScanCursorAsync(string cursorPath, string cursor)
    {
        var temporary = cursorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var payload = Encoding.UTF8.GetBytes(cursor);
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             4 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(payload, CancellationToken.None);
                await stream.FlushAsync(CancellationToken.None);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, cursorPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("administrative-scan-cursor-write-failed");
            _logger.LogWarning(
                exception,
                "A Developer-session cleanup administrative scan cursor could not be persisted; a later sweep may repeat part of the bounded scan");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsSafeAdministrativeScanCursor(string value) =>
        value.Length is > 0 and <= MaxAdministrativeScanCursorBytes &&
        string.Equals(value, Path.GetFileName(value), StringComparison.Ordinal) &&
        value.All(character => character > 31 && character is not '/' and not '\\');

    private async Task EnsurePendingScanCursorLoadedAsync(CancellationToken cancellationToken)
    {
        if (_pendingScanCursorLoaded) return;

        try
        {
            var cursor = await ReadPendingScanCursorAsync(cancellationToken);
            if (!IsCanonicalPendingRecordFileName(cursor))
                throw new InvalidDataException("The Developer-session cleanup pending scan cursor is invalid.");
            _pendingScanCursor = cursor;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // The cursor is advisory and is created after the first bounded scan.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("scan-cursor-read-failed");
            _logger.LogWarning(
                exception,
                "The Developer-session cleanup pending scan cursor could not be read; this process will continue from its in-memory cursor");
        }

        _pendingScanCursorLoaded = true;
    }

    private Task<string> ReadPendingScanCursorAsync(CancellationToken cancellationToken) =>
        ReadScanCursorAsync(_pendingScanCursorPath, MaxPendingScanCursorBytes, cancellationToken);

    private static async Task<string> ReadScanCursorAsync(
        string cursorPath,
        int maxCursorBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            cursorPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            4 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[maxCursorBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0) break;
            length += read;
        }

        if (length == buffer.Length)
            throw new InvalidDataException("The Developer-session cleanup scan cursor is too large.");
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    private async Task TryPersistPendingScanCursorAsync(string cursor)
    {
        var temporary = _pendingScanCursorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var payload = Encoding.UTF8.GetBytes(cursor);
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             4 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(payload, CancellationToken.None);
                await stream.FlushAsync(CancellationToken.None);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _pendingScanCursorPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("scan-cursor-write-failed");
            _logger.LogWarning(
                exception,
                "The Developer-session cleanup pending scan cursor could not be persisted; in-memory round-robin progress was retained");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsCanonicalPendingRecordFileName(string value)
    {
        if (value.Length != 37 ||
            !value.EndsWith(".json", StringComparison.Ordinal) ||
            !string.Equals(value, Path.GetFileName(value), StringComparison.Ordinal))
            return false;

        var stem = value[..^5];
        return Guid.TryParseExact(stem, "N", out var orphanId) &&
               orphanId != Guid.Empty &&
               string.Equals(stem, orphanId.ToString("N"), StringComparison.Ordinal);
    }

    private bool TryExhaustCorruptRecord(
        string source,
        Exception? validationFailure,
        string outcome,
        string recordKind)
    {
        var moveResult = MoveCorruptRecord(source, out var moveFailure);
        if (moveResult == CorruptRecordMoveResult.SourceMissing)
            return false;

        if (moveResult == CorruptRecordMoveResult.Failed)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("corrupt-move-failed");
            _logger.LogError(
                moveFailure,
                "A corrupt {RecordKind} could not be moved to exhausted storage; active custody was preserved for a later sweep",
                recordKind);
            return false;
        }

        AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome(outcome);
        _logger.LogError(
            validationFailure,
            "A corrupt {RecordKind} was moved to exhausted storage",
            recordKind);
        return true;
    }

    private CorruptRecordMoveResult MoveCorruptRecord(string source, out Exception? failure)
    {
        var stem = Path.GetFileNameWithoutExtension(source);
        var destination = Path.Combine(_exhaustedRoot, $"{stem}.corrupt-{Guid.NewGuid():N}.json");
        try
        {
            _moveCorruptRecord(source, destination);
            failure = null;
            return CorruptRecordMoveResult.Moved;
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException ||
            exception is IOException && IsMissingFile(source))
        {
            failure = null;
            return CorruptRecordMoveResult.SourceMissing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failure = exception;
            return CorruptRecordMoveResult.Failed;
        }
    }

    private static bool IsMissingFileFailure(Exception exception, string path) =>
        exception is FileNotFoundException or DirectoryNotFoundException ||
        exception is IOException && IsMissingFile(path);

    private static bool IsMissingFile(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private FileStream? TryAcquireReaperLease()
    {
        try
        {
            var attributes = GetAttributesOrNull(_reaperLeasePath);
            if (attributes is not null &&
                (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new DeveloperSessionCleanupException(
                    "Developer-session cleanup reaper lease path is not a regular file.");

            return new FileStream(
                _reaperLeasePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.WriteThrough);
        }
        catch (IOException exception)
        {
            AgentDiagnostics.TryRecordDeveloperSessionCleanupReaperOutcome("reaper-lease-unavailable");
            _logger.LogDebug(
                exception,
                "Developer-session cleanup sweep skipped because another local reaper owns the filesystem lease");
            return null;
        }
    }

    private void EnsureAdministrativeRoots()
    {
        CreateAndValidateDirectory(_managedRoot);
        CreateAndValidateDirectory(_sessionsRoot);
        CreateAndValidateDirectory(_quarantineRoot);
        CreateAndValidateDirectory(_cleanupRoot);
        CreateAndValidateDirectory(_pendingRoot);
        CreateAndValidateDirectory(_processingRoot);
        CreateAndValidateDirectory(_settlingRoot);
        CreateAndValidateDirectory(_exhaustedRoot);
    }

    private static void CreateAndValidateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        _ = SafePathGuard.ValidateExistingDirectory(path);
    }

    private string ResolveTrackedPath(string relativePath)
    {
        if (!TryParseTrackedRelativePath(relativePath, out var rootName, out var leaf))
            throw new DeveloperSessionCleanupException("Cleanup custody record path is outside the managed Developer-session roots.");
        return ValidateDirectChild(Path.Combine(_managedRoot, rootName, leaf),
            Path.Combine(_managedRoot, rootName),
            "Cleanup custody");
    }

    private string ToManagedRelativePath(string fullPath)
    {
        var relative = Path.GetRelativePath(_managedRoot, Path.GetFullPath(fullPath));
        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2 ||
            (segments[0] != SessionsDirectoryName && segments[0] != QuarantineDirectoryName) ||
            !IsSafeLeaf(segments[1]))
            throw new DeveloperSessionCleanupException("Cleanup target is outside the managed Developer-session roots.");
        return $"{segments[0]}/{segments[1]}";
    }

    private static string ValidateDirectChild(string candidate, string expectedParent, string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !PathEquals(parent, expectedParent) || !IsSafeLeaf(Path.GetFileName(full)))
            throw new UnauthorizedAccessException($"{operation} path must be a direct child of its managed root.");
        return full;
    }

    private static bool TryParseTrackedRelativePath(
        string relativePath,
        out string rootName,
        out string leaf)
    {
        rootName = string.Empty;
        leaf = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var segments = relativePath.Split('/', StringSplitOptions.None);
        if (segments.Length != 2 ||
            (segments[0] != SessionsDirectoryName && segments[0] != QuarantineDirectoryName) ||
            !IsSafeLeaf(segments[1]))
            return false;
        rootName = segments[0];
        leaf = segments[1];
        return true;
    }

    private static bool IsSafeLeaf(string value) =>
        value.Length is > 0 and <= 128 &&
        value is not "." and not ".." &&
        value.All(character => char.IsLetterOrDigit(character) || character is '-' or '_');

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static Guid CreateStableOrphanId(string leaf)
    {
        if (Guid.TryParseExact(leaf, "N", out var parsed)) return parsed;
        var canonical = OperatingSystem.IsWindows() ? leaf.ToUpperInvariant() : leaf;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string RecordPath(string root, Guid orphanId) =>
        Path.Combine(root, orphanId.ToString("N") + ".json");

    private string ProcessingClaimPath(Guid orphanId, Guid claimId) =>
        Path.Combine(_processingRoot, $"{orphanId:N}.{claimId:N}.json");

    private static bool TryGetClaimOrphanId(string path, out Guid orphanId) =>
        TryGetRecordOrphanId(path, allowClaimIncarnation: true, out orphanId);

    private static bool TryGetCorruptRecordOrphanId(string path, out Guid orphanId)
    {
        orphanId = default;
        var fileName = Path.GetFileName(path);
        if (!fileName.EndsWith(".json", StringComparison.Ordinal)) return false;
        var stem = fileName[..^5];
        var corruptMarker = stem.LastIndexOf(".corrupt-", StringComparison.Ordinal);
        if (corruptMarker <= 0 ||
            !Guid.TryParseExact(stem[(corruptMarker + ".corrupt-".Length)..], "N", out var corruptId) ||
            corruptId == Guid.Empty)
            return false;

        var custodyStem = stem[..corruptMarker];
        if (custodyStem.Length is not (32 or 65) ||
            !Guid.TryParseExact(custodyStem[..32], "N", out orphanId) ||
            orphanId == Guid.Empty ||
            !string.Equals(custodyStem[..32], orphanId.ToString("N"), StringComparison.Ordinal))
        {
            orphanId = default;
            return false;
        }

        if (custodyStem.Length == 32) return true;
        if (custodyStem[32] != '.' ||
            !Guid.TryParseExact(custodyStem[33..], "N", out var claimId) ||
            claimId == Guid.Empty ||
            !string.Equals(custodyStem[33..], claimId.ToString("N"), StringComparison.Ordinal))
        {
            orphanId = default;
            return false;
        }

        return true;
    }

    private static bool TryGetRecordOrphanId(
        string path,
        bool allowClaimIncarnation,
        out Guid orphanId)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var separator = stem.IndexOf('.');
        var orphanText = separator < 0 ? stem : stem[..separator];
        if (!Guid.TryParseExact(orphanText, "N", out orphanId) || orphanId == Guid.Empty)
            return false;
        if (separator < 0) return true;
        if (!allowClaimIncarnation) return false;
        return Guid.TryParseExact(stem[(separator + 1)..], "N", out var claimId) && claimId != Guid.Empty;
    }

    private TimeSpan RetryDelay(int attempt)
    {
        var exponent = Math.Min(attempt - 1, 20);
        var seconds = Math.Min(
            _options.RetryMaxDelaySeconds,
            _options.RetryBaseDelaySeconds * Math.Pow(2, exponent));
        return TimeSpan.FromSeconds(seconds);
    }

    private static string FailureCode(Exception? exception) => exception switch
    {
        UnauthorizedAccessException => "access-denied",
        IOException => "io-failure",
        null => "unknown",
        _ => "unexpected"
    };

    private static bool IsRetryableFileSystemFailure(Exception exception) =>
        (exception is IOException or UnauthorizedAccessException) &&
        exception is not DeveloperSessionCleanupException;

    private void ValidateRecordForRead(CleanupRecord record)
    {
        if (record.SchemaVersion is not (LegacyRecordSchemaVersion or RecordSchemaVersion))
        {
            ReportCustodyIntegrity("unsupported-schema");
            throw new JsonException("Developer-session cleanup custody record schema is unsupported.");
        }

        ValidateRecordSemantics(record);
        if (record.SchemaVersion == LegacyRecordSchemaVersion)
        {
            if (record.ContentSha256 is not null)
            {
                ReportCustodyIntegrity("checksum-invalid");
                throw new JsonException("Legacy Developer-session cleanup custody records cannot carry a checksum.");
            }

            ReportCustodyIntegrity("legacy-read");
            return;
        }

        if (!IsCanonicalSha256(record.ContentSha256) || !HasValidRecordChecksum(record))
        {
            ReportCustodyIntegrity("checksum-invalid");
            throw new JsonException("Developer-session cleanup custody record checksum is invalid.");
        }
    }

    private static CleanupRecord PrepareRecordForWrite(CleanupRecord record)
    {
        if (record.SchemaVersion is not (LegacyRecordSchemaVersion or RecordSchemaVersion))
            throw new JsonException("Developer-session cleanup custody record schema is unsupported.");

        ValidateRecordSemantics(record);
        var current = record with
        {
            SchemaVersion = RecordSchemaVersion,
            ContentSha256 = null
        };
        return current with { ContentSha256 = ComputeRecordChecksum(current) };
    }

    private static void ValidateRecordSemantics(CleanupRecord record)
    {
        var hasClaimOwner = record.ClaimOwner is not null;
        var hasClaimedAt = record.ClaimedAt is not null;
        if (record.OrphanId == Guid.Empty ||
            record.CreatedAt == default || record.UpdatedAt == default || record.NextAttemptAt == default ||
            record.UpdatedAt < record.CreatedAt || record.NextAttemptAt < record.CreatedAt ||
            record.ImmediateAttemptCount is < 0 or > MaxPersistedImmediateAttemptCount ||
            record.ReaperAttemptCount is < 0 or > MaxPersistedReaperAttemptCount ||
            string.IsNullOrWhiteSpace(record.RelativePath) ||
            string.IsNullOrWhiteSpace(record.LastFailureCode) ||
            record.LastFailureCode.Length > MaxPersistedFailureCodeLength ||
            hasClaimOwner != hasClaimedAt ||
            (record.ClaimOwner is not null &&
             (string.IsNullOrWhiteSpace(record.ClaimOwner) ||
              record.ClaimOwner.Length > MaxPersistedClaimOwnerLength)) ||
            (record.LastAttemptAt is { } lastAttemptAt &&
             (lastAttemptAt < record.CreatedAt || lastAttemptAt > record.UpdatedAt)) ||
            (record.ClaimedAt is { } claimedAt &&
             (claimedAt < record.CreatedAt || claimedAt > record.UpdatedAt)))
            throw new JsonException("Developer-session cleanup custody record is invalid.");
        if (!TryParseTrackedRelativePath(record.RelativePath, out _, out var leaf) ||
            CreateStableOrphanId(leaf) != record.OrphanId)
            throw new JsonException("Developer-session cleanup custody path and orphan identity do not match.");
    }

    private static bool IsCanonicalSha256(string? checksum)
    {
        if (checksum?.Length != Sha256HexLength) return false;
        foreach (var character in checksum)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    private static bool HasValidRecordChecksum(CleanupRecord record)
    {
        var expected = Convert.FromHexString(record.ContentSha256!);
        var actual = ComputeRecordHash(record);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static string ComputeRecordChecksum(CleanupRecord record) =>
        Convert.ToHexString(ComputeRecordHash(record)).ToLowerInvariant();

    private static byte[] ComputeRecordHash(CleanupRecord record)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", record.SchemaVersion);
            writer.WriteString("orphanId", record.OrphanId);
            writer.WriteString("relativePath", record.RelativePath);
            writer.WriteString("createdAt", record.CreatedAt);
            writer.WriteString("updatedAt", record.UpdatedAt);
            writer.WriteString("nextAttemptAt", record.NextAttemptAt);
            writer.WriteNumber("immediateAttemptCount", record.ImmediateAttemptCount);
            writer.WriteNumber("reaperAttemptCount", record.ReaperAttemptCount);
            writer.WriteString("lastFailureCode", record.LastFailureCode);
            WriteNullableTimestamp(writer, "lastAttemptAt", record.LastAttemptAt);
            if (record.ClaimOwner is null)
                writer.WriteNull("claimOwner");
            else
                writer.WriteString("claimOwner", record.ClaimOwner);
            WriteNullableTimestamp(writer, "claimedAt", record.ClaimedAt);
            writer.WriteEndObject();
        }

        return SHA256.HashData(buffer.WrittenSpan);
    }

    private static void WriteNullableTimestamp(
        Utf8JsonWriter writer,
        string propertyName,
        DateTimeOffset? value)
    {
        if (value is { } timestamp)
            writer.WriteString(propertyName, timestamp);
        else
            writer.WriteNull(propertyName);
    }

    private static void ReportCustodyIntegrity(string outcome) =>
        AgentDiagnostics.TryRecordDeveloperSessionCleanupCustodyIntegrity(outcome);

    private static void ValidateOptions(DeveloperSessionCleanupOptions options)
    {
        if (options.ImmediateDeleteAttempts is < 1 or > MaxPersistedImmediateAttemptCount ||
            options.ImmediateRetryDelayMilliseconds is < 0 or > 5_000 ||
            options.ReaperPollIntervalSeconds is < 1 or > 3_600 ||
            options.ReaperBatchSize is < 1 or > 1_000 ||
            options.MaxReaperAttempts is < 1 or > MaxPersistedReaperAttemptCount ||
            options.MaxOrphanAgeHours is < 1 or > 8_760 ||
            options.RetryBaseDelaySeconds is < 1 or > 3_600 ||
            options.RetryMaxDelaySeconds < options.RetryBaseDelaySeconds ||
            options.RetryMaxDelaySeconds > 86_400 ||
            options.ProcessingClaimTimeoutSeconds is < 10 or > 86_400 ||
            options.HealthMaxPendingRecords is < 0 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(options), "Developer session cleanup options are outside supported bounds.");
    }

    private static FileAttributes? GetAttributesOrNull(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private void QueueHeartbeatFailure(Exception exception)
    {
        // Claim loss is already signaled. Best-effort diagnostics must not participate in custody
        // or heartbeat settlement. Capacity spans all claims/sweeps owned by this cleanup service.
        if (Interlocked.CompareExchange(ref _heartbeatDiagnosticActive, 1, 0) != 0) return;
        try
        {
            if (ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                try
                {
                    state.Owner._logger.LogError(
                        state.Exception,
                        "Developer-session cleanup processing claim heartbeat failed; ownership is lost");
                }
                catch
                {
                    // No recursive logging and no substitution of the ownership outcome.
                }
                finally
                {
                    // A blocked provider retains this single slot until its physical return.
                    Volatile.Write(ref state.Owner._heartbeatDiagnosticActive, 0);
                }
            }, (Owner: this, Exception: exception), preferLocal: false)) return;
        }
        catch
        {
            // Scheduler rejection is a dropped diagnostic, never an inline fallback.
        }
        Volatile.Write(ref _heartbeatDiagnosticActive, 0);
    }

    private sealed class ProcessingClaimHeartbeat : IAsyncDisposable
    {
        private readonly string _claimPath;
        private readonly TimeSpan _interval;
        private readonly TimeProvider _timeProvider;
        private readonly Action<Exception> _reportFailure;
        private readonly Action<string, DateTime> _setLastWriteTimeUtc;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _claimLost = new();
        private readonly Task _loop;
        private int _stopStarted;

        public ProcessingClaimHeartbeat(
            string claimPath,
            TimeSpan interval,
            TimeProvider timeProvider,
            Action<Exception> reportFailure,
            Action<string, DateTime> setLastWriteTimeUtc)
        {
            _claimPath = claimPath;
            _interval = interval;
            _timeProvider = timeProvider;
            _reportFailure = reportFailure;
            _setLastWriteTimeUtc = setLastWriteTimeUtc;
            _loop = TryRefresh() ? RunAsync() : Task.CompletedTask;
        }

        public CancellationToken ClaimLostToken => _claimLost.Token;

        public async Task StopAsync()
        {
            if (Interlocked.Exchange(ref _stopStarted, 1) == 0)
            {
                try { _stop.Cancel(); }
                catch (AggregateException) { }
            }

            try
            {
                await _loop;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _stop.Dispose();
            _claimLost.Dispose();
        }

        private async Task RunAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(_interval, _stop.Token);
                    if (!TryRefresh()) return;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
        }

        private bool TryRefresh()
        {
            try
            {
                _setLastWriteTimeUtc(_claimPath, _timeProvider.GetUtcNow().UtcDateTime);
                return true;
            }
            catch (Exception exception) when (
                exception is FileNotFoundException or DirectoryNotFoundException)
            {
                MarkLost();
                return false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Signal cancellation before admitting any external diagnostic callback.
                MarkLost();
                _reportFailure(exception);
                return false;
            }
        }

        private void MarkLost()
        {
            try { _claimLost.Cancel(); }
            catch (AggregateException) { }
        }
    }

    private enum PendingClaimMoveResult
    {
        Claimed,
        SourceMissing,
        Failed
    }

    private enum CorruptRecordMoveResult
    {
        Moved,
        SourceMissing,
        Failed
    }

    private enum OwnedClaimMoveResult
    {
        Moved,
        MovedWithoutTimestampRefresh,
        ClaimLost,
        Failed
    }

    private enum ClaimSettlementResult
    {
        Settled,
        ClaimLost,
        DestinationConflict,
        TransitionFailed
    }

    private sealed record CleanupRecord
    {
        public required int SchemaVersion { get; init; }
        public required Guid OrphanId { get; init; }
        public required string RelativePath { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset UpdatedAt { get; init; }
        public required DateTimeOffset NextAttemptAt { get; init; }
        public required int ImmediateAttemptCount { get; init; }
        public required int ReaperAttemptCount { get; init; }
        public required string LastFailureCode { get; init; }
        public DateTimeOffset? LastAttemptAt { get; init; }
        public string? ClaimOwner { get; init; }
        public DateTimeOffset? ClaimedAt { get; init; }
        public string? ContentSha256 { get; init; }
    }
}
